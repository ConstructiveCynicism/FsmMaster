// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;

namespace FsmMaster;

// What the smoke runner needs from the game it is driving, supplied by each loader since the title-screen
// and save-loading surface differs per game build. Everything the runner does with the mod itself is the
// same on every platform and lives in FsmSmokeRunner.
internal interface ISmokeGame
{
    // The title screen is up and interactive - the moment a save can be loaded.
    bool IsAtMainMenu { get; }

    // The loaded save has finished entering its scene and the player is in control.
    bool IsInGameplay { get; }

    string SceneName { get; }

    // Kicks off loading the given 1-based save slot and continuing into it, the same way the title
    // screen's own save-slot button does. Asynchronous: IsInGameplay reports completion.
    void BeginLoadSave(int slot);

    // Asks the loader to unload and reload this mod in place, the way a developer's hot-reload does, and
    // returns whether that was started. Only Silksong's ScriptEngine can; the Hollow Knight loaders have
    // no such mechanism and return false.
    bool TryRequestReload();
}

// An unattended end-to-end check that the mod comes up in a real game: launch, load a save, open the
// overlay and a graph tab, take a screenshot, write a result file, quit. Armed only by the FSMMASTER_SMOKE
// environment variable (see IsEnabled), so a shipped build carries this but never runs it unless the
// process was started by tools/Invoke-SmokeTest.ps1 or something doing the same job by hand. The script
// backs up and restores save data around the run; this code only ever reads a save and never writes one.
//
// With FSMMASTER_SMOKE_RELOAD set the run has two halves: the first does everything above, then asks the
// loader to hot-reload the mod instead of quitting; the second half (a fresh instance, started by the
// reload into a game already in play) opens the overlay again on the same room and only then quits. The
// marker file in the output directory is how the second instance knows it is the second.
//
// Environment:
//   FSMMASTER_SMOKE=1               arms the run
//   FSMMASTER_SMOKE_OUT=<dir>       where result.json, the screenshot and the runner's own log go
//                                   (default: <persistentDataPath>/FsmMasterData/Smoke)
//   FSMMASTER_SMOKE_SLOT=<1-4>      save slot to load (default 1)
//   FSMMASTER_SMOKE_TIMEOUT=<sec>   per-stage wait before the run is failed (default 120)
//   FSMMASTER_SMOKE_RELOAD=1        also exercise a hot reload (Silksong only)
internal static class FsmSmokeTest
{
    public static bool IsEnabled => ReadFlag("FSMMASTER_SMOKE");

    public static bool ReloadRequested => ReadFlag("FSMMASTER_SMOKE_RELOAD");

    public static string OutputDirectory
    {
        get
        {
            string? value = Environment.GetEnvironmentVariable("FSMMASTER_SMOKE_OUT");
            return string.IsNullOrEmpty(value) ? Path.Combine(FsmSaveDataStore.DataDirectory, "Smoke") : value!;
        }
    }

    public static int Slot => ReadInt("FSMMASTER_SMOKE_SLOT", 1);

    public static float StageTimeoutSeconds => ReadInt("FSMMASTER_SMOKE_TIMEOUT", 120);

    private static bool ReadFlag(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static int ReadInt(string name, int fallback)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0 ? parsed : fallback;
    }
}

// The run itself, as an IEnumerator for whichever MonoBehaviour the loader has to StartCoroutine it on.
// Every stage is bounded by FsmSmokeTest.StageTimeoutSeconds and every failure still writes result.json,
// so the script driving the game never has to guess what happened from a log tail.
internal sealed class FsmSmokeRunner
{
    private const string ReloadMarkerFileName = "reload.marker";

    private readonly ISmokeGame _game;
    private readonly FsmGraphOverlay _overlay;
    private readonly FsmTabManager _tabs;
    private readonly IFsmLog _log;
    private readonly string _platform;

    private readonly string _outputDirectory = FsmSmokeTest.OutputDirectory;
    private readonly float _startedAt = Time.realtimeSinceStartup;
    private readonly List<string> _notes = new();
    private StreamWriter? _runLog;

    private string? _failure;
    private string _failureStage = "";

    public FsmSmokeRunner(ISmokeGame game, FsmGraphOverlay overlay, FsmTabManager tabs, IFsmLog log, string platform)
    {
        _game = game;
        _overlay = overlay;
        _tabs = tabs;
        _log = log;
        _platform = platform;
    }

    public IEnumerator Run()
    {
        string stage = "start";
        string sceneName = "";
        string tabFsm = "";
        string screenshotPath = "";
        int fsmCount = 0;
        int liveFsmCount = 0;

        bool reloadWanted = FsmSmokeTest.ReloadRequested;
        string markerPath = Path.Combine(_outputDirectory, ReloadMarkerFileName);
        bool afterReload = reloadWanted && File.Exists(markerPath);

        try
        {
            Directory.CreateDirectory(_outputDirectory);
            _runLog = new StreamWriter(Path.Combine(_outputDirectory, "smoke.log"), append: afterReload) { AutoFlush = true };
        }
        catch (Exception ex)
        {
            _log.LogError($"[FsmMaster][smoke] Can't open the output directory '{_outputDirectory}': {ex.Message}");
        }

        Note($"smoke run started for {_platform}; slot {FsmSmokeTest.Slot}, stage timeout {FsmSmokeTest.StageTimeoutSeconds}s"
            + (afterReload ? " - second half, after a hot reload" : reloadWanted ? " - first half, a hot reload follows" : ""));

        // The title screen takes a few seconds of logos and fades to arrive, and the loader itself is
        // constructed well before that; polling anything game-side earlier only produces log noise.
        yield return new WaitForSecondsRealtime(afterReload ? 1f : 3f);

        // A reloaded instance arrives in a game that is already in play, and so does anyone who armed the
        // run by hand from a save - neither has a title screen to wait for.
        bool alreadyInGame = false;
        try
        {
            alreadyInGame = _game.IsInGameplay;
        }
        catch (Exception)
        {
            // Treated as "not in game"; the main-menu wait below reports anything persistent.
        }

        if (alreadyInGame)
        {
            Note("already in gameplay; skipping the title screen and save load");
        }
        else
        {
            stage = "wait-main-menu";
            IEnumerator wait = WaitUntil(() => _game.IsAtMainMenu, stage);
            while (wait.MoveNext())
            {
                yield return wait.Current;
            }

            if (!Failed)
            {
                // The menu reports interactive a frame or two before its own fade-in finishes.
                yield return new WaitForSecondsRealtime(1.5f);

                stage = "load-save";
                try
                {
                    _game.BeginLoadSave(FsmSmokeTest.Slot);
                    Note($"began loading save slot {FsmSmokeTest.Slot}");
                }
                catch (Exception ex)
                {
                    Fail(stage, ex.ToString());
                }
            }

            if (!Failed)
            {
                stage = "wait-gameplay";
                wait = WaitUntil(() => _game.IsInGameplay, stage);
                while (wait.MoveNext())
                {
                    yield return wait.Current;
                }
            }

            if (!Failed)
            {
                // Let the room finish spawning: the overlay's own scene scan has run on sceneLoaded, but
                // enemies and pooled objects keep activating for a moment after the hero gains control.
                yield return new WaitForSecondsRealtime(2f);
            }
        }

        if (!Failed)
        {
            stage = "open-overlay";
            try
            {
                sceneName = _game.SceneName;
                _overlay.Show();
                Note($"overlay shown in scene '{sceneName}'; visible={_overlay.IsVisible}");
                if (!_overlay.IsVisible)
                {
                    Fail(stage, "FsmGraphOverlay.Show() left IsVisible false.");
                }
            }
            catch (Exception ex)
            {
                Fail(stage, ex.ToString());
            }
        }

        if (!Failed)
        {
            yield return null;

            stage = "open-tab";
            try
            {
                FsmSnapshot? snapshot = _overlay.CurrentSnapshot;
                if (snapshot == null)
                {
                    Fail(stage, "The overlay has no snapshot after the scene loaded.");
                }
                else
                {
                    fsmCount = snapshot.Fsms.Count;
                    FsmIdentityInfo? chosen = null;
                    foreach (FsmIdentityInfo identity in snapshot.Fsms)
                    {
                        if (identity.IsPrefab || identity.Template != null || identity.Component == null)
                        {
                            continue;
                        }

                        liveFsmCount++;
                        // Prefer something standing in the room over a persistent manager object, and an FSM
                        // with a few states over a one-state proxy, so the screenshot shows a graph a player
                        // would actually open rather than a single unlabelled box fitted to the screen.
                        if (chosen == null || Score(identity, sceneName) > Score(chosen, sceneName))
                        {
                            chosen = identity;
                        }
                    }

                    if (chosen == null)
                    {
                        Fail(stage, $"No live FSM to open a tab for ({fsmCount} entries in the snapshot, none live).");
                    }
                    else
                    {
                        _tabs.OpenOrFocus(chosen);
                        tabFsm = chosen.FsmKey;
                        Note($"opened a tab for '{tabFsm}' ({liveFsmCount} live of {fsmCount} discovered FSMs)");
                    }
                }
            }
            catch (Exception ex)
            {
                Fail(stage, ex.ToString());
            }
        }

        if (!Failed)
        {
            // Several frames so the retained graph meshes and the uGUI panels have all been built and drawn
            // at least once before the capture.
            yield return new WaitForSecondsRealtime(1.5f);

            stage = "screenshot";
            screenshotPath = Path.Combine(_outputDirectory, reloadWanted && !afterReload ? "screenshot-before-reload.png" : "screenshot.png");
            try
            {
                if (File.Exists(screenshotPath))
                {
                    File.Delete(screenshotPath);
                }

                CaptureScreenshot(screenshotPath);
            }
            catch (Exception ex)
            {
                Fail(stage, ex.ToString());
            }

            if (!Failed)
            {
                // The capture lands at the end of the frame, asynchronously on some engine versions.
                float deadline = Time.realtimeSinceStartup + 10f;
                while (!File.Exists(screenshotPath) && Time.realtimeSinceStartup < deadline)
                {
                    yield return null;
                }

                if (!File.Exists(screenshotPath))
                {
                    Note("screenshot never appeared on disk (continuing; the result still records the run)");
                    screenshotPath = "";
                }
                else
                {
                    Note($"screenshot written to {screenshotPath}");
                }
            }
        }

        // First half of a reload run: record what happened so far, then hand over to the loader's reload.
        // The result of the whole run is the second half's, written by the instance the reload creates.
        if (!Failed && reloadWanted && !afterReload)
        {
            stage = "hot-reload";
            WriteResult("result-before-reload.json", ok: true, stage, sceneName, fsmCount, liveFsmCount, tabFsm, screenshotPath, afterReload: false);
            bool started = false;
            try
            {
                File.WriteAllText(markerPath, DateTime.Now.ToString("o", CultureInfo.InvariantCulture));
                started = _game.TryRequestReload();
            }
            catch (Exception ex)
            {
                Fail(stage, ex.ToString());
            }

            if (started)
            {
                Note("hot reload requested; this instance is being unloaded, the reloaded one finishes the run");
                _runLog?.Dispose();
                yield break;
            }

            if (!Failed)
            {
                Fail(stage, "This loader has no hot reload to exercise.");
            }
        }

        if (!Failed)
        {
            stage = "done";
        }

        WriteResult("result.json", ok: !Failed, stage, sceneName, fsmCount, liveFsmCount, tabFsm, screenshotPath, afterReload);

        // Give the result file and the game's own log a moment to flush before the process goes away.
        yield return new WaitForSecondsRealtime(1f);
        Note("quitting");
        _runLog?.Dispose();
        Application.Quit();
    }

    private bool Failed => _failure != null;

    private static int Score(FsmIdentityInfo identity, string sceneName)
    {
        int score = identity.SceneBucket == sceneName ? 2 : 0;
        try
        {
            if (identity.Component.FsmStates.Length >= 3)
            {
                score += 1;
            }
        }
        catch (Exception)
        {
            // An FSM that can't report its states is still openable; it just isn't preferred.
        }

        return score;
    }

    private void Fail(string stage, string error)
    {
        if (_failure != null)
        {
            return;
        }

        _failure = error;
        _failureStage = stage;
        Note($"FAILED at {stage}: {error}");
    }

    private IEnumerator WaitUntil(Func<bool> condition, string stage)
    {
        float deadline = Time.realtimeSinceStartup + FsmSmokeTest.StageTimeoutSeconds;
        float nextNote = Time.realtimeSinceStartup + 10f;
        while (true)
        {
            bool satisfied;
            try
            {
                satisfied = condition();
            }
            catch (Exception ex)
            {
                // A getter on a half-initialised game object throws for a frame or two early on; only a
                // persistent throw is a failure, and the timeout turns it into one.
                satisfied = false;
                if (Time.realtimeSinceStartup >= nextNote)
                {
                    Note($"{stage}: probe threw {ex.GetType().Name}: {ex.Message}");
                }
            }

            if (satisfied)
            {
                Note($"{stage}: reached after {Elapsed:0.0}s");
                yield break;
            }

            if (Time.realtimeSinceStartup >= deadline)
            {
                Fail(stage, $"timeout after {FsmSmokeTest.StageTimeoutSeconds:0}s waiting for {stage}");
                yield break;
            }

            if (Time.realtimeSinceStartup >= nextNote)
            {
                Note($"{stage}: still waiting ({Elapsed:0}s)");
                nextNote += 10f;
            }

            yield return null;
        }
    }

    private float Elapsed => Time.realtimeSinceStartup - _startedAt;

    private void Note(string message)
    {
        _notes.Add(message);
        _log.LogInfo($"[FsmMaster][smoke] {message}");
        try
        {
            _runLog?.WriteLine($"[{Elapsed,7:0.00}] {message}");
        }
        catch (Exception)
        {
            // The run log is a convenience; losing a line of it must not fail the run.
        }
    }

    // ScreenCapture is resolved at runtime rather than referenced: the net35 Core is compiled against
    // Unity 5.6, which has only Application.CaptureScreenshot, yet also runs on 1.4.3.2's Unity 2017.4,
    // where that method throws NotSupportedException and the ScreenCapture class it points at lives in a
    // module the 5.6 reference set doesn't have; and the CI reference stubs for the net472 build carry
    // only the modules Core already needed. One reflective lookup covers every engine, with the legacy
    // call as the fallback where it still exists.
    private static void CaptureScreenshot(string path)
    {
        System.Type? screenCapture = System.Type.GetType("UnityEngine.ScreenCapture, UnityEngine.ScreenCaptureModule", throwOnError: false);
        if (screenCapture == null)
        {
            foreach (System.Reflection.Assembly assembly in System.AppDomain.CurrentDomain.GetAssemblies())
            {
                screenCapture = assembly.GetType("UnityEngine.ScreenCapture", throwOnError: false);
                if (screenCapture != null)
                {
                    break;
                }
            }
        }

        System.Reflection.MethodInfo? capture = screenCapture?.GetMethod("CaptureScreenshot", new[] { typeof(string) });
        if (capture != null)
        {
            capture.Invoke(null, new object[] { path });
            return;
        }

#if NET35
        Application.CaptureScreenshot(path);
#else
        throw new InvalidOperationException("UnityEngine.ScreenCapture not found in any loaded assembly.");
#endif
    }

    private void WriteResult(string fileName, bool ok, string stage, string sceneName, int fsmCount, int liveFsmCount, string tabFsm, string screenshotPath, bool afterReload)
    {
        var json = new StringBuilder();
        json.Append("{\n");
        json.Append($"  \"ok\": {(ok ? "true" : "false")},\n");
        json.Append($"  \"platform\": \"{Escape(_platform)}\",\n");
        json.Append($"  \"stage\": \"{Escape(ok ? stage : _failureStage)}\",\n");
        json.Append($"  \"error\": \"{Escape(_failure ?? "")}\",\n");
        json.Append($"  \"afterHotReload\": {(afterReload ? "true" : "false")},\n");
        json.Append($"  \"scene\": \"{Escape(sceneName)}\",\n");
        json.Append($"  \"fsmCount\": {fsmCount},\n");
        json.Append($"  \"liveFsmCount\": {liveFsmCount},\n");
        json.Append($"  \"tabFsm\": \"{Escape(tabFsm)}\",\n");
        json.Append($"  \"overlayVisible\": {(_overlay.IsVisible ? "true" : "false")},\n");
        json.Append($"  \"openTabs\": {_tabs.Tabs.Count},\n");
        json.Append($"  \"screenshot\": \"{Escape(screenshotPath)}\",\n");
        json.Append($"  \"unityVersion\": \"{Escape(Application.unityVersion)}\",\n");
        json.Append($"  \"elapsedSeconds\": {Elapsed.ToString("0.0", CultureInfo.InvariantCulture)},\n");
        json.Append("  \"notes\": [\n");
        for (int i = 0; i < _notes.Count; i++)
        {
            json.Append($"    \"{Escape(_notes[i])}\"{(i < _notes.Count - 1 ? "," : "")}\n");
        }

        json.Append("  ]\n}\n");

        try
        {
            Directory.CreateDirectory(_outputDirectory);
            File.WriteAllText(Path.Combine(_outputDirectory, fileName), json.ToString());
        }
        catch (Exception ex)
        {
            _log.LogError($"[FsmMaster][smoke] Couldn't write {fileName}: {ex}");
        }

        if (ok)
        {
            _log.LogInfo($"[FsmMaster][smoke] PASS ({stage}) - {_platform}: overlay open on '{tabFsm}' in '{sceneName}'.");
        }
        else
        {
            _log.LogError($"[FsmMaster][smoke] FAIL - {_platform} at {_failureStage}: {_failure}");
        }
    }

    private static string Escape(string value)
    {
        var sb = new StringBuilder(value.Length + 8);
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < ' ')
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        return sb.ToString();
    }
}
