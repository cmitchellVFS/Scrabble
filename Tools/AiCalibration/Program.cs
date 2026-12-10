using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Shaderpark.Scrabble.Calibration
{
    /// <summary>
    /// Headless self-play for the Scrabble AI. Plays AI-vs-AI games with the game's
    /// own engine (Assets/Scripts/Engine), measures strength, and rebuilds the ELO
    /// table in Ai.SkillFor so rating gaps follow the Elo formula.
    ///
    ///   dotnet run -c Release -- match 1500 1900 [--games 300]
    ///   dotnet run -c Release -- validate [--games 300]
    ///   dotnet run -c Release -- calibrate [--games 300]
    ///   dotnet run -c Release -- fit results/calibration-*.csv
    ///   dotnet run -c Release -- endcheck [--games 100] [--elo 1200]
    /// </summary>
    public static class Program
    {
        private static Dict dict;
        private static int games = 300;
        private static int threads = Environment.ProcessorCount;
        private static int seed = 1;
        private static string root;

        public static int Main(string[] args)
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            List<string> pos = new List<string>();
            int eloOpt = 1200;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--games" && i + 1 < args.Length) games = int.Parse(args[++i]);
                else if (a == "--threads" && i + 1 < args.Length) threads = int.Parse(args[++i]);
                else if (a == "--seed" && i + 1 < args.Length) seed = int.Parse(args[++i]);
                else if (a == "--elo" && i + 1 < args.Length) eloOpt = int.Parse(args[++i]);
                else pos.Add(a);
            }
            if (pos.Count == 0) { Usage(); return 1; }

            root = FindProjectRoot();
            if (root == null)
            {
                Console.Error.WriteLine("Can't find Assets/StreamingAssets/words.txt above " + Directory.GetCurrentDirectory());
                return 1;
            }
            LoadData();

            switch (pos[0])
            {
                case "match":
                    if (pos.Count < 3) { Usage(); return 1; }
                    PrintMatch(Ai.SkillFor(int.Parse(pos[1])), Ai.SkillFor(int.Parse(pos[2])), pos[1] + " vs " + pos[2]);
                    return 0;
                case "validate": Validate(); return 0;
                case "calibrate": Calibrate(); return 0;
                case "fit":
                    if (pos.Count < 2) { Usage(); return 1; }
                    Fit(LoadResults(pos.Skip(1)));
                    return 0;
                case "endcheck": return EndCheck(eloOpt);
                default: Usage(); return 1;
            }
        }

        private static void Usage()
        {
            Console.WriteLine(@"Scrabble AI calibration (run from Tools/AiCalibration):

  dotnet run -c Release -- match <eloA> <eloB> [--games N]
      Play eloA vs eloB (sides alternate who starts) and report win rate,
      average score, bingos and thinking time.

  dotnet run -c Release -- validate [--games N]
      Play a standard set of rating gaps and compare each win rate with the
      Elo formula (400 points -> 9.1% for the lower rating, 200 -> 24%).

  dotnet run -c Release -- calibrate [--games N]
      Measure the AI at skills 0, 0.05, ..., 1 (neighbours plus some longer
      gaps), save the results to results/calibration-<time>.csv, fit an Elo
      curve, and print a new CalibElo table to paste into Ai.cs.

  dotnet run -c Release -- fit <results.csv> [more.csv ...]
      Re-fit from saved results (e.g. to combine several runs).

  dotnet run -c Release -- endcheck [--games N] [--elo E]
      Play games to the end and check the leftover-tile records (GameEnd).

Options: --threads N (default: all cores), --seed N.");
        }

        // ------------------------------------------------------------------
        // Setup
        // ------------------------------------------------------------------

        private static string FindProjectRoot()
        {
            foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            {
                DirectoryInfo d = new DirectoryInfo(start);
                while (d != null)
                {
                    if (File.Exists(Path.Combine(d.FullName, "Assets", "StreamingAssets", "words.txt"))) return d.FullName;
                    d = d.Parent;
                }
            }
            return null;
        }

        private static void LoadData()
        {
            string sa = Path.Combine(root, "Assets", "StreamingAssets");
            Stopwatch sw = Stopwatch.StartNew();
            dict = Dict.Build(File.ReadLines(Path.Combine(sa, "words.txt")).Select(s => s.Trim()).Where(s => s.Length > 0));
            string freq = Path.Combine(sa, "wordfreq.tsv");
            if (File.Exists(freq)) Ai.WordFreq = Ai.ParseWordFreq(File.ReadAllText(freq));
            else Console.WriteLine("(wordfreq.tsv not found: the AI's vocabulary won't be limited)");
            Console.WriteLine("Loaded " + dict.Size() + " words in " + sw.ElapsedMilliseconds + " ms. Threads: " + threads + ".");
        }

        // ------------------------------------------------------------------
        // Self-play
        // ------------------------------------------------------------------

        private sealed class MatchResult
        {
            public double skillA, skillB;
            public int games, winsA, ties, errors;
            public long scoreA, scoreB, bingosA, bingosB, movesA, movesB;
            public double msA, msB;
            public long maxMsA, maxMsB;
            public double WinRateA { get { return (winsA + 0.5 * ties) / Math.Max(1, games); } }
        }

        /// <summary>Plays n games between two skills (alternating who moves first), in parallel.</summary>
        private static MatchResult PlayMatch(double skillA, double skillB, int n, int seedBase)
        {
            MatchResult r = new MatchResult { skillA = skillA, skillB = skillB };
            object lk = new object();
            Parallel.For(0, n, new ParallelOptions { MaxDegreeOfParallelism = threads }, gi =>
            {
                bool aFirst = gi % 2 == 0;
                GameResult g = PlayGame(aFirst ? skillA : skillB, aFirst ? skillB : skillA, seedBase * 100003 + gi);
                lock (lk)
                {
                    r.games++;
                    int sa = aFirst ? g.score0 : g.score1, sb = aFirst ? g.score1 : g.score0;
                    if (sa > sb) r.winsA++; else if (sa == sb) r.ties++;
                    r.scoreA += sa; r.scoreB += sb;
                    r.bingosA += aFirst ? g.bingos0 : g.bingos1; r.bingosB += aFirst ? g.bingos1 : g.bingos0;
                    r.movesA += aFirst ? g.moves0 : g.moves1; r.movesB += aFirst ? g.moves1 : g.moves0;
                    r.msA += aFirst ? g.ms0 : g.ms1; r.msB += aFirst ? g.ms1 : g.ms0;
                    r.maxMsA = Math.Max(r.maxMsA, aFirst ? g.maxMs0 : g.maxMs1);
                    r.maxMsB = Math.Max(r.maxMsB, aFirst ? g.maxMs1 : g.maxMs0);
                    r.errors += g.errors;
                }
            });
            return r;
        }

        private struct GameResult
        {
            public int score0, score1, bingos0, bingos1, moves0, moves1, errors;
            public double ms0, ms1;
            public long maxMs0, maxMs1;
            public GameEnd end;
        }

        /// <summary>
        /// One full game using the real rules in Game: side 0 plays through the
        /// human API (moves validated like a player's), side 1 through the AI API.
        /// </summary>
        private static GameResult PlayGame(double skill0, double skill1, int gameSeed)
        {
            GameResult r = new GameResult();
            Game g = new Game(dict, 0, gameSeed);
            Ai ai0 = new Ai(dict, new Random(gameSeed ^ 0x5bd1e995));
            Ai ai1 = new Ai(dict, new Random(gameSeed ^ 0x27d4eb2d));
            Stopwatch sw = new Stopwatch();
            int guard = 0;
            while (!g.over && guard++ < 300)
            {
                if (g.humanTurn)
                {
                    sw.Restart();
                    Move m = ai0.ChooseMoveAtSkill(g.board, g.humanRack, g.BagSize(), skill0, g.humanScore - g.aiScore);
                    sw.Stop();
                    r.ms0 += sw.Elapsed.TotalMilliseconds; r.maxMs0 = Math.Max(r.maxMs0, sw.ElapsedMilliseconds); r.moves0++;
                    if (m.type == Move.PASS) g.PassHuman();
                    else if (m.type == Move.EXCHANGE)
                    {
                        if (!g.ExchangeHuman(m.exchange)) { r.errors++; g.PassHuman(); }
                    }
                    else
                    {
                        // Submit placements only, as the UI does.
                        Board.Validation v = g.TrySubmitHuman(new Move { pr = m.pr, pc = m.pc, pl = m.pl, pb = m.pb });
                        if (!v.ok) { r.errors++; Console.Error.WriteLine("Invalid move (" + v.error + "): " + m.word); g.PassHuman(); }
                        else if (m.TilesPlaced() == 7) r.bingos0++;
                    }
                }
                else
                {
                    sw.Restart();
                    Move m = ai1.ChooseMoveAtSkill(g.board, g.aiRack, g.BagSize(), skill1, g.aiScore - g.humanScore);
                    sw.Stop();
                    r.ms1 += sw.Elapsed.TotalMilliseconds; r.maxMs1 = Math.Max(r.maxMs1, sw.ElapsedMilliseconds); r.moves1++;
                    if (m.type == Move.NORMAL)
                    {
                        Board.Validation v = g.board.ValidateHuman(new Move { pr = m.pr, pc = m.pc, pl = m.pl, pb = m.pb }, dict);
                        if (!v.ok) { r.errors++; Console.Error.WriteLine("Invalid move (" + v.error + "): " + m.word); }
                        if (m.TilesPlaced() == 7) r.bingos1++;
                    }
                    g.CommitAiMove(m);
                }
            }
            if (!g.over) r.errors++;
            r.score0 = g.humanScore;
            r.score1 = g.aiScore;
            r.end = g.end;
            return r;
        }

        private static void PrintMatch(double skillA, double skillB, string label)
        {
            Stopwatch sw = Stopwatch.StartNew();
            MatchResult r = PlayMatch(skillA, skillB, games, seed);
            Console.WriteLine(Describe(r, label) + "  [" + sw.Elapsed.TotalSeconds.ToString("0") + " s]");
        }

        private static string Describe(MatchResult r, string label)
        {
            double n = Math.Max(1, r.games);
            return string.Format(CultureInfo.InvariantCulture,
                "{0}: n={1} winA={2:P1} score {3:0}-{4:0} bingos {5:0.00}-{6:0.00} ms/move {7:0}-{8:0} (max {9}-{10}){11}",
                label, r.games, r.WinRateA, r.scoreA / n, r.scoreB / n, r.bingosA / n, r.bingosB / n,
                r.msA / Math.Max(1, r.movesA), r.msB / Math.Max(1, r.movesB), r.maxMsA, r.maxMsB,
                r.errors > 0 ? "  ERRORS=" + r.errors : "");
        }

        // ------------------------------------------------------------------
        // validate
        // ------------------------------------------------------------------

        private static void Validate()
        {
            int[][] pairs = {
                new[] { 300, 700 }, new[] { 700, 1100 }, new[] { 1100, 1500 }, new[] { 1300, 1500 },
                new[] { 1500, 1900 }, new[] { 1700, 2100 }, new[] { 1900, 2100 } };
            Console.WriteLine("Win rate of the LOWER rating vs the Elo formula. With " + games +
                " games, expect roughly ±" + (100 * 1.96 * Math.Sqrt(0.09 * 0.91 / games)).ToString("0.0") +
                " points of noise on a 9% result.");
            foreach (int[] p in pairs)
            {
                Stopwatch sw = Stopwatch.StartNew();
                MatchResult r = PlayMatch(Ai.SkillFor(p[0]), Ai.SkillFor(p[1]), games, seed);
                double expected = 1.0 / (1.0 + Math.Pow(10, (p[1] - p[0]) / 400.0));
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "  {0,4} vs {1,4}: {2,6:P1}  (Elo: {3,6:P1})   score {4:0}-{5:0}   [{6:0} s]{7}",
                    p[0], p[1], r.WinRateA, expected, r.scoreA / (double)r.games, r.scoreB / (double)r.games,
                    sw.Elapsed.TotalSeconds, r.errors > 0 ? "  ERRORS=" + r.errors : ""));
            }
        }

        // ------------------------------------------------------------------
        // calibrate + fit
        // ------------------------------------------------------------------

        private const int Nodes = 20; // skill grid 0, 0.05, ..., 1

        private sealed class Obs { public double a, b, winA; public int n; }

        private static void Calibrate()
        {
            List<double[]> pairs = new List<double[]>();
            for (int i = 0; i < Nodes; i++) pairs.Add(new[] { i / (double)Nodes, (i + 1) / (double)Nodes });
            // A few longer gaps tie the chain together and limit drift from noise.
            for (int i = 0; i + 4 <= Nodes; i += 4) pairs.Add(new[] { i / (double)Nodes, (i + 4) / (double)Nodes });

            string dir = Path.Combine(root, "Tools", "AiCalibration", "results");
            Directory.CreateDirectory(dir);
            string csv = Path.Combine(dir, "calibration-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv");
            File.WriteAllText(csv, "skillA,skillB,games,winRateA\n");
            Console.WriteLine("Calibrating: " + pairs.Count + " pairs x " + games + " games. Results -> " + csv);
            Console.WriteLine("(Higher skills think longer; the last pairs take the most time.)");

            List<Obs> obs = new List<Obs>();
            int k = 0;
            foreach (double[] p in pairs)
            {
                Stopwatch sw = Stopwatch.StartNew();
                MatchResult r = PlayMatch(p[0], p[1], games, seed + k++);
                obs.Add(new Obs { a = p[0], b = p[1], n = r.games, winA = r.WinRateA });
                File.AppendAllText(csv, string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3}\n", p[0], p[1], r.games, r.WinRateA));
                Console.WriteLine(Describe(r, string.Format(CultureInfo.InvariantCulture, "  skill {0:0.00} vs {1:0.00}", p[0], p[1])) +
                    "  [" + sw.Elapsed.TotalSeconds.ToString("0") + " s]");
            }
            Fit(obs);
        }

        private static List<Obs> LoadResults(IEnumerable<string> files)
        {
            List<Obs> obs = new List<Obs>();
            foreach (string f in files)
            {
                foreach (string line in File.ReadLines(f).Skip(1))
                {
                    string[] c = line.Split(',');
                    if (c.Length < 4) continue;
                    obs.Add(new Obs
                    {
                        a = double.Parse(c[0], CultureInfo.InvariantCulture),
                        b = double.Parse(c[1], CultureInfo.InvariantCulture),
                        n = int.Parse(c[2], CultureInfo.InvariantCulture),
                        winA = double.Parse(c[3], CultureInfo.InvariantCulture)
                    });
                }
            }
            Console.WriteLine("Loaded " + obs.Count + " match results.");
            return obs;
        }

        /// <summary>Interpolation weights of skill s on the node grid (rating is piecewise linear).</summary>
        private static double[] Weights(double s)
        {
            double[] w = new double[Nodes + 1];
            double x = Math.Max(0, Math.Min(1, s)) * Nodes;
            int i = Math.Min((int)x, Nodes - 1);
            double f = x - i;
            w[i] += 1 - f;
            w[i + 1] += f;
            return w;
        }

        /// <summary>
        /// Fits a rating to every grid skill by maximum likelihood under the Elo model
        /// (P(A wins) = 1 / (1 + 10^((Rb - Ra) / 400))), with a light smoothness prior,
        /// then anchors skill 1 at 2100 and prints the CalibElo table for Ai.cs.
        /// </summary>
        private static void Fit(List<Obs> obs)
        {
            if (obs.Count == 0) { Console.WriteLine("No results to fit."); return; }
            const double lambda = 0.002;           // smoothness (second differences), as in the original fit
            double kk = Math.Log(10) / 400.0;
            int m = Nodes;                          // unknowns R[1..Nodes]; R[0] = 0
            double[] R = new double[Nodes + 1];
            for (int i = 0; i <= Nodes; i++) R[i] = 2000.0 * i / Nodes;

            for (int iter = 0; iter < 100; iter++)
            {
                double[] grad = new double[Nodes + 1];
                double[,] hess = new double[Nodes + 1, Nodes + 1];
                foreach (Obs o in obs)
                {
                    double[] g = Weights(o.a), gb = Weights(o.b);
                    for (int i = 0; i <= Nodes; i++) g[i] -= gb[i];
                    double d = 0;
                    for (int i = 0; i <= Nodes; i++) d += g[i] * R[i];
                    double p = 1.0 / (1.0 + Math.Exp(-kk * d));
                    double gd = o.n * (o.winA - p) * kk;
                    double hd = -o.n * p * (1 - p) * kk * kk;
                    for (int i = 0; i <= Nodes; i++)
                    {
                        if (g[i] == 0) continue;
                        grad[i] += gd * g[i];
                        for (int j = 0; j <= Nodes; j++) if (g[j] != 0) hess[i, j] += hd * g[i] * g[j];
                    }
                }
                for (int i = 1; i < Nodes; i++)
                {
                    double sd = R[i - 1] - 2 * R[i] + R[i + 1];
                    int[] idx = { i - 1, i, i + 1 };
                    double[] c = { 1, -2, 1 };
                    for (int a = 0; a < 3; a++)
                    {
                        grad[idx[a]] -= 2 * lambda * sd * c[a];
                        for (int b = 0; b < 3; b++) hess[idx[a], idx[b]] -= 2 * lambda * c[a] * c[b];
                    }
                }
                // Newton step on R[1..Nodes] (R[0] fixed): solve H * step = grad.
                double[,] A = new double[m, m + 1];
                for (int i = 0; i < m; i++)
                {
                    for (int j = 0; j < m; j++) A[i, j] = hess[i + 1, j + 1];
                    A[i, m] = grad[i + 1];
                }
                double[] step = Solve(A, m);
                if (step == null) { Console.WriteLine("Fit failed (singular system): add more results."); return; }
                double maxStep = 0;
                for (int i = 0; i < m; i++)
                {
                    double st = Math.Max(-300, Math.Min(300, step[i]));
                    R[i + 1] -= st;
                    maxStep = Math.Max(maxStep, Math.Abs(st));
                }
                if (maxStep < 1e-4) break;
            }

            double[] E = new double[Nodes + 1];
            for (int i = 0; i <= Nodes; i++) E[i] = 2100 - (R[Nodes] - R[i]);
            bool monotonic = true;
            for (int i = 1; i <= Nodes; i++) if (E[i] <= E[i - 1]) monotonic = false;

            Console.WriteLine();
            Console.WriteLine("Fitted strength span: " + R[Nodes].ToString("0") + " Elo from skill 0 to skill 1.");
            Console.WriteLine("Fit vs observed (win rate of the first skill):");
            foreach (Obs o in obs)
            {
                double[] g = Weights(o.a), gb = Weights(o.b);
                double d = 0;
                for (int i = 0; i <= Nodes; i++) d += (g[i] - gb[i]) * R[i];
                double p = 1.0 / (1.0 + Math.Pow(10, -d / 400.0));
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "  {0:0.00} vs {1:0.00}: observed {2,6:P1}  fit {3,6:P1}{4}",
                    o.a, o.b, o.winA, p, Math.Abs(p - o.winA) > 0.06 ? "   <- noisy or uneven; consider more games" : ""));
            }
            if (!monotonic)
                Console.WriteLine("\nWARNING: the fitted table isn't increasing. Re-run with more --games before using it.");

            StringBuilder sb = new StringBuilder();
            sb.Append("\nPaste into Assets/Scripts/Engine/Ai.cs (replacing CalibElo):\n\n");
            sb.Append("        private static readonly double[] CalibElo = {\n            ");
            for (int i = 0; i <= Nodes; i++)
            {
                sb.Append(Math.Round(E[i]).ToString(CultureInfo.InvariantCulture));
                if (i < Nodes) sb.Append(i == 10 ? ",\n            " : ", ");
            }
            sb.Append(" };\n");
            Console.WriteLine(sb.ToString());
        }

        /// <summary>Gaussian elimination with partial pivoting on an augmented n x (n+1) matrix.</summary>
        private static double[] Solve(double[,] A, int n)
        {
            for (int col = 0; col < n; col++)
            {
                int piv = col;
                for (int r = col + 1; r < n; r++) if (Math.Abs(A[r, col]) > Math.Abs(A[piv, col])) piv = r;
                if (Math.Abs(A[piv, col]) < 1e-12) return null;
                if (piv != col)
                    for (int c = col; c <= n; c++) { double t = A[col, c]; A[col, c] = A[piv, c]; A[piv, c] = t; }
                for (int r = col + 1; r < n; r++)
                {
                    double f = A[r, col] / A[col, col];
                    for (int c = col; c <= n; c++) A[r, c] -= f * A[col, c];
                }
            }
            double[] x = new double[n];
            for (int r = n - 1; r >= 0; r--)
            {
                double s = A[r, n];
                for (int c = r + 1; c < n; c++) s -= A[r, c] * x[c];
                x[r] = s / A[r, r];
            }
            return x;
        }

        // ------------------------------------------------------------------
        // endcheck
        // ------------------------------------------------------------------

        private static int EndCheck(int elo)
        {
            double skill = Ai.SkillFor(elo);
            int outs = 0, stalls = 0, bad = 0;
            for (int gi = 0; gi < games; gi++)
            {
                GameResult r = PlayGame(skill, skill, seed * 7919 + gi);
                GameEnd e = r.end;
                GameEnd rt = GameEnd.Unpack(e == null ? "" : e.Pack());
                bool ok = e != null && rt != null && rt.Pack() == e.Pack();
                if (ok && e.reason == GameEnd.WentOut)
                {
                    outs++;
                    int o = e.outSide, x = 1 - o;
                    ok = e.left[o] == "" && e.adjust[o] == ScrabbleData.RackValue(new List<char>(e.left[x])) && e.adjust[x] == -e.adjust[o];
                }
                else if (ok && e.reason == GameEnd.Stalled)
                {
                    stalls++;
                    ok = e.adjust[0] == -ScrabbleData.RackValue(new List<char>(e.left[0])) && e.adjust[1] == -ScrabbleData.RackValue(new List<char>(e.left[1]));
                }
                else ok = false;
                if (!ok) { bad++; Console.WriteLine("BAD game " + gi + ": " + (e == null ? "no end record" : e.Pack())); }
            }
            Console.WriteLine("endcheck at " + elo + ": " + games + " games, went out " + outs + ", stalled " + stalls + ", bad " + bad);
            return bad == 0 ? 0 : 2;
        }
    }
}
