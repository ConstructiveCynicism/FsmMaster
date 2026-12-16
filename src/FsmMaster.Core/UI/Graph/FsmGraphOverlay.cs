// SPDX-License-Identifier: EUPL-1.2
﻿using System.Collections;
using System.Collections.Generic;
using HutongGames.PlayMaker;
using UnityEngine;
using UnityEngine.EventSystems;

namespace FsmMaster;

// In-game IMGUI overlay for browsing live FSMs and their state graphs, toggled by the configurable
// toggle-overlay hotkey (loader-configured, default "0"). Collects its own FsmSnapshot (see
// RefreshSnapshot) rather than sharing FsmMasterPlugin's - FsmMasterPlugin calls RefreshSnapshot for
// it on initial Awake and on every scene load (it already owns the SceneManager.sceneLoaded
// subscription for its own persisted-edit reapplication, so this reuses that rather than adding a
// second one here). The hotkey itself only flips visibility - it must never rebuild the snapshot or
// reset the current selection, since scene load is the only point PlayMakerFSM references can
// actually go stale.
internal sealed class FsmGraphOverlay
{
    // Toggles the "Fsm Edits Active" bottom-right HUD text drawn whenever any live FSM has at least
    // one active edit (see _editManager.GetEditedFsmKeys) - on by default. Shared across every loader
    // (Core is compiled into each), so flipping this from one place affects Silksong/hk1221/hk1432/
    // hk1578 alike. No loader currently exposes a config entry to flip it; it's here for other mods
    // with a BepInDependency on this one, and for ad-hoc debugging, to toggle at runtime.
    public static bool ShowEditIndicator = true;

    private const float MinZoom = 0.1f;

    // The zoom ceiling has to scale with the screen, because the zoom needed to fit an FSM does too:
    // fitting is canvasHeight / worldHeight, so the same FSM wants twice the zoom on a 1440p screen
    // that it wants on a 720p one. A fixed ceiling therefore silently clips the fit zoom of small
    // FSMs on large displays - the view lands pinned at the ceiling, and scrolling to zoom in does
    // nothing because it is already there. Expressing the ceiling as a fraction of screen height
    // keeps it proportional to the fit zoom at every resolution, so that can no longer happen.
    private const float MaxTitleBarScreenFraction = 0.15f;
    private const float ZoomSpeed = 0.05f;
    private const float MinNodeWidth = 60f;
    private const float TitleBarHeight = 16f;
    private const float TransitionRowHeight = 16f;
    // The hollow marker that stands in for the arrow a row with no target hasn't got (see
    // TransitionRow.HasTarget): a small ring at the row's trailing edge, sized and inset in the same
    // world-ish units as the row itself so it scales with zoom exactly like the box around it. Kept inside
    // the row rather than dangling outside the node, so it can never be mistaken for a line to a neighbour
    // and needs no space reserved between nodes the FSM's own authored layout didn't leave.
    private const float UncoveredEventMarkerSize = 7f;
    private const float UncoveredEventMarkerInset = 8f;

    private const float GlobalPseudoNodeHeight = 22f;
    private const float GlobalPseudoNodeGap = 10f;
    private const float GlobalPseudoNodeOffset = 40f;
    private const float FitMargin = 60f;

    private const float NodeCornerRadius = 10f;
    private const float NodeBorderThickness = 2f;
    private const float NodeActiveOutlineThickness = 3f;
    private const float NodeSelectedOutlineThickness = 3f;

    // Extra band width on the selection ring around a searched event's own pseudo-node, past the ring a
    // selected state gets - the pseudo-node is a short, wide box rather than a full node, and needs the
    // slightly heavier outline to read as selected at the same glance. Matched states themselves carry
    // no ring at all; they pulse their whole body instead (see GatherNodeChrome).
    private const float NodeSearchOutlineThickness = 3f;
    private const float BezierControlOffset = 40f;
    private const float BezierTargetSegmentLength = 14f;
    private const int MinBezierSegments = 6;
    private const int MaxBezierSegments = 40;
    private const float DynamicFontPointSize = 12f;

    // Below this rendered point size (DynamicFontPointSize * _zoom) the graph's state-name/transition
    // labels are too small to read, so DrawCachedGraph skips its whole label pass - see that call site.
    private const float MinLegibleLabelPointSize = 5f;
    // Upper zoom bound, derived from the screen rather than fixed - see MaxTitleBarScreenFraction.
    // The floor keeps it sane if a loader reports a degenerate screen height during a resolution change.
    private static float MaxZoom => Mathf.Max(Screen.height * MaxTitleBarScreenFraction / TitleBarHeight, 3f);

    private const float TransitionLineThickness = 3f;
    private const float ActiveTransitionLineThickness = 6f;
    private const float SelectedTransitionOutlineMargin = 3f;

    // "Segoe UI" is only guaranteed present on Windows - CreateDynamicFontFromOSFont's string[]
    // overload picks the first installed name it finds, falling through to common Linux/Mac
    // equivalents ("DejaVu Sans" ships with most Linux distros, "Liberation Sans" is Fedora/RHEL's
    // default, "Arial" covers Mac and Wine-mapped fonts).
    private static readonly string[] DynamicFontNames = ["Segoe UI", "DejaVu Sans", "Liberation Sans", "Arial"];

    // Every named color this overlay draws with comes from the loader's own IFsmGraphColorConfig (see
    // the _colors field below) rather than a hardcoded constant, so the whole palette can be retuned via
    // whatever settings UI the loader provides, without a recompile.

    // Action-zone/drag-to-rebind tuning - fixed screen pixels, not scaled by zoom (see
    // TryHitTestTransitionLine's own comment on why click-precision tolerances stay fixed).
    // How long the cross-scene event search may run per frame before suspending itself until the next one
    // (see RunEventSearch). Deliberately a fraction of a 60fps frame's 16.7ms: the search's per-FSM cost
    // is the full reflection walk in FsmDataCollector.CollectFsmInfo for every FSM in the room that isn't
    // already cached, which in a busy scene is far more than one frame's worth of work, and the graph is
    // still being drawn and interacted with while it runs.
    private const float EventSearchFrameBudgetSeconds = 0.002f;

    // One shared pulse period for everything the event search animates, so a matched state's body, the
    // tab strip's attention pulse and the empty-search flash all breathe at the same rate and read as
    // one feature rather than three unrelated animations. Slow on purpose: these mark things the player
    // is reading, and anything faster reads as an alarm rather than as a highlight.
    //
    // The empty-search flash is the only finite one - NoResultBlinkCount pulses on the pseudo-node, then
    // done, because it answers something the player just did rather than marking anything that persists.
    // A red flash left running on a node they are looking straight at reads as a stuck error state.
    internal const float SearchPulsePeriodSeconds = 0.9f;
    private const int NoResultBlinkCount = 3;

    private const float TransitionLineHitTolerance = 6f;
    private const float DragStartThreshold = 4f;
    private const double DoubleClickWindowSeconds = 0.35;

    private readonly IFsmLog _logger;
    private readonly GraphProfiler _profiler;
    private readonly FsmEditManager _editManager;
    private readonly FsmTabManager _tabManager;
    private readonly IFsmHotkey _toggleOverlayHotkey;
    private readonly IFsmHotkey _toggleMinimalViewHotkey;
    private readonly IFsmGraphColorConfig _colors;
    private readonly IFsmGraphPerformanceConfig _performance;

    // Per-frame memory sampler, created lazily the first time diagnostics are on and torn down in
    // Shutdown. Driven from here rather than from each loader's own Update so all five targets get it
    // without any per-loader wiring. Null whenever diagnostics are off or the log file could not be
    // opened - see _leakProfilerAttempted, which stops a failed open being retried every frame.
    private LeakProfiler? _leakProfiler;
    private bool _leakProfilerAttempted;
    private bool _leakProfilerLastUiOpen;

    // Unlit, vertex-colored built-in shader shared by every GL batch this overlay draws (transition
    // lines and node chrome alike) instead of one GUI.DrawTexture call per line segment/rounded-rect
    // piece - ships with every Unity player, so this is not a new asset or package dependency.
    // _glMaterialFailed latches so a missing shader (should never happen on a real Unity player) only
    // logs once, not every frame.
    private Material? _glMaterial;
    private bool _glMaterialFailed;

    private Font? _dynamicFont;
    private bool _dynamicFontOwned;

    // Bumped by Font.textureRebuilt. A dynamic font repacks its atlas whenever it is asked for glyphs
    // that do not fit, which moves every glyph already in it - so every UV read before the repack is
    // stale and the label mesh has to be regathered. Part of the label cache key for exactly that.
    private int _fontTextureVersion;
    private GUIStyle? _editIndicatorStyle;

    private bool _isVisible;

    // The minimal-view state lives on FsmViewOptions rather than in a field here because the View
    // menu's own Panels > Main Panel row is the same switch as the toggle-minimal-view hotkey below -
    // see FsmViewOptions' own comment on why that's one flag and not two.
    private readonly FsmViewOptions _viewOptions;

    private FsmSnapshot? _snapshot;

    // Lazily-collected full FsmInfo (the reflection-heavy state/action/field walk - see
    // FsmDataCollector.CollectFsmInfo), keyed by FsmKey and cleared on every RefreshSnapshot (scene
    // load). RefreshSnapshot itself only ever builds the cheap identity-only FsmSnapshot.Fsms list;
    // this cache is what lets ResolveFsmInfo run that expensive walk at most once per FsmKey per scene
    // visit, for only whichever FSM(s) a graph tab actually resolves against, rather than the previous
    // eager approach of collecting it for every single FSM the scene scan discovers up front.
    private readonly Dictionary<string, FsmInfo> _fullInfoCache = new();

    // FsmKeys ResolveFsmInfo has already scanned _snapshot.Fsms for and found nothing this scene visit
    // - cleared alongside _fullInfoCache on every RefreshSnapshot, same lifetime. _snapshot.Fsms is
    // frozen for the whole scene visit (only RefreshSnapshot ever replaces it), so "not found in this
    // snapshot" can never change until the next RefreshSnapshot also clears this set - without this, a
    // tab whose FSM isn't in the current scene (e.g. its owning enemy isn't in this room) re-ran the
    // full O(live FSM count) scan, including a regex-based GetFsmKey per FSM, every single frame for as
    // long as that tab stayed open, instead of failing fast after the first miss.
    private readonly HashSet<string> _notFoundThisScene = new();

    // Last FsmEditManager.StateStructureGeneration the two caches above were known to agree with - see
    // ResolveFsmInfo, which drops both whenever it has moved.
    private int _stateStructureGeneration;

    // Working copy of whichever tab is currently active - synced in from FsmTabState at the top of
    // OnGUI and back out at the bottom (see OnGUI), rather than threading an FsmTabState parameter
    // through every one of the ~20 call sites below that read pan/zoom while drawing the graph (GL
    // line/chrome batching, bezier sampling, corner-radius math, text sizing). This keeps all of that
    // existing, already-tuned rendering code unchanged while still giving each tab its own persisted
    // pan/zoom/selected-state across switches - the observable behavior the tab system needs.
    private string? _selectedStateName;

    // The active tab's own FsmTabState.SelectedStateNames - the whole selected group, primary included -
    // held by reference for the duration of a DrawGraph call, the same way _visitedSearchMatches is, so
    // there's no write-back step for it. _selectedStateName above stays the group's primary: a group is
    // what gets moved/disabled/deleted together, while the panel and the selected-transition outline both
    // describe exactly one state and keep reading that.
    private HashSet<string> _selectedStateNames = new();

    private Vector2 _panWorldCenter;
    private float _zoom = 1f;

    // Synced in from FsmTabState.HighlightedEventName alongside _selectedStateName above (see DrawGraph) -
    // set by an Events-tab row click (FsmActiveStatePanel.PendingEventHighlightToggle, applied to the tab
    // by the loader's own Update loop), never mutated from within this class. _searchMatchStateNames is
    // the per-frame result of resolving it against this tab's own fsm.States - which states currently
    // pulse in SearchBackgroundColor (see GatherNodeChrome) - recomputed each DrawGraph call rather than
    // cached, since it's cheap (reuses FsmDataCollector's already-reflected FsmActionInfo.Fields via
    // FindActionIndexForEvent, no new reflection) and only runs at all while a search is active.
    private string? _highlightedEventName;
    private readonly HashSet<string> _searchMatchStateNames = new();

    // The active tab's own FsmTabState.VisitedSearchMatches, held by reference for the duration of a
    // DrawGraph call so the match list above can filter against it and HandleNodeLeftClick can add to it.
    private HashSet<string> _visitedSearchMatches = new();

    // Synced in from FsmTabState.NoResultEventName/NoResultBlinkStartTime the same way - set alongside
    // _highlightedEventName, not instead of it, and drives only the finite SearchNoResultColor flash over
    // that event's pseudo-node fill (see MarkSearchEmpty and the pseudo-node pass in DrawCachedGraph).
    private string? _noResultEventName;
    private float _noResultBlinkStartTime;

    // FsmKey of the FSM whose Events tab (or global pseudo-node) started the current search - the one
    // every match has to be able to actually deliver the event to, see
    // FsmEventSenders.FindSendingActionIndex. Single-valued rather than per-tab because there is only
    // ever one search running: HighlightEventAcrossScene sets the same event on every matching tab at
    // once. Null once nothing is being searched for, or if that FSM has since been destroyed - which
    // widens the search back to "anyone who sends this" rather than narrowing it to nothing.
    private string? _searchOriginFsmKey;

    // The in-flight cross-scene event search, or null when none is running - see RunEventSearch, which
    // this holds suspended between frames, and StepEventSearch, which advances it from Update. Held as a
    // plain IEnumerator pumped by hand rather than handed to StartCoroutine: Core has no MonoBehaviour of
    // its own (and shouldn't grow a loader seam for one), pumping it here keeps the per-frame budget under
    // this class's control, and cancelling is just dropping the field - no teardown to get wrong on a
    // ScriptEngine reload.
    private IEnumerator? _eventSearch;

    // Exposed so FsmMasterPlugin can hand the same snapshot to FsmTabManager.RebindAfterRefresh
    // instead of collecting a second, independent one via FsmDataCollector after every
    // RefreshSnapshot call - matching the single-owner snapshot approach already used elsewhere.
    internal FsmSnapshot? CurrentSnapshot => _snapshot;

    // Resolves an open tab's FsmKey back to this frame's FsmInfo - used both internally (OnGUI) and
    // externally by FsmMasterPlugin.Update to feed FsmActiveStatePanel whichever FSM/state the active
    // tab points at.
    //
    // _snapshot is only rebuilt on RefreshSnapshot (initial Awake, each scene load), but Update/OnGUI
    // run every frame in between - during a scene transition, the previous scene's PlayMakerFSM
    // components can be destroyed by Unity before SceneManager.sceneLoaded actually fires and
    // RefreshSnapshot replaces this stale snapshot. A destroyed component isn't a null *reference*
    // (Unity's fake-null), so `fsm.Component == null` correctly detects it via Object's overridden
    // equality without touching the destroyed native object - but FsmIdentity.GetFsmKey immediately
    // reads component.gameObject, which throws NullReferenceException on a destroyed component. Skip
    // those entries rather than let one destroyed FSM anywhere in the snapshot crash every frame's
    // Update() and, with it, everything after this call in FsmMasterPlugin.Update (the whole uGUI
    // right panel's per-frame CollectSubtree() walk never runs while this keeps throwing).
    internal FsmInfo? ResolveFsmInfo(string fsmKey)
    {
        if (_snapshot == null)
        {
            return null;
        }

        // A state added or deleted since the last look invalidates the whole collection, not one state's
        // worth of it - every transition, node and picker row is indexed off the state list. Checked here
        // rather than at each editing call site so it covers the paths the graph isn't driving (Undo/Redo,
        // Reset, an imported or scene-load-reapplied edit set) as well as its own right-click gesture. Only
        // the collected DTOs are dropped: the retained layout/mesh caches key off
        // FsmEditManager.EditGeneration, which every one of those paths bumps too.
        if (_stateStructureGeneration != _editManager.StateStructureGeneration)
        {
            _stateStructureGeneration = _editManager.StateStructureGeneration;
            _fullInfoCache.Clear();
            _notFoundThisScene.Clear();
        }

        // Re-checked on every call (not just on the cache-miss path below) so a component destroyed
        // mid-scene, after already being collected and cached once this scene visit, still goes back
        // to returning null the same way the cache-miss path's own identity.Component == null check
        // does - matching this method's original per-call safety before the lazy cache existed.
        if (_fullInfoCache.TryGetValue(fsmKey, out FsmInfo? cached))
        {
            // A template has no component and never gets one, so the destroyed-component check below
            // would throw it away on every call - and there is nothing about it that can go stale either,
            // since nothing initializes or edits a template.
            if (cached.Template != null)
            {
                return cached;
            }

            if (cached.Component == null)
            {
                return null;
            }

            // A collection made while the FSM was still uninitialized carries no actions at all (see
            // FsmDataCollector.CollectStateActions), and unlike everything else in an FsmInfo that isn't
            // a property of the FSM that stays true for the scene visit - the moment its object goes
            // active, Fsm.InitData() loads the real action arrays. Re-collect once, then cache normally.
            if (!cached.ActionsUnavailable || !cached.Fsm.Initialized)
            {
                SyncActionData(fsmKey, cached);
                return cached;
            }

            FsmInfo recollected = FsmDataCollector.CollectFsmInfo(cached.Component);
            recollected.FsmKey = fsmKey;
            StampActionData(fsmKey, recollected);
            _fullInfoCache[fsmKey] = recollected;
            return recollected;
        }

        if (_notFoundThisScene.Contains(fsmKey))
        {
            return null;
        }

        // Walked back-to-front: two entries can share the same FsmKey when a clone reuses its source
        // template's GameObject name (TryAddFsm appends the clone after the scene-load scan already
        // added the template), and the freshly-live clone - not the stale template - is the one whose
        // state this key's open tab should actually track.
        //
        // Prefab templates are passed over on the first walk for the same reason, and only resolved on a
        // second one: an object placed in a room shares its key with the template it was instantiated
        // from, and the placed one is always the one worth tracking. A template is still resolvable on
        // its own, which is what lets its graph be opened when no copy of it exists anywhere.
        FsmInfo? resolved = ResolveFsmInfoAmong(fsmKey, prefabs: false) ?? ResolveFsmInfoAmong(fsmKey, prefabs: true);
        if (resolved != null)
        {
            return resolved;
        }

        _notFoundThisScene.Add(fsmKey);
        return null;
    }

    // One back-to-front walk of the snapshot for a matching FsmKey, restricted to either the placed
    // objects or the prefab templates - see ResolveFsmInfo, which runs it once for each.
    private FsmInfo? ResolveFsmInfoAmong(string fsmKey, bool prefabs)
    {
        for (int i = _snapshot!.Fsms.Count - 1; i >= 0; i--)
        {
            FsmIdentityInfo identity = _snapshot.Fsms[i];
            if (identity.IsPrefab != prefabs || !FsmIdentity.Matches(identity, fsmKey))
            {
                continue;
            }

            // Templates are collected under IsPrefab, so they only ever come up on the second walk - the
            // same "resolve a placed object first" ordering prefabs get, for the same reason.
            if (identity.Template != null)
            {
                FsmInfo template = FsmDataCollector.CollectTemplateFsmInfo(identity.Template);
                StampActionData(fsmKey, template);
                _fullInfoCache[fsmKey] = template;
                return template;
            }

            if (identity.Component != null)
            {
                FsmInfo full = FsmDataCollector.CollectFsmInfo(identity.Component);
                // The collector only knows the component's shared key; a tab resolving through an instance
                // key needs the info to carry *that*, since every edit the panel and graph make reads the
                // key back off the info. Each requested key has its own cached FsmInfo, so this is safe.
                full.FsmKey = fsmKey;
                StampActionData(fsmKey, full);
                _fullInfoCache[fsmKey] = full;
                return full;
            }
        }

        return null;
    }

    // Re-reads the live action array of every state an edit has changed since this collection was last
    // reconciled. A cached FsmInfo is deliberately kept for a whole scene visit (see above), which is
    // correct for states, transitions and names - none of those change on their own - but an edit does
    // change a state's actions, and with them which events the state sends: adding a SendEvent, pointing an
    // action's event field at a different event, disabling a state (which injects an exit action), or
    // installing a sequencer all leave this copy describing events the FSM no longer has and missing ones it
    // does. That is what the graph's own event search reads (see DrawGraph's _searchMatchStateNames and
    // FindActionIndexForEvent), so without this a state that only started sending the searched event because
    // of an edit never lit up, and one that stopped sending it kept its ring until the next scene load.
    //
    // Done here rather than at each edit site so every consumer of a resolved FsmInfo - this graph, the
    // cross-scene event search, the right panel - is served by one reconciliation, and only for FSMs
    // something actually looks at. The whole-FSM gate keeps the per-state probing off the per-frame path
    // entirely while no action-changing edit has happened.
    private void SyncActionData(string fsmKey, FsmInfo info)
    {
        if (info.ActionDataGeneration == _editManager.ActionDataGeneration)
        {
            return;
        }

        info.ActionDataGeneration = _editManager.ActionDataGeneration;
        foreach (FsmStateInfo state in info.States)
        {
            int revision = _editManager.GetActionDataRevision(fsmKey, state.Name);
            if (revision == state.ActionDataRevision)
            {
                continue;
            }

            state.ActionDataRevision = revision;
            FsmDataCollector.RefreshStateActions(state);
        }
    }

    // The freshly-collected counterpart to SyncActionData: a collection made just now already reflects every
    // edit applied so far, so this only records which revisions it matched. Without it, the first resolve
    // after any action-changing edit would re-read every edited state's actions it had just collected.
    private void StampActionData(string fsmKey, FsmInfo info)
    {
        info.ActionDataGeneration = _editManager.ActionDataGeneration;
        foreach (FsmStateInfo state in info.States)
        {
            state.ActionDataRevision = _editManager.GetActionDataRevision(fsmKey, state.Name);
        }
    }

    // Hook-based (not polled) tracking of which states each visible FSM has actually entered - see its
    // own header comment for why a per-frame Fsm.ActiveStateName poll alone isn't enough. Owned here
    // (not shared with the rest of the plugin) since only this overlay's own rendering ever reads it.
    private readonly FsmActiveStateTracker _activeStateTracker = new();

    private bool _isPanning;

    // Every piece of per-FSM layout/render state that used to live in singleton fields here, one
    // instance per FsmKey (see _layoutCachesByFsmKey below) - this is what lets a pinned tab's graph
    // stay drawn (frozen, from its own cache) while a different tab is active, instead of the single
    // shared cache the overlay used back when it only ever drew one FSM at a time.
    private sealed class GraphLayoutCache
    {
        // Node/edge layout cache - rebuilt only when the FSM selection, pan, zoom, or canvas size
        // changes. Unity dispatches OnGUI once per queued input event (several times per rendered
        // frame); recomputing this from scratch on every single call was the confirmed source of a
        // GC stutter, so it's now cache-gated and only ever rebuilt when something actually moved.
        public Dictionary<string, NodeLayout>? NodeLayoutCache;
        public List<GlobalPseudoNodeLayout>? GlobalPseudoNodeCache;

        // Bumped every time the layout cache above is actually rebuilt - lets DrawCachedGraph's own
        // chrome buffer cache (see ChromeCacheLayoutVersion) tell "layout is still what it built its
        // geometry against" apart from "layout object reference happens to be the same," without
        // re-diffing every field DrawGraph's own cacheStale check already compares.
        public int NodeLayoutVersion;

        // Keyed on the live PlayMakerFSM component reference, not the owning tab's FsmKey - FsmKey is
        // a stable string derived from object/FSM name, so it stays identical across a tab reconnecting
        // to a different live instance in a newly-loaded scene (see FsmTabManager.RebindAfterRefresh).
        // Gating on the string alone meant a reconnect never rebuilt this cache, leaving the graph
        // showing stale layout built from the previous (now-destroyed) instance's FsmState objects.
        public PlayMakerFSM? LayoutCacheComponent;
        public Vector2 LayoutCachePanCenter;
        public float LayoutCacheZoom;
        public Rect LayoutCacheCanvasRect;

        // Compared against FsmEditManager.EditGeneration - catches a live edit made from outside this
        // overlay (the right panel's Save/Load/Undo/Reset buttons, or a saved edit set reapplied on
        // scene load) that none of the four fields above would otherwise notice, since none of
        // pan/zoom/component/canvasRect necessarily changed.
        public int LayoutCacheEditGeneration = -1;

        // The exact FsmInfo instance the layout was built from. The component reference above stays the
        // same across a re-collection of the same live FSM, and a row's content now depends on collected
        // action data (the named-event rows), not just on states and transitions - so a re-collect that
        // replaces the instance has to rebuild, most concretely the one ResolveFsmInfo does the first time
        // an FSM's object activates and its actions become readable at all. An in-place refresh of an
        // existing instance's actions is instead always accompanied by an edit-generation bump above.
        public FsmInfo? LayoutCacheInfo;

        // Reused per-Repaint scratch buffer of (already-tessellated polyline, color, base thickness,
        // arrowhead length, outline margin) entries - filled while walking pseudo-nodes/edges (which
        // still draw their labels via GUI as before) and then drawn as a single GL batch (see
        // DrawLineBufferGL), instead of allocating a new list every frame. Thickness is stored per-line
        // (not a single shared value) so the active state's outgoing transitions can draw thicker than
        // the rest of the graph. ArrowLength is likewise stored explicitly per-line rather than derived
        // from Thickness inside the Emit* methods - the selected-state outline pass draws a wider line
        // than its underlying transition but still wants an arrowhead sized off that transition's own
        // thickness, not one that's rescaled by the outline's inflated stroke width. OutlineMargin is
        // zero for every ordinary line; the selected-state outline entry sets it to a constant distance
        // and every vertex of its arrowhead is pushed outward from the triangle's own centroid by that
        // distance (see EmitThickArrowhead) - a uniform "grow outward in every direction" margin, so it
        // reads as a consistent border around the whole arrow (shaft and head alike) instead of the
        // shaft's own halo it would otherwise get from Thickness alone, which fades to nothing right at
        // the point where the head is thinnest (the tip).
        public readonly List<(Vector2[] Points, Color Color, float Thickness, float ArrowLength, float OutlineMargin)> LineDrawBuffer = new();

        // Reused per-Repaint scratch buffer of (vertex position, color) pairs, 3 entries per triangle -
        // holds every node/pseudo-node chrome shape (backgrounds, outline rings, rounded corners) for
        // the frame, gathered while walking nodes/rows (which still draw their labels via GUI as
        // before) and then drawn as a single GL batch (see FlushChromeBufferGL), replacing what used to
        // be up to ~7 GUI.DrawTexture calls per rounded rect (flat fills plus a baked corner-mask
        // texture per corner).
        public readonly List<(Vector2 Position, Color Color)> ChromeVertexBuffer = new();

        // Retained GPU mesh built from ChromeVertexBuffer, so FlushChromeBufferGL can draw the whole
        // frame's chrome in one Graphics.DrawMeshNow call instead of a GL.Vertex3 per vertex (tens of
        // thousands on a large FSM - the measured dominant Repaint cost). Rebuilt only when the gathered
        // geometry actually changes (ChromeBufferRevision, bumped wherever the buffer is rebuilt) or the
        // dim multiplier baked into its vertex colors differs (ChromeMeshDim); on a static frame the same
        // mesh is simply redrawn. A UnityEngine.Object, so it must be Destroyed on scene reload/shutdown
        // (see InvalidateGraphCaches/Shutdown) rather than just dropped, like _glMaterial/_dynamicFont.
        public Mesh? ChromeMesh;
        public int ChromeBufferRevision;
        public int ChromeMeshRevision = -1;
        public bool ChromeMeshDim;

        // Retained line mesh, mirroring the chrome mesh above, plus the tessellated vertex buffer it's
        // built from (the Emit* helpers walk each polyline in LineDrawBuffer into this). Topology depends
        // on the line style - triangles for Thick (filled, anti-aliased quads), lines for Thin/Straight -
        // so LineMeshTriangles records which the current mesh was built as, forcing a rebuild on a style
        // switch. Rebuilt only when the tessellation actually changes (LineBufferRevision) or the dim/
        // topology baked in differs; otherwise redrawn as-is, the same way the chrome mesh is. Also a
        // UnityEngine.Object needing Destroy on scene reload/shutdown.
        public readonly List<(Vector2 Position, Color Color)> LineVertexBuffer = new();
        public Mesh? LineMesh;
        public int LineBufferRevision;
        public int LineMeshRevision = -1;
        public bool LineMeshDim;
        public bool LineMeshTriangles;

        // Base-line tessellation cache key - the inputs LineVertexBuffer's contents depend on. Unlike the
        // chrome base cache, lines DO depend on the active/selected state (the active state's outgoing
        // lines draw thicker/cyan, a selected state's get an outline), and on the line style, so those
        // are part of the key here. A drag-preview line (whose endpoint tracks the mouse every frame)
        // forces a rebuild while present - see LineCacheDragPreview.
        public int LineCacheLayoutVersion = -1;
        public Rect LineCacheVisibleRect;
        public string? LineCacheActiveStateName;
        public string? LineCacheSelectedStateName;
        public GraphLineStyle LineCacheStyle;
        public int LineCacheConfigGeneration = -1;
        public bool LineCacheDragPreview;

        // Everything DrawCachedGraph's BASE (non-highlight) chrome gathering pass reads that isn't
        // already covered by NodeLayoutVersion (pan/zoom/canvas/edit-generation) - tracked alongside it
        // so that pass, and the mesh upload it feeds, can be skipped (reusing ChromeVertexBuffer and its
        // mesh exactly as the previous Repaint left them) on every frame none of it changed, rather than
        // re-tessellating every rounded rect from scratch. Deliberately does NOT include the active/
        // selected/fade state: those drive only the small per-frame _dynamicChromeBuffer overlay drawn on
        // top (see DrawCachedGraph's dynamic pass), so a boss changing states many times a second leaves
        // this base geometry cached instead of invalidating all of it every frame - the single biggest
        // remaining combat cost before that split. BoxStyle changes the base geometry (rounded vs square,
        // dividers) so it stays here; ConfigGeneration (see FsmGraphPerformanceConfig) keeps a live color
        // retune from going stale for longer than one frame. Dimming (see ApplyDim) is NOT part of this
        // key - it's a per-draw color multiplier, so the same cached contents are correct dimmed or not.
        public int ChromeCacheLayoutVersion = -1;
        public Rect ChromeCacheVisibleRect;
        public GraphBoxStyle ChromeCacheBoxStyle;
        public int ChromeCacheConfigGeneration = -1;

        // Retained text geometry, mirroring the chrome mesh above: one textured quad per glyph of every
        // visible state name and transition row, built from the dynamic font's atlas. This replaces a
        // per-Repaint GUI.Label per label, which measured at ~11 KB of managed allocation and ~78% of
        // graph frame time - IMGUI reallocates on every draw call and immediate mode gives no way to
        // skip redrawing text that has not changed, whereas this mesh is rebuilt only when its inputs
        // actually differ and is otherwise redrawn as-is.
        public readonly List<(Vector2 Position, Vector2 Uv, Color Color)> LabelVertexBuffer = new();
        public Mesh? LabelMesh;
        public int LabelBufferRevision;
        public int LabelMeshRevision = -1;
        public bool LabelMeshDim;

        // Everything the gathered glyph geometry depends on. FontTextureVersion tracks atlas repacks:
        // when the dynamic font rebuilds its texture every previously-read UV becomes wrong, so the
        // glyph quads have to be regathered even though nothing about the graph itself changed.
        public int LabelCacheLayoutVersion = -1;
        public Rect LabelCacheVisibleRect;
        public string? LabelCacheActiveStateName;
        public int LabelCacheConfigGeneration = -1;
        public int LabelCacheFontSize = -1;
        public int LabelCacheFontTextureVersion = -1;
    }

    // One GraphLayoutCache per FsmKey that's ever been drawn this scene visit (the active tab, plus
    // every pinned tab, whether or not it's currently the active one) - cleared wholesale on
    // InvalidateGraphCaches (scene load), same lifetime as _fullInfoCache. _currentCache always points
    // at whichever entry the method currently running is operating on - set once at the top of
    // DrawGraph for the FSM being drawn this pass, then left untouched by every helper method below it
    // (RebuildNodeLayoutCache, DrawCachedGraph, the hit-testing/drag methods, etc.), which all still
    // read/write through it exactly as they used to read/write the old singleton fields directly.
    private readonly Dictionary<string, GraphLayoutCache> _layoutCachesByFsmKey = new();
    private GraphLayoutCache _currentCache = new();

    private GraphLayoutCache GetOrCreateLayoutCache(string fsmKey)
    {
        if (!_layoutCachesByFsmKey.TryGetValue(fsmKey, out GraphLayoutCache? cache))
        {
            cache = new GraphLayoutCache();
            _layoutCachesByFsmKey[fsmKey] = cache;
        }

        return cache;
    }

    // Timestamp/name of the last node MouseDown, for double-click-to-force-state detection - not part of
    // the tab-synced working-field set above, since it's purely a transient input-timing detail, never
    // something a tab needs to remember across a switch.
    private double _lastNodeClickTime = double.NegativeInfinity;
    private string? _lastNodeClickName;

    // One-shot "please scroll the Actions panel to this action index" request, synced out to the active
    // tab's own PendingScrollActionIndex at the tail of OnGUI (mirrors _selectedStateName's sync-out) and
    // cleared immediately after, since (unlike selection) this is consumed once by FsmMasterPlugin.Update
    // rather than persisted. Left null for a cross-tab (global transition) match, which instead writes
    // directly onto the OTHER tab's own PendingScrollActionIndex/SelectedStateName - see the global pseudo
    // line click handling.
    private int? _pendingScrollActionIndex;

    // Set alongside _pendingScrollActionIndex when the request came from clicking a search-matched state,
    // as opposed to an ordinary transition click. Synced and cleared with it. Tells the panel this action
    // is the answer to a search and should be blinked, not just scrolled into view.
    private bool _pendingScrollActionIsSearchMatch;

    // Endpoint drag-to-rebind state - null OwningStateName means the anchor being dragged is a global
    // transition's pseudo-node (no real originating state to relocate away from a plain retarget, only a
    // rebind onto another event node - see HandleTransitionDrag).
    private DraggingTransition? _draggingTransition;

    // Node drag-to-move state - see HandleNodeDrag. Armed by the same MouseDown that used to select a
    // node outright, since a press on a node is not yet known to be a click or the start of a move.
    private DraggingNode? _draggingNode;

    // Marquee selection state - see HandleMarqueeSelect. Like the two above it belongs to whichever tab is
    // currently interactive, of which there is only ever one (see DrawGraph).
    private MarqueeSelection? _marquee;

    public FsmGraphOverlay(
        IFsmLog logger,
        FsmEditManager editManager,
        FsmTabManager tabManager,
        IFsmHotkey toggleOverlayHotkey,
        IFsmHotkey toggleMinimalViewHotkey,
        IFsmGraphColorConfig colors,
        IFsmGraphPerformanceConfig performance,
        FsmViewOptions viewOptions,
        bool startVisible = false)
    {
        _logger = logger;
        _profiler = new GraphProfiler(logger);

        // One overlay is constructed per plugin load, so this is the reload counter - see
        // LeakCounters.LoadGeneration for why a leak needs to be attributed to a reload or to a
        // continuous session before it can be diagnosed.
        LeakCounters.BeginLoad();

        // Static event, so this subscription outlives this instance unless Shutdown removes it again -
        // see the teardown there.
        Font.textureRebuilt += OnFontTextureRebuilt;

        _editManager = editManager;
        _tabManager = tabManager;
        _toggleOverlayHotkey = toggleOverlayHotkey;
        _toggleMinimalViewHotkey = toggleMinimalViewHotkey;
        _colors = colors;
        _performance = performance;
        _viewOptions = viewOptions;
        _isVisible = startVisible;
    }

    // Bumping the version is all that is needed - the label cache key includes it, so the next Repaint
    // regathers every glyph against the repacked atlas instead of drawing stale UVs.
    private void OnFontTextureRebuilt(Font font)
    {
        if (font == _dynamicFont)
        {
            _fontTextureVersion++;
        }
    }

    public void Shutdown()
    {
        // Paired with the subscription in the constructor. Font.textureRebuilt is static, so a missed
        // unsubscribe would keep this dead instance alive across every ScriptEngine reload.
        Font.textureRebuilt -= OnFontTextureRebuilt;

        // Nothing is left pumping the search once this instance stops receiving Update, and it holds
        // references to this scene's FsmInfo/tab state, so it goes with the rest of the teardown here.
        CancelEventSearch();

        // Static, and the dialog that armed it is torn down alongside this overlay without its own Hide
        // running - left set, it would suppress the next load's hotkeys with no way to clear it.
        FsmHotkeyCapture.Cancel();

        // Must run on every reload (see FsmActiveStateTracker.UnsubscribeAll's own comment) - a
        // ScriptEngine reload otherwise leaves this instance's StateChanged handlers subscribed to
        // still-live Fsm instances forever, stacked underneath whatever the next Awake's own tracker
        // subscribes afresh.
        _activeStateTracker.UnsubscribeAll();

        // Destroys every cache's retained ChromeMesh (a UnityEngine.Object) alongside the material/font
        // below, so a ScriptEngine reload doesn't leak them - same teardown symmetry as the rest here.
        InvalidateGraphCaches();

        if (_glMaterial != null)
        {
            UnityEngine.Object.Destroy(_glMaterial);
            _glMaterial = null;
        }
        _glMaterialFailed = false;

        if (_dynamicFont != null)
        {
            if (_dynamicFontOwned)
            {
                UnityEngine.Object.Destroy(_dynamicFont);
            }
            _dynamicFont = null;
            _dynamicFontOwned = false;
        }

        // Closes the leak log's file handle. Skipping this on a ScriptEngine reload would leak the
        // handle and leave the next load unable to write, and the counter reset is what stops that next
        // load's first frame reporting this one's totals as an instant leak of the whole session.
        _leakProfiler?.Shutdown();
        _leakProfiler = null;
        _leakProfilerAttempted = false;
        LeakCounters.Reset();
    }

    // Read by FsmMasterPlugin.Update each frame to mirror this overlay's own toggle-overlay/toggle-
    // minimal-view hotkey state onto the new uGUI right panel's ActiveSelf, since that panel has no
    // IMGUI presence of its own for these hotkeys to toggle directly.
    internal bool IsVisible => _isVisible;
    internal bool SelectionUiVisible => _viewOptions.ShowMainPanel;

    // Called by FsmMasterPlugin for the first-run hotkey hint, once a save file actually loads rather
    // than at plugin Awake - never called from anywhere else, so it doesn't need to be paired with a
    // Hide() the way the hotkey's own toggle in Update is.
    internal void Show()
    {
        bool wasVisible = _isVisible;
        _isVisible = true;
        if (!wasVisible)
        {
            RestoreFullView();
            AutoOpenEditedTabs();
        }
    }

    // Minimal view is deliberately not sticky across the overlay being turned off and back on: it's the
    // one piece of UI state that, left set, hides the controls that could unset it. The toggle-
    // minimal-view hotkey is unbound by default on every loader, so a player who reaches minimal view
    // through the View menu's Panels > Main Panel row instead (which is the same flag - see
    // FsmViewOptions) would otherwise have no way back at all. Turning the whole overlay off and on with
    // the toggle-overlay hotkey, which IS bound by default everywhere, is that way back.
    private void RestoreFullView() => _viewOptions.ShowMainPanel = true;

    // Called by the right panel's own title-bar close button - a one-way "turn the whole tool off"
    // action, mirroring what the toggle-overlay hotkey does when it flips _isVisible from on to off.
    internal void Hide()
    {
        _isVisible = false;

        // Pick mode draws and reads input from OnGUI, which stops running the moment the overlay is
        // hidden - left armed, it would silently resume the next time the overlay came back up.
        CancelObjectPick();
    }

    // Two cases where a key press belongs to the UI rather than to a hotkey. Values typed into the
    // Actions/Events/Variables panel's edit fields routinely contain digits matching these hotkeys'
    // default bindings, which would otherwise toggle the overlay mid-edit; and while Settings >
    // Preferences is listening for a new binding, the key most likely to be pressed is the one this
    // very hotkey is bound to right now (see FsmHotkeyCapture).
    internal static bool HotkeysEnabled => !CanvasTextField.AnyFieldFocused && !FsmHotkeyCapture.Active;

    public void Update()
    {
        // Purely a visibility flip - RefreshSnapshot runs only off scene load (see FsmMasterPlugin),
        // never here, so toggling the overlay off and back on never discards the current FSM
        // selection or graph pan/zoom.
        // Both hotkeys are gated on HotkeysEnabled below - a keystroke aimed at the mod's own UI is
        // never one of these.
        if (HotkeysEnabled && _toggleOverlayHotkey.IsDown())
        {
            bool wasVisible = _isVisible;
            _isVisible = !_isVisible;
            if (_isVisible && !wasVisible)
            {
                RestoreFullView();
                AutoOpenEditedTabs();
            }
            else if (!_isVisible)
            {
                // Same reason Hide() does it: pick mode only lives inside OnGUI, which stops running here.
                CancelObjectPick();
            }
        }

        // Hides the uGUI right panel entirely (via IsVisible/SelectionUiVisible above) for a more
        // minimal graph-only look - the toggle-overlay hotkey's job is hiding the whole tool;
        // toggle-minimal-view is a secondary toggle nested within that. Pressing it again restores it.
        // Only active while the overlay itself is on. Line/box rendering detail is a separate, always-
        // applied setting now (see FsmGraphPerformanceConfig), not tied to this hotkey.
        if (_isVisible && HotkeysEnabled && _toggleMinimalViewHotkey.IsDown())
        {
            _viewOptions.ShowMainPanel = !_viewOptions.ShowMainPanel;
            _logger.LogInfo($"[FsmMaster] Graph overlay: minimal view {(!_viewOptions.ShowMainPanel ? "on" : "off")}.");
        }

        StepEventSearch();

        SampleLeakProfiler();
    }

    // Writes one row per frame while diagnostics are on. Placed at the tail of Update (not OnGUI, which
    // runs several times per frame for different event types) so "frame" in the log means a frame.
    private void SampleLeakProfiler()
    {
        if (!_performance.DiagnosticsEnabled.Value)
        {
            return;
        }

        string sceneName = _snapshot?.SceneName ?? "";

        if (_leakProfiler == null)
        {
            if (_leakProfilerAttempted)
            {
                return;
            }

            _leakProfilerAttempted = true;

            var profiler = new LeakProfiler(_logger, FsmSaveDataStore.DataDirectory);
            if (!profiler.Start())
            {
                return;
            }

            // Turning the overlay off is the strongest teardown available from in here: it hides the
            // graph and (via IsVisible, which the loader mirrors onto the panel tree) the whole UI, and
            // dropping the layout caches releases their retained meshes. Enough to stop the growth and
            // leave the game alive to inspect, without this diagnostic reaching outside the UI layer.
            profiler.OnTripwire = () =>
            {
                Hide();
                InvalidateGraphCaches();
            };

            _leakProfiler = profiler;
            _leakProfilerLastUiOpen = _isVisible;
            _leakProfiler.Mark("START", _isVisible, sceneName);
        }

        // An explicit marker row on every visibility flip, so the UI-open and UI-closed stretches of a
        // session can be compared directly instead of being inferred from timestamps. The UI-closed
        // stretches are the control: they carry the host game's own background memory drift, which has
        // to be subtracted before any growth here can be called this mod's fault.
        if (_isVisible != _leakProfilerLastUiOpen)
        {
            _leakProfiler.Mark(_isVisible ? "UI_OPEN" : "UI_CLOSED", _isVisible, sceneName);
            _leakProfilerLastUiOpen = _isVisible;
        }

        _leakProfiler.Sample(_isVisible, sceneName);
    }

    // Called by FsmMasterPlugin on initial Awake and on every scene load (which already owns the
    // PlayMakerFSM discovery for its own persisted-edit reapplication, so this reuses that array
    // rather than re-walking the scene a second time) - never from the toggle-overlay hotkey itself
    // (see Update).
    // Tab selection (FsmTabManager) is intentionally untouched here - a tab whose FSM isn't in the
    // new snapshot is rebound to not-live by FsmMasterPlugin's own FsmTabManager.RebindAfterRefresh
    // call, not reset by this method. The graph/side-panel caches are invalidated as the very last
    // step, after the new snapshot has been fully captured and logged - not interleaved with that
    // work - so nothing here can observe a state where the new snapshot exists but the caches built
    // from the previous scene's snapshot haven't been torn down yet.
    internal void RefreshSnapshot(string sceneName, PlayMakerFSM[] components)
    {
        // Any search still in flight is scanning the outgoing scene's FSMs against a search origin that
        // is about to be destroyed with it, so it can only produce misses (and log them) from here on.
        CancelEventSearch();
        ClearNoResultMarkers();

        // Every pick candidate holds renderers/colliders belonging to the outgoing scene's objects, so the
        // list goes with that scene rather than being re-projected against components being destroyed as
        // this runs.
        CancelObjectPick();

        // Every hierarchy address cached for the outgoing scene's objects describes objects that are being
        // destroyed with it - see FsmGameObjectPath, whose entries are only as current as the hierarchy they
        // were read from.
        FsmGameObjectPath.InvalidateCache();

        _snapshot = FsmDataCollector.CollectSnapshot(sceneName, components);
        _fullInfoCache.Clear();
        _notFoundThisScene.Clear();

        if (_snapshot.Fsms.Count == 0)
        {
            _logger.LogInfo("[FsmMaster] Graph overlay: no live PlayMakerFSM instances found in this scene.");
        }

        // Sizes what this scan did not see - see FsmDiscoveryCensus. Runs from here rather than from each
        // loader's own scan so every platform reports the same numbers in the same shape, which is the
        // only way the exclusions are comparable between them. Off unless diagnostics are on: it walks
        // every loaded GameObject in the process.
        if (_performance.DiagnosticsEnabled.Value)
        {
            FsmDiscoveryCensus.Report(_logger, sceneName, components);
        }

        InvalidateGraphCaches();
    }

    // Called by each loader's Fsm.Preprocess hook (FsmActivatedPatch/FsmActivationPatches.OnFsmPreprocess)
    // the moment a brand-new FSM finishes initializing - closes the gap where an object instantiated
    // mid-scene (e.g. a clone of a preloaded template) would otherwise sit invisible to the graph
    // overlay/right panel/Open dropdown until the next full RefreshSnapshot (scene load, or a savestate
    // rescan). Requires the initial scan to already have happened for this scene: _snapshot is null only
    // between Awake starting and its own first RefreshSnapshot call, a window no gameplay FSM's Preprocess
    // can fire within. Skips components already present rather than appending a duplicate entry - Preprocess
    // is documented (FsmActivatedPatch's own comment) to run exactly once per Fsm, but this guards against
    // ever double-adding if that ever changes.
    //
    // Must still invalidate this component's own FsmKey out of _fullInfoCache/_notFoundThisScene:
    // ResolveFsmInfo (called every frame for whichever tab is active, and by the Open dropdown) caches
    // both hits and misses per FsmKey for the rest of the scene visit. A clone sharing its source
    // template's FsmKey (same GameObjectName - common for pooled/renamed-on-spawn objects) can easily
    // already be cached, positively (as the stale template's own FsmInfo) or negatively (a lookup that
    // ran before this Fsm went live), before this method ever runs - leaving either cache entry in place
    // would mean the graph keeps "hooking" the old template or nothing at all, never this newly-live
    // instance.
    internal void TryAddFsm(PlayMakerFSM component)
    {
        if (_snapshot == null)
        {
            return;
        }

        foreach (FsmIdentityInfo existing in _snapshot.Fsms)
        {
            if (existing.Component == component)
            {
                return;
            }
        }

        _snapshot.Fsms.Add(FsmDataCollector.CollectIdentity(component));

        string fsmKey = FsmIdentity.GetFsmKey(component);
        _fullInfoCache.Remove(fsmKey);
        _notFoundThisScene.Remove(fsmKey);

        // A pinned tab caches under its instance key, which this component may be the live copy for.
        foreach (string key in new List<string>(_fullInfoCache.Keys))
        {
            if (FsmIdentity.IsInstanceKey(key) && FsmIdentity.BaseKeyOf(key) == fsmKey)
            {
                _fullInfoCache.Remove(key);
            }
        }

        _notFoundThisScene.RemoveWhere(key => FsmIdentity.IsInstanceKey(key) && FsmIdentity.BaseKeyOf(key) == fsmKey);
    }

    // Called only on the hidden -> visible edge (Show, and the toggle-overlay hotkey in Update) - opens
    // a graph tab for every FSM that currently has at least one edit in effect (see
    // FsmEditManager.GetEditedFsmKeys, tracked continuously regardless of overlay visibility) but isn't
    // already an open tab, so edits picked up while the UI was closed (an auto-loaded preset reapplied
    // on scene load, or edits left over from earlier in the session) are immediately visible without
    // the player having to remember which FSMs to reopen through the Open dropdown. Reads only the edit
    // manager's already-maintained live-instance bookkeeping - no new scanning of the scene - and skips
    // any edited key with no live instance right now, since there's no PlayMakerFSM component to build
    // a tab's label from.
    private void AutoOpenEditedTabs()
    {
        List<FsmIdentityInfo>? editedLiveFsms = null;
        foreach (string fsmKey in _editManager.GetEditedFsmKeys())
        {
            PlayMakerFSM? component = null;
            foreach (Fsm liveInstance in _editManager.GetLiveInstances(fsmKey))
            {
                if (liveInstance.FsmComponent != null)
                {
                    component = liveInstance.FsmComponent;
                    break;
                }
            }

            if (component == null)
            {
                continue;
            }

            editedLiveFsms ??= new List<FsmIdentityInfo>();
            editedLiveFsms.Add(new FsmIdentityInfo
            {
                Component = component,
                FsmKey = fsmKey,
                FsmName = component.FsmName,
                GameObjectName = component.gameObject.name,
            });
        }

        if (editedLiveFsms != null)
        {
            _tabManager.EnsureOpen(editedLiveFsms);
        }
    }

    // rightPanelScreenRect/monitorPanelScreenRect/openDropdownScreenRect are the uGUI panels' current
    // screen rects (top-left origin, matching both this Rect's own convention and IMGUI's
    // Event.current.mousePosition - no axis flip needed, unlike CanvasNode.IsMouseOver's conversion to
    // Input.mousePosition), or null whenever a given panel is hidden - see FsmMasterPlugin.OnGUI, which
    // computes them from CanvasNode.Position/Size each frame. openDropdownScreenRect is separate from
    // rightPanelScreenRect because the dropdown isn't clipped to the right panel's own rect and can
    // extend past it (see FsmRightPanel.OpenDropdownScreenRect).
    //
    // progressBarScreenRect is optional because only a loader with something long-running to report has
    // one (see FsmProgressBar) - the rest pass nothing and the graph draws over that region as before.
    public void OnGUI(FsmTabState? activeTab, Rect? rightPanelScreenRect, Rect? monitorPanelScreenRect,
        Rect? openDropdownScreenRect, Rect? progressBarScreenRect = null)
    {
        // Drawn regardless of _isVisible/_snapshot - active edits stay applied to their live FSMs
        // whether or not the graph overlay itself is currently open (see FsmEditManager._activeEdits),
        // so this is meant as a standing reminder rather than something tied to the overlay's own
        // toggle state.
        if (ShowEditIndicator && _editManager.GetEditedFsmKeys().Count > 0)
        {
            DrawEditIndicator();
        }

        if (!_isVisible || _snapshot == null)
        {
            return;
        }

        var canvasRect = new Rect(0f, 0f, Screen.width, Screen.height);

        // Pick mode takes over the whole event: no vignette, no graphs, no graph input. The point of the
        // gesture is to aim at something in the game world, and every one of those is either drawn over
        // what's being aimed at or competing for the same click.
        if (_viewOptions.ObjectPickActive)
        {
            CollectHudOccluders(rightPanelScreenRect, monitorPanelScreenRect, openDropdownScreenRect, progressBarScreenRect);
            HandleObjectPick();
            return;
        }

        // Every HUD panel's current screen rect, plus the screen broken into the disjoint rects that no
        // panel covers - the region the graph is free to draw into. Legacy OnGUI always composites on
        // top of the uGUI canvas regardless of draw order, so anything the graph paints inside a panel's
        // rect covers that panel; both are recomputed per event because the panels are freely draggable
        // and resizable (see FsmRightPanel/FsmMonitorPanel's own drag/resize handles).
        CollectHudOccluders(rightPanelScreenRect, monitorPanelScreenRect, openDropdownScreenRect, progressBarScreenRect);
        SubtractRects(canvasRect, _hudOccluders, _graphClipRegions);

        // The menu a completed pick leaves behind gets first refusal on the event, for the same reason
        // any popup does: it's drawn over the graph, so a click on it must not also reach whatever it's
        // covering. It draws at the very end instead, once the graph it sits on top of is down.
        if (_pickMenuOpen && HandlePickMenuInput())
        {
            return;
        }

        // Semi-transparent dark fill, shown whenever the uGUI right panel itself is up (mirrors
        // _rightPanel.ActiveSelf in FsmMasterPlugin.Update, which is driven by these same two fields) -
        // not just while the Open dropdown specifically is expanded. Skips each panel's own rect for
        // the same reason the graph does, and off the same region list.
        if (_viewOptions.ShowMainPanel)
        {
            DrawVignette();
        }

        // Pinned tabs other than the active one draw first (so the active tab's own graph, drawn
        // last/on top below, is never hidden behind one) - each as a frozen, non-interactive "ghost"
        // using that tab's own last pan/zoom/selection, dimmed while the right panel/tab strip is up
        // (SelectionUiVisible) so it reads as background reference rather than something you could
        // currently be editing. In minimal view (SelectionUiVisible false, no tab strip to show which
        // tab is even "active"), every drawn graph - pinned or active - renders at full color instead.
        // A tab's own IsMinimized flag (set by its minimize button in the tab strip) suppresses just
        // that tab's graph, independent of every other open tab.
        foreach (FsmTabState tab in _tabManager.Tabs)
        {
            if (!tab.IsPinned || !tab.IsLive || tab.IsMinimized || ReferenceEquals(tab, activeTab))
            {
                continue;
            }

            FsmInfo? pinnedFsm = ResolveFsmInfo(tab.FsmKey);
            if (pinnedFsm != null)
            {
                DrawGraph(pinnedFsm, tab, canvasRect, interactive:false, dim: _viewOptions.ShowMainPanel);
            }
        }

        // A tab stays open even once its backing FSM disappears from the scene (see
        // FsmTabManager.RebindAfterRefresh) - IsLive false / an unresolvable FsmKey both mean "draw
        // nothing for the graph this frame," not "drop the tab." IsMinimized is the same suppression
        // the pinned-ghost loop above applies, just for whichever tab happens to be active.
        FsmInfo? activeFsm = activeTab is { IsLive: true, IsMinimized: false } ? ResolveFsmInfo(activeTab.FsmKey) : null;

        if (activeFsm != null)
        {
            DrawGraph(activeFsm, activeTab!, canvasRect, interactive:true, dim: false);
        }
        else if (_draggingTransition != null)
        {
            // HandleTransitionDrag (which normally clears _draggingTransition on MouseUp) only ever
            // runs from inside the DrawGraph(..., interactive:true, ...) call just above, which this
            // branch means didn't happen this event - the active tab's own FSM briefly failed to
            // resolve (ResolveFsmInfo returning null for a component mid-destroy, or IsLive/IsMinimized
            // flipping for a frame during a scene reload or respawn - all routine on a combat FSM).
            // Without this, a MouseUp landing on exactly that gap event is silently dropped, leaving
            // _draggingTransition armed forever: the MouseDown arming check requires it to be null (see
            // the action-zone block in DrawCachedGraph), so every later drag attempt on this tab would
            // silently fail to arm at all - falling through to a plain node click or a background pan
            // instead - until something else happened to reset it. Aborting the drag here the moment
            // its own frame goes missing keeps a single dropped event from wedging every attempt after it.
            _draggingTransition = null;
        }
        else if (_draggingNode != null)
        {
            // Same gap, same abort, for the node move gesture - it can't wedge the way the drag above
            // does (arming it doesn't require it to be null first), but a press left armed across a
            // missing frame would otherwise commit a move measured from a press position the graph has
            // since panned or zoomed away from.
            _draggingNode = null;
        }
        else if (_marquee != null)
        {
            // Same gap again: the box is anchored in screen space, so one left armed across a frame the
            // graph didn't draw would commit against nodes the pan/zoom has since moved out from under it.
            _marquee = null;
        }

        if (_pickMenuOpen)
        {
            DrawPickMenu();
        }

        // Reconciles everything EnsureTracked/the StateChanged hook observed this frame - see
        // FsmActiveStateTracker.CommitFrame's own comment for why this is gated on Repaint specifically
        // rather than running on every OnGUI event.
        if (Event.current.type == EventType.Repaint)
        {
            _activeStateTracker.CommitFrame();
        }
    }

    // The screen rects of every HUD panel currently up, and the disjoint rects of the screen left over
    // once those are subtracted. Everything the overlay paints - graph chrome, transition lines, labels,
    // the vignette - is confined to the leftover set, so none of it covers a panel.
    // Both are reused across calls rather than freshly allocated: OnGUI (and everything it calls) runs
    // once per IMGUI event - Layout, Repaint, every mouse/key event - not once per frame, so a fresh
    // List<> here would allocate several times more often than the actual frame rate.
    private readonly List<Rect> _hudOccluders = new(4);
    private readonly List<Rect> _graphClipRegions = new(8);

    private void CollectHudOccluders(Rect? rightPanelScreenRect, Rect? monitorPanelScreenRect,
        Rect? openDropdownScreenRect, Rect? progressBarScreenRect)
    {
        _hudOccluders.Clear();
        if (rightPanelScreenRect.HasValue)
        {
            _hudOccluders.Add(rightPanelScreenRect.Value);
        }

        // The monitor panel is the one panel that survives the toggle-minimal-view hotkey, so it's the
        // only one still on screen in a view whose whole point is an unobstructed graph. It reports a
        // rect shrunk to just its value rows there rather than its full frame (see
        // FsmMonitorPanel.ScreenRect), so the graph draws right up to the readout instead of leaving a
        // panel-sized hole in itself - no special case is needed here.
        if (monitorPanelScreenRect.HasValue)
        {
            _hudOccluders.Add(monitorPanelScreenRect.Value);
        }

        // Shown only while a long-running load is in flight, and deliberately not tied to the overlay's
        // visibility - so unlike the panels above it can appear over a graph that is already drawn.
        if (progressBarScreenRect.HasValue)
        {
            _hudOccluders.Add(progressBarScreenRect.Value);
        }

        // The Open dropdown isn't clipped to the right panel's own rect and routinely extends past it
        // (a resized-down panel, or a scene/object/FSM list tall enough to overflow), so the panel rect
        // alone doesn't cover everywhere it can render.
        if (openDropdownScreenRect.HasValue)
        {
            _hudOccluders.Add(openDropdownScreenRect.Value);
        }

        // The pick menu is IMGUI rather than uGUI, so it isn't one of the panel rects passed in - but it
        // occludes the graph exactly like they do, and counting it here is also what stops a click on one
        // of its rows from reaching the graph underneath (see the _hudOccluders check in the node
        // hit-test path).
        if (_pickMenuOpen)
        {
            _hudOccluders.Add(_pickMenuRect);
        }
    }

    // Breaks `region` into the disjoint rects covering everything in it that no hole covers. Each hole
    // splits every surviving piece it overlaps into up to four smaller pieces (the bands above and
    // below the overlap, then the strips left and right of it), so the result stays a set of plain
    // rects - which is what both the GL viewport clip and IMGUI's clip groups can actually consume,
    // neither having any notion of a hole. A single right-docked, full-height panel collapses to one
    // piece, the same strip the old "everything left of the panel" approximation produced; a panel
    // dragged anywhere else, or a second panel, is where the two diverge.
    private static void SubtractRects(Rect region, List<Rect> holes, List<Rect> into)
    {
        into.Clear();
        into.Add(region);

        foreach (Rect hole in holes)
        {
            // Backwards so removing a piece can't disturb the indices of the ones still to be checked.
            // Pieces appended by this same hole land past the starting index and are skipped, which is
            // correct - they're already outside it.
            for (int i = into.Count - 1; i >= 0; i--)
            {
                Rect piece = into[i];
                if (!piece.Overlaps(hole))
                {
                    continue;
                }

                into.RemoveAt(i);

                float xMin = Mathf.Max(piece.xMin, hole.xMin);
                float xMax = Mathf.Min(piece.xMax, hole.xMax);
                float yMin = Mathf.Max(piece.yMin, hole.yMin);
                float yMax = Mathf.Min(piece.yMax, hole.yMax);

                AddIfNotEmpty(into, piece.xMin, piece.yMin, piece.xMax, yMin);
                AddIfNotEmpty(into, piece.xMin, yMax, piece.xMax, piece.yMax);
                AddIfNotEmpty(into, piece.xMin, yMin, xMin, yMax);
                AddIfNotEmpty(into, xMax, yMin, piece.xMax, yMax);
            }
        }
    }

    private static void AddIfNotEmpty(List<Rect> into, float xMin, float yMin, float xMax, float yMax)
    {
        if (xMax > xMin && yMax > yMin)
        {
            into.Add(Rect.MinMaxRect(xMin, yMin, xMax, yMax));
        }
    }

    // Darkens the whole screen except wherever a HUD panel currently sits. IMGUI has no way to punch a
    // hole out of an already-drawn box, so this fills the same subtracted region set everything else
    // draws through - correct regardless of where the panels have been dragged to, whether they
    // overlap, or whether only one of them is currently visible.
    private void DrawVignette()
    {
        if (Event.current.type != EventType.Repaint)
        {
            return;
        }

        Color previousColor = GUI.color;
        GUI.color = _colors.VignetteColor.Value;
        try
        {
            foreach (Rect region in _graphClipRegions)
            {
                GUI.DrawTexture(region, Texture2D.whiteTexture);
            }
        }
        finally
        {
            GUI.color = previousColor;
        }
    }

    private static bool IsInsideAny(Vector2 point, List<Rect> rects)
    {
        foreach (Rect rect in rects)
        {
            if (rect.Contains(point))
            {
                return true;
            }
        }

        return false;
    }

    // Second guard alongside the HUD rect exclusion: uGUI content can render outside any rect reported
    // to this class, so subtracting the reported rects alone can't account for all of it. Note this polls a
    // separate channel from CanvasScrollView/CanvasHorizontalScrollStrip's own direct
    // Input.mouseScrollDelta polling - a scroll-wheel gesture over one of those could still also
    // reach this method's ScrollWheel branch in HandlePanAndZoom if IsPointerOverGameObject somehow
    // returned false while the pointer is actually over uGUI content; this hasn't been observed, but
    // is worth watching for if a report of the graph zooming while scrolling a panel ever comes in.
    private static bool IsPointerOverUi() =>
        EventSystem.current != null && EventSystem.current.IsPointerOverGameObject();

    // Pick mode: click an object in the game world to open its FSMs (File > Fsm Picker). The
    // candidate list is built once on entry - see FsmScenePicker.Collect - and re-projected on every event
    // after that, since both the objects and the camera move.
    private const float PickOutlineThickness = 2f;
    private const float PickLabelFontSize = 13f;
    private const float PickLabelHeight = 20f;
    private const float PickLabelPadding = 4f;

    // How much of the label has to fit to the right of the outline's top-left corner for anchoring it
    // there to be worth doing - below this the corner is close enough to the right edge that the name
    // would be clipped to nothing, so the cursor placement is used instead.
    private const float PickMinLabelVisibleWidth = 120f;

    // Keeps the cursor-anchored label clear of the pointer itself rather than drawn under it.
    private const float PickCursorLabelOffset = 14f;
    private const float PickHintHeight = 24f;
    private const float PickHintMargin = 12f;
    private const float PickHintWidth = 520f;

    private List<FsmScenePicker.Candidate>? _pickCandidates;
    private readonly List<FsmScenePicker.Candidate> _pickHits = new(4);
    private int _pickCycleIndex;
    private GUIStyle? _pickLabelStyle;
    private GUIStyle? _pickHintStyle;

    // Ends pick mode wherever it's being ended from - the click that completes it, Escape, the overlay
    // being closed, or a scene change (every candidate holds components from the outgoing scene, so the
    // list has to go with it rather than be re-projected against destroyed objects).
    private void CancelObjectPick()
    {
        _pickCandidates = null;
        _pickHits.Clear();
        _pickCycleIndex = 0;
        _viewOptions.ObjectPickActive = false;
        ClosePickMenu();
    }

    private void HandleObjectPick()
    {
        Event current = Event.current;

        if (current.type == EventType.KeyDown && current.keyCode == KeyCode.Escape)
        {
            CancelObjectPick();
            current.Use();
            return;
        }

        _pickCandidates ??= FsmScenePicker.Collect(_snapshot!);

        Camera? camera = FsmScenePicker.ResolveCamera();
        if (camera == null)
        {
            // No camera to project through means nothing can be aimed at this event - the hint below is
            // still worth drawing, so the mode doesn't look like it silently failed.
            DrawPickHint();
            return;
        }

        // A pointer over the mod's own UI is aiming at that UI, not at the world behind it. Both checks
        // are needed for the same reason HandlePanAndZoom uses both: the reported panel rects don't cover
        // every piece of uGUI content, and IsPointerOverGameObject alone can't see a popup that hasn't
        // registered a raycast target.
        bool overOwnUi = IsInsideAny(current.mousePosition, _hudOccluders) || IsPointerOverUi();
        if (overOwnUi)
        {
            _pickHits.Clear();
        }
        else
        {
            FsmScenePicker.PickAt(_pickCandidates, camera, current.mousePosition, _pickHits);
        }

        // Overlapping objects are the normal case in a 2D room, so the pick offers all of them rather than
        // only the smallest: the wheel steps through whatever is stacked under the cursor. The index is
        // wrapped per event instead of clamped on change, since the hit count changes as the pointer moves.
        if (_pickHits.Count > 1 && current.type == EventType.ScrollWheel)
        {
            _pickCycleIndex += current.delta.y > 0f ? 1 : -1;
            current.Use();
        }

        int hitIndex = _pickHits.Count > 0 ? ((_pickCycleIndex % _pickHits.Count) + _pickHits.Count) % _pickHits.Count : 0;

        if (current.type == EventType.MouseDown && current.button == 0 && !overOwnUi)
        {
            FsmScenePicker.Candidate? picked = _pickHits.Count > 0 ? _pickHits[hitIndex] : null;

            // A click on nothing ends the mode too: there's no object under the cursor to wait for, and
            // leaving it armed would swallow the next click as well. Run before the menu is opened, since
            // ending the mode is also what closes any menu a previous pick left up.
            CancelObjectPick();

            if (picked != null)
            {
                _logger.LogInfo($"[FsmMaster] Pick: '{picked.Label}' ({picked.FsmCount} fsm(s)), 1 of {_pickHits.Count} object(s) under the cursor.");
                OpenPickMenu(picked, current.mousePosition);
            }

            current.Use();
            return;
        }

        if (current.type != EventType.Repaint)
        {
            return;
        }

        if (_pickHits.Count > 0)
        {
            DrawPickHighlight(_pickHits[hitIndex], hitIndex, _pickHits.Count);
        }

        DrawPickHint();
    }

    // The outline of the part the hit test actually matched (FsmScenePicker.Candidate.HitRect - one
    // renderer or collider, not a box over the whole object), plus a label naming it and how many FSMs it
    // carries. Deliberately the matched part rather than the object's full extent, so what's drawn is
    // exactly what the click will act on: an object whose extent is drawn wider than it can be clicked -
    // or the reverse - is worse than no highlight at all. Drawn with
    // plain GUI calls rather than the graph's retained meshes for the same reason the edit indicator is:
    // it's fixed screen-space chrome that exists only for the few seconds this mode is up, so the mesh
    // path's caching would cost more to invalidate per frame than it saves. Borrows SelectedStateColor
    // rather than introducing a palette entry of its own - this is the same idea the graph already draws
    // in that color (the thing you have picked out), and a new entry would have to be bound by every
    // loader's own color config.
    private void DrawPickHighlight(FsmScenePicker.Candidate candidate, int hitIndex, int hitCount)
    {
        Color outlineColor = _colors.SelectedStateColor.Value;
        Rect rect = candidate.HitRect;

        Color previousColor = GUI.color;
        GUI.color = outlineColor;
        try
        {
            GUI.DrawTexture(new Rect(rect.x, rect.y, rect.width, PickOutlineThickness), Texture2D.whiteTexture);
            GUI.DrawTexture(new Rect(rect.x, rect.yMax - PickOutlineThickness, rect.width, PickOutlineThickness), Texture2D.whiteTexture);
            GUI.DrawTexture(new Rect(rect.x, rect.y, PickOutlineThickness, rect.height), Texture2D.whiteTexture);
            GUI.DrawTexture(new Rect(rect.xMax - PickOutlineThickness, rect.y, PickOutlineThickness, rect.height), Texture2D.whiteTexture);
        }
        finally
        {
            GUI.color = previousColor;
        }

        if (_pickLabelStyle == null)
        {
            EnsurePickFont();
            _pickLabelStyle = new GUIStyle
            {
                font = _dynamicFont,
                fontSize = (int)PickLabelFontSize,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                clipping = TextClipping.Overflow,
                wordWrap = false,
            };
            _pickLabelStyle.normal.textColor = outlineColor;
        }

        string fsmCount = candidate.FsmCount == 1 ? "1 fsm" : $"{candidate.FsmCount} fsms";
        string cycle = hitCount > 1 ? $"  [{hitIndex + 1}/{hitCount}, scroll to cycle]" : "";
        var label = new GUIContent($"{candidate.Label} ({fsmCount}){cycle}");
        float labelWidth = Mathf.Min(_pickLabelStyle.CalcSize(label).x + PickLabelPadding * 2f, Screen.width);

        // The label normally sits just above the outline's top-left corner, which is only any use while
        // that corner is actually on screen. A big object's box routinely runs off two or three edges at
        // once (and a box larger than the viewport has no visible corner at all), so anchoring it there
        // unconditionally is how the name of what's being aimed at ends up drawn outside the window. When
        // the corner isn't usable the label follows the cursor instead - the one point guaranteed to be on
        // screen, and the only thing tying the label to the object once no outline edge is visible, which
        // is also why the cursor placement gets a backing plate the anchored one doesn't need.
        bool anchorUsable =
            rect.xMin >= 0f
            && rect.xMin <= Screen.width - PickMinLabelVisibleWidth
            && rect.yMin >= PickLabelHeight
            && rect.yMin <= Screen.height;

        Vector2 origin = anchorUsable
            ? new Vector2(rect.xMin, rect.yMin - PickLabelHeight)
            : Event.current.mousePosition + new Vector2(PickCursorLabelOffset, PickCursorLabelOffset);

        var labelRect = new Rect(
            Mathf.Clamp(origin.x, 0f, Mathf.Max(0f, Screen.width - labelWidth)),
            Mathf.Clamp(origin.y, 0f, Mathf.Max(0f, Screen.height - PickLabelHeight)),
            labelWidth,
            PickLabelHeight);

        if (!anchorUsable)
        {
            FillRect(labelRect, PickMenuBackgroundColor);
        }

        GUI.Label(new Rect(labelRect.x + PickLabelPadding, labelRect.y, labelRect.width - PickLabelPadding * 2f, labelRect.height), label, _pickLabelStyle);
    }

    private void DrawPickHint()
    {
        if (_pickHintStyle == null)
        {
            EnsurePickFont();
            _pickHintStyle = new GUIStyle
            {
                font = _dynamicFont,
                fontSize = (int)PickLabelFontSize,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                clipping = TextClipping.Clip,
                wordWrap = false,
            };
            _pickHintStyle.normal.textColor = Color.white;
        }

        var rect = new Rect((Screen.width - PickHintWidth) / 2f, PickHintMargin, PickHintWidth, PickHintHeight);
        GUI.Label(rect, "Click an object to list its FSMs  -  Esc to cancel", _pickHintStyle);
    }

    private void EnsurePickFont() =>
        EnsureDynamicFont();

    // The menu a completed pick leaves at the cursor, listing the clicked object's FSMs so one of them can
    // be opened without going back to the panel for it. Drawn here rather than handed to the right panel's
    // Open dropdown: the dropdown lives at the top of a panel that's usually on the far side of the screen
    // from whatever was just aimed at, and half the point of picking on screen is not having to look away
    // from it. Plain GUI calls for the same reason the pick highlight uses them - screen-space chrome with
    // a lifetime of a few seconds, which the graph's retained meshes would cost more to keep in step with
    // than they save.
    private const float PickMenuWidth = 280f;
    private const float PickMenuRowHeight = 20f;
    private const float PickMenuHeaderHeight = 22f;
    private const float PickMenuPadding = 4f;
    private const float PickMenuBorder = 1f;

    // Leaves the menu short enough to still read the object it belongs to underneath it. Anything past
    // this scrolls (Hornet alone carries sixteen FSMs, and she is not the extreme case).
    private const float PickMenuMaxHeight = 320f;

    private static readonly Color PickMenuBackgroundColor = new(0.09f, 0.09f, 0.11f, 0.96f);
    private static readonly Color PickMenuHeaderColor = new(0.16f, 0.16f, 0.19f, 0.98f);
    private static readonly Color PickMenuHoverColor = new(0.24f, 0.24f, 0.28f, 1f);

    private bool _pickMenuOpen;
    private string _pickMenuTitle = "";
    private readonly List<int> _pickMenuFsmIndices = new();
    private readonly List<string> _pickMenuFsmNames = new();
    private Rect _pickMenuRect;
    private int _pickMenuFirstRow;
    private int _pickMenuVisibleRows;
    private GUIStyle? _pickMenuTitleStyle;
    private GUIStyle? _pickMenuRowStyle;

    private void ClosePickMenu()
    {
        _pickMenuOpen = false;
        _pickMenuFsmIndices.Clear();
        _pickMenuFsmNames.Clear();
        _pickMenuFirstRow = 0;
    }

    private void OpenPickMenu(FsmScenePicker.Candidate candidate, Vector2 guiPoint)
    {
        _pickMenuFsmIndices.Clear();
        _pickMenuFsmNames.Clear();
        _pickMenuFsmIndices.AddRange(candidate.FsmIndices);
        _pickMenuFsmNames.AddRange(candidate.FsmNames);
        _pickMenuTitle = candidate.Label;
        _pickMenuFirstRow = 0;
        _pickMenuOpen = true;

        int rowCount = _pickMenuFsmIndices.Count;
        int maxRows = Mathf.Max(1, Mathf.FloorToInt((PickMenuMaxHeight - PickMenuHeaderHeight - PickMenuPadding * 2f) / PickMenuRowHeight));
        if (rowCount > maxRows)
        {
            // One row of the budget goes to the scroll-position footer under the list.
            maxRows = Mathf.Max(1, maxRows - 1);
        }

        _pickMenuVisibleRows = Mathf.Min(rowCount, maxRows);

        float footerHeight = rowCount > _pickMenuVisibleRows ? PickMenuRowHeight : 0f;
        float height = PickMenuHeaderHeight + PickMenuPadding * 2f + _pickMenuVisibleRows * PickMenuRowHeight + footerHeight;

        // Opens down-right of the cursor where there's room and flips back over it where there isn't, so
        // the menu never lands half off screen for an object clicked near an edge.
        float x = Mathf.Clamp(guiPoint.x, 0f, Mathf.Max(0f, Screen.width - PickMenuWidth));
        float y = Mathf.Clamp(guiPoint.y, 0f, Mathf.Max(0f, Screen.height - height));
        _pickMenuRect = new Rect(x, y, PickMenuWidth, height);
    }

    private Rect PickMenuRowRect(int visibleIndex) => new(
        _pickMenuRect.x + PickMenuPadding,
        _pickMenuRect.y + PickMenuHeaderHeight + PickMenuPadding + visibleIndex * PickMenuRowHeight,
        _pickMenuRect.width - PickMenuPadding * 2f,
        PickMenuRowHeight);

    // Returns true when the event was the menu's to consume, which is what stops the click that picks an
    // FSM from also panning the graph behind it.
    private bool HandlePickMenuInput()
    {
        Event current = Event.current;

        if (current.type == EventType.KeyDown && current.keyCode == KeyCode.Escape)
        {
            ClosePickMenu();
            current.Use();
            return true;
        }

        bool overMenu = _pickMenuRect.Contains(current.mousePosition);

        if (current.type == EventType.ScrollWheel && overMenu && _pickMenuFsmIndices.Count > _pickMenuVisibleRows)
        {
            _pickMenuFirstRow = Mathf.Clamp(_pickMenuFirstRow + (current.delta.y > 0f ? 1 : -1), 0, _pickMenuFsmIndices.Count - _pickMenuVisibleRows);
            current.Use();
            return true;
        }

        if (current.type != EventType.MouseDown || current.button != 0)
        {
            return false;
        }

        // A click anywhere else dismisses the menu without acting on it - and is consumed rather than
        // passed through, so dismissing it can't double as a click on the graph underneath.
        if (!overMenu)
        {
            ClosePickMenu();
            current.Use();
            return true;
        }

        for (int visibleIndex = 0; visibleIndex < _pickMenuVisibleRows; visibleIndex++)
        {
            int rowIndex = _pickMenuFirstRow + visibleIndex;
            if (rowIndex >= _pickMenuFsmIndices.Count || !PickMenuRowRect(visibleIndex).Contains(current.mousePosition))
            {
                continue;
            }

            OpenPickedFsm(_pickMenuFsmIndices[rowIndex]);
            break;
        }

        // Consumed whether or not a row was actually hit: the header and the padding around the rows are
        // still the menu's own surface, not a hole through to the graph.
        current.Use();
        return true;
    }

    // The snapshot indices the menu holds are only meaningful against the snapshot the pick was collected
    // from; a refresh closes the menu (see CancelObjectPick's callers), so the range check here is for the
    // frame a refresh lands on rather than an expected outcome.
    private void OpenPickedFsm(int snapshotIndex)
    {
        if (_snapshot == null || snapshotIndex < 0 || snapshotIndex >= _snapshot.Fsms.Count)
        {
            ClosePickMenu();
            return;
        }

        _tabManager.OpenOrFocus(_snapshot.Fsms[snapshotIndex]);
        ClosePickMenu();
    }

    private void DrawPickMenu()
    {
        if (Event.current.type != EventType.Repaint)
        {
            return;
        }

        if (_pickMenuTitleStyle == null || _pickMenuRowStyle == null)
        {
            EnsurePickFont();
            _pickMenuTitleStyle = new GUIStyle
            {
                font = _dynamicFont,
                fontSize = (int)PickLabelFontSize,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                clipping = TextClipping.Clip,
                wordWrap = false,
            };
            _pickMenuTitleStyle.normal.textColor = Color.white;

            _pickMenuRowStyle = new GUIStyle(_pickMenuTitleStyle) { fontStyle = FontStyle.Normal };
            _pickMenuRowStyle.normal.textColor = Color.white;
        }

        Color accent = _colors.SelectedStateColor.Value;
        Vector2 mouse = Event.current.mousePosition;

        // A border drawn as a slightly larger filled rect behind the body, which is all IMGUI offers
        // without a nine-slice texture to stretch.
        FillRect(new Rect(_pickMenuRect.x - PickMenuBorder, _pickMenuRect.y - PickMenuBorder, _pickMenuRect.width + PickMenuBorder * 2f, _pickMenuRect.height + PickMenuBorder * 2f), accent);
        FillRect(_pickMenuRect, PickMenuBackgroundColor);
        FillRect(new Rect(_pickMenuRect.x, _pickMenuRect.y, _pickMenuRect.width, PickMenuHeaderHeight), PickMenuHeaderColor);

        _pickMenuTitleStyle.normal.textColor = accent;
        GUI.Label(new Rect(_pickMenuRect.x + PickMenuPadding, _pickMenuRect.y, _pickMenuRect.width - PickMenuPadding * 2f, PickMenuHeaderHeight), _pickMenuTitle, _pickMenuTitleStyle);

        for (int visibleIndex = 0; visibleIndex < _pickMenuVisibleRows; visibleIndex++)
        {
            int rowIndex = _pickMenuFirstRow + visibleIndex;
            if (rowIndex >= _pickMenuFsmIndices.Count)
            {
                break;
            }

            Rect rowRect = PickMenuRowRect(visibleIndex);
            if (rowRect.Contains(mouse))
            {
                FillRect(rowRect, PickMenuHoverColor);
            }

            GUI.Label(new Rect(rowRect.x + PickMenuPadding, rowRect.y, rowRect.width - PickMenuPadding * 2f, rowRect.height), _pickMenuFsmNames[rowIndex], _pickMenuRowStyle);
        }

        // Only drawn when there's something above/below to reach, so the menu doesn't imply a scroll it
        // doesn't have.
        if (_pickMenuFsmIndices.Count > _pickMenuVisibleRows)
        {
            string more = $"{_pickMenuFirstRow + 1}-{_pickMenuFirstRow + _pickMenuVisibleRows} / {_pickMenuFsmIndices.Count}  (scroll)";
            _pickMenuRowStyle.normal.textColor = accent;
            GUI.Label(new Rect(_pickMenuRect.x + PickMenuPadding, _pickMenuRect.yMax - PickMenuPadding - PickMenuRowHeight, _pickMenuRect.width - PickMenuPadding * 2f, PickMenuRowHeight), more, _pickMenuRowStyle);
            _pickMenuRowStyle.normal.textColor = Color.white;
        }
    }

    private static void FillRect(Rect rect, Color color)
    {
        Color previousColor = GUI.color;
        GUI.color = color;
        try
        {
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
        }
        finally
        {
            GUI.color = previousColor;
        }
    }

    private const float EditIndicatorFontSize = 14f;
    private const float EditIndicatorMargin = 12f;
    private const float EditIndicatorWidth = 220f;
    private const float EditIndicatorHeight = 24f;

    // Bottom-right "Fsm Edits Active" HUD text. The only real GUI.Label the overlay still draws: it's a
    // fixed-size screen-space overlay rather than part of the graph canvas, so it neither scales with
    // zoom nor benefits from the cached glyph mesh the graph labels use, and one label per frame costs
    // nothing next to the hundreds that pass replaced.
    private void DrawEditIndicator()
    {
        EnsureDynamicFont();

        if (_editIndicatorStyle == null)
        {
            _editIndicatorStyle = new GUIStyle
            {
                font = _dynamicFont,
                fontSize = (int)EditIndicatorFontSize,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleRight,
                clipping = TextClipping.Clip,
                wordWrap = false,
            };
            _editIndicatorStyle.normal.textColor = Color.white;
        }

        var rect = new Rect(
            Screen.width - EditIndicatorWidth - EditIndicatorMargin,
            Screen.height - EditIndicatorHeight - EditIndicatorMargin,
            EditIndicatorWidth,
            EditIndicatorHeight);

        GUI.Label(rect, "Fsm Edits Active", _editIndicatorStyle);
    }

    // The label pass renders glyphs itself (GatherLabels), so all it needs is the Font - no GUIStyle.
    // CreateDynamicFontFromOSFont's string[] overload picks the first installed name from
    // DynamicFontNames it finds; the rendered size is requested per glyph at gather time, so this base
    // size is arbitrary and the font is never re-created per zoom level.
    private void EnsureLabelFont() => EnsureDynamicFont();

    // One font for every label/HUD string this overlay draws. Falls back to Unity's built-in font when
    // the OS can't supply one (see FsmFonts) - _dynamicFontOwned records which happened, since the
    // built-in font is the engine's to keep and must not be destroyed in Shutdown.
    private void EnsureDynamicFont()
    {
        if (_dynamicFont != null)
        {
            return;
        }

        _dynamicFont = FsmFonts.CreateOsFont(DynamicFontNames, (int)DynamicFontPointSize, _logger, out _dynamicFontOwned);
    }

    // Clears every FsmKey's layout cache, not just whichever one _currentCache happens to point at -
    // necessary for RefreshSnapshot's scene-load call (which runs outside any DrawGraph pass, so
    // _currentCache is stale/arbitrary at that point) and harmless for the edit-handler call sites
    // (HandleNodeRightClick etc.), which only ever fire from a rare user action, not a hot per-frame
    // path - a pinned tab's cache rebuilding on the next frame it's drawn costs nothing meaningful.
    private void InvalidateGraphCaches()
    {
        // Each cache's retained chrome/line meshes are UnityEngine.Objects - dropping the cache without
        // Destroying them would leak the native meshes on every scene load, so tear them down first.
        foreach (GraphLayoutCache cache in _layoutCachesByFsmKey.Values)
        {
            DestroyCacheMeshes(cache);
        }

        _layoutCachesByFsmKey.Clear();
    }

    private static void DestroyCacheMeshes(GraphLayoutCache cache)
    {
        if (cache.ChromeMesh != null)
        {
            UnityEngine.Object.Destroy(cache.ChromeMesh);
            LeakCounters.GraphMeshesDestroyed++;
            cache.ChromeMesh = null;
            cache.ChromeMeshRevision = -1;
        }

        if (cache.LineMesh != null)
        {
            UnityEngine.Object.Destroy(cache.LineMesh);
            LeakCounters.GraphMeshesDestroyed++;
            cache.LineMesh = null;
            cache.LineMeshRevision = -1;
        }

        if (cache.LabelMesh != null)
        {
            UnityEngine.Object.Destroy(cache.LabelMesh);
            LeakCounters.GraphMeshesDestroyed++;
            cache.LabelMesh = null;
            cache.LabelMeshRevision = -1;
        }
    }

    // FsmState.Position values live in PlayMaker's own unbounded editor-canvas space, authored
    // per-FSM with an arbitrary origin - fit the view to whatever this FSM's states actually
    // occupy rather than assuming a fixed pan/zoom starting point.
    // Pure function (no instance-field mutation) so callers can seed a specific tab's pan/zoom state
    // rather than always overwriting this overlay's own singleton fields - see the call site in
    // SelectFsm, which is the only remaining caller today.
    internal static (Vector2 PanCenter, float Zoom) FitViewToFsm(FsmInfo fsm)
    {
        if (fsm.States.Count == 0)
        {
            return (Vector2.zero, 1f);
        }

        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        foreach (FsmStateInfo state in fsm.States)
        {
            Rect position = state.State.Position;
            minX = Mathf.Min(minX, position.x);
            minY = Mathf.Min(minY, position.y);
            maxX = Mathf.Max(maxX, position.x + Mathf.Max(position.width, MinNodeWidth));
            maxY = Mathf.Max(maxY, position.y + ComputeNodeWorldHeight(state.Transitions.Count + CountUncoveredNamedEvents(state, null)));
        }

        float worldWidth = Mathf.Max(maxX - minX, 1f) + FitMargin * 2f;
        float worldHeight = Mathf.Max(maxY - minY, 1f) + FitMargin * 2f;

        // Fits against the graph canvas's actual, always-full-screen size (see OnGUI) rather than a
        // size reduced by the list/side panel - the panels are drawn as an overlay on top of the
        // graph, not a reduction of its coordinate space, so fitting against a smaller area here
        // would make the initial zoom inconsistent with how the graph actually renders.
        float canvasWidth = Mathf.Max(Screen.width, 100f);
        float canvasHeight = Mathf.Max(Screen.height, 100f);

        float zoom = Mathf.Clamp(Mathf.Min(canvasWidth / worldWidth, canvasHeight / worldHeight), MinZoom, MaxZoom);
        var panCenter = new Vector2((minX + maxX) / 2f, (minY + maxY) / 2f);
        return (panCenter, zoom);
    }

    // Node height is content-driven (title band + one row per transition, including any added this session,
    // plus one per event the state's actions name that no transition covers - see BuildRowTransitions and
    // BuildUncoveredNamedEvents) rather than the FSM-authored Position.height, so a node's box always fits
    // its row list instead of clipping or leaving dead space based on whatever height was authored in the
    // FSM editor. rowCount is passed in rather than derived here because the caller has already built the
    // lists it counts, and building them twice per node per layout rebuild is exactly the kind of per-node
    // work this file keeps out of the rebuild path.
    private static float ComputeNodeWorldHeight(int rowCount)
    {
        return TitleBarHeight + rowCount * TransitionRowHeight;
    }

    // Reused for every state whose actions name no event a transition doesn't already cover, so the common
    // case allocates nothing - the layout rebuild runs per state per zoom/edit change.
    private static readonly List<string> NoUncoveredEvents = new();

    // The events this state's actions name that no transition on this state responds to - one graph row
    // each, so an action firing an event nothing here catches is visible on the node rather than only in
    // the Actions tab. An event caught by a transition is already drawn as that transition's own row (with
    // its arrow to the target), so listing it twice would just be noise.
    //
    // editSet is consulted for the same reason RebuildNodeLayoutCache consults it per row: a transition's
    // event name can have been rebound this session, and the row it draws under that new name is what
    // covers the event. Both names count as covering - a rebound transition still shows its original name
    // while disabled - so a rename can never briefly produce a duplicate row for the event it moved off.
    private static List<string> BuildUncoveredNamedEvents(FsmStateInfo state, FsmEditSet? editSet)
    {
        List<string>? uncovered = null;
        foreach (string eventName in state.NamedEvents)
        {
            if (StateHasTransitionFor(state, editSet, eventName))
            {
                continue;
            }

            uncovered ??= new List<string>();
            uncovered.Add(eventName);
        }

        return uncovered ?? NoUncoveredEvents;
    }

    // The state's own transition list plus any transition created on it this session (see
    // FsmEditManager.AddStateTransition), which has no DTO row of its own: state.Transitions is frozen from
    // scene-load time and these didn't exist then - the same reason the added global events are folded in
    // separately further down RebuildNodeLayoutCache. Folded into one list rather than drawn by a second
    // loop so an added transition goes through the identical row/curve/reconciliation path an original one
    // does, and so a later retarget or disable of it renders exactly the same way.
    //
    // Transitions disabled this session are folded in the same way and for a related reason: disabling one
    // takes it off the live FSM outright (see FsmEditManager.ApplyTransitionRetarget), so as soon as
    // anything re-collects this FSM - adding or deleting a state drops the collected DTOs, see
    // ResolveFsmInfo - the row would otherwise vanish, taking with it the only thing a right-click can be
    // aimed at to put the transition back. Its original destination comes from the pristine snapshot the
    // disable captured, so the restored row shows the same arrow it had before.
    private List<FsmTransitionInfo> BuildRowTransitions(FsmStateInfo state, FsmEditSet? editSet, string fsmKey)
    {
        if (editSet == null || (editSet.StateTransitionAdditions.Count == 0 && editSet.TransitionRetargets.Count == 0))
        {
            return state.Transitions;
        }

        List<FsmTransitionInfo>? combined = null;
        foreach (StateTransitionAddition addition in editSet.StateTransitionAdditions)
        {
            if (addition.StateName != state.Name || state.Transitions.Exists(t => t.EventName == addition.EventName))
            {
                continue;
            }

            combined ??= new List<FsmTransitionInfo>(state.Transitions);
            combined.Add(new FsmTransitionInfo { EventName = addition.EventName, ToState = addition.ToState });
        }

        foreach (TransitionRetarget retarget in editSet.TransitionRetargets)
        {
            if (retarget.StateName != state.Name || retarget.NewToState != TransitionRetarget.DisabledMarker)
            {
                continue;
            }

            // Checked against whichever list is standing in for the state's rows so far, so a disabled
            // transition FsmMaster itself added (already folded in above) isn't listed a second time.
            List<FsmTransitionInfo> soFar = combined ?? state.Transitions;
            if (soFar.Exists(t => t.EventName == retarget.EventName))
            {
                continue;
            }

            string? originalToState = _editManager.GetDisabledTransitionOriginalToState(fsmKey, state.Name, retarget.EventName);
            if (originalToState == null)
            {
                continue;
            }

            combined ??= new List<FsmTransitionInfo>(state.Transitions);
            combined.Add(new FsmTransitionInfo { EventName = retarget.EventName, ToState = originalToState });
        }

        return combined ?? state.Transitions;
    }

    private static int CountUncoveredNamedEvents(FsmStateInfo state, FsmEditSet? editSet)
    {
        int count = 0;
        foreach (string eventName in state.NamedEvents)
        {
            if (!StateHasTransitionFor(state, editSet, eventName))
            {
                count++;
            }
        }

        return count;
    }

    // Center of the hollow marker on a row with no target, at its trailing (right) edge - the row's own
    // exit side for the default PickExitDirection choice, so a targetless row's marker sits where a
    // targeted row's line leaves from.
    private Vector2 UncoveredEventMarkerCenter(Rect rowRect) =>
        new(rowRect.xMax - UncoveredEventMarkerInset * _zoom, rowRect.center.y);

    // How much of a row's width the marker occupies, so a label centered in the rest of the row can't run
    // underneath it - see the label pass, which centers in a rect narrowed by this.
    private float UncoveredEventMarkerReserve() => (UncoveredEventMarkerInset * 2f) * _zoom;

    private static bool StateHasTransitionFor(FsmStateInfo state, FsmEditSet? editSet, string eventName)
    {
        // A transition created for this event by the drag-from-an-event-row gesture covers it exactly like
        // an original one, so the row it draws (folded in by BuildAddedTransitions) replaces the marker row
        // rather than appearing beside it.
        if (editSet != null && editSet.StateTransitionAdditions.Exists(a => a.StateName == state.Name && a.EventName == eventName))
        {
            return true;
        }

        // A disabled transition still covers its event: it is gone from the live FSM but BuildRowTransitions
        // keeps drawing its greyed-out row, so a marker row beside that one would be a duplicate.
        if (editSet != null && editSet.TransitionRetargets.Exists(t =>
                t.StateName == state.Name && t.EventName == eventName && t.NewToState == TransitionRetarget.DisabledMarker))
        {
            return true;
        }

        foreach (FsmTransitionInfo transition in state.Transitions)
        {
            if (transition.EventName == eventName)
            {
                return true;
            }

            TransitionRetarget? liveEdit = editSet?.TransitionRetargets.Find(t =>
                t.StateName == state.Name && t.EventName == transition.EventName);
            if (liveEdit != null && liveEdit.NewStateName == state.Name && FsmEditManager.EffectiveNewEventName(liveEdit) == eventName)
            {
                return true;
            }
        }

        return false;
    }

    private Vector2 WorldToScreen(Vector2 worldPoint, Rect canvasRect)
    {
        Vector2 canvasCenter = canvasRect.position + canvasRect.size / 2f;
        return (worldPoint - _panWorldCenter) * _zoom + canvasCenter;
    }

    // WorldToScreen's inverse - only needed where a screen point has to become a position stored on the
    // FSM itself (creating a state at the cursor), not for hit-testing, which compares against the screen
    // rects the layout cache already holds.
    private Vector2 ScreenToWorld(Vector2 screenPoint, Rect canvasRect)
    {
        Vector2 canvasCenter = canvasRect.position + canvasRect.size / 2f;
        return (screenPoint - canvasCenter) / _zoom + _panWorldCenter;
    }

    private Rect WorldToScreen(Rect worldRect, Rect canvasRect)
    {
        Vector2 topLeft = WorldToScreen(worldRect.position, canvasRect);
        return new Rect(topLeft.x, topLeft.y, worldRect.width * _zoom, worldRect.height * _zoom);
    }

    // tab owns the pan/zoom/selection this pass draws with - read from it up front and, if interactive,
    // written back at the end (mirrors the sync in/out OnGUI used to do directly against activeTab
    // before pinned-but-inactive tabs needed their own, separate, read-only pass through this same
    // method). _currentCache is repointed at this FsmKey's own GraphLayoutCache for the duration of the
    // call, so every helper below (RebuildNodeLayoutCache, DrawCachedGraph, hit-testing, dragging)
    // keeps reading/writing through it exactly as it used to read/write the old singleton fields.
    private void DrawGraph(FsmInfo fsm, FsmTabState tab, Rect canvasRect, bool interactive, bool dim)
    {
        _currentCache = GetOrCreateLayoutCache(tab.FsmKey);
        _panWorldCenter = tab.PanWorldCenter;
        _zoom = tab.Zoom;
        _selectedStateName = tab.SelectedStateName;
        // Held by reference, not copied, for the same reason _visitedSearchMatches below is: the group is
        // mutated in place by the click/marquee handlers and there's no scalar write-back for it.
        _selectedStateNames = tab.SelectedStateNames;

        _highlightedEventName = tab.HighlightedEventName;
        _noResultEventName = tab.NoResultEventName;
        _noResultBlinkStartTime = tab.NoResultBlinkStartTime;
        // Held by reference, not copied: HandleNodeLeftClick adds to it directly, and there's no
        // write-back step for it the way there is for the scalar tab fields above.
        _visitedSearchMatches = tab.VisitedSearchMatches;

        _searchMatchStateNames.Clear();
        if (_highlightedEventName != null)
        {
            foreach (FsmStateInfo state in fsm.States)
            {
                // A match the player has already opened stays retired for the rest of this search - see
                // FsmTabState.VisitedSearchMatches. Rebuilt from the FSM's own actions every frame, so
                // "already looked at" has to be remembered somewhere outside this list or it comes back
                // the moment the selection moves on.
                if (!_visitedSearchMatches.Contains(state.Name)
                    && FindActionIndexForEvent(fsm, state, _highlightedEventName) != null)
                {
                    _searchMatchStateNames.Add(state.Name);
                }
            }
        }

        _activeStateTracker.EnsureTracked(tab.FsmKey, fsm.Fsm);

        // No background of its own here - GUIStyle.none - the full-screen dark vignette (when it's
        // shown at all) is drawn once in OnGUI, before this method runs, keyed off the FSM picker
        // popup's own visibility rather than the graph's. This group's only job is establishing the
        // local GUIClip coordinate space canvasRect (see WorldToScreen and the GL-drawing calls below,
        // which take canvasScreenOffset separately since raw GL bypasses GUIClip).
        GUI.BeginGroup(canvasRect, GUIStyle.none);
        var localCanvasRect = new Rect(0f, 0f, canvasRect.width, canvasRect.height);

        // Split from the pan check on purpose: panning (dragging the graph) changes every node/curve's
        // absolute screen position but nothing about their shape or count, while any of these other
        // four changing means the underlying data itself might be different and genuinely needs a
        // full re-walk. A large FSM's full rebuild - one NodeLayout plus one Vector2[] curve array per
        // transition, for every state - was the confirmed source of a GC stutter that kept recurring
        // specifically while continuously dragging a large open graph, since the old single cacheStale
        // check rebuilt everything from scratch on every single frame of that drag.
        bool structuralCacheStale = _currentCache.NodeLayoutCache == null
            || !ReferenceEquals(_currentCache.LayoutCacheComponent, fsm.Component)
            || !ReferenceEquals(_currentCache.LayoutCacheInfo, fsm)
            || !Mathf.Approximately(_currentCache.LayoutCacheZoom, _zoom)
            || _currentCache.LayoutCacheCanvasRect != localCanvasRect
            || _currentCache.LayoutCacheEditGeneration != _editManager.EditGeneration;

        bool panOnlyStale = !structuralCacheStale && _currentCache.LayoutCachePanCenter != _panWorldCenter;

        if (structuralCacheStale)
        {
            bool diagLayout = _performance.DiagnosticsEnabled.Value;
            long layoutStart = diagLayout ? _profiler.Now() : 0L;
            long layoutStartBytes = diagLayout ? GraphProfiler.AllocatedBytes() : 0L;
            RebuildNodeLayoutCache(fsm, localCanvasRect);
            if (diagLayout)
            {
                _profiler.Record(GraphProfiler.Phase.LayoutRebuild, layoutStart, layoutStartBytes);
            }

            _currentCache.NodeLayoutVersion++;
            _currentCache.LayoutCacheComponent = fsm.Component;
            _currentCache.LayoutCacheInfo = fsm;
            _currentCache.LayoutCachePanCenter = _panWorldCenter;
            _currentCache.LayoutCacheZoom = _zoom;
            _currentCache.LayoutCacheCanvasRect = localCanvasRect;
            _currentCache.LayoutCacheEditGeneration = _editManager.EditGeneration;
        }
        else if (panOnlyStale)
        {
            // Shifts every already-cached screen-space rect/curve-point array by the pan delta in
            // place (mutating existing arrays' contents, not reallocating them) instead of re-walking
            // every state/transition from scratch for a change that never altered their shape.
            Vector2 screenDelta = (_currentCache.LayoutCachePanCenter - _panWorldCenter) * _zoom;
            TranslateNodeLayoutCache(screenDelta);
            _currentCache.NodeLayoutVersion++;
            _currentCache.LayoutCachePanCenter = _panWorldCenter;
        }

        // canvasRect.position is passed through separately from localCanvasRect: node/label rects are
        // drawn via GUI calls local to this GUI.BeginGroup, so Unity's GUIClip stack silently adds
        // canvasRect's screen offset for them, but raw GL calls bypass GUIClip entirely - DrawLineBufferGL
        // needs the real screen-space offset to line its geometry up with those GUI-drawn nodes.
        DrawCachedGraph(fsm, tab.FsmKey, canvasRect, interactive, dim);

        // A pinned-but-inactive tab's graph is a frozen ghost - it never pans/zooms/drags/selects on
        // its own, and only the active tab's own gestures should ever mutate _draggingTransition/
        // _isPanning (both single, shared instance fields - see their own declarations - since only one
        // graph can ever be interactive at a time).
        if (interactive)
        {
            HandlePanAndZoom(canvasRect);
            HandleTransitionDrag(fsm);
            HandleNodeDrag(fsm);
            HandleMarqueeSelect();
        }

        GUI.EndGroup();

        if (interactive)
        {
            tab.PanWorldCenter = _panWorldCenter;
            tab.Zoom = _zoom;
            tab.SelectedStateName = _selectedStateName;

            // Written back the same way, so HandleNodeLeftClick can retire the empty-search pulse by
            // clearing the working copy - selecting a state is the player moving on from that result,
            // and the pulse would otherwise keep competing with the selection outline they just placed.
            tab.NoResultEventName = _noResultEventName;

            // One-shot "scroll the Actions panel to this action" request from a transition click on
            // THIS tab's own fsm (see HandleTransitionLeftClick) - cleared immediately after handoff,
            // unlike SelectedStateName, since FsmMasterPlugin.Update consumes it once per request rather
            // than treating it as persisted selection. A cross-tab (global transition) match instead
            // writes directly onto the OTHER tab's own PendingScrollActionIndex, bypassing this field
            // entirely - see HandleTransitionLeftClick's global-search branch.
            if (_pendingScrollActionIndex.HasValue)
            {
                tab.PendingScrollActionIndex = _pendingScrollActionIndex;
                tab.PendingScrollActionIsSearchMatch = _pendingScrollActionIsSearchMatch;
                _pendingScrollActionIndex = null;
                _pendingScrollActionIsSearchMatch = false;
            }
        }
    }

    // Walks every state/transition on this FSM and builds the screen-space node/curve geometry the
    // rest of this class draws and hit-tests against, applying live edit-set overrides (disabled
    // states/transitions, retargets) along the way. Result is written into _currentCache.
    private void RebuildNodeLayoutCache(FsmInfo fsm, Rect canvasRect)
    {
        // Active edit set drives disabled-state/transition styling below - null for an FSM with no edits
        // this session, in which case every IsDisabled/disabledByState/disabledDirectly check below is
        // simply false.
        string fsmKey = fsm.FsmKey;
        FsmEditSet? editSet = _editManager.GetActiveEditSet(fsmKey);

        var nodeScreenRects = new Dictionary<string, Rect>();

        // Built here, in the sizing pass, because a node's height depends on how many of these rows it
        // gets - and reused unchanged by the row-building pass below, so the dedup against the state's
        // transitions runs once per state per rebuild rather than twice.
        var uncoveredByState = new Dictionary<string, List<string>>();
        var rowTransitionsByState = new Dictionary<string, List<FsmTransitionInfo>>();
        foreach (FsmStateInfo state in fsm.States)
        {
            List<string> uncovered = BuildUncoveredNamedEvents(state, editSet);
            uncoveredByState[state.Name] = uncovered;

            List<FsmTransitionInfo> rowTransitions = BuildRowTransitions(state, editSet, fsmKey);
            rowTransitionsByState[state.Name] = rowTransitions;

            Rect worldRect = state.State.Position;
            worldRect.width = Mathf.Max(worldRect.width, MinNodeWidth);
            worldRect.height = ComputeNodeWorldHeight(rowTransitions.Count + uncovered.Count);
            nodeScreenRects[state.Name] = WorldToScreen(worldRect, canvasRect);
        }

        var layoutCache = new Dictionary<string, NodeLayout>();
        foreach (FsmStateInfo state in fsm.States)
        {
            Rect screenRect = nodeScreenRects[state.Name];
            int colorIndex = Mathf.Clamp(state.State.ColorIndex, 0, _colors.StateColors.Length - 1);
            var titleRect = new Rect(screenRect.x, screenRect.y, screenRect.width, TitleBarHeight * _zoom);

            bool isDisabled = editSet != null && editSet.DisabledStates.Contains(state.Name);

            // The one transition FsmEditManager.DisableState leaves reachable (the exit event its own
            // injected SendExitEventAction fires) - every other row for a disabled state greys out below,
            // this one alone keeps its normal color since it's the one still actually reachable. Only
            // meaningful (and only computed) for a disabled state; FindExitEvent is safe/idempotent to
            // re-run against an already-neutered state (see its own comment).
            FsmEvent? survivingExitEvent = isDisabled ? FsmEditManager.FindExitEvent(state.State) : null;

            var node = new NodeLayout
            {
                Name = state.Name,
                ScreenRect = screenRect,
                TitleRect = titleRect,
                // ColorIndex 0 is PlayMaker's "no color set" default - baked to black here (rather
                // than its literal grey StateColors entry). This is the title band's DEFAULT
                // background - see ActiveTitleBackgroundColor for what it switches to on activation.
                FillColor = colorIndex == 0 ? Color.black : _colors.StateColors[colorIndex].Value,
                ColorIndex = colorIndex,
                IsDisabled = isDisabled,
            };

            float rowHeight = TransitionRowHeight * _zoom;

            // Node height is now sized to exactly fit the title band plus every transition row
            // (see ComputeNodeWorldHeight), so every row always has room - no overflow/collapse
            // fallback is needed here anymore.
            List<FsmTransitionInfo> rowTransitions = rowTransitionsByState[state.Name];
            for (int i = 0; i < rowTransitions.Count; i++)
            {
                FsmTransitionInfo transition = rowTransitions[i];
                var rowRect = new Rect(screenRect.x, titleRect.yMax + i * rowHeight, screenRect.width, rowHeight);

                // This row's DTO (EventName/ToState) is frozen from scene-load time - FsmDataCollector
                // is never re-run mid-scene, so a live retarget/rename (drag-to-rebind, or a saved edit
                // reapplied on scene load before this snapshot was taken) would otherwise never show up
                // here until the next scene reload. Reconcile against the active edit set instead of
                // trusting the DTO blindly, so the arrow reflects where the transition CURRENTLY points.
                // A relocation to a DIFFERENT owning state isn't reconciled here (only a same-state
                // retarget/rename is) - that rarer cross-state case still renders at its old location
                // until the next scene reload; a directly-disabled transition (DisabledMarker) is
                // deliberately left alone here too, since it must keep showing its original destination
                // as a grey row (see disabledDirectly below), not whatever a partial edit might imply.
                TransitionRetarget? liveEdit = editSet?.TransitionRetargets.Find(t =>
                    t.StateName == state.Name && t.EventName == transition.EventName);
                bool disabledDirectly = liveEdit != null && liveEdit.NewToState == TransitionRetarget.DisabledMarker;

                string effectiveToState = transition.ToState;
                string effectiveEventName = transition.EventName;
                if (liveEdit != null && !disabledDirectly && liveEdit.NewStateName == state.Name)
                {
                    effectiveToState = liveEdit.NewToState;
                    effectiveEventName = FsmEditManager.EffectiveNewEventName(liveEdit);
                }

                Vector2 sourceAnchor = rowRect.center;
                Vector2 targetAnchor = rowRect.center;
                Vector2 exitDirection = new(1f, 0f);
                Vector2 entryDirection = new(-1f, 0f);

                bool hasTarget = nodeScreenRects.TryGetValue(effectiveToState, out Rect targetRect);
                if (hasTarget)
                {
                    // Exit side is still whichever of the source row's left/right edges faces the
                    // target - see PickExitDirection.
                    exitDirection = PickExitDirection(screenRect, targetRect);
                    sourceAnchor = new Vector2(exitDirection.x > 0f ? rowRect.xMax : rowRect.x, rowRect.center.y);

                    // Every incoming transition enters through one of the two sides of the target's
                    // title band ("the state name"), never the top - whichever side faces the source,
                    // via the same left/right heuristic as the exit side (PickExitDirection), just
                    // evaluated against the title band instead of the whole node. Multiple incoming
                    // lines landing on the same side overlap at that side's single fixed point rather
                    // than being spread out to avoid it.
                    var targetTitleRect = new Rect(targetRect.x, targetRect.y, targetRect.width, TitleBarHeight * _zoom);
                    entryDirection = PickExitDirection(targetTitleRect, screenRect);
                    targetAnchor = entryDirection.x > 0f
                        ? new Vector2(targetTitleRect.xMax, targetTitleRect.center.y)
                        : new Vector2(targetTitleRect.x, targetTitleRect.center.y);
                }

                Vector2[] curvePoints = SampleBezierCurve(sourceAnchor, targetAnchor, exitDirection, entryDirection, _zoom);

                // Every row of a disabled state greys out except the one transition FindExitEvent picked
                // as still reachable (see survivingExitEvent above); independently, a row can also be
                // directly disabled via right-click regardless of whole-state disabling (disabledDirectly
                // computed above, alongside the effective-destination reconciliation).
                bool disabledByState = isDisabled && (survivingExitEvent == null || effectiveEventName != survivingExitEvent.Name);

                node.Rows.Add(new TransitionRow(effectiveToState, effectiveEventName, rowRect, curvePoints, ComputeCurveBounds(curvePoints), disabledByState || disabledDirectly, hasTarget));
            }

            // Events the state's actions name with no transition here to catch them (see
            // BuildUncoveredNamedEvents), appended after the real transition rows in the order the actions
            // name them. Nothing leaves the box for one of these: there is no destination to draw an arrow
            // to, so instead of a curve the row carries the degenerate one-point "curve" its own marker sits
            // at (GatherNodeChrome rings it, the line pass skips it), which is also what the endpoint
            // hit-testing anchors against. A whole-state disable greys these out with every other row - the
            // actions naming them are exactly what it disabled.
            List<string> uncovered = uncoveredByState[state.Name];
            for (int i = 0; i < uncovered.Count; i++)
            {
                int rowIndex = rowTransitions.Count + i;
                var rowRect = new Rect(screenRect.x, titleRect.yMax + rowIndex * rowHeight, screenRect.width, rowHeight);
                Vector2 marker = UncoveredEventMarkerCenter(rowRect);
                var markerPoints = new[] { marker, marker };
                node.Rows.Add(new TransitionRow("", uncovered[i], rowRect, markerPoints, ComputeCurveBounds(markerPoints), isDisabled, hasTarget: false));
            }

            layoutCache[state.Name] = node;
        }

        // Global transitions - synthetic pseudo-nodes stacked above their target, not plain edges,
        // grouped with a plain loop rather than LINQ GroupBy.
        var globalByTarget = new Dictionary<string, List<FsmTransitionInfo>>();
        foreach (FsmTransitionInfo transition in fsm.GlobalTransitions)
        {
            if (!globalByTarget.TryGetValue(transition.ToState, out List<FsmTransitionInfo>? list))
            {
                list = new List<FsmTransitionInfo>();
                globalByTarget[transition.ToState] = list;
            }

            list.Add(transition);
        }

        // Global events added this session have no DTO row of their own - fsm.GlobalTransitions is frozen
        // from scene-load time (see the per-state reconciliation above) and these transitions didn't exist
        // then - so they're folded in from the active edit set instead, at whatever destination they
        // currently point at: their own recorded ToState, or a later drag-retarget of it. A disable
        // (DisabledMarker) deliberately isn't followed here, matching the state rows above: the pseudo-node
        // keeps showing its destination and greys out instead of vanishing.
        if (editSet != null)
        {
            foreach (GlobalEventAddition addition in editSet.GlobalEventAdditions)
            {
                if (fsm.GlobalTransitions.Exists(t => t.EventName == addition.EventName))
                {
                    continue;
                }

                TransitionRetarget? liveEdit = editSet.TransitionRetargets.Find(t =>
                    t.StateName == "" && t.EventName == addition.EventName);
                string toState = liveEdit != null && liveEdit.NewToState != TransitionRetarget.DisabledMarker && liveEdit.NewStateName == ""
                    ? liveEdit.NewToState
                    : addition.ToState;

                if (!globalByTarget.TryGetValue(toState, out List<FsmTransitionInfo>? addedList))
                {
                    addedList = new List<FsmTransitionInfo>();
                    globalByTarget[toState] = addedList;
                }

                addedList.Add(new FsmTransitionInfo { EventName = addition.EventName, ToState = toState });
            }

            // Same restoration the per-state rows get above (see BuildRowTransitions): a disabled global
            // transition is gone from the live FSM, so once anything re-collects this FSM its pseudo-node
            // would disappear instead of greying out, and there would be nothing left to right-click to put
            // it back. Additions are skipped here because the loop above has already folded them in.
            foreach (TransitionRetarget retarget in editSet.TransitionRetargets)
            {
                if (retarget.StateName != "" || retarget.NewToState != TransitionRetarget.DisabledMarker
                    || fsm.GlobalTransitions.Exists(t => t.EventName == retarget.EventName)
                    || editSet.GlobalEventAdditions.Exists(a => a.EventName == retarget.EventName))
                {
                    continue;
                }

                string? originalToState = _editManager.GetDisabledTransitionOriginalToState(fsmKey, "", retarget.EventName);
                if (originalToState == null)
                {
                    continue;
                }

                if (!globalByTarget.TryGetValue(originalToState, out List<FsmTransitionInfo>? disabledList))
                {
                    disabledList = new List<FsmTransitionInfo>();
                    globalByTarget[originalToState] = disabledList;
                }

                disabledList.Add(new FsmTransitionInfo { EventName = retarget.EventName, ToState = originalToState });
            }
        }

        // Height/gap/offset are world-space-ish constants that must be scaled by _zoom just like
        // TitleBarHeight/TransitionRowHeight are at their point of use - targetRect is already a
        // zoom-scaled screen position, so leaving these as raw fixed pixel values made the pseudo
        // node grow relatively larger than the (zoom-scaled) state boxes when zoomed out, and
        // relatively smaller than them when zoomed in.
        float pseudoHeight = GlobalPseudoNodeHeight * _zoom;
        float pseudoGap = GlobalPseudoNodeGap * _zoom;
        float pseudoOffset = GlobalPseudoNodeOffset * _zoom;

        var globalPseudoNodes = new List<GlobalPseudoNodeLayout>();
        foreach (KeyValuePair<string, List<FsmTransitionInfo>> group in globalByTarget)
        {
            if (!nodeScreenRects.TryGetValue(group.Key, out Rect targetRect))
            {
                continue;
            }

            for (int i = 0; i < group.Value.Count; i++)
            {
                string eventName = group.Value[i].EventName;
                float y = targetRect.y - pseudoOffset - i * (pseudoHeight + pseudoGap);
                var pseudoRect = new Rect(targetRect.x, y, targetRect.width, pseudoHeight);

                // Global transitions aren't owned by any state, so whole-state disabling never greys
                // one out - only a direct right-click disable on this specific global transition does.
                bool isDisabled = editSet != null && editSet.TransitionRetargets.Exists(t =>
                    t.StateName == "" && t.EventName == eventName && t.NewToState == TransitionRetarget.DisabledMarker);

                globalPseudoNodes.Add(new GlobalPseudoNodeLayout(
                    eventName,
                    pseudoRect,
                    new Vector2(pseudoRect.center.x, pseudoRect.yMax),
                    new Vector2(targetRect.center.x, targetRect.y),
                    isDisabled));
            }
        }

        _currentCache.NodeLayoutCache = layoutCache;
        _currentCache.GlobalPseudoNodeCache = globalPseudoNodes;
    }

    // Cheap alternative to a full RebuildNodeLayoutCache for a pure pan (see DrawGraph's
    // structuralCacheStale/panOnlyStale split) - shifts every already-cached node rect and curve point
    // by `screenDelta` in place, reusing every existing Vector2[]/NodeLayout/list instead of
    // reallocating any of them, since a plain pan changes nothing about a node/curve's shape or count.
    private void TranslateNodeLayoutCache(Vector2 screenDelta)
    {
        if (_currentCache.NodeLayoutCache != null)
        {
            foreach (NodeLayout node in _currentCache.NodeLayoutCache.Values)
            {
                node.ScreenRect = Translate(node.ScreenRect, screenDelta);
                node.TitleRect = Translate(node.TitleRect, screenDelta);

                for (int i = 0; i < node.Rows.Count; i++)
                {
                    node.Rows[i] = node.Rows[i].Translated(screenDelta);
                }
            }
        }

        if (_currentCache.GlobalPseudoNodeCache != null)
        {
            for (int i = 0; i < _currentCache.GlobalPseudoNodeCache.Count; i++)
            {
                _currentCache.GlobalPseudoNodeCache[i] = _currentCache.GlobalPseudoNodeCache[i].Translated(screenDelta);
            }
        }
    }

    private static Rect Translate(Rect rect, Vector2 delta) => new(rect.x + delta.x, rect.y + delta.y, rect.width, rect.height);

    // Picks which side (left or right - never top/bottom) of `fromRect` a transition exits through
    // on its way to `toRect`. Deliberately NOT a raw comparison of the two centers' x: for nodes
    // stacked in a rough vertical column, the target's center can fall a few pixels to either side
    // of the source's center almost incidentally (an FSM author dragging boxes into a column by eye,
    // never intending any horizontal offset), and a raw sign comparison flips inconsistently between
    // otherwise-similar transitions, producing a messy, crossing/braided look. Instead: only prefer
    // right/left when the target's center genuinely sits outside the source's own horizontal extent
    // (a real side-by-side layout); when the target's center falls within the source's own width
    // (the common vertically-stacked case), fall back to a single stable default side so every such
    // transition routes the same way instead of flip-flopping.
    private static Vector2 PickExitDirection(Rect fromRect, Rect toRect)
    {
        if (toRect.center.x > fromRect.xMax)
        {
            return new Vector2(1f, 0f);
        }

        if (toRect.center.x < fromRect.x)
        {
            return new Vector2(-1f, 0f);
        }

        return new Vector2(1f, 0f);
    }

    // Samples a cubic Bezier once at layout-cache-build time (not per-frame) so DrawBezierArrow can
    // just walk a cached polyline every OnGUI call. The curve exits a node from whichever side faces
    // the target via a control point offset from the anchor, and enters the target's title band
    // through whichever of its two sides faces the source (see the call site in
    // RebuildNodeLayoutCache) - control2 extends further in that same direction (away from the
    // target) so the curve swoops in from whichever side it's actually attached to.
    //
    // The control-point offsets are scaled by zoom, not fixed screen pixels: source/target anchors
    // are already zoom-scaled screen positions, so a fixed-pixel offset would shrink relative to the
    // anchor spacing as you zoom in (curve flattens out) and grow relative to it as you zoom out
    // (curve over-bends) - scaling keeps the curve's apparent shape constant across zoom levels.
    //
    // Segment count is likewise derived from the curve's actual on-screen size (via its control
    // polygon length, a standard cheap over-estimate of a Bezier's arc length) rather than a fixed
    // count - a fixed count means each segment's screen length (and the thick rotated-rectangle
    // joints between them) grows right along with zoom, so a curve that looked smooth zoomed out
    // turns visibly faceted zoomed in. Keeping segment length roughly constant on screen keeps the
    // curve looking equally smooth at any zoom, and uses fewer segments (cheaper) for small/distant
    // curves instead of spending a flat, often-excessive count on every edge.
    private static Vector2[] SampleBezierCurve(Vector2 source, Vector2 target, Vector2 exitDirection, Vector2 entryDirection, float zoom)
    {
        Vector2 control1 = source + exitDirection * (BezierControlOffset * zoom);
        Vector2 control2 = target + entryDirection * (BezierControlOffset * zoom);

        float controlPolygonLength = Vector2.Distance(source, control1) + Vector2.Distance(control1, control2) + Vector2.Distance(control2, target);
        int segmentCount = Mathf.Clamp(Mathf.RoundToInt(controlPolygonLength / BezierTargetSegmentLength), MinBezierSegments, MaxBezierSegments);

        var points = new Vector2[segmentCount + 1];
        for (int i = 0; i <= segmentCount; i++)
        {
            float t = (float)i / segmentCount;
            points[i] = CubicBezierPoint(source, control1, control2, target, t);
        }

        return points;
    }

    private static Vector2 CubicBezierPoint(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, float t)
    {
        float u = 1f - t;
        return (u * u * u) * p0 + (3f * u * u * t) * p1 + (3f * u * t * t) * p2 + (t * t * t) * p3;
    }

    // Axis-aligned bounding box of a sampled curve, computed once at layout-cache-build time so the
    // per-Repaint viewport cull below (see DrawCachedGraph) is a single cheap Rect.Overlaps call
    // instead of re-walking every curve's points every frame.
    private static Rect ComputeCurveBounds(Vector2[] points)
    {
        float minX = points[0].x, maxX = points[0].x, minY = points[0].y, maxY = points[0].y;
        for (int i = 1; i < points.Length; i++)
        {
            minX = Mathf.Min(minX, points[i].x);
            maxX = Mathf.Max(maxX, points[i].x);
            minY = Mathf.Min(minY, points[i].y);
            maxY = Mathf.Max(maxY, points[i].y);
        }

        return new Rect(minX, minY, maxX - minX, maxY - minY);
    }

    // Snapshots this Repaint's total span and the geometry it drew into the profiler - called from both
    // DrawCachedGraph exit paths (labels drawn, and labels skipped when zoomed out) so a skipped-label
    // frame still shows up in the summary rather than silently dropping out of the window's averages.
    // Only ever called while diagnostics are enabled (see the diag guards at each call site).
    private void ReportProfilerFrame(long frameStart, long frameStartBytes, bool chromeCacheValid, bool labelsSkipped)
    {
        long repaintTicks = _profiler.Now() - frameStart;

        // Whole-Repaint allocation, against which the per-phase figures are compared: if the phases sum
        // to noticeably less than this, the difference is being allocated in the Repaint path outside
        // any instrumented phase, which is itself the useful finding.
        long repaintBytes = GraphProfiler.AllocatedBytes() - frameStartBytes;

        int nodes = 0;
        int rows = 0;
        if (_currentCache.NodeLayoutCache != null)
        {
            nodes = _currentCache.NodeLayoutCache.Count;
            foreach (NodeLayout node in _currentCache.NodeLayoutCache.Values)
            {
                rows += node.Rows.Count;
            }
        }

        _profiler.FrameComplete(
            repaintTicks,
            repaintBytes,
            nodes,
            rows,
            _currentCache.LineDrawBuffer.Count,
            _currentCache.ChromeVertexBuffer.Count,
            chromeCacheValid,
            labelsSkipped);
    }

    // Renders one FSM's graph from its already-built layout cache: gathers line/chrome geometry into
    // GL batches, draws state/event labels, then (when interactive) hit-tests this frame's mouse-down
    // against transition action zones and node rects to drive click/drag handling.
    private void DrawCachedGraph(FsmInfo fsm, string fsmKey, Rect canvasRect, bool interactive, bool dim)
    {
        if (_currentCache.NodeLayoutCache == null)
        {
            return;
        }

        // The graph's GUI.BeginGroup is the full screen at the origin, so its local coordinates are
        // screen coordinates and this offset is zero today - it's threaded through anyway because the
        // raw GL paths bypass GUIClip entirely and would silently drift the moment that stops holding.
        Vector2 canvasScreenOffset = canvasRect.position;

        // Read live, not cached - the active state changes every frame as the FSM runs, independent of
        // the layout cache (which only tracks pan/zoom/selection/canvas-size).
        string? activeStateName = fsm.Fsm.ActiveStateName;

        // Unity dispatches OnGUI once per Layout pass plus once per queued input event (MouseMove,
        // ScrollWheel, etc.), in addition to Repaint - only Repaint actually puts pixels on screen,
        // so issuing the full set of DrawTexture/Label calls on every other event type was pure
        // waste and the dominant cost behind a reported 500->30fps drop while the overlay was open.
        // Click-through detection further below still needs to run on MouseDown regardless.
        if (Event.current.type == EventType.Repaint)
        {
            // Off-screen nodes/edges are skipped entirely rather than drawn-then-clipped by GUIClip -
            // a boss or late-game enemy FSM can easily have 100+ states, and once zoomed/panned in on
            // a small region most of them sit outside the canvas. GUIClip still eats the CPU cost of
            // every GUI.Label/DrawTexture call issued even if nothing ends up visible, so skipping the
            // call outright (rather than relying on clipping) is the actual saving. Bounds checks are
            // all against precomputed rects (ScreenRect/CurveBounds/Rect), so this adds no per-frame
            // math beyond a Rect.Overlaps call per node/edge.
            //
            // Culled against the whole canvas, not against the HUD-free region: a shape straddling a
            // panel's edge has to stay in the buffers so the part of it outside the panel still draws,
            // and the clipping itself happens per region at flush time (see _graphClipRegions). Keeping
            // the panels out of this key also means dragging one no longer invalidates the chrome and
            // line caches, which the old panel-derived cull rect did on every frame of the drag.
            Rect visibleRect = canvasRect;

            // Per-phase timing for the diagnostics summary (see GraphProfiler) - every read/Record below
            // is gated on this flag, so with diagnostics off the Repaint path is untouched. frameStart
            // spans the whole Repaint branch; each phase brackets its own section within it.
            bool diag = _performance.DiagnosticsEnabled.Value;
            long frameStart = diag ? _profiler.Now() : 0L;
            long frameStartBytes = diag ? GraphProfiler.AllocatedBytes() : 0L;

            _currentCache.LineDrawBuffer.Clear();

            // See the _chromeCache* fields' declaration comment - true when every input the chrome
            // gathering pass below (both loops) reads is identical to the Repaint that last filled
            // _currentCache.ChromeVertexBuffer, letting that whole pass be skipped and the previous frame's buffer
            // reused untouched instead of re-tessellating every rounded rect on the graph again for an
            // output that would come out pixel-identical anyway.
            // Deliberately independent of the active/fading/selected state now - those drive only the
            // per-frame dynamic highlight overlay (see the dynamic pass below), never this cached base
            // chrome, so a boss changing states many times a second no longer re-tessellates and
            // re-uploads the whole graph's geometry every frame. Base chrome only rebuilds on an actual
            // layout/pan/zoom/edit change (NodeLayoutVersion), a viewport change, a box-style switch, or
            // a live color retune (ConfigGeneration).
            bool chromeCacheValid = _currentCache.ChromeCacheLayoutVersion == _currentCache.NodeLayoutVersion
                && _currentCache.ChromeCacheVisibleRect == visibleRect
                && _currentCache.ChromeCacheBoxStyle == _performance.BoxStyle.Value
                && _currentCache.ChromeCacheConfigGeneration == _performance.Generation;

            if (!chromeCacheValid)
            {
                _currentCache.ChromeVertexBuffer.Clear();

                // Marks the buffer contents as changed so FlushChromeBufferGL rebuilds its retained mesh
                // from them this frame; a cache-valid frame leaves this untouched and reuses the mesh.
                _currentCache.ChromeBufferRevision++;
            }

            // Base (non-highlight) chrome - the pseudo-node outlines and every node's default appearance -
            // is gathered into the cached buffer; the dynamic highlight overlay further down retargets the
            // Add*ToChromeBuffer helpers to _dynamicChromeBuffer instead.
            _chromeTarget = _currentCache.ChromeVertexBuffer;

            long lineGatherStart = diag ? _profiler.Now() : 0L;
            long lineGatherStartBytes = diag ? GraphProfiler.AllocatedBytes() : 0L;

            if (_currentCache.GlobalPseudoNodeCache != null)
            {
                foreach (GlobalPseudoNodeLayout pseudo in _currentCache.GlobalPseudoNodeCache)
                {
                    if (!pseudo.Rect.Overlaps(visibleRect))
                    {
                        continue;
                    }

                    // Same rounded-outline chrome as a regular state box, but always plain grey with
                    // a black outline - global transitions aren't owned by any one colorIndex, so
                    // there's no state color to draw the outline in. Single band, so rounding all 4
                    // corners is safe here. Geometry is only collected here - actually drawn in one
                    // GL batch below, alongside every other node's chrome gathered for this frame.
                    // The label itself is deliberately NOT drawn here (see the label pass after both
                    // GL flushes below). Skipped when the chrome cache is still valid - a pseudo-node's
                    // chrome never itself depends on activeStateName/_selectedStateName, but it's gated
                    // on the same flag as the per-state loop below so draw order in the shared vertex
                    // buffer (pseudo chrome always before node chrome) stays identical to a full rebuild.
                    if (!chromeCacheValid)
                    {
                        AddRoundedRectOutlineToChromeBuffer(pseudo.Rect, _colors.GlobalPseudoNodeColor.Value, _colors.GlobalPseudoNodeOutlineColor.Value, NodeBorderThickness * _zoom);
                    }

                    // Arrow geometry is only collected here - actually drawn in one GL batch below,
                    // once every pseudo/edge line for this frame has been gathered.
                    Color pseudoLineColor = pseudo.IsDisabled ? _colors.DisabledTransitionLineColor.Value : _colors.GlobalTransitionColor.Value;
                    _currentCache.LineDrawBuffer.Add((pseudo.ArrowPoints, pseudoLineColor, TransitionLineThickness, ArrowheadLength, 0f));
                }
            }

            // Regular per-state transition lines - geometry collected here (same cull check as
            // before), drawn in the same GL batch as the pseudo-node arrows above. Default color is
            // each state's own TransitionColors entry (see NodeLayout.ColorIndex); lines leaving the
            // active state switch to the fixed ActiveStateColor and draw thicker instead, matching its
            // transition-name text color below.
            foreach (NodeLayout node in _currentCache.NodeLayoutCache.Values)
            {
                // Disabled styling takes precedence over active-state styling - a disabled state can
                // technically still be ActiveStateName for one frame before its injected exit fires.
                bool nodeIsActiveForLines = !node.IsDisabled && activeStateName != null && node.Name == activeStateName;
                Color lineColor = nodeIsActiveForLines ? _colors.ActiveStateColor.Value : _colors.TransitionColors[node.ColorIndex].Value;
                float lineThickness = nodeIsActiveForLines ? ActiveTransitionLineThickness : TransitionLineThickness;

                // A selected state's outgoing transitions get a yellow outline - cheaper than an
                // actual stroked-outline shape, this just re-emits the same curve underneath, thicker
                // and in SelectedStateColor, so it peeks out from behind the normal line and arrowhead
                // drawn on top of it right after (see the append order into _currentCache.LineDrawBuffer below).
                // Thin/Straight ignore each line's own Thickness (GL.LINES has no per-vertex width
                // control - see DrawLineBufferGL), so that outline has nothing to grow into and the
                // underlying re-emitted curve just gets fully overdrawn by the real line on top,
                // invisible. Those styles recolor the line and arrowhead directly instead.
                // Deliberately the primary alone, not every member of a multi-state selection: this
                // outline says "these are the transitions of the state the panel is describing", which is
                // one state by definition, and the cached line mesh is keyed on that one name (see
                // DrawLineBufferGL). Group membership is shown by the node rings instead, which are
                // gathered per frame and so cost nothing to key.
                bool nodeIsSelectedForLines = _selectedStateName != null && node.Name == _selectedStateName;
                bool selectionUsesOutline = nodeIsSelectedForLines && _performance.LineStyle.Value == GraphLineStyle.Thick;
                bool selectionUsesColor = nodeIsSelectedForLines && !selectionUsesOutline;

                foreach (TransitionRow row in node.Rows)
                {
                    // Nothing to draw for a row with no target - its marker is chrome, not a line, and its
                    // CurvePoints are the single degenerate point that marker sits at, which would tessellate
                    // to nothing useful (and has no direction to aim an arrowhead along).
                    if (!row.HasTarget || !row.CurveBounds.Overlaps(visibleRect))
                    {
                        continue;
                    }

                    // A disabled row (either the whole state's cascading effect, minus the one
                    // FindExitEvent-picked survivor, or a directly right-click-disabled single
                    // transition) always greys out regardless of active/theme/selection coloring.
                    Color rowColor = row.IsDisabled ? _colors.DisabledTransitionLineColor.Value
                        : selectionUsesColor ? _colors.SelectedStateColor.Value
                        : lineColor;
                    float rowThickness = row.IsDisabled ? TransitionLineThickness : lineThickness;
                    float rowArrowLength = ArrowheadLength * (rowThickness / TransitionLineThickness);

                    if (selectionUsesOutline)
                    {
                        // Same arrowLength as the real line below - only Thickness and OutlineMargin
                        // grow, both by the same margin on each side/direction, so the outline reads
                        // as a uniform border the entire length of the arrow rather than a wedge that
                        // only shows up near the arrowhead's wide back edge (see the OutlineMargin
                        // field comment on _currentCache.LineDrawBuffer).
                        _currentCache.LineDrawBuffer.Add((row.CurvePoints, _colors.SelectedStateColor.Value, rowThickness + SelectedTransitionOutlineMargin * 2f, rowArrowLength, SelectedTransitionOutlineMargin));
                    }

                    _currentCache.LineDrawBuffer.Add((row.CurvePoints, rowColor, rowThickness, rowArrowLength, 0f));
                }
            }

            // Live rubber-band preview for an in-progress endpoint drag (see HandleTransitionDrag) -
            // drawn from whichever anchor is being dragged to the current mouse position, as a bezier
            // curve (SampleBezierCurve, the same curve every committed transition uses) rather than a
            // straight line, so the preview reads as "a transition being formed" rather than a raw
            // debug line. Fixed green (DragTransitionColor) rather than ActiveStateColor's cyan, since
            // this is a not-yet-committed drag, not an already-active transition. The anchor's exit
            // side is re-picked every frame against the live mouse position (see ResolveDragAnchor),
            // the same way PickExitDirection picks a side for a committed transition - so the curve
            // swaps to the row/title band's other edge as soon as that edge is the closer one, instead
            // of staying stuck on whichever side happened to be closer at the moment the drag started.
            // _draggingTransition is a single shared instance field (only one graph is ever interactive
            // at a time - see DrawGraph), so a pinned-but-inactive pass must not draw this preview: its
            // _currentCache belongs to a different FsmKey than whatever drag is actually in progress on
            // the active tab.
            if (interactive && _draggingTransition is { HasCrossedThreshold: true })
            {
                Vector2 mousePos = Event.current.mousePosition;
                (Vector2 Anchor, Vector2 ExitDirection)? drag = ResolveDragAnchor(mousePos);
                if (drag.HasValue)
                {
                    Vector2[] dragCurvePoints = SampleBezierCurve(drag.Value.Anchor, mousePos, drag.Value.ExitDirection, -drag.Value.ExitDirection, _zoom);
                    _currentCache.LineDrawBuffer.Add((dragCurvePoints, _colors.DragTransitionColor.Value, ActiveTransitionLineThickness, ArrowheadLength * (ActiveTransitionLineThickness / TransitionLineThickness), 0f));
                }
            }

            if (diag)
            {
                _profiler.Record(GraphProfiler.Phase.LineGather, lineGatherStart, lineGatherStartBytes);
            }

            long chromeGatherStart = diag ? _profiler.Now() : 0L;
            long chromeGatherStartBytes = diag ? GraphProfiler.AllocatedBytes() : 0L;

            // Nodes (title band + transition rows) - chrome geometry collected here, actually drawn
            // in the chrome GL batch below (once every node's geometry has been gathered), so it
            // renders as one batch on top of the lines above. The title band and the last row each
            // round only the corners they actually touch, in their own color - a node's title is
            // only ever the top of the box and its last row (or the title itself, if there are no
            // rows) is only ever the bottom, so this is the only way to get correctly-colored
            // rounded corners without a separate body-fill layer showing the wrong color through at
            // the title's end (the previous bug). Middle rows touch no corner and stay plain rects.
            //
            // This whole loop - the actual rounded-rect tessellation Detailed box style pays for - is
            // skipped entirely when chromeCacheValid, reusing _currentCache.ChromeVertexBuffer exactly as the
            // previous Repaint left it (see that flag's declaration comment).
            if (!chromeCacheValid)
            {
                foreach (NodeLayout node in _currentCache.NodeLayoutCache.Values)
                {
                    if (!node.ScreenRect.Overlaps(visibleRect))
                    {
                        continue;
                    }

                    // Base appearance only - active/selected/fade/search-match are the dynamic overlay's
                    // job below, deliberately kept out of this cached base geometry so a state change
                    // never invalidates and rebuilds it.
                    GatherNodeChrome(node, isActive: false, isSelected: false, fadeT: null, isSearchMatch: false);
                }
            }

            // Per-frame highlight overlay: only the handful of nodes currently active, fading, or selected
            // re-emit their full chrome (rings, halo, active-colored outline/title) into a small buffer
            // drawn on top of the cached base mesh (see FlushDynamicChromeGL). This is what lets the base
            // chrome stay cached across a boss's rapid state changes - previously each state change/fade
            // forced the whole graph to re-tessellate and re-upload every frame, the dominant combat cost.
            // The highlighted node's base version underneath is fully overdrawn by this (same rects, plus
            // rings extending outward), so the result matches the old single-pass appearance.
            _dynamicChromeBuffer.Clear();
            _chromeTarget = _dynamicChromeBuffer;
            foreach (NodeLayout node in _currentCache.NodeLayoutCache.Values)
            {
                if (!node.ScreenRect.Overlaps(visibleRect))
                {
                    continue;
                }

                // Disabled styling takes precedence over active styling (see the line-color pass above) -
                // a disabled state never shows the active halo even if it's still ActiveStateName for one
                // frame, hence the !node.IsDisabled guard.
                bool isActive = !node.IsDisabled && activeStateName != null && node.Name == activeStateName;
                // Every member of the selection wears the ring, not just the primary - a group has to be
                // visible as a group for a move or a right-click on it to be predictable.
                bool isSelected = IsStateSelected(node.Name);

                // Selecting a match retires its ring: the ring exists to point at states the user hasn't
                // looked at yet, and once they've clicked one, keeping it would only compete with the
                // selection outline for the same edge of the same box.
                bool isSearchMatch = !isSelected && _searchMatchStateNames.Contains(node.Name);
                float? fadeT = node.IsDisabled ? null : _activeStateTracker.GetFadeProgress(fsmKey, node.Name);

                if (isActive || isSelected || isSearchMatch || fadeT.HasValue)
                {
                    GatherNodeChrome(node, isActive, isSelected, fadeT, isSearchMatch);
                }
            }

            // The pseudo-node whose event is being searched for is drawn as *the* selection: white body,
            // and the same SelectedStateColor ring a selected state gets. A search that found something
            // deselects whatever state was selected (see TryHighlightSender), so exactly one thing in the
            // graph wears that outline at a time and this is it.
            //
            // An empty search is drawn identically apart from its fill: same selection ring, since it is
            // still the selected thing and the state that was selected before it gave that up. Only the
            // body flashes toward SearchNoResultColor, a fixed few pulses (see NoResultBlinkCount) that
            // then settle back to the same white a successful search leaves - long enough to report "ran,
            // found nothing", short enough not to sit on the graph as a permanent error.
            //
            // Re-emits the whole pseudo-node, body included, not just a ring: this pass draws on top of
            // the cached base mesh, so anything added here that's larger than the node covers the base
            // version underneath rather than sitting behind it. Same reason GatherNodeChrome re-emits an
            // entire node instead of only its rings.
            if (_highlightedEventName != null && _currentCache.GlobalPseudoNodeCache != null)
            {
                foreach (GlobalPseudoNodeLayout pseudo in _currentCache.GlobalPseudoNodeCache)
                {
                    if (pseudo.EventName != _highlightedEventName || !pseudo.Rect.Overlaps(visibleRect))
                    {
                        continue;
                    }

                    Color pseudoFill = pseudo.EventName == _noResultEventName
                        ? Color.Lerp(Color.white, _colors.SearchNoResultColor.Value, GetNoResultBlink())
                        : Color.white;

                    float pseudoBorder = NodeBorderThickness * _zoom;
                    float pseudoSelectedOffset = pseudoBorder + NodeSearchOutlineThickness * _zoom;
                    var pseudoSelectedRect = new Rect(
                        pseudo.Rect.x - pseudoSelectedOffset,
                        pseudo.Rect.y - pseudoSelectedOffset,
                        pseudo.Rect.width + pseudoSelectedOffset * 2f,
                        pseudo.Rect.height + pseudoSelectedOffset * 2f);
                    AddRoundedRectToChromeBuffer(pseudoSelectedRect, GetScreenCornerRadius(pseudo.Rect) + pseudoSelectedOffset, _colors.SelectedStateColor.Value);
                    AddRoundedRectOutlineToChromeBuffer(pseudo.Rect, pseudoFill, _colors.GlobalPseudoNodeOutlineColor.Value, pseudoBorder);
                }
            }

            // Live ghost for an in-progress node move (see HandleNodeDrag): the dragged node's own box,
            // outlined at where releasing now would put it. Outline only - a transparent fill - so the
            // node's title/rows and everything the ghost passes over stay readable underneath, which is
            // the whole point of arranging a layout by eye. Drawn in DragTransitionColor for the same
            // reason the transition rubber-band is: it marks a gesture that hasn't been committed yet,
            // and borrowing it costs no new palette entry for all five loaders to bind. Goes into the
            // per-frame dynamic buffer rather than the cached base chrome, since it moves every event
            // and must leave no trace once the drag ends.
            //
            // The node itself deliberately stays drawn where it is until the move commits - a preview
            // that also hid the original would leave nothing to judge the new position against.
            //
            // Dragging a member of a multi-state selection moves the whole group (see DraggedGroupMoves),
            // so every member gets a ghost - the preview has to show what the release will actually do.
            if (interactive && _draggingNode is { HasCrossedThreshold: true })
            {
                Vector2 dragOffset = Event.current.mousePosition - _draggingNode.MouseDownScreenPos;
                bool groupDrag = _selectedStateNames.Count > 1 && IsStateSelected(_draggingNode.StateName);

                foreach (NodeLayout ghosted in _currentCache.NodeLayoutCache.Values)
                {
                    if (groupDrag ? !IsStateSelected(ghosted.Name) : ghosted.Name != _draggingNode.StateName)
                    {
                        continue;
                    }

                    var ghostRect = new Rect(
                        ghosted.ScreenRect.x + dragOffset.x,
                        ghosted.ScreenRect.y + dragOffset.y,
                        ghosted.ScreenRect.width,
                        ghosted.ScreenRect.height);
                    AddRoundedRectOutlineToChromeBuffer(ghostRect, Color.clear, _colors.DragTransitionColor.Value, NodeBorderThickness * _zoom);
                }
            }

            // The marquee box itself, for as long as one is being dragged out (see HandleMarqueeSelect) -
            // a semi-transparent blue fill plus a more opaque border of the same hue, read from the live
            // mouse position. Distinct from DragTransitionColor's solid green, which stays reserved for
            // gestures that preview a move (node drag ghosts, transition endpoint drags) rather than a
            // selection.
            if (interactive && _marquee != null)
            {
                Rect marqueeBox = _marquee.BoxTo(Event.current.mousePosition);
                AddRoundedRectOutlineToChromeBuffer(
                    marqueeBox,
                    new Color(0.55f, 0.75f, 1f, 0.08f),
                    new Color(0.55f, 0.75f, 1f, 0.6f),
                    NodeBorderThickness * _zoom);
            }

            if (diag)
            {
                _profiler.Record(GraphProfiler.Phase.ChromeGather, chromeGatherStart, chromeGatherStartBytes);
            }

            if (!chromeCacheValid)
            {
                _currentCache.ChromeCacheLayoutVersion = _currentCache.NodeLayoutVersion;
                _currentCache.ChromeCacheVisibleRect = visibleRect;
                _currentCache.ChromeCacheBoxStyle = _performance.BoxStyle.Value;
                _currentCache.ChromeCacheConfigGeneration = _performance.Generation;
            }

            // One GL batch for every line gathered above - drawn before the chrome batch below so
            // node/pseudo chrome sits on top of the lines, matching the layering the old per-shape
            // GUI.DrawTexture calls also preserved.
            long lineEmitStart = diag ? _profiler.Now() : 0L;
            long lineEmitStartBytes = diag ? GraphProfiler.AllocatedBytes() : 0L;
            DrawLineBufferGL(
                canvasScreenOffset,
                dim,
                activeStateName,
                visibleRect,
                dragPreviewActive: interactive && _draggingTransition is { HasCrossedThreshold: true });
            if (diag)
            {
                _profiler.Record(GraphProfiler.Phase.LineEmit, lineEmitStart, lineEmitStartBytes);
            }

            // One GL batch for every rounded-rect/fill gathered above - drawn after the line batch so
            // node/pseudo chrome sits on top of the lines, matching the layering the old per-shape
            // GUI.DrawTexture calls also preserved.
            long chromeEmitStart = diag ? _profiler.Now() : 0L;
            long chromeEmitStartBytes = diag ? GraphProfiler.AllocatedBytes() : 0L;
            FlushChromeBufferGL(canvasScreenOffset, dim);

            // The active/selected/fade highlight overlay, drawn on top of the cached base chrome mesh.
            // Kept as an immediate-mode GL batch rather than its own retained mesh: it covers only the few
            // highlighted nodes, so its vertex count is tiny, and it changes every frame (fades, active-
            // state moves), which is exactly the case a retained mesh doesn't help.
            FlushDynamicChromeGL(canvasScreenOffset, dim);

            if (diag)
            {
                _profiler.Record(GraphProfiler.Phase.ChromeEmit, chromeEmitStart, chromeEmitStartBytes);
            }

            // Below this rendered point size the state-name/transition labels are too small to read - a
            // whole large FSM zoomed out to fit on screen renders them at ~1-4px - so the entire label
            // pass (glyph gathering plus its own mesh) is skipped once the text is illegible anyway.
            // The colored node/line chrome drawn above still conveys the graph's structure, so only the
            // unreadable text is dropped. DynamicFontPointSize * _zoom is exactly the rendered point
            // size the labels are gathered at below, matching MinLegibleLabelPointSize's units.
            // Returning is safe here specifically: nothing else runs in this Repaint branch after the
            // label pass, and the MouseDown hit-testing below is guarded on EventType.MouseDown, which
            // never coincides with the Repaint event type this branch already requires.
            if (DynamicFontPointSize * _zoom < MinLegibleLabelPointSize)
            {
                if (diag)
                {
                    ReportProfilerFrame(frameStart, frameStartBytes, chromeCacheValid, labelsSkipped: true);
                }

                return;
            }

            long labelsStart = diag ? _profiler.Now() : 0L;
            long labelsStartBytes = diag ? GraphProfiler.AllocatedBytes() : 0L;
            EnsureLabelFont();

            // Labels are drawn last, only once every line/chrome GL batch above has actually been
            // rendered - the deferred chrome flush draws opaque backgrounds, so text emitted before it
            // would simply be painted over.
            //
            // Text colors (including the active state's own title color) are baked into the mesh's vertex
            // colors at gather time, and the dim multiplier is applied when the mesh is built, so nothing
            // here needs a per-label style mutation or a GUI.color save/restore the way the IMGUI path
            // did. Culling is against the whole visible rect once at gather time rather than per region:
            // the mesh is drawn once per region under that region's own viewport, which is what clips a
            // label straddling a panel edge to its visible half.
            int labelFontSize = Mathf.Max(1, Mathf.RoundToInt(DynamicFontPointSize * _zoom));
            GatherLabels(_currentCache, activeStateName, visibleRect, labelFontSize);
            FlushLabelBufferGL(canvasScreenOffset, dim);

            if (diag)
            {
                _profiler.Record(GraphProfiler.Phase.Labels, labelsStart, labelsStartBytes);
                ReportProfilerFrame(frameStart, frameStartBytes, chromeCacheValid, labelsSkipped: false);
            }
        }

        // Gated on the HUD panel rects (not just node.ScreenRect) so a click on one never also selects
        // whatever node happens to render underneath it - legacy OnGUI always composites on top of the
        // uGUI Canvas (regardless of draw order or Canvas sort order), so without this exclusion the
        // graph would steal the panels' clicks. IsPointerOverUi is a second guard for uGUI content
        // rendering outside any rect reported here.
        //
        // Both mouse buttons are handled here (not just button 0, like the old select-only version) -
        // priority order is action zone (a transition's row box or its connecting curve - arms a
        // tentative click-or-hold gesture for button 0, see HandleTransitionDrag; resolves immediately
        // for button 1) > node, since an action zone sits on/near a node's title band and each
        // successive check is progressively less specific.
        if (interactive && Event.current.type == EventType.MouseDown
            && canvasRect.Contains(Event.current.mousePosition)
            && !IsInsideAny(Event.current.mousePosition, _hudOccluders)
            && !IsPointerOverUi())
        {
            Vector2 mousePos = Event.current.mousePosition;

            if (Event.current.button == 0 && _draggingTransition == null
                && TryHitTestActionZone(mousePos, out string actionOwnerStateName, out string actionEventName, out bool isSourceEnd))
            {
                // Not yet known to be a click or a drag - HandleTransitionDrag resolves that once the
                // mouse either crosses DragStartThreshold (drag) or comes back up first (click, fired
                // there via HandleTransitionLeftClick).
                _draggingTransition = new DraggingTransition
                {
                    OwningStateName = actionOwnerStateName,
                    EventName = actionEventName,
                    DraggingSourceEnd = isSourceEnd,
                    MouseDownScreenPos = mousePos,
                };
                Event.current.Use();
                return;
            }

            if (Event.current.button == 1
                && TryHitTestActionZone(mousePos, out string rightClickOwnerStateName, out string rightClickEventName, out _))
            {
                HandleTransitionRightClick(fsm, rightClickOwnerStateName, rightClickEventName);
                Event.current.Use();
                return;
            }

            bool hitNode = false;
            foreach (NodeLayout node in _currentCache.NodeLayoutCache.Values)
            {
                if (!node.ScreenRect.Contains(mousePos))
                {
                    continue;
                }

                hitNode = true;
                if (Event.current.button == 0)
                {
                    // Not yet known to be a click or a move - HandleNodeDrag resolves that once the
                    // mouse either crosses DragStartThreshold (move) or comes back up first (click,
                    // fired there via HandleNodeLeftClick), the same tentative-gesture shape the
                    // transition endpoint drag above uses. Selection therefore lands on MouseUp now
                    // rather than MouseDown; the double-click-to-force-state window is measured
                    // between consecutive resolved clicks either way.
                    FsmStateInfo? pressed = FindStateInfo(fsm, node.Name);
                    _draggingNode = new DraggingNode
                    {
                        StateName = node.Name,
                        MouseDownScreenPos = mousePos,
                        OriginalWorldPosition = pressed != null ? pressed.State.Position.position : Vector2.zero,
                        // A state the snapshot no longer describes can still be clicked (the node came
                        // from that same snapshot) - it just has no authored position to move relative
                        // to, so the press stays click-only rather than being dropped outright.
                        CanMove = pressed != null,
                        // Read at press time rather than at release: the gesture's meaning is decided by
                        // what was held when it started, and a modifier let go mid-drag shouldn't change it.
                        Additive = Event.current.shift || Event.current.control,
                    };
                }
                else if (Event.current.button == 1)
                {
                    HandleNodeRightClick(fsm, node.Name);
                }

                Event.current.Use();
                break;
            }

            // Nothing under the cursor to act on, so the click is about the canvas itself - which on the
            // right button means "put a new state here", the last of the three right-click meanings the
            // graph carries (transition row > node > empty canvas, in the same decreasing-specificity
            // order the hit tests above run in).
            if (!hitNode && Event.current.button == 1)
            {
                AddStateAt(fsm, ScreenToWorld(mousePos, canvasRect));
                Event.current.Use();
            }

            // ...and on the left button with a modifier held, "select everything I drag a box around".
            // Left-drag on the canvas is panning, which is far too common a gesture to give up, so the
            // marquee takes the modifier - the same one that turns a node click into a group click.
            // Consuming the MouseDown here is what keeps HandlePanAndZoom (which runs after this) from
            // also starting a pan underneath it.
            if (!hitNode && Event.current.button == 0 && (Event.current.shift || Event.current.control))
            {
                _marquee = new MarqueeSelection { StartScreenPos = mousePos };
                Event.current.Use();
            }
        }
    }

    // ---- Click/double-click/right-click handlers ----

    // A second MouseDown on the same node within DoubleClickWindowSeconds forces the FSM into that
    // state via PlayMaker's own Fsm.SetState, which exits/enters properly via SwitchState rather than
    // a raw ActiveState assignment - and only affects the one live instance this tab is showing, not
    // every instance that happens to share this FsmKey. A single click still just selects, as before.
    private void HandleNodeLeftClick(FsmInfo fsm, string stateName)
    {
        double now = Time.realtimeSinceStartup;
        if (_lastNodeClickName == stateName && now - _lastNodeClickTime <= DoubleClickWindowSeconds)
        {
            fsm.Fsm.SetState(stateName);
            _logger.LogInfo($"[FsmMaster] Forced fsm '{fsm.FsmName}' on '{fsm.GameObjectName}' into state '{stateName}'.");
            _lastNodeClickTime = double.NegativeInfinity;
            _lastNodeClickName = null;
        }
        else
        {
            _lastNodeClickTime = now;
            _lastNodeClickName = stateName;
        }

        // A plain click replaces the whole group, not just the primary - the group is only ever built up
        // deliberately (modifier-click, marquee), so an ordinary click on a node is the way out of one.
        SelectStateExclusively(stateName);
        _noResultEventName = null;

        // While a search is active, clicking one of the highlighted states retires it for good (see
        // FsmTabState.VisitedSearchMatches) and scrolls the Actions tab to the action that sends the
        // event - same FindActionIndexForEvent lookup and _pendingScrollActionIndex handoff
        // HandleTransitionLeftClick's per-state branch already uses - flagged as the search's answer, so
        // the panel pulses that one action rather than just quietly selecting it. Retiring the state has
        // taken its pulse away, so without this the click would remove the only marker on screen and put
        // nothing in its place.
        if (_highlightedEventName != null)
        {
            _visitedSearchMatches.Add(stateName);

            FsmStateInfo? state = FindStateInfo(fsm, stateName);
            int? actionIndex = state != null ? FindActionIndexForEvent(fsm, state, _highlightedEventName) : null;
            if (actionIndex.HasValue)
            {
                _pendingScrollActionIndex = actionIndex;
                _pendingScrollActionIsSearchMatch = true;
            }
        }
    }

    // ---- Multi-state selection ----

    // Whether a node is part of the current selection at all. The primary is checked separately rather
    // than relied on to be in the group: it's synced in from FsmTabState.SelectedStateName, which other
    // code (the event search, the panel) also writes, so the two can legitimately disagree for a frame.
    private bool IsStateSelected(string stateName) =>
        stateName == _selectedStateName || _selectedStateNames.Contains(stateName);

    private void SelectStateExclusively(string stateName)
    {
        _selectedStateNames.Clear();
        _selectedStateNames.Add(stateName);
        _selectedStateName = stateName;
    }

    // Modifier-click on a node: adds it to the group, or takes it back out if it was already in. Removing
    // the primary hands that role to whatever is left rather than emptying the panel while states are
    // still selected; removing the last one leaves nothing selected, which is the only way back to an
    // empty selection short of clicking another node.
    private void ToggleStateSelection(string stateName)
    {
        EnsurePrimaryInSelection();

        if (_selectedStateNames.Remove(stateName))
        {
            if (_selectedStateName == stateName)
            {
                _selectedStateName = FirstSelected();
            }
        }
        else
        {
            _selectedStateNames.Add(stateName);
            _selectedStateName = stateName;
        }

        // A modifier-click is a selection gesture, never half of a double-click into SetState: forcing an
        // FSM into a state is destructive enough that it should only ever come from the plain gesture.
        _lastNodeClickTime = double.NegativeInfinity;
        _lastNodeClickName = null;
    }

    // The group is the thing every multi-state operation reads, so a primary that isn't in it yet (the
    // ordinary case: one state selected by a plain click, before any group gesture has happened) has to
    // join it before that operation can see it.
    private void EnsurePrimaryInSelection()
    {
        if (_selectedStateName != null)
        {
            _selectedStateNames.Add(_selectedStateName);
        }
    }

    // Any remaining member, in whatever order the set happens to enumerate - there's no meaningful
    // "next" among states picked in an arbitrary order, and this only decides which one the panel shows.
    private string? FirstSelected()
    {
        foreach (string name in _selectedStateNames)
        {
            return name;
        }

        return null;
    }

    // Creates an empty state with its top-left corner at the clicked point, under a generated name, and
    // selects it - so the panel is already showing it and the Actions tab's add box is the next thing to
    // hand. Deliberately doesn't ask for a name first: naming a state before there is anything in it is
    // the wrong order round, and the node is right there to be judged once it exists.
    private void AddStateAt(FsmInfo fsm, Vector2 worldPoint)
    {
        string fsmKey = fsm.FsmKey;
        string stateName = _editManager.GenerateStateName(fsmKey);

        if (!_editManager.AddState(fsmKey, stateName, worldPoint.x, worldPoint.y, out string failureReason))
        {
            _logger.LogWarning($"[FsmMaster] Couldn't add a state to fsm '{fsm.FsmName}' on '{fsm.GameObjectName}': {failureReason}.");
            return;
        }

        SelectStateExclusively(stateName);
    }

    // A state FsmMaster created is deleted, an authored one is disabled/re-enabled - the same "added
    // things are deleted, authored things are disabled" split the Events and Variables tabs draw with
    // their own red "x", and for the same reason: disabling keeps an original revertible, while a state
    // that was never there has nothing to revert to.
    //
    // Right-clicking any member of a multi-state selection applies the same thing to every member, which
    // is most of the point of selecting a group: each state still makes its own added-vs-authored decision
    // (a group can hold both), so this is the per-node meaning repeated, not a separate group meaning. The
    // members are copied out first because deleting a state takes it back out of the selection.
    //
    // The whole group goes through FsmEditManager.RunAsOneHistoryStep, so one right-click is one Undo -
    // otherwise undoing a group disable would re-enable the states one at a time, and each of those
    // replays pushing its own counterpart would leave the redo stack describing a half-disabled group that
    // never existed on screen. Same reasoning as MoveStates for the drag gesture.
    private void HandleNodeRightClick(FsmInfo fsm, string stateName)
    {
        if (_selectedStateNames.Count > 1 && IsStateSelected(stateName))
        {
            var group = new List<string>(_selectedStateNames);
            _editManager.RunAsOneHistoryStep(fsm.FsmKey, () =>
            {
                foreach (string selected in group)
                {
                    ToggleStateDisabledOrDelete(fsm, selected);
                }
            });

            return;
        }

        ToggleStateDisabledOrDelete(fsm, stateName);
    }

    private void ToggleStateDisabledOrDelete(FsmInfo fsm, string stateName)
    {
        string fsmKey = fsm.FsmKey;

        if (_editManager.IsAddedState(fsmKey, stateName))
        {
            _editManager.RemoveState(fsmKey, stateName);

            _selectedStateNames.Remove(stateName);
            if (_selectedStateName == stateName)
            {
                _selectedStateName = FirstSelected();
            }

            return;
        }

        FsmEditSet? editSet = _editManager.GetActiveEditSet(fsmKey);
        bool isDisabled = editSet != null && editSet.DisabledStates.Contains(stateName);

        if (isDisabled)
        {
            _editManager.EnableState(fsmKey, stateName);
        }
        else
        {
            _editManager.DisableState(fsmKey, stateName);
        }

        InvalidateGraphCaches();
    }

    // owningStateName == "" means a global transition's pseudo-node line. For a per-state transition,
    // selects that state and requests a scroll to whichever action sends this event (correlated against
    // the already-collected FsmActionInfo.Fields - no new reflection walk). For a global transition,
    // toggles the same cross-scene highlight/search an Events-tab row click does (see
    // HighlightEventAcrossScene/ClearEventHighlightAcrossScene) - clicking the pseudo-node in the graph
    // is just another entry point into that same feature, not a separate one, so it shares its "ring
    // every sending state green, open/blink a tab per FSM, never steal focus" behavior rather than the
    // old jump-straight-to-the-first-match-and-focus-it shortcut.
    private void HandleTransitionLeftClick(FsmInfo fsm, string owningStateName, string eventName)
    {
        if (owningStateName != "")
        {
            _selectedStateName = owningStateName;

            // Deliberately the loose "names this event anywhere" lookup, not the search's sender/target
            // filtering: the action that fires a state's own outgoing transition is normally an ordinary
            // self-targeting one (a Wait's finishEvent, a test's isTrue), which is exactly what the search
            // exists to exclude.
            FsmStateInfo? state = FindStateInfo(fsm, owningStateName);
            int? actionIndex = state != null ? FsmEventSenders.FindActionIndexNamingEvent(state, eventName) : null;
            if (actionIndex.HasValue)
            {
                _pendingScrollActionIndex = actionIndex;
            }

            return;
        }

        if (_highlightedEventName == eventName)
        {
            ClearEventHighlightAcrossScene(eventName);
        }
        else
        {
            HighlightEventAcrossScene(eventName);
        }
    }

    private void HandleTransitionRightClick(FsmInfo fsm, string owningStateName, string eventName)
    {
        string fsmKey = fsm.FsmKey;
        FsmEditSet? editSet = _editManager.GetActiveEditSet(fsmKey);
        bool isDisabled = editSet != null && editSet.TransitionRetargets.Exists(t =>
            t.StateName == owningStateName && t.EventName == eventName && t.NewToState == TransitionRetarget.DisabledMarker);

        if (isDisabled)
        {
            // Tested before the "is there a transition here" check below, never after: disabling took the
            // transition off the live FSM (see FsmEditManager.ApplyTransitionRetarget), so looking for it
            // there would fail on every already-disabled row and swallow the click that re-enables it.
            _editManager.EnableTransition(fsmKey, owningStateName, eventName);
        }
        else
        {
            // Nothing to disable on a row that stands in for an event only an action names - there is no
            // transition here to remove and put back, and asking for one would just log a warning.
            if (owningStateName != "" && ReadCurrentToState(fsm, owningStateName, eventName) == null)
            {
                return;
            }

            _editManager.DisableTransition(fsmKey, owningStateName, eventName);
        }

        InvalidateGraphCaches();
    }

    // 0..1 blend toward SearchBackgroundColor for a search-matched state's body. Shares the empty-search
    // flash's cosine shape and period so the two read as the same animation saying two different things,
    // and runs continuously rather than for a fixed count - see GatherNodeChrome's search block.
    internal static float GetSearchPulse() =>
        (1f - Mathf.Cos(Time.unscaledTime / SearchPulsePeriodSeconds * 2f * Mathf.PI)) * 0.5f;

    // 0..1 blend toward SearchNoResultColor for the empty-search flash, 0 once the pulses are spent.
    // Cosine rather than sine so each pulse both starts and ends on the resting fill: the node fades up
    // to red and back down NoResultBlinkCount times and finishes exactly where a successful search's
    // pseudo-node sits, with no step at either end of the animation.
    private float GetNoResultBlink()
    {
        float elapsed = Time.unscaledTime - _noResultBlinkStartTime;
        if (elapsed < 0f || elapsed >= SearchPulsePeriodSeconds * NoResultBlinkCount)
        {
            return 0f;
        }

        return (1f - Mathf.Cos(elapsed / SearchPulsePeriodSeconds * 2f * Mathf.PI)) * 0.5f;
    }

    private static FsmStateInfo? FindStateInfo(FsmInfo fsm, string stateName)
    {
        foreach (FsmStateInfo state in fsm.States)
        {
            if (state.Name == stateName)
            {
                return state;
            }
        }

        return null;
    }

    // Index of the first action in state that could fire eventName at the FSM the current search started
    // from, or null. Deliberately not "any action mentioning this event": see FsmEventSenders for what
    // does and doesn't count, and why. Runs off the already-collected FsmActionInfo.Fields
    // (FsmDataCollector's generic walk, which it does for read-only display anyway), so this adds no
    // reflection of its own beyond a once-per-action-type sender test.
    private int? FindActionIndexForEvent(FsmInfo owningFsm, FsmStateInfo state, string eventName)
    {
        return FsmEventSenders.FindSendingActionIndex(state, owningFsm.Fsm, ResolveSearchOrigin(), eventName);
    }

    // The FSM the current search is being run on behalf of, or null if there isn't one (nothing searched
    // for yet, or its object has since been destroyed - ResolveFsmInfo already returns null for a
    // destroyed component, and FsmEventSenders treats a null origin as "don't filter by target").
    private PlayMakerFSM? ResolveSearchOrigin()
    {
        return _searchOriginFsmKey == null ? null : ResolveFsmInfo(_searchOriginFsmKey)?.Component;
    }

    // ---- Cross-scene event search (Events tab row click) ----

    // Called from the loader's own Update loop when an Events-tab row toggles a global event's search ON
    // (see FsmActiveStatePanel.PendingEventHighlightToggle) - finds every live FSM in the current scene,
    // not just already-open tabs (walks _snapshot.Fsms, resolving each one's full FsmInfo via
    // ResolveFsmInfo, which memoizes so a tab that's already open pays no extra reflection cost here).
    // For every FSM with at least one action that could send eventName *to the FSM the search started
    // from* (the active tab's - see FsmEventSenders for how "could send to" is decided), opens a tab for
    // it if one isn't already open (FsmTabManager.EnsureOpenReturning - never steals focus from whichever
    // tab the player already had active) and sets that tab's own HighlightedEventName, so its graph pulses
    // the matching states in SearchBackgroundColor whenever it's drawn. A tab this call had to newly open (or that
    // was already open but not the active one) is additionally flagged EventHighlightBlink, so
    // FsmTabStripPanel can pulse its select button until the player actually focuses it - the active tab
    // itself never blinks, since the player is already looking at it.
    //
    // Every participating tab is also *deselected*. The searched event's own pseudo-node is what's
    // selected now (it draws with the selection outline - see the pseudo-node pass in DrawCachedGraph),
    // and the point of the rings is to send the player looking; pre-selecting a state for them would
    // both fight that outline for "what's selected" and quietly pick one match out of however many. A
    // search that ends up matching nothing is no exception - it still owns the selection, and reports
    // the empty result by flashing its own pseudo-node instead (see MarkSearchEmpty).
    //
    // Only the searching FSM's own tab is updated synchronously here, so the click it came from lands on
    // the same frame it was made; the scan over the rest of the scene is handed to RunEventSearch, which
    // spreads itself across however many frames it needs. Matches therefore appear progressively - tabs
    // open and rings light up over the next handful of frames rather than all at once behind a stall.
    internal void HighlightEventAcrossScene(string eventName)
    {
        if (_snapshot == null)
        {
            _logger.LogInfo($"[FsmMaster] Event search: '{eventName}' - no scene snapshot yet, nothing to search.");
            return;
        }

        // Whatever a previous search reported is superseded the moment a new one starts, empty result
        // marker included - otherwise a stale red pulse would sit on the old event's pseudo-node
        // alongside the new search's own outline.
        ClearNoResultMarkers();

        // Set before RunEventSearch's first FindActionIndexForEvent call, which reads it back through
        // ResolveSearchOrigin to decide whether a candidate sender can actually reach the searcher.
        FsmTabState? activeTab = _tabManager.GetActive();
        string? activeFsmKey = activeTab?.FsmKey;
        _searchOriginFsmKey = activeFsmKey;

        // The searching FSM's own tab joins the search even when nothing on it sends the event, so its
        // pseudo-node draws selected and its own selection clears - otherwise clicking an event that only
        // other objects send would leave the tab the player is looking at unchanged.
        if (activeTab != null && activeTab.HighlightedEventName != eventName)
        {
            activeTab.HighlightedEventName = eventName;
            activeTab.SelectedStateName = null;
            activeTab.SelectedStateNames.Clear();
            activeTab.VisitedSearchMatches.Clear();
        }

        // Copied rather than iterated in place: _snapshot.Fsms grows mid-scene whenever a newly-
        // instantiated FSM reaches TryAddFsm, and this scan is now suspended across frames, so the live
        // list can very much change underneath it. An FSM that appears after the search starts simply
        // isn't part of it, which is what the previous single-frame scan also did.
        //
        // Prefab templates are left out: the question this answers is which FSM currently in play can
        // send the clicked event here, and a template isn't running - including them would also mean
        // paying for a full reflected collection of every FSM loaded in the game rather than of the ones
        // in the room.
        var candidates = new List<FsmIdentityInfo>(_snapshot.Fsms.Count);
        foreach (FsmIdentityInfo identity in _snapshot.Fsms)
        {
            if (!identity.IsPrefab)
            {
                candidates.Add(identity);
            }
        }

        _logger.LogInfo($"[FsmMaster] Event search: searching {candidates.Count} live FSM(s) in scene '{_snapshot.SceneName}' for one that can send '{eventName}' here...");

        _eventSearch = RunEventSearch(eventName, activeFsmKey, candidates);
    }

    // The cross-scene scan itself, suspended and resumed by StepEventSearch once per frame. Yields
    // whenever it has used up EventSearchFrameBudgetSeconds, always after finishing the FSM it's on, so
    // one FSM's worth of progress is guaranteed per frame no matter how expensive that FSM turns out to
    // be. The yielded value is never read - this is pumped by hand, not by Unity's coroutine scheduler.
    private IEnumerator RunEventSearch(string eventName, string? activeFsmKey, List<FsmIdentityInfo> candidates)
    {
        int matchCount = 0;
        int unreadableCount = 0;
        float sliceEnd = Time.realtimeSinceStartup + EventSearchFrameBudgetSeconds;

        foreach (FsmIdentityInfo identity in candidates)
        {
            if (identity.Component != null)
            {
                string fsmKey = identity.FsmKey;
                FsmInfo? info = ResolveFsmInfo(fsmKey);
                if (info != null && info.ActionsUnavailable)
                {
                    // Its actions can't be read until its object goes active (see
                    // FsmDataCollector.CollectStateActions), so it can't be scanned - counted and
                    // reported below rather than passed off as a searched-and-clean FSM.
                    unreadableCount++;
                }
                else if (info != null && TryHighlightSender(info, identity, fsmKey, activeFsmKey, eventName))
                {
                    matchCount++;
                }
            }

            if (Time.realtimeSinceStartup >= sliceEnd)
            {
                yield return null;
                sliceEnd = Time.realtimeSinceStartup + EventSearchFrameBudgetSeconds;
            }
        }

        string skipped = unreadableCount > 0 ? $" ({unreadableCount} not yet activated, actions unreadable - skipped)" : "";
        _logger.LogInfo($"[FsmMaster] Event search: '{eventName}' - {matchCount} matching FSM(s) found.{skipped}");

        if (matchCount == 0)
        {
            MarkSearchEmpty(eventName, activeFsmKey);
        }
    }

    // One candidate FSM's worth of the scan above: opens/flags its tab and returns true if any of its
    // states holds an action that could send eventName to the searching FSM.
    private bool TryHighlightSender(FsmInfo info, FsmIdentityInfo identity, string fsmKey, string? activeFsmKey, string eventName)
    {
        FsmStateInfo? firstMatch = null;
        foreach (FsmStateInfo state in info.States)
        {
            if (FindActionIndexForEvent(info, state, eventName).HasValue)
            {
                firstMatch = state;
                break;
            }
        }

        if (firstMatch == null)
        {
            return false;
        }

        _logger.LogInfo($"[FsmMaster] Event search: '{eventName}' sent by '{info.FsmName}' on '{info.GameObjectName}' (state '{firstMatch.Name}').");

        FsmTabState tab = _tabManager.EnsureOpenReturning(identity);
        tab.HighlightedEventName = eventName;
        tab.SelectedStateName = null;
        tab.SelectedStateNames.Clear();
        tab.VisitedSearchMatches.Clear();

        if (fsmKey != activeFsmKey)
        {
            tab.EventHighlightBlink = true;
        }

        return true;
    }

    // A scan that matched nothing leaves the search exactly as a successful one would - still armed, its
    // pseudo-node still selected, the previously selected state still cleared - and only adds the flash
    // that reports the empty result (see the pseudo-node pass in DrawCachedGraph). Without it, an empty
    // search is indistinguishable from a click that did nothing at all: no tabs open, no rings appear,
    // and the only difference on screen is which pseudo-node wears the selection.
    private void MarkSearchEmpty(string eventName, string? activeFsmKey)
    {
        FsmTabState? searchingTab = activeFsmKey != null ? _tabManager.Find(activeFsmKey) : null;
        if (searchingTab != null)
        {
            searchingTab.NoResultEventName = eventName;
            searchingTab.NoResultBlinkStartTime = Time.unscaledTime;
        }
    }

    private void ClearNoResultMarkers()
    {
        foreach (FsmTabState tab in _tabManager.Tabs)
        {
            tab.NoResultEventName = null;
        }
    }

    // Advances the in-flight search by one frame's slice - called unconditionally from Update, including
    // while the overlay is hidden, so a search started just before the player toggled the tool off still
    // finishes rather than sitting half-applied until they toggle it back on.
    private void StepEventSearch()
    {
        if (_eventSearch != null && !_eventSearch.MoveNext())
        {
            _eventSearch = null;
        }
    }

    // Drops the in-flight search, if any. Cancelling is exactly this - the enumerator holds no resource
    // beyond its own captured state - so whatever tabs it had already highlighted stay as they are,
    // matching how a completed search is left alone until it's explicitly toggled off.
    private void CancelEventSearch() => _eventSearch = null;

    // Toggle-off counterpart to HighlightEventAcrossScene above - cancels the scan if it's still running,
    // then clears HighlightedEventName/EventHighlightBlink from every open tab currently showing
    // eventName's highlight. Never closes a tab HighlightEventAcrossScene opened - only the highlight/
    // blink turn off, since auto-closing could discard a tab the player has since started using for
    // something else.
    internal void ClearEventHighlightAcrossScene(string eventName)
    {
        _logger.LogInfo($"[FsmMaster] Event search: '{eventName}' cleared.");

        CancelEventSearch();
        ClearNoResultMarkers();
        _searchOriginFsmKey = null;

        foreach (FsmTabState tab in _tabManager.Tabs)
        {
            if (tab.HighlightedEventName == eventName)
            {
                tab.HighlightedEventName = null;
                tab.EventHighlightBlink = false;
                tab.VisitedSearchMatches.Clear();
            }
        }
    }

    // ---- Transition hit-testing ----

    // The combined "this is action X" zone used to arm a click-or-hold gesture on MouseDown (see the
    // MouseDown block above) - the row's own labeled box (or a global pseudo-node's box; delegates to
    // TryHitTestEventNodeBox), widened by the connecting curve/arrow itself (TryHitTestTransitionLine),
    // so grabbing anywhere on a transition - its event label inside the owning state, or the line/arrow
    // connecting it to its target - counts, not just a precise few-pixel radius around one of its two
    // curve endpoints. Whether the gesture then resolves as a click or a drag is decided afterwards by
    // HandleTransitionDrag's own DragStartThreshold check, not here.
    //
    // isSourceEnd is only meaningful for a per-state row (a global pseudo-node has no source anchor of
    // its own - see DraggingTransition's own comment) and is picked by whichever of the row's two curve
    // endpoints sits closer to mousePos - purely to choose which anchor the drag rubber-band preview
    // treats as fixed (see ResolveDragAnchor). It has no effect on what a completed drag actually does
    // (see CommitTransitionDrag, which only looks at where the drag is dropped).
    private bool TryHitTestActionZone(Vector2 mousePos, out string owningStateName, out string eventName, out bool isSourceEnd)
    {
        if (!TryHitTestEventNodeBox(mousePos, out owningStateName, out eventName)
            && !TryHitTestTransitionLine(mousePos, out owningStateName, out eventName))
        {
            isSourceEnd = false;
            return false;
        }

        isSourceEnd = false;
        if (owningStateName != "" && _currentCache.NodeLayoutCache != null && _currentCache.NodeLayoutCache.TryGetValue(owningStateName, out NodeLayout? node))
        {
            foreach (TransitionRow row in node.Rows)
            {
                if (row.EventName == eventName)
                {
                    isSourceEnd = Vector2.Distance(mousePos, row.CurvePoints[0]) <= Vector2.Distance(mousePos, row.CurvePoints[row.CurvePoints.Length - 1]);
                    break;
                }
            }
        }

        return true;
    }

    // Used both as the drop-target test for a committed drag (see CommitTransitionDrag) and, via
    // TryHitTestActionZone above, as half of the MouseDown arming zone - deliberately the row/pseudo-
    // node's own small labeled Rect, NOT the connecting curve (TryHitTestTransitionLine): an incoming
    // transition's curve necessarily terminates right at/inside its target state's title band, so
    // testing the whole curve here would make dropping ON a state ambiguous with dropping onto
    // whatever transition happens to already arrive there. The label box has no such overlap - it
    // always sits entirely within its own owning state (or its own free-standing pseudo-node), never
    // inside a neighbor.
    private bool TryHitTestEventNodeBox(Vector2 dropScreenPos, out string owningStateName, out string eventName)
    {
        if (_currentCache.NodeLayoutCache != null)
        {
            foreach (NodeLayout node in _currentCache.NodeLayoutCache.Values)
            {
                foreach (TransitionRow row in node.Rows)
                {
                    if (row.Rect.Contains(dropScreenPos))
                    {
                        owningStateName = node.Name;
                        eventName = row.EventName;
                        return true;
                    }
                }
            }
        }

        if (_currentCache.GlobalPseudoNodeCache != null)
        {
            foreach (GlobalPseudoNodeLayout pseudo in _currentCache.GlobalPseudoNodeCache)
            {
                if (pseudo.Rect.Contains(dropScreenPos))
                {
                    owningStateName = "";
                    eventName = pseudo.EventName;
                    return true;
                }
            }
        }

        owningStateName = "";
        eventName = "";
        return false;
    }

    // The state whose node contains a point on screen, for a drag that started outside the graph
    // entirely - the Events tab's rows, which are uGUI and hit-test in their own coordinate space, so
    // the caller converts to this one (top-left origin, the space every layout Rect below is in) before
    // asking. Answered against the named FSM's own layout cache rather than whichever graph was drawn
    // last, so a drop can never land on a pinned tab's ghost graph that happens to overlap the active
    // one. Null when the point isn't over any of that FSM's nodes, including when it has never been
    // drawn (no cache entry yet) - a drop with nowhere to land is simply cancelled.
    internal string? TryResolveStateAtScreenPoint(string fsmKey, Vector2 screenPoint)
    {
        if (!_isVisible || !_layoutCachesByFsmKey.TryGetValue(fsmKey, out GraphLayoutCache? cache) || cache.NodeLayoutCache == null)
        {
            return null;
        }

        foreach (NodeLayout node in cache.NodeLayoutCache.Values)
        {
            if (node.ScreenRect.Contains(screenPoint))
            {
                return node.Name;
            }
        }

        return null;
    }

    // Wider tolerance along the whole sampled polyline, not just its endpoints - used both for the
    // MouseDown arming zone above (TryHitTestActionZone) and, on its own, for plain right-clicks
    // (disable) on the line itself outside any row box.
    private bool TryHitTestTransitionLine(Vector2 mousePos, out string owningStateName, out string eventName)
    {
        // Fixed screen-pixel tolerance, deliberately NOT scaled by _zoom like most other on-screen
        // lengths in this file (BezierControlOffset, NodeBorderThickness, etc.) - those scale because
        // the shapes they size grow/shrink with zoom, but click precision is a physical mouse/hand-
        // precision matter that doesn't change with camera zoom; scaling this down at low zoom would
        // make a zoomed-out graph's small rendered targets even harder to hit exactly when they need
        // more forgiveness, not less.
        float tolerance = TransitionLineHitTolerance;
        var testBounds = new Rect(mousePos.x - tolerance, mousePos.y - tolerance, tolerance * 2f, tolerance * 2f);

        if (_currentCache.NodeLayoutCache != null)
        {
            foreach (NodeLayout node in _currentCache.NodeLayoutCache.Values)
            {
                foreach (TransitionRow row in node.Rows)
                {
                    if (!row.CurveBounds.Overlaps(testBounds))
                    {
                        continue;
                    }

                    if (IsPointNearPolyline(mousePos, row.CurvePoints, tolerance))
                    {
                        owningStateName = node.Name;
                        eventName = row.EventName;
                        return true;
                    }
                }
            }
        }

        if (_currentCache.GlobalPseudoNodeCache != null)
        {
            foreach (GlobalPseudoNodeLayout pseudo in _currentCache.GlobalPseudoNodeCache)
            {
                if (IsPointNearPolyline(mousePos, pseudo.ArrowPoints, tolerance))
                {
                    owningStateName = "";
                    eventName = pseudo.EventName;
                    return true;
                }
            }
        }

        owningStateName = "";
        eventName = "";
        return false;
    }

    private static bool IsPointNearPolyline(Vector2 point, Vector2[] polyline, float tolerance)
    {
        for (int i = 0; i < polyline.Length - 1; i++)
        {
            if (DistancePointToSegment(point, polyline[i], polyline[i + 1]) <= tolerance)
            {
                return true;
            }
        }

        return false;
    }

    private static float DistancePointToSegment(Vector2 point, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float lengthSquared = ab.sqrMagnitude;
        if (lengthSquared < 0.0001f)
        {
            return Vector2.Distance(point, a);
        }

        float t = Mathf.Clamp01(Vector2.Dot(point - a, ab) / lengthSquared);
        Vector2 projection = a + ab * t;
        return Vector2.Distance(point, projection);
    }

    // ---- Endpoint drag-to-rebind ----

    // Called every OnGUI pass alongside HandlePanAndZoom - a no-op unless a drag was armed by the
    // MouseDown handling above. MouseDown itself is handled there (not here), since it needs to run
    // inside the same hit-testing pass as the plain click handlers it takes priority over.
    private void HandleTransitionDrag(FsmInfo fsm)
    {
        if (_draggingTransition == null)
        {
            return;
        }

        Event current = Event.current;

        if (current.type == EventType.MouseDrag)
        {
            if (!_draggingTransition.HasCrossedThreshold
                && Vector2.Distance(current.mousePosition, _draggingTransition.MouseDownScreenPos) >= DragStartThreshold)
            {
                _draggingTransition.HasCrossedThreshold = true;
            }

            current.Use();
            return;
        }

        if (current.type != EventType.MouseUp)
        {
            return;
        }

        DraggingTransition dragging = _draggingTransition;
        _draggingTransition = null;
        current.Use();

        if (!dragging.HasCrossedThreshold)
        {
            // Released without ever crossing the drag threshold - the endpoint was just clicked, not
            // dragged, so it's a plain "left click a transition line" (endpoints are part of the line).
            HandleTransitionLeftClick(fsm, dragging.OwningStateName, dragging.EventName);
            return;
        }

        CommitTransitionDrag(fsm, dragging, current.mousePosition);
    }

    // ---- Node drag-to-move ----

    // Called every OnGUI pass alongside HandleTransitionDrag - a no-op unless a press on a node armed the
    // gesture there. A press that comes back up without crossing DragStartThreshold resolves as the plain
    // node click it always was (selection, and the double-click force-state check); one that crosses it
    // moves the state's node instead, committed once on release rather than written through on every
    // MouseDrag: a move bumps the edit generation, which is a full RebuildNodeLayoutCache, and paying for
    // one of those per drag event on a large FSM is exactly the per-frame relayout DrawGraph's pan-only
    // fast path exists to avoid. The in-progress position is shown as an outline ghost instead (see
    // DrawCachedGraph's dynamic chrome pass).
    private void HandleNodeDrag(FsmInfo fsm)
    {
        if (_draggingNode == null)
        {
            return;
        }

        Event current = Event.current;

        if (current.type == EventType.MouseDrag)
        {
            if (_draggingNode.CanMove && !_draggingNode.HasCrossedThreshold
                && Vector2.Distance(current.mousePosition, _draggingNode.MouseDownScreenPos) >= DragStartThreshold)
            {
                _draggingNode.HasCrossedThreshold = true;
            }

            current.Use();
            return;
        }

        if (current.type != EventType.MouseUp)
        {
            return;
        }

        DraggingNode dragging = _draggingNode;
        _draggingNode = null;
        current.Use();

        if (!dragging.HasCrossedThreshold)
        {
            if (dragging.Additive)
            {
                ToggleStateSelection(dragging.StateName);
            }
            else
            {
                HandleNodeLeftClick(fsm, dragging.StateName);
            }

            return;
        }

        // World delta rather than screen: FsmState.Position is in PlayMaker's own unbounded editor-canvas
        // space, which the graph draws through WorldToScreen's pan/zoom, so the cursor's travel has to be
        // divided back out by the zoom to land the node under where it was released. Panning mid-drag
        // isn't possible (the same left button is held), so _panWorldCenter can't have moved underneath
        // this.
        Vector2 worldDelta = (current.mousePosition - dragging.MouseDownScreenPos) / _zoom;
        string fsmKey = fsm.FsmKey;

        // No InvalidateGraphCaches on either branch, unlike the transition edits: those change data the
        // FsmInfo DTO froze at collect time, while a node's position is read live off FsmState.Position on
        // every layout rebuild - and the edit's own edit-generation bump already forces that rebuild.
        if (DraggedGroupMoves(fsm, dragging, worldDelta) is { } groupMoves)
        {
            _editManager.MoveStates(fsmKey, groupMoves);
            return;
        }

        Vector2 moved = dragging.OriginalWorldPosition + worldDelta;
        _editManager.MoveState(fsmKey, dragging.StateName, moved.x, moved.y);
    }

    // Dragging any member of a multi-state selection moves the whole group by the same delta - null when
    // the pressed node isn't part of one, which is the ordinary single-node move. Each member's starting
    // point is read here rather than at press time: nothing has moved yet (the drag only commits on
    // release), so the live FsmState.Position is still where each node was when the press landed, and
    // there's no reason to snapshot the whole group on a press that usually turns out to be a click.
    private List<StatePositionOverride>? DraggedGroupMoves(FsmInfo fsm, DraggingNode dragging, Vector2 worldDelta)
    {
        if (_selectedStateNames.Count <= 1 || !IsStateSelected(dragging.StateName))
        {
            return null;
        }

        var moves = new List<StatePositionOverride>(_selectedStateNames.Count);
        foreach (string stateName in _selectedStateNames)
        {
            // Same reason DraggingNode.CanMove exists: a selected state the snapshot no longer describes
            // has no authored position to move relative to, so it simply sits this move out.
            FsmStateInfo? state = FindStateInfo(fsm, stateName);
            if (state == null)
            {
                continue;
            }

            Vector2 origin = state.State.Position.position;
            moves.Add(new StatePositionOverride
            {
                StateName = stateName,
                X = origin.x + worldDelta.x,
                Y = origin.y + worldDelta.y,
            });
        }

        return moves.Count > 0 ? moves : null;
    }

    // ---- Marquee selection ----

    // Called every OnGUI pass alongside HandleNodeDrag - a no-op unless a modifier-held press on empty
    // canvas armed the gesture in DrawCachedGraph. Every node the released box touches joins the
    // selection; nothing is taken out of it, so several boxes can be dragged in a row to build a group up
    // (and a plain click on any node is the way back to one state). Touching, not containing: a node
    // partly off the edge of the box is one the box was clearly drawn around, and requiring full
    // containment on a graph zoomed in far enough that a single node fills the screen would make the
    // gesture unusable exactly where it's most wanted.
    private void HandleMarqueeSelect()
    {
        if (_marquee == null)
        {
            return;
        }

        Event current = Event.current;

        if (current.type == EventType.MouseDrag)
        {
            current.Use();
            return;
        }

        if (current.type != EventType.MouseUp)
        {
            return;
        }

        Rect box = _marquee.BoxTo(current.mousePosition);
        _marquee = null;
        current.Use();

        // A modifier-click on empty canvas that never became a box - deliberately not a "clear the
        // selection", since the same press with a node under it toggles one member rather than replacing
        // the group, and a stray modifier-click shouldn't discard a group that took several to build.
        if (box.width < DragStartThreshold && box.height < DragStartThreshold)
        {
            return;
        }

        // Nothing laid out to select against - the box was dragged over a graph that hasn't been through
        // RebuildNodeLayoutCache yet (or whose cache was dropped mid-gesture by a structural edit).
        if (_currentCache.NodeLayoutCache == null)
        {
            return;
        }

        EnsurePrimaryInSelection();

        foreach (NodeLayout node in _currentCache.NodeLayoutCache.Values)
        {
            if (!node.ScreenRect.Overlaps(box))
            {
                continue;
            }

            _selectedStateNames.Add(node.Name);
            _selectedStateName ??= node.Name;
        }
    }

    // Resolves the drag preview's anchor point AND its exit direction together, re-picked against the
    // live mouse position every call (not cached from layout time) - see the Repaint call site above.
    // For a per-state row this re-runs the same left/right-edge choice PickExitDirection makes for a
    // committed transition, just against mousePos instead of a target rect, so the anchor slides to
    // whichever edge of the row (source end) or target's title band (target end) is currently closer
    // to the cursor rather than staying pinned to whichever edge was closer when the drag started.
    // A global pseudo-node has no such left/right choice (it always enters its target from directly
    // above - see GlobalPseudoNodeLayout's own construction), so its anchor/direction stay fixed.
    private (Vector2 Anchor, Vector2 ExitDirection)? ResolveDragAnchor(Vector2 mousePos)
    {
        if (_draggingTransition == null)
        {
            return null;
        }

        if (_draggingTransition.OwningStateName == "")
        {
            if (_currentCache.GlobalPseudoNodeCache != null)
            {
                foreach (GlobalPseudoNodeLayout pseudo in _currentCache.GlobalPseudoNodeCache)
                {
                    if (pseudo.EventName == _draggingTransition.EventName)
                    {
                        return (pseudo.ArrowPoints[1], new Vector2(0f, -1f));
                    }
                }
            }

            return null;
        }

        if (_currentCache.NodeLayoutCache != null && _currentCache.NodeLayoutCache.TryGetValue(_draggingTransition.OwningStateName, out NodeLayout? node))
        {
            foreach (TransitionRow row in node.Rows)
            {
                if (row.EventName != _draggingTransition.EventName)
                {
                    continue;
                }

                Rect anchorRect = row.Rect;
                if (!_draggingTransition.DraggingSourceEnd
                    && _currentCache.NodeLayoutCache.TryGetValue(row.ToState, out NodeLayout? targetNode))
                {
                    anchorRect = targetNode.TitleRect;
                }

                Vector2 exitDirection = mousePos.x >= anchorRect.center.x ? new Vector2(1f, 0f) : new Vector2(-1f, 0f);
                Vector2 anchor = new(exitDirection.x > 0f ? anchorRect.xMax : anchorRect.x, anchorRect.center.y);
                return (anchor, exitDirection);
            }
        }

        return null;
    }

    // Drop priority: (1) another event node (transition row or global pseudo-node) anywhere in the
    // graph - relocates this transition to originate there and adopt that event's name, deleting
    // whatever transition previously occupied that slot (RetargetTransitionEvent); (2) a state's
    // title/body - retargets just the ToState, keeping the same origin/event (the existing, already-
    // tested ApplyTransitionRetarget path), or creates the transition outright when the row being dragged
    // stands for an event this state's actions fire that nothing here catches (AddStateTransition, which
    // is how such an event gets wired up in the first place). Dropping back onto the same slot/state it
    // started from is a no-op either way.
    //
    // Priority (1) deliberately tests the row/pseudo-node's own small labeled Rect (TryHitTestEventNodeBox),
    // NOT the connecting curve (TryHitTestTransitionLine, used for plain clicks elsewhere): an incoming
    // transition's curve necessarily terminates right at/inside its target state's title band, so testing
    // the whole curve here made dropping ON a state ambiguous with dropping onto whatever transition
    // happened to already arrive there - the most common "drag onto a different state" gesture was
    // getting misread as "rebind onto that state's own incoming transition" instead, deleting the wrong
    // transition and creating an unrelated one. The label box has no such overlap - it always sits
    // entirely within its own owning state (or its own free-standing pseudo-node), never inside a neighbor.
    private void CommitTransitionDrag(FsmInfo fsm, DraggingTransition dragging, Vector2 dropScreenPos)
    {
        string fsmKey = fsm.FsmKey;

        if (TryHitTestEventNodeBox(dropScreenPos, out string targetOwnerStateName, out string targetEventName))
        {
            bool isSameSlot = targetOwnerStateName == dragging.OwningStateName && targetEventName == dragging.EventName;
            if (isSameSlot)
            {
                return;
            }

            // No transition behind the dragged row (an event only this state's actions name) - there is
            // nothing to relocate onto another event's slot, and adopting that event's name would just
            // describe a different event from the one the actions here fire. Dropping such a row on a
            // STATE does create a transition for it, below.
            string? currentToState = ReadCurrentToState(fsm, dragging.OwningStateName, dragging.EventName);
            if (currentToState == null)
            {
                return;
            }

            _editManager.RetargetTransitionEvent(fsmKey, dragging.OwningStateName, dragging.EventName, targetOwnerStateName, targetEventName, currentToState);
            InvalidateGraphCaches();
            return;
        }

        if (_currentCache.NodeLayoutCache == null)
        {
            return;
        }

        foreach (NodeLayout node in _currentCache.NodeLayoutCache.Values)
        {
            if (!node.ScreenRect.Contains(dropScreenPos))
            {
                continue;
            }

            // Dropping back on the row's own state is a no-op rather than a self-transition: the gesture
            // starts inside that node, so a short drag that never leaves it would otherwise wire a state's
            // own event straight back into itself by accident.
            if (node.Name == dragging.OwningStateName)
            {
                return;
            }

            // A row with no transition behind it stands for an event this state's actions fire that nothing
            // here catches, so there is nothing to retarget - dropping it on a state is what wires it up.
            if (dragging.OwningStateName != "" && ReadCurrentToState(fsm, dragging.OwningStateName, dragging.EventName) == null)
            {
                if (!_editManager.AddStateTransition(fsmKey, dragging.OwningStateName, dragging.EventName, node.Name, out string failureReason))
                {
                    _logger.LogWarning($"[FsmMaster] Couldn't add transition '{dragging.EventName}' -> '{node.Name}' on state '{dragging.OwningStateName}': {failureReason}");
                    return;
                }
            }
            else
            {
                _editManager.RetargetTransitionToState(fsmKey, dragging.OwningStateName, dragging.EventName, node.Name);
            }

            InvalidateGraphCaches();
            return;
        }
    }

    private static string? ReadCurrentToState(FsmInfo fsm, string owningStateName, string eventName)
    {
        FsmTransition? transition = owningStateName == ""
            ? fsm.Fsm.GetGlobalTransition(eventName)
            : fsm.Fsm.GetTransition(owningStateName, eventName);
        return transition?.ToState;
    }

    // Drives left-drag panning and scroll-wheel zoom for the active graph, updating _panWorldCenter/
    // _zoom directly from mouse input.
    private void HandlePanAndZoom(Rect canvasRect)
    {
        Event current = Event.current;

        // IsPointerOverUi only gates *starting* a new pan/zoom gesture - an already-in-progress drag
        // (the MouseDrag branch below) keeps going even if the cursor drifts over uGUI content
        // mid-drag, matching how a drag normally isn't interrupted by crossing over an overlapping
        // widget.
        if (current.type == EventType.MouseDown && current.button == 0 && canvasRect.Contains(current.mousePosition) && !IsPointerOverUi())
        {
            _isPanning = true;
        }
        else if (current.type == EventType.MouseUp)
        {
            _isPanning = false;
        }
        else if (current.type == EventType.MouseDrag && _isPanning)
        {
            _panWorldCenter -= current.delta / _zoom;
            current.Use();
        }
        // Zooming is suppressed for as long as a press on a node is unresolved (see HandleNodeDrag): that
        // gesture measures its move as a screen delta divided by the zoom it committed at, so a zoom
        // landing part-way through it would move the node by a different distance than the ghost showed.
        else if (current.type == EventType.ScrollWheel && _draggingNode == null
            && canvasRect.Contains(current.mousePosition) && !IsPointerOverUi())
        {
            _zoom = Mathf.Clamp(_zoom - current.delta.y * ZoomSpeed, MinZoom, MaxZoom);
            current.Use();
        }
    }

    // Corner radius in screen pixels for a whole node - clamped so it never exceeds half the node's
    // width, nor half the height of its shortest band (title bar / transition row). Deliberately
    // NOT based on whichever individual rect is being drawn: a node's title/rows are much shorter
    // than the node as a whole, so clamping per-band independently used to shrink their radius below
    // the outer ring's, leaving the two curves mismatched (see the call site in DrawCachedGraph).
    private float GetNodeCornerRadius(Rect nodeScreenRect)
    {
        float shortestBandHeight = Mathf.Min(TitleBarHeight, TransitionRowHeight) * _zoom;
        return Mathf.Min(NodeCornerRadius * _zoom, Mathf.Min(nodeScreenRect.width, shortestBandHeight) / 2f);
    }

    // Corner radius for a single free-standing rect with no concentric sibling rects to stay aligned
    // with (currently only the global-transition pseudo node) - safe to clamp against its own size.
    private float GetScreenCornerRadius(Rect rect)
    {
        return Mathf.Min(NodeCornerRadius * _zoom, Mathf.Min(rect.width, rect.height) / 2f);
    }

    // The active-indicator ring's color: a genuinely themed state (colorIndex 1-7) uses its own
    // StateColors entry, so its outline reads as "its own color, just thicker" while active. ColorIndex
    // 0 (PlayMaker's "no color set" default) has no theme color to borrow, so it falls back to the
    // fixed ActiveStateColor instead.
    private Color GetActiveOutlineColor(int colorIndex)
    {
        return colorIndex == 0 ? _colors.ActiveStateColor.Value : _colors.StateColors[colorIndex].Value;
    }

    // The active halo ring has no "default" (non-active) counterpart to tween its color toward - a
    // node with no ring at all isn't a color, it's an absence - so a fading ring instead keeps
    // ActiveStateColor's own RGB and fades its alpha toward 0, reading as the same halo gradually
    // dissolving rather than shifting to some other hue. FlushChromeBufferGL's material is already set
    // up for SrcAlpha/OneMinusSrcAlpha blending (see EnsureGlMaterial), so this alpha is respected.
    private Color GetFadingActiveColor(float fadeT)
    {
        Color active = _colors.ActiveStateColor.Value;
        return new Color(active.r, active.g, active.b, active.a * (1f - fadeT));
    }

    // Appends one node's chrome (selection/active rings, halo, inner outline, title band, transition
    // rows) into the current _chromeTarget. Called two ways: with all-default flags for the cached base
    // pass (every visible node, into the retained mesh) and with the node's real active/selected/fade
    // state for the per-frame highlight overlay (only the few affected nodes, into _dynamicChromeBuffer,
    // drawn on top). Splitting it this way is what keeps the base geometry cached across a boss's rapid
    // state changes - only the highlight redraws each frame. See DrawCachedGraph's two chrome passes.
    private void GatherNodeChrome(NodeLayout node, bool isActive, bool isSelected, float? fadeT, bool isSearchMatch)
    {
        // One shared radius for every rounded rect belonging to this node (rings, outline, title, last
        // row) - see GetNodeCornerRadius for why they must share one value rather than each clamping its
        // own (shorter) band down independently, which used to leave mismatched concentric curves.
        bool standardBoxStyle = _performance.BoxStyle.Value == GraphBoxStyle.Standard;
        float cornerRadius = standardBoxStyle ? 0f : GetNodeCornerRadius(node.ScreenRect);

        // Selected-state ring(s) are added first (outermost), so the active halo and inner ring below
        // still draw on top of them. A state that's both active and selected gets a third ring further
        // out than the normal active halo; a state that's only selected gets a single ring in the slot
        // the active halo would otherwise occupy.
        if (isActive && isSelected)
        {
            float selectedOffset = (NodeBorderThickness + NodeActiveOutlineThickness + NodeSelectedOutlineThickness) * _zoom;
            var selectedRect = new Rect(
                node.ScreenRect.x - selectedOffset,
                node.ScreenRect.y - selectedOffset,
                node.ScreenRect.width + selectedOffset * 2f,
                node.ScreenRect.height + selectedOffset * 2f);
            AddRoundedRectToChromeBuffer(selectedRect, cornerRadius + selectedOffset, _colors.SelectedStateColor.Value);
        }
        else if (isSelected)
        {
            float selectedOffset = (NodeBorderThickness + NodeActiveOutlineThickness) * _zoom;
            var selectedRect = new Rect(
                node.ScreenRect.x - selectedOffset,
                node.ScreenRect.y - selectedOffset,
                node.ScreenRect.width + selectedOffset * 2f,
                node.ScreenRect.height + selectedOffset * 2f);
            AddRoundedRectToChromeBuffer(selectedRect, cornerRadius + selectedOffset, _colors.SelectedStateColor.Value);
        }

        if (isActive || fadeT.HasValue)
        {
            // Solid ActiveStateColor while genuinely active, or that same color fading toward fully
            // transparent while merely fading (see GetFadingActiveColor). isSelected's own "not active"
            // offset above already reserves this exact radial slot, so a fading + selected node's rings
            // still stack correctly.
            Color ringColor = isActive ? _colors.ActiveStateColor.Value : GetFadingActiveColor(fadeT!.Value);
            float activeOffset = (NodeBorderThickness + NodeActiveOutlineThickness) * _zoom;
            var activeRect = new Rect(
                node.ScreenRect.x - activeOffset,
                node.ScreenRect.y - activeOffset,
                node.ScreenRect.width + activeOffset * 2f,
                node.ScreenRect.height + activeOffset * 2f);
            AddRoundedRectToChromeBuffer(activeRect, cornerRadius + activeOffset, ringColor);
        }

        // The inner ring - drawn on top of the halo above - is NodeOutlineColor's white by default,
        // switching to the state's own theme color (or the ActiveStateColor fallback for an unthemed
        // colorIndex 0 state - see GetActiveOutlineColor) while active, the fade-lerp between them while
        // fading, or DisabledOutlineColor's grey while disabled. Always present in Detailed; in Standard
        // it's drawn only for an active/selected/fading state, so a plain state shows no border there.
        Color innerOutlineColor = node.IsDisabled
            ? _colors.DisabledOutlineColor.Value
            : isActive
                ? GetActiveOutlineColor(node.ColorIndex)
                : fadeT.HasValue
                    ? Color.Lerp(GetActiveOutlineColor(node.ColorIndex), _colors.NodeOutlineColor.Value, fadeT.Value)
                    : _colors.NodeOutlineColor.Value;
        if (!standardBoxStyle || isActive || isSelected || fadeT.HasValue)
        {
            float outlineThickness = NodeBorderThickness * _zoom;
            var outerRect = new Rect(
                node.ScreenRect.x - outlineThickness,
                node.ScreenRect.y - outlineThickness,
                node.ScreenRect.width + outlineThickness * 2f,
                node.ScreenRect.height + outlineThickness * 2f);
            AddRoundedRectToChromeBuffer(outerRect, cornerRadius + outlineThickness, innerOutlineColor);
        }

        // Title band is this state's own color by default (colorIndex 0 baked to black - see
        // NodeLayout.FillColor), switching to the fixed ActiveTitleBackgroundColor (light blue) while
        // active, or the fade-lerp toward it - see the label pass for its matching text color.
        bool titleIsOnlyBand = node.Rows.Count == 0;
        Color titleFillColor = isActive
            ? _colors.ActiveTitleBackgroundColor.Value
            : fadeT.HasValue
                ? Color.Lerp(_colors.ActiveTitleBackgroundColor.Value, node.FillColor, fadeT.Value)
                : node.FillColor;

        // A match's whole body pulses toward SearchBackgroundColor on top of whatever it would otherwise
        // be, title band and transition rows alike. This is the *only* thing marking a match - there is
        // deliberately no ring around it, since a few pixels of outline is effectively invisible at the
        // zoom a large FSM is actually read at, which is where a search needs to be findable. Unlike the
        // empty-search flash it doesn't stop after a few pulses: it lasts until that state is selected
        // (see FsmTabState.VisitedSearchMatches) or the search is cleared.
        float searchPulse = isSearchMatch ? GetSearchPulse() : 0f;
        if (isSearchMatch)
        {
            titleFillColor = Color.Lerp(titleFillColor, _colors.SearchBackgroundColor.Value, searchPulse);
        }

        AddRoundedRectToChromeBuffer(node.TitleRect, cornerRadius, titleFillColor, roundTop: true, roundBottom: titleIsOnlyBand);

        // Title/row divider - same color as the inner ring, so every separator reads as one consistent
        // outline whether or not the state is active. Skipped entirely in the Standard box style.
        float dividerThickness = NodeBorderThickness * _zoom;
        if (!standardBoxStyle && node.Rows.Count > 0)
        {
            AddFilledRectToChromeBuffer(new Rect(node.ScreenRect.x, node.TitleRect.yMax - dividerThickness / 2f, node.ScreenRect.width, dividerThickness), innerOutlineColor);
        }

        Color rowFillColor = isSearchMatch
            ? Color.Lerp(_colors.TransitionRowBackgroundColor.Value, _colors.SearchBackgroundColor.Value, searchPulse)
            : _colors.TransitionRowBackgroundColor.Value;

        for (int i = 0; i < node.Rows.Count; i++)
        {
            TransitionRow row = node.Rows[i];
            bool isLastRow = i == node.Rows.Count - 1;

            if (isLastRow)
            {
                AddRoundedRectToChromeBuffer(row.Rect, cornerRadius, rowFillColor, roundTop: false, roundBottom: true);
            }
            else
            {
                AddFilledRectToChromeBuffer(row.Rect, rowFillColor);
            }

            // A row with no target draws its hollow marker where a targeted row's line leaves the box -
            // filled in the row's own background so it reads as a ring, i.e. as an endpoint that connects to
            // nothing, against the arrowheads every other row ends in.
            if (!row.HasTarget)
            {
                float markerSize = UncoveredEventMarkerSize * _zoom;
                Vector2 markerCenter = row.CurvePoints[0];
                var markerRect = new Rect(markerCenter.x - markerSize / 2f, markerCenter.y - markerSize / 2f, markerSize, markerSize);
                Color markerColor = node.IsDisabled || row.IsDisabled
                    ? _colors.DisabledEventTextColor.Value
                    : _colors.TransitionColors[node.ColorIndex].Value;
                AddRoundedRectOutlineToChromeBuffer(markerRect, rowFillColor, markerColor, NodeBorderThickness * _zoom);
            }

            if (!standardBoxStyle && !isLastRow)
            {
                AddFilledRectToChromeBuffer(new Rect(node.ScreenRect.x, row.Rect.yMax - dividerThickness / 2f, node.ScreenRect.width, dividerThickness), innerOutlineColor);
            }
        }
    }

    private const int MaxCornerFanSegments = 8;
    private const int MinCornerFanSegments = 2;

    // Target on-screen arc length per corner-fan segment. A corner rounded to a ~3px radius (a large FSM
    // zoomed to fit) needs nowhere near the 8 segments a big zoomed-in corner does to still read as
    // round, and each segment is one more triangle (3 vertices) in the chrome buffer that
    // FlushChromeBufferGL then has to emit every Repaint - the dominant per-frame cost on a large graph.
    // Scaling the count to the corner's actual radius keeps small corners cheap and large ones smooth.
    private const float CornerArcTargetPixels = 3f;

    private static int CornerSegmentsForRadius(float radius)
    {
        float quarterArcLength = radius * (Mathf.PI / 2f);
        return Mathf.Clamp(Mathf.RoundToInt(quarterArcLength / CornerArcTargetPixels), MinCornerFanSegments, MaxCornerFanSegments);
    }

    // Whichever vertex buffer the chrome-gathering helpers currently append into - set to the cached
    // base buffer (_currentCache.ChromeVertexBuffer) while gathering the pseudo-node outlines and every
    // node's default appearance, and to _dynamicChromeBuffer while gathering the per-frame active/
    // selected/fade highlight overlay. Lets the same Add*ToChromeBuffer helpers feed either without a
    // target parameter threaded through all of them.
    private List<(Vector2 Position, Color Color)> _chromeTarget = null!;

    // Per-frame (never cached) buffer for the active/selected/fading nodes' highlight chrome, drawn on
    // top of the cached base mesh each Repaint. Cleared and refilled every DrawCachedGraph call and
    // emitted immediately (see FlushDynamicChromeGL) before the next call reuses it, so a single shared
    // instance is safe across the active and any pinned-ghost passes.
    private readonly List<(Vector2 Position, Color Color)> _dynamicChromeBuffer = new();

    // Whichever line vertex buffer the Emit* line helpers currently append into - set to the drawing
    // cache's LineVertexBuffer during tessellation (see DrawLineBufferGL). Mirrors _chromeTarget.
    private List<(Vector2 Position, Color Color)> _lineTarget = null!;

    private void AddLineVertex(Vector2 position, Color color) => _lineTarget.Add((position, color));

    private void AddTriangleToChromeBuffer(Vector2 a, Vector2 b, Vector2 c, Color color)
    {
        _chromeTarget.Add((a, color));
        _chromeTarget.Add((b, color));
        _chromeTarget.Add((c, color));
    }

    private void AddFilledRectToChromeBuffer(Rect rect, Color color)
    {
        var topLeft = new Vector2(rect.x, rect.y);
        var topRight = new Vector2(rect.xMax, rect.y);
        var bottomRight = new Vector2(rect.xMax, rect.yMax);
        var bottomLeft = new Vector2(rect.x, rect.yMax);
        AddTriangleToChromeBuffer(topLeft, topRight, bottomRight, color);
        AddTriangleToChromeBuffer(topLeft, bottomRight, bottomLeft, color);
    }

    // Appends a solid rounded rect to _currentCache.ChromeVertexBuffer: straight edges/center are plain flat-fill
    // triangles, and each corner is a small triangle fan - the GL/geometry equivalent of the old
    // DrawRoundedRect, which stretched a pre-baked corner-mask texture per corner instead.
    //
    // radius is always passed in by the caller rather than derived from `rect` here - callers that
    // draw several concentric or adjoining rounded rects for the same node (outer ring, title, rows)
    // must share one consistent radius (see GetNodeCornerRadius) rather than each recomputing its
    // own from its own (possibly much shorter) rect, or their curves visibly stop matching.
    //
    // roundTop/roundBottom let a caller round only the corners it actually touches - a node's title
    // band and its last transition row are each their own differently-colored rect, and only the
    // ends that meet the node's own rounded silhouette should be rounded (in that band's own color);
    // rounding all 4 corners of every band unconditionally previously left a sliver of whatever the
    // shared underlying body-fill color was showing through at the title's corners, since only the
    // last row's corners are ever supposed to be that color.
    private void AddRoundedRectToChromeBuffer(Rect rect, float radius, Color color, bool roundTop = true, bool roundBottom = true)
    {
        radius = Mathf.Min(radius, Mathf.Min(rect.width, rect.height) / 2f);
        radius = (roundTop || roundBottom) ? radius : 0f;
        float topInset = roundTop ? radius : 0f;
        float bottomInset = roundBottom ? radius : 0f;

        AddFilledRectToChromeBuffer(new Rect(rect.x + radius, rect.y, Mathf.Max(0f, rect.width - radius * 2f), rect.height), color);
        AddFilledRectToChromeBuffer(new Rect(rect.x, rect.y + topInset, radius, Mathf.Max(0f, rect.height - topInset - bottomInset)), color);
        AddFilledRectToChromeBuffer(new Rect(rect.xMax - radius, rect.y + topInset, radius, Mathf.Max(0f, rect.height - topInset - bottomInset)), color);

        if (roundTop)
        {
            AddCornerFanToChromeBuffer(new Vector2(rect.x + radius, rect.y + radius), radius, fromDegrees: 180f, color);
            AddCornerFanToChromeBuffer(new Vector2(rect.xMax - radius, rect.y + radius), radius, fromDegrees: 270f, color);
        }

        if (roundBottom)
        {
            AddCornerFanToChromeBuffer(new Vector2(rect.x + radius, rect.yMax - radius), radius, fromDegrees: 90f, color);
            AddCornerFanToChromeBuffer(new Vector2(rect.xMax - radius, rect.yMax - radius), radius, fromDegrees: 0f, color);
        }
    }

    // Fills a 90-degree arc (fromDegrees..fromDegrees+90, standard math convention: 0 = +x axis,
    // increasing counter-clockwise) around center with the given radius, as a triangle fan - the
    // corner-rounding equivalent of the old baked quarter-circle corner-mask texture draw. Screen-
    // space corner assignment: top-left is the 180-270 arc, top-right 270-360, bottom-left 90-180,
    // bottom-right 0-90 (matches the old DrawCornerMask's towardRight/towardBottom convention, just
    // parameterized by angle instead of a baked texture orientation).
    private void AddCornerFanToChromeBuffer(Vector2 center, float radius, float fromDegrees, Color color)
    {
        if (radius < 0.5f)
        {
            return;
        }

        int segments = CornerSegmentsForRadius(radius);
        for (int i = 0; i < segments; i++)
        {
            float angle0 = (fromDegrees + 90f * i / segments) * Mathf.Deg2Rad;
            float angle1 = (fromDegrees + 90f * (i + 1) / segments) * Mathf.Deg2Rad;
            Vector2 p0 = center + new Vector2(Mathf.Cos(angle0), Mathf.Sin(angle0)) * radius;
            Vector2 p1 = center + new Vector2(Mathf.Cos(angle1), Mathf.Sin(angle1)) * radius;
            AddTriangleToChromeBuffer(center, p0, p1, color);
        }
    }

    // Appends `rect` as the rounded, filled content area, with a rounded outline ring grown outward
    // around it - rather than shrinking the fill inward, so title/row bands (which are still drawn
    // flush to this same `rect` in DrawCachedGraph) never end up overlapping the border itself.
    // Global-transition pseudo-nodes have no active/selected concept of their own, so unlike a state
    // box's inner ring (see the Standard-box conditional in DrawCachedGraph) this outline always draws
    // regardless of box style - only the corner rounding itself is affected.
    private void AddRoundedRectOutlineToChromeBuffer(Rect rect, Color fillColor, Color outlineColor, float borderThickness)
    {
        var outerRect = new Rect(
            rect.x - borderThickness,
            rect.y - borderThickness,
            rect.width + borderThickness * 2f,
            rect.height + borderThickness * 2f);

        float radius = _performance.BoxStyle.Value == GraphBoxStyle.Standard ? 0f : GetScreenCornerRadius(rect);
        AddRoundedRectToChromeBuffer(outerRect, radius + borderThickness, outlineColor);
        AddRoundedRectToChromeBuffer(rect, radius, fillColor);
    }

    // Draws every triangle gathered into _currentCache.ChromeVertexBuffer this frame as a single GL batch,
    // replacing what used to be up to ~7 GUI.DrawTexture calls per rounded rect (flat fills plus a
    // baked corner-mask texture draw per corner) - this was the confirmed second-largest cost in the
    // graph overlay's Repaint path after the transition lines (see the PERF diagnostics above). Shares
    // the same material/pixel-matrix-offset approach as DrawLineBufferGL, drawn after it so chrome
    // sits on top of the lines.
    // Drawn once per HUD-free screen region (see ApplyRegionPixelMatrix for why keeping this off the
    // panels needs a real Viewport clip, not just bounds culling).
    // Pinned-but-inactive tabs (see FsmGraphOverlay.OnGUI) blend every color toward a neutral grey and
    // pull back alpha, applied here at flush time rather than baked into the gathered buffers - a pure
    // per-draw multiplier means the same cached ChromeVertexBuffer/LineDrawBuffer contents are correct
    // whether or not this particular Repaint happens to be a dimmed pass (see ChromeCacheLayoutVersion's
    // own comment on why dim isn't part of that cache's staleness key).
    private const float DimGreyBlend = 0.6f;
    private const float DimAlphaMultiplier = 0.55f;

    private static Color ApplyDim(Color color, bool dim)
    {
        if (!dim)
        {
            return color;
        }

        var grey = new Color(0.5f, 0.5f, 0.5f, color.a);
        Color blended = Color.Lerp(color, grey, DimGreyBlend);
        blended.a = color.a * DimAlphaMultiplier;
        return blended;
    }

    // Reused across every RebuildChromeMesh call (only one mesh is ever built at a time - _currentCache
    // points at whichever FsmKey is drawing) so a rebuild copies the buffer into these instead of
    // allocating fresh arrays. List.Clear keeps the backing array, so after warmup a rebuild allocates
    // nothing; SetVertices/SetColors/SetTriangles then bulk-copy them into the mesh natively.
    // Only the label mesh carries UVs (chrome and lines are untextured vertex-color geometry), so this
    // stays empty for those and is set on the mesh only when non-empty.
    private readonly List<Vector2> _meshUvScratch = new();

    private readonly List<Vector3> _meshVertsScratch = new();
    private readonly List<Color> _meshColorsScratch = new();
    private readonly List<int> _meshIndicesScratch = new();

    // Draws every triangle gathered into _currentCache.ChromeVertexBuffer this frame via a single
    // retained-mesh draw call. The mesh is rebuilt only when the gathered geometry changed
    // (ChromeBufferRevision) or the dim multiplier differs from what was baked into it - on a static
    // frame (the common case: the layout and chrome cache are both valid) neither happens and the same
    // mesh is redrawn, which is what replaces the tens of thousands of per-vertex immediate-mode calls
    // this used to issue every Repaint on a large FSM.
    private void FlushChromeBufferGL(Vector2 canvasScreenOffset, bool dim)
    {
        if (_currentCache.ChromeVertexBuffer.Count == 0)
        {
            return;
        }

        EnsureGlMaterial();
        if (_glMaterial == null)
        {
            return;
        }

        if (_currentCache.ChromeMesh == null
            || _currentCache.ChromeMeshRevision != _currentCache.ChromeBufferRevision
            || _currentCache.ChromeMeshDim != dim)
        {
            RebuildChromeMesh(_currentCache, dim);
        }

        if (_currentCache.ChromeMesh == null)
        {
            return;
        }

        // The mesh holds the same absolute screen-space positions the GL.Vertex3 path fed directly, so it
        // maps pixel-for-pixel under each region's matrix once MeshDrawMatrix cancels the camera view
        // matrix DrawMeshNow would otherwise compose in. Redrawn once per HUD-free region rather than
        // clipped once: a single viewport can only express one rect, and the whole mesh is re-submitted
        // each time because there's no cheap way to know which triangles fall in which region - that's a
        // handful of draw calls of already-uploaded geometry, against a region count that's 1 whenever
        // the panels are docked at a screen edge.
        Matrix4x4 meshMatrix = MeshDrawMatrix();
        GL.PushMatrix();

        foreach (Rect region in _graphClipRegions)
        {
            // SetPass re-applied per region rather than hoisted: it's what hands the current matrix
            // state to the shader, so a pass bound before the matrix changed wouldn't pick the new one up.
            ApplyRegionPixelMatrix(canvasScreenOffset, region);
            _glMaterial.SetPass(0);
            Graphics.DrawMeshNow(_currentCache.ChromeMesh, meshMatrix);
        }

        GL.PopMatrix();
        ResetGlViewport();
    }

    // Walks every visible label into LabelVertexBuffer as textured glyph quads, or leaves the previous
    // frame's buffer untouched when nothing it depends on has changed. Two passes over the same text:
    // every string is requested into the font atlas first, then the glyphs are read back. They cannot be
    // interleaved - a request that forces the atlas to repack invalidates the UVs of every glyph read
    // before it, which would leave part of the graph rendering slices of the wrong characters.
    private void GatherLabels(GraphLayoutCache cache, string? activeStateName, Rect visibleRect, int fontSize)
    {
        if (_dynamicFont == null || cache.NodeLayoutCache == null)
        {
            return;
        }

        bool valid = cache.LabelCacheLayoutVersion == cache.NodeLayoutVersion
            && cache.LabelCacheVisibleRect == visibleRect
            && cache.LabelCacheActiveStateName == activeStateName
            && cache.LabelCacheConfigGeneration == _performance.Generation
            && cache.LabelCacheFontSize == fontSize
            && cache.LabelCacheFontTextureVersion == _fontTextureVersion;

        if (valid)
        {
            return;
        }

        Font font = _dynamicFont;

        // Pass one: every glyph this frame needs, into the atlas.
        if (cache.GlobalPseudoNodeCache != null)
        {
            foreach (GlobalPseudoNodeLayout pseudo in cache.GlobalPseudoNodeCache)
            {
                if (pseudo.Rect.Overlaps(visibleRect))
                {
                    font.RequestCharactersInTexture(pseudo.EventName, fontSize, FontStyle.Normal);
                }
            }
        }

        foreach (NodeLayout node in cache.NodeLayoutCache.Values)
        {
            if (!node.ScreenRect.Overlaps(visibleRect))
            {
                continue;
            }

            font.RequestCharactersInTexture(node.Name, fontSize, FontStyle.Bold);

            foreach (TransitionRow row in node.Rows)
            {
                font.RequestCharactersInTexture(row.EventName, fontSize, FontStyle.Normal);
            }
        }

        // Pass two: read the (now stable) glyph metrics and UVs into quads.
        cache.LabelVertexBuffer.Clear();

        if (cache.GlobalPseudoNodeCache != null)
        {
            foreach (GlobalPseudoNodeLayout pseudo in cache.GlobalPseudoNodeCache)
            {
                if (pseudo.Rect.Overlaps(visibleRect))
                {
                    AppendLabelGlyphs(cache, pseudo.EventName, pseudo.Rect, _colors.GlobalPseudoNodeTextColor.Value, fontSize, FontStyle.Normal);
                }
            }
        }

        foreach (NodeLayout node in cache.NodeLayoutCache.Values)
        {
            if (!node.ScreenRect.Overlaps(visibleRect))
            {
                continue;
            }

            bool nodeIsActive = !node.IsDisabled && activeStateName != null && node.Name == activeStateName;
            Color titleColor = node.IsDisabled
                ? _colors.DisabledTitleTextColor.Value
                : nodeIsActive ? _colors.ActiveTitleTextColor.Value : Color.white;
            Color eventColor = node.IsDisabled
                ? _colors.DisabledEventTextColor.Value
                : _colors.TransitionColors[node.ColorIndex].Value;

            AppendLabelGlyphs(cache, node.Name, node.TitleRect, titleColor, fontSize, FontStyle.Bold);

            foreach (TransitionRow row in node.Rows)
            {
                // A row with no target keeps its marker at its trailing edge (see GatherNodeChrome), so its
                // name centers in what's left of the row instead of running under the marker.
                Rect labelRect = row.Rect;
                if (!row.HasTarget)
                {
                    labelRect.width = Mathf.Max(0f, labelRect.width - UncoveredEventMarkerReserve());
                }

                AppendLabelGlyphs(cache, row.EventName, labelRect, eventColor, fontSize, FontStyle.Normal);
            }
        }

        cache.LabelBufferRevision++;
        cache.LabelCacheLayoutVersion = cache.NodeLayoutVersion;
        cache.LabelCacheVisibleRect = visibleRect;
        cache.LabelCacheActiveStateName = activeStateName;
        cache.LabelCacheConfigGeneration = _performance.Generation;
        cache.LabelCacheFontSize = fontSize;
        cache.LabelCacheFontTextureVersion = _fontTextureVersion;
    }

    // One string, centered in its rect, as six vertices per glyph. Matches what the GUIStyles it replaces
    // asked for: MiddleCenter alignment, no word wrap, and clipping to the rect - here by dropping any
    // glyph that would fall outside it rather than splitting one, which is invisible at these sizes since
    // a clipped label is already unreadable at the point it starts losing characters.
    private void AppendLabelGlyphs(GraphLayoutCache cache, string text, Rect rect, Color color, int fontSize, FontStyle style)
    {
        if (_dynamicFont == null || string.IsNullOrEmpty(text))
        {
            return;
        }

        Font font = _dynamicFont;

        float width = 0f;
        for (int i = 0; i < text.Length; i++)
        {
            if (font.GetCharacterInfo(text[i], out CharacterInfo measured, fontSize, style))
            {
                width += measured.advance;
            }
        }

        // Baseline from the font's own ascent scaled to the requested size, rather than a fraction of the
        // rect: it keeps text sitting on a consistent line whatever the row height, which is what makes a
        // node's title and its transition rows read as the same typographic grid.
        float ascent = font.ascent * fontSize / (float)Mathf.Max(1, font.fontSize);
        float penX = rect.x + ((rect.width - width) * 0.5f);
        float baselineY = rect.y + ((rect.height + ascent) * 0.5f);

        for (int i = 0; i < text.Length; i++)
        {
            if (!font.GetCharacterInfo(text[i], out CharacterInfo glyph, fontSize, style))
            {
                continue;
            }

            float left = penX + glyph.minX;
            float right = penX + glyph.maxX;

            // Screen space here is y-down (the same convention the chrome geometry uses), while the
            // glyph's own minY/maxY are measured upward from the baseline - hence the subtraction.
            float top = baselineY - glyph.maxY;
            float bottom = baselineY - glyph.minY;

            if (left >= rect.xMin && right <= rect.xMax)
            {
                var topLeft = new Vector2(left, top);
                var topRight = new Vector2(right, top);
                var bottomRight = new Vector2(right, bottom);
                var bottomLeft = new Vector2(left, bottom);

                cache.LabelVertexBuffer.Add((topLeft, glyph.uvTopLeft, color));
                cache.LabelVertexBuffer.Add((topRight, glyph.uvTopRight, color));
                cache.LabelVertexBuffer.Add((bottomRight, glyph.uvBottomRight, color));

                cache.LabelVertexBuffer.Add((topLeft, glyph.uvTopLeft, color));
                cache.LabelVertexBuffer.Add((bottomRight, glyph.uvBottomRight, color));
                cache.LabelVertexBuffer.Add((bottomLeft, glyph.uvBottomLeft, color));
            }

            penX += glyph.advance;
        }
    }

    // Draws the cached glyph mesh with the font's own material, once per HUD-free region, exactly as the
    // chrome mesh is drawn. The font material samples the atlas alpha and multiplies it by the vertex
    // color, so per-label colors ride in the mesh rather than needing a material or draw call each.
    private void FlushLabelBufferGL(Vector2 canvasScreenOffset, bool dim)
    {
        if (_dynamicFont == null || _currentCache.LabelVertexBuffer.Count == 0)
        {
            return;
        }

        Material? fontMaterial = _dynamicFont.material;
        if (fontMaterial == null)
        {
            return;
        }

        if (_currentCache.LabelMesh == null
            || _currentCache.LabelMeshRevision != _currentCache.LabelBufferRevision
            || _currentCache.LabelMeshDim != dim)
        {
            RebuildLabelMesh(_currentCache, dim);
        }

        if (_currentCache.LabelMesh == null)
        {
            return;
        }

        Matrix4x4 meshMatrix = MeshDrawMatrix();
        GL.PushMatrix();

        foreach (Rect region in _graphClipRegions)
        {
            ApplyRegionPixelMatrix(canvasScreenOffset, region);
            fontMaterial.SetPass(0);
            Graphics.DrawMeshNow(_currentCache.LabelMesh, meshMatrix);
        }

        GL.PopMatrix();
        ResetGlViewport();
    }

    // Same shape as RebuildChromeMesh, with UVs added - see that method for why the index buffer is just
    // the identity sequence and why the dim multiplier is baked into the vertex colors here.
    private void RebuildLabelMesh(GraphLayoutCache cache, bool dim)
    {
        List<(Vector2 Position, Vector2 Uv, Color Color)> buffer = cache.LabelVertexBuffer;
        int count = buffer.Count;

        _meshVertsScratch.Clear();
        _meshColorsScratch.Clear();
        _meshUvScratch.Clear();
        for (int i = 0; i < count; i++)
        {
            (Vector2 position, Vector2 uv, Color color) = buffer[i];
            _meshVertsScratch.Add(new Vector3(position.x, position.y, 0f));
            _meshUvScratch.Add(uv);
            _meshColorsScratch.Add(ApplyDim(color, dim));
        }

        while (_meshIndicesScratch.Count < count)
        {
            _meshIndicesScratch.Add(_meshIndicesScratch.Count);
        }

        if (_meshIndicesScratch.Count > count)
        {
            _meshIndicesScratch.RemoveRange(count, _meshIndicesScratch.Count - count);
        }

        if (cache.LabelMesh == null)
        {
            cache.LabelMesh = new Mesh { hideFlags = HideFlags.HideAndDontSave };
            cache.LabelMesh.MarkDynamic();
            LeakCounters.GraphMeshesCreated++;
        }

        Mesh mesh = cache.LabelMesh;
        mesh.Clear();
#if !NET35
        mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
#endif
        mesh.SetVertices(_meshVertsScratch);
        mesh.SetUVs(0, _meshUvScratch);
        mesh.SetColors(_meshColorsScratch);
        mesh.SetTriangles(_meshIndicesScratch, 0);

        cache.LabelMeshRevision = cache.LabelBufferRevision;
        cache.LabelMeshDim = dim;
    }

    // Copies the gathered ChromeVertexBuffer (a flat triangle list, 3 vertices per triangle in draw
    // order, so its index buffer is just the identity sequence) into the cache's retained Mesh, baking
    // the dim multiplier into the vertex colors. UInt32 indices so a very large FSM can exceed the
    // 65535-vertex 16-bit limit; MarkDynamic since it's re-uploaded whenever the chrome changes.
    private void RebuildChromeMesh(GraphLayoutCache cache, bool dim)
    {
        List<(Vector2 Position, Color Color)> buffer = cache.ChromeVertexBuffer;
        int count = buffer.Count;

        _meshVertsScratch.Clear();
        _meshColorsScratch.Clear();
        for (int i = 0; i < count; i++)
        {
            (Vector2 position, Color color) = buffer[i];
            _meshVertsScratch.Add(new Vector3(position.x, position.y, 0f));
            _meshColorsScratch.Add(ApplyDim(color, dim));
        }

        while (_meshIndicesScratch.Count < count)
        {
            _meshIndicesScratch.Add(_meshIndicesScratch.Count);
        }

        if (_meshIndicesScratch.Count > count)
        {
            _meshIndicesScratch.RemoveRange(count, _meshIndicesScratch.Count - count);
        }

        if (cache.ChromeMesh == null)
        {
            cache.ChromeMesh = new Mesh { hideFlags = HideFlags.HideAndDontSave };
            cache.ChromeMesh.MarkDynamic();
            LeakCounters.GraphMeshesCreated++;
        }

        Mesh mesh = cache.ChromeMesh;
        mesh.Clear();
#if !NET35
        // 32-bit indices so a very large FSM can exceed the 65535-vertex 16-bit default. Mesh.indexFormat
        // is a 2017.3+ addition absent from the older Unity the HK1221 (net35) build targets; there the
        // mesh keeps the 16-bit default, a ceiling the viewport-culled chrome buffer has stayed well
        // under in practice (peak observed ~44k on a 164-state boss FSM).
        mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
#endif
        mesh.SetVertices(_meshVertsScratch);
        mesh.SetColors(_meshColorsScratch);
        mesh.SetTriangles(_meshIndicesScratch, 0);

        cache.ChromeMeshRevision = cache.ChromeBufferRevision;
        cache.ChromeMeshDim = dim;
    }

    // Draws the per-frame active/selected/fade highlight overlay (_dynamicChromeBuffer) as an immediate-
    // mode GL triangle batch on top of the cached base chrome mesh. Small (only highlighted nodes) and
    // rebuilt every frame, so immediate mode fits it better than a retained mesh would. GL.Color is
    // deduped per color run - a node's rings/title/rows are long same-color spans - exactly as the base
    // mesh bakes its own colors.
    private void FlushDynamicChromeGL(Vector2 canvasScreenOffset, bool dim)
    {
        if (_dynamicChromeBuffer.Count == 0)
        {
            return;
        }

        EnsureGlMaterial();
        if (_glMaterial == null)
        {
            return;
        }

        GL.PushMatrix();

        // Re-issued per HUD-free region, like the mesh batches - affordable here for the same reason
        // this batch stays immediate-mode at all: it only ever covers the handful of highlighted nodes.
        foreach (Rect region in _graphClipRegions)
        {
            ApplyRegionPixelMatrix(canvasScreenOffset, region);
            _glMaterial.SetPass(0);

            GL.Begin(GL.TRIANGLES);
            bool hasColor = false;
            Color lastColor = default;
            foreach ((Vector2 position, Color color) in _dynamicChromeBuffer)
            {
                if (!hasColor || color != lastColor)
                {
                    GL.Color(ApplyDim(color, dim));
                    lastColor = color;
                    hasColor = true;
                }

                GL.Vertex3(position.x, position.y, 0f);
            }
            GL.End();
        }

        GL.PopMatrix();
        ResetGlViewport();
    }

    // Object matrix for Graphics.DrawMeshNow. Immediate-mode GL.Vertex3 goes through the modelview that
    // GL.LoadPixelMatrix leaves as identity, but DrawMeshNow composes the rendering camera's view matrix
    // in on top of it, which lands the mesh a fixed screen distance from where the same vertices land in
    // immediate mode. Passing that view matrix's inverse as the object matrix cancels it exactly, leaving
    // only the pixel projection. Camera.current is whatever camera is mid-render when OnGUI runs, so it
    // can legitimately be null (nothing to cancel) and can differ between scenes - the correction has to
    // be read per draw rather than cached.
    private static Matrix4x4 MeshDrawMatrix()
    {
        Camera? current = Camera.current;
        return current == null ? Matrix4x4.identity : current.worldToCameraMatrix.inverse;
    }

    // Restricts subsequent GL drawing to one HUD-free screen region, mapped pixel-for-pixel. Bounds-
    // culling individual shapes at gather time can't do this job: it only skips shapes ENTIRELY outside
    // the region, and a transition curve or node straddling a panel's edge would still have the portion
    // over the panel rendered, since raw GL bypasses Unity's GUIClip stack entirely (unlike GUI.Label/
    // GUI.DrawTexture, which GUI.BeginGroup clips). A real Viewport is the closest thing to a scissor
    // rect available here: narrowing GL.Viewport alone would just squash everything into the smaller
    // area (per Unity's own docs on GL.Viewport), so LoadPixelMatrix's bounds are narrowed to exactly
    // match it - the visible portion still maps pixel-for-pixel, while anything outside the region falls
    // outside the projection's NDC range and is discarded by ordinary GPU clipping instead of being
    // stretched into view.
    //
    // GL.Viewport's rect is bottom-up, unlike the top-left-origin screen rects everything else here uses.
    // Viewport is also global GL state, not part of the PushMatrix/PopMatrix stack the callers wrap this
    // in - each must pair its final call with ResetGlViewport, or every other GL consumer this frame
    // (and into the next) would inherit whichever narrowed viewport was left set.
    private static void ApplyRegionPixelMatrix(Vector2 canvasScreenOffset, Rect region)
    {
        GL.Viewport(new Rect(region.x, Screen.height - region.yMax, region.width, region.height));
        GL.LoadPixelMatrix(
            region.xMin - canvasScreenOffset.x,
            region.xMax - canvasScreenOffset.x,
            region.yMax - canvasScreenOffset.y,
            region.yMin - canvasScreenOffset.y);
    }

    private static void ResetGlViewport()
    {
        GL.Viewport(new Rect(0f, 0f, Screen.width, Screen.height));
    }

    // Lazily creates the unlit, vertex-colored material every GL batch (lines and chrome alike) is
    // drawn through - built from a shader that ships with every Unity player (no new asset/package
    // dependency), same lazy-init + Shutdown-teardown pattern as the rest of this class's cached
    // resources.
    private void EnsureGlMaterial()
    {
        if (_glMaterial != null || _glMaterialFailed)
        {
            return;
        }

        Shader? shader = Shader.Find("Hidden/Internal-Colored");
        if (shader == null)
        {
            _glMaterialFailed = true;
            _logger.LogError("[FsmMaster] Graph overlay: built-in shader \"Hidden/Internal-Colored\" was not found - transition lines will not render.");
            return;
        }

        _glMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
        _glMaterial.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
        _glMaterial.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
        _glMaterial.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
        _glMaterial.SetInt("_ZWrite", 0);
    }

    // Draws every polyline gathered into _currentCache.LineDrawBuffer this frame as a single GL batch, replacing
    // what used to be one GUI.DrawTexture call per bezier segment (up to MaxBezierSegments per edge,
    // plus 2 more per arrowhead) - this was the confirmed dominant cost in the graph overlay's
    // Repaint path (see the PERF diagnostics above). GL.LoadPixelMatrix maps GL vertex coordinates
    // onto the same top-left-origin, y-down pixel convention GUI uses, but unlike GUI.Label/
    // GUI.DrawTexture calls made inside the caller's GUI.BeginGroup, raw GL isn't subject to Unity's
    // GUIClip stack, so it never picks up that group's screen-space offset on its own - canvasScreenOffset
    // (the group's own Rect.position) has to be folded into the matrix here instead, or every line
    // renders shifted from the nodes by that offset (this was the reported "lines never line up with
    // the nodes" bug: constant in screen pixels, so more noticeable relative to small zoomed-out nodes
    // and easy to mistake for "fixed by zooming in" when large zoomed-in nodes happen to still overlap it).
    // Drawn once per HUD-free screen region (see ApplyRegionPixelMatrix for why keeping this off the
    // panels needs a real Viewport clip, not just bounds culling).
    // Reused identity index buffer for the line mesh - like the chrome mesh's, but kept as an int[] since
    // MeshTopology (Lines vs Triangles) is chosen per style and only Mesh.SetIndices takes a topology.
    private int[] _lineIndexArray = ArrayPolyfill.Empty<int>();

    private void DrawLineBufferGL(Vector2 canvasScreenOffset, bool dim, string? activeStateName, Rect visibleRect, bool dragPreviewActive)
    {
        if (_currentCache.LineDrawBuffer.Count == 0)
        {
            return;
        }

        EnsureGlMaterial();
        if (_glMaterial == null)
        {
            return;
        }

        GraphLineStyle style = _performance.LineStyle.Value;

        // Re-tessellate the polylines into LineVertexBuffer only when an input their geometry/color
        // depends on has changed since the mesh was last built - mirrors chromeCacheValid. Lines DO
        // depend on the active/selected state (active-state lines draw thicker/cyan, a selected state's
        // get an outline) and on the line style, so those are part of the key. dim is deliberately NOT:
        // like the chrome mesh, the raw color is stored here and the dim multiplier is baked in at mesh-
        // build time (RebuildLineMesh), so a pinned-ghost pass only rebuilds the mesh, not this buffer.
        // A drag-preview line tracks the mouse every frame, so its presence (now or last frame) forces a
        // rebuild until the drag ends.
        bool lineCacheValid = _currentCache.LineMesh != null
            && _currentCache.LineCacheLayoutVersion == _currentCache.NodeLayoutVersion
            && _currentCache.LineCacheVisibleRect == visibleRect
            && _currentCache.LineCacheActiveStateName == activeStateName
            && _currentCache.LineCacheSelectedStateName == _selectedStateName
            && _currentCache.LineCacheStyle == style
            && _currentCache.LineCacheConfigGeneration == _performance.Generation
            && !dragPreviewActive
            && !_currentCache.LineCacheDragPreview;

        if (!lineCacheValid)
        {
            _currentCache.LineVertexBuffer.Clear();
            _lineTarget = _currentCache.LineVertexBuffer;

            // Line detail level is a persistent, always-applied config choice (see
            // FsmGraphPerformanceConfig). Thin/Straight ignore each line's own Thickness (a plain line
            // list has no per-vertex width); Straight also skips the arrowhead and the curve itself,
            // drawing only the transition's real source/target anchors - points[0]/points[^1] of the
            // cached bezier polyline are always those true endpoints (see SampleBezierCurve). Raw colors
            // are stored; dim is applied when the mesh is built.
            switch (style)
            {
                case GraphLineStyle.Straight:
                    foreach ((Vector2[] points, Color color, _, _, _) in _currentCache.LineDrawBuffer)
                    {
                        if (points.Length >= 2)
                        {
                            EmitThinSegment(points[0], points[points.Length - 1], color);
                        }
                    }

                    break;

                case GraphLineStyle.Thin:
                    foreach ((Vector2[] points, Color color, _, float baseArrowLength, float baseOutlineMargin) in _currentCache.LineDrawBuffer)
                    {
                        EmitThinPolyline(points, color, baseArrowLength * _zoom, baseOutlineMargin * _zoom);
                    }

                    break;

                default:
                    foreach ((Vector2[] points, Color color, float baseThickness, float baseArrowLength, float baseOutlineMargin) in _currentCache.LineDrawBuffer)
                    {
                        EmitThickPolyline(points, color, baseThickness * _zoom, baseArrowLength * _zoom, baseOutlineMargin * _zoom);
                    }

                    break;
            }

            _currentCache.LineBufferRevision++;
            _currentCache.LineCacheLayoutVersion = _currentCache.NodeLayoutVersion;
            _currentCache.LineCacheVisibleRect = visibleRect;
            _currentCache.LineCacheActiveStateName = activeStateName;
            _currentCache.LineCacheSelectedStateName = _selectedStateName;
            _currentCache.LineCacheStyle = style;
            _currentCache.LineCacheConfigGeneration = _performance.Generation;
            _currentCache.LineCacheDragPreview = dragPreviewActive;
        }

        if (_currentCache.LineVertexBuffer.Count == 0)
        {
            return;
        }

        // Thick fills triangles (soft-edged quads); Thin/Straight are a plain GL line list.
        bool triangles = style == GraphLineStyle.Thick;

        if (_currentCache.LineMesh == null
            || _currentCache.LineMeshRevision != _currentCache.LineBufferRevision
            || _currentCache.LineMeshDim != dim
            || _currentCache.LineMeshTriangles != triangles)
        {
            RebuildLineMesh(_currentCache, triangles, dim);
        }

        if (_currentCache.LineMesh == null)
        {
            return;
        }

        Matrix4x4 meshMatrix = MeshDrawMatrix();
        GL.PushMatrix();

        foreach (Rect region in _graphClipRegions)
        {
            ApplyRegionPixelMatrix(canvasScreenOffset, region);
            _glMaterial.SetPass(0);
            Graphics.DrawMeshNow(_currentCache.LineMesh, meshMatrix);
        }

        GL.PopMatrix();
        ResetGlViewport();
    }

    // Copies the tessellated LineVertexBuffer into the cache's retained line mesh, baking in the dim
    // multiplier and using the topology the current style needs. Mirrors RebuildChromeMesh; the index
    // buffer is the identity sequence (Lines topology reads it as vertex pairs, Triangles as triples).
    private void RebuildLineMesh(GraphLayoutCache cache, bool triangles, bool dim)
    {
        List<(Vector2 Position, Color Color)> buffer = cache.LineVertexBuffer;
        int count = buffer.Count;

        _meshVertsScratch.Clear();
        _meshColorsScratch.Clear();
        for (int i = 0; i < count; i++)
        {
            (Vector2 position, Color color) = buffer[i];
            _meshVertsScratch.Add(new Vector3(position.x, position.y, 0f));
            _meshColorsScratch.Add(ApplyDim(color, dim));
        }

        if (_lineIndexArray.Length != count)
        {
            _lineIndexArray = new int[count];
            for (int i = 0; i < count; i++)
            {
                _lineIndexArray[i] = i;
            }
        }

        if (cache.LineMesh == null)
        {
            cache.LineMesh = new Mesh { hideFlags = HideFlags.HideAndDontSave };
            cache.LineMesh.MarkDynamic();
            LeakCounters.GraphMeshesCreated++;
        }

        Mesh mesh = cache.LineMesh;
        mesh.Clear();
#if !NET35
        mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
#endif
        mesh.SetVertices(_meshVertsScratch);
        mesh.SetColors(_meshColorsScratch);
        mesh.SetIndices(_lineIndexArray, triangles ? MeshTopology.Triangles : MeshTopology.Lines, 0);

        cache.LineMeshRevision = cache.LineBufferRevision;
        cache.LineMeshDim = dim;
        cache.LineMeshTriangles = triangles;
    }

    // Base screen-space arrowhead size at the default TransitionLineThickness (scaled by zoom like
    // every other on-screen length constant here - see BezierControlOffset) rather than derived from
    // the distance between the curve's last two sampled points: that distance is only
    // ~BezierTargetSegmentLength (14 world units) to begin with, and the old "0.15 of that" arrowhead
    // worked out to just a couple of screen pixels - visually indistinguishable from the line itself.
    // Direction still comes from those two points (the curve's approach tangent). Actual arrow length
    // scales with each line's own thickness (see EmitThinArrowhead/EmitThickArrowhead) so the active
    // state's thicker transitions get a proportionally bigger arrowhead to match.
    private const float ArrowheadLength = 14f;

    // How far back along the curve (in screen pixels, at the arrowhead's own zoom/thickness-scaled
    // size - see ArrowheadLength) to read the angle from, expressed as a multiple of that size rather
    // than a fixed number of sampled points. A fixed segment count was wrong: SampleBezierCurve only
    // targets ~BezierTargetSegmentLength per segment on average, and actually clamps the segment
    // count to [MinBezierSegments, MaxBezierSegments] - outside that window a curve's real per-segment
    // screen length drifts well away from the target (shorter when a small, zoomed-out curve still
    // gets the minimum segment count; longer when a large, zoomed-in curve is capped at the maximum).
    // A fixed segment count back therefore covered a wildly different on-screen distance depending on
    // zoom. Walking back by a fixed *distance* instead (see WalkBackAlongPolyline) keeps the angle's
    // sample window - and so the arrowhead's apparent shape - consistent at any zoom level.
    private const float ArrowheadAngleLookbackFactor = 0.6f;

    // Half-angle of each arrowhead wing off the approach direction - shared by EmitThinArrowhead,
    // EmitThickArrowhead, and the line-trim distance below, so all three agree on the same triangle
    // shape rather than the wing rotation being a magic number duplicated in two places.
    private const float ArrowheadWingAngleDegrees = 25f;

    // How far back from the tip the arrowhead triangle's own base (the line between its two wing
    // points) sits, as a fraction of ArrowheadLength - cos(wing angle) because the wings are
    // ArrowheadLength away from the tip but rotated off the centerline. Used to trim the filled
    // polyline's endpoint back to that base (see EmitThickPolyline) so its flat, full-thickness cap
    // doesn't poke out past the arrowhead's pointed tip, which is narrower than the line at that point.
    private static readonly float ArrowheadBackTrimFactor = Mathf.Cos(ArrowheadWingAngleDegrees * Mathf.Deg2Rad);

    // Walks backward from the curve's endpoint along its sampled points, accumulating on-screen
    // distance, and returns the point `distance` back (interpolated between the two samples straddling
    // it) - or the curve's start if the whole curve is shorter than `distance`.
    private static Vector2 WalkBackAlongPolyline(Vector2[] points, float distance)
    {
        float remaining = distance;
        for (int i = points.Length - 2; i >= 0; i--)
        {
            float segmentLength = Vector2.Distance(points[i], points[i + 1]);
            if (segmentLength >= remaining)
            {
                return Vector2.Lerp(points[i + 1], points[i], remaining / segmentLength);
            }

            remaining -= segmentLength;
        }

        return points[0];
    }

    // Same backward walk as WalkBackAlongPolyline, but returns the whole shortened polyline rather
    // than a single point - used to hold the filled line (EmitThickPolyline) back from the curve's
    // true endpoint so it doesn't draw underneath/past the arrowhead's pointed tip (see
    // ArrowheadBackTrimFactor). Only the trailing points beyond the cut are dropped; everything before
    // it is untouched.
    private static Vector2[] TrimPolylineEnd(Vector2[] points, float distance)
    {
        float remaining = distance;
        for (int i = points.Length - 1; i > 0; i--)
        {
            float segmentLength = Vector2.Distance(points[i - 1], points[i]);
            if (segmentLength >= remaining)
            {
                var trimmed = new Vector2[i + 1];
                System.Array.Copy(points, trimmed, i);
                trimmed[i] = Vector2.Lerp(points[i], points[i - 1], remaining / segmentLength);
                return trimmed;
            }

            remaining -= segmentLength;
        }

        return new[] { points[0] };
    }

    // Plain 1px hard-edged GL.LINES, used when the selection UI is hidden - no thickness or
    // antialiasing control on the line itself, matching the more minimal look of that mode. Only
    // arrowLength is used (for the arrowhead) - the line itself has no per-vertex width control.
    private void EmitThinPolyline(Vector2[] points, Color color, float arrowLength, float outlineMargin)
    {
        for (int i = 0; i < points.Length - 1; i++)
        {
            EmitThinSegment(points[i], points[i + 1], color);
        }

        if (points.Length >= 2)
        {
            EmitThinArrowhead(points, color, arrowLength, outlineMargin);
        }
    }

    private void EmitThinSegment(Vector2 from, Vector2 to, Color color)
    {
        AddLineVertex(from, color);
        AddLineVertex(to, color);
    }

    // GL.LINES can't fill a shape, so this draws the outline of the same triangle EmitThickArrowhead
    // fills solid (see below) - closing the third edge between the two wing tips reads as a proper
    // arrowhead rather than the old open two-stroke chevron.
    private void EmitThinArrowhead(Vector2[] points, Color color, float arrowLength, float outlineMargin)
    {
        Vector2 to = points[points.Length - 1];
        Vector2 from = WalkBackAlongPolyline(points, arrowLength * ArrowheadAngleLookbackFactor);

        Vector2 approachDirection = to - from;
        if (approachDirection.sqrMagnitude < 0.0001f)
        {
            return;
        }

        Vector3 backDirection = (Vector3)(-approachDirection.normalized) * arrowLength;
        Vector2 left = to + (Vector2)(Quaternion.Euler(0f, 0f, ArrowheadWingAngleDegrees) * backDirection);
        Vector2 right = to + (Vector2)(Quaternion.Euler(0f, 0f, -ArrowheadWingAngleDegrees) * backDirection);

        if (outlineMargin > 0f)
        {
            PushTriangleOutward(ref to, ref left, ref right, outlineMargin);
        }

        EmitThinSegment(to, left, color);
        EmitThinSegment(to, right, color);
        EmitThinSegment(left, right, color);
    }

    // Pushes each of a triangle's 3 vertices outward from the triangle's own centroid by a constant
    // distance - a cheap approximation of a uniform polygon outline/dilate. Exact per-edge offsetting
    // (a true Minkowski-sum outline) would need per-edge normals and re-intersecting adjacent edges;
    // this is simpler and, for the arrowhead's fairly regular triangle shape, reads as a consistent
    // border rather than the lopsided wedge that grows only at the tip or only at the back.
    private static void PushTriangleOutward(ref Vector2 a, ref Vector2 b, ref Vector2 c, float margin)
    {
        Vector2 centroid = (a + b + c) / 3f;
        a += DirectionFrom(centroid, a) * margin;
        b += DirectionFrom(centroid, b) * margin;
        c += DirectionFrom(centroid, c) * margin;

        static Vector2 DirectionFrom(Vector2 from, Vector2 to)
        {
            Vector2 delta = to - from;
            return delta.sqrMagnitude < 0.0001f ? Vector2.zero : delta.normalized;
        }
    }

    private const float LineAntiAliasWidth = 1.5f;

    // Samples a cached cubic-Bezier polyline as a series of straight segments (IMGUI/GL have no
    // native curve primitive), then caps it with an arrowhead oriented to the final segment's
    // direction so the head reads correctly on a curve rather than pointing along the start-to-end
    // straight line - same approach the old DrawBezierArrow used, now emitting GL triangles instead
    // of issuing a GUI.DrawTexture call per segment.
    private void EmitThickPolyline(Vector2[] points, Color color, float thickness, float arrowLength, float outlineMargin)
    {
        if (points.Length < 2)
        {
            return;
        }

        // Held back from the curve's true endpoint by the arrowhead's own base distance (see
        // ArrowheadBackTrimFactor), plus outlineMargin so the shaft still recedes far enough to stay
        // hidden behind the outline pass's own arrowhead, which is pushed out (see PushTriangleOutward)
        // rather than lengthened, but still grows slightly past the original base plane in the process.
        Vector2[] trimmedPoints = TrimPolylineEnd(points, arrowLength * ArrowheadBackTrimFactor + outlineMargin);

        for (int i = 0; i < trimmedPoints.Length - 1; i++)
        {
            EmitThickSegment(trimmedPoints[i], trimmedPoints[i + 1], color, thickness);
        }

        EmitThickArrowhead(points, color, arrowLength, outlineMargin);
    }

    // A single solid filled triangle (apex at the curve's endpoint, base spanning the two wing
    // points) rather than the old two-stroke open chevron - much more readable as a direction
    // indicator at a glance. Emitted as three plain vertices directly into the caller's already-open
    // GL.Begin(GL.TRIANGLES) block (see DrawLineBufferGL), the same way EmitThickSegment's quads are.
    // arrowLength is passed in explicitly (already zoom-scaled by the caller) rather than derived from
    // thickness here, so a wider line can still be given an arrowhead sized off its underlying
    // transition's own thickness - see the ArrowLength field comment on _currentCache.LineDrawBuffer. outlineMargin
    // (zero for every ordinary arrowhead) pushes all 3 vertices outward from the triangle's own
    // centroid by a constant distance for the selected-state outline pass - see PushTriangleOutward.
    private void EmitThickArrowhead(Vector2[] points, Color color, float arrowLength, float outlineMargin)
    {
        Vector2 to = points[points.Length - 1];
        Vector2 from = WalkBackAlongPolyline(points, arrowLength * ArrowheadAngleLookbackFactor);

        Vector2 approachDirection = to - from;
        if (approachDirection.sqrMagnitude < 0.0001f)
        {
            return;
        }

        Vector3 backDirection = (Vector3)(-approachDirection.normalized) * arrowLength;
        Vector2 left = to + (Vector2)(Quaternion.Euler(0f, 0f, ArrowheadWingAngleDegrees) * backDirection);
        Vector2 right = to + (Vector2)(Quaternion.Euler(0f, 0f, -ArrowheadWingAngleDegrees) * backDirection);

        if (outlineMargin > 0f)
        {
            PushTriangleOutward(ref to, ref left, ref right, outlineMargin);
        }

        AddLineVertex(to, color);
        AddLineVertex(left, color);
        AddLineVertex(right, color);
    }

    // One thickness-wide solid quad down the segment's length, flanked by two slightly wider quads
    // whose outer edge fades to zero alpha - the GL/vertex-color equivalent of the soft-edged
    // _lineMaskTexture the old GUI.DrawTexture-based DrawLine stretched across a line's thickness.
    // Hidden/Internal-Colored interpolates per-vertex color (including alpha) linearly across each
    // triangle, so the fade needs no texture, just the right vertex colors.
    private void EmitThickSegment(Vector2 from, Vector2 to, Color color, float thickness)
    {
        Vector2 direction = to - from;
        float length = direction.magnitude;
        if (length < 0.01f)
        {
            return;
        }

        Vector2 normal = new Vector2(-direction.y, direction.x) / length;
        Vector2 halfInner = normal * (thickness / 2f);
        Vector2 halfOuter = normal * (thickness / 2f + LineAntiAliasWidth);
        Color transparent = new Color(color.r, color.g, color.b, 0f);

        EmitQuad(from - halfInner, from + halfInner, to + halfInner, to - halfInner, color, color, color, color);
        EmitQuad(from + halfInner, from + halfOuter, to + halfOuter, to + halfInner, color, transparent, transparent, color);
        EmitQuad(from - halfOuter, from - halfInner, to - halfInner, to - halfOuter, transparent, color, color, transparent);
    }

    // Emits a quad (a-b-c-d in order around the perimeter) as two GL triangles, one vertex color per
    // corner - used both for the solid inner band and the soft-edge bands of EmitThickSegment.
    private void EmitQuad(Vector2 a, Vector2 b, Vector2 c, Vector2 d, Color colorA, Color colorB, Color colorC, Color colorD)
    {
        AddLineVertex(a, colorA);
        AddLineVertex(b, colorB);
        AddLineVertex(c, colorC);

        AddLineVertex(a, colorA);
        AddLineVertex(c, colorC);
        AddLineVertex(d, colorD);
    }

    private sealed class NodeLayout
    {
        public string Name = "";
        public Rect ScreenRect;
        public Rect TitleRect;
        public Color FillColor;
        public int ColorIndex;
        public bool IsDisabled;
        public List<TransitionRow> Rows = new();
    }

    private readonly struct TransitionRow
    {
        public readonly string ToState;
        public readonly string EventName;
        public readonly Rect Rect;
        public readonly Vector2[] CurvePoints;
        public readonly Rect CurveBounds;
        public readonly bool IsDisabled;

        // False for a row with nothing to draw a line to: an event this state's actions name that no
        // transition here catches (see BuildUncoveredNamedEvents), or - already possible before those
        // existed - a real transition whose ToState names no state in this FSM. Both get the hollow marker
        // instead of a curve and arrowhead, and neither has a transition for a right-click/drag to act on.
        public readonly bool HasTarget;

        public TransitionRow(string toState, string eventName, Rect rect, Vector2[] curvePoints, Rect curveBounds, bool isDisabled, bool hasTarget)
        {
            ToState = toState;
            EventName = eventName;
            Rect = rect;
            CurvePoints = curvePoints;
            CurveBounds = curveBounds;
            IsDisabled = isDisabled;
            HasTarget = hasTarget;
        }

        // Shifts CurvePoints in place (mutating the existing array's elements, not allocating a new
        // one) and returns a new struct value reusing that same array reference - see
        // FsmGraphOverlay.TranslateNodeLayoutCache, the only caller.
        public TransitionRow Translated(Vector2 delta)
        {
            for (int i = 0; i < CurvePoints.Length; i++)
            {
                CurvePoints[i] += delta;
            }

            return new TransitionRow(ToState, EventName, Translate(Rect, delta), CurvePoints, Translate(CurveBounds, delta), IsDisabled, HasTarget);
        }
    }

    private readonly struct GlobalPseudoNodeLayout
    {
        public readonly string EventName;
        public readonly Rect Rect;

        // Precomputed 2-point polyline for the GL line batch (see DrawLineBufferGL) - built once here
        // at layout-cache-build time rather than allocated fresh every Repaint frame.
        public readonly Vector2[] ArrowPoints;
        public readonly bool IsDisabled;

        public GlobalPseudoNodeLayout(string eventName, Rect rect, Vector2 arrowFrom, Vector2 arrowTo, bool isDisabled)
        {
            EventName = eventName;
            Rect = rect;
            ArrowPoints = new[] { arrowFrom, arrowTo };
            IsDisabled = isDisabled;
        }

        private GlobalPseudoNodeLayout(string eventName, Rect rect, Vector2[] arrowPoints, bool isDisabled)
        {
            EventName = eventName;
            Rect = rect;
            ArrowPoints = arrowPoints;
            IsDisabled = isDisabled;
        }

        // Shifts ArrowPoints in place (mutating the existing array's elements, not allocating a new
        // one) and returns a new struct value reusing that same array reference - see
        // FsmGraphOverlay.TranslateNodeLayoutCache, the only caller.
        public GlobalPseudoNodeLayout Translated(Vector2 delta)
        {
            for (int i = 0; i < ArrowPoints.Length; i++)
            {
                ArrowPoints[i] += delta;
            }

            return new GlobalPseudoNodeLayout(EventName, Translate(Rect, delta), ArrowPoints, IsDisabled);
        }
    }

    // Endpoint drag-to-rebind state, held only while a drag is actually in progress (null otherwise) -
    // see HandleTransitionDrag. OwningStateName == "" means the anchor being dragged belongs to a global
    // transition's pseudo-node rather than a per-state row.
    private sealed class DraggingTransition
    {
        public string OwningStateName = "";
        public string EventName = "";

        // true = dragging the row's own source-side anchor (CurvePoints[0]) - dropping this end onto
        // another event node rebinds which event fires this transition (RetargetTransitionEvent).
        // false = dragging the target/arrowhead anchor (CurvePoints[^1] or a pseudo-node's ArrowPoints[1])
        // - dropping this end onto a state retargets ToState (the existing ApplyTransitionRetarget path).
        public bool DraggingSourceEnd;
        public Vector2 MouseDownScreenPos;
        public bool HasCrossedThreshold;
    }

    // Node drag-to-move state, held only while a press on a node is unresolved or a move is in progress
    // (null otherwise) - see HandleNodeDrag. OriginalWorldPosition is read once, at press time, rather
    // than re-read per drag event: the commit applies one absolute move relative to where the node
    // started, so nothing accumulates rounding across the frames the drag spans.
    private sealed class DraggingNode
    {
        public string StateName = "";
        public Vector2 MouseDownScreenPos;
        public Vector2 OriginalWorldPosition;
        public bool CanMove;
        public bool HasCrossedThreshold;

        // A modifier was held when the press landed, making this a group gesture: released as a click it
        // toggles the node's membership of the selection instead of replacing it (see ToggleStateSelection).
        public bool Additive;
    }

    // Marquee (rubber-band) selection state, held only while the box is being dragged out - see
    // HandleMarqueeSelect. Only the anchor is stored: the other corner is wherever the mouse is on the
    // event being handled, so the drawn box and the committed one are read from the same place and can't
    // disagree by a frame.
    private sealed class MarqueeSelection
    {
        public Vector2 StartScreenPos;

        public Rect BoxTo(Vector2 corner) => Rect.MinMaxRect(
            Mathf.Min(StartScreenPos.x, corner.x),
            Mathf.Min(StartScreenPos.y, corner.y),
            Mathf.Max(StartScreenPos.x, corner.x),
            Mathf.Max(StartScreenPos.y, corner.y));
    }
}
