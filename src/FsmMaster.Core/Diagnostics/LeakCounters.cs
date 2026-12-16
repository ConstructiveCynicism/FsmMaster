// SPDX-License-Identifier: EUPL-1.2
namespace FsmMaster;

// Create/destroy tallies for the native (UnityEngine.Object) resources this mod owns, sampled once per
// frame by LeakProfiler. The point is the difference: a live count (created - destroyed) that climbs
// without bound is a leak, and it is visible here even when the managed heap looks completely flat -
// a GameObject, Mesh or Texture2D costs almost nothing in GC.GetTotalMemory terms while costing real
// native memory, which is exactly the failure mode a heap-only reading misses.
//
// Deliberately static rather than an injected instance: the counted sites (CanvasNode.Build/Destroy,
// CanvasPanel.ClearChildren, the graph's mesh rebuild) are scattered across the whole UI tree and are
// hot, and threading a profiler reference into every one of them would be a large, permanent change to
// non-diagnostic code in exchange for nothing. The counters are plain increments with no allocation and
// no branch, so leaving them compiled in unconditionally costs nothing measurable.
//
// Being static makes Reset() mandatory on teardown: without it a ScriptEngine reload starts its first
// frame reporting the previous load's totals, which reads as an instant leak of the entire previous
// session. FsmGraphOverlay.Shutdown calls it.
internal static class LeakCounters
{
    // Incremented once per FsmGraphOverlay construction, i.e. once per plugin load. Logged as a column
    // so a leak that grows one step per ScriptEngine reload (incomplete teardown) is distinguishable
    // from one that grows continuously within a single load (a genuine steady-state leak). These have
    // different causes and different fixes, and a single memory curve cannot tell them apart.
    internal static int LoadGeneration { get; private set; }

    // CanvasNode.Build creates a GameObject plus a CanvasRenderer/RectTransform (and sometimes a
    // CanvasGroup and an EventTrigger); CanvasNode.Destroy destroys it. Every panel that rebuilds its
    // rows wholesale routes through CanvasPanel.ClearChildren, so a gap between these two is either a
    // rebuild path that forgets to clear or a node dropped from a container without being destroyed.
    internal static long CanvasObjectsCreated;
    internal static long CanvasObjectsDestroyed;

    // EventTrigger entries have no removal path at all - CanvasNode.AddEventTrigger only ever appends,
    // and the entry captures a closure. Registering twice on a node that survives a rebuild permanently
    // doubles the list, which no GameObject count would ever show. Absolute, not paired.
    internal static long EventTriggerEntries;

    // Retained per-FSM graph geometry (FsmGraphOverlay's chrome/line meshes), destroyed only via
    // DestroyCacheMeshes. One mesh per FSM key per kind is the expected steady state; a count that
    // tracks frame number instead means the revision check that guards the rebuild is not holding.
    internal static long GraphMeshesCreated;
    internal static long GraphMeshesDestroyed;

    // UICommon's texture/sprite pairs. Built once per plugin load and torn down in its Destroy, so this
    // pair should stay at a small fixed number - it is here to catch a second UICommon being built
    // without the first being destroyed across a reload, not to catch per-frame churn.
    internal static long UiCommonObjectsCreated;
    internal static long UiCommonObjectsDestroyed;

    // CanvasPanel.ClearChildren calls. Dividing the growth in live canvas objects by the growth in this
    // gives leaked-objects-per-rebuild: a whole number points at one specific builder leaking a fixed
    // set of widgets, while a leak that climbs while this stays flat is per-frame and unrelated to
    // rebuilds at all.
    internal static long PanelRebuilds;

    internal static long LiveCanvasObjects => CanvasObjectsCreated - CanvasObjectsDestroyed;

    internal static long LiveGraphMeshes => GraphMeshesCreated - GraphMeshesDestroyed;

    internal static long LiveUiCommonObjects => UiCommonObjectsCreated - UiCommonObjectsDestroyed;

    internal static void BeginLoad() => LoadGeneration++;

    // Everything except LoadGeneration, which has to survive teardown to serve its purpose of counting
    // reloads across the lifetime of the process.
    internal static void Reset()
    {
        CanvasObjectsCreated = 0;
        CanvasObjectsDestroyed = 0;
        EventTriggerEntries = 0;
        GraphMeshesCreated = 0;
        GraphMeshesDestroyed = 0;
        UiCommonObjectsCreated = 0;
        UiCommonObjectsDestroyed = 0;
        PanelRebuilds = 0;
    }
}
