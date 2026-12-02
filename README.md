# Scrabble — Unity 6.5 version

A Scrabble game for **Unity 6.5 (6000.5.3f1)**, built mainly for Android
(portrait phones) and also runnable on Windows. Two ways to play:

- **vs. AI** — single-player against an ELO-scaled computer opponent.
- **Play Online** — 1v1 against another person over **coherence** Cloud, by
  sharing a short room code.

The game engine is a C# port of the earlier Java/Android game, with a
self-contained IMGUI front-end that draws the whole UI from code.

## Project layout

```
Assets/
  Scrabble.unity           The (empty) scene in the build -- the game spawns itself
  Scripts/
    Engine/                Pure-C# game engine (no Unity dependencies)
      ScrabbleData.cs      Letter values, tile distribution, premium board
      Dict.cs              Compact prefix trie (SOWPODS word list)
      Stemmer.cs           Inflected-form fallback for definitions
      Move.cs, Board.cs, MoveGen.cs, Bag.cs
      Ai.cs                ELO-scaled computer opponent (see "AI opponent")
      Game.cs              Single-player (human vs. AI) match rules
      PvpGame.cs           Two-human match rules, run on the host for online play
      GameEnd.cs           How a game ended + leftover-tile points (shown before the result)
    Net/
      NetworkSession.cs    coherence Cloud login, host/join by room code
      ScrabbleNetworkMatch.cs  Networked match entity: synced state + commands
    Editor/
      AndroidVersionBump.cs     Bumps the Android version on every build
      NetworkMatchPrefabSetup.cs  Generates Resources/ScrabbleNetworkMatch.prefab
    ScrabbleApp.cs         IMGUI UI + game flow + AI threading + save/resume
  Resources/
    ScrabbleNetworkMatch.prefab  CoherenceSync prefab loaded at runtime
  coherence/               coherence settings, schema and baked code (generated)
  Settings/PlayMode/2P.asset  Multiplayer Play Mode profile for 2-player testing
  Plugins/Android/gradleTemplate.properties  Runs Gradle without a daemon
  Icons/                   App icon (adaptive foreground/background)
  StreamingAssets/
    words.txt              267,751-word Collins/SOWPODS list (2–15 letters)
    defs.tsv               Offline definitions for ~95% of playable words: wordset (MIT),
                           Wiktionary (CC BY-SA 4.0), Open English WordNet (CC BY 4.0),
                           Webster's 1913 (public domain), UWU (MIT). Inflections are
                           stored as ">BASE|note" pointers that ScrabbleApp follows.
    wordfreq.tsv           How common each word is (wordfreq, CC BY-SA 4.0); limits a
                           low-ELO AI to words a beginner would know
    DEFINITIONS_CREDITS.txt  Full sources/licences for defs.tsv and wordfreq.tsv
LocalPackages/
  io.coherence.sdk-2.2.0-pre.2.tgz  coherence SDK, referenced from Packages/manifest.json
Server/                    MCP for Unity server (used by .mcp.json for AI-assisted editing)
Tools/
  AiCalibration/           Headless AI-vs-AI self-play: measures the AI and rebuilds its ELO table
Build/                     Local build output (APKs are git-ignored)
```

## Features

### Gameplay
- Full 15×15 board with premium squares, tile bag, racks, scoring
  (cross-words, letter/word premiums, 50-point bingo), pass and exchange.
  Exchanges need at least 7 tiles left in the bag.
- Drag tiles from the rack to the board (or tap a tile, then a square), move
  or recall placed tiles, choose a letter for blanks.
- Rearrange the rack by dragging, or shuffle it.
- Tap any played word to see its meaning (offline).
- Tap the last-move line to see the full history of played words.
- Step-by-step scoring reveal (letter values, then letter bonuses, word
  multipliers and bingo) in single-player.
- End-of-game leftover tiles: before the result, a panel shows how the game
  ended (who went out, or six scoreless turns), the tiles each player was left
  holding, and the points they moved (e.g. You 247 → 230, −17 · AI 348 → 365, +17).
- Game-over summary: final scores (with the leftover-tile adjustment noted),
  best word, bingos, average per play, words played.
- One-game save/resume for single-player (saved when the app is backgrounded
  or closed, to `Application.persistentDataPath/savegame.dat`).

### AI opponent
Real move-generating AI (Appel–Jacobson). Its strength scales with the ELO you
enter, in layers that switch on gradually as the rating rises:
- **Vocabulary**: weaker players only know common words (by real-world word
  frequency); two-letter words and rare words are learned gradually, and every
  word is known from about 1950.
- **Blind spots**: weaker players often miss harder plays: parallel plays and
  hooks, long plays, bingos (about 4% spotted at 600, 45% at 1500), blank plays.
- **Evaluation**: points now, plus (from about 1100) the value of the tiles
  kept, which tiles are still unseen (tile tracking), and how much a play opens
  the board for the opponent (more careful when protecting a late lead).
- **End of game**: with the bag empty the opponent's rack is known, so
  stronger players search 2–3 moves ahead (going out, blocking, not getting
  stuck). With 1–6 tiles in the bag they sample likely opponent racks and replies.
- **Accuracy**: from the moves it found, the AI aims to fall short of its best
  play by a random number of points, about 15 a turn at 300 and none at 2100.
  Exchanges need at least 7 tiles in the bag.
- Look-ahead is capped at about 0.8 s a move.

**Calibration.** ELO is mapped to strength with a table in `Ai.SkillFor`, fitted
from about 6,000 AI-vs-AI games, so rating gaps follow the Elo formula
(400 points ≈ 91% for the higher rating, 200 ≈ 76%). Re-run the calibration if
you change the AI's behaviour (see "AI calibration" below).

### Online play (coherence)
- **Play Online → enter a room code (up to 6 characters)**. One player taps
  **Host New Room**, the other enters the same code and taps **Join Room**.
- Both players sign in to coherence Cloud as guests; the room is created in the
  first available region, tagged with the code, and capped at 2 players.
- The host is authoritative: it runs `PvpGame` locally, validates every move,
  and owns the bag and both racks. The guest sends Submit/Pass/Exchange to the
  host as coherence **commands** and renders the synced public state.
- Racks are private: rack contents are never synced. The host delivers the
  guest's rack with a command sent only to the guest.
- If the opponent disconnects (phone slept, app closed, network dropped) for
  more than ~2 seconds, a **Connection lost** panel is shown with a way to
  leave the game.
- The screen is kept awake only while an online match is in progress.

### Platform
- Portrait layout designed at 1080×2340 and scaled to fit any screen,
  including wide desktop windows.
- Adaptive frame rate to save battery: 60 fps while animating or touching,
  30 fps while waiting on the opponent online, 15 fps when idle, 1 fps in the background.
- On PC, **Esc** closes the word-history panel or asks to quit.
- Version number on the start screen (MAJOR.MINOR.BUILD, e.g. 1.1.4).

## Requirements
- **Unity 6000.5.3f1** with **Android Build Support** (Android SDK & NDK Tools +
  OpenJDK) installed via Unity Hub.
- The coherence SDK is included in `LocalPackages/` and installs automatically.
- For online play, the project is linked to the coherence Cloud project
  **ScrabbleEducation** (see `Assets/coherence/RuntimeSettings.asset`), which
  needs Rooms enabled in the coherence dashboard.

## Run it in the Editor
1. Open this folder as a project in Unity Hub (it will match 6000.5.3f1).
2. Press **Play**. The game bootstraps itself via
   `[RuntimeInitializeOnLoadMethod]` — no scene objects, EventSystem or Canvas
   are needed. The UI is IMGUI, so it works regardless of the Input System setting.

On first open, `NetworkMatchPrefabSetup` creates
`Assets/Resources/ScrabbleNetworkMatch.prefab` if it's missing (also available
under **Tools → Scrabble → Create Network Match Prefab**). If you change the
`[Sync]` fields or `[Command]` methods on `ScrabbleNetworkMatch`, re-bake from
the coherence menu so the generated code in `Assets/coherence/baked` matches,
then **coherence → Upload Schema** so Cloud rooms accept the new schema. Both
phones in an online game need builds with the same schema.

### Testing online play in the Editor
Use **Multiplayer Play Mode** (Window → Multiplayer → Multiplayer Play Mode)
with the `2P` profile to run a second player alongside the main Editor: host a
room in one, join with the same code in the other.

## Build an Android APK
The project is already set up for Android: `Assets/Scrabble.unity` is in the
build list, the package name is `com.shaderpark.scrabble`, scripting backend
is IL2CPP, target architecture is ARM64, and the minimum API level is 26.

1. Open **File → Build Profiles**, select **Android** (switch platform if needed).
2. **Build** (or **Build and Run** with a device attached). The `Build/`
   folder is the usual output location (e.g. `Scrabble_1.1.4_test.apk`);
   APKs are git-ignored.

Versioning is automatic: before every Android build `AndroidVersionBump`
increments the version code (so each APK installs as an update over the last)
and sets the version name to MAJOR.MINOR.BUILD. To start a new MAJOR.MINOR,
change **Player Settings → Version** (e.g. to `1.2`); the build number keeps
counting up.

Notes:
- `words.txt` / `defs.tsv` / `wordfreq.tsv` are read at runtime from
  StreamingAssets with `UnityWebRequest` (required on Android, where they live
  inside the APK). First launch spends about a second loading them on a
  background thread.
- `Assets/Plugins/Android/gradleTemplate.properties` disables the Gradle
  daemon, which avoids "Unable to establish loopback connection" errors on
  locked-down machines.

## AI calibration
`Tools/AiCalibration` is a small .NET console tool that compiles the game's
engine (`Assets/Scripts/Engine`) and plays AI-vs-AI games headlessly, with no
Unity needed. It needs the **.NET 8 SDK** (or newer). Unity ignores the folder
because it's outside `Assets/`. Run it from that folder:

```
cd Tools/AiCalibration
dotnet run -c Release -- validate               # do rating gaps match the Elo formula?
dotnet run -c Release -- match 1500 1900        # one pairing in detail
dotnet run -c Release -- calibrate              # re-measure and print a new ELO table
dotnet run -c Release -- fit results/*.csv      # re-fit from saved runs (e.g. combine several)
dotnet run -c Release -- endcheck               # check end-of-game leftover-tile records
```

Options: `--games N` (default 300), `--threads N` (default: all cores),
`--seed N`, `--elo E` (endcheck).

After changing how the AI plays (`Ai.cs`), run `calibrate`, paste the printed
`CalibElo` table into `Ai.cs`, and then run `validate` to confirm. On a 2-core
machine a full calibration at 300 games per pair takes about an hour; it scales
with cores. The higher skills are slower because they look ahead. Each run's raw
results are saved to `Tools/AiCalibration/results/` (git-ignored). More games
mean less noise: at 300 games, a 9% result is accurate to about ±3 points.

## AI-assisted editing (MCP for Unity)
`.mcp.json` registers the bundled MCP for Unity server in `Server/` (run with
`uv`), so an MCP client such as Claude Code can inspect and edit the open
project. Claude Code skills for coherence and Unity MCP live in `.claude/skills/`.
See `Server/README.md` for setup.
