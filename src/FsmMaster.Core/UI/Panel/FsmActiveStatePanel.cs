// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HutongGames.PlayMaker;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace FsmMaster;

// Actions / Events / Variables sub-tabs for whichever state is currently selected. Actions/Fields
// come from FsmStateInfo.Actions (already collected generically via reflection - no hardcoded action
// types), Variables reads the raw fsm.Fsm.Variables typed arrays directly, and Events reads
// fsm.Fsm.Events.
//
// Editable values (Actions/Variables) route through FsmEditManager.SetActionField/SetVariable - the
// same override/pristine-snapshot backend the Save/Load buttons and preset system already use, so an
// edit made here is indistinguishable from one applied by loading a saved edit set. Editability and
// display formatting both come from FsmEditManager.TryFormatValue, so this panel never has to
// duplicate FsmEditManager's own notion of which types are safely editable. Section headers use a
// bold type-badge color and values use a separate numeric/string color, with the literal colors
// living in UICommon, FsmMaster's own palette. Each action (Actions tab) and each variable-type group
// (Variables tab) is drawn inside its own outlined, clickable CanvasSectionBlock - see
// BeginBlock/EndBlock/SelectBlock below.
internal sealed class FsmActiveStatePanel : CanvasPanel
{
    // Design-reference pixel values at 1920x1080 - every actual usage site reads the scaled
    // *Height/*Indent/*Width properties below instead, matching UICommon.FontSize/HeaderFontSize's own
    // ScaleHeight-at-read-time convention. These used to be raw `const float`s consumed directly, which
    // meant row/divider/indent sizes never scaled with resolution while UICommon's own font sizes did -
    // at any Screen.height other than 1080, the actual rendered line height of a row's text (and an
    // active CanvasTextField's caret/selection quads, which are sized from that same line metric) could
    // exceed a row's fixed, unscaled height and bleed into the next row, which then visually painted
    // over it (later-added siblings render in front - see FsmRightPanel's own comment on this
    // convention), making a focused field's caret/highlight look clipped, faint, or entirely covered
    // depending on how much of the overflow the next row's own background happened to hide.
    private const float HeaderHeightDesign = 18f;
    private const float SubTabButtonHeightDesign = 24f;
    private const float RowHeightDesign = 18f;
    private const float HeaderRowHeightDesign = 22f;
    private const float ScrollbarWidthDesign = 10f;
    private const float RowIndentDesign = 4f;
    private const float FieldIndentDesign = 14f;

    // Thin divider drawn under each array (action-field array or FsmArray variable) - see
    // AddArraySeparatorRow. Deliberately much thinner than a row and with a small gap on either side, so
    // it reads as a cap on that one array rather than another row of content.
    private const float ArraySeparatorHeightDesign = 2f;
    private const float ArraySeparatorGapDesign = 3f;

    // Inner top/bottom padding within a section block (CanvasSectionBlock) and the vertical gap left
    // between one block and the next - see BeginBlock/EndBlock. Blocks themselves still span the
    // section's full width (no horizontal inset, matching the divider they replace) - it's each block's
    // own content (rows/headers/columns) that stops BlockRightGap short of the block's right edge,
    // mirroring the left-side RowIndent every row already starts at, so text/buttons never run flush
    // against the outline on either side. Reads _scrollView.Size.x, so it shrinks in step with the
    // scrollbar's own reserved gutter (see ComputeScrollWidth) exactly like the block's own width does.
    private const float BlockPaddingDesign = 4f;
    private const float BlockGapDesign = 6f;
    private const float BlockRightGapDesign = 4f;

    // Sits to the right of a Random-event-family action's header, in the same row - see
    // AddActionHeaderRow.
    private const float SequencerButtonWidthDesign = 80f;

    // Sequencer tab layout - see BuildSequencerRows/BuildSequencerBlock. Blocks grow to fit their
    // content rather than scrolling internally (only the tab's own outer _scrollView ever scrolls),
    // per this panel's existing single-outer-scroll-view convention.
    private const float ColumnGapDesign = 10f;
    private const float CloseButtonSizeDesign = 16f;
    private const float SeqDeleteButtonSizeDesign = 18f;
    private const float SeqRowGapDesign = 2f;
    private const float LoopToggleWidthDesign = 70f;
    private const float DragGhostWidthDesign = 140f;

    // The pinned, non-scrolling "Add New Action" box under the Actions tab - a sibling of _scrollView/
    // _scrollbar rather than content inside them, so it never scrolls out of view (see Layout).
    private const float AddActionBoxHeightDesign = 24f;
    private const float AddActionArrowWidthDesign = 20f;
    private const float AddActionAppendWidthDesign = 24f;

    // Upper bound accepted by an array's editable length field (see AddArrayLengthRow) - a typed count
    // above this is clamped rather than rejected, since the intent (grow the array) is still clear.
    private const int MaxEditableArrayLength = 1024;

    private static float HeaderHeight => UICommon.ScaleHeight(HeaderHeightDesign);
    private static float SubTabButtonHeight => UICommon.ScaleHeight(SubTabButtonHeightDesign);
    private static float RowHeight => UICommon.ScaleHeight(RowHeightDesign);
    private static float HeaderRowHeight => UICommon.ScaleHeight(HeaderRowHeightDesign);
    private static float ScrollbarWidth => UICommon.ScaleWidth(ScrollbarWidthDesign);
    private static float RowIndent => UICommon.ScaleWidth(RowIndentDesign);
    private static float FieldIndent => UICommon.ScaleWidth(FieldIndentDesign);
    private static float ArrayElementIndent => FieldIndent + UICommon.ScaleWidth(12f);
    private static float ArraySeparatorHeight => UICommon.ScaleHeight(ArraySeparatorHeightDesign);
    private static float ArraySeparatorGap => UICommon.ScaleHeight(ArraySeparatorGapDesign);
    private static float BlockPadding => UICommon.ScaleHeight(BlockPaddingDesign);
    private static float BlockGap => UICommon.ScaleHeight(BlockGapDesign);
    private static float BlockRightGap => UICommon.ScaleWidth(BlockRightGapDesign);
    private static float SequencerButtonWidth => UICommon.ScaleWidth(SequencerButtonWidthDesign);
    private static float ColumnGap => UICommon.ScaleWidth(ColumnGapDesign);
    private static float CloseButtonSize => UICommon.ScaleWidth(CloseButtonSizeDesign);
    private static float SeqDeleteButtonSize => UICommon.ScaleWidth(SeqDeleteButtonSizeDesign);
    private static float SeqRowGap => UICommon.ScaleHeight(SeqRowGapDesign);
    private static float LoopToggleWidth => UICommon.ScaleWidth(LoopToggleWidthDesign);
    private static float DragGhostWidth => UICommon.ScaleWidth(DragGhostWidthDesign);
    private static float AddActionBoxHeight => UICommon.ScaleHeight(AddActionBoxHeightDesign);
    private static float AddActionArrowWidth => UICommon.ScaleWidth(AddActionArrowWidthDesign);
    private static float AddActionAppendWidth => UICommon.ScaleWidth(AddActionAppendWidthDesign);

    private enum SubTabKind
    {
        Actions,
        Events,
        Variables,
        Sequencer,
    }

    private readonly UICommon _ui;
    private readonly FsmEditManager _editManager;
    private readonly FsmVariableTracker _tracker;
    private readonly IFsmLog _logger;
    // Takes the color as well as the text: most messages here are confirmations, but a structural edit
    // that couldn't be applied yet needs to read as a warning rather than another green "done".
    private readonly Action<string, Color> _showStatus;
    private readonly CanvasText _header;
    private readonly CanvasToggleDot _stateHeaderDot;
    private readonly CanvasButton _actionsTab;
    private readonly CanvasButton _eventsTab;
    private readonly CanvasButton _variablesTab;
    private readonly CanvasButton _sequencerTab;
    private readonly CanvasScrollView _scrollView;
    private readonly CanvasScrollbar _scrollbar;

    private SubTabKind _activeSubTab = SubTabKind.Actions;
    private FsmInfo? _cachedFsm;
    private string? _cachedStateName;
    private SubTabKind? _cachedSubTab;

    // The FsmKey of whichever tab last supplied _cachedFsm/_cachedStateName - lets Refresh tell "this
    // exact tab just went not-live" (freeze, see Refresh) apart from "a different tab, also not live,
    // is now active" (still needs a real clear so the wrong tab's stale content doesn't linger).
    private string? _cachedTabFsmKey;

    // Whichever event's Events-tab row is currently drawn Toggled - mirrors FsmTabState.HighlightedEventName
    // (see Refresh), included in the same change-detection as _cachedStateName/_cachedSubTab so toggling
    // the highlight rebuilds the Events tab's rows.
    private string? _cachedHighlightedEventName;

    // One-shot report of an Events-tab row click, consumed by the loader's own Update loop (mirrors
    // PendingScrollActionIndex's producer/consumer split) - this panel has no reference to the active
    // FsmTabState to toggle FsmTabState.HighlightedEventName itself, only whatever Refresh() was last
    // called with.
    public string? PendingEventHighlightToggle;

    // Matches the current body font size (see UICommon.DotSize) rather than an arbitrary fixed pixel
    // value, so every toggle dot in this panel reads as part of the same line of text it sits beside.
    private float DotWidth => _ui.DotSize;
    private static float DotGap => UICommon.ScaleWidth(4f);

    // Refreshed every frame alongside _valueRefreshers (see RefreshLiveValues) but never cleared by
    // RebuildContent - the state header dot itself persists across every rebuild (only _header.Text
    // changes), unlike the row dots below which are recreated from scratch each time.
    private readonly List<Action> _headerRefreshers = new();

    // Re-reads and redisplays every currently-built value row's live current value - repopulated by
    // RebuildContent, not by Refresh's identity/name cache above. That cache only guards the row
    // *structure* (which fields/rows exist for this fsm/state/subtab) - it must never gate the
    // *values* those rows display, or an external mutation (Load, Reset, the FSM's own running code)
    // shows stale text until the user happens to switch away and back. Never rebuilds a widget, only
    // pushes text into ones that already exist, so it's safe to run every frame without disturbing an
    // in-progress edit (CanvasTextField.UpdateDefaultText already no-ops while focused).
    private readonly List<Action> _valueRefreshers = new();

    // Each action's own outline block (header + fields), keyed by action index - rebuilt every
    // RebuildContent call alongside the rows themselves, so ScrollToAction always has an up-to-date
    // block to scroll to and select even after a state/tab switch changes every row's position.
    private readonly Dictionary<int, CanvasSectionBlock> _actionBlocks = new();

    // Every widget belonging to one action - its own block plus every header/field/dot/button row added
    // between that action's BeginBlock and EndBlock - paired with the LocalPosition each one was actually
    // built at, keyed by action index alongside _actionBlocks above. A drag reorder needs to move an
    // action's header text and field rows along with its block (see ReflowActionBlocksForDrag) - they're
    // all siblings under the same content panel, not children of the block, so moving the block alone
    // would leave every row it "contains" visually behind. Rebuilt every RebuildContent pass.
    private readonly Dictionary<int, List<(CanvasNode Node, Vector2 RestPosition)>> _actionRowWidgets = new();

    // ---- Actions tab reorder-drag state ----
    // A continuous "others slide to fill" reorder, unlike the Sequencer tab's own drop-to-index gesture
    // (see the "Sequencer drag/drop" region below) - every other action's whole widget group
    // (_actionRowWidgets) has its LocalPosition recomputed each Drag frame from _actionDragHeights (each
    // block's own height, captured once at BeginActionDrag since a block's height never changes
    // mid-drag) with the dragged action's own slot excluded and a same-sized gap reserved at
    // _actionDragPreviewIndex, while the dragged action's own widgets just follow the pointer directly.
    // Purely a live visual preview - nothing here touches FsmEditManager until EndActionDrag commits (or
    // discards) it, and RebuildContent unconditionally restores every block to its real position
    // afterward regardless of outcome.
    private string? _actionDragFsmKey;
    private string? _actionDragStateName;
    private int _actionDragSourceIndex = -1;
    private int _actionDragPreviewIndex = -1;
    private float _actionDragGrabOffsetY;
    private readonly List<float> _actionDragHeights = new();

    // ---- action blink ----
    // Action indices to blink, the color to blink them, and the unscaled time the blink stops at. Two
    // things arm this, both cases where the panel would otherwise appear not to have reacted:
    //   - red, when an edit comes back deferred (FsmEditManager.MoveAction/AddAction/RemoveAction return
    //     true) - the edit is recorded but the live action array can't change until the state is left, so
    //     the list the user is looking at genuinely doesn't move and needs to say why rather than read as
    //     a dropped input;
    //   - green, for the action a search resolved to (see ScrollToAction) - the graph ring that led the
    //     user here disappears the moment they select the state, so the answer has to reappear over here.
    // Kept as panel state rather than on the blocks themselves because the RebuildContent that follows
    // both cases destroys and recreates every block; BuildActionsRows re-attaches the blink to whichever
    // new block lands on the same index. Unscaled time, so the blink still runs while the game is paused -
    // which is exactly when someone is likely to be editing or reading the graph.
    private readonly HashSet<int> _actionFlashIndices = new();
    private Color _actionFlashColor;
    private float _actionFlashUntil;
    private const float ActionFlashDuration = 1.2f;
    private const float ActionFlashPeriod = 0.3f;

    // ---- "Add New Action" box (pinned, non-scrolling) ----
    private readonly CanvasPanel _addActionBox;
    private readonly CanvasTextField _addActionSearchField;
    private readonly CanvasButton _addActionArrowButton;
    private readonly CanvasButton _addActionAppendButton;
    private readonly FsmActionTypePicker _addActionPicker;

    // Set only by an explicit picker-row click - typing freely (without picking a row) still resolves to
    // an addable type at commit time if the typed text exactly matches exactly one available action's
    // DisplayName (see ResolveAddActionSelection), but doesn't populate these until/unless the user picks
    // a row, so a half-typed ambiguous prefix never silently "sticks" to whatever it last matched.
    private string? _addActionSelectedTypeName;
    private string? _addActionSelectedDisplayName;
    private string _addActionLastSearchText = "";

    // ---- Actions tab insert-drag (dragging the Add box's "+" into the list to pick a position) ----
    // Same "others slide to fill" visual as the reorder drag below, minus the "exclude the source action"
    // step - every current block participates and slides to open a same-sized gap at the drop index,
    // while the shared _dragGhost label follows the pointer directly since there's no existing block
    // being dragged.
    private bool _actionInsertDragActive;
    private string? _actionInsertFsmKey;
    private string? _actionInsertStateName;
    private string? _actionInsertActionTypeName;
    private int _actionInsertPreviewIndex;
    private readonly List<float> _actionInsertHeights = new();

    // Currently-selected section block, if any - cleared (without a Selected=false, since RebuildContent
    // already destroyed the old block along with every other row) on every rebuild, since a rebuild
    // tears down and recreates every block from scratch (see RebuildContent's ClearChildren).
    private CanvasSectionBlock? _selectedBlock;

    // ---- Sequencer tab state ----
    // See BuildSequencerRows/BuildSequencerBlock. A block's key is (StateName, ActionRank) - ActionRank
    // is the rank among Random-event-family actions in that state (see
    // FsmActionSequencer.IndexRandomEventAction), not a raw action array index, so a state with more
    // than one such action gets independently addressable blocks.

    // Blocks the user has explicitly opened via a "Sequencer" button but that may not have an installed
    // pattern yet (an empty block, still being built) - keyed by fsmKey since this panel is reused
    // across whichever FSM tab is active. Merged with whatever SequencerOverrides are actually installed
    // (which persists independently, e.g. after Save/Load) when the tab's rows are built - see
    // CollectOpenSequencerKeys. A block leaves this set (and the live sequencer, if any, is uninstalled)
    // only via its own close button - emptying its pattern alone does not close it.
    private readonly Dictionary<string, HashSet<(string StateName, int ActionRank)>> _openSequencerBlocks = new();

    // Rebuilt every RebuildContent pass for the Sequencer subtab alongside the rows themselves - lets a
    // click on the Actions tab's own Sequencer button scroll to/select the block it just opened.
    private readonly Dictionary<(string StateName, int ActionRank), CanvasSectionBlock> _sequencerBlockWidgets = new();

    // A block's own Sequence-column hit area (an invisible CanvasPanel, positioned/sized the normal way)
    // and its individual row widgets - used by EndDrag to find which block (if any) a drag was dropped
    // into and where, by hit-testing the drop point directly against these widgets' own Position/Size
    // (via CanvasNode.IsPointOver) rather than re-deriving content-space coordinates by hand. Cross-block
    // drops are rejected: only a drop landing inside the SAME block the drag originated from
    // (_dragBlockKey) is accepted.
    private readonly Dictionary<(string StateName, int ActionRank), CanvasNode> _sequenceColumnHitAreas = new();
    private readonly Dictionary<(string StateName, int ActionRank), List<CanvasNode>> _sequenceRowWidgets = new();

    private (string StateName, int ActionRank)? _dragBlockKey;
    private string? _dragEventName;
    private int? _dragSourceIndex;

    // Small floating label that follows the pointer during a drag - added directly to this panel (not
    // into _scrollView.Content, so it survives RebuildContent and is never clipped by the scroll view's
    // own RectMask2D) and last among this panel's own children, so its whole subtree renders on top of
    // the scroll view/scrollbar regardless of which block's row started the drag.
    private readonly CanvasPanel _dragGhost;
    private readonly CanvasText _dragGhostText;

    public FsmActiveStatePanel(UICommon ui, FsmEditManager editManager, FsmVariableTracker tracker, IFsmLog logger, Action<string, Color> showStatus) : base("ActiveStatePanel")
    {
        _ui = ui;
        _editManager = editManager;
        _tracker = tracker;
        _logger = logger;
        _showStatus = showStatus;

        _header = Add(new CanvasText("Header", ui) { Text = "No state selected" });
        _header.Font = ui.HeaderFont;
        _header.FontStyle = FontStyle.Bold;

        // Tracks/displays the FSM's live active state, not whichever state happens to be selected in
        // the panel (that's what the header text above still shows) - so toggling this dot on and then
        // clicking through other states in the graph keeps watching whatever state that FSM is actually
        // running, rather than silently re-targeting to each newly-selected state.
        _stateHeaderDot = Add(new CanvasToggleDot("StateHeaderDot", ui));
        _stateHeaderDot.ActiveSelf = false;
        _stateHeaderDot.OnClicked += () =>
        {
            if (_cachedFsm?.Component == null)
            {
                return;
            }

            string fsmKey = FsmIdentity.GetFsmKey(_cachedFsm.Component);
            string activeStateName = _cachedFsm.Fsm.ActiveStateName;
            if (_tracker.IsStateTracked(fsmKey, activeStateName))
            {
                _tracker.UntrackState(fsmKey, activeStateName);
            }
            else
            {
                _tracker.TrackState(fsmKey, activeStateName);
            }
        };
        _headerRefreshers.Add(() =>
        {
            if (_cachedFsm?.Component == null)
            {
                return;
            }

            string fsmKey = FsmIdentity.GetFsmKey(_cachedFsm.Component);
            _stateHeaderDot.On = _tracker.IsStateTracked(fsmKey, _cachedFsm.Fsm.ActiveStateName);
        });

        _actionsTab = Add(new CanvasButton("ActionsTab", ui));
        _actionsTab.Text.Text = "Actions";
        _actionsTab.OnClicked += () => SetActiveSubTab(SubTabKind.Actions);

        _eventsTab = Add(new CanvasButton("EventsTab", ui));
        _eventsTab.Text.Text = "Events";
        _eventsTab.OnClicked += () => SetActiveSubTab(SubTabKind.Events);

        _variablesTab = Add(new CanvasButton("VariablesTab", ui));
        _variablesTab.Text.Text = "Variables";
        _variablesTab.OnClicked += () => SetActiveSubTab(SubTabKind.Variables);

        _sequencerTab = Add(new CanvasButton("SequencerTab", ui));
        _sequencerTab.Text.Text = "Sequencer";
        _sequencerTab.OnClicked += () => SetActiveSubTab(SubTabKind.Sequencer);

        _scrollView = Add(new CanvasScrollView("ScrollView"));
        _scrollView.SetContent(new CanvasPanel("Content"));

        _scrollbar = Add(new CanvasScrollbar("Scrollbar", ui) { ScrollView = _scrollView });

        _addActionBox = Add(new CanvasPanel("AddActionBox"));
        CanvasImage addActionBackground = _addActionBox.Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.PanelBackground });
        addActionBackground.AddBorder(ui.PanelBorder);

        _addActionSearchField = _addActionBox.Add(new CanvasTextField("Search", ui));

        _addActionPicker = Add(new FsmActionTypePicker(ui, _addActionBox, () => _editManager.GetAvailableActionTypes(), selection =>
        {
            _addActionSelectedTypeName = selection.TypeName;
            _addActionSelectedDisplayName = selection.DisplayName;
            _addActionSearchField.Text = selection.DisplayName;
            _addActionLastSearchText = selection.DisplayName;
        }));

        // The picker drops down over the action list, so without this the same wheel tick scrolls both
        // the open dropdown and the list behind it. While the pointer is inside the dropdown it's the
        // only thing that scrolls; the moment it closes (or the pointer leaves it) the list takes the
        // wheel back.
        _scrollView.ScrollSuppressed = () => _addActionPicker.OwnsPointer;

        _addActionArrowButton = _addActionBox.Add(new CanvasButton("Arrow", ui));
        _addActionArrowButton.Text.Text = "v";
        _addActionArrowButton.OnClicked += () =>
        {
            if (_addActionPicker.IsOpen)
            {
                _addActionPicker.Hide();
            }
            else
            {
                _addActionPicker.ShowAll();
            }
        };

        // Green background with a white "+", the mirror of each action header's own red "x" delete
        // button (see AddActionHeaderRow) - both tints pinned to the same color so the button never
        // swaps to the shared blue toggled/normal palette, which means something else in this panel.
        _addActionAppendButton = _addActionBox.Add(new CanvasButton("Append", ui));
        _addActionAppendButton.NormalTint = ui.ConstructiveColor;
        _addActionAppendButton.ToggledTint = ui.ConstructiveColor;
        _addActionAppendButton.Tint = ui.ConstructiveColor;
        _addActionAppendButton.Text.Text = "+";
        _addActionAppendButton.Text.Color = Color.white;
        _addActionAppendButton.OnClicked += () => CommitAddAction(_actionBlocks.Count);

        // Dragging the append button into the list picks where the new action lands instead of always
        // appending it at the end - see the "Actions tab insert-drag" region below. Wired from the Build()
        // override, not here - AddEventTrigger needs its target's GameObject to already exist (see
        // CanvasNode.AddEventTrigger), which for a node built via the normal Build() cascade (like this
        // one - it's just a plain child added in the constructor, not force-built early) isn't true yet
        // this early in construction.

        OnUpdate += UpdateAddActionSearch;

        // Added last so its whole subtree renders/hit-tests on top of the scroll view and scrollbar -
        // matching the "later-added sibling renders in front" convention used throughout this codebase.
        _dragGhost = Add(new CanvasPanel("DragGhost"));
        _dragGhost.ActiveSelf = false;
        CanvasImage dragGhostBackground = _dragGhost.Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.ButtonActive });
        dragGhostBackground.AddBorder(ui.AccentColor);
        _dragGhostText = _dragGhost.Add(new CanvasText("Label", ui));
        _dragGhostText.Alignment = TextAnchor.MiddleLeft;
        _dragGhostText.Overflow = HorizontalWrapMode.Overflow;

        UpdateSubTabToggles();

        // This panel is always active whenever the right panel is, so its own OnUpdate is the one
        // safe place to decide the scrollbar's ActiveSelf - see CanvasScrollbar.ShouldBeVisible for
        // why the scrollbar can't make that call about itself.
        OnUpdate += () => _scrollbar.ActiveSelf = _scrollbar.ShouldBeVisible;
        OnUpdate += RecheckScrollWidth;
    }

    public override void Build(Transform? rootParent = null)
    {
        Layout();
        base.Build(rootParent);

        // See _addActionAppendButton's own construction-time comment - deferred until its GameObject
        // actually exists, which the Build() cascade above just guaranteed. Wired on the search field too
        // (not just the "+" button) so starting the insert-drag doesn't require first clicking over to the
        // append button - a drag-move on the search field itself (its own PointerDown just focuses the
        // field for typing, a separate gesture from BeginDrag/Drag/EndDrag) picks the same insert point.
        _addActionAppendButton.AddEventTrigger(EventTriggerType.BeginDrag, BeginActionInsertDrag);
        _addActionAppendButton.AddEventTrigger(EventTriggerType.Drag, DragActionInsert);
        _addActionAppendButton.AddEventTrigger(EventTriggerType.EndDrag, EndActionInsertDrag);

        _addActionSearchField.AddEventTrigger(EventTriggerType.BeginDrag, BeginActionInsertDrag);
        _addActionSearchField.AddEventTrigger(EventTriggerType.Drag, DragActionInsert);
        _addActionSearchField.AddEventTrigger(EventTriggerType.EndDrag, EndActionInsertDrag);
    }

    protected override void OnUpdateSize()
    {
        base.OnUpdateSize();
        Layout();
    }

    private void Layout()
    {
        _stateHeaderDot.LocalPosition = new Vector2(0f, (HeaderHeight - DotWidth) / 2f);
        _stateHeaderDot.Size = new Vector2(DotWidth, DotWidth);

        _header.LocalPosition = new Vector2(DotWidth + DotGap, 0f);
        _header.Size = new Vector2(Mathf.Max(0f, Size.x - DotWidth - DotGap), HeaderHeight);

        float tabY = HeaderHeight + 2f;
        float tabWidth = Size.x / 4f;
        _actionsTab.LocalPosition = new Vector2(0f, tabY);
        _actionsTab.Size = new Vector2(tabWidth, SubTabButtonHeight);
        _eventsTab.LocalPosition = new Vector2(tabWidth, tabY);
        _eventsTab.Size = new Vector2(tabWidth, SubTabButtonHeight);
        _variablesTab.LocalPosition = new Vector2(tabWidth * 2f, tabY);
        _variablesTab.Size = new Vector2(tabWidth, SubTabButtonHeight);
        _sequencerTab.LocalPosition = new Vector2(tabWidth * 3f, tabY);
        _sequencerTab.Size = new Vector2(Size.x - tabWidth * 3f, SubTabButtonHeight);

        // The Add box only makes sense (and only reserves room) on the Actions tab - every other subtab
        // leaves the scroll view the full remaining height, same as before this box existed. It sits
        // directly beneath the sub-tab strip, above the action list rather than below it, so it reads as
        // part of the tab's own chrome and stays put whichever end of a long action list is scrolled to.
        bool showAddActionBox = _activeSubTab == SubTabKind.Actions;
        float addActionY = tabY + SubTabButtonHeight + 4f;
        float scrollY = addActionY + (showAddActionBox ? AddActionBoxHeight + 4f : 0f);
        float scrollHeight = Mathf.Max(0f, Size.y - scrollY);

        // Every tab's blocks/rows reach this panel's own right edge - lining up with the tab strip's own
        // right edge above them - unless the scrollbar is actually needed, in which case content shifts
        // over to make room for it instead of letting the two overlap. Safe to do this way (rather than
        // always reserving the gutter, or always overlapping) because the scrollbar is a sibling of
        // _scrollView, not one of its clipped children (see its own construction below), so it can float
        // on top of wider content when hidden without needing a dedicated lane, and correctly gets that
        // lane back the moment it's actually visible.
        float scrollWidth = ComputeScrollWidth(scrollHeight);
        _scrollView.LocalPosition = new Vector2(0f, scrollY);
        _scrollView.Size = new Vector2(scrollWidth, scrollHeight);

        _scrollbar.LocalPosition = new Vector2(Size.x - ScrollbarWidth, scrollY);
        _scrollbar.Size = new Vector2(ScrollbarWidth, scrollHeight);

        _addActionBox.ActiveSelf = showAddActionBox;
        if (showAddActionBox)
        {
            _addActionBox.LocalPosition = new Vector2(0f, addActionY);
            _addActionBox.Size = new Vector2(Size.x, AddActionBoxHeight);

            float appendX = Size.x - AddActionAppendWidth;
            float arrowX = Mathf.Max(0f, appendX - AddActionArrowWidth - 2f);
            float searchWidth = Mathf.Max(0f, arrowX - 2f);

            _addActionSearchField.LocalPosition = Vector2.zero;
            _addActionSearchField.Size = new Vector2(searchWidth, AddActionBoxHeight);

            _addActionArrowButton.LocalPosition = new Vector2(arrowX, 0f);
            _addActionArrowButton.Size = new Vector2(AddActionArrowWidth, AddActionBoxHeight);

            _addActionAppendButton.LocalPosition = new Vector2(appendX, 0f);
            _addActionAppendButton.Size = new Vector2(AddActionAppendWidth, AddActionBoxHeight);

            _addActionPicker.LocalPosition = new Vector2(0f, addActionY + AddActionBoxHeight + 2f);
        }
        else
        {
            _addActionPicker.Hide();
        }

        _dragGhost.Size = new Vector2(DragGhostWidth, RowHeight);
        _dragGhostText.Size = _dragGhost.Size;
    }

    // Whether the scrollbar needs to reserve its own gutter depends on content height (from the last
    // RebuildContent) vs. the scroll viewport's own height - not on which tab is active - so this is
    // reused both by Layout() (on resize) and by RecheckScrollWidth (every frame, since content height
    // can change - a sequencer block opening/closing, a loop count field appearing/disappearing - without
    // ever going through Layout() at all).
    private float ComputeScrollWidth(float scrollHeight)
    {
        bool scrollbarNeeded = _scrollView.Content is { } content && content.Size.y > scrollHeight;
        return scrollbarNeeded ? Mathf.Max(0f, Size.x - ScrollbarWidth - 2f) : Mathf.Max(0f, Size.x);
    }

    // Content height can cross the "does the scrollbar need to reserve room" threshold without going
    // through Layout() at all (e.g. RebuildContent adding/removing rows in response to a sequencer edit),
    // so this is re-checked every frame rather than only on resize. A changed width forces an immediate
    // RebuildContent, since block/row widths are only computed once, at RebuildContent time, from
    // whatever _scrollView.Size.x was then - row/block HEIGHT never depends on width in this panel (no
    // text wrapping), so this can never oscillate: forcing a rebuild at the new width never changes
    // content height, so it never flips scrollbarNeeded back the other way.
    private void RecheckScrollWidth()
    {
        float desiredWidth = ComputeScrollWidth(_scrollView.Size.y);
        if (Mathf.Approximately(_scrollView.Size.x, desiredWidth))
        {
            return;
        }

        _scrollView.Size = new Vector2(desiredWidth, _scrollView.Size.y);
        RebuildContent(_cachedFsm, _cachedStateName);
    }

    private void SetActiveSubTab(SubTabKind kind)
    {
        if (_activeSubTab == kind)
        {
            return;
        }

        _activeSubTab = kind;
        UpdateSubTabToggles();

        // Only the Actions tab shows the Add box, and the scroll view starts lower when it does - so the
        // sub-tab is part of this panel's layout, not just its content, and switching tabs has to re-run
        // Layout rather than wait for the next resize (which may never come).
        Layout();
        _scrollView.ScrollToTop();
    }

    private void UpdateSubTabToggles()
    {
        _actionsTab.Toggled = _activeSubTab == SubTabKind.Actions;
        _eventsTab.Toggled = _activeSubTab == SubTabKind.Events;
        _variablesTab.Toggled = _activeSubTab == SubTabKind.Variables;
        _sequencerTab.Toggled = _activeSubTab == SubTabKind.Sequencer;
    }

    // Called every frame by the owner (see FsmMasterPlugin.Update) with whatever FSM/state is
    // currently active - a cheap no-op unless the (fsm, state, sub-tab) triple actually changed. This
    // also means an in-progress edit is never clobbered by a same-selection re-poll - RebuildContent
    // only ever runs on an actual tab/state/sub-tab change, which already tears down (and re-creates)
    // every row via CanvasPanel.ClearChildren, discarding any unsaved in-progress text deliberately.
    //
    // fsm is null both when no tab is active and when the active tab's FSM isn't live in the current
    // scene (see FsmTabState.IsLive) - tabFsmKey is what distinguishes those from each other and from
    // "a different tab, itself also not live, just became active." Only the last of those actually
    // needs a real clear: the room transition case (same tab, now disconnected) instead keeps
    // whatever rows were last built exactly as they are, frozen, rather than tearing down (and later
    // rebuilding from scratch) rows that might be reused unchanged the moment the player walks back
    // into a room containing this FSM. A large FSM's Variables/Events rows are built for the whole
    // FSM, not just one state (see BuildVariableRows/BuildEventsRows), so ClearChildren destroying
    // all of them on every disconnect was a real, avoidable per-room-transition stall.
    public void Refresh(FsmInfo? fsm, string? stateName, string? tabFsmKey, string? highlightedEventName = null)
    {
        if (fsm == null)
        {
            if (tabFsmKey == _cachedTabFsmKey && highlightedEventName == _cachedHighlightedEventName)
            {
                return;
            }

            _cachedFsm = null;
            _cachedStateName = stateName;
            _cachedSubTab = _activeSubTab;
            _cachedTabFsmKey = tabFsmKey;
            _cachedHighlightedEventName = highlightedEventName;

            RebuildContent(null, stateName);
            return;
        }

        if (ReferenceEquals(_cachedFsm, fsm) && _cachedStateName == stateName && _cachedSubTab == _activeSubTab
            && _cachedHighlightedEventName == highlightedEventName)
        {
            return;
        }

        _cachedFsm = fsm;
        _cachedStateName = stateName;
        _cachedSubTab = _activeSubTab;
        _cachedTabFsmKey = tabFsmKey;
        _cachedHighlightedEventName = highlightedEventName;

        RebuildContent(fsm, stateName);
    }

    // Called by the loader's Update loop right after Refresh(), once per request, whenever a transition
    // click in the graph overlay resolves to a specific action (see FsmTabState.PendingScrollActionIndex).
    // Forces the Actions subtab if a different one was showing - the whole point of this call is to bring
    // that action's fields into view, so a stale Events/Variables tab would defeat it.
    //
    // isSearchMatch means this action is what an event search was looking for, in which case it also
    // blinks green: selecting the state took its ring off the graph (see FsmGraphOverlay's per-frame
    // chrome pass), so this is what replaces it, and a scroll on its own is easy to miss on a state whose
    // actions already fit on screen without moving.
    public void ScrollToAction(int actionIndex, bool isSearchMatch)
    {
        bool needsRebuild = _activeSubTab != SubTabKind.Actions;
        if (needsRebuild)
        {
            SetActiveSubTab(SubTabKind.Actions);
        }

        // Armed before the rebuild, not after: BuildActionsRows is what attaches the blink to a block, so
        // a rebuild has to follow. When the sub-tab was already Actions there'd otherwise be none, hence
        // rebuilding for the blink's sake alone.
        if (isSearchMatch)
        {
            FlashActions(_ui.SectionBlockSearchColor, null, actionIndex);
            needsRebuild = true;
        }

        if (needsRebuild)
        {
            RebuildContent(_cachedFsm, _cachedStateName);
            _cachedSubTab = _activeSubTab;
        }

        if (_actionBlocks.TryGetValue(actionIndex, out CanvasSectionBlock? block))
        {
            _scrollView.ScrollToShow(block.LocalPosition.y, block.Size.y);
            SelectBlock(block);
        }
    }

    // Called by FsmRightPanel's Reset button right after FsmEditManager.ResetFsm, which already
    // uninstalls every live SequenceSendEventAction for fsmKey (see FsmEditManager.RestoreSnapshot) and
    // drops its SequencerOverrides - but doesn't know about this panel's own _openSequencerBlocks
    // bookkeeping, so without this a reset FSM's Sequencer tab would keep showing an already-uninstalled
    // block open (with an empty pattern) instead of gone, as if there were still something there to
    // remove. Mirrors CloseSequencerBlock's own "drop from the open set, then rebuild" shape, just for
    // every block on the FSM at once rather than one. Rebuilds unconditionally rather than only when
    // Remove() finds an entry: CollectOpenSequencerKeys also shows a block purely because it has a live
    // SequencerOverride (e.g. reapplied from a saved preset on scene load, never opened interactively
    // this session), so fsmKey can have visible blocks without ever having an _openSequencerBlocks
    // entry to remove - skipping the rebuild in that case left the stale block on screen until some
    // unrelated Refresh() call (switching subtabs, switching FSM tabs) rebuilt content for other reasons.
    public void ClearSequencerBlocks(string fsmKey)
    {
        _openSequencerBlocks.Remove(fsmKey);
        RebuildContent(_cachedFsm, _cachedStateName);
    }

    // Called after an edit this panel didn't make itself - loading a saved configuration being the case
    // that matters. Refresh() deliberately no-ops unless the (fsm, state, sub-tab) triple changed, and a
    // load changes none of them, so rows built before it kept showing the pre-load action list until some
    // unrelated rebuild happened to run (switching sub-tabs and back was the usual way to see the loaded
    // list appear). Every edit made through this panel's own buttons already ends in a direct
    // RebuildContent for exactly this reason; this is the same call for edits arriving from outside.
    //
    // Only the rows are rebuilt, not the cached identity - the FSM, state, and sub-tab really haven't
    // changed, so leaving _cachedFsm/_cachedStateName/_cachedSubTab alone keeps the next Refresh() a
    // no-op the way it should be.
    public void RebuildAfterExternalEdit() => RebuildContent(_cachedFsm, _cachedStateName);

    // Called every frame regardless of whether Refresh() just rebuilt anything - see _valueRefreshers.
    public void RefreshLiveValues()
    {
        foreach (Action refresh in _valueRefreshers)
        {
            refresh();
        }

        foreach (Action refresh in _headerRefreshers)
        {
            refresh();
        }
    }

    private void RebuildContent(FsmInfo? fsm, string? stateName)
    {
        var content = (CanvasPanel)_scrollView.Content!;
        content.ClearChildren();
        _valueRefreshers.Clear();
        _actionBlocks.Clear();
        _actionRowWidgets.Clear();
        _selectedBlock = null;
        _sequencerBlockWidgets.Clear();
        _sequenceColumnHitAreas.Clear();
        _sequenceRowWidgets.Clear();

        FsmStateInfo? state = null;
        if (fsm != null && stateName != null)
        {
            foreach (FsmStateInfo candidate in fsm.States)
            {
                if (candidate.Name == stateName)
                {
                    state = candidate;
                    break;
                }
            }
        }

        _header.Text = state != null ? $"State: {state.Name}" : "No state selected";
        _stateHeaderDot.ActiveSelf = fsm != null && state != null;

        // Every other subtab needs a specific selected state (Actions shows that state's own actions;
        // Events/Variables happen to be FSM-wide but have always required a selection too, for
        // consistency) - Sequencer is the one exception, since its blocks can span every state in the
        // FSM that has one open, independent of whichever state happens to be selected right now.
        if (fsm == null || (state == null && _activeSubTab != SubTabKind.Sequencer))
        {
            content.Size = new Vector2(_scrollView.Size.x, 0f);
            return;
        }

        string fsmKey = FsmIdentity.GetFsmKey(fsm.Component);
        var cursor = new RowCursor();

        switch (_activeSubTab)
        {
            case SubTabKind.Actions:
                // The FsmInfo this panel draws from is collected once per FSM per scene visit and cached
                // (FsmGraphOverlay.ResolveFsmInfo), which is correct for everything except a structural
                // action edit - AddAction/RemoveAction/MoveAction replace the live FsmState.Actions array
                // outright, and without this the tab would keep listing whatever actions the state had
                // when the scene loaded, so an add/delete/reorder looked like it had silently done
                // nothing. Cheap enough to do on every rebuild (per-action-type field lists are memoized
                // - see FsmDataCollector.GetRelevantFields) and a rebuild only happens on an actual
                // state/tab/edit change, never per frame.
                FsmDataCollector.RefreshStateActions(state!);
                BuildActionsRows(content, cursor, fsmKey, state!);
                break;
            case SubTabKind.Events:
                BuildEventsRows(content, cursor, fsm);
                break;
            case SubTabKind.Variables:
                BuildVariableRows(content, cursor, fsmKey, fsm);
                break;
            case SubTabKind.Sequencer:
                BuildSequencerRows(content, cursor, fsmKey, fsm);
                break;
        }

        content.Size = new Vector2(_scrollView.Size.x, cursor.Y);
    }

    // Threaded through every row-builder below instead of a plain `ref float` - headers/dividers/rows
    // are no longer uniform height, and each row also needs a unique CanvasPanel child name.
    private sealed class RowCursor
    {
        public float Y;
        public int Count;
    }

    // ---------------- Actions tab ----------------

    private void BuildActionsRows(CanvasPanel content, RowCursor cursor, string fsmKey, FsmStateInfo state)
    {
        // Rank among this state's own Random-event-family actions specifically (not a raw action-array
        // index) - matches FsmActionSequencer.IndexRandomEventAction/FsmEditManager's own rank-based
        // sequencer addressing, so a state with more than one such action gets independently
        // addressable Sequencer buttons/blocks. -1 for any action that isn't itself a Random-event
        // action (AddActionHeaderRow only reads it when isRandom is true).
        int randomActionRank = -1;

        // Dropped once the blink has run its course so a much later rebuild doesn't re-attach a refresher
        // that would only ever evaluate to "off".
        if (Time.unscaledTime > _actionFlashUntil)
        {
            _actionFlashIndices.Clear();
        }

        for (int actionIndex = 0; actionIndex < state.Actions.Count; actionIndex++)
        {
            FsmActionInfo action = state.Actions[actionIndex];
            if (action.ActionType.Name.Contains("Random"))
            {
                randomActionRank++;
            }

            int groupStart = content.Elements.Count;
            CanvasSectionBlock block = BeginBlock(content, cursor);

            // Right-click toggles this one action's Enabled flag (FsmEditManager.SetActionEnabled)
            // without neutering the whole state - see FsmEditManager.DisableState for that coarser,
            // whole-state path. Drag-anywhere-on-the-block starts a reorder (FsmEditManager.MoveAction) -
            // see BeginActionDrag/DragAction/EndActionDrag. capturedActionIndex/liveAction are fresh
            // locals per loop iteration (actionIndex itself is a single reused `for`-loop variable), so
            // the closures below always refer to this action, not whichever one the loop lands on last.
            string capturedStateName = state.Name;
            int capturedActionIndex = actionIndex;
            string capturedExpectedActionTypeName = action.ActionType.Name;
            FsmStateAction liveAction = action.Action;
            block.Disabled = !liveAction.Enabled;
            block.OnRightClicked += () =>
                _editManager.SetActionEnabled(fsmKey, capturedStateName, capturedActionIndex, capturedExpectedActionTypeName, !liveAction.Enabled);
            _valueRefreshers.Add(() => block.Disabled = !liveAction.Enabled);

            // Driven from the shared per-frame refresher list rather than a coroutine - this panel has no
            // MonoBehaviour of its own to start one on, and RefreshLiveValues already runs every frame
            // whether or not anything rebuilt. FlashColor outranks Disabled/Selected in the block's own
            // tint, so the two refreshers can't fight each other regardless of which runs first.
            if (_actionFlashIndices.Contains(actionIndex))
            {
                CanvasSectionBlock flashBlock = block;
                Color flashColor = _actionFlashColor;
                _valueRefreshers.Add(() =>
                {
                    float remaining = _actionFlashUntil - Time.unscaledTime;
                    bool on = remaining > 0f && Mathf.Repeat(remaining, ActionFlashPeriod) > ActionFlashPeriod / 2f;
                    flashBlock.FlashColor = on ? flashColor : (Color?)null;
                });
            }
            block.AddEventTrigger(EventTriggerType.BeginDrag, e => BeginActionDrag(fsmKey, capturedStateName, capturedActionIndex, e));
            block.AddEventTrigger(EventTriggerType.Drag, DragAction);
            block.AddEventTrigger(EventTriggerType.EndDrag, EndActionDrag);

            AddActionHeaderRow(content, cursor, fsmKey, state, actionIndex, randomActionRank, action);

            foreach (FsmActionFieldInfo field in action.Fields)
            {
                AddActionFieldRow(content, cursor, fsmKey, state.Name, actionIndex, action, field);
            }

            EndBlock(block, cursor);
            _actionBlocks[actionIndex] = block;

            var groupWidgets = new List<(CanvasNode, Vector2)>();
            for (int i = groupStart; i < content.Elements.Count; i++)
            {
                CanvasNode node = content.Elements[i];
                groupWidgets.Add((node, node.LocalPosition));
            }

            _actionRowWidgets[actionIndex] = groupWidgets;
        }
    }

    private void AddActionFieldRow(CanvasPanel content, RowCursor cursor, string fsmKey, string stateName, int actionIndex, FsmActionInfo action, FsmActionFieldInfo field)
    {
        string expectedActionTypeName = action.ActionType.Name;
        string fieldName = field.FieldName;
        string label = field.IsHidden ? $"{fieldName} (hidden)" : fieldName;
        Color? labelColor = field.IsHidden ? _ui.HiddenFieldLabelColor : null;

        // Re-read every frame, not captured once - lets a right-click toggle on this action
        // (FsmEditManager.SetActionEnabled) grey this field's whole row live without a full
        // RebuildContent, same as block.Disabled in BuildActionsRows.
        bool IsActionDisabled() => !action.Action.Enabled;

        // PlayMaker action fields expose an array as Fsm<Type>[] (FsmFloat[], FsmEvent[], ...), never a
        // raw primitive array or an Array-typed FsmVariable - each element is its own NamedVariable, so
        // this renders one row per element instead of the single joined-string read-only row
        // FormatActionField would otherwise produce for the whole array.
        if (field.FieldValue is Array array)
        {
            AddActionFieldArrayRows(content, cursor, fsmKey, stateName, actionIndex, action, field, array);
            return;
        }

        float dotIndent = AddToggleDot(content, cursor, FieldIndent,
            () => _tracker.IsActionFieldTracked(fsmKey, stateName, actionIndex, fieldName),
            () =>
            {
                if (_tracker.IsActionFieldTracked(fsmKey, stateName, actionIndex, fieldName))
                {
                    _tracker.UntrackActionField(fsmKey, stateName, actionIndex, fieldName);
                }
                else
                {
                    _tracker.TrackActionField(fsmKey, stateName, actionIndex, fieldName);
                }
            }, IsActionDisabled);

        if (!FsmEditManager.TryFormatValue(field.FieldValue, out string formatted))
        {
            AddReadOnlyRow(content, cursor, label, () => FormatActionField(action.Action, field.Field.GetValue(action.Action)), _ui.ReadOnlyColor, dotIndent, labelColor, IsActionDisabled);
            return;
        }

        string ReadCurrentFieldText() =>
            FsmEditManager.TryFormatValue(field.Field.GetValue(action.Action), out string current) ? current : formatted;

        if (IsBoolLike(field.FieldValue))
        {
            AddBoolRow(content, cursor, label, () => ToBool(field.Field.GetValue(action.Action)), dotIndent, newValue =>
            {
                try
                {
                    _editManager.SetActionField(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, newValue.ToString(CultureInfo.InvariantCulture));
                }
                catch (Exception e)
                {
                    _logger.LogWarning($"[FsmMaster] Failed to set action field '{stateName}'[{actionIndex}].{fieldName}: {e.Message}");
                }
            }, labelColor, IsActionDisabled);
            return;
        }

        Color valueColor = ValueColorFor(field.FieldValue);
        AddTextFieldRow(content, cursor, label, ReadCurrentFieldText, valueColor, dotIndent, text =>
        {
            try
            {
                _editManager.SetActionField(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, text);
            }
            catch (Exception e)
            {
                _logger.LogWarning($"[FsmMaster] Failed to set action field '{stateName}'[{actionIndex}].{fieldName}: {e.Message}");
            }

            return ReadCurrentFieldText();
        }, labelColor, IsActionDisabled);
    }

    private void AddActionFieldArrayRows(CanvasPanel content, RowCursor cursor, string fsmKey, string stateName, int actionIndex, FsmActionInfo action, FsmActionFieldInfo field, Array array)
    {
        string expectedActionTypeName = action.ActionType.Name;
        string fieldName = field.FieldName;
        string arrayLabel = field.IsHidden ? $"{fieldName} (hidden)" : fieldName;
        Color? labelColor = field.IsHidden ? _ui.HiddenFieldLabelColor : null;

        // See AddActionFieldRow's own comment on why this is re-read every frame rather than captured.
        bool IsActionDisabled() => !action.Action.Enabled;

        AddArrayLengthRow(content, cursor, arrayLabel, labelColor ?? _ui.TextColor, FieldIndent, () => array.Length, targetLength =>
        {
            try
            {
                // AddActionFieldArrayElement grows a Fsm<Type>[] field by replacing its array with a new,
                // one-longer instance (a plain array can't grow in place), which leaves this cached
                // FsmActionFieldInfo pointing at the old, shorter one - hence counting up from the
                // captured length rather than re-reading it each iteration. RebuildContent re-collects
                // the whole state's actions before drawing them (see its Actions case), so the appended
                // rows are picked up from the live field rather than from this stale reference.
                for (int length = array.Length; length < targetLength; length++)
                {
                    _editManager.AddActionFieldArrayElement(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName);
                }

                for (int length = array.Length; length > targetLength; length--)
                {
                    _editManager.RemoveActionFieldArrayElementAt(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, length - 1);
                }
            }
            catch (Exception e)
            {
                _logger.LogWarning($"[FsmMaster] Failed to resize array '{stateName}'[{actionIndex}].{fieldName}: {e.Message}");
            }

            RebuildContent(_cachedFsm, _cachedStateName);
        }, IsActionDisabled);

        for (int elementIndex = 0; elementIndex < array.Length; elementIndex++)
        {
            object? element = array.GetValue(elementIndex);

            // Each element of an Fsm<Type>[] action field (unlike an FsmArray variable's boxed
            // elements) is its own NamedVariable, which is either bound to one of the FSM's own
            // named variables or left as an inline literal (empty Name) - showing the bound name
            // here is what actually tells BoolTestMulti-style actions (multiple FsmBool elements,
            // one per tested variable) apart, since "[i]" alone doesn't say which bool is being read.
            string elementLabel = element is NamedVariable namedElement && !string.IsNullOrEmpty(namedElement.Name)
                ? $"[{elementIndex}] \"{namedElement.Name}\""
                : $"[{elementIndex}]";
            int capturedIndex = elementIndex;

            float dotIndent = AddToggleDot(content, cursor, ArrayElementIndent,
                () => _tracker.IsActionFieldArrayElementTracked(fsmKey, stateName, actionIndex, fieldName, capturedIndex),
                () =>
                {
                    if (_tracker.IsActionFieldArrayElementTracked(fsmKey, stateName, actionIndex, fieldName, capturedIndex))
                    {
                        _tracker.UntrackActionFieldArrayElement(fsmKey, stateName, actionIndex, fieldName, capturedIndex);
                    }
                    else
                    {
                        _tracker.TrackActionFieldArrayElement(fsmKey, stateName, actionIndex, fieldName, capturedIndex);
                    }
                }, IsActionDisabled);

            if (!FsmEditManager.TryFormatValue(element, out string formatted))
            {
                AddReadOnlyRow(content, cursor, elementLabel, () => FormatActionField(action.Action, ReadCurrentElement(capturedIndex)), _ui.ReadOnlyColor, dotIndent, labelColor, IsActionDisabled);
                continue;
            }

            if (IsBoolLike(element))
            {
                AddBoolRow(content, cursor, elementLabel, () => ToBool(ReadCurrentElement(capturedIndex)), dotIndent, newValue =>
                {
                    try
                    {
                        _editManager.SetActionFieldArrayElement(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, capturedIndex, newValue.ToString(CultureInfo.InvariantCulture));
                    }
                    catch (Exception e)
                    {
                        _logger.LogWarning($"[FsmMaster] Failed to set action field '{stateName}'[{actionIndex}].{fieldName}[{capturedIndex}]: {e.Message}");
                    }
                }, labelColor, IsActionDisabled);
                continue;
            }

            string ReadCurrentElementText() =>
                FsmEditManager.TryFormatValue(ReadCurrentElement(capturedIndex), out string current) ? current : formatted;

            Color valueColor = ValueColorFor(element);
            AddTextFieldRow(content, cursor, elementLabel, ReadCurrentElementText, valueColor, dotIndent, text =>
            {
                try
                {
                    _editManager.SetActionFieldArrayElement(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, capturedIndex, text);
                }
                catch (Exception e)
                {
                    _logger.LogWarning($"[FsmMaster] Failed to set action field '{stateName}'[{actionIndex}].{fieldName}[{capturedIndex}]: {e.Message}");
                }

                return ReadCurrentElementText();
            }, labelColor, IsActionDisabled);
        }

        AddArraySeparatorRow(content, cursor, FieldIndent);

        // Re-reads element i of this same array field directly off the live action each time - array
        // is only this frame's snapshot (from FsmDataCollector), so index i's own value must be
        // re-fetched through the live field reference, not through the captured array/element objects.
        object? ReadCurrentElement(int i) =>
            field.Field.GetValue(action.Action) is Array refreshed && i < refreshed.Length ? refreshed.GetValue(i) : null;
    }

    // ---------------- Events tab (no per-event "value" - clicking a row instead requests the graph
    // overlay highlight every state whose action sends it, see AddEventRow) ----------------

    private void BuildEventsRows(CanvasPanel content, RowCursor cursor, FsmInfo fsm)
    {
        if (fsm.Fsm.Events.Length == 0)
        {
            return;
        }

        CanvasSectionBlock block = BeginBlock(content, cursor);

        AddSectionHeaderRow(content, cursor, "Events", RowIndent);

        foreach (FsmEvent fsmEvent in fsm.Fsm.Events)
        {
            AddEventRow(content, cursor, fsmEvent.Name);
        }

        EndBlock(block, cursor);
    }

    // Toggled reflects _cachedHighlightedEventName (set from FsmTabState.HighlightedEventName via
    // Refresh) rather than tracking its own click state - clicking just reports the click
    // (PendingEventHighlightToggle); the loader's Update loop decides whether that's a new highlight or
    // a toggle-off and writes the result back onto the active tab, which the next Refresh().
    private void AddEventRow(CanvasPanel content, RowCursor cursor, string eventName)
    {
        CanvasButton row = content.Add(new CanvasButton($"Row{cursor.Count++}", _ui));
        row.Text.Text = eventName;
        row.Text.Alignment = TextAnchor.MiddleLeft;
        row.Text.Overflow = HorizontalWrapMode.Overflow;
        row.LocalPosition = new Vector2(FieldIndent, cursor.Y);
        row.Size = new Vector2(Mathf.Max(0f, _scrollView.Size.x - FieldIndent - BlockRightGap), RowHeight);

        // Green rather than CanvasButton's default toggled blue - matches the graph's search ring
        // (SearchColor), the blink on the action a search resolves to, and FsmTabStripPanel's own blink,
        // so a search reads as the same green indicator everywhere it shows up.
        row.ToggledTint = _ui.SuccessColor;
        row.Toggled = eventName == _cachedHighlightedEventName;
        row.Build();
        row.OnClicked += () => PendingEventHighlightToggle = eventName;

        cursor.Y += RowHeight;
    }

    // ---------------- Variables tab ----------------

    private void BuildVariableRows(CanvasPanel content, RowCursor cursor, string fsmKey, FsmInfo fsm)
    {
        FsmVariables variables = fsm.Fsm.Variables;

        AddNamedVariableGroup(content, cursor, fsmKey, "Float", variables.FloatVariables);
        AddNamedVariableGroup(content, cursor, fsmKey, "Int", variables.IntVariables);
        AddNamedVariableGroup(content, cursor, fsmKey, "Bool", variables.BoolVariables);
        AddNamedVariableGroup(content, cursor, fsmKey, "String", variables.StringVariables);
        AddNamedVariableGroup(content, cursor, fsmKey, "Vector2", variables.Vector2Variables);
        AddNamedVariableGroup(content, cursor, fsmKey, "Vector3", variables.Vector3Variables);
        AddNamedVariableGroup(content, cursor, fsmKey, "Rect", variables.RectVariables);
        AddNamedVariableGroup(content, cursor, fsmKey, "Quaternion", variables.QuaternionVariables);
        AddNamedVariableGroup(content, cursor, fsmKey, "Color", variables.ColorVariables);
        AddNamedVariableGroup(content, cursor, fsmKey, "Enum", variables.EnumVariables);

        // Reference/collection-typed variables stay outside FsmEditManager.SupportedVariableTypes (see
        // FsmEditManager.ApplyVariableOverride) - always read-only, own bespoke display untouched.
        AddReadOnlyGroup(content, cursor, fsmKey, "GameObject", variables.GameObjectVariables, v => v.Value != null ? v.Value.name : "null");
        AddReadOnlyGroup(content, cursor, fsmKey, "Object", variables.ObjectVariables, v => v.Value != null ? v.Value.ToString() : "null");
        AddReadOnlyGroup(content, cursor, fsmKey, "Material", variables.MaterialVariables, v => v.Value != null ? v.Value.ToString() : "null");
        AddReadOnlyGroup(content, cursor, fsmKey, "Texture", variables.TextureVariables, v => v.Value != null ? v.Value.ToString() : "null");
        AddArrayVariableGroup(content, cursor, fsmKey, variables.ArrayVariables);
    }

    private void AddArrayVariableGroup(CanvasPanel content, RowCursor cursor, string fsmKey, FsmArray[] items)
    {
        if (items.Length == 0)
        {
            return;
        }

        CanvasSectionBlock block = BeginBlock(content, cursor);

        AddSectionHeaderRow(content, cursor, "Array", RowIndent);

        foreach (FsmArray array in items)
        {
            AddArrayVariableRow(content, cursor, fsmKey, array);
        }

        EndBlock(block, cursor);
    }

    // FsmArray stores every element as a boxed primitive keyed by its own ElementType, not as a
    // per-element NamedVariable - only the four simplest element types are editable here (see
    // FsmEditManager.SupportedArrayElementTypes for why vector/rect/quaternion/color-typed arrays are
    // excluded); anything else keeps the old single-row joined-string read-only display.
    private void AddArrayVariableRow(CanvasPanel content, RowCursor cursor, string fsmKey, FsmArray array)
    {
        string variableName = array.Name;

        if (!FsmEditManager.IsSupportedArrayElementType(array.ElementType))
        {
            AddReadOnlyRow(content, cursor, $"{variableName} ({array.ElementType})", () => string.Join(", ", Array.ConvertAll(array.Values, x => x?.ToString() ?? string.Empty)), _ui.ReadOnlyColor, FieldIndent);
            AddArraySeparatorRow(content, cursor, FieldIndent);
            return;
        }

        AddArrayLengthRow(content, cursor, $"{variableName} ({array.ElementType})", _ui.TextColor, FieldIndent, () => array.Length, targetLength =>
        {
            try
            {
                // Counted from the starting length rather than looping until array.Length reaches the
                // target: both calls log-and-return instead of throwing when they can't apply the change
                // (no live instance, unsupported element type), which a length-driven loop would spin on.
                for (int length = array.Length; length < targetLength; length++)
                {
                    _editManager.AddVariableArrayElement(fsmKey, variableName);
                }

                for (int length = array.Length; length > targetLength; length--)
                {
                    _editManager.RemoveVariableArrayElementAt(fsmKey, variableName, length - 1);
                }
            }
            catch (Exception e)
            {
                _logger.LogWarning($"[FsmMaster] Failed to resize array '{variableName}': {e.Message}");
            }

            RebuildContent(_cachedFsm, _cachedStateName);
        });

        for (int elementIndex = 0; elementIndex < array.Length; elementIndex++)
        {
            object? element = array.Get(elementIndex);
            string elementLabel = $"[{elementIndex}]";
            int capturedIndex = elementIndex;

            float dotIndent = AddToggleDot(content, cursor, ArrayElementIndent,
                () => _tracker.IsVariableArrayElementTracked(fsmKey, variableName, capturedIndex),
                () =>
                {
                    if (_tracker.IsVariableArrayElementTracked(fsmKey, variableName, capturedIndex))
                    {
                        _tracker.UntrackVariableArrayElement(fsmKey, variableName, capturedIndex);
                    }
                    else
                    {
                        _tracker.TrackVariableArrayElement(fsmKey, variableName, capturedIndex);
                    }
                });

            if (array.ElementType == VariableType.Bool)
            {
                AddBoolRow(content, cursor, elementLabel, () => Convert.ToBoolean(array.Get(capturedIndex)), dotIndent, newValue =>
                {
                    try
                    {
                        _editManager.SetVariableArrayElement(fsmKey, variableName, capturedIndex, newValue.ToString(CultureInfo.InvariantCulture));
                    }
                    catch (Exception e)
                    {
                        _logger.LogWarning($"[FsmMaster] Failed to set '{variableName}[{capturedIndex}]': {e.Message}");
                    }
                });
                continue;
            }

            string formatted = FsmEditManager.FormatArrayElement(array.ElementType, element);
            string ReadCurrentElementText() =>
                capturedIndex < array.Length ? FsmEditManager.FormatArrayElement(array.ElementType, array.Get(capturedIndex)) : formatted;

            Color valueColor = ValueColorFor(element);
            AddTextFieldRow(content, cursor, elementLabel, ReadCurrentElementText, valueColor, dotIndent, text =>
            {
                try
                {
                    _editManager.SetVariableArrayElement(fsmKey, variableName, capturedIndex, text);
                }
                catch (Exception e)
                {
                    _logger.LogWarning($"[FsmMaster] Failed to set '{variableName}[{capturedIndex}]': {e.Message}");
                }

                return ReadCurrentElementText();
            });
        }

        AddArraySeparatorRow(content, cursor, FieldIndent);
    }

    private void AddNamedVariableGroup<T>(CanvasPanel content, RowCursor cursor, string fsmKey, string typeName, T[] items) where T : NamedVariable
    {
        if (items.Length == 0)
        {
            return;
        }

        CanvasSectionBlock block = BeginBlock(content, cursor);

        AddSectionHeaderRow(content, cursor, typeName, RowIndent);

        foreach (T variable in items)
        {
            AddNamedVariableRow(content, cursor, fsmKey, variable);
        }

        EndBlock(block, cursor);
    }

    private void AddNamedVariableRow(CanvasPanel content, RowCursor cursor, string fsmKey, NamedVariable variable)
    {
        string variableName = variable.Name;
        float dotIndent = AddToggleDot(content, cursor, FieldIndent,
            () => _tracker.IsVariableTracked(fsmKey, variableName),
            () =>
            {
                if (_tracker.IsVariableTracked(fsmKey, variableName))
                {
                    _tracker.UntrackVariable(fsmKey, variableName);
                }
                else
                {
                    _tracker.TrackVariable(fsmKey, variableName);
                }
            });

        // TryFormatValue is also the editability gate here - every type this method is ever called for
        // (see AddNamedVariableGroup's call sites above) is in FsmEditManager.SupportedVariableTypes,
        // so this always succeeds in practice; kept as a real check (not asserted) so this stays correct
        // if a caller is ever added for a type outside that set.
        if (!FsmEditManager.TryFormatValue(variable, out string formatted))
        {
            AddReadOnlyRow(content, cursor, variable.Name, () => FsmEditManager.TryFormatValue(variable, out string current) ? current : formatted, _ui.ReadOnlyColor, dotIndent);
            return;
        }

        string variableType = variable.VariableType.ToString();
        string ReadCurrentVariableText() => FsmEditManager.TryFormatValue(variable, out string current) ? current : formatted;

        if (IsBoolLike(variable))
        {
            AddBoolRow(content, cursor, variableName, () => ToBool(variable), dotIndent, newValue =>
            {
                try
                {
                    _editManager.SetVariable(fsmKey, variableName, variableType, newValue.ToString(CultureInfo.InvariantCulture));
                }
                catch (Exception e)
                {
                    _logger.LogWarning($"[FsmMaster] Failed to set variable '{variableName}': {e.Message}");
                }
            });
            return;
        }

        Color valueColor = ValueColorFor(variable);
        AddTextFieldRow(content, cursor, variableName, ReadCurrentVariableText, valueColor, dotIndent, text =>
        {
            try
            {
                _editManager.SetVariable(fsmKey, variableName, variableType, text);
            }
            catch (Exception e)
            {
                _logger.LogWarning($"[FsmMaster] Failed to set variable '{variableName}': {e.Message}");
            }

            return ReadCurrentVariableText();
        });
    }

    private void AddReadOnlyGroup<T>(CanvasPanel content, RowCursor cursor, string fsmKey, string typeName, T[] items, Func<T, string> formatValue) where T : NamedVariable
    {
        if (items.Length == 0)
        {
            return;
        }

        CanvasSectionBlock block = BeginBlock(content, cursor);

        AddSectionHeaderRow(content, cursor, typeName, RowIndent);

        foreach (T item in items)
        {
            string variableName = item.Name;

            // GameObject/Object/Material/Texture variables are read-only for editing purposes, but
            // FsmVariableTracker.ResolveCurrentValue resolves any NamedVariable generically via
            // FindVariable + ToString() regardless of editability, so tracking these works fine too.
            float dotIndent = AddToggleDot(content, cursor, FieldIndent,
                () => _tracker.IsVariableTracked(fsmKey, variableName),
                () =>
                {
                    if (_tracker.IsVariableTracked(fsmKey, variableName))
                    {
                        _tracker.UntrackVariable(fsmKey, variableName);
                    }
                    else
                    {
                        _tracker.TrackVariable(fsmKey, variableName);
                    }
                });

            AddReadOnlyRow(content, cursor, item.Name, () => formatValue(item), _ui.ReadOnlyColor, dotIndent);
        }

        EndBlock(block, cursor);
    }

    // ---------------- Sequencer tab ----------------
    // One outlined block per open sequencer block key (StateName, ActionRank - ActionRank is the rank
    // among that state's own Random-event-family actions, see FsmActionSequencer.IndexRandomEventAction,
    // not a raw action array index), spanning every state in the current FSM tab that has one open - see
    // AddActionHeaderRow's own Sequencer button for how a block gets opened. Each block has no persistent
    // widget-level state of its own: every rebuild reads the live SequencerOverride (if any) fresh from
    // FsmEditManager, and every mutation (drag-drop, delete, loop change) writes straight back through
    // FsmEditManager and then forces an immediate RebuildContent - the same "apply immediately, no Save
    // button" convention every other editable row in this panel already follows.

    private void BuildSequencerRows(CanvasPanel content, RowCursor cursor, string fsmKey, FsmInfo fsm)
    {
        HashSet<(string StateName, int ActionRank)> keys = CollectOpenSequencerKeys(fsmKey);
        if (keys.Count == 0)
        {
            return;
        }

        foreach (FsmStateInfo state in fsm.States)
        {
            List<int> ranksForState = keys.Where(k => k.StateName == state.Name).Select(k => k.ActionRank).OrderBy(r => r).ToList();
            if (ranksForState.Count == 0)
            {
                continue;
            }

            int randomActionRank = -1;
            for (int actionIndex = 0; actionIndex < state.Actions.Count; actionIndex++)
            {
                FsmActionInfo action = state.Actions[actionIndex];
                if (!action.ActionType.Name.Contains("Random"))
                {
                    continue;
                }

                randomActionRank++;
                if (!ranksForState.Contains(randomActionRank))
                {
                    continue;
                }

                // Only disambiguated with a "(x)" ordinal when this state actually has more than one
                // open block - a state with just one reads as a plain state name.
                string label = ranksForState.Count > 1
                    ? $"{state.Name} ({ranksForState.IndexOf(randomActionRank) + 1})"
                    : state.Name;

                BuildSequencerBlock(content, cursor, fsmKey, state, randomActionRank, action, label);
            }
        }
    }

    // Union of every state+rank with an actually-installed SequencerOverride (persists independently of
    // this panel, e.g. after Save/Load or a scene revisit) and every state+rank the user has explicitly
    // opened this session but may not have populated yet (see _openSequencerBlocks's own comment).
    private HashSet<(string StateName, int ActionRank)> CollectOpenSequencerKeys(string fsmKey)
    {
        var keys = new HashSet<(string, int)>();

        FsmEditSet? editSet = _editManager.GetActiveEditSet(fsmKey);
        if (editSet != null)
        {
            foreach (SequencerOverride s in editSet.SequencerOverrides)
            {
                keys.Add((s.StateName, s.ActionIndex));
            }
        }

        if (_openSequencerBlocks.TryGetValue(fsmKey, out HashSet<(string, int)>? opened))
        {
            keys.UnionWith(opened);
        }

        return keys;
    }

    private void BuildSequencerBlock(CanvasPanel content, RowCursor cursor, string fsmKey, FsmStateInfo state, int actionRank, FsmActionInfo action, string label)
    {
        CanvasSectionBlock block = BeginBlock(content, cursor);

        float gap = UICommon.ScaleWidth(4f);
        float contentWidth = Mathf.Max(0f, _scrollView.Size.x - RowIndent - BlockRightGap);
        float headerWidth = Mathf.Max(0f, contentWidth - CloseButtonSize - gap);

        CanvasText header = content.Add(new CanvasText($"Row{cursor.Count++}", _ui));
        header.Text = label;
        header.Font = _ui.HeaderFont;
        header.FontStyle = FontStyle.Bold;
        header.Color = _ui.TypeBadgeColor;
        header.Overflow = HorizontalWrapMode.Overflow;
        header.LocalPosition = new Vector2(RowIndent, cursor.Y);
        header.Size = new Vector2(headerWidth, HeaderRowHeight);
        header.Build();

        CanvasButton closeButton = content.Add(new CanvasButton($"Row{cursor.Count++}", _ui));
        closeButton.NormalTint = _ui.DestructiveColor;
        closeButton.ToggledTint = _ui.DestructiveColor;
        closeButton.Tint = _ui.DestructiveColor;
        closeButton.Text.Text = "x";
        closeButton.Text.Color = Color.white;
        closeButton.LocalPosition = new Vector2(RowIndent + headerWidth + gap, cursor.Y);
        closeButton.Size = new Vector2(CloseButtonSize, HeaderRowHeight);
        closeButton.Build();
        string stateName = state.Name;
        closeButton.OnClicked += () => CloseSequencerBlock(fsmKey, stateName, actionRank);

        cursor.Y += HeaderRowHeight;

        float columnWidth = Mathf.Max(0f, (contentWidth - ColumnGap) / 2f);
        float leftX = RowIndent;
        float rightX = leftX + columnWidth + ColumnGap;
        float columnTopY = cursor.Y;

        List<string> pattern = GetSequencerPattern(fsmKey, stateName, actionRank);
        bool indefinite = GetSequencerIndefinite(fsmKey, stateName, actionRank);
        int fixedExtraLoops = GetSequencerFixedExtraLoops(fsmKey, stateName, actionRank);
        List<string> candidateEvents = FsmActionSequencer.ExtractEventCandidates(action.Action, state.State).Select(e => e.Name).ToList();

        float leftBottomY = BuildSequenceColumn(content, cursor, fsmKey, stateName, actionRank, pattern, leftX, columnTopY, columnWidth);
        float rightBottomY = BuildLoopAndEventsColumn(content, cursor, fsmKey, stateName, actionRank, candidateEvents, indefinite, fixedExtraLoops, rightX, columnTopY, columnWidth);

        cursor.Y = Mathf.Max(leftBottomY, rightBottomY);

        // An invisible hit-area widget (no Graphic component, so it never renders or blocks raycasts -
        // see CanvasPanel) spanning down to the taller of the two columns, not just the Sequence
        // column's own, possibly shorter, content - covers a short Sequence column while Events is the
        // taller one, and (via BuildSequenceColumn's own always-present blank row) still leaves real,
        // visible catch space below the last sequence entry. Positioned/sized through the normal
        // LocalPosition/Size pipeline so EndDrag can hit-test against its own Position/Size (via
        // IsPointOver) exactly like every other click/hover check in this codebase already does.
        CanvasPanel sequenceHitArea = content.Add(new CanvasPanel($"Row{cursor.Count++}"));
        sequenceHitArea.LocalPosition = new Vector2(leftX, columnTopY);
        sequenceHitArea.Size = new Vector2(columnWidth, cursor.Y - columnTopY);
        sequenceHitArea.Build();
        _sequenceColumnHitAreas[(stateName, actionRank)] = sequenceHitArea;

        EndBlock(block, cursor);
        _sequencerBlockWidgets[(stateName, actionRank)] = block;
    }

    // Left column: the ordered pattern - a draggable, reorderable, deletable row per entry. Records this
    // block's own per-row widgets for EndDrag's own drop-index resolution (see ComputeDropIndex, which
    // hit-tests directly against each row's own Position/Size) - the column's overall drop-acceptance
    // hit area is recorded separately by the caller (BuildSequencerBlock), once it knows the taller of
    // this column and the Loop+Events one, so a drop below the last event still lands inside the block
    // instead of being rejected right past the last row's own bottom edge.
    private float BuildSequenceColumn(CanvasPanel content, RowCursor cursor, string fsmKey, string stateName, int actionRank, List<string> pattern, float x, float y, float width)
    {
        (string, int) blockKey = (stateName, actionRank);

        CanvasText header = content.Add(new CanvasText($"Row{cursor.Count++}", _ui) { Text = "Sequence" });
        header.Color = _ui.ReadOnlyColor;
        header.Overflow = HorizontalWrapMode.Overflow;
        header.LocalPosition = new Vector2(x, y);
        header.Size = new Vector2(width, RowHeight);
        header.Build();
        y += RowHeight;

        var rowWidgets = new List<CanvasNode>();

        float dragWidth = Mathf.Max(0f, width - SeqDeleteButtonSize - SeqRowGap);
        for (int i = 0; i < pattern.Count; i++)
        {
            int capturedIndex = i;
            string eventName = pattern[i];

            CanvasButton dragSurface = content.Add(new CanvasButton($"Row{cursor.Count++}", _ui));
            dragSurface.Text.Text = $"{i + 1}. {eventName}";
            dragSurface.Text.Alignment = TextAnchor.MiddleLeft;
            dragSurface.Text.Overflow = HorizontalWrapMode.Overflow;
            dragSurface.LocalPosition = new Vector2(x, y);
            dragSurface.Size = new Vector2(dragWidth, RowHeight);
            dragSurface.Build();
            dragSurface.AddEventTrigger(EventTriggerType.BeginDrag, e => BeginDragReorder(blockKey, capturedIndex, eventName, e));
            dragSurface.AddEventTrigger(EventTriggerType.Drag, MoveDragGhost);
            dragSurface.AddEventTrigger(EventTriggerType.EndDrag, e => EndDrag(fsmKey, e));

            // Added after the drag surface, so it renders/hit-tests on top - same layering
            // FsmTabStripPanel's own close-button-over-select-button uses.
            CanvasButton deleteButton = content.Add(new CanvasButton($"Row{cursor.Count++}", _ui));
            deleteButton.NormalTint = _ui.DestructiveColor;
            deleteButton.ToggledTint = _ui.DestructiveColor;
            deleteButton.Tint = _ui.DestructiveColor;
            deleteButton.Text.Text = "x";
            deleteButton.Text.Color = Color.white;
            deleteButton.LocalPosition = new Vector2(x + dragWidth + SeqRowGap, y);
            deleteButton.Size = new Vector2(SeqDeleteButtonSize, RowHeight);
            deleteButton.Build();
            deleteButton.OnClicked += () => RemovePatternEntry(fsmKey, stateName, actionRank, capturedIndex);

            rowWidgets.Add(dragSurface);
            y += RowHeight + SeqRowGap;
        }

        // A minimum of one blank row always sits below the real entries (or alone, if the pattern is
        // still empty) - a bigger, easier-to-hit drop target than relying on empty space past the last
        // row's own bottom edge, and always shows the "drag events here" hint so the row's own purpose
        // (append more here) stays clear even once other entries already exist above it. Not itself
        // draggable/deletable, and deliberately NOT added to rowWidgets: EndDrag's own "past the last
        // row's midpoint -> append at the end" fallback already resolves a drop anywhere on or below it
        // to the end of the list, so adding it there would only make that same fallback trigger one row
        // sooner with no behavioral difference.
        CanvasImage blankRow = content.Add(new CanvasImage($"Row{cursor.Count++}", _ui) { Tint = Color.clear });
        blankRow.LocalPosition = new Vector2(x, y);
        blankRow.Size = new Vector2(width, RowHeight);
        blankRow.AddBorder(_ui.PanelBorder);
        blankRow.Build();

        CanvasText hint = content.Add(new CanvasText($"Row{cursor.Count++}", _ui) { Text = "(drag events here)" });
        hint.Color = _ui.ReadOnlyColor;
        hint.Alignment = TextAnchor.MiddleCenter;
        hint.Overflow = HorizontalWrapMode.Overflow;
        hint.LocalPosition = new Vector2(x, y);
        hint.Size = new Vector2(width, RowHeight);
        hint.Build();

        y += RowHeight;

        _sequenceRowWidgets[blockKey] = rowWidgets;

        return y;
    }

    // Right column: Loop mode/count on top, the candidate-event palette ("Events") beneath it - each
    // Events block is draggable into this same block's own Sequence column (left).
    private float BuildLoopAndEventsColumn(CanvasPanel content, RowCursor cursor, string fsmKey, string stateName, int actionRank, List<string> candidateEvents, bool indefinite, int fixedExtraLoops, float x, float y, float width)
    {
        CanvasText loopHeader = content.Add(new CanvasText($"Row{cursor.Count++}", _ui) { Text = "Loop" });
        loopHeader.Color = _ui.ReadOnlyColor;
        loopHeader.Overflow = HorizontalWrapMode.Overflow;
        loopHeader.LocalPosition = new Vector2(x, y);
        loopHeader.Size = new Vector2(width, RowHeight);
        loopHeader.Build();
        y += RowHeight;

        float toggleWidth = Mathf.Max(0f, (width - SeqRowGap) / 2f);

        CanvasButton fixedButton = content.Add(new CanvasButton($"Row{cursor.Count++}", _ui));
        fixedButton.Text.Text = "Fixed";
        fixedButton.Toggled = !indefinite;
        fixedButton.LocalPosition = new Vector2(x, y);
        fixedButton.Size = new Vector2(toggleWidth, RowHeight);
        fixedButton.Build();
        fixedButton.OnClicked += () => SetLoopMode(fsmKey, stateName, actionRank, indefinite: false);

        CanvasButton indefiniteButton = content.Add(new CanvasButton($"Row{cursor.Count++}", _ui));
        indefiniteButton.Text.Text = "Indefinite";
        indefiniteButton.Toggled = indefinite;
        indefiniteButton.LocalPosition = new Vector2(x + toggleWidth + SeqRowGap, y);
        indefiniteButton.Size = new Vector2(Mathf.Max(0f, width - toggleWidth - SeqRowGap), RowHeight);
        indefiniteButton.Build();
        indefiniteButton.OnClicked += () => SetLoopMode(fsmKey, stateName, actionRank, indefinite: true);

        y += RowHeight + SeqRowGap;

        if (!indefinite)
        {
            CanvasImage countBackground = content.Add(new CanvasImage($"Row{cursor.Count++}", _ui) { Tint = _ui.ButtonNormal });
            countBackground.LocalPosition = new Vector2(x, y);
            countBackground.Size = new Vector2(width, RowHeight);
            countBackground.AddBorder(_ui.PanelBorder);
            countBackground.Build();

            CanvasTextField countField = content.Add(new CanvasTextField($"Row{cursor.Count++}", _ui));
            countField.Text = fixedExtraLoops.ToString(CultureInfo.InvariantCulture);
            countField.LocalPosition = new Vector2(x + 3f, y);
            countField.Size = new Vector2(Mathf.Max(0f, width - 6f), RowHeight);
            countField.Build();
            countField.OnSubmit += text => SubmitLoopCount(fsmKey, stateName, actionRank, text);

            y += RowHeight;
        }

        y += SeqRowGap;

        CanvasText eventsHeader = content.Add(new CanvasText($"Row{cursor.Count++}", _ui) { Text = "Events" });
        eventsHeader.Color = _ui.ReadOnlyColor;
        eventsHeader.Overflow = HorizontalWrapMode.Overflow;
        eventsHeader.LocalPosition = new Vector2(x, y);
        eventsHeader.Size = new Vector2(width, RowHeight);
        eventsHeader.Build();
        y += RowHeight;

        (string, int) blockKey = (stateName, actionRank);
        foreach (string eventName in candidateEvents)
        {
            CanvasButton eventBlock = content.Add(new CanvasButton($"Row{cursor.Count++}", _ui));
            eventBlock.Text.Text = eventName;
            eventBlock.Text.Alignment = TextAnchor.MiddleLeft;
            eventBlock.Text.Overflow = HorizontalWrapMode.Overflow;
            eventBlock.LocalPosition = new Vector2(x, y);
            eventBlock.Size = new Vector2(width, RowHeight);
            eventBlock.Build();
            eventBlock.AddEventTrigger(EventTriggerType.BeginDrag, e => BeginDragFromEvents(blockKey, eventName, e));
            eventBlock.AddEventTrigger(EventTriggerType.Drag, MoveDragGhost);
            eventBlock.AddEventTrigger(EventTriggerType.EndDrag, e => EndDrag(fsmKey, e));

            y += RowHeight + SeqRowGap;
        }

        return y;
    }

    private SequencerOverride? FindSequencerOverride(string fsmKey, string stateName, int actionRank) =>
        _editManager.GetActiveEditSet(fsmKey)?.SequencerOverrides.FirstOrDefault(s => s.StateName == stateName && s.ActionIndex == actionRank);

    private List<string> GetSequencerPattern(string fsmKey, string stateName, int actionRank)
    {
        SequencerOverride? existing = FindSequencerOverride(fsmKey, stateName, actionRank);
        return existing != null ? new List<string>(existing.Pattern) : new List<string>();
    }

    private bool GetSequencerIndefinite(string fsmKey, string stateName, int actionRank)
    {
        SequencerOverride? existing = FindSequencerOverride(fsmKey, stateName, actionRank);
        return existing == null || existing.RepeatCount == 0;
    }

    private int GetSequencerFixedExtraLoops(string fsmKey, string stateName, int actionRank)
    {
        SequencerOverride? existing = FindSequencerOverride(fsmKey, stateName, actionRank);
        return existing != null ? Mathf.Max(0, existing.RepeatCount - 1) : 0;
    }

    // Every Sequencer-tab mutation (add/remove/reorder a pattern entry, change loop mode/count) funnels
    // through here, matching this panel's existing SetVariable/SetActionField "apply immediately"
    // convention - no separate Save button. Ends with a direct RebuildContent call (bypassing Refresh's
    // cache guard, which only gates on (fsm, stateName, subtab) and would otherwise leave a structural
    // change - a new/removed/reordered row - unreflected until something else happens to change that
    // cache key).
    private void ApplySequencer(string fsmKey, string stateName, int actionRank, List<string> pattern, bool indefinite, int fixedExtraLoops)
    {
        if (pattern.Count == 0)
        {
            _editManager.RemoveSequencer(fsmKey, stateName, actionRank);
        }
        else
        {
            _editManager.InstallSequencer(fsmKey, new SequencerOverride
            {
                StateName = stateName,
                ActionIndex = actionRank,
                Pattern = new List<string>(pattern),
                RepeatCount = indefinite ? 0 : fixedExtraLoops + 1,
            });
        }

        RebuildContent(_cachedFsm, _cachedStateName);
    }

    private void RemovePatternEntry(string fsmKey, string stateName, int actionRank, int index)
    {
        List<string> pattern = GetSequencerPattern(fsmKey, stateName, actionRank);
        if (index < 0 || index >= pattern.Count)
        {
            return;
        }

        pattern.RemoveAt(index);
        ApplySequencer(fsmKey, stateName, actionRank, pattern, GetSequencerIndefinite(fsmKey, stateName, actionRank), GetSequencerFixedExtraLoops(fsmKey, stateName, actionRank));
    }

    private void SetLoopMode(string fsmKey, string stateName, int actionRank, bool indefinite)
    {
        List<string> pattern = GetSequencerPattern(fsmKey, stateName, actionRank);
        int fixedExtraLoops = GetSequencerFixedExtraLoops(fsmKey, stateName, actionRank);
        ApplySequencer(fsmKey, stateName, actionRank, pattern, indefinite, fixedExtraLoops);
    }

    private void SubmitLoopCount(string fsmKey, string stateName, int actionRank, string text)
    {
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) || n < 0)
        {
            n = 0;
        }

        List<string> pattern = GetSequencerPattern(fsmKey, stateName, actionRank);
        ApplySequencer(fsmKey, stateName, actionRank, pattern, indefinite: false, fixedExtraLoops: n);
    }

    // Removes the block from view AND uninstalls its live sequencer (restoring the original random
    // action) - the block's own explicit close button, distinct from emptying its pattern (which
    // uninstalls the live sequencer too, via ApplySequencer, but leaves the now-empty block open for
    // further editing).
    private void CloseSequencerBlock(string fsmKey, string stateName, int actionRank)
    {
        _editManager.RemoveSequencer(fsmKey, stateName, actionRank);

        if (_openSequencerBlocks.TryGetValue(fsmKey, out HashSet<(string, int)>? opened))
        {
            opened.Remove((stateName, actionRank));
        }

        _showStatus("Sequencer Removed", _ui.SuccessColor);

        RebuildContent(_cachedFsm, _cachedStateName);
    }

    // ---- Sequencer drag/drop ----
    // Drop-to-target-index rather than continuous live-reorder-while-dragging: there's no existing
    // precedent in this codebase for reflowing sibling row positions mid-drag (the only other uGUI drag
    // consumer, CanvasResizeHandle, only ever reads raw per-frame delta), and calling into FsmEditManager
    // on every Drag frame would spam dozens of live-install calls per second for no benefit. One
    // ApplySequencer call per completed gesture is simpler and still gives correct, predictable
    // reordering.

    private void BeginDragFromEvents((string StateName, int ActionRank) blockKey, string eventName, PointerEventData e)
    {
        _dragBlockKey = blockKey;
        _dragEventName = eventName;
        _dragSourceIndex = null;
        ShowDragGhost(eventName, e);
    }

    private void BeginDragReorder((string StateName, int ActionRank) blockKey, int sourceIndex, string eventName, PointerEventData e)
    {
        _dragBlockKey = blockKey;
        _dragEventName = eventName;
        _dragSourceIndex = sourceIndex;
        ShowDragGhost(eventName, e);
    }

    private void ShowDragGhost(string eventName, PointerEventData e)
    {
        _dragGhostText.Text = eventName;
        _dragGhost.ActiveSelf = true;
        MoveDragGhost(e);
    }

    private void MoveDragGhost(PointerEventData e)
    {
        Vector2 mouseTopLeft = new(e.position.x, Screen.height - e.position.y);
        _dragGhost.LocalPosition = mouseTopLeft - Position + new Vector2(10f, 10f);
    }

    // Cross-block drops are rejected outright - a drop is only accepted if it lands inside the SAME
    // block's own Sequence-column hit area the drag originated from (_dragBlockKey), since a block's
    // Events column only ever offers candidates for, and only ever makes sense to feed into, that same
    // block's own Sequence.
    private void EndDrag(string fsmKey, PointerEventData e)
    {
        _dragGhost.ActiveSelf = false;

        (string StateName, int ActionRank)? blockKey = _dragBlockKey;
        string? draggedEventName = _dragEventName;
        int? sourceIndex = _dragSourceIndex;
        _dragBlockKey = null;
        _dragEventName = null;
        _dragSourceIndex = null;

        if (blockKey == null || draggedEventName == null)
        {
            return;
        }

        if (!_sequenceColumnHitAreas.TryGetValue(blockKey.Value, out CanvasNode? hitArea) || !hitArea.IsPointOver(e.position))
        {
            return; // dropped outside this block's own Sequence column - cancel with no mutation
        }

        List<string> pattern = GetSequencerPattern(fsmKey, blockKey.Value.StateName, blockKey.Value.ActionRank);
        int dropIndex = ComputeDropIndex(blockKey.Value, e.position);

        if (sourceIndex.HasValue)
        {
            int from = sourceIndex.Value;
            if (from < 0 || from >= pattern.Count)
            {
                return;
            }

            pattern.RemoveAt(from);
            if (dropIndex > from)
            {
                dropIndex--;
            }
        }

        dropIndex = Mathf.Clamp(dropIndex, 0, pattern.Count);
        pattern.Insert(dropIndex, draggedEventName);

        ApplySequencer(fsmKey, blockKey.Value.StateName, blockKey.Value.ActionRank, pattern,
            GetSequencerIndefinite(fsmKey, blockKey.Value.StateName, blockKey.Value.ActionRank),
            GetSequencerFixedExtraLoops(fsmKey, blockKey.Value.StateName, blockKey.Value.ActionRank));
    }

    // Finds which row (if any) the drop point landed above the midpoint of, within the given block's own
    // recorded Sequence rows - compares screen-space Y directly against each row widget's own Position
    // (already fully resolved, including scroll offset, via the same LocalPosition/Parent.Position chain
    // that positions it on screen in the first place), rather than re-deriving content-space coordinates
    // by hand. Returns rows.Count (append) if the drop landed past the last row's own midpoint.
    private int ComputeDropIndex((string StateName, int ActionRank) blockKey, Vector2 screenPoint)
    {
        if (!_sequenceRowWidgets.TryGetValue(blockKey, out List<CanvasNode>? rows))
        {
            return 0;
        }

        float dropTopLeftY = Screen.height - screenPoint.y;

        for (int i = 0; i < rows.Count; i++)
        {
            CanvasNode row = rows[i];
            if (dropTopLeftY < row.Position.y + row.Size.y / 2f)
            {
                return i;
            }
        }

        return rows.Count;
    }

    // ---- Actions tab reorder-drag ----
    // Continuous "others slide to fill" reorder (see the field-group comment on _actionDragHeights) -
    // deliberately different from the Sequencer tab's own drop-to-index gesture above, which only ever
    // shows a floating ghost label and resolves the target on release. Here every sibling block's own
    // LocalPosition is recomputed and reassigned on every Drag frame, so the reorder previews live; only
    // FsmEditManager.MoveAction is deferred to the drop.

    private void BeginActionDrag(string fsmKey, string stateName, int actionIndex, PointerEventData e)
    {
        if (!_actionBlocks.TryGetValue(actionIndex, out CanvasSectionBlock? draggedBlock))
        {
            return;
        }

        _actionDragFsmKey = fsmKey;
        _actionDragStateName = stateName;
        _actionDragSourceIndex = actionIndex;
        _actionDragPreviewIndex = actionIndex;

        _actionDragHeights.Clear();
        for (int i = 0; i < _actionBlocks.Count; i++)
        {
            _actionDragHeights.Add(_actionBlocks[i].Size.y);
        }

        _actionDragGrabOffsetY = ScreenToContentY(e.position) - draggedBlock.LocalPosition.y;

        // Solid, opaque background for the duration of the drag (see SectionBlockDraggingColor) - reset
        // implicitly once EndActionDrag's unconditional RebuildContent destroys and recreates every
        // block from scratch, so there's no matching "set it back to false" anywhere.
        draggedBlock.Dragging = true;
    }

    private void DragAction(PointerEventData e)
    {
        if (_actionDragSourceIndex < 0)
        {
            return;
        }

        float draggedTopY = ScreenToContentY(e.position) - _actionDragGrabOffsetY;
        float draggedHeight = _actionDragHeights[_actionDragSourceIndex];

        _actionDragPreviewIndex = ComputeActionDropIndex(draggedTopY + draggedHeight / 2f);
        ReflowActionBlocksForDrag(draggedTopY);

        _scrollView.ScrollToShow(draggedTopY, draggedHeight);
    }

    private void EndActionDrag(PointerEventData e)
    {
        string? fsmKey = _actionDragFsmKey;
        string? stateName = _actionDragStateName;
        int sourceIndex = _actionDragSourceIndex;
        int targetIndex = _actionDragPreviewIndex;

        _actionDragFsmKey = null;
        _actionDragStateName = null;
        _actionDragSourceIndex = -1;
        _actionDragPreviewIndex = -1;
        _actionDragHeights.Clear();

        if (fsmKey == null || stateName == null || sourceIndex < 0)
        {
            return;
        }

        if (targetIndex != sourceIndex && _editManager.MoveAction(fsmKey, stateName, sourceIndex, targetIndex))
        {
            // The reorder is recorded, but the state is a sequence that's running right now, so its action
            // array can't be swapped until it's next left (see FsmEditManager.RebuildStateActionsSafely).
            // Both ends of the attempted move blink: the action that didn't move, and the slot it didn't
            // move into.
            FlashActions(_ui.SectionBlockBlockedColor, "WAITING ON STATE EXIT", sourceIndex, targetIndex);
        }

        // Unconditional, even on a same-index drop - RebuildContent is what undoes DragAction's own live
        // reposition of every block back to its real, laid-out-from-scratch position.
        RebuildContent(_cachedFsm, _cachedStateName);
    }

    // Arms the blink on the given action indices, in color, and puts message at the top of the right panel
    // unless it's null. The caller is expected to rebuild content afterwards (every structural edit
    // already does) - the flash set is read by BuildActionsRows, so arming it before the rebuild is what
    // makes the new blocks pick it up. Indices are in current-array space, i.e. the same space the rows on
    // screen are drawn in - for a deferred edit that's still the pre-edit order, precisely because the
    // edit hasn't been applied yet.
    private void FlashActions(Color color, string? message, params int[] actionIndices)
    {
        _actionFlashIndices.Clear();
        foreach (int index in actionIndices)
        {
            if (index >= 0)
            {
                _actionFlashIndices.Add(index);
            }
        }

        _actionFlashColor = color;
        _actionFlashUntil = Time.unscaledTime + ActionFlashDuration;

        if (message != null)
        {
            _showStatus(message, _ui.ErrorColor);
        }
    }

    // Content-space Y (same coordinate system as every block's own LocalPosition.y) for a drag pointer
    // position - converts through _scrollView.Content's own resolved screen Position rather than
    // tracking the current scroll offset by hand, the same technique ComputeDropIndex above uses via
    // each row widget's own Position.
    private float ScreenToContentY(Vector2 screenPoint)
    {
        float topLeftY = Screen.height - screenPoint.y;
        return topLeftY - (_scrollView.Content?.Position.y ?? 0f);
    }

    // Where the dragged block's center currently falls among every OTHER block, stacked tightly in their
    // own original relative order (i.e. as if the dragged one had already been removed) - the same
    // "compare against each candidate slot's own midpoint" approach ComputeDropIndex uses, just computed
    // against _actionDragHeights instead of reading built widgets directly, since the widgets in
    // question are themselves being repositioned live by ReflowActionBlocksForDrag every frame. Returns
    // an index into the N-1 "other" actions (0..othersCount inclusive) - exactly the second argument
    // MoveAction expects once the source is removed from consideration.
    private int ComputeActionDropIndex(float draggedCenterY)
    {
        float y = 0f;
        int previewIndex = 0;
        for (int i = 0; i < _actionDragHeights.Count; i++)
        {
            if (i == _actionDragSourceIndex)
            {
                continue;
            }

            float height = _actionDragHeights[i];
            if (draggedCenterY < y + height / 2f)
            {
                return previewIndex;
            }

            y += height + BlockGap;
            previewIndex++;
        }

        return previewIndex;
    }

    // Repositions every action's whole widget group (block + header + fields - see _actionRowWidgets) for
    // the current drag frame: every other action packs tightly in its own original relative order, with a
    // dragged-block-sized gap left open at _actionDragPreviewIndex so siblings visibly slide out of the
    // way as the drag passes them, while the dragged action's own widgets just follow the pointer
    // directly at draggedTopY rather than snapping into that gap - matching typical drag-list reorder
    // behavior, where the floating item and the gap it's about to drop into are shown separately until
    // release.
    private void ReflowActionBlocksForDrag(float draggedTopY)
    {
        float draggedHeight = _actionDragHeights[_actionDragSourceIndex];
        int insertAt = Mathf.Clamp(_actionDragPreviewIndex, 0, _actionDragHeights.Count - 1);

        float y = 0f;
        int posAmongOthers = 0;
        for (int i = 0; i < _actionDragHeights.Count; i++)
        {
            if (i == _actionDragSourceIndex)
            {
                continue;
            }

            if (posAmongOthers == insertAt)
            {
                y += draggedHeight + BlockGap;
            }

            MoveActionGroup(i, y);

            y += _actionDragHeights[i] + BlockGap;
            posAmongOthers++;
        }

        MoveActionGroup(_actionDragSourceIndex, draggedTopY);
    }

    // Moves every widget belonging to actionIndex (its block plus every header/field/dot/button row -
    // see _actionRowWidgets) so its block's own rest position lands at targetBlockY, applying that same
    // delta to every other widget in the group instead of the block alone - they're siblings under the
    // same content panel, not children of the block, so only moving the block would leave its header
    // text and field rows visually behind. _actionRowWidgets[actionIndex][0] is always the block itself
    // (BuildActionsRows snapshots the group starting right before BeginBlock adds it).
    private void MoveActionGroup(int actionIndex, float targetBlockY)
    {
        if (!_actionRowWidgets.TryGetValue(actionIndex, out List<(CanvasNode Node, Vector2 RestPosition)>? widgets) || widgets.Count == 0)
        {
            return;
        }

        float delta = targetBlockY - widgets[0].RestPosition.y;
        foreach ((CanvasNode node, Vector2 restPosition) in widgets)
        {
            node.LocalPosition = new Vector2(restPosition.x, restPosition.y + delta);
        }
    }

    // ---- "Add New Action" box ----

    // A picker-row click always wins over free-typed text (see the field's own comment); otherwise the
    // typed text only resolves if it's an exact, unambiguous match against exactly one available action's
    // DisplayName - a half-typed prefix with several matches (or none) resolves to nothing rather than
    // guessing which one was meant.
    private (string DisplayName, string TypeName)? ResolveAddActionSelection()
    {
        if (_addActionSelectedTypeName != null && _addActionSelectedDisplayName != null)
        {
            return (_addActionSelectedDisplayName, _addActionSelectedTypeName);
        }

        string text = _addActionSearchField.LiveText.Trim();
        if (text.Length == 0)
        {
            return null;
        }

        (string DisplayName, string TypeName)? match = null;
        int matchCount = 0;
        foreach ((string displayName, string typeName) in _editManager.GetAvailableActionTypes())
        {
            if (string.Equals(displayName, text, StringComparison.OrdinalIgnoreCase))
            {
                match = (displayName, typeName);
                matchCount++;
            }
        }

        return matchCount == 1 ? match : null;
    }

    private void CommitAddAction(int index)
    {
        if (_cachedFsm?.Component == null || _cachedStateName == null)
        {
            return;
        }

        (string DisplayName, string TypeName)? selection = ResolveAddActionSelection();
        if (selection == null)
        {
            _showStatus("Pick An Action Type First", _ui.ErrorColor);
            return;
        }

        string fsmKey = FsmIdentity.GetFsmKey(_cachedFsm.Component);
        if (_editManager.AddAction(fsmKey, _cachedStateName, index, selection.Value.TypeName))
        {
            // Recorded, but the running sequence state won't take the new array until it's left - blink
            // the neighbours the insert would have landed between so it's clear where it's queued up.
            FlashActions(_ui.SectionBlockBlockedColor, "WAITING ON STATE EXIT", index - 1, index);
        }
        else
        {
            _showStatus("Action Added", _ui.SuccessColor);
        }

        _addActionSelectedTypeName = null;
        _addActionSelectedDisplayName = null;
        _addActionSearchField.Text = "";
        _addActionLastSearchText = "";
        _addActionPicker.Hide();

        RebuildContent(_cachedFsm, _cachedStateName);
    }

    // Polled every frame (CanvasTextField has no "changed" event, only OnSubmit on Enter/click-away - see
    // its own header comment) rather than only on submit, so the results dropdown narrows live as the
    // user types instead of only after they finish. A no-op unless the text actually changed since last
    // frame, and only shows the dropdown while the field is genuinely focused, so switching tabs or
    // clicking elsewhere doesn't keep reopening it.
    private void UpdateAddActionSearch()
    {
        if (_activeSubTab != SubTabKind.Actions)
        {
            return;
        }

        string text = _addActionSearchField.LiveText;
        if (text == _addActionLastSearchText)
        {
            return;
        }

        _addActionLastSearchText = text;

        // Typing away from a previously picked row's exact display name drops that selection - free
        // typing should re-resolve at commit time (see ResolveAddActionSelection), not silently keep
        // targeting whatever the user picked before they started editing the text again.
        if (_addActionSelectedDisplayName != null && text != _addActionSelectedDisplayName)
        {
            _addActionSelectedTypeName = null;
            _addActionSelectedDisplayName = null;
        }

        if (_addActionSearchField.IsFocused())
        {
            _addActionPicker.ShowFiltered(text);
        }
    }

    // ---- Actions tab insert-drag (dragging the Add box's "+" into the list) ----

    private void BeginActionInsertDrag(PointerEventData e)
    {
        if (_cachedFsm?.Component == null || _cachedStateName == null)
        {
            return;
        }

        (string DisplayName, string TypeName)? selection = ResolveAddActionSelection();
        if (selection == null)
        {
            _showStatus("Pick An Action Type First", _ui.ErrorColor);
            return;
        }

        _actionInsertDragActive = true;
        _actionInsertFsmKey = FsmIdentity.GetFsmKey(_cachedFsm.Component);
        _actionInsertStateName = _cachedStateName;
        _actionInsertActionTypeName = selection.Value.TypeName;
        _actionInsertPreviewIndex = _actionBlocks.Count;

        _actionInsertHeights.Clear();
        for (int i = 0; i < _actionBlocks.Count; i++)
        {
            _actionInsertHeights.Add(_actionBlocks[i].Size.y);
        }

        ShowDragGhost(selection.Value.DisplayName, e);
    }

    private void DragActionInsert(PointerEventData e)
    {
        if (!_actionInsertDragActive)
        {
            return;
        }

        MoveDragGhost(e);

        float pointerContentY = ScreenToContentY(e.position);
        _actionInsertPreviewIndex = ComputeActionInsertDropIndex(pointerContentY);
        ReflowActionBlocksForInsertDrag();

        _scrollView.ScrollToShow(pointerContentY, RowHeight);
    }

    private void EndActionInsertDrag(PointerEventData e)
    {
        bool wasActive = _actionInsertDragActive;
        string? fsmKey = _actionInsertFsmKey;
        string? stateName = _actionInsertStateName;
        string? actionTypeName = _actionInsertActionTypeName;
        int dropIndex = _actionInsertPreviewIndex;

        _actionInsertDragActive = false;
        _actionInsertFsmKey = null;
        _actionInsertStateName = null;
        _actionInsertActionTypeName = null;
        _actionInsertHeights.Clear();
        _dragGhost.ActiveSelf = false;

        if (!wasActive || fsmKey == null || stateName == null || actionTypeName == null)
        {
            return;
        }

        if (_editManager.AddAction(fsmKey, stateName, dropIndex, actionTypeName))
        {
            FlashActions(_ui.SectionBlockBlockedColor, "WAITING ON STATE EXIT", dropIndex - 1, dropIndex);
        }
        else
        {
            _showStatus("Action Added", _ui.SuccessColor);
        }

        _addActionSelectedTypeName = null;
        _addActionSelectedDisplayName = null;
        _addActionSearchField.Text = "";
        _addActionLastSearchText = "";
        _addActionPicker.Hide();

        RebuildContent(_cachedFsm, _cachedStateName);
    }

    // Same "compare against each candidate slot's own midpoint" approach as ComputeActionDropIndex above,
    // minus the "exclude the source" step - every current block participates, since there's no existing
    // block being dragged here, just a new one about to be inserted.
    private int ComputeActionInsertDropIndex(float pointerContentY)
    {
        float y = 0f;
        int index = 0;
        for (int i = 0; i < _actionInsertHeights.Count; i++)
        {
            float height = _actionInsertHeights[i];
            if (pointerContentY < y + height / 2f)
            {
                return index;
            }

            y += height + BlockGap;
            index++;
        }

        return index;
    }

    // Same "pack tightly, leave a gap at the preview index" reflow as ReflowActionBlocksForDrag above,
    // minus the "dragged block follows the pointer" step - nothing here is an existing block, so every
    // block just packs around the reserved gap; the shared _dragGhost label is what actually follows the
    // pointer (see DragActionInsert).
    private void ReflowActionBlocksForInsertDrag()
    {
        float y = 0f;
        for (int i = 0; i < _actionInsertHeights.Count; i++)
        {
            if (i == _actionInsertPreviewIndex)
            {
                y += RowHeight + BlockGap;
            }

            MoveActionGroup(i, y);
            y += _actionInsertHeights[i] + BlockGap;
        }
    }

    // ---------------- Shared editable-value helpers ----------------

    private static bool IsBoolLike(object? value) =>
        value is bool || (value is NamedVariable { VariableType: VariableType.Bool });

    private static bool ToBool(object? value) => value switch
    {
        bool b => b,
        FsmBool fsmBool => fsmBool.Value,
        _ => false,
    };

    // Numeric vs. string value color-coding - vector/rect/quaternion/color-typed variables fall
    // through to the numeric color, since they're ultimately just a comma-joined list of floats
    // (see FsmEditManager.FormatFloats). A right-click-disabled action's own fields override this to
    // ActionDisabledTextColor at the call site (AddTextFieldRow/AddReadOnlyRow's isDisabled param),
    // not here - this always reports the normal, enabled-looking color.
    private Color ValueColorFor(object? value)
    {
        object? unwrapped = value is NamedVariable nv ? nv.RawValue : value;
        return unwrapped is string ? _ui.StringValueColor : _ui.NumericValueColor;
    }

    // Delegates scalar formatting to FsmConsoleLogger's own formatter so both the console dump and
    // this panel describe FsmOwnerDefault/FsmEventTarget/NamedVariable fields identically.
    private static string FormatActionField(FsmStateAction action, object? fieldValue)
    {
        switch (fieldValue)
        {
            case FsmArray fsmArray:
                var arrayParts = new string[fsmArray.Length];
                for (int i = 0; i < fsmArray.Length; i++)
                {
                    arrayParts[i] = FsmConsoleLogger.FormatActionFieldValue(action, fsmArray.Values[i]);
                }
                return string.Join(", ", arrayParts);
            case Array array:
                var parts = new string[array.Length];
                for (int i = 0; i < array.Length; i++)
                {
                    parts[i] = FsmConsoleLogger.FormatActionFieldValue(action, array.GetValue(i));
                }
                return string.Join(", ", parts);
            default:
                return FsmConsoleLogger.FormatActionFieldValue(action, fieldValue);
        }
    }

    // ---------------- Row-building primitives ----------------

    private (float LabelWidth, float ValueX, float ValueWidth) ComputeColumns(float indent)
    {
        float available = Mathf.Max(0f, _scrollView.Size.x - indent - BlockRightGap);
        float labelWidth = available * 0.52f;
        float valueX = indent + labelWidth + UICommon.ScaleWidth(6);
        float valueWidth = Mathf.Max(0f, _scrollView.Size.x - BlockRightGap - valueX);
        return (labelWidth, valueX, valueWidth);
    }

    // Draws a small watch-toggle dot at the row's current indent and returns a bumped indent for the
    // caller to pass into the row helper it's about to invoke (AddBoolRow/AddTextFieldRow/AddReadOnlyRow),
    // rather than growing those helpers' own signatures - they're also called from places that never
    // need a dot (Events tab, section headers), so a shared signature change would ripple there for no
    // reason. isOn/onClicked are re-read from the tracker rather than captured once, so the dot always
    // reflects the tracker's current state even if the same variable/field gets tracked from elsewhere.
    // isDisabled, when given (only ever by an action field row - see AddActionFieldRow/
    // AddActionFieldArrayRows' IsActionDisabled), greys this dot out via CanvasToggleDot.Tint while that
    // action is right-click-disabled, re-read every frame so it stays in sync without a full rebuild.
    private float AddToggleDot(CanvasPanel content, RowCursor cursor, float indent, Func<bool> isOn, Action onClicked, Func<bool>? isDisabled = null)
    {
        CanvasToggleDot dot = content.Add(new CanvasToggleDot($"Row{cursor.Count++}", _ui));
        dot.LocalPosition = new Vector2(indent, cursor.Y + (RowHeight - DotWidth) / 2f);
        dot.Size = new Vector2(DotWidth, DotWidth);
        dot.On = isOn();
        if (isDisabled != null)
        {
            dot.Tint = isDisabled() ? _ui.ActionDisabledTextColor : _ui.AccentColor;
        }

        dot.Build();
        dot.OnClicked += onClicked;

        _valueRefreshers.Add(() => dot.On = isOn());
        if (isDisabled != null)
        {
            _valueRefreshers.Add(() => dot.Tint = isDisabled() ? _ui.ActionDisabledTextColor : _ui.AccentColor);
        }

        return indent + DotWidth + DotGap;
    }

    // colorProvider, when given, is re-read every frame via _valueRefreshers instead of just once at
    // build time - used by AddActionHeaderRow so a right-click-disabled action's header greys out
    // without needing a full RebuildContent (see BuildActionsRows).
    private void AddSectionHeaderRow(CanvasPanel content, RowCursor cursor, string title, float indent, Func<Color>? colorProvider = null)
    {
        CanvasText header = content.Add(new CanvasText($"Row{cursor.Count++}", _ui));
        header.Text = title;
        header.Font = _ui.HeaderFont;
        header.FontStyle = FontStyle.Bold;
        header.Color = colorProvider != null ? colorProvider() : _ui.TypeBadgeColor;
        header.Overflow = HorizontalWrapMode.Overflow;
        header.LocalPosition = new Vector2(indent, cursor.Y);
        header.Size = new Vector2(Mathf.Max(0f, _scrollView.Size.x - indent - BlockRightGap), HeaderRowHeight);
        header.Build();

        if (colorProvider != null)
        {
            _valueRefreshers.Add(() => header.Color = colorProvider());
        }

        cursor.Y += HeaderRowHeight;
    }

    // Same as AddSectionHeaderRow, except a Random-event-family action (SendRandomEvent and its
    // v2/v3/v3ActiveBool/v4 variants - reusing FsmActionSequencer's own generalized "Random" substring
    // check rather than hardcoding a list of type names) gets a narrower header plus a "Sequencer"
    // button that opens/reveals that action's block in the Sequencer tab. The button's Toggled state
    // (colored when on) reflects whether a block is currently open for this action - recomputed once
    // here and again every frame via _valueRefreshers, so it stays in sync with edits made in the
    // Sequencer tab (including closing the block there) without this row ever needing a rebuild
    // callback. randomActionRank is only meaningful (and only read) when the action is itself a
    // Random-event-family one - see BuildActionsRows.
    // A disabled action's header text turns dark red (and its Sequencer button label greys) along with
    // its block's background (see BuildActionsRows' block.Disabled wiring) - all driven off the same
    // live Enabled read so they can never fall out of sync, and all refreshed per-frame via
    // _valueRefreshers rather than needing a full RebuildContent on every right-click toggle.
    private void AddActionHeaderRow(CanvasPanel content, RowCursor cursor, string fsmKey, FsmStateInfo state, int actionIndex, int randomActionRank, FsmActionInfo action)
    {
        string stateName = state.Name;
        bool isRandom = action.ActionType.Name.Contains("Random");

        // Only a disabled action's own header/Sequencer-button text turns red/grey - an enabled action
        // keeps TypeBadgeColor's normal teal, exactly as every other section header does.
        Color HeaderColor() => action.Action.Enabled ? _ui.TypeBadgeColor : _ui.ActionNameColor;

        float gap = UICommon.ScaleWidth(4f);
        float available = Mathf.Max(0f, _scrollView.Size.x - RowIndent - BlockRightGap);

        // Every action's header row reserves a small "x" delete button on its own right edge (same
        // styling as BuildSequencerBlock's own close button) - a Random-event-family action additionally
        // reserves its Sequencer button just to the left of that, matching the layout this method already
        // had before delete existed.
        float headerWidth = isRandom
            ? Mathf.Max(0f, available - SequencerButtonWidth - gap - CloseButtonSize - gap)
            : Mathf.Max(0f, available - CloseButtonSize - gap);

        CanvasText header = content.Add(new CanvasText($"Row{cursor.Count++}", _ui));
        header.Text = action.ActionType.Name;
        header.Font = _ui.HeaderFont;
        header.FontStyle = FontStyle.Bold;
        header.Color = HeaderColor();
        header.Overflow = HorizontalWrapMode.Overflow;
        header.LocalPosition = new Vector2(RowIndent, cursor.Y);
        header.Size = new Vector2(headerWidth, HeaderRowHeight);
        header.Build();
        _valueRefreshers.Add(() => header.Color = HeaderColor());

        CanvasButton deleteButton = content.Add(new CanvasButton($"Row{cursor.Count++}", _ui));
        deleteButton.NormalTint = _ui.DestructiveColor;
        deleteButton.ToggledTint = _ui.DestructiveColor;
        deleteButton.Tint = _ui.DestructiveColor;
        deleteButton.Text.Text = "x";
        deleteButton.Text.Color = Color.white;
        deleteButton.LocalPosition = new Vector2(RowIndent + available - CloseButtonSize, cursor.Y);
        deleteButton.Size = new Vector2(CloseButtonSize, HeaderRowHeight);
        deleteButton.Build();
        string capturedDeleteTypeName = action.ActionType.Name;
        int capturedDeleteActionIndex = actionIndex;
        deleteButton.OnClicked += () =>
        {
            if (_editManager.RemoveAction(fsmKey, stateName, capturedDeleteActionIndex, capturedDeleteTypeName))
            {
                // Recorded, but the running sequence state keeps this action until it's next left - blink
                // the action that's still there rather than let the delete look like it did nothing.
                FlashActions(_ui.SectionBlockBlockedColor, "WAITING ON STATE EXIT", capturedDeleteActionIndex);
            }

            RebuildContent(_cachedFsm, _cachedStateName);
        };

        if (!isRandom)
        {
            cursor.Y += HeaderRowHeight;
            return;
        }

        CanvasButton sequencerButton = content.Add(new CanvasButton($"Row{cursor.Count++}", _ui));
        sequencerButton.Text.Text = "Sequencer";
        sequencerButton.LocalPosition = new Vector2(RowIndent + headerWidth + gap, cursor.Y);
        sequencerButton.Size = new Vector2(SequencerButtonWidth, HeaderRowHeight);
        if (!action.Action.Enabled)
        {
            // NormalTint/ToggledTint set before Toggled below, so CanvasButton.Toggled's own setter
            // (which swaps Tint between them on assignment) picks the disabled pair immediately rather
            // than briefly showing the normal blue ButtonNormal/ButtonActive on first build.
            sequencerButton.NormalTint = _ui.ActionDisabledSequencerOffColor;
            sequencerButton.ToggledTint = _ui.ActionDisabledSequencerOnColor;
            sequencerButton.Text.Color = _ui.ActionDisabledTextColor;
        }

        sequencerButton.Toggled = IsSequencerOpen(fsmKey, stateName, randomActionRank);
        sequencerButton.Build();

        sequencerButton.OnClicked += () => OpenSequencerBlock(fsmKey, stateName, randomActionRank);

        _valueRefreshers.Add(() =>
        {
            bool disabled = !action.Action.Enabled;
            bool open = IsSequencerOpen(fsmKey, stateName, randomActionRank);

            sequencerButton.Toggled = open;
            sequencerButton.NormalTint = disabled ? _ui.ActionDisabledSequencerOffColor : _ui.ButtonNormal;
            sequencerButton.ToggledTint = disabled ? _ui.ActionDisabledSequencerOnColor : _ui.ButtonActive;

            // Set directly rather than relying on the Toggled assignment above - CanvasButton.Toggled's
            // setter only swaps Tint when the toggled bool itself changes since last frame, so a
            // same-frame enable/disable toggle with no open/close change would otherwise leave the old
            // tint pair showing until the sequencer block's own open state next flips.
            sequencerButton.Tint = disabled ? (open ? _ui.ActionDisabledSequencerOnColor : _ui.ActionDisabledSequencerOffColor) : (open ? _ui.ButtonActive : _ui.ButtonNormal);
            sequencerButton.Text.Color = disabled ? _ui.ActionDisabledTextColor : _ui.TextColor;
        });

        cursor.Y += HeaderRowHeight;
    }

    // Adds (stateName, actionRank) to this fsmKey's open-block set (a no-op if already open), switches
    // to the Sequencer subtab, and scrolls to/selects the block - whether newly created or already
    // existing, so clicking Sequencer again on an action that already has a block just reveals it rather
    // than creating a duplicate.
    private void OpenSequencerBlock(string fsmKey, string stateName, int actionRank)
    {
        if (!_openSequencerBlocks.TryGetValue(fsmKey, out HashSet<(string, int)>? opened))
        {
            opened = new HashSet<(string, int)>();
            _openSequencerBlocks[fsmKey] = opened;
        }

        // HashSet.Add's own return value, not a separate Contains check - only a genuinely new block
        // (not just re-revealing one that was already open) counts as "inserting a sequencer."
        if (opened.Add((stateName, actionRank)))
        {
            _showStatus("Sequencer Added", _ui.SuccessColor);
        }

        SetActiveSubTab(SubTabKind.Sequencer);
        RebuildContent(_cachedFsm, _cachedStateName);
        _cachedSubTab = _activeSubTab;

        if (_sequencerBlockWidgets.TryGetValue((stateName, actionRank), out CanvasSectionBlock? block))
        {
            _scrollView.ScrollToShow(block.LocalPosition.y, block.Size.y);
            SelectBlock(block);
        }
    }

    private bool IsSequencerOpen(string fsmKey, string stateName, int actionRank)
    {
        if (_openSequencerBlocks.TryGetValue(fsmKey, out HashSet<(string, int)>? opened) && opened.Contains((stateName, actionRank)))
        {
            return true;
        }

        return _editManager.GetActiveEditSet(fsmKey)?.SequencerOverrides.Any(s => s.StateName == stateName && s.ActionIndex == actionRank) == true;
    }

    // Opens a new outline block, spanning the section's full width - a leading gap is inserted first
    // unless this is the very first block in the subtab (cursor.Y == 0), matching the old divider's own
    // "only between entries" placement. The block's own Size is a placeholder until EndBlock below
    // measures how much content actually got added inside it.
    private CanvasSectionBlock BeginBlock(CanvasPanel content, RowCursor cursor)
    {
        if (cursor.Y > 0f)
        {
            cursor.Y += BlockGap;
        }

        CanvasSectionBlock block = content.Add(new CanvasSectionBlock($"Block{cursor.Count++}", _ui));
        block.LocalPosition = new Vector2(0f, cursor.Y);
        block.Size = new Vector2(_scrollView.Size.x, 0f);
        block.Build();
        block.OnClicked += () => SelectBlock(block);

        cursor.Y += BlockPadding;
        return block;
    }

    // Closes a block opened by BeginBlock - sizes it to exactly wrap everything the caller added since
    // (block.LocalPosition.y is where cursor.Y stood right when the block was opened, before its own
    // top padding), then adds the bottom padding.
    private void EndBlock(CanvasSectionBlock block, RowCursor cursor)
    {
        cursor.Y += BlockPadding;
        block.Size = new Vector2(_scrollView.Size.x, cursor.Y - block.LocalPosition.y);
    }

    // Single-select across whichever blocks the currently-built subtab has - selecting a new block
    // deselects whatever was selected before it. Also invoked (not just from a block's own OnClicked)
    // by ScrollToAction, so clicking a transition in the graph overlay selects the action block it
    // scrolled to, exactly as if the user had clicked that block directly.
    private void SelectBlock(CanvasSectionBlock block)
    {
        if (_selectedBlock == block)
        {
            return;
        }

        if (_selectedBlock != null)
        {
            _selectedBlock.Selected = false;
        }

        block.Selected = true;
        _selectedBlock = block;
    }

    // Partial-width divider capping off one array (action-field array or FsmArray variable) - starts at
    // the same indent as the array's own label/element rows rather than the block's full width (unlike
    // AddSectionHeaderRow's divider-replacement, which spans from RowIndent), so it reads as scoped to
    // that one array rather than a section-wide separator. Called once after an array's rows are done,
    // both to set it apart from whatever field follows and, when a block has more than one array, from
    // the next array's own rows.
    private void AddArraySeparatorRow(CanvasPanel content, RowCursor cursor, float indent)
    {
        cursor.Y += ArraySeparatorGap;

        CanvasImage line = content.Add(new CanvasImage($"Row{cursor.Count++}", _ui));
        line.Tint = _ui.PanelBorder;
        line.LocalPosition = new Vector2(indent, cursor.Y);
        line.Size = new Vector2(Mathf.Max(0f, _scrollView.Size.x - indent - BlockRightGap), ArraySeparatorHeight);
        line.Build();

        cursor.Y += ArraySeparatorHeight + ArraySeparatorGap;
    }

    // An array's own name label, with its element count as an editable field in the value column (the
    // same input box every other editable row uses - see AddTextFieldRow) - the "Add new elements to
    // existing arrays" feature's entry point. Submitting a count grows or shrinks the array by the
    // difference; onSetLength is expected to call FsmEditManager's Add/RemoveVariableArrayElement(At) or
    // Add/RemoveActionFieldArrayElement(At) once per element of that difference and then RebuildContent -
    // changing the element count can't be reflected via a _valueRefreshers update alone the way an
    // in-place value edit can. Rebuilding from inside a submit handler is the same thing the Sequencer
    // block's loop-count field does (see SubmitLoopCount).
    private void AddArrayLengthRow(CanvasPanel content, RowCursor cursor, string label, Color labelColor, float indent, Func<int> readLength, Action<int> onSetLength, Func<bool>? isDisabled = null)
    {
        (float labelWidth, float valueX, float valueWidth) = ComputeColumns(indent);

        CanvasText labelText = content.Add(new CanvasText($"Row{cursor.Count++}", _ui));
        labelText.Text = label;
        labelText.Color = isDisabled != null && isDisabled() ? _ui.ActionDisabledTextColor : labelColor;
        labelText.Overflow = HorizontalWrapMode.Overflow;
        labelText.LocalPosition = new Vector2(indent, cursor.Y);
        labelText.Size = new Vector2(labelWidth, RowHeight);
        labelText.Build();

        bool startsDisabled = isDisabled != null && isDisabled();
        CanvasImage background = content.Add(new CanvasImage($"Row{cursor.Count++}", _ui) { Tint = startsDisabled ? _ui.ActionDisabledFieldBackgroundColor : _ui.ButtonNormal });
        background.LocalPosition = new Vector2(valueX, cursor.Y);
        background.Size = new Vector2(valueWidth, RowHeight);
        background.AddBorder(_ui.PanelBorder);
        background.Build();

        CanvasTextField lengthField = content.Add(new CanvasTextField($"Row{cursor.Count++}", _ui));
        lengthField.Text = readLength().ToString(CultureInfo.InvariantCulture);
        lengthField.Color = startsDisabled ? _ui.ActionDisabledTextColor : _ui.NumericValueColor;
        lengthField.Overflow = HorizontalWrapMode.Overflow;
        lengthField.LocalPosition = new Vector2(valueX + 3f, cursor.Y);
        lengthField.Size = new Vector2(Mathf.Max(0f, valueWidth - 6f), RowHeight);
        lengthField.Build();
        lengthField.OnSubmit += text =>
        {
            // Unparseable/negative input is redisplayed as the current count rather than clamped to 0 -
            // a typo shouldn't silently empty an array. Plain Text setter, not UpdateDefaultText, for the
            // reason given in AddTextFieldRow.
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int target) || target < 0)
            {
                lengthField.Text = readLength().ToString(CultureInfo.InvariantCulture);
                return;
            }

            // Every element is appended one at a time, each append reallocating the whole array, so a
            // mistyped extra digit would otherwise stall the game mid-frame growing an array nothing can
            // meaningfully use anyway.
            if (target > MaxEditableArrayLength)
            {
                target = MaxEditableArrayLength;
            }

            onSetLength(target);
        };

        _valueRefreshers.Add(() => lengthField.UpdateDefaultText(readLength().ToString(CultureInfo.InvariantCulture)));
        if (isDisabled != null)
        {
            _valueRefreshers.Add(() =>
            {
                bool disabled = isDisabled();
                labelText.Color = disabled ? _ui.ActionDisabledTextColor : labelColor;
                background.Tint = disabled ? _ui.ActionDisabledFieldBackgroundColor : _ui.ButtonNormal;
                lengthField.Color = disabled ? _ui.ActionDisabledTextColor : _ui.NumericValueColor;
            });
        }

        cursor.Y += RowHeight;
    }

    // isDisabled, when given, is re-read every frame via _valueRefreshers (see AddActionFieldRow/
    // AddActionFieldArrayRows' own IsActionDisabled) so a right-click toggle greys this label live
    // without a full RebuildContent - null for every non-action caller (Events tab, Variables tab's
    // array-variable label), which always keeps color as given.
    private void AddLabelOnlyRow(CanvasPanel content, RowCursor cursor, string label, Color color, float indent, Func<bool>? isDisabled = null)
    {
        CanvasText row = content.Add(new CanvasText($"Row{cursor.Count++}", _ui));
        row.Text = label;
        row.Color = isDisabled != null && isDisabled() ? _ui.ActionDisabledTextColor : color;
        row.Overflow = HorizontalWrapMode.Overflow;
        row.LocalPosition = new Vector2(indent, cursor.Y);
        row.Size = new Vector2(Mathf.Max(0f, _scrollView.Size.x - indent - BlockRightGap), RowHeight);
        row.Build();

        if (isDisabled != null)
        {
            _valueRefreshers.Add(() => row.Color = isDisabled() ? _ui.ActionDisabledTextColor : color);
        }

        cursor.Y += RowHeight;
    }

    // readValue is re-invoked every frame (see _valueRefreshers) rather than the row capturing a
    // one-time string, so an external mutation (Load, Reset, the FSM's own running code) is reflected
    // without the user needing to switch tabs/state to force a rebuild. isDisabled (only ever passed by
    // an action field row - see AddActionFieldRow/AddActionFieldArrayRows' IsActionDisabled) overrides
    // both colors to ActionDisabledTextColor while that action is right-click-disabled, also re-read
    // every frame so it stays in sync without a full rebuild.
    private void AddReadOnlyRow(CanvasPanel content, RowCursor cursor, string label, Func<string> readValue, Color valueColor, float indent, Color? labelColor = null, Func<bool>? isDisabled = null)
    {
        (float labelWidth, float valueX, float valueWidth) = ComputeColumns(indent);

        CanvasText labelText = content.Add(new CanvasText($"Row{cursor.Count++}", _ui));
        labelText.Text = label;
        labelText.Color = isDisabled != null && isDisabled() ? _ui.ActionDisabledTextColor : (labelColor ?? _ui.TextColor);
        labelText.Overflow = HorizontalWrapMode.Overflow;
        labelText.LocalPosition = new Vector2(indent, cursor.Y);
        labelText.Size = new Vector2(labelWidth, RowHeight);
        labelText.Build();

        CanvasText valueText = content.Add(new CanvasText($"Row{cursor.Count++}", _ui));
        valueText.Text = readValue();
        valueText.Color = isDisabled != null && isDisabled() ? _ui.ActionDisabledTextColor : valueColor;
        valueText.Overflow = HorizontalWrapMode.Overflow;
        valueText.LocalPosition = new Vector2(valueX, cursor.Y);
        valueText.Size = new Vector2(valueWidth, RowHeight);
        valueText.Build();

        _valueRefreshers.Add(() => valueText.Text = readValue());
        if (isDisabled != null)
        {
            _valueRefreshers.Add(() =>
            {
                bool disabled = isDisabled();
                labelText.Color = disabled ? _ui.ActionDisabledTextColor : (labelColor ?? _ui.TextColor);
                valueText.Color = disabled ? _ui.ActionDisabledTextColor : valueColor;
            });
        }

        cursor.Y += RowHeight;
    }

    // readCurrent is re-invoked every frame (see _valueRefreshers), same reasoning as AddReadOnlyRow.
    // isDisabled: see AddReadOnlyRow's own comment - also greys the toggle button's background/text.
    private void AddBoolRow(CanvasPanel content, RowCursor cursor, string label, Func<bool> readCurrent, float indent, Action<bool> onToggle, Color? labelColor = null, Func<bool>? isDisabled = null)
    {
        (float labelWidth, float valueX, float valueWidth) = ComputeColumns(indent);

        CanvasText labelText = content.Add(new CanvasText($"Row{cursor.Count++}", _ui));
        labelText.Text = label;
        labelText.Color = isDisabled != null && isDisabled() ? _ui.ActionDisabledTextColor : (labelColor ?? _ui.TextColor);
        labelText.Overflow = HorizontalWrapMode.Overflow;
        labelText.LocalPosition = new Vector2(indent, cursor.Y);
        labelText.Size = new Vector2(labelWidth, RowHeight);
        labelText.Build();

        CanvasButton toggle = content.Add(new CanvasButton($"Row{cursor.Count++}", _ui));
        toggle.Toggled = readCurrent();
        toggle.Text.Text = toggle.Toggled.ToString();
        toggle.LocalPosition = new Vector2(valueX, cursor.Y);
        toggle.Size = new Vector2(valueWidth, RowHeight);
        if (isDisabled != null && isDisabled())
        {
            toggle.NormalTint = _ui.ActionDisabledFieldBackgroundColor;
            toggle.ToggledTint = _ui.ActionDisabledFieldBackgroundColor;
            toggle.Tint = _ui.ActionDisabledFieldBackgroundColor;
            toggle.Text.Color = _ui.ActionDisabledTextColor;
        }

        toggle.Build();
        toggle.OnClicked += () =>
        {
            bool next = !toggle.Toggled;
            toggle.Toggled = next;
            toggle.Text.Text = next.ToString();
            onToggle(next);
        };

        _valueRefreshers.Add(() =>
        {
            bool current = readCurrent();
            toggle.Toggled = current;
            toggle.Text.Text = current.ToString();

            if (isDisabled != null)
            {
                bool disabled = isDisabled();
                labelText.Color = disabled ? _ui.ActionDisabledTextColor : (labelColor ?? _ui.TextColor);
                toggle.NormalTint = disabled ? _ui.ActionDisabledFieldBackgroundColor : _ui.ButtonNormal;
                toggle.ToggledTint = disabled ? _ui.ActionDisabledFieldBackgroundColor : _ui.ButtonActive;
                toggle.Tint = disabled ? _ui.ActionDisabledFieldBackgroundColor : (toggle.Toggled ? _ui.ButtonActive : _ui.ButtonNormal);
                toggle.Text.Color = disabled ? _ui.ActionDisabledTextColor : _ui.TextColor;
            }
        });

        cursor.Y += RowHeight;
    }

    // onSubmit returns the text to redisplay immediately afterward (the freshly re-read current value,
    // whether the edit succeeded or was rejected) - always re-reading rather than trusting the typed
    // input lets a silent rejection inside FsmEditManager (e.g. a type mismatch, which logs a warning
    // and returns without throwing) redisplay correctly too, not just a thrown parse exception.
    // readCurrent is the same re-read, invoked again every frame thereafter (see _valueRefreshers) via
    // UpdateDefaultText, which itself no-ops while the field is focused - so continuous refresh never
    // fights with the user actively typing into this exact field. isDisabled: see AddReadOnlyRow's own
    // comment - also greys the input box's background to look more deselected/inert.
    private void AddTextFieldRow(CanvasPanel content, RowCursor cursor, string label, Func<string> readCurrent, Color valueColor, float indent, Func<string, string> onSubmit, Color? labelColor = null, Func<bool>? isDisabled = null)
    {
        (float labelWidth, float valueX, float valueWidth) = ComputeColumns(indent);

        CanvasText labelText = content.Add(new CanvasText($"Row{cursor.Count++}", _ui));
        labelText.Text = label;
        labelText.Color = isDisabled != null && isDisabled() ? _ui.ActionDisabledTextColor : (labelColor ?? _ui.TextColor);
        labelText.Overflow = HorizontalWrapMode.Overflow;
        labelText.LocalPosition = new Vector2(indent, cursor.Y);
        labelText.Size = new Vector2(labelWidth, RowHeight);
        labelText.Build();

        // A visible input box - without it, an editable text field renders as plain colored text,
        // indistinguishable from a read-only row (CanvasButton's own background already gives bool
        // toggle rows this same affordance for free). Added as a sibling BEFORE valueField (not a
        // child of it - CanvasImage isn't a CanvasPanel and can't parent arbitrary children), so it
        // renders behind the text field it's paired with.
        bool startsDisabled = isDisabled != null && isDisabled();
        CanvasImage background = content.Add(new CanvasImage($"Row{cursor.Count++}", _ui) { Tint = startsDisabled ? _ui.ActionDisabledFieldBackgroundColor : _ui.ButtonNormal });
        background.LocalPosition = new Vector2(valueX, cursor.Y);
        background.Size = new Vector2(valueWidth, RowHeight);
        background.AddBorder(_ui.PanelBorder);
        background.Build();

        CanvasTextField valueField = content.Add(new CanvasTextField($"Row{cursor.Count++}", _ui));
        valueField.Text = readCurrent();
        valueField.Color = startsDisabled ? _ui.ActionDisabledTextColor : valueColor;
        valueField.Overflow = HorizontalWrapMode.Overflow;
        valueField.LocalPosition = new Vector2(valueX + 3f, cursor.Y);
        valueField.Size = new Vector2(Mathf.Max(0f, valueWidth - 6f), RowHeight);
        valueField.Build();
        valueField.OnSubmit += text =>
        {
            // Plain Text setter, not UpdateDefaultText - the field is still focused at this point
            // (InputField.onSubmit fires before onEndEdit), and UpdateDefaultText no-ops while focused.
            valueField.Text = onSubmit(text);
        };

        _valueRefreshers.Add(() => valueField.UpdateDefaultText(readCurrent()));
        if (isDisabled != null)
        {
            _valueRefreshers.Add(() =>
            {
                bool disabled = isDisabled();
                labelText.Color = disabled ? _ui.ActionDisabledTextColor : (labelColor ?? _ui.TextColor);
                background.Tint = disabled ? _ui.ActionDisabledFieldBackgroundColor : _ui.ButtonNormal;
                valueField.Color = disabled ? _ui.ActionDisabledTextColor : valueColor;
            });
        }

        cursor.Y += RowHeight;
    }
}
