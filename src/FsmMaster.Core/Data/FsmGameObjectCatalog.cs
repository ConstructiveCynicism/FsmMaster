// SPDX-License-Identifier: EUPL-1.2
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace FsmMaster;

// Every loaded GameObject, as pickable (display, address) pairs sorted by scene - what the state panel's
// GameObject-field dropdown offers (see FsmActiveStatePanel.OpenGameObjectPicker). Addresses are
// FsmGameObjectPath's own string form, and the display text is that same string, so what the picker shows
// is exactly what lands in the field's own value box.
//
// The scan is spread across frames rather than run in one go: a loaded room here holds thousands of
// GameObjects, and walking all of them (plus the one Resources.FindObjectsOfTypeAll pass that finds the
// persistent ones - see FsmGameObjectPath.CollectRoots) is far more than a frame's worth of work, which as
// a single blocking pass is a visible hitch every time the dropdown is opened. Held as a plain IEnumerator
// pumped by hand, for the same reasons FsmGraphOverlay's cross-scene event search is: Core has no
// MonoBehaviour of its own to hand a coroutine to, pumping it from a caller keeps the per-frame budget
// under this class's control, and cancelling is just dropping the field, so there's no teardown to get
// wrong on a ScriptEngine reload.
internal sealed class FsmGameObjectCatalog
{
    // Deliberately a fraction of a 60fps frame's 16.7ms, matching the event search's own slice - the panel
    // this runs behind is still being drawn and interacted with while the scan is in flight.
    private const float FrameBudgetSeconds = 0.002f;

    private readonly IFsmLog _logger;

    private IEnumerator? _scan;
    private List<(string DisplayName, string Value)> _entries = new();
    private List<string> _sceneBuckets = new();

    public FsmGameObjectCatalog(IFsmLog logger)
    {
        _logger = logger;
    }

    // Whatever the last completed scan found - empty until one finishes. Never null, so a picker opened
    // during the very first scan simply shows nothing yet and fills in once the scan lands (see Revision).
    public List<(string DisplayName, string Value)> Entries => _entries;

    // Every scene bucket the last scan found something in, in the same order Entries groups them - the first
    // half of the two-step pick the object dropdown offers (scene, then object within it). A room's worth of
    // objects is far too many to page through as one list, and the scene an object lives in is the one thing
    // about it that's known before its name is: it's the room the player is in, or the persistent one.
    public List<string> SceneBuckets => _sceneBuckets;

    // Just the objects in one scene, addressed as before but shown without the bucket every row would
    // otherwise repeat (see FsmGameObjectPath.DisplayName) - the second half of that pick. Recomputed per
    // call, so callers that hand it to a popup cache it against Revision rather than asking every frame.
    public List<(string DisplayName, string Value)> EntriesInScene(string sceneBucket)
    {
        var scoped = new List<(string DisplayName, string Value)>(64);
        foreach ((string _, string value) in _entries)
        {
            if (FsmGameObjectPath.SceneBucketOf(value) == sceneBucket)
            {
                scoped.Add((FsmGameObjectPath.DisplayName(value), value));
            }
        }

        return scoped;
    }

    public bool IsScanning => _scan != null;

    // Bumped once per completed scan, so a picker already open can notice the list it's showing has been
    // replaced and rebuild its rows - polled rather than raised as an event, so nothing needs unhooking on
    // a ScriptEngine reload (the same reasoning FsmViewOptions.Revision follows).
    public int Revision { get; private set; }

    // Starts a fresh scan, dropping any still in flight - what "open the dropdown" does, so the list is
    // current for the room the player is actually in rather than whichever one it was first built for.
    public void BeginScan()
    {
        // Every address the scan is about to compose is derived from names and sibling order, both of which
        // this cache is holding pre-change copies of if anything has been renamed or reparented since.
        FsmGameObjectPath.InvalidateCache();
        _scan = RunScan();
    }

    public void Cancel() => _scan = null;

    // Advances the in-flight scan by one frame's slice. Safe (and cheap) to call unconditionally every
    // frame - see FsmActiveStatePanel.RefreshLiveValues, which does.
    public void Step()
    {
        if (_scan != null && !_scan.MoveNext())
        {
            _scan = null;
        }
    }

    // The scan itself, suspended and resumed by Step once per frame. Yields whenever it has used up its
    // slice, always after finishing whatever root it was on, so one root's worth of progress is guaranteed
    // per frame however deep that root turns out to be. The yielded value is never read - this is pumped by
    // hand, not by Unity's coroutine scheduler.
    private IEnumerator RunScan()
    {
        // One pass of its own: this is the single most expensive step here (it walks every loaded
        // GameObject to find the roots that no scene in SceneManager's list reports), and it can't be
        // subdivided.
        List<(string SceneBucket, GameObject Root)> roots = FsmGameObjectPath.CollectRoots();
        yield return null;
        float sliceEnd = Time.realtimeSinceStartup + FrameBudgetSeconds;

        var collected = new List<(string DisplayName, string Value)>(1024);
        var buckets = new List<string>(8);
        foreach ((string sceneBucket, GameObject root) in roots)
        {
            // A root destroyed since CollectRoots ran (the scan spans frames, and a room's contents very
            // much change mid-scan) is simply not part of this scan.
            if (root == null)
            {
                continue;
            }

            if (!buckets.Contains(sceneBucket))
            {
                buckets.Add(sceneBucket);
            }

            FsmGameObjectPath.VisitSubtree(sceneBucket, root, (_, path) => collected.Add((path, path)));

            if (Time.realtimeSinceStartup >= sliceEnd)
            {
                yield return null;
                sliceEnd = Time.realtimeSinceStartup + FrameBudgetSeconds;
            }
        }

        // The sort is what puts the list in scene order: every address starts with its own scene bucket, so
        // one ordinal sort groups by scene and orders each group by hierarchy path. Given its own slice,
        // since it's a single call over the whole list.
        yield return null;
        collected.Sort((a, b) => string.CompareOrdinal(a.Value, b.Value));

        // Same ordering for the scene list, so it matches the order the entries themselves are grouped in.
        buckets.Sort(string.CompareOrdinal);

        _entries = collected;
        _sceneBuckets = buckets;
        Revision++;

        _logger.LogInfo($"[FsmMaster] GameObject picker: {collected.Count} loaded object(s) catalogued from {roots.Count} root(s) across {buckets.Count} scene(s).");
    }
}
