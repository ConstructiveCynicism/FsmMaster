// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using HutongGames.PlayMaker;
using InControl;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace FsmMaster;

// TODO - adjust the plugin guid as needed
[BepInAutoPlugin(id: "io.github.constructivecynicism.fsmmaster")]
[BepInDependency("org.silksong-modding.modlist", "0.2.0")]
[BepInDependency(DebugMod.DebugMod.Id, BepInDependency.DependencyFlags.SoftDependency)]
public partial class FsmMasterPlugin : BaseUnityPlugin
{
    private IFsmLog? _log;
    private FsmEditManager? _editManager;
    private IDebugModCompat? _debugModCompat;
    private AddressablePrefabSource? _prefabSource;
    private ConfigEntry<KeyboardShortcut>? _loadTemplatesHotkey;
    private ConfigEntry<string>? _templateBundleFilter;
    private FsmProgressBar? _progressBar;
    private Coroutine? _templateLoadRoutine;
    private FsmVariableTracker? _variableTracker;
    private FsmTabManager? _tabManager;
    private FsmGraphOverlay? _graphOverlay;

    private UICommon? _uiCommon;
    private GameObject? _canvasGameObject;
    private bool _ownsEventSystem;
    private FsmRightPanel? _rightPanel;
    private FsmMonitorPanel? _monitorPanel;
    private FsmPanelLayoutConfig? _rightPanelLayout;
    private FsmPanelLayoutConfig? _monitorPanelLayout;
    private FsmGraphPerformanceConfig? _graphPerformance;
    private FsmGraphColorConfig? _graphColors;
    private FsmViewOptions? _viewOptions;
    private ConfigEntry<bool>? _autoLoadConfig;
    private FsmLayoutSaveConfig? _layoutSaveConfig;
    private ConfigEntry<KeyboardShortcut>? _toggleOverlayHotkey;
    private List<IFsmHotkey>? _hotkeys;
    private ConfigEntry<bool>? _firstRunComplete;

    // Persisted settings like panel UI layout that aren't meant to be edited
    private ConfigFile? _uiStateConfig;

    // Reused every frame by Update's CanvasNode.CollectSubtree calls below, instead of a fresh
    // List<CanvasNode> (or the old yield-return Subtree() iterator's per-node enumerator) every
    // single tick regardless of whether either panel is even visible.
    private readonly List<CanvasNode> _rightPanelSubtreeBuffer = new();
    private readonly List<CanvasNode> _monitorPanelSubtreeBuffer = new();
    private readonly List<CanvasNode> _progressBarSubtreeBuffer = new();
    private int _rightPanelSubtreeVersion = -1;
    private int _monitorPanelSubtreeVersion = -1;

    private static Harmony? _harmony;

    // Static holders for awaiting harmony patches, isolated for hot reloading
    internal static FsmEditManager? ActiveEditManagerForPatches { get; private set; }
    internal static FsmGraphOverlay? ActiveGraphOverlayForPatches { get; private set; }
    internal static FsmMasterPlugin? ActiveInstanceForPatches { get; private set; }
    internal static bool ForceCursorVisible { get; private set; }

#region API
    // =========================================================================================
    // Public API for other mods
    // =========================================================================================

    /// <summary>
    /// Returns every FSM edit currently in effect this session as a JSON string, in the same format as files/savestate data
    /// </summary>
    /// <returns>A JSON string describing every active edit set. Empty/no edits still returns valid JSON.</returns>
    public static string GetActiveEdits()
    {
        List<FsmEditSet> activeEditSets = ActiveInstanceForPatches?._editManager?.GetAllActiveEditSets()
            ?? new List<FsmEditSet>();
        return FsmSaveDataStore.SerializeEditSets(activeEditSets);
    }

    /// <summary>
    /// Shows or hides the small "Fsm Edits Active" indicator the graph overlay draws in the
    /// bottom-right corner whenever at least one FSM has an edit in effect. On by default.
    /// </summary>
    public static bool ShowEditIndicator
    {
        get => FsmGraphOverlay.ShowEditIndicator;
        set => FsmGraphOverlay.ShowEditIndicator = value;
    }

    /// <summary>
    /// Whether FsmMaster should show UI and hint the toggle hotkey
    /// </summary>
    public static bool FirstRunComplete
    {
        get
        {
            if (ActiveInstanceForPatches is { _firstRunComplete: { } entry })
            {
                return entry.Value;
            }

            return false;
        }
        set
        {
            if (ActiveInstanceForPatches is { _firstRunComplete: { } entry })
            {
                entry.Value = value;
            }
        }
    }
#endregion
    //track cursor status to avoid patching every frame which causes flicker
    private bool _cursorPatchInstalled;

    private static readonly MethodInfo SetCursorVisibleMethod = AccessTools.Method(typeof(InputHandler), nameof(InputHandler.SetCursorVisible));
    private static readonly HarmonyMethod ForceCursorVisiblePrefix = new(typeof(ForceCursorVisiblePatch), nameof(ForceCursorVisiblePatch.Prefix));

    private void PatchCursorOverride() => _harmony?.Patch(SetCursorVisibleMethod, prefix: ForceCursorVisiblePrefix);

    private void UnpatchCursorOverride() => _harmony?.Unpatch(SetCursorVisibleMethod, HarmonyPatchType.Prefix, _harmony.Id);

    internal FsmVariableTracker? VariableTracker => _variableTracker;

    private void Awake()
    {
        Logger.LogInfo($"Plugin {Name} {BuildInfo.ReleaseName} ({Id}) has loaded!");
        _log = new BepInExLog(Logger);

        _harmony = Harmony.CreateAndPatchAll(typeof(FsmActivatedPatch));
        _harmony.PatchAll(typeof(FsmEnabledPatch));
        _harmony.PatchAll(typeof(GameFileLoadedPatch));
        _harmony.PatchAll(typeof(FocusOnHoverSuppressionPatch));
        _harmony.PatchAll(typeof(FsmEventProcessedPatch));

        _toggleOverlayHotkey = Config.Bind(
            "Hotkeys",
            "Toggle Overlay",
            new KeyboardShortcut(KeyCode.F3),
            "Shows or hides the FSM graph overlay and its right-side panel.");
        ConfigEntry<KeyboardShortcut> toggleMinimalViewHotkey = Config.Bind(
            "Hotkeys",
            "Toggle Minimal View",
            KeyboardShortcut.Empty,
            "While the overlay is visible, switches between the full selection UI and a minimal graph-only view. Unbound by default.");
        _loadTemplatesHotkey = Config.Bind(
            "Hotkeys",
            "Load All FSM Templates",
            KeyboardShortcut.Empty,
            "Loads every FSM template in the game's content catalog so all of them are listed, not only the ones "
                + "this room's FSMs happen to reference. Costs memory that is only given back when the mod unloads, "
                + "and stalls briefly while the templates are read. Unbound by default.");

        _templateBundleFilter = Config.Bind(
            "General",
            "Template Bundle Filter",
            "fsmtemplates",
            "Which of the game's content bundles the \"Load All FSM Templates\" hotkey opens, matched as a "
                + "case-insensitive substring of the bundle name. FSM templates aren't indexed by the content "
                + "catalog individually - only their bundles are - so they have to be read a bundle at a time, "
                + "and this is what picks the bundles. An empty value opens every bundle in the game, which "
                + "works but costs a great deal of memory.");

        _graphColors = FsmGraphColorConfig.Bind(Config);
        _graphPerformance = FsmGraphPerformanceConfig.Bind(Config);

        _autoLoadConfig = Config.Bind(
            "General",
            "Auto Load Last Configuration",
            false,
            "When enabled, each FSM's most recently saved/loaded named configuration is automatically "
                + "reapplied whenever a scene containing that FSM loads. Toggled in-game by the panel's Auto button.");

        // The graph's own visual state - where each node sits and what color it is - which is kept apart
        // from the edit presets above because it changes nothing about what an FSM does (see FsmLayoutSet).
        // Both default on: a graph arranged by hand is worth keeping without being asked for.
        _layoutSaveConfig = new FsmLayoutSaveConfig(
            new BepInExConfigValue<bool>(Config.Bind(
                "General",
                "Auto Save Graph Layout",
                true,
                "When enabled, dragging a state's node or recolouring it is written to disk for that FSM, "
                    + "separately from any saved edit configuration.")),
            new BepInExConfigValue<bool>(Config.Bind(
                "General",
                "Auto Load Graph Layout",
                true,
                "When enabled, an FSM's saved graph layout is reapplied the first time a tab is opened for "
                    + "it, wherever that FSM turns up.")));

        Directory.CreateDirectory(FsmSaveDataStore.DataDirectory);
        _uiStateConfig = new ConfigFile(Path.Combine(FsmSaveDataStore.DataDirectory, $"{Id}.UIState.cfg"), saveOnInit: false);

        _rightPanelLayout = FsmPanelLayoutConfig.Bind(_uiStateConfig, "FsmMaster Panel");
        _monitorPanelLayout = FsmPanelLayoutConfig.Bind(_uiStateConfig, "Monitor Panel");

        var hiddenFromConfigManager = new ConfigurationManagerAttributes { Browsable = false };
        _firstRunComplete = _uiStateConfig.Bind(
            "General",
            "First Run Complete",
            false,
            new ConfigDescription(
                "Set automatically once the mod has shown its first-run hotkey hint after a save file loads. Not meant to be hand-edited.",
                null,
                hiddenFromConfigManager));

        _editManager = new FsmEditManager(_log, _layoutSaveConfig);
        ActiveEditManagerForPatches = _editManager;
        ActiveInstanceForPatches = this;
        _debugModCompat = DebugModCompatFactory.TryCreate(_editManager, RescanLiveFsmsForDebugModLoad, Logger);
        _prefabSource = AddressablePrefabSource.TryCreate(_log);
        _variableTracker = new FsmVariableTracker(fsmKey => _editManager.GetLiveInstances(fsmKey));
        // Opening a tab is the first moment an FSM's saved graph layout is worth reading off disk - see
        // FsmEditManager.EnsureLayoutLoaded for why it hangs off this rather than off the scene scan.
        _tabManager = new FsmTabManager(_editManager.EnsureLayoutLoaded);

        // Shared by the overlay (which owns the minimal-view half of it) and the right panel's View
        // menu (which writes all of it), and read below for the monitor panel's own visibility - so it
        // has to be built before any of the three. Most of it persists across sessions through the
        // UI-state config file, alongside the panel layout above - see IFsmViewOptionsConfig for the
        // two flags that stay per-session and why.
        _viewOptions = new FsmViewOptions(FsmViewOptionsConfig.Bind(_uiStateConfig));

        // Built once and shared with the right panel's Preferences dialog, which lists them as
        // rebindable rows - Configuration Manager can reach them too, but only if it's installed.
        _hotkeys = new List<IFsmHotkey>
        {
            new BepInExHotkey(_toggleOverlayHotkey),
            new BepInExHotkey(toggleMinimalViewHotkey),
            new BepInExHotkey(_loadTemplatesHotkey),
        };

        _graphOverlay = new FsmGraphOverlay(
            _log,
            _editManager,
            _tabManager,
            _hotkeys[0],
            _hotkeys[1],
            _graphColors,
            _graphPerformance,
            _viewOptions);
        ActiveGraphOverlayForPatches = _graphOverlay;

        //SceneName exception handling, important for custom scenes/errors
        string sceneName = FsmSceneNaming.GetSafeSceneName(() => SceneManager.GetActiveScene().name, _log);
        PlayMakerFSM[] fsms = FindAllPlayMakerFsms();

        Dictionary<string, List<PlayMakerFSM>> groups = ApplyPersistedEdits(fsms, sceneName);
        _graphOverlay.RefreshSnapshot(sceneName, fsms);
        _tabManager.RebindAfterRefresh(groups);

        BuildRightPanel();

        TryUnlockUiInput();

        SceneManager.sceneLoaded += OnSceneLoaded;

        // Unattended end-to-end check, armed only by an environment variable the smoke-test script sets -
        // see FsmSmokeTest. A coroutine on this component, so a ScriptEngine unload stops it with the rest.
        if (FsmSmokeTest.IsEnabled)
        {
            StartCoroutine(new FsmSmokeRunner(new SmokeGame(), _graphOverlay, _tabManager, _log, BuildInfo.ReleaseName).Run());
        }
    }
    private bool _uiInputUnlocked;

    private void TryUnlockUiInput()
    {
        if (_uiInputUnlocked)
        {
            return;
        }

        // SilentInstance, not instance - this runs every Update() until it succeeds once (see the
        // _uiInputUnlocked guard), and instance falls back to a FindObjectOfType search that logs
        // "Couldn't find a Game Manager" on every call before the GameManager exists yet.
        InputHandler? inputHandler = GameManager.SilentInstance?.inputHandler;
        if (inputHandler == null)
        {
            return;
        }

        inputHandler.StartUIInput();
        _uiInputUnlocked = true;
    }

    //Shows UI on first run, suppress with the API if needed
    internal void ShowFirstRunUiIfNeeded()
    {
        if (_firstRunComplete is not { Value: false } || _graphOverlay == null || _rightPanel == null || _uiCommon == null || _toggleOverlayHotkey == null)
        {
            return;
        }

        _graphOverlay.Show();
        _rightPanel.ShowStatus($"{_toggleOverlayHotkey.Value} to toggle UI", _uiCommon.AccentColor, durationSeconds: 12f);
        _firstRunComplete.Value = true;
    }

    private void OnDestroy()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;

        _debugModCompat?.Unhook();
        _debugModCompat = null;

        // Stopped before the source it is driving is torn down. ScriptEngine destroys this MonoBehaviour
        // on unload, which stops its coroutines anyway, but a half-finished load would otherwise leave
        // the progress bar's last state behind and skip the routine's own cleanup - and being explicit
        // here is what keeps the Awake/OnDestroy pairing readable.
        if (_templateLoadRoutine != null)
        {
            StopCoroutine(_templateLoadRoutine);
            _templateLoadRoutine = null;
        }

        // Hands back every asset loaded out of the content catalog. Symmetric with the TryCreate in
        // Awake, and not optional: without it a hot reload leaves the previous load's bundles resident
        // with nothing left holding a handle to release them.
        _prefabSource?.ReleaseAll();
        _prefabSource = null;

        _editManager?.RevertAllForUnload();
        _editManager = null;
        ActiveEditManagerForPatches = null;
        ActiveInstanceForPatches = null;
        _variableTracker = null;
        _tabManager = null;
        _hotkeys = null;

        _graphOverlay?.Shutdown();
        _graphOverlay = null;
        ActiveGraphOverlayForPatches = null;
        ForceCursorVisible = false;

        DestroyRightPanel();

        // UnpatchSelf removes every patch owned by this Harmony instance's Id, including
        // ForceCursorVisiblePatch's manually-applied prefix if it was still installed - no separate
        // UnpatchCursorOverride call needed here.
        _harmony?.UnpatchSelf();
        _harmony = null;
        _cursorPatchInstalled = false;

        _uiStateConfig = null;
    }

    private void Update()
    {
        _editManager?.PollPendingActivations();
        _debugModCompat?.PollPendingReload();

        if (!_uiInputUnlocked)
        {
            TryUnlockUiInput();
        }

        _graphOverlay?.Update();

        // Checked after the overlay's own Update so it obeys the same "not while a text field has focus
        // or a rebind is armed" gate that hotkey does, rather than firing underneath a dialog.
        if (_hotkeys is { Count: > 2 } && FsmGraphOverlay.HotkeysEnabled && _hotkeys[2].IsDown())
        {
            LoadAllCatalogTemplates();
        }

        // Mirrors the graph overlay's own toggle-overlay hotkey state (see FsmGraphOverlay.Update)
        // onto ForceCursorVisiblePatch's static flag - Silksong's InputHandler recalculates and
        // (re-)applies Cursor.visible every frame based on its own pause/menu state (see
        // InputHandler.SetCursorVisible, patched below), so forcing Cursor.visible ourselves from
        // Update/LateUpdate/OnGUI would just race that per-frame write and flicker. Forcing the one
        // value InputHandler itself ends up writing has no second writer to race against.
        bool overlayVisible = _graphOverlay?.IsVisible ?? false;

        // Only patched in while the overlay is actually open - see _cursorPatchInstalled's own comment.
        // Compared against the previous frame's state so Patch/Unpatch is only ever called on an actual
        // visibility change, not every frame.
        if (overlayVisible != _cursorPatchInstalled)
        {
            if (overlayVisible)
            {
                PatchCursorOverride();
            }
            else
            {
                UnpatchCursorOverride();
            }

            _cursorPatchInstalled = overlayVisible;
        }

        ForceCursorVisible = overlayVisible;

        // Pumped on its own rather than with the two panels below, because unlike them it is not gated on
        // the overlay being visible: the load it reports can be started from the hotkey with the UI shut,
        // and a progress bar nobody is updating is worse than no progress bar. Costs nothing while
        // hidden, and its subtree is four fixed nodes, so it needs none of the StructureVersion caching
        // the panels do.
        if (_progressBar is { ActiveSelf: true })
        {
            _progressBarSubtreeBuffer.Clear();
            _progressBar.CollectSubtree(_progressBarSubtreeBuffer);
            foreach (CanvasNode node in _progressBarSubtreeBuffer)
            {
                if (node.ActiveInHierarchy)
                {
                    node.Update();
                }
            }
        }

        // The overlay's uGUI panels don't receive pointer events until the player has opened the pause
        // menu at least once: InControlInputModule.allowMouseInput starts false and stays false until
        // the game's own pause code first sets it, and while it's false the module suppresses all of its
        // own click/hover dispatch even though the underlying GraphicRaycaster resolves hits correctly
        // the whole time (the raycast lands on the right widget by name, but nothing ever fires). Forced
        // true here while the overlay is open rather than waiting for the pause menu to do it.
        if (overlayVisible && EventSystem.current?.currentInputModule is InControlInputModule inControlInputModule)
        {
            inControlInputModule.allowMouseInput = true;
        }

        if (_rightPanel != null)
        {
            // Mirrors the graph overlay's own toggle-overlay/toggle-minimal-view hotkey state onto the
            // uGUI right panel, which has no IMGUI presence of its own for those hotkeys to toggle
            // directly - toggle-overlay hides everything (whole tool off), toggle-minimal-view is the
            // secondary "minimal view" toggle nested within that (see FsmGraphOverlay.Update's own
            // comment). Setting ActiveSelf from here (not from
            // the panel's own OnUpdate) is required - a node's own OnUpdate only runs while it's
            // already active, so it can never turn itself back on (see CanvasScrollbar.ShouldBeVisible
            // for the same reasoning applied to the tab strip's scrollbar).
            bool rightPanelActive = overlayVisible && _graphOverlay!.SelectionUiVisible;
            _rightPanel.ActiveSelf = rightPanelActive;

            // Everything below only affects what the panel *shows*, so it's skipped wholesale whenever
            // the panel isn't actually up - refreshing action-field values re-reads the live FSM by
            // reflection (RefreshLiveValues) and the subtree walk/per-node Update all cost real work
            // every frame, none of which is observable while the overlay is off. Setting ActiveSelf
            // above is idempotent (see CanvasNode.ActiveSelf), so the panel still deactivates cleanly on
            // the frame the overlay closes; on the frame it reopens, Refresh/RefreshLiveValues and the
            // StructureVersion-gated CollectSubtree below all re-run and bring the rows current again.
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

                // One-shot request from a transition click in the graph overlay (see
                // FsmGraphOverlay.HandleTransitionLeftClick) - consumed and cleared here rather than left on
                // the tab, so it doesn't re-fire on every subsequent frame this tab stays active.
                if (activeTab?.PendingScrollActionIndex is { } pendingScrollActionIndex)
                {
                    _rightPanel.ActiveStatePanel.ScrollToAction(pendingScrollActionIndex, activeTab.PendingScrollActionIsSearchMatch);
                    activeTab.PendingScrollActionIndex = null;
                    activeTab.PendingScrollActionIsSearchMatch = false;
                }

                // Refresh's own fsm/state/subtab cache only gates rebuilding row *structure* - it must not
                // gate the *values* those rows display, or the Load/Reset buttons (which mutate the live
                // FSM without changing which tab/state is selected) would appear to do nothing until the
                // user switches away and back. This re-reads and redisplays every already-built row's
                // current value every frame regardless of whether Refresh() just rebuilt anything.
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
            // reflection (see FsmVariableTracker.GetTracked) every frame, which is pure waste while the
            // monitor isn't drawn. RefreshRows self-heals on the first visible frame - it diffs each
            // row's value against the last displayed one and updates whatever changed while hidden.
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

        // Both panels are freely draggable/resizable now (see FsmRightPanel/FsmMonitorPanel's own
        // resize handles) - the overlay needs the monitor panel's own current rect too, alongside the
        // right panel's, so it can skip over wherever that panel actually is instead of assuming it
        // only ever sits within the right panel's own docked strip (see FsmGraphOverlay.OnGUI). The
        // panel reports this itself rather than it being rebuilt from Position/Size here: in minimal
        // view it shrinks to just the rows it's still showing (see FsmMonitorPanel.ScreenRect).
        Rect? monitorPanelScreenRect = null;
        if (_monitorPanel is { ActiveInHierarchy: true })
        {
            monitorPanelScreenRect = _monitorPanel.ScreenRect;
        }

        // The Open dropdown (Scene/Object/FSM picker) isn't clipped to the right panel's own rect and
        // can extend past it - see FsmRightPanel.OpenDropdownScreenRect - so it needs its own vignette
        // hole rather than relying on rightPanelScreenRect to cover it.
        Rect? openDropdownScreenRect = _rightPanel?.OpenDropdownScreenRect;

        // Only present while a load is running. Unlike the panels above it isn't gated on the overlay
        // being open, so the graph has to be told to leave room for it whenever it is up at all.
        Rect? progressBarScreenRect = null;
        if (_progressBar is { ActiveInHierarchy: true })
        {
            progressBarScreenRect = new Rect(_progressBar.Position.x, _progressBar.Position.y, _progressBar.Size.x, _progressBar.Size.y);
        }

        _graphOverlay?.OnGUI(
            _tabManager?.GetActive(), rightPanelScreenRect, monitorPanelScreenRect, openDropdownScreenRect, progressBarScreenRect);
    }

    // Creates a backup Event System if needed
    private void BuildRightPanel()
    {
        if (FindFirstObjectByType<EventSystem>() == null)
        {
            var eventSystemObject = new GameObject("FsmMasterEventSystem");
            eventSystemObject.AddComponent<EventSystem>();
            eventSystemObject.AddComponent<StandaloneInputModule>();
            _ownsEventSystem = true;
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
            _editManager!,
            _variableTracker!,
            () => _graphOverlay?.CurrentSnapshot,
            _log!,
            _rightPanelLayout!,
            _graphPerformance!,
            _graphColors!,
            _viewOptions!,
            new BepInExConfigValue<bool>(_autoLoadConfig!),
            _layoutSaveConfig!,
            _hotkeys!,
            () => _graphOverlay?.Hide(),
            // Null unless this build actually has a content catalog to read, which is what decides
            // whether the File menu offers a prefab browser at all.
            _prefabSource != null ? new AddressablePrefabCatalog(this) : (IFsmPrefabCatalog?)null);

        // Lets an Events-tab row be dragged onto a state in the graph (see
        // FsmActiveStatePanel.EndEventRowDrag). The panel is uGUI and the graph is legacy IMGUI, so only
        // something holding both can connect the two; the delegate is dropped along with the panel itself
        // in DestroyRightPanel.
        _rightPanel.ActiveStatePanel.ResolveGraphStateAtScreenPoint =
            (fsmKey, screenPoint) => _graphOverlay?.TryResolveStateAtScreenPoint(fsmKey, screenPoint);

        _rightPanel.ActiveSelf = false;
        _rightPanel.Build(_canvasGameObject.transform);

        _monitorPanel = new FsmMonitorPanel(_uiCommon, _variableTracker!, _monitorPanelLayout!);
        _monitorPanel.ActiveSelf = false;
        _monitorPanel.Build(_canvasGameObject.transform);

        // Built last so it draws over both panels. It starts hidden and is only shown for the duration of
        // a long-running load, so it is deliberately not tied to the overlay's visibility - the load it
        // reports can be started from a hotkey with the UI closed.
        _progressBar = new FsmProgressBar(_uiCommon);
        _progressBar.Build(_canvasGameObject.transform);
    }

    private void DestroyRightPanel()
    {
        _rightPanel?.Destroy();
        _rightPanel = null;

        _monitorPanel?.Destroy();
        _monitorPanel = null;

        _progressBar?.Destroy();
        _progressBar = null;

        if (_canvasGameObject != null)
        {
            Destroy(_canvasGameObject);
            _canvasGameObject = null;
        }

        if (_ownsEventSystem)
        {
            EventSystem? eventSystem = FindFirstObjectByType<EventSystem>();
            if (eventSystem != null)
            {
                Destroy(eventSystem.gameObject);
            }

            _ownsEventSystem = false;
        }

        _uiCommon?.Destroy();
        _uiCommon = null;
    }

    // Every prefab the game's content catalog knows about, whether or not it is currently in memory -
    // empty when this build has no catalog to read (see AddressablePrefabSource).
    internal List<string> GetCatalogPrefabKeys() => _prefabSource?.GetPrefabKeys() ?? new List<string>();

    // Whether this prefab has already been pulled out of the catalog by the mod. Not "is it resident" -
    // an asset the game loaded on its own account is not something the mod tracks - which is the right
    // question for the browser: it decides whether asking for it again would do anything.
    internal bool IsCatalogPrefabLoaded(string key) => _prefabSource?.IsLoaded(key, typeof(GameObject)) ?? false;

    // Brings one catalogued prefab into memory and rescans, which is what makes its FSMs appear in the
    // usual Prefabs bucket - discovery only ever reports what is loaded, and loading an asset is not
    // something anything notices on its own. Returns false when the prefab could not be loaded, or was
    // already resident and so has been listed all along.
    internal bool LoadCatalogPrefab(string key)
    {
        if (_prefabSource == null || !_prefabSource.TryLoadPrefab(key))
        {
            return false;
        }

        RescanLiveFsmsForDebugModLoad();
        return true;
    }

    // Every FSM template in the catalog, loaded in one go, then a rescan so the Templates bucket lists
    // all of them rather than just the ones this room's FSMs happen to reference. Templates are small
    // and there is no useful way to pick one from a list of names you cannot see the contents of, so
    // this is all-or-nothing where prefabs are one at a time. Returns how many were newly loaded.
    // Starts the load if one isn't already running - a second press while it's in flight is ignored
    // rather than starting a competing pass over the same bundles.
    internal void LoadAllCatalogTemplates()
    {
        if (_prefabSource == null || _templateLoadRoutine != null)
        {
            return;
        }

        _templateLoadRoutine = StartCoroutine(LoadAllCatalogTemplatesRoutine());
    }

    // Read out of whole bundles rather than looked up by name. The content catalog only indexes what
    // something addresses by name, and FSM templates are not addressed - they are reached as
    // dependencies of the FSMs that run them - so there is no template location to ask for. Their
    // bundles are catalogued, so those are what gets opened. See
    // AddressablePrefabSource.LoadAssetsFromBundlesRoutine, which also owns the frame-slicing; this
    // method is only the progress reporting and the rescan at the end.
    private System.Collections.IEnumerator LoadAllCatalogTemplatesRoutine()
    {
        int loaded = 0;
        _progressBar?.Show("Loading FSM templates");

        yield return _prefabSource!.LoadAssetsFromBundlesRoutine(
            _templateBundleFilter?.Value ?? "",
            typeof(FsmTemplate),
            (fraction, label) => _progressBar?.SetProgress(fraction, label),
            count => loaded = count);

        if (loaded > 0)
        {
            RescanLiveFsmsForDebugModLoad();
        }
        else
        {
            // Nothing came back, which is either the wrong filter or a catalog that isn't shaped the way
            // this expects. The summary distinguishes them, and is the thing to read before guessing.
            _prefabSource.LogCatalogSummary();
        }

        _log?.LogInfo($"[FsmMaster] Loaded {loaded} FSM template(s) from the content catalog.");
        _rightPanel?.ShowStatus(
            loaded > 0 ? $"Loaded {loaded} Templates" : "No Templates Found",
            loaded > 0 ? _uiCommon!.SuccessColor : _uiCommon!.ErrorColor);

        _progressBar?.Hide();
        _templateLoadRoutine = null;
    }

    //Debug savestates can mess with scene loading, rescan manually when savestates done
    internal void RescanLiveFsmsForDebugModLoad()
    {
        string sceneName = FsmSceneNaming.GetSafeSceneName(() => SceneManager.GetActiveScene().name, _log);
        PlayMakerFSM[] fsms = FindAllPlayMakerFsms();
        Dictionary<string, List<PlayMakerFSM>> groups = ApplyPersistedEdits(fsms, sceneName);
        _graphOverlay?.RefreshSnapshot(sceneName, fsms);
        _tabManager?.RebindAfterRefresh(groups);
    }

    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        // The scene that just loaded, not the globally-active one: a scene-pinned preset names the room
        // its FSM is standing in, and the FSMs this pass has just discovered are the ones that arrived
        // with this scene. RefreshSnapshot below keys off the active scene instead, as it always has.
        string loadedSceneName = FsmSceneNaming.GetSafeSceneName(() => scene.name, _log);
        PlayMakerFSM[] fsms = FindAllPlayMakerFsms();
        Dictionary<string, List<PlayMakerFSM>> groups = ApplyPersistedEdits(fsms, loadedSceneName);

        // Have to refresh on reload
        _graphOverlay?.RefreshSnapshot(FsmSceneNaming.GetSafeSceneName(() => SceneManager.GetActiveScene().name, _log), fsms);

        // Track dead tabs in case they come back
        _tabManager?.RebindAfterRefresh(groups);
    }

    // Every PlayMakerFSM worth listing: the ones in loaded scenes (inactive ones included - plenty of
    // objects here only enable themselves once a trigger or cutscene fires), plus the prefab templates
    // sitting in memory that no scene has ever claimed. A template is inspectable but never edited
    // through: see FsmIdentity.CollectLiveInstances.
    //
    // Both enumerations are unioned rather than each being trusted for one half of that. FindObjectsByType
    // reports scene objects only, and skips ones whose owner is flagged not to be saved; the deliberate
    // ones among those are exactly the runtime-built objects most worth inspecting, and they do have a
    // valid scene, so a union that only took sceneless objects from the second call dropped them
    // entirely. Resources.FindObjectsOfTypeAll has no such exclusion - it reports everything of the type
    // currently resident, scene objects included - so the union is deduplicated by instance ID rather than
    // by which call found it.
    //
    // What neither call can reach is a prefab that is not resident at all: this game streams its content,
    // and a template only exists as a managed object once something has asked for its asset. That bound is
    // a property of the engine's loading model, not of the query - see FsmDiscoveryCensus, which sizes it.
    private static PlayMakerFSM[] FindAllPlayMakerFsms()
    {
        PlayMakerFSM[] inScene = Object.FindObjectsByType<PlayMakerFSM>(FindObjectsInactive.Include, FindObjectsSortMode.None);

        var all = new List<PlayMakerFSM>(inScene);
        var seen = new HashSet<int>();
        foreach (PlayMakerFSM fsm in inScene)
        {
            seen.Add(fsm.GetInstanceID());
        }

        foreach (PlayMakerFSM fsm in Resources.FindObjectsOfTypeAll<PlayMakerFSM>())
        {
            if (seen.Add(fsm.GetInstanceID()))
            {
                all.Add(fsm);
            }
        }

        return all.ToArray();
    }

    //Find all edits in scene, track them, apply them
    private Dictionary<string, List<PlayMakerFSM>> ApplyPersistedEdits(PlayMakerFSM[] components, string sceneName)
    {
        if (_editManager == null || _tabManager == null)
        {
            return new Dictionary<string, List<PlayMakerFSM>>();
        }

        Dictionary<string, List<PlayMakerFSM>> groups = FsmIdentity.DiscoverFsmGroups(components);

        // Grouped instances minus the prefab templates - a template is listed and inspectable, but an
        // edit is only ever written through the copies actually placed in a scene. See
        // FsmIdentity.CollectLiveInstances.
        _editManager.ReplaceLiveInstances(FsmIdentity.CollectLiveInstances(groups));

        if (_autoLoadConfig is not { Value: true })
        {
            return groups;
        }

        // GroupContains rather than ContainsKey: a pinned tab's instance key names one member of its base
        // key's group rather than a group of its own (see FsmIdentity).
        IEnumerable<string> openFsmKeysPresent = _tabManager.Tabs
            .Select(tab => tab.FsmKey)
            .Where(key => FsmIdentity.GroupContains(groups, key));

        foreach (FsmEditSet editSet in FsmSaveDataStore.LoadLastChosen(openFsmKeysPresent, sceneName))
        {
            _editManager.ApplyEditSet(editSet);
        }

        return groups;
    }

    // Reverts a live FSM to its original state
    public void ResetFsm(string fsmKey)
    {
        _editManager?.ResetFsm(fsmKey);
        FsmSaveDataStore.ClearAllSavesForFsm(fsmKey);
    }

    // Same "Auto-Load Last Configuration" reapplication ApplyPersistedEdits does, but for one
    // FsmKey that just went live outside of a scene load (FsmEnabledPatch below) - that method's own
    // scan only ever runs at Awake/OnSceneLoaded, so a clone or pooled reactivation that appears mid-scene
    // (this feature's whole reason for existing - see FsmEnabledPatch's own comment) never got its last-
    // chosen preset reapplied at all until now. Still restricted to fsmKeys with an open tab already, same
    // as the scene-wide pass - see that method's own comment for why.
    internal void TryAutoLoadForFsmKey(string fsmKey)
    {
        if (_editManager == null || _tabManager == null || _autoLoadConfig is not { Value: true })
        {
            return;
        }

        // Every open tab on this key, pinned copies included - a pinned tab's instance key shares the base
        // key the activation hook reports (see FsmIdentity), and its own last-chosen save is what should
        // come back for it.
        List<string> keysToLoad = _tabManager.Tabs
            .Select(tab => tab.FsmKey)
            .Where(key => FsmIdentity.BaseKeyOf(key) == fsmKey)
            .Distinct()
            .ToList();
        if (keysToLoad.Count == 0)
        {
            return;
        }

        string sceneName = FsmSceneNaming.GetSafeSceneName(() => SceneManager.GetActiveScene().name, _log);
        foreach (FsmEditSet editSet in FsmSaveDataStore.LoadLastChosen(keysToLoad, sceneName))
        {
            _editManager.ApplyEditSet(editSet);
        }
    }
}

// Hook preprocess to apply edits to inactive objects
[HarmonyPatch(typeof(Fsm), "Preprocess", new System.Type[] { })]
internal static class FsmActivatedPatch
{
    [HarmonyPostfix]
    private static void Postfix(Fsm __instance)
    {
        if (FsmMasterPlugin.ActiveEditManagerForPatches is not { } editManager)
        {
            return;
        }

        PlayMakerFSM? component = __instance.FsmComponent;
        if (component == null)
        {
            return;
        }

        string fsmKey = FsmIdentity.GetFsmKey(component);

        // Playmaker can hold a stale reference to an FSM
        editManager.ReconcileAndApplyLiveInstance(fsmKey, __instance);
    }
}

// PlayMakerFSM.OnEnable (not just Fsm.Preprocess above) is what actually catches every FSM that
// becomes live. Two separate reasons Preprocess alone isn't enough:
//  - Pooled objects (common for enemies/projectiles in this game) get SetActive(false)'d and later
//    reactivated without ever re-running Awake()/Preprocess(), since Unity only calls Awake() once per
//    object's lifetime.
//  - Fsm.preprocessed is [SerializeField] (confirmed via decompiled PlayMaker source), so Unity's
//    Instantiate clones it verbatim from the source object - cloning an already-preprocessed template
//    (e.g. any "Preprocessed"-bucket object) produces a clone that starts with preprocessed already
//    true and therefore never runs Preprocess() at all, not even once.
// OnEnable has no such gate and fires reliably regardless - the initial activation (right after
// Preprocess, since Unity always runs Awake before OnEnable, when Preprocess does run) and every
// subsequent pooled reuse or preprocessed-clone case alike - matching what PlayMakerFSM's own static
// FsmList registry relies on for the same reason (see fsmList.Add(this) in its own OnEnable). Redoes
// the same reconcile-and-apply pairing FsmActivatedPatch does above, not just the snapshot add - a
// clone that never runs Preprocess also never registers itself into FsmEditManager's live-instance
// tracking any other way, which otherwise means every edit against it silently no-ops (GetLiveInstances
// returns empty).
[HarmonyPatch(typeof(PlayMakerFSM), "OnEnable")]
internal static class FsmEnabledPatch
{
    [HarmonyPostfix]
    private static void Postfix(PlayMakerFSM __instance)
    {
        FsmMasterPlugin.ActiveGraphOverlayForPatches?.TryAddFsm(__instance);

        if (FsmMasterPlugin.ActiveEditManagerForPatches is { } editManager && __instance.Fsm is { } fsm)
        {
            string fsmKey = FsmIdentity.GetFsmKey(__instance);
            editManager.ReconcileAndApplyLiveInstance(fsmKey, fsm);

            FsmMasterPlugin.ActiveInstanceForPatches?.TryAutoLoadForFsmKey(fsmKey);
        }
    }
}

// Wait to fire first run UI so mods can override it
[HarmonyPatch(typeof(GameManager), nameof(GameManager.SetLoadedGameData), typeof(SaveGameData), typeof(int))]
internal static class GameFileLoadedPatch
{
    [HarmonyPostfix]
    private static void Postfix()
    {
        if (FsmMasterPlugin.ActiveInstanceForPatches is { } instance)
        {
            instance.ShowFirstRunUiIfNeeded();
        }
    }
}

// Fsm.ProcessEvent is where an event either finds a transition or is dropped, and PlayMaker reports the
// difference nowhere else - no callback, no return value. Forwarded through Core's FsmEventDispatchBridge
// so FsmEditManager can notice a state firing an event whose transition FsmMaster has disabled and let the
// state fall through to its next action rather than stall on it.
//
// This runs on every event of every live FSM in the game, so the Listening check comes first and is
// deliberately a plain static bool read: it stays false until some FSM actually has a disabled transition,
// which for most sessions is the whole time.
[HarmonyPatch(typeof(Fsm), nameof(Fsm.ProcessEvent), new System.Type[] { typeof(FsmEvent), typeof(FsmEventData) })]
internal static class FsmEventProcessedPatch
{
    [HarmonyPostfix]
    private static void Postfix(Fsm __instance, FsmEvent fsmEvent)
    {
        if (!FsmEventDispatchBridge.Listening)
        {
            return;
        }

        FsmEventDispatchBridge.RaiseEventProcessed(__instance, fsmEvent);
    }
}

internal static class ForceCursorVisiblePatch
{
    internal static void Prefix(ref bool value)
    {
        if (FsmMasterPlugin.ForceCursorVisible)
        {
            value = true;
        }
    }
}
