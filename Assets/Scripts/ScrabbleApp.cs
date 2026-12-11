using System.Collections;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;
using Shaderpark.Scrabble;

/// <summary>
/// Self-contained IMGUI front-end for the Scrabble engine. Bootstraps itself
/// (no scene wiring required), renders the whole game with OnGUI, runs the AI on
/// a background thread, animates AI tiles dropping in, shows word definitions,
/// and saves/resumes a single in-progress game.
/// </summary>
public class ScrabbleApp : MonoBehaviour
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Boot()
    {
        if (FindAnyObjectByType<ScrabbleApp>() != null) return;
        GameObject go = new GameObject("ScrabbleApp");
        go.AddComponent<ScrabbleApp>();
        DontDestroyOnLoad(go);
    }

    private enum ScreenState { Loading, Start, MpLobby, Playing }

    // Colours (ARGB hex).
    private static readonly Color BG = Hex(0xFF0E1623);
    private static readonly Color CARD = Hex(0xFF16223A);
    private static readonly Color TEXT = Hex(0xFFE6ECF7);
    private static readonly Color MUTED = Hex(0xFF8FA0BF);
    private static readonly Color ACCENT = Hex(0xFF43B581);
    private static readonly Color TILE = Hex(0xFFE8D6A6);
    private static readonly Color TILE_BLANK = Hex(0xFFD8C79A);
    private static readonly Color TILE_TEXT = Hex(0xFF20140A);

    private ScreenState screen = ScreenState.Loading;
    private string loadStatus = "Loading…";

    private Dict dict;
    private Dictionary<string, string> defs;

    private Game game;
    private int elo = 1000;
    private string eloInput = "1000";

    // Provisional placement state.
    private char[,] provChar;
    private bool[,] provBlank;
    private List<int[]> provList;      // {r, c, rackIndex}
    private HashSet<int> usedIdx;
    private int selectedRack = -1;
    private bool exchangeMode;
    private HashSet<int> exchangeSel;
    private bool busy;
    private string toast = "";
    private float toastUntil;

    // Blank chooser.
    private bool showBlank;
    private int blankR, blankC, blankRackIdx;

    // Definition overlay.
    private bool showDef;
    private string defText = "";

    // Played-words log overlay. Single-player history is authoritative in
    // Game.plays (saved with the game and restored on resume); multiplayer has
    // no persisted Game, so it is reconstructed from the synced last-event line
    // into mpPlayHistory. ActivePlayHistory() picks the right one.
    private bool showHistory;
    private readonly List<string> mpPlayHistory = new List<string>();
    private static readonly List<string> emptyHistory = new List<string>();
    private string lastCapturedEvent = "";
    private Vector2 historyScroll;

    // Drag-to-place. dragRackIdx is the rack tile currently held (-1 = none);
    // dragMoved distinguishes a drag from a plain click, so both the existing
    // tap-to-select/tap-to-place flow and the new drag flow work together.
    // Board/rack geometry is captured while drawing so the pointer can be
    // hit-tested against squares and tiles from the event handler.
    private int dragRackIdx = -1;              // >= 0 while dragging a rack tile
    private int dragBoardR = -1, dragBoardC = -1; // >= 0 while dragging a provisional board tile
    private bool dragMoved;
    private Vector2 dragPos;
    private Vector2 dragStart;                  // pointer-down anchor, for the touch drag threshold
    private int dragControlId;
    // Touch fingers jitter a few pixels during a tap, which would otherwise flip
    // a tap into a (usually cancelled) drag. Require this much travel from the
    // press point, in virtual-canvas units (~standard touch slop at 1080 wide),
    // before a press is treated as a drag. Mice don't move on a click, so this
    // is invisible to mouse input.
    private const float DragThreshold = 24f;
    private float geoBoardX, geoBoardY, geoCell;
    private float geoRackX0, geoRackTop, geoRackSize, geoRackGap;
    private int geoRackCount;

    // Quit confirmation (PC only, triggered by Esc).
    private bool showQuitConfirm;

    // End-of-game leftover-tile reveal: shown once the game is over and before
    // the result panel, so the points moved by tiles left on the racks are clear.
    private bool endRevealDone;
    private float overSeenAt = -1f; // when this client first saw the game end (online: waits for the end details)
    private const float EndInfoWait = 1.5f;

    // Multiplayer (Coherence). "Host" runs the authoritative PvpGame locally;
    // "Guest" only renders synced state and its own privately-delivered rack.
    private bool multiplayer;
    private NetworkSession netSession;
    private ScrabbleNetworkMatch net;
    private string roomCodeInput = "";
    private readonly Board netGuestBoard = new Board();
    private bool netAwaitingResult;
    private int netLastErrorSeq;
    // Connection-lost state: latched once the room/match/opponent is gone, so
    // the game shows a clear message instead of drawing against a dead match.
    private bool netLost;
    private string netLostReason = "";
    private float netTroubleSince = -1f;
    private const float NetLostGrace = 2f; // ride out brief hiccups before declaring it lost

    // Background load.
    private volatile bool loadDone;
    private Dict loadedDict;
    private Dictionary<string, string> loadedDefs;

    // AI turn + animation.
    private volatile bool aiReady;
    private Move aiPendingMove;
    private bool animating;
    private float animStart;
    private float animTotal;
    private List<float[]> animTiles;   // {r, c, letterCode, blank?1:0, delay}

    // Scoring reveal (single-player). Purely presentational -- the score is
    // already committed; these timed popups walk the breakdown: letter values,
    // then DL/TL letter bonuses, then DW/TW word multipliers, then bingo.
    private bool scoreAnimActive;
    private float scoreAnimStart, scoreAnimDur;
    private System.Action scoreThen;
    private List<ScorePop> scorePops;
    private const float PopLife = 0.8f;

    private struct ScorePop
    {
        public float t;      // seconds from the reveal start when this pop appears
        public int r, c;     // board cell; r < 0 means the centred bingo banner
        public string text;  // "+3", "DL ×2", "WORD ×3", "BINGO +50"
        public int kind;     // 0 base, 1 letter-mult, 2 word-mult, 3 bingo
        public int running;  // running move total once this pop has appeared
    }

    // Extra reveal state driving the header count-up, the board focus/dim,
    // the per-word labels, tap-to-skip, and the bingo celebration.
    private int scoreAnimMoveTotal;        // full points of the move being revealed
    private bool scoreAnimByHuman;         // true = count up "You", false = "AI"
    private float scoreAnimBingoT = -1f;   // reveal-time the bingo banner fires (<0 = none)
    private bool scoreAnimSkip;            // set by a tap to fast-forward the reveal
    private bool[,] scoreAnimMask;         // 15x15: true where a tile is part of a scored word
    private List<RevealWord> revealWords;  // per-word label + timing

    private struct RevealWord
    {
        public float startT;   // reveal-time this word begins scoring
        public int subtotal;   // this word's point contribution
        public string word;    // the word text, for the on-board label
        public int topR, botR; // top/bottom rows spanned (for label placement)
        public int midC;       // centre column, for horizontal label centring
    }

    private const string SAVE_FILE = "savegame.dat";

    // Virtual portrait canvas the whole UI is laid out against. Scaled+letterboxed
    // to fit the real window so the layout (hand-tuned for a phone's portrait
    // aspect ratio) always fits on screen, including wide PC/desktop windows.
    private const float VW = 1080f;
    private const float VH = 2340f;

    // Adaptive frame rate. This is a static IMGUI board game, so rendering the
    // whole screen at 60fps while nothing moves is the main battery drain.
    private const int FpsInteractive = 60;    // animations, dragging, active touch
    private const int FpsMultiplayerIdle = 30; // opponent's turn: keep sync responsive
    private const int FpsIdle = 15;            // single-player, nothing happening
    private bool appPaused;

    private void Awake()
    {
        Application.targetFrameRate = FpsInteractive;
        Screen.orientation = ScreenOrientation.Portrait;
        Camera cam = gameObject.AddComponent<Camera>();
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = BG;
        cam.cullingMask = 0; // nothing to render; OnGUI draws everything
    }

    private void Start()
    {
        StartCoroutine(LoadAssets());
    }

    // Pick a frame rate from the current state: full speed while something is
    // moving or the finger is down, a modest floor while networked (so incoming
    // sync isn't sluggish), and low when idle. Input events still force IMGUI
    // repaints regardless, so taps stay responsive even at the idle rate.
    private void ApplyFrameRate()
    {
        int fps;
        if (appPaused)
        {
            fps = 1;
        }
        else
        {
            bool touching = Input.touchCount > 0 || Input.GetMouseButton(0);
            // Menus (start screen, online lobby) have nothing animating, so they
            // idle like the board does -- except while a text field (ELO, room
            // code) has focus, so typing stays responsive. Loading stays fast.
            bool menuActive = screen == ScreenState.Loading ||
                (screen != ScreenState.Playing && GUIUtility.keyboardControl != 0);
            bool interactive = touching || animating || scoreAnimActive || dragMoved
                || toast.Length > 0 || menuActive
                || (netSession != null && netSession.IsConnecting);
            if (interactive) fps = FpsInteractive;
            else if (multiplayer) fps = FpsMultiplayerIdle;
            else fps = FpsIdle;
        }
        if (Application.targetFrameRate != fps) Application.targetFrameRate = fps;
    }

    // ------------------------------------------------------------------
    // Asset loading
    // ------------------------------------------------------------------

    private IEnumerator LoadAssets()
    {
        loadStatus = "Loading word list…";
        string wordsText = null, defsText = null, freqText = null;
        yield return DownloadText("words.txt", (s) => wordsText = s);
        loadStatus = "Loading definitions…";
        yield return DownloadText("defs.tsv", (s) => defsText = s);
        // Word commonness, used to limit a low-ELO AI to words a beginner knows.
        // Optional: if missing, the AI simply isn't vocabulary-limited.
        yield return DownloadText("wordfreq.tsv", (s) => freqText = s);

        if (wordsText == null)
        {
            loadStatus = "Failed to load word list.";
            yield break;
        }

        loadStatus = "Building dictionary…";
        loadDone = false;
        string wt = wordsText, dt = defsText, ft = freqText;
        System.Threading.Thread t = new System.Threading.Thread(() =>
        {
            loadedDict = Dict.Build(wt.Split('\n'));
            loadedDefs = ParseDefs(dt);
            if (ft != null) Ai.WordFreq = Ai.ParseWordFreq(ft);
            loadDone = true; // volatile write publishes the two fields above
        });
        t.IsBackground = true;
        t.Start();
        while (!loadDone) yield return null;

        dict = loadedDict;
        defs = loadedDefs;
        screen = ScreenState.Start;
    }

    private IEnumerator DownloadText(string name, System.Action<string> onDone)
    {
        string path = System.IO.Path.Combine(Application.streamingAssetsPath, name);
        string url = path.Contains("://") ? path : "file://" + path;
        using (UnityWebRequest req = UnityWebRequest.Get(url))
        {
            yield return req.SendWebRequest();
#if UNITY_2020_1_OR_NEWER
            bool ok = req.result == UnityWebRequest.Result.Success;
#else
            bool ok = !req.isNetworkError && !req.isHttpError;
#endif
            onDone(ok ? req.downloadHandler.text : null);
        }
    }

    private static Dictionary<string, string> ParseDefs(string text)
    {
        Dictionary<string, string> d = new Dictionary<string, string>();
        if (text == null) return d;
        string[] lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            int t = line.IndexOf('\t');
            if (t > 0)
            {
                string key = line.Substring(0, t);
                // TrimEnd: tolerate CRLF line endings (git autocrlf on Windows).
                if (!d.ContainsKey(key)) d[key] = line.Substring(t + 1).TrimEnd('\r');
            }
        }
        return d;
    }

    // ------------------------------------------------------------------
    // Update: AI turn driving + animation
    // ------------------------------------------------------------------

    private void Update()
    {
        if (toast.Length > 0 && Time.unscaledTime > toastUntil) toast = "";
        ApplyFrameRate(); // before any early return below, so it always runs
        ApplySleepTimeout();
        if (screen == ScreenState.Playing && overSeenAt < 0f && GameIsOver()) overSeenAt = Time.unscaledTime;

#if UNITY_STANDALONE || UNITY_EDITOR
        if (Input.GetKeyDown(KeyCode.Escape))
        {
            if (showQuitConfirm) showQuitConfirm = false;
            else if (showHistory) showHistory = false;
            else if (!showBlank && !showDef) showQuitConfirm = true;
        }
#endif

        // While the scoring reveal plays, freeze the turn machinery so the AI
        // doesn't start (or the game doesn't end) until the player has seen it.
        if (scoreAnimActive)
        {
            if (scoreAnimSkip || Time.time - scoreAnimStart >= scoreAnimDur)
            {
                scoreAnimActive = false;
                scoreAnimSkip = false;
                System.Action then = scoreThen; scoreThen = null;
                busy = false;
                if (then != null) then();
            }
            return;
        }

        if (multiplayer) UpdateMultiplayer();
        CaptureHistory();

        if (aiReady && !animating)
        {
            aiReady = false;
            Move m = aiPendingMove;
            if (m != null && m.type == Move.NORMAL && m.TilesPlaced() > 0)
            {
                BeginAiAnimation(m);
            }
            else
            {
                CommitAi(m);
            }
        }

        if (animating && Time.time - animStart >= animTotal)
        {
            animating = false;
            CommitAi(aiPendingMove);
        }
    }

    private void UpdateMultiplayer()
    {
        CheckNetLost();
        if (net == null && netSession != null) net = netSession.Match;
        if (net == null) return;

        if (NetIsHost && !net.matchStarted && net.GuestConnected)
        {
            net.HostStartMatch(dict, System.DateTime.Now.Ticks);
        }

        if (net.matchStarted && screen == ScreenState.MpLobby)
        {
            InitUiState();
            ResetNetLost();
            screen = ScreenState.Playing;
        }

        if (netAwaitingResult)
        {
            if (net.errorSeq != netLastErrorSeq)
            {
                netLastErrorSeq = net.errorSeq;
                netAwaitingResult = false;
                Toast(net.lastError);
            }
            else if (!ActiveMyTurn() || ActiveOver())
            {
                netAwaitingResult = false;
                RecallAll();
            }
        }

        busy = !ActiveMyTurn() || netAwaitingResult;
    }

    // Single-player history is recorded authoritatively in Game.plays; only the
    // multiplayer log needs rebuilding from the synced last-event line. Passes
    // and exchanges never contain "played", so they are skipped.
    private void CaptureHistory()
    {
        if (!multiplayer || screen != ScreenState.Playing || net == null) return;
        string ev = ActiveLastEvent();
        if (ev == lastCapturedEvent) return;
        lastCapturedEvent = ev;
        if (!string.IsNullOrEmpty(ev) && ev.Contains("played")) mpPlayHistory.Add(ev);
    }

    private void BeginAiAnimation(Move m)
    {
        animTiles = new List<float[]>();
        for (int i = 0; i < m.pr.Length; i++)
        {
            animTiles.Add(new float[] { m.pr[i], m.pc[i], m.pl[i], m.pb[i] ? 1 : 0, i * 0.11f });
        }
        animStart = Time.time;
        animTotal = (m.pr.Length - 1) * 0.11f + 0.42f;
        animating = true;
    }

    private void CommitAi(Move m)
    {
        bool scored = m != null && m.type == Move.NORMAL && m.TilesPlaced() > 0;
        game.CommitAiMove(m);
        SaveGame();
        if (scored)
        {
            Board.ScoreBreakdown bd = game.board.Explain(m);
            if (bd.Total() > 0) { StartScoreAnim(bd, FinishAiTurn, false); return; }
        }
        FinishAiTurn();
    }

    private void FinishAiTurn()
    {
        busy = false;
        if (!game.over && !game.humanTurn) game.humanTurn = true;
    }

    // Builds the timed popup sequence for a move's score and starts the reveal.
    // The running total climbs stage by stage and ends exactly on bd.Total().
    private void StartScoreAnim(Board.ScoreBreakdown bd, System.Action then, bool byHuman)
    {
        scorePops = new List<ScorePop>();
        revealWords = new List<RevealWord>();
        scoreAnimMask = new bool[15, 15];
        scoreAnimMoveTotal = bd.Total();
        scoreAnimByHuman = byHuman;
        scoreAnimBingoT = -1f;
        scoreAnimSkip = false;
        float t = 0.3f;
        int running = 0;
        for (int wi = 0; wi < bd.words.Count; wi++)
        {
            Board.WordScore w = bd.words[wi];
            float wStart = t;
            // Collect this word's cells (for the board focus mask) and its text
            // (for the on-board "WORD +N" label that calls out cross-words).
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            int topR = 14, botR = 0;
            for (int i = 0; i < w.letters.Count; i++)
            {
                Board.LetterScore l = w.letters[i];
                if (l.r >= 0 && l.r < 15 && l.c >= 0 && l.c < 15) scoreAnimMask[l.r, l.c] = true;
                if (l.r < topR) topR = l.r;
                if (l.r > botR) botR = l.r;
                char wch = ActiveBoard().LetterAt(l.r, l.c);
                if (wch != (char)0) sb.Append(wch);
            }
            // 1) base letter values, tile by tile
            for (int i = 0; i < w.letters.Count; i++)
            {
                Board.LetterScore l = w.letters[i];
                if (l.baseVal <= 0) continue;
                running += l.baseVal;
                scorePops.Add(NewPop(t, l.r, l.c, "+" + l.baseVal, 0, running));
                t += 0.16f;
            }
            // 2) DL/TL letter bonuses on newly-placed tiles
            bool anyLetterMult = false;
            for (int i = 0; i < w.letters.Count; i++)
            {
                Board.LetterScore l = w.letters[i];
                if (!l.isNew || l.letterMult <= 1 || l.baseVal <= 0) continue;
                if (!anyLetterMult) { t += 0.3f; anyLetterMult = true; }
                running += l.baseVal * (l.letterMult - 1);
                scorePops.Add(NewPop(t, l.r, l.c, l.letterMult == 2 ? "DL ×2" : "TL ×3", 1, running));
                t += 0.24f;
            }
            // 3) DW/TW word multiplier
            if (w.wordMult > 1)
            {
                t += 0.34f;
                running += w.LetterSum() * (w.wordMult - 1);
                Board.LetterScore mid = w.letters[w.letters.Count / 2];
                scorePops.Add(NewPop(t, mid.r, mid.c, w.wordMult == 2 ? "WORD ×2" : "WORD ×3", 2, running));
                t += 0.55f;
            }
            Board.LetterScore ml = w.letters[w.letters.Count / 2];
            RevealWord rw;
            rw.startT = wStart;
            rw.subtotal = w.Subtotal();
            rw.word = sb.ToString();
            rw.topR = topR; rw.botR = botR; rw.midC = ml.c;
            revealWords.Add(rw);
            t += 0.15f;
        }
        if (bd.bingo)
        {
            t += 0.4f;
            running += 50;
            scoreAnimBingoT = t;
            scorePops.Add(NewPop(t, -1, -1, "BINGO +50", 3, running));
            t += 0.8f;
        }
        scoreAnimDur = t + 0.7f;
        scoreAnimStart = Time.time;
        scoreAnimActive = true;
        scoreThen = then;
        busy = true;
    }

    private static ScorePop NewPop(float t, int r, int c, string text, int kind, int running)
    {
        ScorePop p;
        p.t = t; p.r = r; p.c = c; p.text = text; p.kind = kind; p.running = running;
        return p;
    }

    // Points revealed so far this move (0 -> move total across the animation).
    private int RevealSubtotal()
    {
        if (!scoreAnimActive || scorePops == null) return 0;
        float elapsed = Time.time - scoreAnimStart;
        int sub = 0;
        for (int i = 0; i < scorePops.Count; i++)
            if (elapsed >= scorePops[i].t) sub = scorePops[i].running; // pops are time-ordered
        return sub;
    }

    // Header scores. The mover's total counts up from its pre-move value to the
    // committed total while the reveal plays; the other side shows plainly.
    private int MyHeaderScore()
    {
        int s = ActiveMyScore();
        if (scoreAnimActive && scoreAnimByHuman) s += RevealSubtotal() - scoreAnimMoveTotal;
        return s;
    }

    private int OppHeaderScore()
    {
        int s = ActiveOppScore();
        if (scoreAnimActive && !scoreAnimByHuman) s += RevealSubtotal() - scoreAnimMoveTotal;
        return s;
    }

    private void StartAiTurn()
    {
        busy = true;
        SaveGame(); // persist the human's committed move
        aiReady = false;
        System.Threading.Thread t = new System.Threading.Thread(() =>
        {
            Move m = game.ChooseAiMove();
            aiPendingMove = m;
            aiReady = true;
        });
        t.IsBackground = true;
        t.Start();
    }

    private void EndHumanTurn()
    {
        if (game.over) { SaveGame(); return; } // SaveGame deletes the file when over
        if (!game.humanTurn) StartAiTurn();
    }

    // ------------------------------------------------------------------
    // Multiplayer state accessors -- the shared gameplay UI/logic below reads
    // through these instead of touching `game` or `net` directly, so the same
    // Draw/handler code works for both single-player and multiplayer.
    // ------------------------------------------------------------------

    // Host/guest role, fixed when the room was created or joined. (Coherence's
    // HasStateAuthority flips to true on a guest once the host disconnects,
    // which made the guest try to draw the host-only game and crash.)
    private bool NetIsHost { get { return netSession != null && netSession.IsHost; } }
    private static readonly List<char> emptyRack = new List<char>();

    // Why the online game can't continue, or null if everything is fine.
    private string NetProblem()
    {
        if (netSession == null || !netSession.IsConnected)
            return "You lost your connection to the game server.";
        if (net == null || !net.IsSynchronized) // net == null also catches a destroyed match object
            return NetIsHost
                ? "The online match was lost."
                : "Your opponent (the host) disconnected. Their phone may have gone to sleep or closed the game.";
        if (NetIsHost && net.GuestLeft)
            return "Your opponent disconnected. Their phone may have gone to sleep or closed the game.";
        return null;
    }

    private void CheckNetLost()
    {
        if (netLost || screen != ScreenState.Playing) return;
        if (!ReferenceEquals(net, null) && net.over) return; // finished games just show the result
        string problem = NetProblem();
        if (problem == null) { netTroubleSince = -1f; return; }
        if (netTroubleSince < 0f) { netTroubleSince = Time.unscaledTime; return; }
        if (Time.unscaledTime - netTroubleSince < NetLostGrace) return;
        netLost = true;
        netLostReason = problem;
        netAwaitingResult = false;
        busy = true;
        showDef = false; showHistory = false; showBlank = false;
    }

    private void ResetNetLost()
    {
        netLost = false;
        netLostReason = "";
        netTroubleSince = -1f;
    }

    // Keep the screen on only while an online match is actually in progress, so
    // the phone doesn't auto-sleep mid-game and drop the connection. Everything
    // else (menus, single-player, finished games) uses the phone's own setting.
    private void ApplySleepTimeout()
    {
        bool liveOnline = multiplayer && screen == ScreenState.Playing && !netLost &&
                          !(!ReferenceEquals(net, null) && net.over);
        int want = liveOnline ? SleepTimeout.NeverSleep : SleepTimeout.SystemSetting;
        if (Screen.sleepTimeout != want) Screen.sleepTimeout = want;
    }

    private Board ActiveBoard()
    {
        if (!multiplayer) return game.board;
        if (NetIsHost && net.HostGame != null) return net.HostGame.board;
        ScrabbleNetworkMatch.UnpackBoard(net.packedLetters, net.packedBlanks, netGuestBoard);
        return netGuestBoard;
    }

    private List<char> ActiveRack()
    {
        if (!multiplayer) return game.humanRack;
        if (NetIsHost) return net.HostGame != null ? net.HostGame.RackOf(true) : emptyRack;
        return net.myRack;
    }

    private bool ActiveMyTurn()
    {
        if (!multiplayer) return game.humanTurn;
        return NetIsHost ? net.turnA : !net.turnA;
    }

    private bool ActiveOver()
    {
        return multiplayer ? net.over : game.over;
    }

    private int ActiveMyScore()
    {
        if (!multiplayer) return game.humanScore;
        return NetIsHost ? net.scoreA : net.scoreB;
    }

    private int ActiveOppScore()
    {
        if (!multiplayer) return game.aiScore;
        return NetIsHost ? net.scoreB : net.scoreA;
    }

    private int ActiveBagSize()
    {
        return multiplayer ? net.bagCount : game.BagSize();
    }

    private string ActiveLastEvent()
    {
        return multiplayer ? net.lastEvent : game.lastEvent;
    }

    private List<string> ActivePlayHistory()
    {
        if (multiplayer) return mpPlayHistory;
        return game != null ? game.plays : emptyHistory;
    }

    private string ActiveTurnLabel()
    {
        if (scoreAnimActive) return "Scoring…";
        if (ActiveOver()) return "Game over";
        if (!multiplayer) return busy ? "AI thinking…" : "Your turn";
        if (netAwaitingResult) return "Sending…";
        return ActiveMyTurn() ? "Your turn" : "Opponent's turn";
    }

    // ------------------------------------------------------------------
    // Multiplayer lobby: create/join a room by a short shareable code.
    // ------------------------------------------------------------------

    private void EnsureNetSession()
    {
        if (netSession != null) return;
        GameObject go = new GameObject("NetworkSession");
        netSession = go.AddComponent<NetworkSession>();
        multiplayer = true;
    }

    private void StartHosting()
    {
        EnsureNetSession();
        netSession.HostRoom(roomCodeInput.Trim().ToUpperInvariant());
    }

    private void StartJoining()
    {
        EnsureNetSession();
        netSession.JoinRoomByCode(roomCodeInput.Trim().ToUpperInvariant());
    }

    private void LeaveMultiplayer()
    {
        if (netSession != null)
        {
            netSession.Disconnect();
            Destroy(netSession.gameObject);
        }
        netSession = null;
        net = null;
        multiplayer = false;
        netAwaitingResult = false;
        netLastErrorSeq = 0;
        ResetNetLost();
        busy = false;
        roomCodeInput = "";
        screen = ScreenState.Start;
    }

    // ------------------------------------------------------------------
    // GUI
    // ------------------------------------------------------------------

    private void OnGUI()
    {
        // Fill the whole real window first (this becomes the letterbox/pillarbox
        // colour for windows that aren't VW:VH shaped, e.g. PC/desktop).
        DrawRect(new Rect(0, 0, Screen.width, Screen.height), BG);

        float scale = Mathf.Min(Screen.width / VW, Screen.height / VH);
        float offX = (Screen.width - VW * scale) / 2f;
        float offY = (Screen.height - VH * scale) / 2f;
        Matrix4x4 oldMatrix = GUI.matrix;
        GUI.matrix = Matrix4x4.TRS(new Vector3(offX, offY, 0), Quaternion.identity, new Vector3(scale, scale, 1f));

        switch (screen)
        {
            case ScreenState.Loading: DrawLoading(); break;
            case ScreenState.Start: DrawStart(); break;
            case ScreenState.MpLobby: DrawMpLobby(); break;
            case ScreenState.Playing: DrawGame(); break;
        }
        if (showBlank) DrawBlankChooser();
        // The end-of-game summary goes under the definition popup, because its
        // word list opens definitions. (Its controls are disabled while one is open.)
        if (GameOverPanelUp) DrawGameOver();
        if (EndRevealUp) DrawEndReveal();
        if (showDef) DrawDefinition();
        if (showHistory) DrawHistory();
        if (NetLostPanelUp) DrawNetLost();
        if (showQuitConfirm) DrawQuitConfirm();
        if (toast.Length > 0) DrawToast();

        GUI.matrix = oldMatrix;
    }

    private float U { get { return VW / 100f; } } // 1% width unit (of the virtual canvas)

    // True while a modal overlay is up. IMGUI dispatches clicks in draw/call
    // order, not visual z-order, so board/rack/control buttons underneath an
    // overlay must be disabled or they silently eat clicks meant for it.
    // The game-over panel counts too: it's drawn after the board, so without
    // this the invisible board-cell buttons under its "New Game" button take
    // the click first and pop up a word definition instead of starting a game.
    private bool ModalActive { get { return showBlank || showDef || showQuitConfirm || showHistory || GameOverPanelUp || EndRevealUp || NetLostPanelUp; } }

    // True while the "connection lost" panel is on screen (online games only).
    private bool NetLostPanelUp { get { return multiplayer && netLost && screen == ScreenState.Playing; } }

    private bool GameIsOver()
    {
        return multiplayer ? (!ReferenceEquals(net, null) && net.over) : (game != null && game.over);
    }

    // How the game ended (who went out, leftover tiles and their points), or null.
    private GameEnd ActiveEnd()
    {
        if (multiplayer) return ReferenceEquals(net, null) ? null : net.End;
        return game != null ? game.end : null;
    }

    // Which GameEnd side is this player: single-player 0 = you; online 0 = host (A).
    private int MySide { get { return multiplayer && !NetIsHost ? 1 : 0; } }

    // True while the leftover-tiles reveal is on screen (after the last move's
    // scoring, before the result panel).
    private bool EndRevealUp
    {
        get
        {
            if (screen != ScreenState.Playing || scoreAnimActive || endRevealDone) return false;
            return GameIsOver() && ActiveEnd() != null;
        }
    }

    // True while the end-of-game result panel is on screen.
    private bool GameOverPanelUp
    {
        get
        {
            if (screen != ScreenState.Playing || scoreAnimActive || !GameIsOver()) return false;
            if (endRevealDone) return true;
            if (ActiveEnd() != null) return false; // the leftover-tiles reveal comes first
            // Online, the end details may arrive a moment after "over": wait briefly for them.
            return !multiplayer || (overSeenAt >= 0f && Time.unscaledTime - overSeenAt >= EndInfoWait);
        }
    }

    // GUIStyles are cached and reused across frames. Creating them per call (as
    // this used to) allocated hundreds of styles every OnGUI pass -- constant GC
    // that keeps the CPU (and battery) busy. Callers must not mutate the result.
    private readonly Dictionary<StyleKey, GUIStyle> styleCache = new Dictionary<StyleKey, GUIStyle>();

    private struct StyleKey : System.IEquatable<StyleKey>
    {
        public readonly int px; public readonly uint rgba;
        public readonly TextAnchor anchor; public readonly bool bold; public readonly bool button;
        public StyleKey(int px, uint rgba, TextAnchor anchor, bool bold, bool button)
        { this.px = px; this.rgba = rgba; this.anchor = anchor; this.bold = bold; this.button = button; }
        public bool Equals(StyleKey o) => px == o.px && rgba == o.rgba && anchor == o.anchor && bold == o.bold && button == o.button;
        public override bool Equals(object o) => o is StyleKey k && Equals(k);
        public override int GetHashCode()
        {
            unchecked
            {
                int h = px;
                h = h * 397 ^ (int)rgba;
                h = h * 397 ^ (int)anchor;
                h = h * 397 ^ (bold ? 1 : 0);
                h = h * 397 ^ (button ? 1 : 0);
                return h;
            }
        }
    }

    private GUIStyle Label(int px, Color col, TextAnchor anchor, bool bold)
    {
        Color32 c = col;
        uint rgba = (uint)((c.r << 24) | (c.g << 16) | (c.b << 8) | c.a);
        StyleKey key = new StyleKey(px, rgba, anchor, bold, false);
        GUIStyle s;
        if (styleCache.TryGetValue(key, out s)) return s;
        s = new GUIStyle(GUI.skin.label);
        s.fontSize = px;
        s.normal.textColor = col;
        s.alignment = anchor;
        s.fontStyle = bold ? FontStyle.Bold : FontStyle.Normal;
        s.wordWrap = true;
        styleCache[key] = s;
        return s;
    }

    private GUIStyle Btn(int px)
    {
        StyleKey key = new StyleKey(px, 0u, TextAnchor.MiddleCenter, false, true);
        GUIStyle s;
        if (styleCache.TryGetValue(key, out s)) return s;
        s = new GUIStyle(GUI.skin.button);
        s.fontSize = px;
        styleCache[key] = s;
        return s;
    }

    private void DrawLoading()
    {
        GUI.Label(new Rect(0, VH / 2 - 4 * U, VW, 8 * U),
            loadStatus, Label((int)(4 * U), TEXT, TextAnchor.MiddleCenter, false));
    }

    private void DrawStart()
    {
        float w = VW;
        float y = 8 * U;
        GUI.Label(new Rect(0, y, w, 12 * U), "Scrabble", Label((int)(9 * U), TEXT, TextAnchor.MiddleCenter, true));
        y += 13 * U;
        GUI.Label(new Rect(0, y, w, 6 * U), "Play against an AI matched to your rating",
            Label((int)(3.4f * U), MUTED, TextAnchor.MiddleCenter, false));
        y += 10 * U;
        GUI.Label(new Rect(10 * U, y, w - 20 * U, 5 * U), "Your ELO rating",
            Label((int)(3.6f * U), ACCENT, TextAnchor.MiddleCenter, false));
        y += 6 * U;
        GUIStyle field = new GUIStyle(GUI.skin.textField);
        field.fontSize = (int)(5 * U);
        field.alignment = TextAnchor.MiddleCenter;
        eloInput = GUI.TextField(new Rect(w / 2 - 20 * U, y, 40 * U, 9 * U), eloInput, field);
        y += 11 * U;
        GUI.Label(new Rect(0, y, w, 5 * U), "300 beginner · 1200 club · 2000 expert",
            Label((int)(3 * U), MUTED, TextAnchor.MiddleCenter, false));
        y += 9 * U;
        if (GUI.Button(new Rect(w / 2 - 25 * U, y, 50 * U, 10 * U), "Start Game", Btn((int)(4.2f * U))))
        {
            int e;
            if (!int.TryParse(eloInput.Trim(), out e)) e = 1000;
            elo = Mathf.Clamp(e, 100, 3000);
            BeginGame();
        }
        y += 12 * U;
        if (HasSave())
        {
            if (GUI.Button(new Rect(w / 2 - 25 * U, y, 50 * U, 10 * U), "Resume Saved Game", Btn((int)(4.2f * U))))
            {
                DoResume();
            }
            y += 12 * U;
        }
        if (GUI.Button(new Rect(w / 2 - 25 * U, y, 50 * U, 10 * U), "Play Online", Btn((int)(4.2f * U))))
        {
            screen = ScreenState.MpLobby;
        }
        y += 12 * U;
        GUI.Label(new Rect(8 * U, y, w - 16 * U, VH - y),
            "How to play\n\n" +
            "Tap a rack tile, then tap an empty board square to place it. Tap a placed " +
            "tile to take it back. Press Submit to play the word.\n\n" +
            "First word must cross the centre. Later words must connect. Blanks score 0. " +
            "All 7 tiles = +50.\n\n" +
            "Arrange reorders your rack. Tap a word on the board to see its meaning.",
            Label((int)(3 * U), MUTED, TextAnchor.UpperLeft, false));

        // Version (MAJOR.MINOR.BUILD), set by the build script on every Android
        // build -- see Editor/AndroidVersionBump.cs.
        GUI.Label(new Rect(0, VH - 9 * U, w, 6 * U), VersionLabel(),
            Label((int)(3 * U), MUTED, TextAnchor.MiddleCenter, false));
    }

    private static string VersionLabel()
    {
#if UNITY_EDITOR
        return "Version " + Application.version + " (editor)";
#else
        return "Version " + Application.version;
#endif
    }

    private void DrawMpLobby()
    {
        float w = VW;
        float y = 10 * U;
        GUI.Label(new Rect(0, y, w, 10 * U), "Play Online", Label((int)(6 * U), TEXT, TextAnchor.MiddleCenter, true));
        y += 14 * U;

        bool connecting = netSession != null && netSession.IsConnecting;

        if (net == null)
        {
            GUI.Label(new Rect(10 * U, y, w - 20 * U, 5 * U), "Room code",
                Label((int)(3.6f * U), ACCENT, TextAnchor.MiddleCenter, false));
            y += 6 * U;
            GUIStyle field = new GUIStyle(GUI.skin.textField);
            field.fontSize = (int)(5 * U);
            field.alignment = TextAnchor.MiddleCenter;
            string typed = GUI.TextField(new Rect(w / 2 - 20 * U, y, 40 * U, 9 * U), roomCodeInput, field);
            if (typed.Length <= 6) roomCodeInput = typed.ToUpperInvariant();
            y += 13 * U;

            GUI.enabled = !connecting && roomCodeInput.Trim().Length > 0;
            if (GUI.Button(new Rect(w / 2 - 25 * U, y, 50 * U, 10 * U), "Host New Room", Btn((int)(4.2f * U))))
            {
                StartHosting();
            }
            y += 12 * U;
            if (GUI.Button(new Rect(w / 2 - 25 * U, y, 50 * U, 10 * U), "Join Room", Btn((int)(4.2f * U))))
            {
                StartJoining();
            }
            y += 12 * U;
            GUI.enabled = true;
        }

        if (netSession != null && netSession.ErrorText != null)
        {
            GUI.Label(new Rect(6 * U, y, w - 12 * U, 10 * U), netSession.ErrorText,
                Label((int)(3.4f * U), Hex(0xFFE05555), TextAnchor.MiddleCenter, false));
            y += 12 * U;
        }
        else if (connecting)
        {
            GUI.Label(new Rect(6 * U, y, w - 12 * U, 10 * U), netSession.StatusText,
                Label((int)(3.4f * U), MUTED, TextAnchor.MiddleCenter, false));
            y += 12 * U;
        }
        else if (net != null && !net.matchStarted)
        {
            GUI.Label(new Rect(6 * U, y, w - 12 * U, 10 * U),
                NetIsHost ? "Waiting for opponent to join..." : "Waiting for host to start...",
                Label((int)(3.4f * U), MUTED, TextAnchor.MiddleCenter, false));
            y += 12 * U;
        }

        if (GUI.Button(new Rect(w / 2 - 25 * U, VH - 14 * U, 50 * U, 10 * U), "Back", Btn((int)(3.8f * U))))
        {
            LeaveMultiplayer();
        }
    }

    private void DrawGame()
    {
        // Drag gesture first: it grabs Event.current before the board/rack
        // buttons below and reserves the first control id of the frame, so its
        // id stays stable regardless of the conditionally-drawn controls after.
        HandleTileDrag();

        // While the reveal plays, a tap anywhere fast-forwards it to the total.
        if (scoreAnimActive && GUI.Button(new Rect(0, 0, VW, VH), GUIContent.none, GUIStyle.none))
            scoreAnimSkip = true;

        float w = VW;
        float headerH = 11 * U;
        float controlsH = 22 * U;
        float rackH = w / 8f + 2 * U;
        float boardMax = VH - headerH - controlsH - rackH - 3 * U;
        float boardSize = Mathf.Min(w - 2 * U, boardMax);
        float cell = boardSize / 15f;
        float bx = (w - boardSize) / 2f;

        // Vertically center the whole play layout. On tall phones the board is
        // width-constrained (boardSize < boardMax), so without this the leftover
        // height pools at the bottom and the game rides at the top of the screen.
        // When the content fills the canvas, vOff is 0 and nothing moves.
        float contentH = headerH + boardSize + 1.5f * U + rackH + controlsH;
        float vOff = Mathf.Max(0f, (VH - contentH) / 2f);

        GUI.Label(new Rect(2 * U, vOff, w - 4 * U, 6 * U),
            "You " + MyHeaderScore() + "   " + (multiplayer ? "Opp " : "AI ") + OppHeaderScore() +
            "   Bag " + ActiveBagSize() + (scoreAnimActive ? "" : "   " + ActiveTurnLabel()),
            Label((int)(3.6f * U), TEXT, TextAnchor.MiddleLeft, true));
        // The move's points tick up on the right of the header as the reveal plays.
        if (scoreAnimActive)
            GUI.Label(new Rect(2 * U, vOff, w - 4 * U, 6 * U), "+" + RevealSubtotal(),
                Label((int)(4.2f * U), Hex(0xFFFFD24A), TextAnchor.MiddleRight, true));
        // Last scored move -- tap to open the running list of played words.
        Rect eventRect = new Rect(2 * U, vOff + 6 * U, w - 4 * U, 5 * U);
        bool hasHistory = ActivePlayHistory().Count > 0;
        GUI.Label(eventRect, hasHistory ? ActiveLastEvent() + "   ›" : ActiveLastEvent(),
            Label((int)(3 * U), ACCENT, TextAnchor.MiddleLeft, false));
        if (hasHistory && !ModalActive && GUI.Button(eventRect, GUIContent.none, GUIStyle.none))
        {
            showHistory = true;
            historyScroll = Vector2.zero;
        }

        float by = headerH + vOff;
        geoBoardX = bx; geoBoardY = by; geoCell = cell;

        DrawBoard(bx, by, cell);

        // Rack.
        float rackTop = by + boardSize + 1.5f * U;
        DrawRack(rackTop, w);

        // Controls.
        float cy = rackTop + rackH;
        DrawControls(cy, w);

        // Floating tile + target highlight, painted on top of everything.
        DrawDragTile();
        DrawScoreAnim();
    }

    private void DrawBoard(float bx, float by, float cell)
    {
        Board board = ActiveBoard();
        // Visuals first.
        for (int r = 0; r < 15; r++)
        {
            for (int c = 0; c < 15; c++)
            {
                Rect rect = new Rect(bx + c * cell, by + r * cell, cell - 1, cell - 1);
                char committed = board.LetterAt(r, c);
                // The provisional tile being dragged is drawn floating instead.
                char prov = (dragBoardR == r && dragBoardC == c && dragMoved) ? (char)0 : provChar[r, c];
                if (committed == (char)0 && prov == (char)0)
                {
                    char p = ScrabbleData.PremiumAt(r, c);
                    DrawRect(rect, PremiumColor(p));
                    string lab = PremiumLabel(p);
                    if (lab.Length > 0)
                        GUI.Label(rect, lab, Label((int)(cell * 0.30f), Hex(0xFFD7E0F0), TextAnchor.MiddleCenter, false));
                }
                else
                {
                    bool isProv = prov != (char)0;
                    char ch = isProv ? prov : committed;
                    bool blank = isProv ? provBlank[r, c] : board.IsBlankAt(r, c);
                    DrawTile(rect, ch, blank, isProv, cell);
                }
            }
        }
        // Focus the scored word(s) during the reveal: dim the rest, gild the play.
        if (scoreAnimActive && !animating && scoreAnimMask != null)
        {
            Color dim = new Color(BG.r, BG.g, BG.b, 0.6f);
            float th = Mathf.Max(1f, cell * 0.06f);
            Color glow = Hex(0xFFFFD24A); glow.a = 0.9f;
            for (int r = 0; r < 15; r++)
                for (int c = 0; c < 15; c++)
                {
                    float x = bx + c * cell, yy = by + r * cell;
                    if (!scoreAnimMask[r, c])
                    {
                        DrawRect(new Rect(x, yy, cell - 1, cell - 1), dim);
                        continue;
                    }
                    DrawRect(new Rect(x, yy, cell, th), glow);
                    DrawRect(new Rect(x, yy + cell - th, cell, th), glow);
                    DrawRect(new Rect(x, yy, th, cell), glow);
                    DrawRect(new Rect(x + cell - th, yy, th, cell), glow);
                }
        }

        // Animated AI tiles on top.
        if (animating && animTiles != null)
        {
            float elapsed = Time.time - animStart;
            for (int i = 0; i < animTiles.Count; i++)
            {
                float[] a = animTiles[i];
                float p = (elapsed - a[4]) / 0.40f;
                if (p < 0) p = 0; if (p > 1) p = 1;
                float eased = 1f - (1f - p) * (1f - p) * (1f - p);
                float targetY = by + a[0] * cell;
                float startY = by - cell * 1.5f;
                float y = startY + (targetY - startY) * eased;
                float x = bx + a[1] * cell;
                DrawTile(new Rect(x, y, cell - 1, cell - 1), (char)a[2], a[3] > 0.5f, true, cell);
            }
        }
        // Invisible click buttons on top. Not gated by `busy`, so a played word
        // can be tapped for its meaning even on the opponent's/AI's turn --
        // HandleCellTap still blocks placement/recall when it isn't your turn.
        if (!animating && !ModalActive && !scoreAnimActive)
        {
            for (int r = 0; r < 15; r++)
            {
                for (int c = 0; c < 15; c++)
                {
                    Rect rect = new Rect(bx + c * cell, by + r * cell, cell, cell);
                    if (GUI.Button(rect, GUIContent.none, GUIStyle.none))
                    {
                        HandleCellTap(r, c);
                    }
                }
            }
        }
    }

    private void DrawTile(Rect rect, char ch, bool blank, bool prov, float cell)
    {
        if (prov) DrawTileRect(rect, ACCENT);
        Rect inner = prov ? new Rect(rect.x + 2, rect.y + 2, rect.width - 4, rect.height - 4) : rect;
        DrawTileRect(inner, blank ? TILE_BLANK : TILE);
        GUI.Label(inner, ch == '?' ? "?" : ch.ToString(),
            Label((int)(cell * 0.5f), TILE_TEXT, TextAnchor.MiddleCenter, true));
        if (!blank && ch != '?')
        {
            Rect vr = new Rect(inner.x, inner.y, inner.width - cell * 0.08f, inner.height - cell * 0.05f);
            GUI.Label(vr, ScrabbleData.Value(ch).ToString(),
                Label((int)(cell * 0.26f), Hex(0xFF4A3A20), TextAnchor.LowerRight, false));
        }
    }

    private void DrawRack(float top, float w)
    {
        List<char> rack = ActiveRack();
        int n = rack.Count;
        float size = w / 8.5f;
        float gap = size * 0.12f;
        float totalW = n * size + (n - 1) * gap;
        float x0 = (w - totalW) / 2f;
        geoRackX0 = x0; geoRackTop = top; geoRackSize = size; geoRackGap = gap; geoRackCount = n;
        for (int i = 0; i < n; i++)
        {
            Rect rect = new Rect(x0 + i * (size + gap), top, size, size);
            char ch = rack[i];
            // The dragged tile is drawn floating under the pointer instead.
            bool used = usedIdx.Contains(i) || (dragRackIdx == i && dragMoved);
            bool sel = selectedRack == i;
            bool exch = exchangeMode && exchangeSel.Contains(i);

            if (used) DrawRect(rect, CARD);
            else if (exch) DrawTileRect(rect, Hex(0xFFE8A33A));
            else if (sel) DrawTileRect(rect, ACCENT);
            else DrawTileRect(rect, TILE);

            if (!used)
            {
                Rect inner = (sel || exch) ? new Rect(rect.x + 3, rect.y + 3, rect.width - 6, rect.height - 6) : rect;
                if (sel || exch) DrawTileRect(inner, TILE);
                GUI.Label(inner, ch == '?' ? "?" : ch.ToString(),
                    Label((int)(size * 0.5f), TILE_TEXT, TextAnchor.MiddleCenter, true));
                if (ch != '?')
                    GUI.Label(new Rect(inner.x, inner.y, inner.width - size * 0.1f, inner.height - size * 0.06f),
                        ScrabbleData.Value(ch).ToString(),
                        Label((int)(size * 0.26f), Hex(0xFF4A3A20), TextAnchor.LowerRight, false));
            }
            if (!busy && !animating && !ModalActive && GUI.Button(rect, GUIContent.none, GUIStyle.none))
            {
                OnRackTap(i);
            }
        }
    }

    private void DrawControls(float y, float w)
    {
        int fs = (int)(3.3f * U);
        float bw = (w - 4 * U) / 3f;
        float bh = 9 * U;
        float x = 1 * U;
        bool can = !busy && !animating && !ModalActive && !ActiveOver() && ActiveMyTurn();

        // Row 1: Submit / Recall / Shuffle. (Rack reordering is now done by
        // dragging a tile within the rack, so the Arrange button is gone.)
        GUI.enabled = can && !exchangeMode;
        if (GUI.Button(new Rect(x, y, bw, bh), "Submit", Btn(fs))) OnSubmit();
        if (GUI.Button(new Rect(x + bw + U, y, bw, bh), "Recall", Btn(fs))) RecallAll();
        GUI.enabled = CanReorderRack; // shuffle your rack even when it's not your turn
        if (GUI.Button(new Rect(x + 2 * (bw + U), y, bw, bh), "Shuffle", Btn(fs))) OnShuffle();

        // Row 2: Pass / Exchange / New Game.
        float y2 = y + bh + U;
        GUI.enabled = can && !exchangeMode;
        if (GUI.Button(new Rect(x, y2, bw, bh), "Pass", Btn(fs))) OnPass();
        GUI.enabled = can;
        if (GUI.Button(new Rect(x + bw + U, y2, bw, bh), exchangeMode ? "Confirm" : "Exchange", Btn(fs))) OnExchange();
        GUI.enabled = !ModalActive; // leaving is always allowed, even mid-turn
        if (GUI.Button(new Rect(x + 2 * (bw + U), y2, bw, bh), "New Game", Btn(fs)))
        {
            scoreAnimActive = false; scoreThen = null; scoreAnimSkip = false; // cancel any in-flight reveal
            if (multiplayer) LeaveMultiplayer();
            else screen = ScreenState.Start;
        }
        GUI.enabled = true;
    }

    // ------------------------------------------------------------------
    // Interaction
    // ------------------------------------------------------------------

    // Reordering your own rack (drag-rearrange, shuffle) is allowed any time,
    // including on the opponent's turn in multiplayer -- it only changes the
    // display order of your tiles. Placing tiles on the board still requires it
    // to be your turn (see canPlace / DropOnBoard).
    private bool CanReorderRack
    {
        get { return !animating && !ModalActive && !scoreAnimActive && !exchangeMode && !ActiveOver(); }
    }

    // Drag a rack tile: onto a board square it is placed there; back onto the
    // rack it is reordered; released without moving it falls through to
    // OnRackTap (the original tap-to-select). Runs before the board and rack
    // buttons so it can claim (Event.Use) the events it handles, which stops
    // those buttons from also firing on the same drag.
    private void HandleTileDrag()
    {
        Event e = Event.current;
        // Always allocate an id (even when a drag can't start) so this control's
        // id doesn't shift between frames and break an in-progress drag.
        int id = GUIUtility.GetControlID(FocusType.Passive);
        dragControlId = id;
        bool canReorder = CanReorderRack;
        bool canPlace = canReorder && !busy && ActiveMyTurn();

        switch (e.GetTypeForControl(id))
        {
            case EventType.MouseDown:
                if (e.button == 0)
                {
                    int hit = RackIndexAt(e.mousePosition);
                    int br, bc;
                    if (canReorder && hit >= 0 && !usedIdx.Contains(hit))
                    {
                        dragRackIdx = hit;
                        dragMoved = false;
                        dragPos = e.mousePosition;
                        dragStart = e.mousePosition;
                        GUIUtility.hotControl = id;
                        e.Use();
                    }
                    // Only provisional (unsubmitted) tiles can be picked up, and
                    // only on your turn; committed tiles have provChar == 0.
                    else if (canPlace && BoardCellAt(e.mousePosition, out br, out bc) && provChar[br, bc] != (char)0)
                    {
                        dragBoardR = br; dragBoardC = bc;
                        dragMoved = false;
                        dragPos = e.mousePosition;
                        dragStart = e.mousePosition;
                        GUIUtility.hotControl = id;
                        e.Use();
                    }
                }
                break;
            case EventType.MouseDrag:
                if (GUIUtility.hotControl == id && (dragRackIdx >= 0 || dragBoardR >= 0))
                {
                    dragPos = e.mousePosition;
                    // Only promote to a real drag once the finger has travelled past
                    // the touch-slop threshold; below it the press still reads as a tap.
                    if (!dragMoved && (e.mousePosition - dragStart).sqrMagnitude >= DragThreshold * DragThreshold)
                        dragMoved = true;
                    e.Use();
                }
                break;
            case EventType.MouseUp:
                if (GUIUtility.hotControl == id)
                {
                    GUIUtility.hotControl = 0;
                    if (dragRackIdx >= 0)
                    {
                        if (!dragMoved) OnRackTap(dragRackIdx); // no movement -> tap
                        else
                        {
                            int rr, cc;
                            if (BoardCellAt(e.mousePosition, out rr, out cc)) DropOnBoard(dragRackIdx, e.mousePosition);
                            else if (InRackBand(e.mousePosition)) RearrangeRack(dragRackIdx, e.mousePosition.x);
                            // dropped anywhere else: cancel (tile returns to its slot)
                        }
                    }
                    else if (dragBoardR >= 0)
                    {
                        if (!dragMoved) RecallCell(dragBoardR, dragBoardC); // tap -> recall to rack
                        else
                        {
                            int rr, cc;
                            if (BoardCellAt(e.mousePosition, out rr, out cc)) MoveProvisional(dragBoardR, dragBoardC, rr, cc);
                            else if (InRackBand(e.mousePosition)) RecallCell(dragBoardR, dragBoardC);
                            // dropped anywhere else: cancel (tile stays where it was)
                        }
                    }
                    dragRackIdx = -1;
                    dragBoardR = -1; dragBoardC = -1;
                    dragMoved = false;
                    e.Use();
                }
                break;
        }
    }

    // Rack tile index under a pointer position (virtual-canvas coords), or -1.
    private int RackIndexAt(Vector2 p)
    {
        if (geoRackCount <= 0 || p.y < geoRackTop || p.y > geoRackTop + geoRackSize) return -1;
        for (int i = 0; i < geoRackCount; i++)
        {
            float x = geoRackX0 + i * (geoRackSize + geoRackGap);
            if (p.x >= x && p.x <= x + geoRackSize) return i;
        }
        return -1;
    }

    // True when a pointer is within the rack's vertical band (any x, so a tile
    // dragged out past the far left or right still counts as a rack drop).
    private bool InRackBand(Vector2 p)
    {
        return geoRackCount > 0 &&
               p.y >= geoRackTop - geoRackSize * 0.6f &&
               p.y <= geoRackTop + geoRackSize * 1.6f;
    }

    // Move the dragged rack tile to the slot the pointer was released over:
    // between the two nearest tiles, or to the front/back at the far ends.
    // usedIdx / provList are remapped so any already-placed tiles keep pointing
    // at the right rack letters.
    private void RearrangeRack(int fromIdx, float dropX)
    {
        List<char> rack = ActiveRack();
        int n = rack.Count;
        if (fromIdx < 0 || fromIdx >= n) return;

        // Target slot = number of tiles whose centre is left of the drop point.
        int k = 0;
        for (int i = 0; i < n; i++)
        {
            float centre = geoRackX0 + i * (geoRackSize + geoRackGap) + geoRackSize / 2f;
            if (dropX > centre) k++;
        }
        int insert = (fromIdx < k) ? k - 1 : k;
        if (insert < 0) insert = 0;
        if (insert > n - 1) insert = n - 1;
        if (insert == fromIdx) return; // dropped back where it started

        // New order expressed as old indices, then inverted to old -> new.
        List<int> order = new List<int>(n);
        for (int i = 0; i < n; i++) order.Add(i);
        order.RemoveAt(fromIdx);
        order.Insert(insert, fromIdx);
        int[] newPos = new int[n];
        for (int ni = 0; ni < n; ni++) newPos[order[ni]] = ni;

        List<char> reordered = new List<char>(n);
        for (int i = 0; i < n; i++) reordered.Add(rack[order[i]]);
        rack.Clear();
        rack.AddRange(reordered);

        HashSet<int> remappedUsed = new HashSet<int>();
        foreach (int u in usedIdx) remappedUsed.Add(newPos[u]);
        usedIdx = remappedUsed;
        for (int i = 0; i < provList.Count; i++) provList[i][2] = newPos[provList[i][2]];

        selectedRack = -1;
    }

    // Board square under a pointer position, or false if outside the board.
    private bool BoardCellAt(Vector2 p, out int r, out int c)
    {
        r = -1; c = -1;
        if (geoCell <= 0f) return false;
        int cc = (int)((p.x - geoBoardX) / geoCell);
        int rr = (int)((p.y - geoBoardY) / geoCell);
        if (p.x < geoBoardX || p.y < geoBoardY || rr < 0 || rr >= 15 || cc < 0 || cc >= 15) return false;
        r = rr; c = cc; return true;
    }

    // Drop the dragged rack tile onto the square under the pointer. Off-board or
    // occupied squares simply cancel the drag (the tile returns to the rack).
    private void DropOnBoard(int rackIdx, Vector2 p)
    {
        // A rack drag can begin off-turn (to reorder); dropping it on a board
        // square then does nothing, since placing requires it to be your turn.
        if (busy || animating || ActiveOver() || !ActiveMyTurn()) return;
        int r, c;
        if (!BoardCellAt(p, out r, out c)) return;
        if (usedIdx.Contains(rackIdx) || provChar[r, c] != (char)0 || !ActiveBoard().IsEmptyCell(r, c)) return;
        char ch = ActiveRack()[rackIdx];
        if (ch == '?')
        {
            showBlank = true; blankR = r; blankC = c; blankRackIdx = rackIdx;
        }
        else
        {
            PlaceTile(r, c, rackIdx, ch, false);
        }
    }

    private void DrawDragTile()
    {
        if (!dragMoved || Event.current.type != EventType.Repaint) return;

        char ch; bool blank;
        if (dragRackIdx >= 0)
        {
            List<char> rack = ActiveRack();
            if (dragRackIdx >= rack.Count) return;
            ch = rack[dragRackIdx]; blank = false;
        }
        else if (dragBoardR >= 0)
        {
            ch = provChar[dragBoardR, dragBoardC]; blank = provBlank[dragBoardR, dragBoardC];
        }
        else return;

        // Highlight a valid drop target under the pointer.
        int r, c;
        if (BoardCellAt(dragPos, out r, out c) && provChar[r, c] == (char)0 && ActiveBoard().IsEmptyCell(r, c))
        {
            DrawRect(new Rect(geoBoardX + c * geoCell, geoBoardY + r * geoCell, geoCell, geoCell),
                new Color(ACCENT.r, ACCENT.g, ACCENT.b, 0.4f));
        }

        float s = geoRackSize;
        DrawTile(new Rect(dragPos.x - s / 2f, dragPos.y - s / 2f, s, s), ch, blank, true, s);
    }

    private void DrawScoreAnim()
    {
        if (!scoreAnimActive || scorePops == null || Event.current.type != EventType.Repaint) return;
        float elapsed = Time.time - scoreAnimStart;

        // Per-tile point pops (the centred bingo pop is drawn as a banner below).
        for (int i = 0; i < scorePops.Count; i++)
        {
            ScorePop p = scorePops[i];
            if (elapsed < p.t || p.r < 0) continue;
            float age = elapsed - p.t;
            if (age > PopLife) continue;
            float fade = 1f - age / PopLife;
            float rise = age * 7f * U;
            float px = geoBoardX + p.c * geoCell + geoCell * 0.5f;
            float py = geoBoardY + p.r * geoCell + geoCell * 0.5f - rise;
            int size = (int)((p.kind == 0 ? 3.4f : 2.9f) * U);
            Color col = PopColor(p.kind); col.a = fade;
            DrawPop(px, py, p.text, col, size);
        }

        // Per-word label ("WORD +N") above each word, so cross-words are called out.
        if (revealWords != null)
        {
            for (int i = 0; i < revealWords.Count; i++)
            {
                RevealWord rw = revealWords[i];
                if (elapsed < rw.startT || rw.word.Length < 2) continue;
                float age = elapsed - rw.startT;
                float fade = age < 1.1f ? 1f : Mathf.Max(0f, 1f - (age - 1.1f) / 0.6f);
                if (fade <= 0f) continue;
                float px = geoBoardX + rw.midC * geoCell + geoCell * 0.5f;
                // Sit just above the word's top cell (works for horizontal and
                // vertical words); if the word reaches the top edge, drop the
                // label below its bottom cell so it never overlaps tiles or the
                // header.
                float py = rw.topR <= 0
                    ? geoBoardY + (rw.botR + 1) * geoCell + 1.5f * U
                    : geoBoardY + rw.topR * geoCell - 1.9f * U;
                Color col = Hex(0xFFCFE0FA); col.a = fade;
                DrawPop(px, py, rw.word + " +" + rw.subtotal, col, (int)(2.6f * U));
            }
        }

        // Bingo celebration: a full-width banner and a board-edge glow, with a pop-in.
        if (scoreAnimBingoT >= 0f && elapsed >= scoreAnimBingoT)
        {
            float age = elapsed - scoreAnimBingoT;
            float grow = age < 0.28f ? age / 0.28f : 1f;
            float scale = 0.6f + 0.4f * (grow * (2f - grow)); // ease-out overshoot
            float alpha = age < 1.7f ? 1f : Mathf.Max(0f, 1f - (age - 1.7f) / 0.6f);
            if (alpha > 0f)
            {
                Color eg = Hex(0xFFFFD24A); eg.a = 0.32f * alpha;
                float t = 2.4f * U;
                DrawRect(new Rect(0, 0, VW, t), eg);
                DrawRect(new Rect(0, VH - t, VW, t), eg);
                DrawRect(new Rect(0, 0, t, VH), eg);
                DrawRect(new Rect(VW - t, 0, t, VH), eg);

                float bh = 15 * U;
                float bandY = geoBoardY + geoCell * 7.5f - bh / 2f;
                DrawRect(new Rect(0, bandY, VW, bh), new Color(0f, 0f, 0f, 0.72f * alpha));
                Color gold = Hex(0xFFFFD24A); gold.a = alpha;
                DrawPop(VW * 0.5f, bandY + bh / 2f, "BINGO!  +50", gold, (int)(6.5f * U * scale));
            }
        }
    }

    private Color PopColor(int kind)
    {
        if (kind == 1) return ACCENT;                 // letter multiplier
        if (kind == 2) return Hex(0xFFE8A33A);        // word multiplier (orange)
        if (kind == 3) return Hex(0xFFFFD24A);        // bingo (gold)
        return TEXT;                                  // base value
    }

    private void DrawPop(float cx, float cy, string text, Color col, int size)
    {
        GUIStyle st = Label(size, col, TextAnchor.MiddleCenter, true);
        Vector2 sz = st.CalcSize(new GUIContent(text));
        Rect r = new Rect(cx - sz.x / 2f, cy - sz.y / 2f, sz.x, sz.y);
        // 8-direction outline so the text stays legible over both dark board
        // squares and light tiles.
        GUIStyle so = Label(size, new Color(0f, 0f, 0f, col.a * 0.85f), TextAnchor.MiddleCenter, true);
        float o = Mathf.Max(1f, size * 0.07f);
        GUI.Label(new Rect(r.x - o, r.y, r.width, r.height), text, so);
        GUI.Label(new Rect(r.x + o, r.y, r.width, r.height), text, so);
        GUI.Label(new Rect(r.x, r.y - o, r.width, r.height), text, so);
        GUI.Label(new Rect(r.x, r.y + o, r.width, r.height), text, so);
        GUI.Label(new Rect(r.x - o, r.y - o, r.width, r.height), text, so);
        GUI.Label(new Rect(r.x + o, r.y + o, r.width, r.height), text, so);
        GUI.Label(new Rect(r.x - o, r.y + o, r.width, r.height), text, so);
        GUI.Label(new Rect(r.x + o, r.y - o, r.width, r.height), text, so);
        GUI.Label(r, text, st);
    }

    private void HandleCellTap(int r, int c)
    {
        if (exchangeMode) return;
        if (provChar[r, c] == (char)0 && !ActiveBoard().IsEmptyCell(r, c))
        {
            ShowDefinition(r, c);
            return;
        }
        if (ActiveOver() || !ActiveMyTurn()) return;
        if (provChar[r, c] != (char)0) { RecallCell(r, c); return; }
        if (selectedRack < 0) { Toast("Pick a tile from your rack first"); return; }
        char ch = ActiveRack()[selectedRack];
        if (ch == '?')
        {
            showBlank = true; blankR = r; blankC = c; blankRackIdx = selectedRack;
        }
        else
        {
            PlaceTile(r, c, selectedRack, ch, false);
        }
    }

    private void OnRackTap(int idx)
    {
        if (ActiveOver() || !ActiveMyTurn()) return;
        if (exchangeMode)
        {
            if (exchangeSel.Contains(idx)) exchangeSel.Remove(idx);
            else if (!usedIdx.Contains(idx)) exchangeSel.Add(idx);
            return;
        }
        if (usedIdx.Contains(idx)) return;
        selectedRack = (selectedRack == idx) ? -1 : idx;
    }

    private void PlaceTile(int r, int c, int rackIndex, char letter, bool blank)
    {
        provChar[r, c] = letter;
        provBlank[r, c] = blank;
        provList.Add(new int[] { r, c, rackIndex });
        usedIdx.Add(rackIndex);
        selectedRack = -1;
    }

    private void RecallCell(int r, int c)
    {
        for (int i = 0; i < provList.Count; i++)
        {
            int[] p = provList[i];
            if (p[0] == r && p[1] == c) { usedIdx.Remove(p[2]); provList.RemoveAt(i); break; }
        }
        provChar[r, c] = (char)0;
        provBlank[r, c] = false;
    }

    // Move a provisional tile from one square to another empty square, keeping
    // its rack origin so it can still be recalled to the right slot.
    private void MoveProvisional(int fromR, int fromC, int toR, int toC)
    {
        if (fromR == toR && fromC == toC) return;
        if (provChar[toR, toC] != (char)0 || !ActiveBoard().IsEmptyCell(toR, toC)) return; // target occupied
        for (int i = 0; i < provList.Count; i++)
        {
            int[] p = provList[i];
            if (p[0] == fromR && p[1] == fromC)
            {
                provChar[toR, toC] = provChar[fromR, fromC];
                provBlank[toR, toC] = provBlank[fromR, fromC];
                provChar[fromR, fromC] = (char)0;
                provBlank[fromR, fromC] = false;
                p[0] = toR; p[1] = toC;
                return;
            }
        }
    }

    private void RecallAll()
    {
        for (int i = 0; i < provList.Count; i++)
        {
            int[] p = provList[i];
            provChar[p[0], p[1]] = (char)0;
            provBlank[p[0], p[1]] = false;
        }
        provList.Clear();
        usedIdx.Clear();
        selectedRack = -1;
    }

    private void OnSubmit()
    {
        if (provList.Count == 0) { Toast("Place some tiles first"); return; }
        Move m = new Move();
        int n = provList.Count;
        m.pr = new int[n]; m.pc = new int[n]; m.pl = new char[n]; m.pb = new bool[n];
        for (int i = 0; i < n; i++)
        {
            int[] p = provList[i];
            m.pr[i] = p[0]; m.pc[i] = p[1];
            m.pl[i] = provChar[p[0], p[1]];
            m.pb[i] = provBlank[p[0], p[1]];
        }

        if (multiplayer)
        {
            if (NetIsHost)
            {
                Board.Validation hv = net.HostSubmit(true, m);
                if (!hv.ok) { Toast(hv.error); return; }
                RecallAll();
            }
            else
            {
                net.GuestSubmitMove(m);
                netAwaitingResult = true;
            }
            return;
        }

        Board.Validation v = game.TrySubmitHuman(m);
        if (!v.ok) { Toast(v.error); return; }
        // Explain after the submit: TrySubmitHuman has set m.horizontal and the
        // board now holds the tiles (Explain re-overlays them, so it is exact).
        Board.ScoreBreakdown bd = game.board.Explain(m);
        RecallAll();
        if (bd.Total() > 0) StartScoreAnim(bd, EndHumanTurn, true);
        else EndHumanTurn();
    }

    private void OnShuffle()
    {
        if (provList.Count > 0) { Toast("Recall your tiles before shuffling"); return; }
        // Fisher-Yates on the rack.
        System.Random rr = new System.Random();
        List<char> rack = ActiveRack();
        for (int i = rack.Count - 1; i > 0; i--)
        {
            int j = rr.Next(i + 1);
            char tmp = rack[i]; rack[i] = rack[j]; rack[j] = tmp;
        }
        selectedRack = -1;
    }

    private void OnPass()
    {
        RecallAll();
        if (multiplayer)
        {
            if (NetIsHost) net.HostPass(true);
            else { net.GuestPass(); netAwaitingResult = true; }
            return;
        }
        game.PassHuman();
        EndHumanTurn();
    }

    private void OnExchange()
    {
        if (!exchangeMode)
        {
            if (provList.Count > 0) { Toast("Recall your tiles first"); return; }
            if (ActiveBagSize() < Game.MinBagForExchange)
            {
                Toast("You can only exchange while the bag has at least " + Game.MinBagForExchange + " tiles");
                return;
            }
            exchangeMode = true; exchangeSel.Clear(); selectedRack = -1;
            Toast("Tap tiles to swap, then press Confirm");
            return;
        }
        if (exchangeSel.Count == 0) { exchangeMode = false; return; }
        int[] idx = new int[exchangeSel.Count];
        exchangeSel.CopyTo(idx);
        exchangeMode = false; exchangeSel.Clear();

        if (multiplayer)
        {
            if (NetIsHost) net.HostExchange(true, idx);
            else { net.GuestExchange(idx); netAwaitingResult = true; }
            return;
        }
        bool ok = game.ExchangeHuman(idx);
        if (ok) EndHumanTurn();
    }

    // ------------------------------------------------------------------
    // Definitions
    // ------------------------------------------------------------------

    private string WordAt(int r, int c, int dr, int dc)
    {
        Board board = ActiveBoard();
        if (board.IsEmptyCell(r, c)) return null;
        int sr = r, sc = c;
        while (InB(sr - dr, sc - dc) && !board.IsEmptyCell(sr - dr, sc - dc)) { sr -= dr; sc -= dc; }
        int er = r, ec = c;
        while (InB(er + dr, ec + dc) && !board.IsEmptyCell(er + dr, ec + dc)) { er += dr; ec += dc; }
        int len = Mathf.Abs(er - sr) + Mathf.Abs(ec - sc) + 1;
        if (len < 2) return null;
        StringBuilder sb = new StringBuilder();
        int cr = sr, cc = sc;
        for (int i = 0; i < len; i++) { sb.Append(board.LetterAt(cr, cc)); cr += dr; cc += dc; }
        return sb.ToString();
    }

    private static bool InB(int r, int c) { return r >= 0 && r < Board.N && c >= 0 && c < Board.N; }

    private void ShowDefinition(int r, int c)
    {
        List<string> words = new List<string>();
        string h = WordAt(r, c, 0, 1);
        string v = WordAt(r, c, 1, 0);
        if (h != null) words.Add(h);
        if (v != null && v != h) words.Add(v);
        if (words.Count == 0) return;

        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < words.Count; i++)
        {
            string w = words[i];
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(w).Append(":\n");
            string def = LookupDef(w);
            sb.Append(def ?? "Valid word — no definition available offline.");
        }
        defText = sb.ToString();
        showDef = true;
    }

    private string LookupDef(string w)
    {
        string d = ResolveDef(w);
        if (d != null) return d;
        // Fallback for anything defs.tsv doesn't cover directly.
        List<string> bases = Stemmer.Bases(w);
        for (int i = 0; i < bases.Count; i++)
        {
            d = ResolveDef(bases[i]);
            if (d != null)
                return d + "\n(inflected form of " + bases[i].ToLowerInvariant() + ")";
        }
        return null;
    }

    // defs.tsv values are either definition text or a pointer to another entry,
    // written ">BASE|note" (e.g. ARVOS -> ">ARVO|plural of"). Pointers can chain
    // (CANTONISING -> CANTONIZING -> CANTONIZE); each hop's note is listed under
    // the final definition. Returns null if the word or its chain is missing.
    private string ResolveDef(string w)
    {
        string d;
        if (!defs.TryGetValue(w, out d)) return null;
        if (d.Length == 0 || d[0] != '>') return d;

        List<string> hops = new List<string>();
        for (int depth = 0; depth < 8; depth++)
        {
            int bar = d.IndexOf('|');
            string target = bar > 1 ? d.Substring(1, bar - 1) : d.Substring(1);
            string note = bar > 1 ? d.Substring(bar + 1) : "form of";
            hops.Add(note + " " + target.ToLowerInvariant());
            if (!defs.TryGetValue(target, out d)) return null;
            if (d.Length == 0 || d[0] != '>')
                return d + "\n(" + string.Join("; ", hops.ToArray()) + ")";
        }
        return null; // chain too long (shouldn't happen; max depth in data is 4)
    }

    // ------------------------------------------------------------------
    // Overlays
    // ------------------------------------------------------------------

    private void DrawBlankChooser()
    {
        float w = VW;
        Rect box = new Rect(w * 0.08f, VH * 0.25f, w * 0.84f, VH * 0.5f);
        DrawRect(box, CARD);
        GUI.Label(new Rect(box.x, box.y + 2 * U, box.width, 6 * U), "Choose a letter",
            Label((int)(4 * U), TEXT, TextAnchor.MiddleCenter, true));
        float cs = box.width / 6.5f;
        for (int i = 0; i < 26; i++)
        {
            int row = i / 6, col = i % 6;
            Rect r = new Rect(box.x + 2 * U + col * (cs + U * 0.4f), box.y + 9 * U + row * (cs + U * 0.4f), cs, cs);
            if (GUI.Button(r, ((char)('A' + i)).ToString(), Btn((int)(cs * 0.4f))))
            {
                showBlank = false;
                PlaceTile(blankR, blankC, blankRackIdx, (char)('A' + i), true);
            }
        }
    }

    private Vector2 defScroll;
    private void ShowWordDefinition(string w)
    {
        string def = LookupDef(w);
        defText = w + ":\n" + (def ?? "Valid word — no definition available offline.");
        defScroll = Vector2.zero;
        showDef = true;
    }

    private void DrawDefinition()
    {
        float w = VW;
        Rect box = new Rect(w * 0.06f, VH * 0.25f, w * 0.88f, VH * 0.5f);
        DrawRect(box, CARD);
        Rect inner = new Rect(box.x + 3 * U, box.y + 3 * U, box.width - 6 * U, box.height - 16 * U);
        defScroll = GUI.BeginScrollView(inner, defScroll, new Rect(0, 0, inner.width - 4 * U, VH));
        GUI.Label(new Rect(0, 0, inner.width - 4 * U, VH), defText,
            Label((int)(3.4f * U), TEXT, TextAnchor.UpperLeft, false));
        GUI.EndScrollView();
        if (GUI.Button(new Rect(box.x + box.width / 2 - 15 * U, box.y + box.height - 11 * U, 30 * U, 9 * U), "Close", Btn((int)(3.6f * U))))
        {
            showDef = false; defScroll = Vector2.zero;
        }
    }

    private void DrawHistory()
    {
        float w = VW;
        Rect box = new Rect(w * 0.06f, VH * 0.18f, w * 0.88f, VH * 0.64f);
        DrawRect(box, CARD);
        GUI.Label(new Rect(box.x, box.y + 2 * U, box.width, 6 * U), "Played words",
            Label((int)(4 * U), TEXT, TextAnchor.MiddleCenter, true));

        Rect inner = new Rect(box.x + 3 * U, box.y + 9 * U, box.width - 6 * U, box.height - 22 * U);
        List<string> hist = ActivePlayHistory();
        if (hist.Count == 0)
        {
            GUI.Label(inner, "No words played yet.", Label((int)(3.4f * U), MUTED, TextAnchor.UpperLeft, false));
        }
        else
        {
            // Most recent play first.
            StringBuilder sb = new StringBuilder();
            for (int i = hist.Count - 1; i >= 0; i--)
            {
                sb.Append(hist[i]);
                if (i > 0) sb.Append('\n');
            }
            float lineH = 4.6f * U;
            float contentH = Mathf.Max(inner.height, hist.Count * lineH + 2 * U);
            historyScroll = GUI.BeginScrollView(inner, historyScroll, new Rect(0, 0, inner.width - 4 * U, contentH));
            GUI.Label(new Rect(0, 0, inner.width - 4 * U, contentH), sb.ToString(),
                Label((int)(3.4f * U), TEXT, TextAnchor.UpperLeft, false));
            GUI.EndScrollView();
        }

        if (GUI.Button(new Rect(box.x + box.width / 2 - 15 * U, box.y + box.height - 11 * U, 30 * U, 9 * U), "Close", Btn((int)(3.6f * U))))
        {
            showHistory = false; historyScroll = Vector2.zero;
        }
    }

    private void DrawNetLost()
    {
        float w = VW;
        Rect box = new Rect(w * 0.08f, VH * 0.32f, w * 0.84f, VH * 0.3f);
        DrawRect(box, CARD);
        GUI.Label(new Rect(box.x, box.y + 3 * U, box.width, 8 * U), "Connection lost",
            Label((int)(5.5f * U), ACCENT, TextAnchor.MiddleCenter, true));
        GUI.Label(new Rect(box.x + 5 * U, box.y + 13 * U, box.width - 10 * U, box.height - 27 * U),
            netLostReason + "\n\nThis game can't continue. Start a new room to play again.",
            Label((int)(3.6f * U), TEXT, TextAnchor.UpperCenter, false));
        if (GUI.Button(new Rect(box.x + box.width / 2 - 18 * U, box.y + box.height - 11 * U, 36 * U, 9 * U),
                "Leave game", Btn((int)(3.8f * U))))
        {
            LeaveMultiplayer();
        }
    }

    // ------------------------------------------------------------------
    // End-of-game summary
    // ------------------------------------------------------------------

    private sealed class PlayerSummary
    {
        public int plays, total, bingos, bestScore = -1;
        public string bestWord = "";
        public readonly List<string> words = new List<string>(); // unique, in play order
        public string Avg { get { return plays > 0 ? ((float)total / plays).ToString("0.0") : "–"; } }
        public string Best { get { return bestScore >= 0 ? bestWord + " (" + bestScore + ")" : "–"; } }
    }

    private Vector2 summaryScroll;

    // Builds per-player stats from the play log ("You played CAT for 10",
    // "AI played QUIZ for 64 (bingo)"; online: "A played ..." / "B played ...").
    private void BuildSummary(out PlayerSummary me, out PlayerSummary opp)
    {
        me = new PlayerSummary();
        opp = new PlayerSummary();
        string mine = multiplayer ? (NetIsHost ? "A" : "B") : "You";
        List<string> hist = ActivePlayHistory();
        for (int i = 0; i < hist.Count; i++)
        {
            string line = hist[i];
            int p = line.IndexOf(" played ");
            int f = line.LastIndexOf(" for ");
            if (p <= 0 || f <= p + 8) continue;
            string who = line.Substring(0, p);
            string word = line.Substring(p + 8, f - (p + 8));
            string rest = line.Substring(f + 5);
            int sp = rest.IndexOf(' ');
            int pts;
            if (!int.TryParse(sp > 0 ? rest.Substring(0, sp) : rest, out pts)) continue;
            PlayerSummary s = who == mine ? me : opp;
            s.plays++;
            s.total += pts;
            if (rest.EndsWith("(bingo)")) s.bingos++;
            if (pts > s.bestScore) { s.bestScore = pts; s.bestWord = word; }
            if (!s.words.Contains(word)) s.words.Add(word);
        }
    }

    private void DrawGameOver()
    {
        float w = VW;
        Rect box = new Rect(w * 0.05f, VH * 0.1f, w * 0.9f, VH * 0.8f);
        DrawRect(box, CARD);
        // A definition opened from the word list is drawn on top of this panel;
        // disable these controls meanwhile so they don't take its clicks.
        bool prevEnabled = GUI.enabled;
        GUI.enabled = !showDef;

        int myScore = ActiveMyScore();
        int oppScore = ActiveOppScore();
        string oppName = multiplayer ? "Opponent" : "AI";
        string result = myScore > oppScore ? "You win!" :
            (oppScore > myScore ? (multiplayer ? "Opponent wins." : "AI wins.") : "It's a tie.");
        GUI.Label(new Rect(box.x, box.y + 2 * U, box.width, 8 * U), result,
            Label((int)(5.5f * U), ACCENT, TextAnchor.MiddleCenter, true));
        GUI.Label(new Rect(box.x, box.y + 10 * U, box.width, 7 * U),
            "You " + myScore + "   ·   " + oppName + " " + oppScore,
            Label((int)(4 * U), TEXT, TextAnchor.MiddleCenter, false));
        float statsTop = box.y + 20 * U;
        GameEnd ge = ActiveEnd();
        if (ge != null && (ge.adjust[0] != 0 || ge.adjust[1] != 0))
        {
            GUI.Label(new Rect(box.x, box.y + 16.5f * U, box.width, 5 * U),
                "Includes leftover tiles:  You " + Signed(ge.adjust[MySide]) + "   ·   " + oppName + " " + Signed(ge.adjust[1 - MySide]),
                Label((int)(3.1f * U), MUTED, TextAnchor.MiddleCenter, false));
            statsTop += 4 * U;
        }

        // Stats table: label | You | AI/Opponent.
        PlayerSummary me, opp;
        BuildSummary(out me, out opp);
        float x0 = box.x + 4 * U, tw = box.width - 8 * U;
        float c0 = tw * 0.3f, c1 = tw * 0.35f;
        float y = statsTop, rh = 6 * U;
        int fs = (int)(3.4f * U);
        GUIStyle head = Label(fs, MUTED, TextAnchor.MiddleLeft, true);
        GUIStyle cell = Label(fs, TEXT, TextAnchor.MiddleLeft, false);
        GUI.Label(new Rect(x0 + c0, y, c1, rh), "You", head);
        GUI.Label(new Rect(x0 + c0 + c1, y, c1, rh), oppName, head);
        string[] labels = { "Best word", "Bingos", "Avg per play", "Words played" };
        string[] mine = { me.Best, me.bingos.ToString(), me.Avg, me.plays.ToString() };
        string[] theirs = { opp.Best, opp.bingos.ToString(), opp.Avg, opp.plays.ToString() };
        for (int i = 0; i < labels.Length; i++)
        {
            y += rh;
            GUI.Label(new Rect(x0, y, c0, rh), labels[i], Label(fs, MUTED, TextAnchor.MiddleLeft, false));
            GUI.Label(new Rect(x0 + c0, y, c1, rh), mine[i], cell);
            GUI.Label(new Rect(x0 + c0 + c1, y, c1, rh), theirs[i], cell);
        }

        // Your words as buttons -- tap one to see what it means.
        y += rh + 3 * U;
        GUI.Label(new Rect(x0, y, tw, rh), me.words.Count > 0 ? "Your words — tap one for its meaning" : "You didn't play any words.",
            Label(fs, MUTED, TextAnchor.MiddleLeft, false));
        y += rh + U;
        Rect area = new Rect(x0, y, tw, box.y + box.height - 14 * U - y);
        float bh = 7.5f * U, gap = 1.5f * U, innerW = area.width - 4 * U;
        GUIStyle wb = Btn((int)(3.2f * U));
        // Lay buttons out left-to-right, wrapping to new rows.
        List<Rect> rects = new List<Rect>(me.words.Count);
        float cx = 0, cy = 0;
        for (int i = 0; i < me.words.Count; i++)
        {
            float bw = Mathf.Max(14 * U, me.words[i].Length * 2.7f * U + 5 * U);
            if (cx > 0 && cx + bw > innerW) { cx = 0; cy += bh + gap; }
            rects.Add(new Rect(cx, cy, bw, bh));
            cx += bw + gap;
        }
        float contentH = me.words.Count > 0 ? cy + bh : 0;
        summaryScroll = GUI.BeginScrollView(area, summaryScroll, new Rect(0, 0, innerW, Mathf.Max(area.height, contentH)));
        for (int i = 0; i < me.words.Count; i++)
            if (GUI.Button(rects[i], me.words[i], wb)) ShowWordDefinition(me.words[i]);
        GUI.EndScrollView();

        if (GUI.Button(new Rect(box.x + box.width / 2 - 18 * U, box.y + box.height - 11 * U, 36 * U, 9 * U), "New Game", Btn((int)(3.8f * U))))
        {
            // Don't carry a definition/history overlay opened before the game
            // ended over onto the start screen.
            showDef = false; defScroll = Vector2.zero;
            showHistory = false; historyScroll = Vector2.zero;
            summaryScroll = Vector2.zero;
            if (multiplayer) LeaveMultiplayer();
            else { DeleteSave(); screen = ScreenState.Start; }
        }
        GUI.enabled = prevEnabled;
    }

    // ------------------------------------------------------------------
    // End-of-game leftover tiles
    // ------------------------------------------------------------------

    private static string Signed(int v)
    {
        if (v > 0) return "+" + v;
        if (v < 0) return "\u2212" + (-v); // proper minus sign
        return "\u00B10";
    }

    // Shown when the game ends, before the result panel: how it ended, the tiles
    // each player was left holding, and the points those tiles moved.
    private void DrawEndReveal()
    {
        GameEnd e = ActiveEnd();
        if (e == null) return;
        int me = MySide, opp = 1 - me;
        string oppName = multiplayer ? "Opponent" : "AI";

        DrawRect(new Rect(0, 0, VW, VH), new Color(0f, 0f, 0f, 0.5f));
        float bw = VW * 0.9f, bh = 88 * U;
        Rect box = new Rect((VW - bw) / 2f, (VH - bh) / 2f, bw, bh);
        DrawRect(box, CARD);

        string title, note;
        if (e.reason == GameEnd.WentOut)
        {
            bool iWentOut = e.outSide == me;
            title = iWentOut ? "You went out!" : (multiplayer ? "Your opponent went out" : "The AI went out");
            int pts = Mathf.Abs(e.adjust[1 - e.outSide]); // what the player left holding tiles lost
            note = iWentOut
                ? (multiplayer ? "Your opponent's" : "The AI's") + " leftover tiles are worth " + pts +
                  ". They lose " + pts + " and you gain " + pts + "."
                : "Your leftover tiles are worth " + pts + ". You lose " + pts + " and " +
                  (multiplayer ? "your opponent gains " : "the AI gains ") + pts + ".";
        }
        else
        {
            title = "Game over: no more scoring";
            note = "Six scoreless turns in a row ended the game. Each player loses the points on their leftover tiles.";
        }
        float y = box.y + 3 * U;
        GUI.Label(new Rect(box.x, y, box.width, 8 * U), title, Label((int)(5.2f * U), ACCENT, TextAnchor.MiddleCenter, true));
        y += 9 * U;
        GUI.Label(new Rect(box.x + 5 * U, y, box.width - 10 * U, 10 * U), note,
            Label((int)(3.3f * U), TEXT, TextAnchor.MiddleCenter, false));
        y += 13 * U;

        int[] finals = { 0, 0 };
        finals[me] = ActiveMyScore();
        finals[opp] = ActiveOppScore();
        y = DrawLeftoverRow(box, y, "You", e.left[me], e.adjust[me], finals[me]);
        y += 3 * U;
        y = DrawLeftoverRow(box, y, oppName, e.left[opp], e.adjust[opp], finals[opp]);

        if (GUI.Button(new Rect(box.x + box.width / 2 - 22 * U, box.y + box.height - 12 * U, 44 * U, 9 * U),
            "See final result", Btn((int)(3.8f * U))))
        {
            endRevealDone = true;
        }
    }

    // One player's line in the reveal: name, score before -> after, their leftover
    // tiles, and the points those tiles added or removed. Returns the next y.
    private float DrawLeftoverRow(Rect box, float y, string name, string tiles, int adjust, int finalScore)
    {
        float x0 = box.x + 5 * U, x1 = box.x + box.width - 5 * U;
        DrawRect(new Rect(x0 - 2 * U, y, x1 - x0 + 4 * U, 21 * U), Hex(0xFF1C2B47));
        GUI.Label(new Rect(x0, y + U, 40 * U, 6 * U), name, Label((int)(4 * U), TEXT, TextAnchor.MiddleLeft, true));
        GUI.Label(new Rect(x0, y + U, x1 - x0, 6 * U), (finalScore - adjust) + "  \u2192  " + finalScore,
            Label((int)(3.6f * U), MUTED, TextAnchor.MiddleRight, false));

        float ty = y + 8.5f * U, size = 9 * U, gap = 1.2f * U;
        if (string.IsNullOrEmpty(tiles))
        {
            GUI.Label(new Rect(x0, ty, 50 * U, size), "No tiles left", Label((int)(3.4f * U), MUTED, TextAnchor.MiddleLeft, false));
        }
        else
        {
            for (int i = 0; i < tiles.Length; i++)
                DrawTile(new Rect(x0 + i * (size + gap), ty, size, size), tiles[i], tiles[i] == '?', false, size);
        }
        Color col = adjust > 0 ? ACCENT : (adjust < 0 ? Hex(0xFFE05555) : MUTED);
        GUI.Label(new Rect(x0, ty, x1 - x0, size), Signed(adjust), Label((int)(6 * U), col, TextAnchor.MiddleRight, true));
        return y + 21 * U;
    }

    private void DrawQuitConfirm()
    {
        float w = VW;
        Rect box = new Rect(w * 0.1f, VH * 0.4f, w * 0.8f, VH * 0.16f);
        DrawRect(box, CARD);
        GUI.Label(new Rect(box.x, box.y + 2 * U, box.width, 8 * U), "Quit the game?",
            Label((int)(4.4f * U), TEXT, TextAnchor.MiddleCenter, true));
        float bw = (box.width - 6 * U) / 2f;
        float by = box.y + box.height - 11 * U;
        if (GUI.Button(new Rect(box.x + 2 * U, by, bw, 9 * U), "Cancel", Btn((int)(3.8f * U))))
        {
            showQuitConfirm = false;
        }
        if (GUI.Button(new Rect(box.x + 4 * U + bw, by, bw, 9 * U), "Quit", Btn((int)(3.8f * U))))
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
        }
    }

    private void DrawToast()
    {
        Rect r = new Rect(VW * 0.1f, VH * 0.86f, VW * 0.8f, 8 * U);
        DrawRect(r, Hex(0xEE223047));
        GUI.Label(r, toast, Label((int)(3.2f * U), TEXT, TextAnchor.MiddleCenter, false));
    }

    private void Toast(string msg)
    {
        toast = msg;
        toastUntil = Time.unscaledTime + 2.5f;
    }

    // ------------------------------------------------------------------
    // Game lifecycle + persistence
    // ------------------------------------------------------------------

    private void InitUiState()
    {
        provChar = new char[Board.N, Board.N];
        provBlank = new bool[Board.N, Board.N];
        provList = new List<int[]>();
        usedIdx = new HashSet<int>();
        exchangeSel = new HashSet<int>();
        selectedRack = -1;
        exchangeMode = false;
        busy = false;
        showDef = false;
        showBlank = false;
        showHistory = false;
        endRevealDone = false;
        overSeenAt = -1f;
        mpPlayHistory.Clear();
        lastCapturedEvent = "";
        historyScroll = Vector2.zero;
        dragRackIdx = -1;
        dragBoardR = -1; dragBoardC = -1;
        dragMoved = false;
        scoreAnimActive = false;
        scoreThen = null;
        scoreAnimSkip = false;
        scoreAnimBingoT = -1f;
        scorePops = null;
        revealWords = null;
        scoreAnimMask = null;
    }

    private void BeginGame()
    {
        game = new Game(dict, elo, System.DateTime.Now.Ticks);
        InitUiState();
        screen = ScreenState.Playing;
        SaveGame();
    }

    private void DoResume()
    {
        string data = ReadSave();
        Game g = (data != null) ? Game.Restore(dict, data) : null;
        if (g == null) { Toast("Saved game could not be loaded"); DeleteSave(); return; }
        game = g;
        elo = g.elo;
        InitUiState();
        screen = ScreenState.Playing;
        if (!game.over && !game.humanTurn) StartAiTurn();
    }

    private string SavePath { get { return System.IO.Path.Combine(Application.persistentDataPath, SAVE_FILE); } }

    private void SaveGame()
    {
        if (game == null) return;
        if (game.over) { DeleteSave(); return; }
        try { System.IO.File.WriteAllText(SavePath, game.Save()); }
        catch (System.Exception) { }
    }

    private void DeleteSave()
    {
        try { if (System.IO.File.Exists(SavePath)) System.IO.File.Delete(SavePath); }
        catch (System.Exception) { }
    }

    private bool HasSave()
    {
        try { return System.IO.File.Exists(SavePath) && new System.IO.FileInfo(SavePath).Length > 0; }
        catch (System.Exception) { return false; }
    }

    private string ReadSave()
    {
        try { return System.IO.File.ReadAllText(SavePath); }
        catch (System.Exception) { return null; }
    }

    private void OnApplicationPause(bool paused)
    {
        appPaused = paused;
        if (paused)
        {
            Application.targetFrameRate = 1; // stop render work while backgrounded
            SaveGame();
        }
        // On resume, the next ApplyFrameRate restores the appropriate rate.
    }

    private void OnApplicationQuit()
    {
        SaveGame();
    }

    // ------------------------------------------------------------------
    // Draw helpers
    // ------------------------------------------------------------------

    private static void DrawRect(Rect r, Color c)
    {
        Color old = GUI.color;
        GUI.color = c;
        GUI.DrawTexture(r, Texture2D.whiteTexture);
        GUI.color = old;
    }

    // A tile face tinted with `c`: rounded corners, a bevel lit from the top
    // left and faint wood grain, all baked into one grayscale texture so the
    // tile, blank and highlight colors still come from GUI.color.
    private static void DrawTileRect(Rect r, Color c)
    {
        Color old = GUI.color;
        GUI.color = c;
        GUI.DrawTexture(r, TileTexture, ScaleMode.StretchToFill, true);
        GUI.color = old;
    }

    private static Texture2D tileTex;
    private static Texture2D TileTexture
    {
        get
        {
            if (tileTex == null) tileTex = BuildTileTexture(128);
            return tileTex;
        }
    }

    // Bakes the lighting a normal map would give a beveled tile: a height field
    // rising over the bevel, normals from its slope, and Lambert shading from a
    // fixed top-left light, normalised so the flat face stays near full tint.
    private static Texture2D BuildTileTexture(int n)
    {
        float half = n * 0.5f;
        float radius = n * 0.12f;
        float bevel = n * 0.10f;
        float bevelHeight = bevel * 0.6f;
        // Texture space: x right, y up, z out of the tile.
        Vector3 light = new Vector3(-0.55f, 0.65f, 0.55f).normalized;

        System.Func<float, float, float> inside = (px, py) =>
        {
            float qx = Mathf.Abs(px - half) - (half - radius);
            float qy = Mathf.Abs(py - half) - (half - radius);
            float outside = new Vector2(Mathf.Max(qx, 0f), Mathf.Max(qy, 0f)).magnitude;
            float sd = outside + Mathf.Min(Mathf.Max(qx, qy), 0f) - radius;
            return -sd; // distance in from the edge
        };
        System.Func<float, float, float> height = (px, py) =>
        {
            float t = Mathf.Clamp01(inside(px, py) / bevel);
            return bevelHeight * (1f - (1f - t) * (1f - t));
        };

        Color32[] px32 = new Color32[n * n];
        for (int y = 0; y < n; y++)
        {
            for (int x = 0; x < n; x++)
            {
                float fx = x + 0.5f, fy = y + 0.5f;
                float d = inside(fx, fy);
                float alpha = Mathf.Clamp01(d + 0.5f);

                Vector3 nrm = new Vector3(
                    -(height(fx + 1f, fy) - height(fx - 1f, fy)) * 0.5f,
                    -(height(fx, fy + 1f) - height(fx, fy - 1f)) * 0.5f,
                    1f).normalized;
                float shade = 0.94f + 0.6f * (Vector3.Dot(nrm, light) - light.z);

                // A thin dark rim keeps tiles distinct on a busy board.
                shade *= Mathf.Lerp(0.78f, 1f, Mathf.Clamp01(d / 1.5f));

                // Faint horizontal wood grain.
                float warp = Mathf.PerlinNoise(fx * 0.02f, fy * 0.08f) * 3f;
                shade += 0.022f * Mathf.Sin(fy * 0.35f + warp)
                       + 0.03f * (Mathf.PerlinNoise(fx * 0.5f, fy * 0.06f) - 0.5f);

                byte v = (byte)Mathf.RoundToInt(Mathf.Clamp01(shade) * 255f);
                px32[y * n + x] = new Color32(v, v, v, (byte)Mathf.RoundToInt(alpha * 255f));
            }
        }

        Texture2D tex = new Texture2D(n, n, TextureFormat.RGBA32, true);
        tex.name = "TileFace";
        tex.wrapMode = TextureWrapMode.Clamp;
        tex.filterMode = FilterMode.Trilinear;
        tex.hideFlags = HideFlags.DontSave;
        tex.SetPixels32(px32);
        tex.Apply(true, true);
        return tex;
    }

    private static Color PremiumColor(char p)
    {
        switch (p)
        {
            case 'T': return Hex(0xFFB23A48);
            case 'D': return Hex(0xFFC77DA0);
            case '*': return Hex(0xFFC77DA0);
            case 't': return Hex(0xFF2E5E8C);
            case 'd': return Hex(0xFF4A8FBF);
            default: return Hex(0xFF1B2A44);
        }
    }

    private static string PremiumLabel(char p)
    {
        switch (p)
        {
            case 'T': return "TW";
            case 'D': return "DW";
            case '*': return "★";
            case 't': return "TL";
            case 'd': return "DL";
            default: return "";
        }
    }

    private static Color Hex(uint argb)
    {
        float a = ((argb >> 24) & 0xFF) / 255f;
        float r = ((argb >> 16) & 0xFF) / 255f;
        float g = ((argb >> 8) & 0xFF) / 255f;
        float b = (argb & 0xFF) / 255f;
        return new Color(r, g, b, a);
    }
}
