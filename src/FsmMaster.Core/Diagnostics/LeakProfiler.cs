// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using UnityEngine;

namespace FsmMaster;

// Crash-survivable memory sampler for finding what grows while the overlay UI is open.
//
// Why this does not use IFsmLog: every loader's IFsmLog implementation forwards into that loader's own
// buffered disk log writer, so a hard process death discards whatever has not been flushed yet - which
// is exactly the last seconds of data a crash investigation needs. This owns its own file handle and
// flushes after every single row, which pushes the bytes into the OS cache; those survive the process
// dying. Only a machine-level power cut loses them.
//
// One row per frame rather than a periodic summary, for the same reason: if the process dies seconds
// after the UI opens, a two-second rolling average is still sitting in memory unwritten when it goes,
// and a windowed average would not localise the growth anyway.
//
// The row-building path allocates nothing (reused StringBuilder, reused char buffer, manual integer
// formatting). That is not micro-optimisation for its own sake - an allocating logger perturbs the
// managed heap it is trying to measure and would show up as a leak signal of its own.
internal sealed class LeakProfiler
{
    // The Unity object census walks every loaded object of a type, which allocates a large array and is
    // far too expensive per frame. Sampled on this interval instead, with the last reading repeated on
    // intervening rows so the column stays readable in a spreadsheet.
    // Raised well above the original 300 after the first real capture: the census allocates an array of
    // every loaded object of each type (~30k GameObjects on a normal scene), which at 300 frames was
    // contributing a measurable share of the very managed growth this file exists to measure.
    private const int CensusIntervalFrames = 3000;

    // A drop in the total heap larger than this is taken to be a garbage collection rather than noise.
    // Real collections here reclaim hundreds of megabytes, so the exact value is not delicate.
    private const long CollectionDetectionDropBytes = 1024L * 1024L;

    // Tripwire thresholds. Growth over the first reading rather than an absolute, since the host game's
    // own baseline footprint varies by platform and scene and is not what is being measured. Keyed off
    // the post-collection floor rather than the raw heap: the raw heap climbing is expected and normal
    // between collections, and only the floor climbing means memory is actually being retained.
    private const long TripwireFloorGrowthBytes = 768L * 1024L * 1024L;
    private const long TripwireLiveCanvasObjects = 200_000L;

    private readonly IFsmLog _log;
    private readonly string _directory;

    // Reused across every row. _rowChars exists because there is no net35-safe way to hand a
    // StringBuilder to a StreamWriter without going through ToString() and allocating a string per row.
    private readonly StringBuilder _row = new();
    private char[] _rowChars = new char[1024];

    private FileStream? _stream;
    private StreamWriter? _writer;
    private string? _path;

    // Cached rather than re-fetched per sample: Process.GetCurrentProcess() allocates an object and an
    // OS handle on every call. Refresh() is what makes the cached instance re-read its counters, and
    // omitting it is the classic way to end up logging one constant value forever.
    private Process? _process;
    private bool _processMetricsUnavailable;

    private long _startTimestamp;
    private long _frame;

    // The heap immediately after the most recently observed collection, and the first such reading, which
    // is the baseline every later one is compared against. Both -1 until a collection has been seen.
    private long _floorBytes = -1;
    private long _baselineFloorBytes = -1;
    private long _lastFloorFrame;
    private long _previousManagedBytes = -1;

    private int _censusGameObjects;
    private int _censusMeshes;
    private int _censusTextures;
    private int _censusMaterials;

    private bool _tripwireFired;
    private bool _writeFailed;

    // Invoked once if a tripwire threshold is crossed. Wired by FsmGraphOverlay to force the whole UI
    // down, which converts an unsurvivable crash into a survivable readout: the trace is on disk and
    // the game is still running to be inspected.
    internal Action? OnTripwire { get; set; }

    internal LeakProfiler(IFsmLog log, string directory)
    {
        _log = log;
        _directory = directory;
    }

    internal string? FilePath => _path;

    internal bool Start()
    {
        if (_writer != null)
        {
            return true;
        }

        try
        {
            Directory.CreateDirectory(_directory);

            // Load generation is in the file name so consecutive ScriptEngine reloads within one session
            // each get their own file instead of racing for one handle.
            string name = string.Format(
                "FsmMaster.leak.{0}.gen{1}.csv",
                DateTime.Now.ToString("yyyyMMdd-HHmmss"),
                LeakCounters.LoadGeneration);
            _path = Path.Combine(_directory, name);

            // FileShare.ReadWrite so the file can be tailed live from another process while the game
            // still holds it open.
            _stream = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);

            // UTF8Encoding(false), not Encoding.UTF8: the latter emits a byte-order mark, which lands in
            // front of the first column name and makes plain CSV readers see a header called "﻿rame"
            // instead of "frame".
            _writer = new StreamWriter(_stream, new UTF8Encoding(false));

            _startTimestamp = Stopwatch.GetTimestamp();

            // Header is written and flushed immediately, so even a run that dies three seconds later
            // leaves a file that opens cleanly rather than a zero-byte stub.
            _writer.WriteLine(
                "frame,ms,event,uiOpen,scene,gen,managedKB,floorKB,floorFrame,gc0,gc1,gc2,privKB,workingKB,"
                    + "liveCanvasObjects,canvasCreated,canvasDestroyed,eventTriggers,liveMeshes,"
                    + "liveUiCommon,panelRebuilds,unityGameObjects,unityMeshes,unityTextures,unityMaterials");
            Flush();

            // Secondary lifeline only. A managed unhandled exception still gets a final marker written,
            // but a native crash bypasses this entirely - which is why per-row flushing above is the
            // primary mechanism and this is not relied upon.
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;

            _log.LogWarning("[FsmMaster] Leak profiler active, writing " + _path);
            return true;
        }
        catch (Exception e)
        {
            _log.LogError("[FsmMaster] Leak profiler could not open its log file: " + e.Message);
            Cleanup();
            return false;
        }
    }

    // One row per frame. uiOpen is the whole point of the exercise: it lets the same session's UI-closed
    // frames act as the control for its UI-open frames, so the host game's own background drift does not
    // have to be guessed at.
    internal void Sample(bool uiOpen, string sceneName)
    {
        if (_writer == null || _writeFailed)
        {
            return;
        }

        _frame++;

        if (_frame % CensusIntervalFrames == 1)
        {
            RefreshCensus();
        }

        WriteRow(uiOpen, sceneName, null);
        CheckTripwire();
    }

    // Records the heap immediately after each garbage collection. That post-collection level is what
    // separates a real leak from churn: a level that climbs from one collection to the next is memory
    // that is still reachable and cannot be reclaimed, while a flat level under a fast-rising raw heap is
    // garbage - expensive in GC pressure, but not a leak, and fixed somewhere else entirely.
    //
    // Collections are detected rather than forced. Forcing does not work on this runtime: GC.Collect()
    // followed by GC.GetTotalMemory(true) was measured reclaiming exactly zero bytes every time, because
    // Unity's collector ignores the request. Real collections here only happen when the heap reaches its
    // own ceiling, so the sampling rate for this column is whatever the game's allocation rate produces -
    // roughly one reading every couple of minutes at the churn rates seen so far.
    private void TrackCollections(long managedBytes)
    {
        if (_previousManagedBytes >= 0 && managedBytes < _previousManagedBytes - CollectionDetectionDropBytes)
        {
            _floorBytes = managedBytes;
            _lastFloorFrame = _frame;

            // The first observed collection, not the session's opening heap, is the baseline: everything
            // allocated during startup and the UI's first build is still uncollected garbage before then,
            // so an earlier baseline would be measuring the startup transient rather than retention.
            if (_baselineFloorBytes < 0)
            {
                _baselineFloorBytes = managedBytes;
            }
        }

        _previousManagedBytes = managedBytes;
    }

    // Free-text marker row for delimiting phases of a test run (UI opened, scene loaded, "about to do
    // the thing that crashes it"). Written through the same flushed path as a sample row.
    internal void Mark(string label, bool uiOpen, string sceneName)
    {
        if (_writer == null || _writeFailed)
        {
            return;
        }

        WriteRow(uiOpen, sceneName, label);
    }

    private void WriteRow(bool uiOpen, string sceneName, string? label)
    {
        GetProcessMemory(out long privateBytes, out long workingSet);

        long managedBytes = GC.GetTotalMemory(false);
        TrackCollections(managedBytes);

        _row.Length = 0;

        AppendLong(_frame);
        Comma();
        AppendLong((Stopwatch.GetTimestamp() - _startTimestamp) * 1000L / Stopwatch.Frequency);
        Comma();
        AppendField(label ?? "");
        Comma();
        _row.Append(uiOpen ? '1' : '0');
        Comma();
        AppendField(sceneName);
        Comma();
        AppendLong(LeakCounters.LoadGeneration);
        Comma();

        AppendLong(managedBytes / 1024L);
        Comma();

        // Repeated on every row between collections rather than left blank, so the column plots directly
        // as a step function instead of needing the gaps filled in first. floorFrame says which frame the
        // current value was actually taken on.
        AppendLong(_floorBytes < 0 ? -1 : _floorBytes / 1024L);
        Comma();
        AppendLong(_lastFloorFrame);
        Comma();
        AppendLong(GC.CollectionCount(0));
        Comma();
        AppendLong(GC.CollectionCount(1));
        Comma();
        AppendLong(GC.CollectionCount(2));
        Comma();
        AppendLong(privateBytes / 1024L);
        Comma();
        AppendLong(workingSet / 1024L);
        Comma();

        AppendLong(LeakCounters.LiveCanvasObjects);
        Comma();
        AppendLong(LeakCounters.CanvasObjectsCreated);
        Comma();
        AppendLong(LeakCounters.CanvasObjectsDestroyed);
        Comma();
        AppendLong(LeakCounters.EventTriggerEntries);
        Comma();
        AppendLong(LeakCounters.LiveGraphMeshes);
        Comma();
        AppendLong(LeakCounters.LiveUiCommonObjects);
        Comma();
        AppendLong(LeakCounters.PanelRebuilds);
        Comma();

        AppendLong(_censusGameObjects);
        Comma();
        AppendLong(_censusMeshes);
        Comma();
        AppendLong(_censusTextures);
        Comma();
        AppendLong(_censusMaterials);

        FlushRow();
    }

    private void FlushRow()
    {
        try
        {
            int length = _row.Length;
            if (_rowChars.Length < length)
            {
                _rowChars = new char[Mathf.NextPowerOfTwo(length)];
            }

            _row.CopyTo(0, _rowChars, 0, length);
            _writer!.Write(_rowChars, 0, length);
            _writer.Write('\n');
            Flush();
        }
        catch (Exception e)
        {
            // Latched: a failing write every frame would otherwise spam the loader log at frame rate,
            // which is its own way of making a crash harder to investigate.
            _writeFailed = true;
            _log.LogError("[FsmMaster] Leak profiler write failed, sampling stopped: " + e.Message);
        }
    }

    // Both flushes matter and neither is redundant: the StreamWriter one moves buffered characters into
    // the FileStream, the FileStream one hands them to the OS. Data that has reached the OS survives the
    // process being killed, which is the entire design goal here.
    private void Flush()
    {
        _writer!.Flush();
        _stream!.Flush();
    }

    private void GetProcessMemory(out long privateBytes, out long workingSet)
    {
        privateBytes = 0;
        workingSet = 0;

        if (_processMetricsUnavailable)
        {
            return;
        }

        try
        {
            _process ??= Process.GetCurrentProcess();
            _process.Refresh();
            privateBytes = _process.PrivateMemorySize64;
            workingSet = _process.WorkingSet64;
        }
        catch (Exception e)
        {
            // These are the columns that show native growth, so losing them is worth one loud warning:
            // without them a leaked GameObject or Mesh is invisible, since it costs next to nothing on
            // the managed heap. The per-object counters still work, so sampling continues regardless.
            _processMetricsUnavailable = true;
            _log.LogWarning(
                "[FsmMaster] Leak profiler cannot read process memory counters on this runtime ("
                    + e.Message
                    + "); privKB/workingKB will read 0. Native growth must be read from the object counters instead.");
        }
    }

    // Counts every loaded object of each type, including ones belonging to the host game - the absolute
    // value is not meaningful on its own, only its slope. Non-generic overload for the widest runtime
    // compatibility across the supported engine versions.
    private void RefreshCensus()
    {
        try
        {
            _censusGameObjects = Resources.FindObjectsOfTypeAll(typeof(GameObject)).Length;
            _censusMeshes = Resources.FindObjectsOfTypeAll(typeof(Mesh)).Length;
            _censusTextures = Resources.FindObjectsOfTypeAll(typeof(Texture2D)).Length;
            _censusMaterials = Resources.FindObjectsOfTypeAll(typeof(Material)).Length;
        }
        catch (Exception)
        {
            _censusGameObjects = -1;
            _censusMeshes = -1;
            _censusTextures = -1;
            _censusMaterials = -1;
        }
    }

    private void CheckTripwire()
    {
        if (_tripwireFired)
        {
            return;
        }

        bool canvasBreach = LeakCounters.LiveCanvasObjects > TripwireLiveCanvasObjects;
        bool memoryBreach = _baselineFloorBytes > 0
            && _floorBytes - _baselineFloorBytes > TripwireFloorGrowthBytes;

        if (!canvasBreach && !memoryBreach)
        {
            return;
        }

        _tripwireFired = true;

        string reason = canvasBreach
            ? "live canvas objects " + LeakCounters.LiveCanvasObjects
            : "retained heap grew past the threshold over baseline";

        _log.LogError(
            "[FsmMaster] Leak tripwire fired ("
                + reason
                + "). Tearing the UI down so the trace on disk stays readable: "
                + _path);

        Mark("TRIPWIRE:" + reason, uiOpen: true, sceneName: "");

        try
        {
            OnTripwire?.Invoke();
        }
        catch (Exception e)
        {
            _log.LogError("[FsmMaster] Leak tripwire teardown threw: " + e.Message);
        }
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (_writer == null || _writeFailed)
        {
            return;
        }

        Mark("UNHANDLED:" + (e.ExceptionObject as Exception)?.GetType().Name, uiOpen: true, sceneName: "");
    }

    // Symmetric with Start, and mandatory: the file handle is plugin-lifetime state, so a ScriptEngine
    // reload that skipped this would leak the handle and leave the next load unable to write.
    internal void Shutdown()
    {
        if (_writer != null && !_writeFailed)
        {
            Mark("SHUTDOWN", uiOpen: false, sceneName: "");
        }

        AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
        Cleanup();
    }

    private void Cleanup()
    {
        try
        {
            _writer?.Flush();
            _writer?.Close();
        }
        catch (Exception)
        {
            // Nothing useful to do about a failure to close on the way out, and throwing here would
            // take the rest of the teardown with it.
        }

        _writer = null;
        _stream = null;

        try
        {
            _process?.Close();
        }
        catch (Exception)
        {
        }

        _process = null;
    }

    private void Comma() => _row.Append(',');

    // Strips the characters that would break the CSV rather than quoting, since the only free-text
    // fields here are scene names and internal marker labels - neither is worth a quoting scheme.
    private void AppendField(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c != ',' && c != '"' && c != '\n' && c != '\r')
            {
                _row.Append(c);
            }
        }
    }

    // Manual digit emission: StringBuilder.Append(long) formats via the runtime's own number formatting,
    // which allocates a temporary string per call on the older runtimes this has to build against. At one
    // row per frame with twenty-odd numeric columns that would be a steady allocation stream from the
    // instrument itself, polluting the managed-heap column it exists to measure.
    private void AppendLong(long value)
    {
        if (value < 0)
        {
            _row.Append('-');
            value = -value;
        }

        if (value < 10)
        {
            _row.Append((char)('0' + value));
            return;
        }

        int start = _row.Length;
        while (value > 0)
        {
            _row.Append((char)('0' + (value % 10)));
            value /= 10;
        }

        // Digits were emitted least-significant first; reverse just the span written above.
        int end = _row.Length - 1;
        while (start < end)
        {
            char swap = _row[start];
            _row[start] = _row[end];
            _row[end] = swap;
            start++;
            end--;
        }
    }
}
