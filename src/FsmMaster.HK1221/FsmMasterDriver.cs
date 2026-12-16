// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using HutongGames.PlayMaker;
using InControl;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace FsmMaster;

// The old Modding API's Mod<,> base isn't a MonoBehaviour and gets exactly one Initialize() call
// with no per-frame callback of its own - this component, created from FsmMaster.Initialize on a
// DontDestroyOnLoad GameObject, is what actually hosts Update()/OnGUI() for the rest of the mod's
// lifetime. This is also the composition root: it owns the edit manager, tab manager, graph overlay,
// and the uGUI right/monitor panels, and drives their per-frame Update/OnGUI wiring - the equivalent
// of what FsmMasterPlugin itself does directly on the Silksong loader, moved onto a dedicated
// MonoBehaviour here since Mod<,> has nowhere for Awake/Update/OnGUI to live.
internal class FsmMasterDriver : MonoBehaviour
{
    // Read by FsmActivatedPatch (a static Harmony patch, which can't reach an instance's own fields)
    // to reconcile/reapply edits the moment an FSM activates. Set in Awake - there's no OnDestroy to
    // clear it from, matching every other static handle on this loader (Harmony patches installed once
    // and never unpatched; see BRANCH_OVERVIEW.md's no-hot-reload lifecycle note).
    internal static FsmMasterDriver? Instance { get; private set; }

    internal FsmEditManager? EditManager { get; private set; }

    // Read by FsmActivatedPatch (a static Harmony patch, which can't reach an instance's own fields) to
    // add a newly-activated FSM to the live snapshot the moment it Preprocesses - see
    // FsmGraphOverlay.TryAddFsm's own comment.
    internal FsmGraphOverlay? GraphOverlay => _graphOverlay;

    private IFsmLog? _log;
    private FsmVariableTracker? _variableTracker;
    private FsmTabManager? _tabManager;
    private FsmGraphOverlay? _graphOverlay;
    private FsmMasterGlobalSettings? _settings;
    private HK1221GraphPerformanceConfig? _graphPerformance;
    private HK1221GraphColorConfig? _graphColors;
    private FsmViewOptions? _viewOptions;
    private FsmLayoutSaveConfig? _layoutSaveConfig;
    private List<IFsmHotkey>? _hotkeys;

    private UICommon? _uiCommon;
    private GameObject? _canvasGameObject;
    private FsmRightPanel? _rightPanel;
    private FsmMonitorPanel? _monitorPanel;

    // Reused every frame by CanvasNode.CollectSubtree calls below, instead of a fresh List<CanvasNode>
    // every single tick regardless of whether either panel is even visible.
    private readonly List<CanvasNode> _rightPanelSubtreeBuffer = new();
    private readonly List<CanvasNode> _monitorPanelSubtreeBuffer = new();

    // Last CanvasPanel.StructureVersion each buffer above was actually rebuilt from - CollectSubtree
    // itself is skipped entirely whenever neither tree's shape has changed since the previous frame.
    private int _rightPanelSubtreeVersion = -1;
    private int _monitorPanelSubtreeVersion = -1;

    // FsmStateEnteredPatch is installed/uninstalled on demand rather than for the process's whole
    // lifetime like every other patch on this loader - see that patch's own comment for why (a
    // confirmed-in-testing game-breaking issue from leaving a Fsm.EnterState hook permanently active).
    // Tracks whether it's currently installed so Patch/Unpatch is only ever called on an actual
    // visibility change, not every frame - mirrors the Silksong loader's own
    // _cursorPatchInstalled/PatchCursorOverride pattern.
    private bool _stateTrackingPatchInstalled;

    private static readonly MethodInfo EnterStateMethod = AccessTools.Method(typeof(Fsm), "EnterState", new[] { typeof(FsmState) });
    private static readonly HarmonyMethod StateEnteredPostfix = new(typeof(FsmStateEnteredPatch), nameof(FsmStateEnteredPatch.Postfix));

    private static void PatchStateTracking() => FsmMaster.HarmonyInstance?.Patch(EnterStateMethod, postfix: StateEnteredPostfix);

    private static void UnpatchStateTracking()
    {
        Harmony? harmony = FsmMaster.HarmonyInstance;
        harmony?.Unpatch(EnterStateMethod, HarmonyPatchType.Postfix, harmony.Id);
    }

    private void Awake()
    {
        Instance = this;

        _settings = FsmMaster.Instance!.GlobalSettings;
        _log = new ModLog(FsmMaster.Instance!.Log, FsmMaster.Instance!.LogWarn, FsmMaster.Instance!.LogError);

        // The graph's own visual state - where each node sits and what color it is - kept apart from the
        // edit presets because it changes nothing about what an FSM does (see FsmLayoutSet). Both halves
        // default on, matching the settings defaults.
        _layoutSaveConfig = new FsmLayoutSaveConfig(
            new FieldConfigValue<bool>(() => _settings!.AutoSaveGraphLayout, v => _settings!.AutoSaveGraphLayout = v),
            new FieldConfigValue<bool>(() => _settings!.AutoLoadGraphLayout, v => _settings!.AutoLoadGraphLayout = v));

        EditManager = new FsmEditManager(_log, _layoutSaveConfig);
        _variableTracker = new FsmVariableTracker(fsmKey => EditManager.GetLiveInstances(fsmKey));

        // Opening a tab is the first moment an FSM's saved graph layout is worth reading off disk - see
        // FsmEditManager.EnsureLayoutLoaded for why it hangs off this rather than off the scene scan.
        _tabManager = new FsmTabManager(EditManager.EnsureLayoutLoaded);

        // Shared by the overlay (which owns the minimal-view half of it) and the right panel's View
        // menu (which writes all of it), and read in Update for the monitor panel's own visibility -
        // so it has to be built before any of the three. Most of it persists into the global settings -
        // see IFsmViewOptionsConfig for the two flags that stay per-session and why.
        _viewOptions = new FsmViewOptions(new HK1221ViewOptionsConfig(_settings));
        _graphPerformance = new HK1221GraphPerformanceConfig(_settings);
        _graphColors = new HK1221GraphColorConfig(_settings);

        // Built once and shared with the right panel's Preferences dialog, which lists them as
        // rebindable rows - this loader has no mod-settings menu, so that dialog is the only in-game
        // place either binding can be changed.
        _hotkeys = new List<IFsmHotkey>
        {
            new KeyCodeHotkey("Toggle Overlay", () => _settings!.ToggleOverlayHotkey, key => _settings!.ToggleOverlayHotkey = key),
            new KeyCodeHotkey("Toggle Minimal View", () => _settings!.ToggleMinimalViewHotkey, key => _settings!.ToggleMinimalViewHotkey = key),
        };

        _graphOverlay = new FsmGraphOverlay(
            _log,
            EditManager,
            _tabManager,
            _hotkeys[0],
            _hotkeys[1],
            _graphColors,
            _graphPerformance,
            _viewOptions);

        // Fully qualified rather than relying on `using UnityEngine.SceneManagement;` - Assembly-CSharp.dll
        // declares its own global-namespace SceneManager class (a Team Cherry gameplay type unrelated to
        // Unity's), which silently wins over the using-imported one for an unqualified reference (a
        // type in the global namespace always beats one brought in by `using`, with no ambiguity error).
        // Routed through FsmSceneNaming so a custom/mod-added scene that errors on .name (not just
        // returns null) still resolves to something the snapshot can be labelled with.
        string sceneName = FsmSceneNaming.GetSafeSceneName(() => UnityEngine.SceneManagement.SceneManager.GetActiveScene().name, _log);

        PlayMakerFSM[] fsms = FindAllPlayMakerFsms();

        Dictionary<string, List<PlayMakerFSM>> groups = ApplyPersistedEdits(fsms, sceneName);
        _graphOverlay.RefreshSnapshot(sceneName, fsms);
        _tabManager.RebindAfterRefresh(groups);

        BuildRightPanel();

        // The overlay's uGUI panels weren't clickable at all until the player paused once (confirmed in
        // testing) - InControlInputModule (the EventSystem's active input module on this game, per
        // FocusOnHoverSuppressionPatch's own ProcessMove patch) evidently doesn't dispatch pointer events
        // while InControl.InputManager.enabled is false, and this loader never observed anything that
        // would set it true before the game's own pause-menu code first did so. CanvasTextField's own
        // TrySetInputLocked already manipulates this same flag reflectively (Core has no compile-time
        // InControl.dll reference on Silksong), toggled false<->true per text-field focus; this is the
        // startup-time equivalent, direct rather than reflective since this loader does have InControl.dll
        // at compile time.
        InputManager.Enabled = true;

        UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnSceneLoaded;

        // Unattended end-to-end check, armed only by an environment variable the smoke-test script sets -
        // see FsmSmokeTest. Hosted on this component since Core has no MonoBehaviour of its own.
        if (FsmSmokeTest.IsEnabled)
        {
            StartCoroutine(new FsmSmokeRunner(new SmokeGame(), _graphOverlay, _tabManager, _log, BuildInfo.ReleaseName).Run());
        }
    }

    private void Update()
    {
        EditManager?.PollPendingActivations();
        DebugModSavestateCompat.PollLoadingTransition();

        _graphOverlay?.Update();

        // Mirrors the graph overlay's own toggle-overlay hotkey state onto ForceCursorVisiblePatch's
        // static flag - see that patch's own comment for why this loader can leave the postfix
        // permanently installed rather than patching it in/out on demand.
        ForceCursorVisiblePatch.ForceVisible = _graphOverlay?.IsVisible ?? false;

        // InControlInputModule.allowMouseInput starts false and stays false until the player pauses once
        // (confirmed via reflection dump comparison: it was the only field that differed between a
        // pre-pause and post-pause click, everything else on the module was identical) - false suppresses
        // its own click/hover dispatch entirely, even though the underlying GraphicRaycaster/RaycastAll
        // machinery works correctly the whole time (that's why the click always resolved to the right
        // button by name, but nothing ever fired). Forced true here rather than waiting for HK1's own
        // pause menu to set it, and only while the overlay is open.
        if ((_graphOverlay?.IsVisible ?? false) && EventSystem.current?.currentInputModule is InControlInputModule inControlInputModule)
        {
            inControlInputModule.allowMouseInput = true;
        }

        // Only patched in while the overlay is actually open - see _stateTrackingPatchInstalled's own
        // comment. Compared against the previous frame's state so Patch/Unpatch is only ever called on
        // an actual visibility change, not every frame.
        bool overlayVisible = _graphOverlay?.IsVisible ?? false;
        if (overlayVisible != _stateTrackingPatchInstalled)
        {
            if (overlayVisible)
            {
                PatchStateTracking();
            }
            else
            {
                UnpatchStateTracking();
            }

            _stateTrackingPatchInstalled = overlayVisible;
        }

        if (_rightPanel != null)
        {
            // Setting ActiveSelf from here (not the panel's own OnUpdate) is required - a node's own
            // OnUpdate only runs while it's already active, so it can never turn itself back on (see
            // CanvasScrollbar.ShouldBeVisible for the same reasoning applied to the tab strip's
            // scrollbar).
            bool rightPanelActive = overlayVisible && _graphOverlay!.SelectionUiVisible;
            _rightPanel.ActiveSelf = rightPanelActive;

            // Everything below only affects what the panel *shows*, so it's skipped wholesale whenever
            // the panel isn't up - RefreshLiveValues re-reads the live FSM by reflection and the subtree
            // walk/per-node Update all cost real work every frame, none of it observable while the
            // overlay is off. Setting ActiveSelf above is idempotent (see CanvasNode.ActiveSelf), so the
            // panel still deactivates cleanly on the frame the overlay closes; on the frame it reopens,
            // Refresh/RefreshLiveValues and the StructureVersion-gated CollectSubtree below re-run and
            // bring the rows current again.
            if (rightPanelActive)
            {
                FsmTabState? activeTab = _tabManager?.GetActive();
                FsmInfo? activeFsm = activeTab is { IsLive: true } ? _graphOverlay?.ResolveFsmInfo(activeTab.FsmKey) : null;

                // One-shot report of an Events-tab row click (see FsmActiveStatePanel.AddEventRow) -
                // resolved and cleared before Refresh below so the toggled highlight is reflected in this
                // same frame's row rebuild and the graph overlay's next DrawGraph. Toggling on searches
                // every live FSM in the scene, not just the active tab's own (see
                // FsmGraphOverlay.HighlightEventAcrossScene); toggling off only clears the highlight, it
                // never closes whatever tabs that search opened.
                if (activeTab != null && _rightPanel.ActiveStatePanel.PendingEventHighlightToggle is { } clickedEventName)
                {
                    _rightPanel.ActiveStatePanel.PendingEventHighlightToggle = null;
                    if (activeTab.HighlightedEventName == clickedEventName)
                    {
                        _graphOverlay?.ClearEventHighlightAcrossScene(clickedEventName);
                    }
                    else
                    {
                        _graphOverlay?.HighlightEventAcrossScene(clickedEventName);
                    }
                }

                _rightPanel.ActiveStatePanel.Refresh(activeFsm, activeTab?.SelectedStateName, activeTab?.FsmKey, activeTab?.HighlightedEventName, activeTab?.SelectedStateNames);

                // One-shot request from a transition click in the graph overlay - consumed and cleared here
                // rather than left on the tab, so it doesn't re-fire on every subsequent frame this tab
                // stays active.
                if (activeTab?.PendingScrollActionIndex is { } pendingScrollActionIndex)
                {
                    _rightPanel.ActiveStatePanel.ScrollToAction(pendingScrollActionIndex, activeTab.PendingScrollActionIsSearchMatch);
                    activeTab.PendingScrollActionIndex = null;
                    activeTab.PendingScrollActionIsSearchMatch = false;
                }

                // Refresh's own fsm/state/subtab cache only gates rebuilding row *structure* - it must not
                // gate the *values* those rows display, or the Load/Reset buttons (which mutate the live
                // FSM without changing which tab/state is selected) would appear to do nothing until the
                // user switches away and back.
                _rightPanel.ActiveStatePanel.RefreshLiveValues();

                if (_rightPanelSubtreeVersion != CanvasPanel.StructureVersion)
                {
                    _rightPanelSubtreeBuffer.Clear();
                    _rightPanel.CollectSubtree(_rightPanelSubtreeBuffer);
                    _rightPanelSubtreeVersion = CanvasPanel.StructureVersion;
                }

                foreach (CanvasNode node in _rightPanelSubtreeBuffer)
                {
                    if (node.ActiveInHierarchy)
                    {
                        node.Update();
                    }
                }
            }
        }

        if (_monitorPanel != null)
        {
            // Deliberately NOT gated on SelectionUiVisible the way _rightPanel.ActiveSelf is above -
            // the monitor panel must survive the toggle-minimal-view hotkey (only locking/fading, see
            // Locked below) rather than disappearing with the rest of the selection UI. The View menu's
            // own Panels > Monitor Panel row is the separate, explicit switch for hiding it.
            bool monitorPanelActive = overlayVisible && _viewOptions!.ShowMonitorPanel;
            _monitorPanel.ActiveSelf = monitorPanelActive;

            // Same visibility gate as the right panel: RefreshRows polls every tracked variable by
            // reflection (see FsmVariableTracker.GetTracked) every frame, pure waste while the monitor
            // isn't drawn. RefreshRows self-heals on the first visible frame - it diffs each row's value
            // against the last displayed one and updates whatever changed while hidden.
            if (monitorPanelActive)
            {
                _monitorPanel.Locked = !_graphOverlay!.SelectionUiVisible;
                _monitorPanel.RefreshRows(_variableTracker!);

                if (_monitorPanelSubtreeVersion != CanvasPanel.StructureVersion)
                {
                    _monitorPanelSubtreeBuffer.Clear();
                    _monitorPanel.CollectSubtree(_monitorPanelSubtreeBuffer);
                    _monitorPanelSubtreeVersion = CanvasPanel.StructureVersion;
                }

                foreach (CanvasNode node in _monitorPanelSubtreeBuffer)
                {
                    if (node.ActiveInHierarchy)
                    {
                        node.Update();
                    }
                }
            }
        }
    }

    private void OnGUI()
    {
        Rect? rightPanelScreenRect = null;
        if (_rightPanel is { ActiveInHierarchy: true })
        {
            rightPanelScreenRect = new Rect(_rightPanel.Position.x, _rightPanel.Position.y, _rightPanel.Size.x, _rightPanel.Size.y);
        }

        // Both panels are freely draggable/resizable - the overlay needs the monitor panel's own
        // current rect too, alongside the right panel's, so it can skip over wherever that panel
        // actually is instead of assuming it only ever sits within the right panel's own docked strip.
        // The panel reports this itself rather than it being rebuilt from Position/Size here: in minimal
        // view it shrinks to just the rows it's still showing (see FsmMonitorPanel.ScreenRect).
        Rect? monitorPanelScreenRect = null;
        if (_monitorPanel is { ActiveInHierarchy: true })
        {
            monitorPanelScreenRect = _monitorPanel.ScreenRect;
        }

        // The Open dropdown (Scene/Object/FSM picker) isn't clipped to the right panel's own rect and
        // can extend past it - it needs its own vignette hole rather than relying on
        // rightPanelScreenRect to cover it.
        Rect? openDropdownScreenRect = _rightPanel?.OpenDropdownScreenRect;

        _graphOverlay?.OnGUI(_tabManager?.GetActive(), rightPanelScreenRect, monitorPanelScreenRect, openDropdownScreenRect);
    }

    // Builds the right-side uGUI panel's Canvas/EventSystem/widget tree. Reuses an EventSystem already
    // present in the scene if one exists - HK1's own InControlInputModule (see CanvasTextField.cs) is
    // already running as a persistent, scene-independent component, so this fallback creation path is
    // expected to never actually trigger in practice, unlike the Silksong-era version's own "unverified
    // assumption" about this.
    private void BuildRightPanel()
    {
        if (FindObjectOfType<EventSystem>() == null)
        {
            var eventSystemObject = new GameObject("FsmMasterEventSystem");
            eventSystemObject.AddComponent<EventSystem>();
            eventSystemObject.AddComponent<StandaloneInputModule>();
        }

        _canvasGameObject = new GameObject("FsmMasterCanvas");
        _canvasGameObject.transform.SetParent(transform, false);
        Canvas canvas = _canvasGameObject.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        _canvasGameObject.AddComponent<GraphicRaycaster>();

        _uiCommon = new UICommon();
        _rightPanel = new FsmRightPanel(
            _uiCommon,
            _tabManager!,
            EditManager!,
            _variableTracker!,
            () => _graphOverlay?.CurrentSnapshot,
            _log!,
            new HK1221PanelLayoutConfig(
                () => _settings!.RightPanelPosition, v => _settings!.RightPanelPosition = v,
                () => _settings!.RightPanelSize, v => _settings!.RightPanelSize = v),
            _graphPerformance!,
            _graphColors!,
            _viewOptions!,
            new FieldConfigValue<bool>(() => _settings!.AutoLoadLastConfiguration, v => _settings!.AutoLoadLastConfiguration = v),
            _layoutSaveConfig!,
            _hotkeys!,
            () => _graphOverlay?.Hide());

        // Lets an Events-tab row be dragged onto a state in the graph (see
        // FsmActiveStatePanel.EndEventRowDrag). The panel is uGUI and the graph is legacy IMGUI, so only
        // something holding both can connect the two.
        _rightPanel.ActiveStatePanel.ResolveGraphStateAtScreenPoint =
            (fsmKey, screenPoint) => _graphOverlay?.TryResolveStateAtScreenPoint(fsmKey, screenPoint);

        // CanvasNode defaults ActiveSelf to true, so without this, Build() below instantiates both
        // panels' GameObjects already active - visible for one frame even while the overlay is toggled
        // off, until Update (which is what actually syncs ActiveSelf to the overlay's own default-off
        // visibility) next runs. Setting this before Build() means the very first SetActive call
        // already passes false, matching Update's own steady-state value.
        _rightPanel.ActiveSelf = false;
        _rightPanel.Build(_canvasGameObject.transform);

        _monitorPanel = new FsmMonitorPanel(
            _uiCommon,
            _variableTracker!,
            new HK1221PanelLayoutConfig(
                () => _settings!.MonitorPanelPosition, v => _settings!.MonitorPanelPosition = v,
                () => _settings!.MonitorPanelSize, v => _settings!.MonitorPanelSize = v));
        _monitorPanel.ActiveSelf = false;
        _monitorPanel.Build(_canvasGameObject.transform);
    }

    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        // The scene that just loaded, not the globally-active one: a scene-pinned preset names the room
        // its FSM is standing in, and the FSMs this pass has just discovered are the ones that arrived
        // with this scene.
        string loadedSceneName = FsmSceneNaming.GetSafeSceneName(() => scene.name, _log);
        PlayMakerFSM[] fsms = FindAllPlayMakerFsms();
        Dictionary<string, List<PlayMakerFSM>> groups = ApplyPersistedEdits(fsms, loadedSceneName);

        // The overlay's own snapshot goes stale on every scene load - PlayMakerFSM instances from the
        // previous scene are destroyed and need re-collecting. Uses UnityEngine.SceneManagement.SceneManager.GetActiveScene().name
        // (matching Awake), not the loaded `scene` parameter, since that's what RefreshSnapshot's own
        // FsmDataCollector.CollectSnapshot call has always keyed its snapshot by.
        _graphOverlay?.RefreshSnapshot(FsmSceneNaming.GetSafeSceneName(() => UnityEngine.SceneManagement.SceneManager.GetActiveScene().name, _log), fsms);

        // Re-resolves every open tab's live PlayMakerFSM by FsmKey against the groups just computed
        // above - a tab whose FSM isn't present here gets marked not-live (kept open as a placeholder)
        // rather than closed, per FsmTabManager.RebindAfterRefresh's contract.
        _tabManager?.RebindAfterRefresh(groups);
    }

    // FindObjectsOfType<T>() has no includeInactive overload on this Unity version (confirmed via
    // reflection), unlike the Silksong-era FindObjectsByType(..., FindObjectsInactive.Include, ...) call
    // this replaces - an FSM whose owning GameObject starts out inactive (common for enemies/objects that
    // only enable themselves once a trigger/cutscene/state check fires) would otherwise never appear in
    // the graph overlay at all. Resources.FindObjectsOfTypeAll<T>() (confirmed via reflection, already
    // used the same way by UICommon.cs for Font lookups) does include inactive objects, but also matches
    // objects that were never instantiated into any loaded scene at all - a prefab template sitting in
    // memory, for instance.
    //
    // The prefab templates it also returns are kept rather than filtered out: an FSM's structure is worth
    // reading whether or not a copy of it happens to be placed in the room, and a template is the one
    // place a graph layout can be arranged before the object it belongs to ever appears. They're listed
    // under a bucket of their own (see FsmDataCollector.CollectSnapshot) and never edited through (see
    // FsmIdentity.CollectLiveInstances), which is what keeps them out of the way of ordinary use.
    //
    // Telling a template from a live instance is not just gameObject.scene.IsValid(): that false-negatives
    // on this build for a large class of genuinely live, persistent objects - confirmed via
    // FsmActivatedPatch diagnostic logging, charm-slot and Hunter's Journal UI template FSMs (hundreds of
    // them, e.g. "Charm SpellDamageUp (Clone)") report an invalid scene despite having already run
    // Awake()/Preprocess() for real. Fsm.Preprocessed covers those, since Preprocess() only ever runs
    // from a component's own Awake()/Init() path, which a template sitting unused in memory never
    // receives.
    private static PlayMakerFSM[] FindAllPlayMakerFsms() => Resources.FindObjectsOfTypeAll<PlayMakerFSM>();

    // Called from DebugModSavestateCompat.PollLoadingTransition once SaveState.loadingSavestate
    // transitions from true to false, with exactly the edit sets that savestate captured (null/empty if it
    // never saved any FsmMaster data at all). Rescans live FSMs the same way OnSceneLoaded does - a
    // same-room savestate load doesn't necessarily destroy and recreate every FSM's owning GameObject, so
    // FsmActivatedPatch's own postfix (which only fires from a fresh Fsm.Preprocess()) can't be relied on
    // alone to reapply anything onto a live instance that survived the load unchanged.
    //
    // A savestate load fully replaces this scene's FSM edits with exactly what it captured, rather than
    // only ever adding to whatever's currently active: every currently-edited key snapshotEditSets doesn't
    // mention gets reset to pristine (an edit made after the save, and not part of it, shouldn't survive
    // loading a point in time before that edit existed), and every key the snapshot does mention gets
    // reset then reapplied fresh, so an edit made between the save and this load can't linger stacked on
    // top of the restored one.
    internal void ApplySavestateSnapshot(List<FsmEditSet>? snapshotEditSets)
    {
        if (EditManager == null || _tabManager == null || _graphOverlay == null)
        {
            return;
        }

        string sceneName = FsmSceneNaming.GetSafeSceneName(() => UnityEngine.SceneManagement.SceneManager.GetActiveScene().name, _log);
        PlayMakerFSM[] fsms = FindAllPlayMakerFsms();
        Dictionary<string, List<PlayMakerFSM>> groups = ApplyPersistedEdits(fsms, sceneName);
        _graphOverlay.RefreshSnapshot(sceneName, fsms);
        _tabManager.RebindAfterRefresh(groups);

        var snapshotKeys = new HashSet<string>();
        if (snapshotEditSets != null)
        {
            foreach (FsmEditSet editSet in snapshotEditSets)
            {
                snapshotKeys.Add(editSet.FsmKey);
            }
        }

        foreach (string fsmKey in new List<string>(EditManager.GetEditedFsmKeys()))
        {
            if (!snapshotKeys.Contains(fsmKey))
            {
                EditManager.ResetFsm(fsmKey);
            }
        }

        if (snapshotEditSets != null)
        {
            foreach (FsmEditSet editSet in snapshotEditSets)
            {
                EditManager.ResetFsm(editSet.FsmKey);
                EditManager.ApplyEditSet(editSet);
            }
        }
    }

    // Groups the freshly discovered live FSMs by FsmKey, registers them with the edit manager, and -
    // while the Auto button is on - reapplies whichever named save was last chosen for each key that
    // has a graph tab currently open and is actually present in this scan. Restricted to open tabs
    // rather than every FSM the scan discovers: silently reapplying a saved preset onto an FSM the
    // player has never looked at would be surprising. Returns the FsmKey groups it computed, so the
    // caller can feed the same grouping straight into FsmTabManager.RebindAfterRefresh instead of that
    // method re-deriving keys from scratch with a second regex-driven walk over every live FSM.
    private Dictionary<string, List<PlayMakerFSM>> ApplyPersistedEdits(PlayMakerFSM[] components, string sceneName)
    {
        if (EditManager == null || _tabManager == null)
        {
            return new Dictionary<string, List<PlayMakerFSM>>();
        }

        Dictionary<string, List<PlayMakerFSM>> groups = FsmIdentity.DiscoverFsmGroups(components);

        // Grouped instances minus the prefab templates - a template is listed and inspectable, but an
        // edit is only ever written through the copies actually placed in a scene.
        EditManager.ReplaceLiveInstances(FsmIdentity.CollectLiveInstances(groups));

        if (!_settings!.AutoLoadLastConfiguration)
        {
            return groups;
        }

        var openFsmKeysPresent = new List<string>();
        foreach (FsmTabState tab in _tabManager.Tabs)
        {
            // GroupContains rather than ContainsKey: a pinned tab's instance key names one member of its
            // base key's group rather than a group of its own (see FsmIdentity).
            if (FsmIdentity.GroupContains(groups, tab.FsmKey))
            {
                openFsmKeysPresent.Add(tab.FsmKey);
            }
        }

        foreach (FsmEditSet editSet in FsmSaveDataStore.LoadLastChosen(openFsmKeysPresent, sceneName))
        {
            EditManager.ApplyEditSet(editSet);
        }

        return groups;
    }

    // Same "Auto-Load Last Configuration" reapplication ApplyPersistedEdits does above, but for
    // one FsmKey that just went live outside of a scene load (FsmEnabledPatch) - that method's own scan
    // only ever runs at Awake/OnSceneLoaded, so a clone or pooled reactivation that appears mid-scene
    // (this feature's whole reason for existing - see FsmEnabledPatch's own comment) never got its last-
    // chosen preset reapplied at all until now. Still restricted to fsmKeys with an open tab already, same
    // as the scene-wide pass above - see that method's own comment for why.
    internal void TryAutoLoadForFsmKey(string fsmKey)
    {
        if (EditManager == null || _tabManager == null || _settings is not { AutoLoadLastConfiguration: true })
        {
            return;
        }

        // Every open tab on this key, pinned copies included - a pinned tab's instance key shares the
        // base key the activation hook reports (see FsmIdentity), and its own last-chosen save is what
        // should come back for it.
        var keysToLoad = new List<string>();
        foreach (FsmTabState tab in _tabManager.Tabs)
        {
            if (FsmIdentity.BaseKeyOf(tab.FsmKey) == fsmKey && !keysToLoad.Contains(tab.FsmKey))
            {
                keysToLoad.Add(tab.FsmKey);
            }
        }

        if (keysToLoad.Count == 0)
        {
            return;
        }

        string sceneName = FsmSceneNaming.GetSafeSceneName(() => UnityEngine.SceneManagement.SceneManager.GetActiveScene().name, _log);
        foreach (FsmEditSet editSet in FsmSaveDataStore.LoadLastChosen(keysToLoad, sceneName))
        {
            EditManager.ApplyEditSet(editSet);
        }
    }
}
