// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;

namespace FsmMaster;

// Composition root for FsmMaster's right-side uGUI panel - anchored top-right. Contains the title bar
// (drag-to-reposition), the File/Edit/View/Settings menu bar, the File menu's Scene/Object/FSM
// dropdown, the FSM tab strip, the Actions/Events/Variables active-state panel, and
// a resize handle in the bottom-left corner (bottom-left, not bottom-right, since this panel is
// docked flush against the right edge of the screen - see OnResizeDragged) - drag/resize handling
// mirrors FsmMonitorPanel's own (title-bar drag surface, corner CanvasResizeHandle), the one
// difference being this panel has no separate "locked" state to gate on. Per-tab graph visibility
// (minimize) lives on each tab in the strip below rather than anywhere in the menu bar - see
// FsmTabStripPanel's minimize button and FsmTabState.IsMinimized.
//
// The menu bar replaced a flat row of six buttons (Open/Save/Load/Undo/Reset/Auto), which was already
// full at the panel's minimum width. Menus are four independent FsmMenuDropdowns plus the
// one-open-at-a-time/hover-to-switch behavior in UpdateMenuInteraction; the three popups the File menu
// opens still anchor to a button in this panel's own coordinate space (the File title), which is what
// keeps FsmOpenDropdown/FsmExportDialog/FsmImportDialog's own positioning unchanged.
internal sealed class FsmRightPanel : CanvasPanel
{
    private const int PanelWidth = 355;
    private const int PanelHeight = 850;
    private const int ScreenMargin = 0;
    private const float TitleBarHeightDesign = 22f;
    private const float MenuBarHeight = 24f;
    private const float MenuTitleGap = 2f;
    private const float SectionGap = 8f;
    private const float ResizeHandleSizeDesign = 14f;
    private const int MinPanelWidth = 260;
    private const int MinPanelHeight = 320;
    private const float TitleTextWidthDesign = 90f;
    private const float StatusDurationSeconds = 5f;
    private const float CloseAllButtonSizeDesign = 16f;
    private const float CloseAllButtonMargin = 6f;

    private static float TitleBarHeight => UICommon.ScaleHeight(TitleBarHeightDesign);
    private static float ResizeHandleSize => UICommon.ScaleWidth(ResizeHandleSizeDesign);
    private static float MinWidth => UICommon.ScaleWidth(MinPanelWidth);
    private static float MinHeight => UICommon.ScaleHeight(MinPanelHeight);
    private static float TitleTextWidth => UICommon.ScaleWidth(TitleTextWidthDesign);
    private static float CloseAllButtonSize => UICommon.ScaleWidth(CloseAllButtonSizeDesign);

    // Per-title widths, in menu-bar order (File, Edit, View, Settings) - left-packed at a width each
    // label actually needs rather than stretched into four equal columns, which "Settings" doesn't fit
    // at the panel's minimum width.
    private static readonly float[] MenuTitleWidths = { 40f, 42f, 46f, 68f };

    // Topmost y-coordinate any content below the title bar starts from - the button row's own former
    // literal `10f` margin, now offset underneath the title bar rather than the panel's own top edge.
    // The status line now shares the title row itself (see LayoutMenuBar) rather than reserving a
    // separate row beneath it, so this is just the title bar height plus a small gap.
    private static float ContentTop => TitleBarHeight + 6f;

    public FsmTabStripPanel TabStrip { get; }
    public FsmActiveStatePanel ActiveStatePanel { get; }

    // The Open dropdown is a child of this panel but isn't clipped to its parent's rect - it grows
    // taller/wider than the panel's own Size as scenes/objects/FSMs are listed (see
    // FsmOpenDropdown.RebuildRows), and the panel itself can be resized down to MinWidth/MinHeight,
    // both of which routinely leave part of the dropdown sticking out past the panel's base rect.
    // Exposed here so FsmMasterPlugin.OnGUI can pass it to the graph overlay's vignette as its own
    // hole, alongside the panel's base rect - see FsmGraphOverlay.DrawVignette, which otherwise has
    // no way to know the dropdown extends past the rect it's already cutting a hole for.
    public Rect? OpenDropdownScreenRect => _openDropdown.ActiveInHierarchy
        ? new Rect(_openDropdown.Position.x, _openDropdown.Position.y, _openDropdown.Size.x, _openDropdown.Size.y)
        : null;

    private readonly UICommon _ui;
    private readonly CanvasImage _background;
    private readonly CanvasButton _dragSurface;
    private readonly CanvasText _titleText;
    private readonly CanvasText _statusText;
    private readonly CanvasButton _closeAllButton;
    private readonly CanvasButton[] _menuTitles;
    private readonly FsmMenuDropdown[] _menus;
    private readonly FsmViewOptions _viewOptions;

    // Every checkable row in the View menu, paired with the flag it displays - see SyncViewMenuRows.
    private readonly List<ViewMenuRow> _viewMenuRows = new();

    private sealed class ViewMenuRow
    {
        public readonly FsmMenuDropdown.Row Row;
        public readonly Func<bool> Read;

        public ViewMenuRow(FsmMenuDropdown.Row row, Func<bool> read)
        {
            Row = row;
            Read = read;
        }
    }

    private readonly FsmOpenDropdown _openDropdown;
    private readonly FsmExportDialog _exportDialog;
    private readonly FsmImportDialog _importDialog;
    private readonly FsmPreferencesDialog _preferencesDialog;
    private readonly FsmToggleListDialog _panelsDialog;
    private readonly FsmToggleListDialog _docksDialog;
    private readonly CanvasResizeHandle _resizeHandle;
    private readonly IFsmPanelLayoutConfig _layout;

    private int _lastScreenWidth = -1;
    private int _lastScreenHeight = -1;
    private float _statusHideAtUnscaledTime;

    public FsmRightPanel(UICommon ui, FsmTabManager tabManager, FsmEditManager editManager, FsmVariableTracker tracker, Func<FsmSnapshot?> getSnapshot, IFsmLog logger, IFsmPanelLayoutConfig layout, IFsmGraphPerformanceConfig performance, FsmViewOptions viewOptions, IFsmConfigValue<bool> autoLoadConfig, List<IFsmHotkey> hotkeys, Action onCloseAll)
        : base("FsmRightPanel")
    {
        _ui = ui;
        _layout = layout;
        _viewOptions = viewOptions;
        Reposition();

        _background = Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.PanelBackground });
        _background.AddBorder(ui.PanelBorder);

        _dragSurface = Add(new CanvasButton("DragSurface", ui) { Tint = Color.clear });
        _dragSurface.RemoveBorder();

        _titleText = Add(new CanvasText("Title", ui) { Text = "FsmMaster" });
        _titleText.Font = ui.HeaderFont;
        _titleText.FontStyle = FontStyle.Bold;
        _titleText.Alignment = TextAnchor.MiddleLeft;

        // Hidden until ConfirmSave/ConfirmLoad calls ShowStatus - starts inactive rather than with
        // empty text so it never briefly flashes an empty bold row at startup.
        _statusText = Add(new CanvasText("StatusText", ui) { Text = "" });
        _statusText.FontStyle = FontStyle.Bold;
        _statusText.Alignment = TextAnchor.MiddleCenter;
        _statusText.ActiveSelf = false;

        // Top-right close control, same red-background/white-glyph style as the tab strip's own close
        // "x" (FsmTabStripPanel) and the Sequencer block's close "x" (FsmActiveStatePanel) - a one-way
        // "turn the whole tool off" action, equivalent to pressing the toggle-overlay hotkey while the
        // overlay is on. Added after _dragSurface (built above) so it renders/hit-tests on top of it -
        // otherwise the drag surface's own full-title-bar-width hit area would swallow the click.
        _closeAllButton = Add(new CanvasButton("CloseAllButton", ui));
        _closeAllButton.Tint = ui.DestructiveColor;
        _closeAllButton.Text.Text = "x";
        _closeAllButton.Text.Color = Color.white;
        _closeAllButton.OnClicked += () => onCloseAll();

        CanvasButton fileTitle = AddMenuTitle("File");
        CanvasButton editTitle = AddMenuTitle("Edit");
        CanvasButton viewTitle = AddMenuTitle("View");
        CanvasButton settingsTitle = AddMenuTitle("Settings");

        // Every row's callback runs at click time, so referencing _openDropdown/_exportDialog/_importDialog
        // (all constructed further down) through a lambda rather than a method group is deliberate - the
        // null-forgiving operator is what tells the compiler's flow analysis that, which only sees a
        // field it hasn't reached the assignment for yet.
        FsmMenuDropdown fileMenu = Add(new FsmMenuDropdown(ui, "FileMenu", fileTitle));
        fileMenu.AddRow("Open Fsm", () => _openDropdown!.Toggle());
        fileMenu.AddRow("Fsm Picker", StartObjectPick);
        fileMenu.AddRow("Export Edit Set", () => OpenExportDialog(tabManager, logger));
        fileMenu.AddRow("Import Edit Set", () => OpenImportDialog(tabManager, logger));

        FsmMenuDropdown editMenu = Add(new FsmMenuDropdown(ui, "EditMenu", editTitle));
        editMenu.AddRow("Undo", () => UndoActiveTab(tabManager, editManager, logger));
        editMenu.AddRow("Redo", () => RedoActiveTab(tabManager, editManager, logger));
        editMenu.AddRow("Reset Layout", () => ResetActiveLayout(tabManager, editManager, logger));
        editMenu.AddRow("Reset", () => ResetActiveTab(tabManager, editManager, logger));

        FsmMenuDropdown viewMenu = Add(new FsmMenuDropdown(ui, "ViewMenu", viewTitle));

        // Panels and Docks used to expand inline as FsmMenuDropdown submenus; both now open a separate
        // FsmToggleListDialog instead (built further down alongside the other popups, reached through a
        // lambda for the same reason the File menu's rows are), so each row's own click is a plain
        // command row rather than a group header - it closes the View menu the same as any other row.
        viewMenu.AddRow("Panels", () => _panelsDialog!.Toggle());
        viewMenu.AddRow("Docks", () => _docksDialog!.Toggle());

        AddViewToggleRow(viewMenu, null, "Internal Fields", () => _viewOptions.ShowInternalFields, on => _viewOptions.ShowInternalFields = on);
        AddViewToggleRow(viewMenu, null, "Tooltips", () => _viewOptions.ShowTooltips, on => _viewOptions.ShowTooltips = on);
        AddViewToggleRow(viewMenu, null, "Full Object Path", () => _viewOptions.ShowFullObjectPath, on => _viewOptions.ShowFullObjectPath = on);

        FsmMenuDropdown settingsMenu = Add(new FsmMenuDropdown(ui, "SettingsMenu", settingsTitle));

        // Constructed further down alongside the other popups, so this reaches it through a lambda for
        // the same reason the File menu's rows do - see that block's own comment. Auto Load Last Edits
        // (the old "Auto Load Config" row) lives inside that dialog now rather than here.
        settingsMenu.AddRow("Preferences", () => _preferencesDialog!.Toggle());

        _menuTitles = new[] { fileTitle, editTitle, viewTitle, settingsTitle };
        _menus = new[] { fileMenu, editMenu, viewMenu, settingsMenu };
        for (int i = 0; i < _menuTitles.Length; i++)
        {
            int index = i;
            _menuTitles[i].OnClicked += () => ToggleMenu(index);
        }

        LayoutMenuBar();

        TabStrip = Add(new FsmTabStripPanel(ui, tabManager));
        LayoutTabStrip();

        ActiveStatePanel = Add(new FsmActiveStatePanel(ui, editManager, tracker, logger, viewOptions, (msg, color) => ShowStatus(msg, color)));
        LayoutActiveStatePanel();

        // Added last so they render/hit-test on top of the tab strip and active-state panel below them
        // whenever shown (later-added siblings render in front - see CanvasButton's own hover border for
        // the same convention). Each one additionally calls SetAsLastSibling on itself when shown, so
        // this stays true even if a future change adds more children to this panel after construction -
        // which is also what lets the menus themselves be added further up and still open on top.
        //
        // All three anchor to the File title, the menu that opens them. An anchor is only used for a
        // popup's own outside-click exclusion and (for the two dialogs) its position, and the title sits
        // where the old Open/Save/Load buttons did, so each one still appears just under the menu bar.
        _openDropdown = Add(new FsmOpenDropdown(ui, tabManager, getSnapshot, fileTitle, msg => ShowStatus(msg, _ui.SuccessColor)));
        _openDropdown.LocalPosition = new Vector2(10f, ContentTop + MenuBarHeight + 4f);

        _exportDialog = Add(new FsmExportDialog(ui, fileTitle));
        _exportDialog.OnSave += (sceneName, fsmKey, saveName) => ConfirmSave(editManager, logger, sceneName, fsmKey, saveName);
        _exportDialog.OnCopyJson += fsmKey => CopyActiveEditsToClipboard(editManager, logger, fsmKey, asCSharp: false);
        _exportDialog.OnCopyCSharp += fsmKey => CopyActiveEditsToClipboard(editManager, logger, fsmKey, asCSharp: true);

        _importDialog = Add(new FsmImportDialog(ui, fileTitle));
        _importDialog.OnSelected += (sceneName, fsmKey, saveName) => ConfirmLoad(editManager, logger, sceneName, fsmKey, saveName);
        _importDialog.OnPaste += fsmKey => ConfirmPaste(editManager, logger, fsmKey);

        // Anchored on the Settings title for the same reason the three above are anchored on File: the
        // menu that opens it. Unlike them it clamps itself into this panel's rect on open, the Settings
        // title being far enough right that it would otherwise hang off the edge.
        _preferencesDialog = Add(new FsmPreferencesDialog(ui, performance, autoLoadConfig, hotkeys, settingsTitle));

        // Anchored on the View title, the menu that opens them - same reasoning as Preferences above.
        // Main Panel is this very panel, so switching it off would ordinarily leave no control able to
        // switch it back on. It doesn't, because it isn't a flag of its own: it's the graph overlay's
        // minimal-view state, which the toggle-minimal-view hotkey drives too - see FsmViewOptions.
        _panelsDialog = Add(new FsmToggleListDialog(ui, "Panels", viewTitle, msg => ShowStatus(msg, _ui.ErrorColor)));
        _panelsDialog.AddRow("Main Panel", () => _viewOptions.ShowMainPanel, on => _viewOptions.ShowMainPanel = on);
        _panelsDialog.AddRow("Monitor Panel", () => _viewOptions.ShowMonitorPanel, on => _viewOptions.ShowMonitorPanel = on);

        // The active-state panel's own sub-tab strip, one row per tab. Turning the last remaining one off
        // is refused rather than offered and then half-honored.
        _docksDialog = Add(new FsmToggleListDialog(ui, "Docks", viewTitle, msg => ShowStatus(msg, _ui.ErrorColor)));
        _docksDialog.AddRow("Actions", () => _viewOptions.ShowActionsDock, on => _viewOptions.ShowActionsDock = on, RefuseTurningOffLastDock);
        _docksDialog.AddRow("Events", () => _viewOptions.ShowEventsDock, on => _viewOptions.ShowEventsDock = on, RefuseTurningOffLastDock);
        _docksDialog.AddRow("Variables", () => _viewOptions.ShowVariablesDock, on => _viewOptions.ShowVariablesDock = on, RefuseTurningOffLastDock);
        _docksDialog.AddRow("Sequencer", () => _viewOptions.ShowSequencerDock, on => _viewOptions.ShowSequencerDock = on, RefuseTurningOffLastDock);

        _resizeHandle = Add(new CanvasResizeHandle("ResizeHandle", ui));
        _resizeHandle.OnDragDelta += OnResizeDragged;
        _resizeHandle.OnDragEnd += OnResizeDragEnded;
        LayoutResizeHandle();

        OnUpdate += ReflowOnResolutionChange;
        OnUpdate += UpdateStatusTimeout;
        OnUpdate += UpdateMenuInteraction;
    }

    // File > Fsm Picker: hands the gesture over to the graph overlay, which owns the screen-space
    // drawing and the mouse handling it needs, and which also lists the clicked object's FSMs at the cursor
    // once the pick completes (see FsmGraphOverlay's pick mode and its pick menu) - nothing comes back to
    // this panel. Any popup still up is closed first: the pick highlight is drawn over the whole screen and
    // every one of these would sit on top of it while covering part of what's being aimed at.
    private void StartObjectPick()
    {
        _openDropdown.ActiveSelf = false;
        _viewOptions.ObjectPickActive = true;
        ShowStatus("Click An Object", _ui.AccentColor);
    }

    public override void Build(Transform? rootParent = null)
    {
        base.Build(rootParent);
        _dragSurface.AddEventTrigger(EventTriggerType.Drag, OnDragged);
        _dragSurface.AddEventTrigger(EventTriggerType.EndDrag, OnDragEnded);
    }

    private void OnDragged(PointerEventData eventData)
    {
        Vector2 next = new(LocalPosition.x + eventData.delta.x, LocalPosition.y - eventData.delta.y);
        next.x = Mathf.Clamp(next.x, 0f, Mathf.Max(0f, Screen.width - Size.x));
        next.y = Mathf.Clamp(next.y, 0f, Mathf.Max(0f, Screen.height - Size.y));
        LocalPosition = next;
    }

    // Persists once per drag gesture (not per-frame - see CanvasResizeHandle.OnDragEnd's own comment
    // for why) rather than every OnDragged delta, so dragging the panel doesn't hammer the config file
    // with a write on every mouse-move event.
    private void OnDragEnded(PointerEventData _)
    {
        _layout.Position.Value = LocalPosition;
    }

    // Bottom-LEFT corner drag, not bottom-right: this panel is docked flush against the right edge of
    // the screen (Reposition anchors LocalPosition.x to Screen.width - Size.x), so there's essentially
    // no room to grow rightward - a bottom-right handle would hit the screen edge almost immediately.
    // Width therefore grows/shrinks by keeping the RIGHT edge fixed and moving the LEFT edge instead
    // (dragging the handle left grows the panel, right shrinks it); height still grows downward, which
    // has plenty of room since the panel is only pinned to the top of the screen.
    private void OnResizeDragged(Vector2 delta)
    {
        float rightEdge = LocalPosition.x + Size.x;
        float newWidth = Mathf.Clamp(Size.x - delta.x, MinWidth, Mathf.Max(MinWidth, rightEdge));
        float newHeight = Mathf.Clamp(Size.y - delta.y, MinHeight, Mathf.Max(MinHeight, Screen.height - LocalPosition.y));

        LocalPosition = new Vector2(rightEdge - newWidth, LocalPosition.y);
        Size = new Vector2(newWidth, newHeight);

        LayoutMenuBar();
        LayoutTabStrip();
        LayoutActiveStatePanel();
        LayoutResizeHandle();
    }

    // Persists once per resize gesture, matching OnDragEnded above - both Size and LocalPosition, since
    // this resize's own right-edge-fixed math (see OnResizeDragged) moves LocalPosition.x too.
    private void OnResizeDragEnded()
    {
        _layout.Position.Value = LocalPosition;
        _layout.Size.Value = Size;
    }

    private void LayoutResizeHandle()
    {
        _resizeHandle.LocalPosition = new Vector2(0f, Size.y - ResizeHandleSize);
        _resizeHandle.Size = new Vector2(ResizeHandleSize, ResizeHandleSize);
    }

    // Pressing the toggle-overlay/toggle-minimal-view hotkeys (see FsmGraphOverlay.Update) can hide
    // this whole panel while a text field somewhere inside ActiveStatePanel is focused -
    // GameObject.SetActive(false) on an ancestor doesn't
    // reliably fire the focused InputField's own onEndEdit, so this is the explicit release path that
    // stops FsmMaster's own hotkeys and (best-effort) the player's input lock from getting stuck.
    protected override void OnUpdateActive()
    {
        if (!ActiveSelf)
        {
            CanvasTextField.ForceReleaseFocus();
        }

        base.OnUpdateActive();
    }

    // Both operate on whichever tab is currently active, no-op when nothing is open. Scene name comes
    // from the FSM's own scene (active.Component.gameObject.scene.name), not the globally-active
    // scene, matching how FsmSaveDataStore/FsmDrilldownHierarchy already key by gameObject.scene.name.
    // Neither one persists/loads anything itself - each just opens the corresponding popup
    // (FsmExportDialog's text field, FsmImportDialog's row list), which raises OnSave/OnSelected once
    // the user actually picks a name - see ConfirmSave/ConfirmLoad below.
    private void OpenExportDialog(FsmTabManager tabManager, IFsmLog logger)
    {
        FsmTabState? active = tabManager.GetActive();
        if (active?.Component == null)
        {
            logger.LogInfo("[FsmMaster] Export: no active tab.");
            return;
        }

        string sceneName = FsmSceneNaming.GetSafeSceneName(() => active.Component.gameObject.scene.name, logger);
        string defaultName = FsmSaveDataStore.GetLastChosenSaveName(sceneName, active.FsmKey) ?? "";
        _exportDialog.Show(sceneName, active.FsmKey, defaultName);
    }

    private void OpenImportDialog(FsmTabManager tabManager, IFsmLog logger)
    {
        FsmTabState? active = tabManager.GetActive();
        if (active?.Component == null)
        {
            logger.LogInfo("[FsmMaster] Import: no active tab.");
            return;
        }

        string sceneName = FsmSceneNaming.GetSafeSceneName(() => active.Component.gameObject.scene.name, logger);
        _importDialog.Show(sceneName, active.FsmKey);
    }

    // Export dialog's Copy As JSON/C# buttons: puts fsmKey's current edit set straight on the system
    // clipboard, no save-slot name needed - for pasting a repro into a bug report or, for the C# form,
    // baking a preset straight into a loader's own source (see FsmCSharpExporter). fsmKey comes from
    // whichever tab was active when the dialog opened (see OpenExportDialog/FsmExportDialog.Show), not
    // re-resolved against the currently active tab - the dialog can outlive a tab switch while it's open.
    // Reuses FsmEditManager.GetActiveEditSet the same way ConfirmSave does, rather than requiring the FSM
    // to still be live - an already-open tab's edits should stay exportable even if its GameObject went
    // away this session.
    private void CopyActiveEditsToClipboard(FsmEditManager editManager, IFsmLog logger, string fsmKey, bool asCSharp)
    {
        FsmEditSet editSet = editManager.GetActiveEditSet(fsmKey) ?? new FsmEditSet { FsmKey = fsmKey };
        if (editSet.IsEmpty)
        {
            logger.LogInfo($"[FsmMaster] Copy Edits: '{fsmKey}' has no edits to export.");
            ShowStatus("No Edits To Copy", _ui.ErrorColor);
            return;
        }

        string text = asCSharp ? FsmCSharpExporter.ToCSharp(editSet) : FsmSaveDataStore.ToJson(editSet);
        GUIUtility.systemCopyBuffer = text;
        logger.LogInfo($"[FsmMaster] Copied edits for '{fsmKey}' as {(asCSharp ? "C#" : "JSON")}:\n{text}");
        ShowStatus(asCSharp ? "Copied As C#" : "Copied As JSON", _ui.SuccessColor);
    }

    // Saves the active edit set for fsmKey under the user-chosen name and remembers it as the
    // configuration to auto-reapply for (sceneName, fsmKey) next time this scene loads (see
    // FsmSaveDataStore.SetLastChosenSaveName / FsmMasterPlugin.ApplyPersistedEditsForScene).
    private void ConfirmSave(FsmEditManager editManager, IFsmLog logger, string sceneName, string fsmKey, string saveName)
    {
        string filePath = FsmSaveDataStore.GetFilePath(sceneName, fsmKey, saveName);
        FsmEditSet editSet = editManager.GetActiveEditSet(fsmKey) ?? new FsmEditSet { FsmKey = fsmKey };

        try
        {
            string json = FsmSaveDataStore.Save(sceneName, saveName, editSet);
            FsmSaveDataStore.SetLastChosenSaveName(sceneName, fsmKey, saveName);
            logger.LogInfo($"[FsmMaster] Saved '{saveName}' for '{fsmKey}' in scene '{sceneName}' to '{filePath}':\n{json}");
            ShowStatus("Config Saved", _ui.SuccessColor);
        }
        catch (Exception ex)
        {
            // Surfaces I/O failures (e.g. a persistentDataPath the process can't write to) with the
            // exact resolved path instead of letting the exception disappear into Unity's UI event
            // dispatch unattributed - this was reported to silently no-op on Mac with no visible cause.
            logger.LogError($"[FsmMaster] Save failed for '{saveName}' ('{fsmKey}' in scene '{sceneName}') at '{filePath}': {ex}");
            ShowStatus("Save Failed", _ui.ErrorColor);
        }
    }

    // Applies the chosen named save to the live FSM and remembers it as the last-chosen configuration
    // for (sceneName, fsmKey), same as ConfirmSave.
    private void ConfirmLoad(FsmEditManager editManager, IFsmLog logger, string sceneName, string fsmKey, string saveName)
    {
        string filePath = FsmSaveDataStore.GetFilePath(sceneName, fsmKey, saveName);

        try
        {
            FsmEditSet? editSet = FsmSaveDataStore.Load(sceneName, fsmKey, saveName);
            if (editSet == null)
            {
                logger.LogInfo($"[FsmMaster] Load: '{saveName}' not found for '{fsmKey}' in scene '{sceneName}' (looked at '{filePath}').");
                ShowStatus("Load Failed", _ui.ErrorColor);
                return;
            }

            editManager.ApplyEditSet(editSet);

            // The rows currently on screen were built from the pre-load action list and nothing about the
            // panel's own selection changed, so without this the loaded configuration stays invisible
            // until something else forces a rebuild. Structural edits are what make this obvious - a
            // field override reads its value live every frame and updates itself, but an added, removed,
            // or reordered action only exists as a row that has to be rebuilt.
            ActiveStatePanel.RebuildAfterExternalEdit();
            FsmSaveDataStore.SetLastChosenSaveName(sceneName, fsmKey, saveName);
            logger.LogInfo($"[FsmMaster] Loaded '{saveName}' for '{fsmKey}' in scene '{sceneName}' from '{filePath}'.");
            ShowStatus("Config Loaded", _ui.SuccessColor);
        }
        catch (Exception ex)
        {
            logger.LogError($"[FsmMaster] Load failed for '{saveName}' ('{fsmKey}' in scene '{sceneName}') at '{filePath}': {ex}");
            ShowStatus("Load Failed", _ui.ErrorColor);
        }
    }

    // Import dialog's Paste From Clipboard button - the counterpart to CopyActiveEditsToClipboard's JSON
    // form. The clipboard's own FsmKey (whatever FSM it was originally copied from) is deliberately
    // overwritten with fsmKey rather than trusted: pasting is a "apply this to the tab I have open right
    // now" gesture, not a "route to whichever FSM the JSON happens to name" one, and a mismatched FsmKey
    // would otherwise leave ApplyEditSet's live-instance lookup finding nothing.
    private void ConfirmPaste(FsmEditManager editManager, IFsmLog logger, string fsmKey)
    {
        // Trim-then-IsNullOrEmpty rather than IsNullOrWhiteSpace - not available on net35 (see CLAUDE.md's
        // net35-safe-idioms rule), and this file builds against it even though only the HK loaders that
        // still target net35 actually run it.
        string clipboard = (GUIUtility.systemCopyBuffer ?? "").Trim();
        FsmEditSet? editSet = string.IsNullOrEmpty(clipboard) ? null : FsmSaveDataStore.FromJson(clipboard);
        if (editSet == null)
        {
            logger.LogInfo($"[FsmMaster] Paste: clipboard did not contain a valid edit set for '{fsmKey}'.");
            ShowStatus("Paste Failed", _ui.ErrorColor);
            return;
        }

        editSet.FsmKey = fsmKey;

        try
        {
            editManager.ApplyEditSet(editSet);

            // Same reasoning as ConfirmLoad's own call - a structural edit only shows up once the rows
            // are rebuilt, and nothing about the panel's own selection changed to force one.
            ActiveStatePanel.RebuildAfterExternalEdit();
            logger.LogInfo($"[FsmMaster] Pasted edit set for '{fsmKey}' from clipboard.");
            ShowStatus("Edits Pasted", _ui.SuccessColor);
        }
        catch (Exception ex)
        {
            logger.LogError($"[FsmMaster] Paste failed for '{fsmKey}': {ex}");
            ShowStatus("Paste Failed", _ui.ErrorColor);
        }
    }

    // Drives the top-of-panel save/load status line - shown for durationSeconds then hidden by
    // UpdateStatusTimeout below. Unscaled time, not Time.time, so the message still counts down and
    // clears normally even if something elsewhere sets Time.timeScale to 0. Internal rather than
    // private so FsmMasterPlugin can also surface a one-off message here (the first-run hotkey hint,
    // which passes a longer duration than the default save/load feedback below).
    internal void ShowStatus(string text, Color color, float durationSeconds = StatusDurationSeconds)
    {
        _statusText.Text = text;
        _statusText.Color = color;
        _statusText.ActiveSelf = true;
        _statusHideAtUnscaledTime = Time.unscaledTime + durationSeconds;
    }

    private void UpdateStatusTimeout()
    {
        if (_statusText.ActiveSelf && Time.unscaledTime >= _statusHideAtUnscaledTime)
        {
            _statusText.ActiveSelf = false;
        }
    }

    // Pops the active tab's most recent undoable edit, if any - a no-op (with a log line) when the
    // active FSM has no edit history, matching Save/Load's own "no active tab" no-op shape.
    private void UndoActiveTab(FsmTabManager tabManager, FsmEditManager editManager, IFsmLog logger)
    {
        FsmTabState? active = tabManager.GetActive();
        // Only active == null (no tab open) bails here - unlike Save/Load above, this never touches
        // active.Component, so a disconnected tab (Component null/IsLive false after its FSM's
        // GameObject went away) must still be able to undo/reset by FsmKey alone. Gating on Component
        // the same way Save/Load do left a disconnected tab's edits permanently un-undoable/un-resettable
        // once its FSM disappeared - the active edit set (and this mod's "Fsm Edits Active" indicator)
        // would then never clear for that FsmKey.
        if (active == null)
        {
            logger.LogInfo("[FsmMaster] Undo: no active tab.");
            return;
        }

        if (!editManager.HasUndo(active.FsmKey))
        {
            logger.LogInfo($"[FsmMaster] Undo: nothing to undo for '{active.FsmKey}'.");
            return;
        }

        editManager.Undo(active.FsmKey);

        // Same reasoning as ConfirmLoad's own call: a field override re-reads its value live every
        // frame and corrects itself, but undoing an added, removed or reordered action only shows up
        // once the rows are rebuilt, and nothing about the panel's own selection changed to force one.
        ActiveStatePanel.RebuildAfterExternalEdit();
        logger.LogInfo($"[FsmMaster] Undid last edit for '{active.FsmKey}'.");
        ShowStatus("Edit Undone", _ui.SuccessColor);
    }

    // Replays the most recently undone edit for the active tab - the exact mirror of UndoActiveTab, off
    // the stack that one fills, and with the same "only active.FsmKey is needed" reasoning about a
    // disconnected tab. Not every undone edit leaves something redoable behind (see
    // FsmEditManager.Replay), so "nothing to redo" is a normal outcome even right after an undo.
    private void RedoActiveTab(FsmTabManager tabManager, FsmEditManager editManager, IFsmLog logger)
    {
        FsmTabState? active = tabManager.GetActive();
        if (active == null)
        {
            logger.LogInfo("[FsmMaster] Redo: no active tab.");
            return;
        }

        if (!editManager.HasRedo(active.FsmKey))
        {
            logger.LogInfo($"[FsmMaster] Redo: nothing to redo for '{active.FsmKey}'.");
            return;
        }

        editManager.Redo(active.FsmKey);
        ActiveStatePanel.RebuildAfterExternalEdit();
        logger.LogInfo($"[FsmMaster] Redid last undone edit for '{active.FsmKey}'.");
        ShowStatus("Edit Redone", _ui.SuccessColor);
    }

    // Reverts every edit made this session on the active tab's FSM back to its pristine, as-loaded
    // values (FsmEditManager.ResetFsm) - distinct from Undo, which only steps back one edit at a time.
    private void ResetActiveTab(FsmTabManager tabManager, FsmEditManager editManager, IFsmLog logger)
    {
        FsmTabState? active = tabManager.GetActive();
        // See UndoActiveTab's comment above - Reset only needs active.FsmKey, so a disconnected tab
        // must still be resettable.
        if (active == null)
        {
            logger.LogInfo("[FsmMaster] Reset: no active tab.");
            return;
        }

        editManager.ResetFsm(active.FsmKey);
        ActiveStatePanel.ClearSequencerBlocks(active.FsmKey);
        logger.LogInfo($"[FsmMaster] Reset all edits for '{active.FsmKey}'.");
        ShowStatus("Edits Reset", _ui.SuccessColor);
    }

    // Puts every node dragged on the active tab's graph back where the FSM authored it, leaving every
    // other edit in place - the counterpart to Reset above for the one edit kind that changes nothing
    // about how the FSM behaves. Reported as "nothing to do" rather than silently succeeding on a graph
    // that was never rearranged, matching the shape the export dialog's copy buttons use on an empty
    // edit set.
    private void ResetActiveLayout(FsmTabManager tabManager, FsmEditManager editManager, IFsmLog logger)
    {
        FsmTabState? active = tabManager.GetActive();
        if (active == null)
        {
            logger.LogInfo("[FsmMaster] Reset Layout: no active tab.");
            return;
        }

        if (!editManager.HasMovedStates(active.FsmKey))
        {
            ShowStatus("Layout Unchanged", _ui.WarningColor);
            return;
        }

        editManager.ResetLayout(active.FsmKey);
        logger.LogInfo($"[FsmMaster] Reset graph layout for '{active.FsmKey}'.");
        ShowStatus("Layout Reset", _ui.SuccessColor);
    }

    // A menu-bar title: flat and transparent at rest, tinted while its menu is open (Toggled, synced in
    // UpdateMenuInteraction), with CanvasButton's own hover border as the pointer feedback. NormalTint
    // has to be assigned before Tint - the constructor already set Tint from the shared ButtonNormal
    // palette, so only the second assignment reaches the transparent resting state. A Color.clear button
    // still receives clicks, same as this panel's own title-bar drag surface.
    private CanvasButton AddMenuTitle(string label)
    {
        CanvasButton title = Add(new CanvasButton($"{label}Menu", _ui));
        title.NormalTint = Color.clear;
        title.ToggledTint = _ui.ButtonActive;
        title.Tint = Color.clear;
        title.RemoveBorder();
        title.Text.Text = label;
        return title;
    }

    // A checkable View-menu row over one FsmViewOptions flag. The dot is set from the flag both now and
    // after every click rather than tracked separately, so a flag something else can also change (Main
    // Panel, which the toggle-minimal-view hotkey shares) can never leave the dot disagreeing with what
    // the panel is actually doing - the row is re-synced from the source on the next open regardless,
    // via SyncViewMenuRows.
    private void AddViewToggleRow(FsmMenuDropdown menu, FsmMenuDropdown.Submenu? group, string label, Func<bool> read, Action<bool> write)
    {
        FsmMenuDropdown.Row? row = null;
        row = menu.AddRow(label, () =>
        {
            write(!read());
            row!.SetOn(read());
        }, checkable: true, group: group);
        row.SetOn(read());

        _viewMenuRows.Add(new ViewMenuRow(row, read));
    }

    // Guard passed to the Docks dialog's rows: an active-state panel showing no sub-tab at all displays
    // nothing and gives no clue which tab to switch back on, so turning off the last visible one is
    // refused rather than offered and then half-honored. Only consulted on a click that would turn a row
    // off, never on - see FsmToggleListDialog.Toggle.
    private string? RefuseTurningOffLastDock() =>
        _viewOptions.VisibleDockCount <= 1 ? "Keep One Dock Open" : null;

    // Re-reads every View-menu row's dot from the flag behind it. Run when the View menu is opened, not
    // every frame: Main Panel's flag is also driven by the toggle-minimal-view hotkey, so a dot set only
    // at click time would be stale the first time the menu was opened after that hotkey was pressed.
    private void SyncViewMenuRows()
    {
        foreach (ViewMenuRow row in _viewMenuRows)
        {
            row.Row.SetOn(row.Read());
        }
    }

    private void ToggleMenu(int index)
    {
        bool open = !_menus[index].IsOpen;
        CloseMenus();

        if (open)
        {
            SyncViewMenuRows();
            _menus[index].Show();
        }
    }

    private void CloseMenus()
    {
        foreach (FsmMenuDropdown menu in _menus)
        {
            menu.Hide();
        }
    }

    // Menu-bar behavior on top of the four otherwise-independent dropdowns: at most one open at a time,
    // and hovering a different title while one is open switches to it without a second click. Each
    // title's Toggled tint is derived from its own menu's IsOpen here rather than assigned at click
    // time, because a click on another title first reaches the open menu's own outside-click check,
    // which hides it without ever going through ToggleMenu - a tint assigned on click would be left
    // stale by that path. Costs four IsMouseOver calls per frame only while a menu is actually open.
    private void UpdateMenuInteraction()
    {
        int openIndex = -1;
        for (int i = 0; i < _menus.Length; i++)
        {
            if (_menus[i].IsOpen)
            {
                openIndex = i;
                break;
            }
        }

        if (openIndex >= 0)
        {
            for (int i = 0; i < _menuTitles.Length; i++)
            {
                if (i != openIndex && _menuTitles[i].IsMouseOver())
                {
                    ToggleMenu(i);
                    openIndex = i;
                    break;
                }
            }
        }

        for (int i = 0; i < _menuTitles.Length; i++)
        {
            _menuTitles[i].Toggled = i == openIndex;
        }
    }

    private void LayoutMenuBar()
    {
        // The background/border image is otherwise never touched after construction - IsBackground
        // only auto-copies the parent's Size once, at Build() time (see CanvasImage.Build) - so
        // without this, dragging the resize handle grows every *interior* widget below (which all key
        // off this panel's own Size already) while the background/border itself stays frozen at
        // whatever size it was built at, letting the now-wider content spill out past its own border.
        _background.Size = Size;

        _dragSurface.LocalPosition = Vector2.zero;
        _dragSurface.Size = new Vector2(Size.x, TitleBarHeight);

        _titleText.LocalPosition = new Vector2(6f, 0f);
        _titleText.Size = new Vector2(TitleTextWidth, TitleBarHeight);

        _closeAllButton.LocalPosition = new Vector2(Size.x - CloseAllButtonSize - CloseAllButtonMargin, (TitleBarHeight - CloseAllButtonSize) / 2f);
        _closeAllButton.Size = new Vector2(CloseAllButtonSize, CloseAllButtonSize);

        // Nothing shares the title row but the close button, so the status line gets the whole remaining
        // width to the right of the title text, minus that button's own reserved slot.
        float statusX = 6f + TitleTextWidth + 4f;
        float statusWidth = Mathf.Max(0f, Size.x - statusX - CloseAllButtonSize - CloseAllButtonMargin - 10f);
        _statusText.LocalPosition = new Vector2(statusX, 0f);
        _statusText.Size = new Vector2(statusWidth, TitleBarHeight);

        float rowY = ContentTop;
        float titleX = 10f;
        for (int i = 0; i < _menuTitles.Length; i++)
        {
            _menuTitles[i].LocalPosition = new Vector2(titleX, rowY);
            _menuTitles[i].Size = new Vector2(MenuTitleWidths[i], MenuBarHeight);
            titleX += MenuTitleWidths[i] + MenuTitleGap;
        }

        // Re-hung on every layout pass, not just on open: a menu left open while the panel is resized
        // would otherwise stay pinned where its title used to be.
        foreach (FsmMenuDropdown menu in _menus)
        {
            menu.PositionUnderAnchor();
        }
    }

    private void LayoutTabStrip()
    {
        TabStrip.LocalPosition = new Vector2(10f, ContentTop + MenuBarHeight + SectionGap);
        TabStrip.Size = new Vector2(Size.x - 20f, FsmTabStripPanel.TotalHeight);
    }

    private void LayoutActiveStatePanel()
    {
        float y = ContentTop + MenuBarHeight + SectionGap + FsmTabStripPanel.TotalHeight + SectionGap;
        ActiveStatePanel.LocalPosition = new Vector2(10f, y);
        ActiveStatePanel.Size = new Vector2(Size.x - 20f, Mathf.Max(0f, Size.y - y - 10f));
    }

    // Size/LocalPosition are only ever computed from Screen.width/height at construction time -
    // re-checked every frame so a resolution/window-size change repositions the panel and cascades
    // through Size's own OnUpdateSize chain (down to ActiveStatePanel.Layout, etc.) instead of leaving
    // it anchored to the resolution that was active when the plugin loaded. This panel has no baked,
    // resolution-dependent textures, so a plain in-place recompute on every frame is sufficient.
    private void ReflowOnResolutionChange()
    {
        if (Screen.width == _lastScreenWidth && Screen.height == _lastScreenHeight)
        {
            return;
        }

        Reposition();
        LayoutMenuBar();
        LayoutTabStrip();
        LayoutActiveStatePanel();
        LayoutResizeHandle();
    }

    // Falls back to the screen-relative default corner only when nothing's been saved yet
    // (FsmPanelLayoutConfig's own (-1, -1) sentinel) - otherwise restores the user's last dragged/
    // resized layout, clamped back into the current screen bounds (same clamp OnDragged already
    // applies) so a saved position/size from a larger resolution never leaves the panel off-screen.
    private void Reposition()
    {
        _lastScreenWidth = Screen.width;
        _lastScreenHeight = Screen.height;

        Size = _layout.HasSavedSize
            ? new Vector2(Mathf.Max(MinWidth, _layout.Size.Value.x), Mathf.Max(MinHeight, _layout.Size.Value.y))
            : new Vector2(UICommon.ScaleWidth(PanelWidth), UICommon.ScaleHeight(PanelHeight));

        Vector2 defaultPosition = new(Screen.width - UICommon.ScaleWidth(ScreenMargin) - Size.x, UICommon.ScaleHeight(ScreenMargin));
        Vector2 desiredPosition = _layout.HasSavedPosition ? _layout.Position.Value : defaultPosition;
        LocalPosition = new Vector2(
            Mathf.Clamp(desiredPosition.x, 0f, Mathf.Max(0f, Screen.width - Size.x)),
            Mathf.Clamp(desiredPosition.y, 0f, Mathf.Max(0f, Screen.height - Size.y)));
    }
}
