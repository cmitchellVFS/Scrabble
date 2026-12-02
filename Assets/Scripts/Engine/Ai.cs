using System.Collections.Generic;

namespace Shaderpark.Scrabble
{
    /// <summary>
    /// Chooses a move for the computer opponent. Strength scales with an ELO rating
    /// (300 ≈ beginner … 2100 ≈ expert) through several layers, each switched on
    /// gradually as the rating rises:
    /// <list type="number">
    /// <item><b>Vocabulary</b>: weaker players only "know" common words (by real-world
    /// word frequency), so a beginner AI plays CAT and HOME, not QOPH and ZOEAE.</item>
    /// <item><b>Move finding</b>: weaker players often don't spot the harder plays --
    /// parallel plays and hooks (several cross-words), long plays, bingos, blank
    /// plays -- the same blind spots real improving players have.</item>
    /// <item><b>Evaluation</b>: points now, plus (with skill) the value of the tiles
    /// kept, which tiles are still unseen, and how much the play opens the board
    /// for the opponent (more so when protecting a lead late in the game).</item>
    /// <item><b>End of game</b>: with the bag empty the opponent's rack is known, so
    /// stronger players search ahead (going out, blocking, not getting stuck);
    /// with a few tiles left they sample likely opponent racks and replies.</item>
    /// <item><b>Accuracy</b>: from the moves it found, the AI aims to fall short of its
    /// best play by a random amount whose average shrinks with rating (~15 points
    /// a turn at 300 ELO, 0 at 2100). Measuring mistakes in points rather
    /// than by position in a list keeps a given rating equally strong on any board.</item>
    /// </list>
    /// Exchanging needs at least <see cref="Game.MinBagForExchange"/> tiles in the bag.
    /// </summary>
    public sealed class Ai
    {
        private readonly Dict dict;
        private readonly System.Random rnd;

        // Word commonness: Zipf frequency × 10 (e.g. CAT = 48) for words common
        // enough to matter; absent = rare. Loaded once at startup from
        // StreamingAssets/wordfreq.tsv. Null = no data (vocabulary not limited).
        public static Dictionary<string, byte> WordFreq;

        // At/above this skill the AI knows every valid word. Below it, word
        // knowledge thins out gradually (see KnowsWord) -- a hard switch here made
        // the ratings just below it play far weaker than those just above.
        private const double VocabAllKnownSkill = 0.8;   // ~ELO 1950
        // Words too rare to be in the frequency list are learned between these skills.
        private const double RareStartSkill = 0.45;      // ~ELO 1220
        // Two-letter words are the first thing improving players learn. Everyday
        // ones (CommonTwos) are always known; the rest are picked up gradually,
        // commonest first, between these skills (a sudden switch made a ~40-ELO
        // step worth ~70 points a game).
        private const double TwosStartSkill = 0.15;      // ~ELO 610
        private const double AllTwosSkill = 0.6;         // ~ELO 1640

        private static readonly HashSet<string> CommonTwos = new HashSet<string>(new string[] {
            "AH", "AM", "AN", "AS", "AT", "AW", "AX", "BE", "BY", "DO", "EH", "GO", "HA", "HE",
            "HI", "HM", "ID", "IF", "IN", "IS", "IT", "LA", "MA", "ME", "MY", "NO", "OF", "OH",
            "ON", "OR", "OW", "OX", "PA", "SO", "TO", "UH", "UM", "UP", "US", "WE", "YA", "YE", "YO"
        });

        // ------------------------------------------------------------------
        // Tuning knobs (public so the self-play harness can calibrate them).
        // ------------------------------------------------------------------

        /// <summary>Average points a turn the weakest setting (skill 0) falls short of its best found play.</summary>
        public static double MaxMeanLoss = 16.0;
        /// <summary>Shape of the loss curve: higher = mistakes fade out faster as rating rises.</summary>
        public static double LossCurve = 1.0;
        /// <summary>Scales the board-defence penalty (0 disables it).</summary>
        public static double DefenceScale = 1.0;
        /// <summary>Scales the unseen-tile adjustments to leave values (0 disables them).</summary>
        public static double TrackScale = 1.0;
        /// <summary>Scales how often weak players miss harder plays (0 = everyone sees everything).</summary>
        public static double BlindSpotScale = 1.0;
        /// <summary>Turns the endgame search and pre-endgame sampling on/off.</summary>
        public static bool EndgamePlanning = true;
        /// <summary>Soft time budget (ms) for the endgame / pre-endgame look-ahead.</summary>
        public static int LookaheadBudgetMs = 800;

        public Ai(Dict dict, System.Random rnd)
        {
            this.dict = dict;
            this.rnd = rnd;
        }

        // ELO -> internal skill (0..1), calibrated by self-play. AIs at fixed skills
        // played each other (~6,000 games, mostly between neighbouring skills); an
        // Elo curve was fitted to all the results and anchored at 2100 = skill 1. So
        // a rating gap means what the Elo formula says: 200 points ≈ 76% for the
        // higher rating, 400 ≈ 91%. Entries are the ELO at skill 0, 0.05, ..., 1.
        // Re-run the calibration (Tools/AiCalibration, see README) if the AI's behaviour changes.
        private static readonly double[] CalibElo = {
            244, 371, 493, 611, 723, 825, 916, 996, 1092, 1223, 1379,
            1517, 1635, 1731, 1812, 1885, 1945, 2001, 2047, 2078, 2100 };

        public static double SkillFor(int elo)
        {
            int n = CalibElo.Length;
            if (elo <= CalibElo[0]) return 0;
            if (elo >= CalibElo[n - 1]) return 1;
            for (int i = 0; i < n - 1; i++)
            {
                if (elo <= CalibElo[i + 1])
                    return (i + (elo - CalibElo[i]) / (CalibElo[i + 1] - CalibElo[i])) / (n - 1);
            }
            return 1;
        }

        private static double Clamp01(double v) { return v < 0 ? 0 : (v > 1 ? 1 : v); }

        /// <summary>Every ELO-dependent setting in one place.</summary>
        private sealed class Profile
        {
            public double skill;
            public double meanLoss;     // average points short of the best found play
            public double sight;        // 0..1, how reliably harder plays are spotted
            public double leaveWeight;  // 0..1, how much kept tiles count
            public double track;        // 0..1, use of unseen-tile information
            public double defence;      // 0..1, care about opening the board
            // Features that switch on are phased in as a chance per turn rather than
            // all at once at one rating, so strength rises smoothly (a hard switch
            // made the ratings just above it much stronger than those just below).
            public double exchangeChance; // chance it considers swapping a bad rack
            public double endChance;      // chance it plans an endgame (bag empty)
            public int endDepth;          // endgame search depth in plies when it does
            public double preChance;      // chance it plans a pre-endgame (bag 1-6)
            public int preSamples;        // opponent racks sampled when it does

            public static Profile For(double s)
            {
                Profile p = new Profile();
                p.skill = s;
                p.meanLoss = MaxMeanLoss * System.Math.Pow(1.0 - s, LossCurve);
                // (ELO equivalents via the calibration table)
                p.sight = Clamp01(s / 0.85);                 // full sight from ~2000
                p.leaveWeight = LeaveWeight(s);               // ~1090 -> ~2050
                p.track = Clamp01((s - 0.5) / 0.3) * TrackScale;      // ~1380 -> ~1950
                p.defence = Clamp01((s - 0.55) / 0.35) * DefenceScale; // ~1520 -> ~2050
                p.exchangeChance = Clamp01((s - 0.4) / 0.2);  // ~1090 -> ~1640
                p.endChance = EndgamePlanning ? Clamp01((s - 0.35) / 0.2) : 0; // ~1000 -> ~1520
                p.endDepth = s < 0.75 ? 2 : 3;                // 3 plies from ~1890
                p.preChance = EndgamePlanning ? Clamp01((s - 0.6) / 0.2) : 0;  // ~1640 -> ~1950
                p.preSamples = 8 + (int)(16 * Clamp01((s - 0.7) / 0.3));
                return p;
            }
        }

        /// <summary>A legal move plus everything the evaluation needs about it.</summary>
        private sealed class Cand
        {
            public Move m;
            public List<char> leave;
            public int crossWords;
            public double eq;
        }

        public List<Move> LegalMoves(Board board, List<char> rack)
        {
            char[] tiles = new char[rack.Count];
            for (int i = 0; i < rack.Count; i++) tiles[i] = rack[i];
            List<Move> raw = new MoveGen(dict).Generate(board, tiles);
            HashSet<string> seen = new HashSet<string>();
            List<Move> moves = new List<Move>();
            for (int i = 0; i < raw.Count; i++)
            {
                Move m = raw[i];
                string key = m.Key();
                if (seen.Contains(key)) continue;
                seen.Add(key);
                board.Score(m);
                moves.Add(m);
            }
            return moves;
        }

        /// <summary>Chooses a move. <paramref name="spread"/> = this player's score minus the opponent's.</summary>
        public Move ChooseMove(Board board, List<char> rack, int bagSize, int elo)
        {
            return ChooseMove(board, rack, bagSize, elo, 0);
        }

        public Move ChooseMove(Board board, List<char> rack, int bagSize, int elo, int spread)
        {
            return ChooseMoveAtSkill(board, rack, bagSize, SkillFor(elo), spread);
        }

        /// <summary>
        /// Like <see cref="ChooseMove(Board, List{char}, int, int, int)"/>, but at an internal skill
        /// (0..1) rather than an ELO. Used by the calibration tool (Tools/AiCalibration), which
        /// measures how strong each skill plays in order to build the ELO table in SkillFor.
        /// </summary>
        public Move ChooseMoveAtSkill(Board board, List<char> rack, int bagSize, double skill, int spread)
        {
            Profile p = Profile.For(Clamp01(skill));
            bool canSwapAtAll = bagSize >= Game.MinBagForExchange && rack.Count > 0;
            bool canExchange = canSwapAtAll && p.exchangeChance > 0 && rnd.NextDouble() < p.exchangeChance;
            int[] unseen = UnseenCounts(board, rack);
            List<Move> moves = LegalMoves(board, rack);

            // 1. Vocabulary + move finding: keep the moves this player knows and notices.
            List<Cand> cands = new List<Cand>(moves.Count);
            bool vocabLimited = p.skill < VocabAllKnownSkill && WordFreq != null;
            // A little per-turn jitter: sometimes a word comes to mind, sometimes not.
            double minZipf = MinZipfFor(p.skill) + (rnd.NextDouble() - 0.5) * 0.6;
            for (int i = 0; i < moves.Count; i++)
            {
                List<string> words = FormedWords(board, moves[i]);
                if (vocabLimited && !KnowsAll(words, p.skill, minZipf)) continue;
                Cand c = new Cand();
                c.m = moves[i];
                c.crossWords = System.Math.Max(0, words.Count - 1);
                cands.Add(c);
            }
            if (cands.Count == 0 && moves.Count > 0 && !canSwapAtAll)
            {
                // Only unfamiliar words available and no swap possible: play anyway.
                for (int i = 0; i < moves.Count; i++)
                {
                    Cand c = new Cand();
                    c.m = moves[i];
                    c.crossWords = System.Math.Max(0, FormedWords(board, moves[i]).Count - 1);
                    cands.Add(c);
                }
            }
            cands = FilterBySight(cands, p);

            if (cands.Count == 0)
            {
                if (canSwapAtAll) return Move.Exchange(BestExchange(rack));
                return Move.Pass();
            }

            for (int i = 0; i < cands.Count; i++) cands[i].leave = LeaveAfter(rack, cands[i].m);

            // 2. Evaluate.
            bool planned = false;
            if (bagSize == 0 && p.endChance > 0 && rnd.NextDouble() < p.endChance)
            {
                planned = EvaluateEndgame(board, rack, unseen, cands, p);
            }
            if (!planned)
            {
                double dw = p.defence * DefenceMood(spread, bagSize);
                for (int i = 0; i < cands.Count; i++)
                {
                    Cand c = cands[i];
                    c.eq = c.m.score + p.leaveWeight * LeaveEquity(c.leave, bagSize, unseen, p.track);
                    if (dw > 0) c.eq -= dw * DefencePenalty(board, c.m);
                }
                if (bagSize > 0 && bagSize < Game.MinBagForExchange && p.preChance > 0 && rnd.NextDouble() < p.preChance)
                    cands = EvaluatePreEndgame(board, rack, bagSize, unseen, cands, p);
            }
            cands.Sort(delegate (Cand a, Cand b) { return b.eq.CompareTo(a.eq); });

            // 3. Exchange when the best play is poor and swapping keeps a better rack.
            if (canExchange)
            {
                double best = cands[0].eq;
                int[] swap = BestExchange(rack);
                double keepValue = p.leaveWeight * LeaveEquity(KeptAfterExchange(rack, swap), 100, unseen, p.track);
                if (best < 15 && keepValue - best > ExchangeMargin) return Move.Exchange(swap);
            }

            // 4. Accuracy: aim to fall short of the best found play by a random amount.
            return PickByLoss(cands, p.meanLoss).m;
        }

        // ------------------------------------------------------------------
        // Accuracy
        // ------------------------------------------------------------------

        /// <summary>
        /// Draws how many points this turn's play falls short of the best (gamma-
        /// distributed, shape 2, with the given mean -- weak players rarely hit the
        /// very best play by chance) and plays the move closest to that target.
        /// Expects cands sorted best-first.
        /// </summary>
        private Cand PickByLoss(List<Cand> cands, double meanLoss)
        {
            if (meanLoss < 0.05 || cands.Count == 1) return cands[0];
            double u1 = 1.0 - rnd.NextDouble(), u2 = 1.0 - rnd.NextDouble();
            double target = -(meanLoss / 2.0) * (System.Math.Log(u1) + System.Math.Log(u2));
            double best = cands[0].eq;
            Cand pick = cands[0];
            double pickErr = double.MaxValue;
            int ties = 0;
            for (int i = 0; i < cands.Count; i++)
            {
                double err = System.Math.Abs(best - cands[i].eq - target);
                if (err < pickErr - 1e-9) { pickErr = err; pick = cands[i]; ties = 1; }
                else if (System.Math.Abs(err - pickErr) <= 1e-9 && rnd.Next(++ties) == 0) pick = cands[i];
            }
            return pick;
        }

        // ------------------------------------------------------------------
        // Move finding (blind spots)
        // ------------------------------------------------------------------

        /// <summary>
        /// Chance a player of this skill notices a move. Harder plays -- forming
        /// several words at once (parallel plays, hooks), long plays, bingos, plays
        /// using the blank -- are easy to miss for weaker players.
        /// </summary>
        private static double Visibility(Cand c, double sight)
        {
            double miss = (1.0 - sight) * BlindSpotScale;
            if (miss <= 0) return 1.0;
            if (miss > 1) miss = 1;
            double s = 1.0 - miss;
            double v = System.Math.Pow(1.0 - 0.55 * miss, c.crossWords);
            int n = c.m.TilesPlaced();
            if (n == 7) v *= System.Math.Pow(s, 1.8);          // ~4% at 600 ELO, ~45% at 1500
            else if (n >= 5) v *= System.Math.Pow(s, 0.8);
            for (int i = 0; i < n; i++) if (c.m.pb[i]) { v *= 1.0 - 0.5 * miss; break; }
            return v;
        }

        private List<Cand> FilterBySight(List<Cand> cands, Profile p)
        {
            if (cands.Count == 0 || p.sight >= 1.0 || BlindSpotScale <= 0) return cands;
            List<Cand> seen = new List<Cand>(cands.Count);
            Cand mostVisible = null;
            double bestVis = -1;
            for (int i = 0; i < cands.Count; i++)
            {
                double v = Visibility(cands[i], p.sight);
                if (rnd.NextDouble() < v) seen.Add(cands[i]);
                if (v > bestVis) { bestVis = v; mostVisible = cands[i]; }
            }
            if (seen.Count == 0) seen.Add(mostVisible);
            return seen;
        }

        // ------------------------------------------------------------------
        // Vocabulary
        // ------------------------------------------------------------------

        /// <summary>Minimum Zipf frequency of words a player of this skill knows
        /// (300 ELO: 3.9, 700: 3.0, 1100: 2.0, 1500: 1.3; everything from ~1950).</summary>
        public static double MinZipfFor(double skill)
        {
            return 4.0 - 5.0 * skill;
        }

        /// <summary>Stable 0..1 hash of a word (so a player consistently knows the same rare words).</summary>
        private static double WordHash01(string w)
        {
            unchecked
            {
                uint h = 2166136261;
                for (int i = 0; i < w.Length; i++) { h ^= w[i]; h *= 16777619; }
                h ^= h >> 13; h *= 0x5bd1e995; h ^= h >> 15;
                return (h & 0xFFFFFF) / (double)0x1000000;
            }
        }

        /// <summary>Parses wordfreq.tsv ("WORD\tzipf×10" per line).</summary>
        public static Dictionary<string, byte> ParseWordFreq(string text)
        {
            Dictionary<string, byte> d = new Dictionary<string, byte>(80000);
            if (text == null) return d;
            string[] lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                int t = line.IndexOf('\t');
                if (t <= 0) continue;
                int v = 0;
                for (int j = t + 1; j < line.Length; j++)
                {
                    char ch = line[j];
                    if (ch < '0' || ch > '9') break;
                    v = v * 10 + (ch - '0');
                }
                d[line.Substring(0, t)] = (byte)System.Math.Min(255, v);
            }
            return d;
        }

        private static bool KnowsAll(List<string> words, double skill, double minZipf)
        {
            for (int i = 0; i < words.Count; i++)
                if (!KnowsWord(words[i], skill, minZipf)) return false;
            return true;
        }

        public static bool KnowsWord(string w, double skill, double minZipf)
        {
            if (skill >= VocabAllKnownSkill || WordFreq == null) return true;
            byte f;
            bool listed = WordFreq.TryGetValue(w, out f);
            if (w.Length == 2)
            {
                if (skill >= AllTwosSkill || CommonTwos.Contains(w)) return true;
                double learned = Clamp01((skill - TwosStartSkill) / (AllTwosSkill - TwosStartSkill));
                // All twos have Zipf ×10 in roughly 29..74; the bar drops from above the top to below the bottom.
                return listed && f >= 75.0 - 47.0 * learned;
            }
            if (!listed)
                return WordHash01(w) < Clamp01((skill - RareStartSkill) / (VocabAllKnownSkill - RareStartSkill));
            return f >= minZipf * 10.0;
        }

        /// <summary>Main word plus every cross-word a move forms (before it is applied).</summary>
        public static List<string> FormedWords(Board board, Move m)
        {
            List<string> words = new List<string>(4);
            if (m.word.Length > 1) words.Add(m.word);
            // Cross-words run perpendicular to the main word through each new tile.
            int dr = m.horizontal ? 1 : 0, dc = m.horizontal ? 0 : 1;
            for (int i = 0; i < m.pr.Length; i++)
            {
                int r = m.pr[i], c = m.pc[i];
                int sr = r, sc = c;
                while (In(sr - dr, sc - dc) && !board.IsEmptyCell(sr - dr, sc - dc)) { sr -= dr; sc -= dc; }
                int er = r, ec = c;
                while (In(er + dr, ec + dc) && !board.IsEmptyCell(er + dr, ec + dc)) { er += dr; ec += dc; }
                if (sr == er && sc == ec) continue; // no cross-word here
                char[] buf = new char[(er - sr) + (ec - sc) + 1];
                int k = 0;
                for (int rr = sr, cc = sc; rr <= er && cc <= ec; rr += dr, cc += dc)
                    buf[k++] = (rr == r && cc == c) ? m.pl[i] : board.LetterAt(rr, cc);
                words.Add(new string(buf));
            }
            return words;
        }

        private static bool In(int r, int c) { return r >= 0 && r < Board.N && c >= 0 && c < Board.N; }

        // ------------------------------------------------------------------
        // Unseen tiles (tile tracking)
        // ------------------------------------------------------------------

        /// <summary>
        /// Tiles not on the board and not on this rack, i.e. the opponent's rack plus
        /// the bag: counts[0..25] for A..Z, counts[26] for blanks.
        /// </summary>
        public static int[] UnseenCounts(Board board, List<char> rack)
        {
            int[] u = new int[27];
            for (int i = 0; i < 26; i++) u[i] = ScrabbleData.DIST[i];
            u[26] = ScrabbleData.BLANKS;
            for (int r = 0; r < Board.N; r++)
                for (int c = 0; c < Board.N; c++)
                {
                    if (board.IsEmptyCell(r, c)) continue;
                    if (board.IsBlankAt(r, c)) u[26]--;
                    else { int k = board.LetterAt(r, c) - 'A'; if (k >= 0 && k < 26) u[k]--; }
                }
            for (int i = 0; i < rack.Count; i++)
            {
                char ch = rack[i];
                if (ch == '?') u[26]--;
                else { int k = ch - 'A'; if (k >= 0 && k < 26) u[k]--; }
            }
            for (int i = 0; i < 27; i++) if (u[i] < 0) u[i] = 0;
            return u;
        }

        private static List<char> UnseenList(int[] unseen)
        {
            List<char> l = new List<char>(100);
            for (int i = 0; i < 26; i++) for (int j = 0; j < unseen[i]; j++) l.Add((char)('A' + i));
            for (int j = 0; j < unseen[26]; j++) l.Add('?');
            return l;
        }

        private static bool IsVowel(char ch)
        {
            return ch == 'A' || ch == 'E' || ch == 'I' || ch == 'O' || ch == 'U';
        }

        // ------------------------------------------------------------------
        // Rack leave
        // ------------------------------------------------------------------

        // How much the leave counts, by skill: ignored by beginners, fully by experts.
        public static double LeaveWeight(double skill)
        {
            double w = (skill - 0.4) / 0.5;   // 0 at ~1090 ELO, 1 at ~2050+
            if (w < 0) w = 0;
            if (w > 1) w = 1;
            return w;
        }

        // Rough single-tile leave values (points), in the spirit of standard
        // Scrabble leave tables: blank and S are worth keeping; Q, V, U, W are a burden.
        private static readonly double[] TileLeave = {
            //  A     B     C     D     E     F     G     H     I     J     K     L     M
            0.5, -2.0,  0.0,  0.0,  2.5, -2.0, -2.5,  0.5, -1.0, -2.5, -1.5, -0.5, -0.5,
            //  N     O     P     Q     R     S     T     U     V     W     X     Y     Z
            0.0, -1.5, -1.0, -7.0,  1.5,  7.5,  0.0, -3.0, -5.0, -3.0,  2.0, -1.0,  2.0
        };
        private const double BlankLeave = 24.0;
        private const double ExchangeMargin = 2.0; // exchange must beat the best play by this much

        /// <summary>Heuristic value (in points) of keeping these tiles for next turn.</summary>
        public static double LeaveValue(List<char> leave, int bagSize)
        {
            if (leave.Count == 0) return 0;
            if (bagSize == 0)
            {
                // Endgame: no draws left, tiles kept only count against you.
                double stuck = 0;
                for (int i = 0; i < leave.Count; i++) stuck += ScrabbleData.Value(leave[i]);
                return -stuck;
            }

            int[] count = new int[26];
            int blanks = 0, vowels = 0, letters = 0;
            double v = 0;
            for (int i = 0; i < leave.Count; i++)
            {
                char ch = leave[i];
                if (ch == '?') { blanks++; v += BlankLeave; continue; }
                int k = ch - 'A';
                if (k < 0 || k >= 26) continue;
                count[k]++;
                letters++;
                v += TileLeave[k];
                if (IsVowel(ch)) vowels++;
            }

            // Duplicates clog the rack (vowels worst; a second S is still fine-ish).
            for (int k = 0; k < 26; k++)
            {
                if (count[k] < 2) continue;
                char ch = (char)('A' + k);
                double per = ch == 'S' ? 2.0 : (IsVowel(ch) ? 4.0 : 3.0);
                v -= (count[k] - 1) * per;
            }

            // Q wants a U.
            if (count['Q' - 'A'] > 0) v += count['U' - 'A'] > 0 ? 3.0 : -4.0;

            // Vowel/consonant balance: ideally ~40% vowels among the letters kept.
            if (letters >= 2)
            {
                double dev = System.Math.Abs(vowels - letters * 0.4);
                if (dev > 0.5) v -= (dev - 0.5) * 3.0;
            }
            return v;
        }

        /// <summary>
        /// Leave value with tile tracking: <see cref="LeaveValue"/>, adjusted (by
        /// <paramref name="track"/>) for which tiles are still unseen, and faded
        /// towards the endgame view (tiles kept only cost points) as the bag empties.
        /// </summary>
        private static double LeaveEquity(List<char> leave, int bagSize, int[] unseen, double track)
        {
            double v = LeaveValue(leave, bagSize);
            if (bagSize == 0 || leave.Count == 0) return v;

            if (track > 0)
            {
                int[] count = new int[27];
                int vowels = 0;
                for (int i = 0; i < leave.Count; i++)
                {
                    char ch = leave[i];
                    if (ch == '?') { count[26]++; continue; }
                    int k = ch - 'A';
                    if (k < 0 || k >= 26) continue;
                    count[k]++;
                    if (IsVowel(ch)) vowels++;
                }
                int q = 'Q' - 'A', u = 'U' - 'A';
                double adj = 0;
                // A U is worth keeping while the Q is still out; once it's gone, it's dead weight.
                if (count[u] > 0 && count[q] == 0) adj += unseen[q] > 0 ? 2.5 : -1.5;
                // A Q with no U or blank left anywhere is nearly unplayable.
                if (count[q] > 0 && count[u] == 0 && count[26] == 0)
                    adj += (unseen[u] == 0 && unseen[26] == 0) ? -8.0 : (unseen[u] >= 2 ? 1.0 : 0.0);

                // Vowel balance after the draw, using what's actually left to draw
                // (the static value assumes a typical bag).
                int draws = System.Math.Min(7 - leave.Count, bagSize);
                int unseenLetters = 0, unseenVowels = 0;
                for (int k = 0; k < 26; k++)
                {
                    unseenLetters += unseen[k];
                    if (IsVowel((char)('A' + k))) unseenVowels += unseen[k];
                }
                if (draws > 0 && unseenLetters > 0)
                {
                    const double ideal = 0.42;
                    double total = leave.Count + draws;
                    double uv = (double)unseenVowels / unseenLetters;
                    double devReal = System.Math.Abs(vowels + draws * uv - ideal * total);
                    double devTypical = System.Math.Abs(vowels + draws * ideal - ideal * total);
                    adj -= (devReal - devTypical) * 2.5;
                }
                v += track * adj;
            }

            // Pre-endgame: with few draws left, synergy matters less and heavy tiles
            // you may get stuck with matter more.
            if (bagSize < 7)
            {
                double heavy = 0;
                for (int i = 0; i < leave.Count; i++) heavy += ScrabbleData.Value(leave[i]);
                double f = bagSize / 7.0;
                v = v * f - heavy * 0.7 * (1.0 - f);
            }
            return v;
        }

        /// <summary>The rack left after playing a move (tiles not used).</summary>
        public static List<char> LeaveAfter(List<char> rack, Move m)
        {
            List<char> left = new List<char>(rack);
            m.RemoveFromRack(left);
            return left;
        }

        /// <summary>Rack indices to swap so the tiles kept have the best leave value.</summary>
        public static int[] BestExchange(List<char> rack)
        {
            int n = System.Math.Min(rack.Count, 7);
            int bestMask = 0;
            double bestVal = double.NegativeInfinity;
            List<char> keep = new List<char>(7);
            // Each mask bit = keep that tile. Keeping everything isn't an exchange.
            for (int mask = 0; mask < (1 << n) - 1; mask++)
            {
                keep.Clear();
                for (int i = 0; i < n; i++) if ((mask & (1 << i)) != 0) keep.Add(rack[i]);
                double val = LeaveValue(keep, 100);
                if (val > bestVal) { bestVal = val; bestMask = mask; }
            }
            List<int> swap = new List<int>(7);
            for (int i = 0; i < n; i++) if ((bestMask & (1 << i)) == 0) swap.Add(i);
            return swap.ToArray();
        }

        private static List<char> KeptAfterExchange(List<char> rack, int[] swap)
        {
            List<char> keep = new List<char>(rack.Count);
            for (int i = 0; i < rack.Count; i++)
                if (System.Array.IndexOf(swap, i) < 0) keep.Add(rack[i]);
            return keep;
        }

        // ------------------------------------------------------------------
        // Board defence
        // ------------------------------------------------------------------

        private static readonly int[] TwR = { 0, 0, 0, 7, 7, 14, 14, 14 };
        private static readonly int[] TwC = { 0, 7, 14, 0, 14, 0, 7, 14 };
        private const double TwOpenCost = 9.0;   // points: a newly-reachable triple word
        private const double TlVowelCost = 2.5;  // points: a vowel next to an open triple letter

        /// <summary>
        /// How much to care about defence, from the score: more when protecting a
        /// lead late in the game, less when behind (an open board is the way back).
        /// </summary>
        private static double DefenceMood(int spread, int bagSize)
        {
            if (bagSize >= 30) return 1.0;
            if (spread > 0) return 1.0 + System.Math.Min(spread, 100) / 100.0;
            if (spread < -30) return System.Math.Max(0.0, 1.0 - (-spread - 30) / 60.0);
            return 1.0;
        }

        /// <summary>Points of opportunity this move hands the opponent (heuristic).</summary>
        public static double DefencePenalty(Board board, Move m)
        {
            char[][] g = board.GridCopy();
            double before = 0, after = 0;
            for (int i = 0; i < TwR.Length; i++) before += TwHeat(g, TwR[i], TwC[i]);
            for (int i = 0; i < m.pr.Length; i++) g[m.pr[i]][m.pc[i]] = m.pl[i];
            for (int i = 0; i < TwR.Length; i++) after += TwHeat(g, TwR[i], TwC[i]);
            double pen = System.Math.Max(0.0, after - before) * TwOpenCost;

            // A vowel next to an open triple-letter square lets the opponent score a
            // heavy tile there twice (once in each direction).
            for (int i = 0; i < m.pr.Length; i++)
            {
                if (!IsVowel(m.pl[i]) || m.pb[i]) continue;
                int r = m.pr[i], c = m.pc[i];
                if (OpenTl(g, r - 1, c) || OpenTl(g, r + 1, c) || OpenTl(g, r, c - 1) || OpenTl(g, r, c + 1))
                    pen += TlVowelCost;
            }
            return pen;
        }

        private static bool OpenTl(char[][] g, int r, int c)
        {
            return In(r, c) && g[r][c] == (char)0 && ScrabbleData.PremiumAt(r, c) == 't';
        }

        /// <summary>0..1: how reachable an empty triple-word square is from tiles in its row/column.</summary>
        private static double TwHeat(char[][] g, int r, int c)
        {
            if (g[r][c] != (char)0) return 0;
            int nearest = 99;
            int[] dr = { 1, -1, 0, 0 }, dc = { 0, 0, 1, -1 };
            for (int k = 0; k < 4; k++)
            {
                for (int d = 1; d <= 7; d++)
                {
                    int rr = r + dr[k] * d, cc = c + dc[k] * d;
                    if (!In(rr, cc)) break;
                    if (g[rr][cc] != (char)0) { if (d < nearest) nearest = d; break; }
                }
            }
            return nearest > 7 ? 0 : (8 - nearest) / 7.0;
        }

        // ------------------------------------------------------------------
        // End of game
        // ------------------------------------------------------------------

        public static int RackValue(List<char> rack)
        {
            int v = 0;
            for (int i = 0; i < rack.Count; i++) v += ScrabbleData.Value(rack[i]);
            return v;
        }

        private static Board CloneWith(Board b, Move m)
        {
            Board nb = new Board();
            for (int r = 0; r < Board.N; r++)
                for (int c = 0; c < Board.N; c++)
                    if (!b.IsEmptyCell(r, c)) nb.SetCell(r, c, b.LetterAt(r, c), b.IsBlankAt(r, c));
            if (m != null) nb.Apply(m);
            return nb;
        }

        private System.Diagnostics.Stopwatch clock;
        private bool OverBudget { get { return clock != null && clock.ElapsedMilliseconds > LookaheadBudgetMs; } }

        /// <summary>
        /// Bag empty: the opponent's rack is exactly the unseen tiles, so search a
        /// few plies ahead (going out, the opponent going out, blocking, passing).
        /// Sets each candidate's equity to the expected spread gain. Returns false if
        /// there's nothing to search.
        /// </summary>
        private bool EvaluateEndgame(Board board, List<char> rack, int[] unseen, List<Cand> cands, Profile p)
        {
            List<char> opp = UnseenList(unseen);
            if (opp.Count == 0) return false;
            clock = System.Diagnostics.Stopwatch.StartNew();
            const int topWidth = 24;
            // Search the highest-scoring candidates and every going-out play; the
            // rest keep a cheap static estimate well below them.
            cands.Sort(delegate (Cand a, Cand b) { return b.m.score.CompareTo(a.m.score); });
            for (int i = 0; i < cands.Count; i++)
            {
                Cand c = cands[i];
                bool goesOut = c.leave.Count == 0;
                if ((i < topWidth || goesOut) && !OverBudget)
                    c.eq = PlyValue(board, c.m, c.leave, opp, p.endDepth);
                else if (i < topWidth || goesOut)
                    c.eq = c.m.score + (goesOut ? 2 * RackValue(opp) : Horizon(c.leave, opp));
                else
                    c.eq = c.m.score - RackValue(c.leave) * 2 - 30; // never searched; keep last
            }
            clock = null;
            return true;
        }

        /// <summary>Spread gain for the mover of playing m (leaving myLeft) against opp.</summary>
        private double PlyValue(Board board, Move m, List<char> myLeft, List<char> opp, int depth)
        {
            if (myLeft.Count == 0) return m.score + 2 * RackValue(opp);
            if (depth <= 1 || OverBudget) return m.score + Horizon(myLeft, opp);
            Board nb = CloneWith(board, m);
            return m.score - Search(nb, opp, myLeft, depth - 1, false);
        }

        /// <summary>Negamax: best spread gain for the player to move ("me").</summary>
        private double Search(Board board, List<char> me, List<char> opp, int depth, bool oppPassed)
        {
            // Passing: two passes in a row end the game (each loses their own tiles).
            double best = oppPassed
                ? RackValue(opp) - RackValue(me)
                : (depth <= 1 || OverBudget ? Horizon(me, opp) - 10 : -Search(board, opp, me, depth - 1, true));

            List<Move> moves = LegalMoves(board, me);
            if (moves.Count == 0) return best;
            moves.Sort(delegate (Move a, Move b) { return b.score.CompareTo(a.score); });
            int width = depth <= 1 ? moves.Count : 10;
            for (int i = 0; i < moves.Count; i++)
            {
                Move m = moves[i];
                bool goesOut = m.TilesPlaced() == me.Count;
                if (i >= width && !goesOut) continue;
                List<char> left = LeaveAfter(me, m);
                double v = PlyValue(board, m, left, opp, depth);
                if (v > best) best = v;
            }
            return best;
        }

        /// <summary>
        /// Static estimate when the search stops (opponent to move): whoever holds
        /// more points in unplayed tiles tends to lose them.
        /// </summary>
        private static double Horizon(List<char> myLeft, List<char> opp)
        {
            return RackValue(opp) - RackValue(myLeft);
        }

        /// <summary>
        /// Bag nearly empty (1–6 tiles): for the most promising plays, sample what
        /// the opponent might hold and what we'd draw, and score the opponent's best
        /// reply (including going out when we emptied the bag). Returns the
        /// evaluated candidates; equities become expected spread over two plies.
        /// </summary>
        private List<Cand> EvaluatePreEndgame(Board board, List<char> rack, int bagSize, int[] unseen,
            List<Cand> cands, Profile p)
        {
            List<char> pool = UnseenList(unseen);
            int oppCount = pool.Count - bagSize;
            if (oppCount <= 0) return cands;
            clock = System.Diagnostics.Stopwatch.StartNew();
            cands.Sort(delegate (Cand a, Cand b) { return b.eq.CompareTo(a.eq); });
            int k = System.Math.Min(10, cands.Count);
            List<Cand> top = cands.GetRange(0, k);
            int samples = p.preSamples;
            double[] sum = new double[k];
            int[] done = new int[k];
            char[] shuffled = pool.ToArray();
            for (int s = 0; s < samples && !OverBudget; s++)
            {
                // Deal: opponent rack = first oppCount, bag = the rest (in draw order).
                for (int i = shuffled.Length - 1; i > 0; i--)
                {
                    int j = rnd.Next(i + 1);
                    char t = shuffled[i]; shuffled[i] = shuffled[j]; shuffled[j] = t;
                }
                List<char> oppRack = new List<char>(oppCount);
                for (int i = 0; i < oppCount; i++) oppRack.Add(shuffled[i]);
                for (int c = 0; c < k; c++)
                {
                    if (c > 0 && OverBudget) break;
                    Cand cand = top[c];
                    int draw = System.Math.Min(cand.m.TilesPlaced(), bagSize);
                    List<char> mine = new List<char>(cand.leave);
                    for (int i = 0; i < draw; i++) mine.Add(shuffled[oppCount + i]);
                    int bagAfter = bagSize - draw;

                    Board nb = CloneWith(board, cand.m);
                    List<Move> replies = LegalMoves(nb, oppRack);
                    double oppBest = 0;
                    bool oppOut = false;
                    for (int i = 0; i < replies.Count; i++)
                    {
                        Move r = replies[i];
                        bool out_ = bagAfter == 0 && r.TilesPlaced() == oppRack.Count;
                        double v = r.score + (out_ ? 2 * RackValue(mine) : 0);
                        if (v > oppBest) { oppBest = v; oppOut = out_; }
                    }
                    double after = oppOut ? 0
                        : (bagAfter == 0 ? -RackValue(mine) : 0.5 * LeaveEquity(mine, bagAfter, unseen, p.track));
                    sum[c] += cand.m.score - oppBest + after;
                    done[c]++;
                }
            }
            clock = null;
            if (done[0] == 0) return cands;
            // Candidates the clock cut off mid-round keep the rounds they did get;
            // any never sampled are dropped (they'd be on a different scale).
            List<Cand> result = new List<Cand>(k);
            for (int c = 0; c < k; c++)
                if (done[c] > 0) { top[c].eq = sum[c] / done[c]; result.Add(top[c]); }
            return result;
        }
    }
}
