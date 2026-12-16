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

    // Divider between an action's public parameters and its private runtime fields - see
    // AddPrivateFieldSeparatorRow. Deliberately heavier and more generously spaced than the array
    // divider above, since it separates two kinds of field rather than capping off one list.
    private const float PrivateFieldSeparatorHeightDesign = 3f;
    private const float PrivateFieldSeparatorGapDesign = 5f;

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

    // The floating tooltip shown while the pointer rests over an action or field name that carries
    // PlayMaker's own [Tooltip] text - see UpdateTooltip. Wrap width only; height grows to fit whatever
    // that action/field's own tooltip text needs (see ShowTooltip).
    private const float TooltipWidthDesign = 220f;
    private const float TooltipPaddingDesign = 6f;

    // How long the pointer has to rest on a tooltip target before it pops - see UpdateTooltip. Long
    // enough that sweeping the mouse across a column of labels on the way somewhere else doesn't flash a
    // tooltip per row.
    private const float TooltipHoverDelay = 0.5f;

    // The pinned, non-scrolling "Add New Action" box under the Actions tab - a sibling of _scrollView/
    // _scrollbar rather than content inside them, so it never scrolls out of view (see Layout). The
    // Events tab's own "add global event" box occupies the same slot and reuses these same metrics, so
    // switching between the two tabs never shifts the list below them.
    private const float AddActionBoxHeightDesign = 24f;
    private const float AddActionArrowWidthDesign = 20f;
    private const float AddActionAppendWidthDesign = 24f;

    // The right end of a variable-capable field's value line: the "(VariableName)" tag naming whichever
    // FSM variable the field reads, and the dropdown arrow that opens the reference picker (see
    // AddVariableReferenceOverlay). Both sit inside the value box itself, flush with its right edge, in
    // space only the value's own text gives up - so the two never overlap and the tag reads as part of the
    // same box as the value it labels.
    private const float VariableNameWidthDesign = 84f;
    private const float VariableArrowWidthDesign = 16f;

    // Left/right margin between an editable value's box and whatever it holds - the value text itself
    // (see AddTextFieldRow) and, at the other end, the variable-reference tag and arrow.
    private const float ValueBoxInset = 3f;

    // How far past its own field name a value that didn't fit its column is indented once dropped onto
    // its own lines below that name (see StackedValueColumn) - enough to read as belonging to the name
    // above it rather than as another field row, without giving up much of the width the drop was for.
    private const float StackedValueIndentDesign = 10f;

    // The selected state's color swatch, at the right end of the header line, and the palette of the eight
    // colors PlayMaker indexes with FsmState.ColorIndex that clicking it drops open underneath - see
    // ToggleStateColorPopup. A palette rather than a click-to-cycle swatch: eight is too many to step
    // through one click at a time, and a color is picked by eye, so the choices have to be visible.
    private const float ColorSwatchWidthDesign = 20f;
    private const float ColorSwatchGapDesign = 3f;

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
    private static float PrivateFieldSeparatorHeight => UICommon.ScaleHeight(PrivateFieldSeparatorHeightDesign);
    private static float PrivateFieldSeparatorGap => UICommon.ScaleHeight(PrivateFieldSeparatorGapDesign);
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
    private static float TooltipWidth => UICommon.ScaleWidth(TooltipWidthDesign);
    private static float TooltipPadding => UICommon.ScaleWidth(TooltipPaddingDesign);
    private static float AddActionBoxHeight => UICommon.ScaleHeight(AddActionBoxHeightDesign);
    private static float AddActionArrowWidth => UICommon.ScaleWidth(AddActionArrowWidthDesign);
    private static float AddActionAppendWidth => UICommon.ScaleWidth(AddActionAppendWidthDesign);
    private static float ColorSwatchWidth => UICommon.ScaleWidth(ColorSwatchWidthDesign);
    private static float ColorSwatchGap => UICommon.ScaleWidth(ColorSwatchGapDesign);
    private static float ColorPopupWidth => FsmEditManager.StateColorCount * ColorSwatchWidth + (FsmEditManager.StateColorCount + 1) * ColorSwatchGap;
    private static float ColorPopupHeight => ColorSwatchWidth + ColorSwatchGap * 2f;
    private static float VariableNameWidth => UICommon.ScaleWidth(VariableNameWidthDesign);
    private static float VariableArrowWidth => UICommon.ScaleWidth(VariableArrowWidthDesign);

    // The strip at the right end of a value box a dropdown arrow occupies, margins included - the smallest
    // amount any decorated row gives up (see VariableOverlayReserve, which adds the name tag on top of it).
    private static float ArrowStripWidth => ValueBoxInset + VariableArrowWidth + DotGap;
    private static float StackedValueIndent => UICommon.ScaleWidth(StackedValueIndentDesign);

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

    // The View menu's own state - which of the four sub-tabs below are offered at all, whether an
    // action's internal fields are listed, and whether hovering a name pops its tooltip. Polled by
    // revision (see ApplyViewOptions) rather than subscribed to.
    private readonly FsmViewOptions _viewOptions;
    private int _viewOptionsRevision;

    // Takes the color as well as the text: most messages here are confirmations, but a structural edit
    // that couldn't be applied yet needs to read as a warning rather than another green "done".
    private readonly Action<string, Color> _showStatus;
    private readonly CanvasText _header;
    private readonly CanvasToggleDot _stateHeaderDot;

    // The graph's own palette, so the header swatch and its popup offer exactly the colors a recoloured
    // node will actually be drawn in - the loader is free to retune every entry, and a fixed set of
    // reference colors here would then be picking from a palette nothing renders with.
    private readonly IFsmGraphColorConfig _colors;
    private readonly CanvasButton _stateColorSwatch;
    private readonly CanvasPanel _stateColorPopup;
    private readonly CanvasImage _stateColorPopupBackground;
    private readonly CanvasButton[] _stateColorChoices;

    // The last FsmEditManager.EditGeneration the swatch was tinted at. The selected state's color can
    // change without this panel rebuilding - Undo/Redo and Reset both do it - so the swatch is re-read
    // whenever that generation moves, on top of the rebuild-time read that covers a selection change.
    private int _stateColorGeneration = -1;
    private readonly CanvasButton _actionsTab;
    private readonly CanvasButton _eventsTab;
    private readonly CanvasButton _variablesTab;
    private readonly CanvasButton _sequencerTab;
    private readonly CanvasButton[] _subTabs;
    private readonly CanvasScrollView _scrollView;
    private readonly CanvasScrollbar _scrollbar;

    private SubTabKind _activeSubTab = SubTabKind.Actions;
    private FsmInfo? _cachedFsm;
    private string? _cachedStateName;
    private SubTabKind? _cachedSubTab;

    // This panel's own copy of the active tab's selected-state group (see FsmTabState.SelectedStateNames),
    // _cachedStateName - the group's primary - included. A copy rather than the tab's own set held by
    // reference, because it is also the change detection: the group can gain or lose members with the
    // primary and everything else Refresh compares left untouched (modifier-clicking a second node, a
    // marquee), and that has to rebuild the header and re-aim the color swatch.
    private readonly List<string> _selectedStateNames = new();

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

    // Resolves which of an FSM's states (if any) sits under a point on screen, so an Events-tab row can be
    // dropped onto a state in the graph - see EndEventRowDrag. Supplied by whoever owns both this panel
    // and the graph overlay (each loader's own setup), since the graph isn't part of this uGUI tree and
    // this panel has no reference to it; left null, the drag gesture is simply inert.
    public Func<string, Vector2, string?>? ResolveGraphStateAtScreenPoint;

    // The event whose Events-tab row is currently being dragged, if any - see BeginEventRowDrag.
    private string? _eventRowDragName;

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

    // Raised from inside a live-value refresher to ask for a full rebuild once the current refresh pass
    // is over - a refresher can't call RebuildContent itself, since that clears the very list
    // RefreshLiveValues is iterating. Only stacked values use this (see TrackStackedValueHeight): a value
    // laid out on its own lines is the one thing here whose *height* depends on its text, so it's the one
    // thing a plain text refresh can't keep correct on its own.
    private bool _rebuildRequested;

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

    // ---- action pulse ----
    // Action indices to pulse, the color to pulse them toward, and the unscaled time it stops at. Two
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
    // Three pulses, at the same period the graph's own search animations use (see
    // FsmGraphOverlay.SearchPulsePeriodSeconds) - the action this points at is very often the answer to
    // a search whose matched states are pulsing at that rate on the graph beside this panel.
    private const float ActionFlashPeriod = FsmGraphOverlay.SearchPulsePeriodSeconds;
    private const float ActionFlashDuration = ActionFlashPeriod * 3f;

    // ---- "Add New Action" box (pinned, non-scrolling) ----
    private readonly CanvasPanel _addActionBox;
    private readonly CanvasImage _addActionSearchBackground;
    private readonly CanvasTextField _addActionSearchField;
    private readonly CanvasButton _addActionArrowButton;
    private readonly CanvasButton _addActionAppendButton;
    private readonly FsmFlatListPicker _addActionPicker;

    // Set only by an explicit picker-row click - typing freely (without picking a row) still resolves to
    // an addable type at commit time if the typed text exactly matches exactly one available action's
    // DisplayName (see ResolveAddActionSelection), but doesn't populate these until/unless the user picks
    // a row, so a half-typed ambiguous prefix never silently "sticks" to whatever it last matched.
    private string? _addActionSelectedTypeName;
    private string? _addActionSelectedDisplayName;

    // ---- Action field row picker: the variable-reference list (see OpenVariablePicker), the event list an
    // event-typed field offers (see OpenEventPicker), and the loaded-GameObject list an object-typed one
    // offers (see OpenGameObjectPicker). One popup serves all three - only one row can have one open at a
    // time either way. ----
    private readonly FsmFlatListPicker _rowPicker;
    private string _addActionLastSearchText = "";

    // Whichever row arrow the shared picker is currently dropped under, so it can be re-placed after its
    // own row list changes size (see PositionRowPicker) - the popup knows its anchor but doesn't hand it
    // back, and only the object list ever changes while it's open.
    private CanvasNode? _rowPickerAnchor;

    // Every loaded GameObject, for the object picker's list - scanned across frames rather than in one go,
    // and rescanned each time an object field's arrow is clicked so the list matches the room the player is
    // actually standing in. Pumped from RefreshLiveValues (which runs every frame this panel is up), and
    // polled by Revision there so a picker already open picks the finished list up.
    private readonly FsmGameObjectCatalog _gameObjectCatalog;
    private int _gameObjectCatalogRevision;

    // Whether the shared picker is currently showing the object list - the only one of the three whose
    // entries can arrive after it opened, so the only one worth rebuilding mid-open.
    private bool _rowPickerShowsGameObjects;

    // The catalogued objects plus the picker's own leading rows, held across the many rebuilds one open
    // produces (a rebuild per keystroke, as the value box filters the list, plus one per page click) rather
    // than composed inside the entry-source callback. The list runs to thousands of entries in a loaded room,
    // and copying all of them per keystroke was the one part of this that allocated in any quantity. Keyed by
    // the scan it came from, by which step of the pick it belongs to (the scene list, one scene's objects, or
    // a search across every scene), and by whether it needs the "Self" row - so it survives no longer than the
    // catalogue behind it.
    private List<(string DisplayName, string Value)>? _gameObjectPickerEntries;
    private int _gameObjectPickerEntriesRevision = -1;
    private int _gameObjectPickerEntriesViewOptionsRevision = -1;
    private bool _gameObjectPickerEntriesOwnerDefault;
    private string? _gameObjectPickerEntriesScene;
    private bool _gameObjectPickerEntriesSearching;

    // ---- "Add Event" box (pinned, non-scrolling - shares the Add Action box's slot) ----
    // Declares an event and nothing else - no transition, global or otherwise. Which state should answer
    // the new event is a separate choice, made by dragging its row onto that state in the graph (see
    // EndEventRowDrag), so this box stays down to the one thing it alone can do: naming the event. That
    // split is also what makes an event usable purely as something an action fires (see the event picker
    // on every event-typed action field), which a box that always installed a global transition couldn't
    // express.
    private readonly CanvasPanel _addEventBox;
    private readonly CanvasImage _addEventNameBackground;
    private readonly CanvasTextField _addEventNameField;
    private readonly CanvasButton _addEventAddButton;

    // ---- "Add Variable" box (pinned, non-scrolling - shares the Add Action box's slot) ----
    // A name field, a button naming the type the new variable will have (which opens a picker over every
    // type FsmEditManager can declare), and the same green "+" the other two boxes use. This is the only way
    // to declare the first variable of a given type: each type block's own "+" (see
    // AddVariableTypeHeaderRow) can only exist once that block does, and a block is only drawn for a type
    // the FSM already has at least one variable of.
    private readonly CanvasPanel _addVariableBox;
    private readonly CanvasImage _addVariableNameBackground;
    private readonly CanvasTextField _addVariableNameField;
    private readonly CanvasButton _addVariableTypeButton;
    private readonly CanvasButton _addVariableAddButton;
    private readonly FsmFlatListPicker _addVariableTypePicker;

    // Whichever type the picker last settled on - the first entry FsmEditManager offers to start with,
    // rather than nothing, so the box is usable without opening the picker at all.
    private string _addVariableTypeName = "Float";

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

    // ---- Field/action name tooltips ----
    // Every action-header and field-name label whose action type or field carries PlayMaker's own
    // [Tooltip] text (FsmActionInfo.Tooltip/FsmActionFieldInfo.Tooltip - see FsmDataCollector.GetTooltip),
    // paired with that text. Rebuilt every RebuildContent pass alongside the labels themselves; checked
    // once per frame in UpdateTooltip against the live mouse position rather than via PointerEnter/Exit
    // event triggers, since every name label here is a CanvasText (Interactable = false, same as any other
    // read-only text in this panel) - IsMouseOver is pure geometry and needs no raycast target.
    private readonly List<(CanvasNode Node, string Text)> _tooltipTargets = new();

    // Which target the pointer is currently resting on, and when that started - reset whenever the
    // hovered node changes so moving from one label straight to another restarts the delay rather than
    // carrying over however long was already spent on the first one.
    private CanvasNode? _hoveredTooltipNode;
    private float _tooltipHoverStartTime;
    private readonly CanvasPanel _tooltipPopup;
    private readonly CanvasImage _tooltipBackground;
    private readonly CanvasText _tooltipText;

    public FsmActiveStatePanel(UICommon ui, FsmEditManager editManager, FsmVariableTracker tracker, IFsmLog logger, FsmViewOptions viewOptions, IFsmGraphColorConfig colors, Action<string, Color> showStatus) : base("ActiveStatePanel")
    {
        _ui = ui;
        _editManager = editManager;
        _tracker = tracker;
        _logger = logger;
        _viewOptions = viewOptions;
        _colors = colors;
        // Deliberately one behind, so ApplyViewOptions runs once on the first frame instead of being
        // skipped as "nothing changed yet": the flags can arrive already switched off from a previous
        // session (see IFsmViewOptionsConfig), and the sub-tab this panel starts on is a fixed default
        // that a restored set of dock flags may well have turned off.
        _viewOptionsRevision = viewOptions.Revision - 1;
        _showStatus = showStatus;
        _gameObjectCatalog = new FsmGameObjectCatalog(logger);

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

            string fsmKey = _cachedFsm.FsmKey;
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

            string fsmKey = _cachedFsm.FsmKey;
            _stateHeaderDot.On = _tracker.IsStateTracked(fsmKey, _cachedFsm.Fsm.ActiveStateName);
        });

        // Shows - and edits - the color the SELECTED state's node is drawn in, so it sits at the other end
        // of the same header line the selected state's name is on, rather than beside the dot above (which
        // watches the FSM's live active state instead). Both tints are pinned to the state's own color:
        // this button stands for a value rather than a mode, so it must never flip to the shared toggled
        // blue and read as a different color from the node it is describing.
        _stateColorSwatch = Add(new CanvasButton("StateColorSwatch", ui));
        _stateColorSwatch.ActiveSelf = false;
        _stateColorSwatch.OnClicked += ToggleStateColorPopup;

        _stateColorPopup = Add(new CanvasPanel("StateColorPopup") { ActiveSelf = false });
        _stateColorPopupBackground = _stateColorPopup.Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.DropdownBackground });
        _stateColorPopupBackground.AddBorder(ui.PanelBorder);

        _stateColorChoices = new CanvasButton[FsmEditManager.StateColorCount];
        for (int i = 0; i < _stateColorChoices.Length; i++)
        {
            int colorIndex = i;
            CanvasButton choice = _stateColorPopup.Add(new CanvasButton($"Color{i}", ui));
            TintSwatch(choice, colorIndex);
            choice.OnClicked += () => ApplyStateColor(colorIndex);
            _stateColorChoices[i] = choice;
        }

        LayoutStateColorPopup();

        // Nothing else closes the palette: it is the only popup in this panel that isn't a
        // FsmFlatListPicker (which brings its own outside-click handling), and a color picked by eye is
        // often abandoned rather than chosen.
        OnUpdate += CloseStateColorPopupOnOutsideClick;

        // Cheap enough to run every frame - one int compare on all but the frames an edit actually lands.
        _headerRefreshers.Add(() =>
        {
            if (_stateColorGeneration != _editManager.EditGeneration)
            {
                RefreshStateColorSwatch();
            }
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

        // Indexed by SubTabKind so the strip's layout/toggle passes and the "which docks are switched
        // on" lookup can all run off one loop instead of four hand-repeated lines each.
        _subTabs = new[] { _actionsTab, _eventsTab, _variablesTab, _sequencerTab };

        _scrollView = Add(new CanvasScrollView("ScrollView"));
        _scrollView.SetContent(new CanvasPanel("Content"));

        _scrollbar = Add(new CanvasScrollbar("Scrollbar", ui) { ScrollView = _scrollView });

        _addActionBox = Add(new CanvasPanel("AddActionBox"));
        CanvasImage addActionBackground = _addActionBox.Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.PanelBackground });
        addActionBackground.AddBorder(ui.PanelBorder);

        // Same visible input box every editable value row gets (see AddTextFieldRow) - without one, a
        // field that can be typed into renders as bare text on the box's own background and reads as a
        // label. Added as a sibling before the field so it renders behind it; positioned/sized alongside
        // it in OnUpdateSize.
        _addActionSearchBackground = _addActionBox.Add(new CanvasImage("SearchBackground", ui) { Tint = ui.ButtonNormal });
        _addActionSearchBackground.AddBorder(ui.PanelBorder);

        _addActionSearchField = _addActionBox.Add(new CanvasTextField("Search", ui));

        _addActionPicker = Add(new FsmFlatListPicker(ui, "ActionTypePicker", _addActionBox, () => _editManager.GetAvailableActionTypes(), selection =>
        {
            _addActionSelectedTypeName = selection.Value;
            _addActionSelectedDisplayName = selection.DisplayName;
            _addActionSearchField.Text = selection.DisplayName;
            _addActionLastSearchText = selection.DisplayName;
        }));

        // One shared popup for every action field row's own dropdown arrow rather than one per row - only
        // one can be open at a time, and a field row is torn down and rebuilt constantly (see
        // RebuildContent), which a per-row popup would have to be rebuilt along with. Anchored and wired to
        // whichever row opens it at that moment - see OpenVariablePicker/OpenEventPicker. Added after the
        // Add-box picker so it renders on top of it in the one case both could overlap.
        _rowPicker = Add(new FsmFlatListPicker(ui, "RowPicker", this, () => new List<(string, string)>(), _ => { }));

        // This popup is right-aligned against its own width (see RepositionRowPicker), so a width change
        // under an open picker - the panel being resized while it's up - moves where its left edge should
        // start. Nothing else re-places it in that case: it's placed per open, not per frame.
        _rowPicker.OnWidthChanged += RepositionRowPicker;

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

                // Re-anchored here (not just in Layout) since ShowAll's own RebuildRows just resized the
                // popup to whatever the unfiltered list needs, and PositionRelativeTo's flip decision
                // depends on that current Size.
                _addActionPicker.PositionRelativeTo(0f, _addActionBox.LocalPosition.y, _addActionBox.Size.y, 2f);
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

        _addEventBox = Add(new CanvasPanel("AddEventBox"));
        CanvasImage addEventBackground = _addEventBox.Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.PanelBackground });
        addEventBackground.AddBorder(ui.PanelBorder);

        // Same input box as the Add Action box's search field above, for the same reason.
        _addEventNameBackground = _addEventBox.Add(new CanvasImage("EventNameBackground", ui) { Tint = ui.ButtonNormal });
        _addEventNameBackground.AddBorder(ui.PanelBorder);

        _addEventNameField = _addEventBox.Add(new CanvasTextField("EventName", ui));
        _addEventNameField.OnSubmit += _ => CommitAddEvent();

        // Same green "+" as the Add Action box's own append button, for the same reason - see its
        // construction above.
        _addEventAddButton = _addEventBox.Add(new CanvasButton("Add", ui));
        _addEventAddButton.NormalTint = ui.ConstructiveColor;
        _addEventAddButton.ToggledTint = ui.ConstructiveColor;
        _addEventAddButton.Tint = ui.ConstructiveColor;
        _addEventAddButton.Text.Text = "+";
        _addEventAddButton.Text.Color = Color.white;
        _addEventAddButton.OnClicked += CommitAddEvent;

        _addVariableBox = Add(new CanvasPanel("AddVariableBox"));
        CanvasImage addVariableBackground = _addVariableBox.Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.PanelBackground });
        addVariableBackground.AddBorder(ui.PanelBorder);

        // Same input box as the other two add boxes, for the same reason.
        _addVariableNameBackground = _addVariableBox.Add(new CanvasImage("VariableNameBackground", ui) { Tint = ui.ButtonNormal });
        _addVariableNameBackground.AddBorder(ui.PanelBorder);

        _addVariableNameField = _addVariableBox.Add(new CanvasTextField("VariableName", ui));
        _addVariableNameField.OnSubmit += _ => CommitAddVariable();

        _addVariableTypeButton = _addVariableBox.Add(new CanvasButton("VariableType", ui));
        _addVariableTypeButton.Text.Text = _addVariableTypeName;
        _addVariableTypeButton.Text.Overflow = HorizontalWrapMode.Overflow;

        _addVariableTypePicker = Add(new FsmFlatListPicker(ui, "VariableTypePicker", _addVariableTypeButton,
            () => _editManager.GetAddableVariableTypes(), selection =>
            {
                _addVariableTypeName = selection.Value;
                _addVariableTypeButton.Text.Text = selection.DisplayName;
            }));

        _addVariableTypeButton.OnClicked += () =>
        {
            if (_addVariableTypePicker.IsOpen)
            {
                _addVariableTypePicker.Hide();
            }
            else
            {
                _addVariableTypePicker.ShowAll();

                // Re-anchored here for the same reason as the Add Action arrow's own reposition call -
                // the type button sits inside _addVariableBox, itself a direct child of this panel like the
                // picker, so summing the two local positions gives the picker's own parent-local frame.
                _addVariableTypePicker.PositionRelativeTo(
                    Mathf.Max(0f, _addVariableBox.LocalPosition.x + _addVariableTypeButton.LocalPosition.x + _addVariableTypeButton.Size.x - _addVariableTypePicker.Size.x),
                    _addVariableBox.LocalPosition.y + _addVariableTypeButton.LocalPosition.y,
                    _addVariableTypeButton.Size.y, 2f);
            }
        };

        // Same green "+" as the other two add boxes, for the same reason - see the Add Action box's own
        // append button.
        _addVariableAddButton = _addVariableBox.Add(new CanvasButton("Add", ui));
        _addVariableAddButton.NormalTint = ui.ConstructiveColor;
        _addVariableAddButton.ToggledTint = ui.ConstructiveColor;
        _addVariableAddButton.Tint = ui.ConstructiveColor;
        _addVariableAddButton.Text.Text = "+";
        _addVariableAddButton.Text.Color = Color.white;
        _addVariableAddButton.OnClicked += CommitAddVariable;

        // A picker drops down over the list behind it, so without this the same wheel tick scrolls both.
        // While the pointer is inside the dropdown it's the only thing that scrolls; the moment it closes
        // (or the pointer leaves it) the list takes the wheel back. Assigned here rather than beside the
        // scroll view's own construction so every picker it names already exists.
        _scrollView.ScrollSuppressed = () =>
            _addActionPicker.OwnsPointer || _rowPicker.OwnsPointer || _addVariableTypePicker.OwnsPointer;

        // Added last so its whole subtree renders/hit-tests on top of the scroll view and scrollbar -
        // matching the "later-added sibling renders in front" convention used throughout this codebase.
        _dragGhost = Add(new CanvasPanel("DragGhost"));
        _dragGhost.ActiveSelf = false;
        CanvasImage dragGhostBackground = _dragGhost.Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.ButtonActive });
        dragGhostBackground.AddBorder(ui.AccentColor);
        _dragGhostText = _dragGhost.Add(new CanvasText("Label", ui));
        _dragGhostText.Alignment = TextAnchor.MiddleLeft;
        _dragGhostText.Overflow = HorizontalWrapMode.Overflow;

        // Added last of all (after the drag ghost) so it renders on top of everything else this panel
        // ever draws, including a drag in progress - see UpdateTooltip/ShowTooltip.
        _tooltipPopup = Add(new CanvasPanel("Tooltip"));
        _tooltipPopup.ActiveSelf = false;
        // Solid black rather than ui.PanelBackground - a tooltip has to read against whatever's behind
        // it (graph, action rows, any value color), not just this panel's own background, so it gets its
        // own fixed high-contrast look instead of the shared panel palette.
        _tooltipBackground = _tooltipPopup.Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = Color.black });
        _tooltipBackground.AddBorder(ui.PanelBorder);
        _tooltipText = _tooltipPopup.Add(new CanvasText("Label", ui));
        _tooltipText.Alignment = TextAnchor.UpperLeft;
        _tooltipText.Overflow = HorizontalWrapMode.Wrap;
        _tooltipText.Color = Color.white;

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

        // The swatch takes the right end of the header line, so the state name gives up its width as well
        // as the dot's - a long state name is already elided by the label itself, and letting it run under
        // the swatch would put text behind a solid block of color.
        _stateColorSwatch.LocalPosition = new Vector2(Mathf.Max(0f, Size.x - ColorSwatchWidth), (HeaderHeight - ColorSwatchWidth) / 2f);
        _stateColorSwatch.Size = new Vector2(ColorSwatchWidth, ColorSwatchWidth);

        _header.LocalPosition = new Vector2(DotWidth + DotGap, 0f);
        _header.Size = new Vector2(Mathf.Max(0f, Size.x - DotWidth - DotGap - ColorSwatchWidth - ColorSwatchGap), HeaderHeight);

        LayoutStateColorPopup();

        // The strip only lays out the sub-tabs the View menu's Docks submenu currently leaves switched
        // on, splitting the panel's full width between however many that is rather than keeping four
        // fixed columns with gaps where the hidden ones were. The last one laid out takes whatever width
        // is left over instead of its own share, so rounding never leaves a sliver of bare panel at the
        // right edge - which is what the old hardcoded `Size.x - tabWidth * 3f` was doing for Sequencer.
        float tabY = HeaderHeight + 2f;
        int visibleTabs = Mathf.Max(1, _viewOptions.VisibleDockCount);
        float tabWidth = Size.x / visibleTabs;
        float tabX = 0f;
        int laidOut = 0;

        for (int i = 0; i < _subTabs.Length; i++)
        {
            CanvasButton tab = _subTabs[i];
            bool visible = IsDockVisible((SubTabKind)i);
            tab.ActiveSelf = visible;
            if (!visible)
            {
                continue;
            }

            laidOut++;
            float width = laidOut == visibleTabs ? Mathf.Max(0f, Size.x - tabX) : tabWidth;
            tab.LocalPosition = new Vector2(tabX, tabY);
            tab.Size = new Vector2(width, SubTabButtonHeight);
            tabX += width;
        }

        // The Actions, Events and Variables tabs each get an Add box (only the Sequencer tab reserves no room
        // for one and leaves the scroll view the full remaining height). All three sit in the same place,
        // directly beneath the sub-tab strip and above the list rather than below it, so a box reads as part
        // of its tab's own chrome and stays put whichever end of a long list is scrolled to.
        bool showAddActionBox = _activeSubTab == SubTabKind.Actions;
        bool showAddEventBox = _activeSubTab == SubTabKind.Events;
        bool showAddVariableBox = _activeSubTab == SubTabKind.Variables;
        float addActionY = tabY + SubTabButtonHeight + 4f;
        float scrollY = addActionY + (showAddActionBox || showAddEventBox || showAddVariableBox ? AddActionBoxHeight + 4f : 0f);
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

            _addActionSearchBackground.LocalPosition = Vector2.zero;
            _addActionSearchBackground.Size = new Vector2(searchWidth, AddActionBoxHeight);

            // Inset inside its box by the same margin an editable value row's text gets (see
            // AddTextFieldRow), so the caret and the first glyph don't sit on the border.
            _addActionSearchField.LocalPosition = new Vector2(ValueBoxInset, 0f);
            _addActionSearchField.Size = new Vector2(Mathf.Max(0f, searchWidth - ValueBoxInset * 2f), AddActionBoxHeight);

            _addActionArrowButton.LocalPosition = new Vector2(arrowX, 0f);
            _addActionArrowButton.Size = new Vector2(AddActionArrowWidth, AddActionBoxHeight);

            _addActionAppendButton.LocalPosition = new Vector2(appendX, 0f);
            _addActionAppendButton.Size = new Vector2(AddActionAppendWidth, AddActionBoxHeight);

            _addActionPicker.PositionRelativeTo(0f, addActionY, AddActionBoxHeight, 2f);
        }
        else
        {
            _addActionPicker.Hide();
        }

        _addEventBox.ActiveSelf = showAddEventBox;
        if (showAddEventBox)
        {
            _addEventBox.LocalPosition = new Vector2(0f, addActionY);
            _addEventBox.Size = new Vector2(Size.x, AddActionBoxHeight);

            float addX = Size.x - AddActionAppendWidth;

            float eventNameWidth = Mathf.Max(0f, addX - 2f);
            _addEventNameBackground.LocalPosition = Vector2.zero;
            _addEventNameBackground.Size = new Vector2(eventNameWidth, AddActionBoxHeight);

            _addEventNameField.LocalPosition = new Vector2(ValueBoxInset, 0f);
            _addEventNameField.Size = new Vector2(Mathf.Max(0f, eventNameWidth - ValueBoxInset * 2f), AddActionBoxHeight);

            _addEventAddButton.LocalPosition = new Vector2(addX, 0f);
            _addEventAddButton.Size = new Vector2(AddActionAppendWidth, AddActionBoxHeight);
        }

        _addVariableBox.ActiveSelf = showAddVariableBox;
        if (showAddVariableBox)
        {
            _addVariableBox.LocalPosition = new Vector2(0f, addActionY);
            _addVariableBox.Size = new Vector2(Size.x, AddActionBoxHeight);

            float addX = Size.x - AddActionAppendWidth;
            float typeX = Mathf.Max(0f, addX - VariableNameWidth - 2f);

            float variableNameFieldWidth = Mathf.Max(0f, typeX - 2f);
            _addVariableNameBackground.LocalPosition = Vector2.zero;
            _addVariableNameBackground.Size = new Vector2(variableNameFieldWidth, AddActionBoxHeight);

            _addVariableNameField.LocalPosition = new Vector2(ValueBoxInset, 0f);
            _addVariableNameField.Size = new Vector2(Mathf.Max(0f, variableNameFieldWidth - ValueBoxInset * 2f), AddActionBoxHeight);

            _addVariableTypeButton.LocalPosition = new Vector2(typeX, 0f);
            _addVariableTypeButton.Size = new Vector2(VariableNameWidth, AddActionBoxHeight);

            _addVariableAddButton.LocalPosition = new Vector2(addX, 0f);
            _addVariableAddButton.Size = new Vector2(AddActionAppendWidth, AddActionBoxHeight);

            // Right-aligned with the type button that opens it, same reasoning as the field rows' own
            // reference picker (see OpenVariablePicker) - the button sits near the panel's right edge, so a
            // popup growing rightward from there would hang off the panel.
            _addVariableTypePicker.PositionRelativeTo(
                Mathf.Max(0f, typeX + VariableNameWidth - _addVariableTypePicker.Size.x),
                addActionY, AddActionBoxHeight, 2f);
        }
        else
        {
            _addVariableTypePicker.Hide();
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
    // whatever _scrollView.Size.x was then.
    //
    // This can't oscillate between the two widths. Content height does depend on width - a value too long
    // for its column wraps onto lines of its own below it (see StackedValueColumn), and a narrower panel
    // means more of those lines - but only monotonically: a *wider* panel can never make content taller.
    // So reserving the gutter (the narrower width) can only ever push height further above the threshold
    // that asked for it, and giving the gutter back can only ever push height further below it; either way
    // the rebuild at the new width lands on the same answer that caused it.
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
        for (int i = 0; i < _subTabs.Length; i++)
        {
            _subTabs[i].Toggled = _activeSubTab == (SubTabKind)i;
        }
    }

    private bool IsDockVisible(SubTabKind kind)
    {
        switch (kind)
        {
            case SubTabKind.Actions: return _viewOptions.ShowActionsDock;
            case SubTabKind.Events: return _viewOptions.ShowEventsDock;
            case SubTabKind.Variables: return _viewOptions.ShowVariablesDock;
            default: return _viewOptions.ShowSequencerDock;
        }
    }

    // Picks up a change made in the View menu since the last frame. Polled rather than pushed - see
    // FsmViewOptions' own comment on why it exposes a revision instead of an event.
    //
    // Everything the View menu can change is either which sub-tabs the strip offers (a layout change) or
    // which rows/fields the current tab builds (a content change), so this always re-runs both. Turning
    // the *active* sub-tab off additionally has to move the selection somewhere still visible, or the
    // panel would keep showing a tab whose button is gone - FsmViewOptions won't let the last one be
    // turned off, so there is always somewhere to move it to.
    private void ApplyViewOptions()
    {
        if (_viewOptionsRevision == _viewOptions.Revision)
        {
            return;
        }

        _viewOptionsRevision = _viewOptions.Revision;

        if (!IsDockVisible(_activeSubTab))
        {
            for (int i = 0; i < _subTabs.Length; i++)
            {
                if (IsDockVisible((SubTabKind)i))
                {
                    _activeSubTab = (SubTabKind)i;
                    break;
                }
            }
        }

        UpdateSubTabToggles();
        Layout();
        RebuildContent(_cachedFsm, _cachedStateName);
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
    public void Refresh(FsmInfo? fsm, string? stateName, string? tabFsmKey, string? highlightedEventName = null, ICollection<string>? selectedStateNames = null)
    {
        // Read before either early-out below: a group that gained or lost a member is a real change even
        // when the primary, the tab and the sub-tab are all exactly as they were.
        bool selectionChanged = SyncSelectedStateNames(stateName, selectedStateNames);

        if (fsm == null)
        {
            if (!selectionChanged && tabFsmKey == _cachedTabFsmKey && highlightedEventName == _cachedHighlightedEventName)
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

        if (!selectionChanged && ReferenceEquals(_cachedFsm, fsm) && _cachedStateName == stateName && _cachedSubTab == _activeSubTab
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
    // pulses green: selecting the state took its ring and its pulsing body off the graph (see
    // FsmGraphOverlay's per-frame chrome pass), so this is what replaces both, and a scroll on its own is
    // easy to miss on a state whose actions already fit on screen without moving.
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
        // First, so a sub-tab that the View menu just switched off has already been moved away from
        // before this frame's refreshers run against rows built for it.
        ApplyViewOptions();

        AdvanceGameObjectCatalog();

        foreach (Action refresh in _valueRefreshers)
        {
            refresh();
        }

        foreach (Action refresh in _headerRefreshers)
        {
            refresh();
        }

        UpdateTooltip();

        // Outside both loops on purpose - see _rebuildRequested.
        if (_rebuildRequested)
        {
            _rebuildRequested = false;
            RebuildContent(_cachedFsm, _cachedStateName);
        }
    }

    // Gives the loaded-GameObject scan its slice of this frame and, when one has just finished, refills the
    // object picker if it's still open on the list that scan was started for. A scan long enough to still be
    // running by the time the player has the dropdown open is exactly the case this exists for: the rows
    // appear as soon as they're ready instead of the picker staying empty until it's closed and reopened.
    private void AdvanceGameObjectCatalog()
    {
        _gameObjectCatalog.Step();

        if (_gameObjectCatalogRevision == _gameObjectCatalog.Revision)
        {
            return;
        }

        _gameObjectCatalogRevision = _gameObjectCatalog.Revision;

        if (_rowPickerShowsGameObjects && _rowPicker.IsOpen)
        {
            _rowPicker.RefreshRows();
            RepositionRowPicker();
        }
    }

    // Registers a name label as a tooltip source - a no-op when the action/field it belongs to declared
    // no PlayMaker [Tooltip] text, so a label with nothing to show is never even checked against the
    // mouse below.
    private void RegisterTooltip(CanvasNode node, string tooltip)
    {
        if (!string.IsNullOrEmpty(tooltip))
        {
            _tooltipTargets.Add((node, tooltip));
        }
    }

    // First registered label the pointer is currently over wins - labels never overlap each other, so at
    // most one can be true at a time in practice. ActiveInHierarchy guards a label whose row has scrolled
    // out of view or belongs to a subtab that isn't current: content.ClearChildren() only destroys rows
    // torn down by the *next* RebuildContent, but a row hidden by the scroll view's own clip rect keeps its
    // ActiveSelf true, so geometry alone (IsMouseOver) isn't enough - a clipped-away label sitting under
    // the mouse's screen position would otherwise still show its tooltip through the clip.
    private void UpdateTooltip()
    {
        // Switched off from the View menu's Tooltips row. Checked here rather than at RegisterTooltip time so
        // flipping it back on needs no row rebuild - the targets stay registered either way, and the
        // per-frame cost of not checking them is what's actually being skipped.
        if (!_viewOptions.ShowTooltips)
        {
            _hoveredTooltipNode = null;
            _tooltipPopup.ActiveSelf = false;
            return;
        }

        foreach ((CanvasNode node, string text) in _tooltipTargets)
        {
            if (node.ActiveInHierarchy && node.IsMouseOver())
            {
                if (node != _hoveredTooltipNode)
                {
                    _hoveredTooltipNode = node;
                    _tooltipHoverStartTime = Time.unscaledTime;
                    _tooltipPopup.ActiveSelf = false;
                }
                else if (Time.unscaledTime - _tooltipHoverStartTime >= TooltipHoverDelay)
                {
                    ShowTooltip(text);
                }

                return;
            }
        }

        _hoveredTooltipNode = null;
        _tooltipPopup.ActiveSelf = false;
    }

    private void ShowTooltip(string text)
    {
        _tooltipText.Text = text;

        // Width fixed first so Text.preferredHeight (read via TextComponent below) measures this text
        // wrapped at that width rather than at whatever width the popup happened to have last time -
        // same order StackedValueHeight's own callers already use.
        _tooltipText.Size = new Vector2(TooltipWidth, RowHeight);
        float textHeight = Mathf.Max(RowHeight, _tooltipText.TextComponent?.preferredHeight ?? RowHeight);
        _tooltipText.Size = new Vector2(TooltipWidth, textHeight);
        _tooltipText.LocalPosition = new Vector2(TooltipPadding, TooltipPadding);

        // The background doesn't auto-follow _tooltipPopup's own Size the way IsBackground normally does
        // (that only captures Parent.Size once, in Build() - fine for every other IsBackground box in
        // this panel, whose parent's Size is fixed by the time Build() runs, but this popup's Size is
        // decided fresh every time it's shown, well after Build already ran), so it's resized by hand here.
        _tooltipPopup.Size = new Vector2(TooltipWidth + TooltipPadding * 2f, textHeight + TooltipPadding * 2f);
        _tooltipBackground.Size = _tooltipPopup.Size;

        // Same bottom-left-to-top-left screen conversion MoveDragGhost uses. The popup's own LocalPosition
        // is its top-left corner (this class's own top-left, y-down convention), so anchoring its bottom-
        // right corner at the mouse point means backing off by the popup's full size, not adding to it -
        // clamped both ways so it never runs off any edge of this panel.
        Vector2 mouseTopLeft = new(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
        Vector2 desired = mouseTopLeft - Position - _tooltipPopup.Size - new Vector2(14f, 14f);
        desired.x = Mathf.Clamp(desired.x, 0f, Mathf.Max(0f, Size.x - _tooltipPopup.Size.x));
        desired.y = Mathf.Clamp(desired.y, 0f, Mathf.Max(0f, Size.y - _tooltipPopup.Size.y));
        _tooltipPopup.LocalPosition = desired;

        _tooltipPopup.ActiveSelf = true;
    }

    // ---- Selected state group ----

    // Takes a copy of the tab's current selection, reporting whether it differs from the one this panel was
    // last built against. Compared by membership rather than by reference/count alone: one gesture can
    // replace a group with a different group of the same size (a marquee dragged over a fresh set of
    // nodes), which a count check would read as nothing having happened.
    //
    // The primary is folded in whether or not the caller's set already lists it, so a loader that passes no
    // group at all - or a selection made somewhere other than the graph - still describes exactly one
    // selected state rather than none.
    private bool SyncSelectedStateNames(string? primary, ICollection<string>? selection)
    {
        bool changed = false;
        int expectedCount = selection?.Count ?? 0;
        if (primary != null && (selection == null || !selection.Contains(primary)))
        {
            expectedCount++;
        }

        if (_selectedStateNames.Count != expectedCount)
        {
            changed = true;
        }
        else
        {
            if (primary != null && !_selectedStateNames.Contains(primary))
            {
                changed = true;
            }

            if (!changed && selection != null)
            {
                foreach (string name in selection)
                {
                    if (!_selectedStateNames.Contains(name))
                    {
                        changed = true;
                        break;
                    }
                }
            }
        }

        if (!changed)
        {
            return false;
        }

        _selectedStateNames.Clear();
        if (primary != null)
        {
            _selectedStateNames.Add(primary);
        }

        if (selection != null)
        {
            foreach (string name in selection)
            {
                if (name != primary)
                {
                    _selectedStateNames.Add(name);
                }
            }
        }

        return true;
    }

    // The header line's own text. A group says how many states it covers rather than listing them - the
    // names are long, the header is one line, and the graph is already showing which nodes are ringed - but
    // it still leads with the primary, since that is the state every row below the header describes.
    private string DescribeSelection(string primary)
    {
        int others = _selectedStateNames.Count - 1;
        return others > 0 ? $"States: {primary} and {others} more" : $"State: {primary}";
    }

    // ---- Selected state's color ----

    // What a state with this ColorIndex is actually drawn in, matching FsmGraphOverlay's own node fill
    // exactly - including its one special case, index 0 (PlayMaker's "no color set" default) being baked to
    // black rather than shown as its literal grey palette entry.
    private Color SwatchColor(int colorIndex) =>
        colorIndex == 0 ? Color.black : _colors.StateColors[Mathf.Clamp(colorIndex, 0, _colors.StateColors.Length - 1)].Value;

    private void TintSwatch(CanvasButton swatch, int colorIndex)
    {
        Color color = SwatchColor(colorIndex);
        swatch.NormalTint = color;
        swatch.ToggledTint = color;
        swatch.Tint = color;
    }

    // Re-reads the selected state's color off the live FSM. Also decides whether the swatch is offered at
    // all: a state with no live instance to read (a template FSM, or a tab whose scene has gone) has no
    // color that could be edited either, so the control disappears rather than showing a stale one.
    private void RefreshStateColorSwatch()
    {
        _stateColorGeneration = _editManager.EditGeneration;

        int? colorIndex = _cachedFsm != null && _cachedStateName != null
            ? _editManager.GetStateColorIndex(_cachedFsm.FsmKey, _cachedStateName)
            : null;

        _stateColorSwatch.ActiveSelf = colorIndex.HasValue;
        if (colorIndex.HasValue)
        {
            TintSwatch(_stateColorSwatch, colorIndex.Value);
        }
        else
        {
            HideStateColorPopup();
        }
    }

    // Hangs under the swatch, right-aligned with it, and pushed back inside this panel's left edge if the
    // panel has been dragged narrower than the palette is wide. It stays within the panel's own rect on
    // both axes, so - unlike FsmRightPanel's menu-bar popups - it needs no vignette hole of its own in any
    // loader's OnGUI. Sized here as well as placed, for the same reason every other metric in this panel is
    // read through UICommon.Scale*: a resolution change moves all of them, and this popup would otherwise
    // be laid out exactly once.
    private void LayoutStateColorPopup()
    {
        _stateColorPopup.LocalPosition = new Vector2(Mathf.Max(0f, Size.x - ColorPopupWidth), HeaderHeight);
        _stateColorPopup.Size = new Vector2(ColorPopupWidth, ColorPopupHeight);

        // IsBackground copies the parent's Size once, at Build() time, so a popup that can be re-sized
        // afterwards has to keep its own fill and border in step by hand.
        _stateColorPopupBackground.Size = _stateColorPopup.Size;

        for (int i = 0; i < _stateColorChoices.Length; i++)
        {
            _stateColorChoices[i].LocalPosition = new Vector2(ColorSwatchGap + i * (ColorSwatchWidth + ColorSwatchGap), ColorSwatchGap);
            _stateColorChoices[i].Size = new Vector2(ColorSwatchWidth, ColorSwatchWidth);
        }
    }

    private void ToggleStateColorPopup()
    {
        if (_stateColorPopup.ActiveSelf)
        {
            HideStateColorPopup();
            return;
        }

        LayoutStateColorPopup();
        _stateColorPopup.ActiveSelf = true;

        // Added to this panel long before the sub-tab strip and scroll view below it, and a later sibling
        // renders in front - so the palette has to move to the end of the child order to be seen at all.
        _stateColorPopup.GameObject!.transform.SetAsLastSibling();
    }

    private void HideStateColorPopup() => _stateColorPopup.ActiveSelf = false;

    private void CloseStateColorPopupOnOutsideClick()
    {
        if (_stateColorPopup.ActiveSelf
            && Input.GetMouseButtonDown(0)
            && !_stateColorPopup.IsMouseOver()
            && !_stateColorSwatch.IsMouseOver())
        {
            HideStateColorPopup();
        }
    }

    private void ApplyStateColor(int colorIndex)
    {
        HideStateColorPopup();

        if (_cachedFsm == null || _cachedStateName == null)
        {
            return;
        }

        string fsmKey = _cachedFsm.FsmKey;
        if (_selectedStateNames.Count > 1)
        {
            // Every selected state, recoloured as ONE history step - same reasoning (and same mechanism) as
            // the graph's group drag and group right-click: an Undo that walked a group's colors back one
            // state at a time would leave the redo stack describing a half-recoloured group that never
            // existed. A copy of the group, since replaying this later must not depend on what is selected
            // by then.
            var group = new List<string>(_selectedStateNames);
            _editManager.RunAsOneHistoryStep(fsmKey, () =>
            {
                foreach (string selected in group)
                {
                    _editManager.SetStateColor(fsmKey, selected, colorIndex);
                }
            });
        }
        else
        {
            _editManager.SetStateColor(fsmKey, _cachedStateName, colorIndex);
        }

        // The header refresher would pick this up on the next frame anyway (SetStateColor bumps the edit
        // generation), but the swatch is directly under the pointer that just chose the color - a frame of
        // it still showing the old one reads as the click having missed.
        RefreshStateColorSwatch();
    }

    private void RebuildContent(FsmInfo? fsm, string? stateName)
    {
        var content = (CanvasPanel)_scrollView.Content!;

        // The variable picker anchors to the row arrow that opened it, and every one of those is about to
        // be destroyed - leaving it open would leave it hit-testing against a torn-down anchor, and pointing
        // at a row that no longer exists.
        _rowPicker.Hide();

        content.ClearChildren();
        _valueRefreshers.Clear();
        _rebuildRequested = false;
        _tooltipTargets.Clear();
        _hoveredTooltipNode = null;
        _tooltipPopup.ActiveSelf = false;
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

        _header.Text = state != null ? DescribeSelection(state.Name) : "No state selected";
        _stateHeaderDot.ActiveSelf = fsm != null && state != null;

        // The palette describes whichever state was selected when it was opened, so a rebuild - which is
        // what a selection change ends in - closes it rather than leaving it pointing at the old state.
        HideStateColorPopup();
        RefreshStateColorSwatch();

        // Only the Actions tab needs a specific selected state, since it shows that one state's actions.
        // Events, Variables and Sequencer are all FSM-wide, so they stay usable with nothing selected -
        // which matters most for Events, whose own rows start a search that deliberately clears the
        // selection (see FsmGraphOverlay.HighlightEventAcrossScene); requiring a selection there emptied
        // the very tab the search was started from.
        if (fsm == null || (state == null && _activeSubTab == SubTabKind.Actions))
        {
            content.Size = new Vector2(_scrollView.Size.x, 0f);
            return;
        }

        string fsmKey = fsm.FsmKey;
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

                // An FSM whose object has never been active can't have its actions read at all yet (see
                // FsmDataCollector.CollectStateActions) - say so rather than draw an empty list that looks
                // like a state with no actions in it. States and transitions are still shown as normal.
                if (fsm.ActionsUnavailable)
                {
                    AddSectionHeaderRow(content, cursor, "Actions unavailable until this object activates", RowIndent);
                    break;
                }

                BuildActionsRows(content, cursor, fsmKey, state!);
                break;
            case SubTabKind.Events:
                BuildEventsRows(content, cursor, fsmKey, fsm);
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

    // The value column of the row a row helper just built: where its value box sits on the field name's own
    // line. Filled in by the helper, read afterwards by whoever decorates the row with a "(VariableName)" tag
    // and/or a dropdown arrow.
    //
    // Deliberately the row's own line even for a value too long for that column, which is laid out on lines
    // of its own below the field name instead (see StackedValueColumn): the tag names the variable this
    // *field* reads and the arrow re-points it, so both belong beside the field, not beside whichever line
    // the value happened to need. Nothing is drawn over the stacked lines, which is why they take the full
    // width rather than reserving a strip.
    private sealed class ValueBoxPlacement
    {
        public float X;
        public float Y;
        public float Width;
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
                    // Smooth cosine pulse rather than the square wave this used to be: the block fades up
                    // to flashColor and back down, which reads as the panel pointing something out, where
                    // a hard on/off at the same rate read as a rendering fault. Cosine specifically so
                    // every pulse starts and ends on the block's own resting tint - including the last
                    // one, which lands exactly on it as the window closes, so nothing snaps at the end.
                    float remaining = _actionFlashUntil - Time.unscaledTime;
                    if (remaining <= 0f)
                    {
                        flashBlock.FlashColor = null;
                        return;
                    }

                    float pulse = (1f - Mathf.Cos(remaining / ActionFlashPeriod * 2f * Mathf.PI)) * 0.5f;
                    flashBlock.FlashColor = Color.Lerp(flashBlock.RestingTint, flashColor, pulse);
                });
            }
            block.AddEventTrigger(EventTriggerType.BeginDrag, e => BeginActionDrag(fsmKey, capturedStateName, capturedActionIndex, e));
            block.AddEventTrigger(EventTriggerType.Drag, DragAction);
            block.AddEventTrigger(EventTriggerType.EndDrag, EndActionDrag);

            AddActionHeaderRow(content, cursor, fsmKey, state, actionIndex, randomActionRank, action);

            // An action's fields arrive public-first, private-last (see FsmDataCollector.GetRelevantFields),
            // so the changeover from one group to the other happens at most once per action - and only
            // rates a divider when the action actually has some of each. That divider is what marks the
            // rows below it as the action's private runtime bookkeeping rather than its configured
            // parameters; individual private rows are only distinguished by their label color.
            bool anyPublicField = false;
            bool privateSeparatorDrawn = false;
            bool showInternalFields = _viewOptions.ShowInternalFields;
            foreach (FsmActionFieldInfo field in action.Fields)
            {
                if (!field.IsHidden)
                {
                    anyPublicField = true;
                }
                else
                {
                    // Switched off from the View menu's Internal Fields row, which leaves each action
                    // showing only the parameters PlayMaker's own editor would - the divider goes with
                    // them, since with nothing below it there's no group left for it to mark off.
                    if (!showInternalFields)
                    {
                        continue;
                    }

                    if (anyPublicField && !privateSeparatorDrawn)
                    {
                        AddPrivateFieldSeparatorRow(content, cursor);
                        privateSeparatorDrawn = true;
                    }
                }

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
        string label = fieldName;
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

        // Every row below shortens its value text (not its box) to leave the right end of that box for the
        // variable-reference tag/arrow - including the types whose value this panel can only display
        // read-only, since which variable a field reads is worth showing (and worth being able to change)
        // there too, and including the ones that can't reference a variable at all, which get the strip left
        // empty so they still line up with the rows around them (see VariableOverlayReserve). box is filled
        // in by whichever row helper runs below, since that helper has already advanced the cursor past the
        // row by the time the overlay that decorates it is added.
        bool bindable = field.Binding.IsBindable;
        float valueReserve = VariableOverlayReserve(dotIndent, field.Binding);
        var box = new ValueBoxPlacement();

        void AddOverlay()
        {
            if (bindable)
            {
                AddVariableReferenceOverlay(content, cursor, box, dotIndent, fsmKey, stateName, actionIndex,
                    expectedActionTypeName, fieldName, -1, field.Binding, IsActionDisabled);
            }
        }

        // An event field names an event rather than holding a value, so it gets the event list instead of
        // the variable-reference control - the two never apply to the same field (an FsmEvent isn't a
        // NamedVariable), so this returns rather than falling through to the value rows below.
        if (field.Event.IsEvent)
        {
            AddEventFieldRow(content, cursor, label, labelColor, dotIndent, fsmKey, stateName, actionIndex, expectedActionTypeName,
                fieldName, -1, () => FsmDataCollector.DescribeEventName(field.Field.GetValue(action.Action)), IsActionDisabled, field.Tooltip);
            return;
        }

        // An object field holds a reference rather than a value, so it gets the loaded-object list - and,
        // unlike an event field, it can *also* be reading one of the FSM's own GameObject variables, so the
        // variable-reference overlay still goes on beside it (its arrow to the right of this one's).
        // Deliberately ahead of the TryFormatValue check below: a plain GameObject field holding nothing is
        // null, which is no reason to make it read-only.
        if (field.GameObjectSlot.IsGameObject)
        {
            AddGameObjectValueRow(content, cursor, label, labelColor, dotIndent,
                field.GameObjectSlot.IsOwnerDefault, valueReserve,
                () => FsmDataCollector.DescribeGameObjectValue(field.Field.GetValue(action.Action)),
                address => SetActionFieldSlotValue(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, -1, address),
                IsActionDisabled, field.Tooltip, box);
            AddOverlay();
            return;
        }

        if (!FsmEditManager.TryFormatValue(field.FieldValue, out string formatted))
        {
            AddReadOnlyRow(content, cursor, label, () => FormatActionField(action.Action, field.Field.GetValue(action.Action)), _ui.ReadOnlyColor, dotIndent, labelColor, IsActionDisabled, valueReserve, field.Tooltip, box);
            AddOverlay();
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
            }, labelColor, IsActionDisabled, valueReserve, field.Tooltip, box);
            AddOverlay();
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
        }, labelColor, IsActionDisabled, valueReserve, field.Tooltip, box);

        AddOverlay();
    }

    private void AddActionFieldArrayRows(CanvasPanel content, RowCursor cursor, string fsmKey, string stateName, int actionIndex, FsmActionInfo action, FsmActionFieldInfo field, Array array)
    {
        string expectedActionTypeName = action.ActionType.Name;
        string fieldName = field.FieldName;
        string arrayLabel = fieldName;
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
        }, IsActionDisabled, field.Tooltip);

        for (int elementIndex = 0; elementIndex < array.Length; elementIndex++)
        {
            object? element = array.GetValue(elementIndex);

            // Each element of an Fsm<Type>[] action field (unlike an FsmArray variable's boxed
            // elements) is its own NamedVariable, which either reads one of the FSM's own named
            // variables or holds an inline value - showing which is what actually tells
            // BoolTestMulti-style actions (multiple FsmBool elements, one per tested variable) apart,
            // since "[i]" alone doesn't say which bool is being read. Each element is separately
            // re-pointable too, for that same reason.
            FsmVariableBinding elementBinding = FsmDataCollector.DescribeBinding(element, field.Field.FieldType.GetElementType());
            string elementLabel = $"[{elementIndex}]";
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

            // Same reserve-then-decorate shape as a non-array field row - see AddActionFieldRow's comment.
            bool bindable = elementBinding.IsBindable;
            float valueReserve = VariableOverlayReserve(dotIndent, elementBinding);
            var box = new ValueBoxPlacement();

            void AddOverlay()
            {
                if (bindable)
                {
                    AddVariableReferenceOverlay(content, cursor, box, dotIndent, fsmKey, stateName, actionIndex,
                        expectedActionTypeName, fieldName, capturedIndex, elementBinding, IsActionDisabled);
                }
            }

            // See AddActionFieldRow's matching branch - every element of an FsmEvent[] field is an event
            // name, editable and pickable exactly like a lone event field.
            if (field.Event.IsEventArray)
            {
                AddEventFieldRow(content, cursor, elementLabel, labelColor, dotIndent, fsmKey, stateName, actionIndex, expectedActionTypeName,
                    fieldName, capturedIndex, () => FsmDataCollector.DescribeEventName(ReadCurrentElement(capturedIndex)), IsActionDisabled, field.Tooltip);
                continue;
            }

            // See AddActionFieldRow's matching branch - every element of an FsmGameObject[] field is its own
            // object reference, pickable exactly like a lone object field, and separately re-pointable at one
            // of the FSM's variables like any other element.
            if (field.GameObjectSlot.IsGameObjectArray)
            {
                AddGameObjectValueRow(content, cursor, elementLabel, labelColor, dotIndent, false, valueReserve,
                    () => FsmDataCollector.DescribeGameObjectValue(ReadCurrentElement(capturedIndex)),
                    address => SetActionFieldSlotValue(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, capturedIndex, address),
                    IsActionDisabled, field.Tooltip, box);
                AddOverlay();
                continue;
            }

            if (!FsmEditManager.TryFormatValue(element, out string formatted))
            {
                AddReadOnlyRow(content, cursor, elementLabel, () => FormatActionField(action.Action, ReadCurrentElement(capturedIndex)), _ui.ReadOnlyColor, dotIndent, labelColor, IsActionDisabled, valueReserve, field.Tooltip, box);
                AddOverlay();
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
                }, labelColor, IsActionDisabled, valueReserve, field.Tooltip, box);
                AddOverlay();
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
            }, labelColor, IsActionDisabled, valueReserve, field.Tooltip, box);

            AddOverlay();
        }

        AddArraySeparatorRow(content, cursor, FieldIndent);

        // Re-reads element i of this same array field directly off the live action each time - array
        // is only this frame's snapshot (from FsmDataCollector), so index i's own value must be
        // re-fetched through the live field reference, not through the captured array/element objects.
        object? ReadCurrentElement(int i) =>
            field.Field.GetValue(action.Action) is Array refreshed && i < refreshed.Length ? refreshed.GetValue(i) : null;
    }

    // ---------------- Action field variable references ----------------

    // The picker row that takes a field off a variable again. Not a variable name, so it can't come from
    // FsmEditManager.GetBindableVariables - it's prepended to that list instead (see OpenVariablePicker).
    private const string NoVariablePickerLabel = "No Variable";

    // The right end of a variable-capable field's value line: "(VariableName)" in its own color, naming the
    // FSM variable this field reads and writes through, plus a dropdown arrow for re-pointing it. The field
    // name alone can't say whether the value beside it is this action's own number or the current value of
    // a variable half the FSM writes to, and editing the row means very different things in those two cases
    // - typing into a referencing field writes the variable, for every action that reads it. The tag is
    // empty while the field holds its own value, which is also how a parameter PlayMaker has marked unset
    // ("none") reads: neither of those goes through a variable.
    //
    // Must be called after the row helper it decorates, with the ValueBoxPlacement that helper filled in (the
    // helper has already advanced the cursor past its own row, so the row's own position can't be read off
    // the cursor). The helper must also have been passed this same field's VariableOverlayReserve, so a text
    // value stops short of this and a bool row's toggle label centers in the part of its box this doesn't
    // cover. A field that can't reference a variable at all gets no overlay, but its row still leaves the
    // same strip empty so the two line up.
    private void AddVariableReferenceOverlay(CanvasPanel content, RowCursor cursor, ValueBoxPlacement box, float indent, string fsmKey, string stateName,
        int actionIndex, string expectedActionTypeName, string fieldName, int arrayIndex, FsmVariableBinding binding, Func<bool> isDisabled)
    {
        float reserve = VariableOverlayReserve(indent, binding);
        float arrowX = box.X + box.Width - VariableArrowWidth;

        // Same coordinate space, row Y and height as the value widget it trails, and flush with the value
        // box's own right edge - so tag, value and arrow all sit inside the one box rather than reading as
        // separate blocks in a row. Overflow, never Wrap: a name too long for the strip left of the arrow
        // runs leftward into the value instead of wrapping onto a second line, which - with CanvasText's own
        // vertical overflow - would spill over the rows above and below this one.
        float nameX = box.X + box.Width - reserve;
        CanvasText nameText = content.Add(new CanvasText($"Row{cursor.Count++}", _ui));
        nameText.Text = binding.VariableName.Length > 0 ? $"({binding.VariableName})" : "";
        nameText.Color = isDisabled() ? _ui.ActionDisabledTextColor : _ui.VariableReferenceColor;
        nameText.Alignment = TextAnchor.MiddleRight;
        nameText.Overflow = HorizontalWrapMode.Overflow;
        nameText.LocalPosition = new Vector2(nameX, box.Y);
        nameText.Size = new Vector2(Mathf.Max(0f, arrowX - DotGap - nameX), RowHeight);
        nameText.Build();

        CanvasButton arrow = content.Add(new CanvasButton($"Row{cursor.Count++}", _ui));
        arrow.Text.Text = "v";
        arrow.Text.Overflow = HorizontalWrapMode.Overflow;
        arrow.LocalPosition = new Vector2(arrowX, box.Y);
        arrow.Size = new Vector2(VariableArrowWidth, RowHeight);
        arrow.Build();
        arrow.OnClicked += () => OpenVariablePicker(arrow, fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, arrayIndex);

        // Re-read every frame, alongside the greying every other row widget does for a right-click-disabled
        // action (see AddReadOnlyRow) - a disabled action's row must not offer an edit its value fields
        // don't either.
        _valueRefreshers.Add(() =>
        {
            bool disabled = isDisabled();
            nameText.Color = disabled ? _ui.ActionDisabledTextColor : _ui.VariableReferenceColor;
            arrow.ActiveSelf = !disabled;
        });
    }

    // How much of the right end of its value box a field's row gives up: the dropdown arrow always, plus a
    // strip for the "(VariableName)" tag when the field actually names a variable - a field holding its own
    // value has no tag to make room for, so it keeps that space for the value. Only the value's own text
    // gives this up; the box stays full width, so the tag and arrow sit inside it.
    //
    // Every action field row reserves this, including the ones that get no control at all (a plain bool
    // field beside an FsmBool one, say): the reserve is what decides where a toggle's True/False label
    // centers and where a value's text stops, so a row that skipped it would sit visibly out of line with
    // the rows around it.
    //
    // Clamped to half the column, so a deeply indented row or a narrow panel still shows most of its value
    // rather than a sliver of one; the tag's own text overflows leftward when the strip it gets is short.
    private float VariableOverlayReserve(float indent, FsmVariableBinding binding)
    {
        float wanted = ValueBoxInset + VariableArrowWidth + DotGap;
        if (binding.VariableName.Length > 0)
        {
            wanted += VariableNameWidth + DotGap;
        }

        (_, _, float fullValueWidth) = ComputeColumns(indent);
        return Mathf.Min(wanted, fullValueWidth * 0.5f);
    }

    // Drops the shared reference picker under the arrow that opened it, listing every variable this field
    // could read plus a first row for taking it off variables altogether. Picking that row leaves the field
    // holding the value it was already showing - and, for a parameter PlayMaker had marked as unset ("none"),
    // makes it a supplied value; a Reset (or undo) puts the unset parameter back.
    private void OpenVariablePicker(CanvasNode anchor, string fsmKey, string stateName, int actionIndex, string expectedActionTypeName,
        string fieldName, int arrayIndex)
    {
        // Only a second click on the same row's own arrow closes the picker - clicking a different row's
        // arrow moves the picker there rather than just dismissing it.
        if (_rowPicker.IsOpen && _rowPicker.IsAnchoredTo(anchor))
        {
            _rowPicker.Hide();
            return;
        }

        _rowPickerShowsGameObjects = false;
        _rowPicker.ShowAllFor(anchor, () =>
        {
            var entries = new List<(string DisplayName, string Value)> { (NoVariablePickerLabel, "") };
            entries.AddRange(_editManager.GetBindableVariables(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, arrayIndex));
            return entries;
        }, selection =>
        {
            try
            {
                _editManager.SetActionFieldBinding(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, arrayIndex, selection.Value);
            }
            catch (Exception e)
            {
                _logger.LogWarning($"[FsmMaster] Failed to re-point '{stateName}'[{actionIndex}].{fieldName}: {e.Message}");
            }

            // The row's variable tag and (for a field that was reading a variable) its value both change
            // together, and the tag text isn't driven by _valueRefreshers - so this needs the full rebuild
            // rather than a live-value pass, same as an array length edit.
            RebuildContent(_cachedFsm, _cachedStateName);
        });

        PositionRowPicker(anchor);
    }

    // Drops the shared row picker under whichever arrow opened it, right-aligned with that arrow rather than
    // starting at it: the arrow sits at the panel's own right edge, so a popup growing rightward from there
    // would hang off the panel. Rows live inside the scroll view, so their LocalPosition is content-relative
    // and scrolls with it - Position is what both are measured in, and the picker's own LocalPosition is
    // relative to this panel. Called after ShowAllFor, which is what sizes the popup to the list it's about
    // to show, and per open rather than per build, since the row moves whenever the list scrolls.
    private void PositionRowPicker(CanvasNode anchor)
    {
        _rowPickerAnchor = anchor;
        RepositionRowPicker();
    }

    // Re-places the picker against the arrow it's already anchored to - for the one case where its own row
    // list changes size while it's open (see AdvanceGameObjectCatalog), which changes the popup's height and
    // therefore whether it still fits below that arrow.
    private void RepositionRowPicker()
    {
        if (_rowPickerAnchor == null)
        {
            return;
        }

        Vector2 anchorTopLeft = _rowPickerAnchor.Position - Position;

        // Clamped at the panel's own left edge, same as the Add Variable type picker's placement: the
        // popup now sizes itself to the panel (see FsmFlatListPicker.UpdateWidth), so on a panel narrow
        // enough to leave it at its minimum width, right-aligning it against an arrow that isn't far
        // enough right would otherwise push its left edge off the panel entirely.
        _rowPicker.PositionRelativeTo(
            Mathf.Max(0f, anchorTopLeft.x + _rowPickerAnchor.Size.x - _rowPicker.Size.x),
            anchorTopLeft.y, _rowPickerAnchor.Size.y, 0f);
    }

    // ---------------- Action field events ----------------

    // The picker row that clears an event field. Not an event name, so it can't come from
    // FsmEditManager.GetAvailableEvents - it's prepended to that list instead (see OpenEventPicker).
    private const string NoEventPickerLabel = "No Event";

    // One action field (or one element of an FsmEvent[] field) whose value is the name of an event the
    // action fires. Editable as text, because an event is only ever a name and the useful thing to type is
    // frequently one this FSM doesn't list yet, plus a dropdown of the events it does know so the common
    // case doesn't need typing at all.
    private void AddEventFieldRow(CanvasPanel content, RowCursor cursor, string label, Color? labelColor, float indent, string fsmKey,
        string stateName, int actionIndex, string expectedActionTypeName, string fieldName, int arrayIndex, Func<string> readCurrent,
        Func<bool> isDisabled, string tooltip = "")
    {
        float valueReserve = EventOverlayReserve(indent);
        var box = new ValueBoxPlacement();

        AddTextFieldRow(content, cursor, label, readCurrent, _ui.StringValueColor, indent, text =>
        {
            SetActionFieldSlotValue(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, arrayIndex, text);
            return readCurrent();
        }, labelColor, isDisabled, valueReserve, tooltip, box);

        AddEventPickerOverlay(content, cursor, box, fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, arrayIndex, isDisabled);
    }

    // Writes one value into a field or array element without caring which of the two the address is - the
    // call both name-shaped row kinds end in (an event's name, an object's address), from the picker and from
    // the row's own text field alike, so picking a row and typing what that row said are the identical edit.
    private void SetActionFieldSlotValue(string fsmKey, string stateName, int actionIndex, string expectedActionTypeName, string fieldName,
        int arrayIndex, string value)
    {
        try
        {
            if (arrayIndex < 0)
            {
                _editManager.SetActionField(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, value);
            }
            else
            {
                _editManager.SetActionFieldArrayElement(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, arrayIndex, value);
            }
        }
        catch (Exception e)
        {
            _logger.LogWarning($"[FsmMaster] Failed to set '{stateName}'[{actionIndex}].{fieldName}{(arrayIndex < 0 ? "" : $"[{arrayIndex}]")}: {e.Message}");
        }
    }

    // The dropdown arrow at the right end of an event field's value box. No name tag beside it, unlike the
    // variable-reference overlay this mirrors - the value shown in the box already IS the event's name, so
    // there's nothing extra to label it with.
    private void AddEventPickerOverlay(CanvasPanel content, RowCursor cursor, ValueBoxPlacement box, string fsmKey, string stateName,
        int actionIndex, string expectedActionTypeName, string fieldName, int arrayIndex, Func<bool> isDisabled)
    {
        float arrowX = box.X + box.Width - VariableArrowWidth;

        CanvasButton arrow = content.Add(new CanvasButton($"Row{cursor.Count++}", _ui));
        arrow.Text.Text = "v";
        arrow.Text.Overflow = HorizontalWrapMode.Overflow;
        arrow.LocalPosition = new Vector2(arrowX, box.Y);
        arrow.Size = new Vector2(VariableArrowWidth, RowHeight);
        arrow.Build();
        arrow.OnClicked += () => OpenEventPicker(arrow, fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, arrayIndex);

        // Same greying rule (and the same reason for re-reading it every frame) as the variable arrow -
        // see AddVariableReferenceOverlay's own refresher.
        _valueRefreshers.Add(() => arrow.ActiveSelf = !isDisabled());
    }

    // What an event field's row gives up at the right end of its value box: just the arrow, since there's
    // no name tag to make room for. Clamped to half the column for the same reason VariableOverlayReserve
    // clamps its own.
    private float EventOverlayReserve(float indent)
    {
        (_, _, float fullValueWidth) = ComputeColumns(indent);
        return Mathf.Min(ValueBoxInset + VariableArrowWidth + DotGap, fullValueWidth * 0.5f);
    }

    // Drops the shared row picker under the arrow that opened it, listing every event this FSM knows plus
    // a first row for clearing the field. Same open/move/close rules as the variable picker beside it.
    private void OpenEventPicker(CanvasNode anchor, string fsmKey, string stateName, int actionIndex, string expectedActionTypeName,
        string fieldName, int arrayIndex)
    {
        if (_rowPicker.IsOpen && _rowPicker.IsAnchoredTo(anchor))
        {
            _rowPicker.Hide();
            return;
        }

        _rowPickerShowsGameObjects = false;
        _rowPicker.ShowAllFor(anchor, () =>
        {
            var entries = new List<(string DisplayName, string Value)> { (NoEventPickerLabel, "") };
            entries.AddRange(_editManager.GetAvailableEvents(fsmKey));
            return entries;
        }, selection =>
        {
            SetActionFieldSlotValue(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, arrayIndex, selection.Value);

            // The row's own text field is driven by a live-value refresher, so it would pick the new name
            // up on its own - but an event this FSM didn't declare before now belongs in every other event
            // field's list too, which only a rebuild re-reads.
            RebuildContent(_cachedFsm, _cachedStateName);
        });

        PositionRowPicker(anchor);
    }

    // ---------------- GameObject values (action fields and GameObject variables alike) ----------------

    // The picker row that clears an object field. Not an address, so it can't come from the catalog - it's
    // prepended to that list instead (see GameObjectPickerEntries).
    private const string NoGameObjectPickerLabel = "None";

    // The row that steps back out of one scene's object list to the scene list. Its value can't be mistaken
    // for anything else offered at that step: every other row there is an address, and an address always
    // carries its scene bucket in front of it.
    private const string ScenesBackLabel = "< Scenes";
    private const string ScenesBackValue = "..";

    // One row whose value is a reference to a GameObject: an action field, one element of an
    // FsmGameObject[] field, or a GameObject-typed FSM variable. Shown and edited as that object's address in
    // the loaded hierarchy (see FsmGameObjectPath), with a dropdown of every object currently loaded opening
    // as soon as the address is being edited, so the common case needs no typing - and so the player can point
    // an action at something they can see in the room rather than having to already know its path. Editable as
    // text as well, for the same reason an event field is: an address is worth being able to paste or
    // hand-correct, and one that resolves to nothing simply leaves the value alone.
    //
    // variableReserve is however much of the right end of the value box the variable-reference overlay has
    // claimed (an FsmGameObject parameter can also read one of the FSM's own GameObject variables). Zero for a
    // row that can't reference a variable at all - a variable row of its own.
    private CanvasTextField AddGameObjectValueRow(CanvasPanel content, RowCursor cursor, string label, Color? labelColor, float indent,
        bool isOwnerDefault, float variableReserve, Func<string> readCurrent, Action<string> apply, Func<bool> isDisabled, string tooltip = "",
        ValueBoxPlacement? placement = null)
    {
        float valueReserve = variableReserve;
        ValueBoxPlacement box = placement ?? new ValueBoxPlacement();

        // Shown without the scene bucket the stored address carries (see FsmGameObjectPath.DisplayName): the
        // box is narrow, and the scene is the part of an address the player already knows. Still resolves
        // typed back in, since a scene-less path is matched against every loaded scene.
        //
        // Full Object Path (View menu) additionally decides whether the box shows that whole ancestry or
        // just the object's own name (see FsmGameObjectPath.LeafName) - off by default's not the case here
        // since the flag itself defaults on, matching the behavior before it was switchable.
        Func<string> readDisplay = () => _viewOptions.ShowFullObjectPath
            ? FsmGameObjectPath.DisplayName(readCurrent())
            : FsmGameObjectPath.LeafName(readCurrent());

        CanvasTextField valueField = AddTextFieldRow(content, cursor, label, readDisplay, _ui.StringValueColor, indent, text =>
        {
            // Text naming nothing currently loaded is almost always a half-typed filter rather than an
            // address (see the refresher below - the box doubles as the object list's search box), and ending
            // the edit by clicking a row in that list commits whatever is in the box on the way out. Applying
            // it would record an override that changed nothing and an undo step to match, so an address that
            // resolves to nothing is dropped here and the box snaps back to the value it was already showing.
            // A preset naming an object from another room is the case that genuinely needs keeping, and it
            // arrives through the edit layer rather than through this box (see FsmEditManager's own
            // unresolvedObject branch).
            if (isOwnerDefault && FsmGameObjectPath.IsUseOwner(text))
            {
                apply(FsmGameObjectPath.UseOwnerValue);
            }
            else if (FsmGameObjectPath.TryResolve(text, out GameObject? resolved))
            {
                // Whatever was typed is applied as the canonical address of the object it named, not verbatim:
                // the box's own form carries no scene, and an override has to name one object unambiguously to
                // still mean that object on a later visit. An empty box resolves to nothing, which is the
                // address of "no object" and clears the field, exactly as the picker's None row does.
                apply(FsmGameObjectPath.Describe(resolved));
            }

            return readDisplay();
        }, labelColor, isDisabled, valueReserve, tooltip, box);

        // The object list has no arrow of its own: editing the address IS asking which object, so clicking
        // into the box opens the list and typing in it narrows the list - a room holds thousands of objects,
        // so paging through all of them is no way to find one, and the box is already where the address goes.
        // Both are polled from the per-frame refreshers rather than hooked to the field's own focus/change
        // events, matching how the Add Action box drives its own search (and needing no unhook when the row
        // is torn down and rebuilt, which happens constantly).
        //
        // The list is deliberately not closed again when the box loses focus: a click on one of its rows is
        // itself what ends the edit (see CanvasTextField's onEndEdit listener), and closing on the way out
        // would take the row out from under the click that chose it.
        //
        // lastText only tracks the box while it's focused: a value refreshed from the live FSM is not the
        // user typing, and popping the list open over one would be an ambush. LiveText, not Text - a focused
        // InputField writes keystrokes into its own buffer and leaves this wrapper's Text a frame or more
        // behind (see CanvasTextField.LiveText).
        string lastText = valueField.LiveText;
        bool wasFocused = false;
        _valueRefreshers.Add(() =>
        {
            if (isDisabled() || !valueField.IsFocused())
            {
                wasFocused = false;
                lastText = valueField.LiveText;
                return;
            }

            // Each open kicks off a fresh scan rather than reusing whatever was catalogued last time: the
            // player has very likely moved rooms since, and a list naming objects from the previous one is
            // worse than useless. The scan is spread over the following frames (see FsmGameObjectCatalog), so
            // the list starts out as whatever the last completed scan found - empty on the first ever open -
            // and is replaced in place the moment this one lands (see AdvanceGameObjectCatalog).
            if (!wasFocused)
            {
                wasFocused = true;
                lastText = valueField.LiveText;
                ShowGameObjectPicker(valueField, isOwnerDefault, apply, "", rescan: true, scene: null);
                return;
            }

            if (valueField.LiveText == lastText)
            {
                return;
            }

            lastText = valueField.LiveText;

            // Whichever row already has the shared picker open keeps it, rather than having it yanked away
            // mid-click by another row's typing (which can only be the case while one row's box is focused and
            // another's list is open - clicking into this box is what closed any other row's list).
            if (_rowPicker.IsOpen && !_rowPicker.IsAnchoredTo(valueField))
            {
                return;
            }

            // Typing searches across every scene rather than within whichever one the list is browsing - a
            // name is being looked for, and needing to have already picked the right scene to find it would
            // make the search worse than useless. Clearing the box again lands back on the scene list.
            //
            // Only a keystroke that has to reopen the list rescans: re-walking the scene per character would
            // undo the whole point of scanning across frames, and the room can't have changed in between.
            ShowGameObjectPicker(valueField, isOwnerDefault, apply, lastText, rescan: !_rowPicker.IsOpen, scene: null);
        });

        return valueField;
    }

    // Every way the object list is shown ends here: the value box being focused (the scene list), a scene row
    // being picked (that scene's objects), the back row (the scene list again), and the row's own
    // type-to-filter refresher (a search across every scene). scene is which scene's objects to list, null for
    // the step before one has been chosen; only an open that wasn't already showing a list rescans.
    //
    // stepped marks the two calls that move between steps of the drill-down from inside the picker's own
    // selection callback. Those keep the same anchor and the same empty filter and change only which rows are
    // wanted, which the popup's own no-op guard reads as "nothing to do" - and its row click would then close
    // it, since as far as it knows the pick was consumed. Both hinge on being told, hence this flag.
    private void ShowGameObjectPicker(CanvasNode anchor, bool isOwnerDefault, Action<string> apply, string filter, bool rescan, string? scene, bool stepped = false)
    {
        if (rescan)
        {
            _gameObjectCatalog.BeginScan();
            _gameObjectCatalogRevision = _gameObjectCatalog.Revision;
        }

        _rowPickerShowsGameObjects = true;

        // A search spans scenes, so its rows keep the scene bucket in front of each address - it's what tells
        // two identically pathed objects in different rooms apart, and at that point it's information the
        // player doesn't already have. Browsing one scene's own list drops it (see EntriesInScene).
        bool searching = filter.Length > 0;

        _rowPicker.ShowFilteredFor(anchor, () => GameObjectPickerEntries(isOwnerDefault, scene, searching),
            selection =>
            {
                // Which step's rows these are decides what a click means, since the rows themselves are all
                // just (label, value) pairs: at the scene step every row but the two fixed ones names a scene.
                if (scene == null && !searching && selection.Value.Length > 0 && selection.Value != FsmGameObjectPath.UseOwnerValue)
                {
                    ShowGameObjectPicker(anchor, isOwnerDefault, apply, "", rescan: false, scene: selection.Value, stepped: true);
                    return;
                }

                if (selection.Value == ScenesBackValue)
                {
                    ShowGameObjectPicker(anchor, isOwnerDefault, apply, "", rescan: false, scene: null, stepped: true);
                    return;
                }

                apply(selection.Value);

                // The row's own text field would pick the new address up through its live-value refresher, but
                // a field that was reading a GameObject variable writes that variable instead of itself, which
                // every other row reading the same variable now shows too.
                RebuildContent(_cachedFsm, _cachedStateName);
            }, filter, force: stepped);

        PositionRowPicker(anchor);
    }

    // The object picker's row list for whichever step it is showing - the scene list, one scene's objects
    // behind a row back out of it, or every catalogued object when a search is running. The two fixed rows
    // (clear the field, and for an FsmOwnerDefault parameter put it back on the FSM's own object) belong to
    // the steps that aren't inside a scene, so they stay reachable without having picked one. Cached - see
    // _gameObjectPickerEntries.
    private List<(string DisplayName, string Value)> GameObjectPickerEntries(bool isOwnerDefault, string? scene, bool searching)
    {
        if (_gameObjectPickerEntries != null
            && _gameObjectPickerEntriesRevision == _gameObjectCatalog.Revision
            && _gameObjectPickerEntriesViewOptionsRevision == _viewOptions.Revision
            && _gameObjectPickerEntriesOwnerDefault == isOwnerDefault
            && _gameObjectPickerEntriesScene == scene
            && _gameObjectPickerEntriesSearching == searching)
        {
            return _gameObjectPickerEntries;
        }

        List<(string DisplayName, string Value)> entries;
        if (scene != null)
        {
            entries = ApplyFullObjectPathOption(_gameObjectCatalog.EntriesInScene(scene), keepSceneBucket: false);
            entries.Insert(0, (ScenesBackLabel, ScenesBackValue));
        }
        else
        {
            List<(string DisplayName, string Value)> objects = searching
                ? ApplyFullObjectPathOption(_gameObjectCatalog.Entries, keepSceneBucket: true)
                : SceneBucketRows();

            entries = new List<(string DisplayName, string Value)>(objects.Count + 2);
            if (isOwnerDefault)
            {
                entries.Add((FsmGameObjectPath.UseOwnerLabel, FsmGameObjectPath.UseOwnerValue));
            }

            entries.Add((NoGameObjectPickerLabel, ""));
            entries.AddRange(objects);
        }

        _gameObjectPickerEntries = entries;
        _gameObjectPickerEntriesRevision = _gameObjectCatalog.Revision;
        _gameObjectPickerEntriesViewOptionsRevision = _viewOptions.Revision;
        _gameObjectPickerEntriesOwnerDefault = isOwnerDefault;
        _gameObjectPickerEntriesScene = scene;
        _gameObjectPickerEntriesSearching = searching;
        return entries;
    }

    // The Full Object Path toggle applied to a picker row list, in place - the catalog itself always stores
    // the whole path as Value, and always computes DisplayName off that same whole path (see
    // FsmGameObjectCatalog.EntriesInScene and .Entries), so it's this call site's job to shorten the label
    // back down when the toggle is off, the same as the value box does (see AddGameObjectValueRow).
    //
    // keepSceneBucket is true only for a cross-scene search's own rows: those already carry their scene
    // bucket in front of the path for the reason ShowGameObjectPicker's own comment gives (it's the one bit
    // of an address the player doesn't already know at that step), and shortening away the path still
    // shouldn't shorten away that. A within-scene list never had a bucket on its rows in the first place.
    private List<(string DisplayName, string Value)> ApplyFullObjectPathOption(List<(string DisplayName, string Value)> entries, bool keepSceneBucket)
    {
        if (_viewOptions.ShowFullObjectPath)
        {
            return entries;
        }

        // Built as a new list rather than shortened in place: EntriesInScene hands back a fresh list every
        // call, but Entries hands back the catalog's own cached list (see FsmGameObjectCatalog.Entries) -
        // overwriting that one's labels here would still be showing leaf names after the toggle was turned
        // back on, until the next rescan happened to rebuild it.
        var shortened = new List<(string DisplayName, string Value)>(entries.Count);
        foreach ((string _, string value) in entries)
        {
            string leaf = FsmGameObjectPath.LeafName(value);
            string display = keepSceneBucket ? FsmGameObjectPath.SceneBucketOf(value) + ":" + leaf : leaf;
            shortened.Add((display, value));
        }

        return shortened;
    }

    // The scene step's own rows: a scene is picked by name, so its label is its value.
    private List<(string DisplayName, string Value)> SceneBucketRows()
    {
        List<string> buckets = _gameObjectCatalog.SceneBuckets;
        var rows = new List<(string DisplayName, string Value)>(buckets.Count);
        foreach (string bucket in buckets)
        {
            rows.Add((bucket, bucket));
        }

        return rows;
    }

    // ---------------- Events tab (no per-event "value" - clicking a row instead requests the graph
    // overlay highlight every state whose action sends it, see AddEventRow) ----------------

    private void BuildEventsRows(CanvasPanel content, RowCursor cursor, string fsmKey, FsmInfo fsm)
    {
        // Every event FsmMaster added to this FSM - whether declared on its own (CommitAddEvent) or
        // declared as part of installing a global transition (CommitAddGlobalEvent's older path) - is
        // already in the FSM's own event list by the time this runs, so the list below covers both. Only
        // the delete button distinguishes them, since an added event is the only kind that can be deleted.
        List<GlobalEventAddition> globalAdditions = _editManager.GetActiveEditSet(fsmKey)?.GlobalEventAdditions ?? new List<GlobalEventAddition>();

        if (fsm.Fsm.Events.Length == 0 && globalAdditions.Count == 0)
        {
            return;
        }

        CanvasSectionBlock block = BeginBlock(content, cursor);

        AddSectionHeaderRow(content, cursor, "Events", RowIndent);

        var listed = new HashSet<string>();
        foreach (FsmEvent fsmEvent in fsm.Fsm.Events)
        {
            if (fsmEvent != null && listed.Add(fsmEvent.Name))
            {
                AddEventRow(content, cursor, fsmEvent.Name, fsmKey, IsRemovableEvent(fsmKey, fsmEvent.Name, globalAdditions));
            }
        }

        // A global event added for a name the FSM had no declaration to extend (it already declared it, or
        // the declaration didn't take) has no row above - it's still an addition of FsmMaster's and still
        // needs somewhere to be deleted from.
        foreach (GlobalEventAddition addition in globalAdditions)
        {
            if (listed.Add(addition.EventName))
            {
                AddEventRow(content, cursor, addition.EventName, fsmKey, isAdded: true);
            }
        }

        EndBlock(block, cursor);
    }

    // Whether this event exists only because FsmMaster put it there, by either route - a declared event
    // (Events tab add box) or a global transition installed for a name the FSM never listed.
    private bool IsRemovableEvent(string fsmKey, string eventName, List<GlobalEventAddition> globalAdditions) =>
        _editManager.IsAddedEvent(fsmKey, eventName) || globalAdditions.Exists(a => a.EventName == eventName);

    // Toggled reflects _cachedHighlightedEventName (set from FsmTabState.HighlightedEventName via
    // Refresh) rather than tracking its own click state - clicking just reports the click
    // (PendingEventHighlightToggle); the loader's Update loop decides whether that's a new highlight or
    // a toggle-off and writes the result back onto the active tab, which the next Refresh().
    //
    // Dragging a row onto a state in the graph makes the event global, leading to that state - see
    // EndEventRowDrag. That gesture is why adding an event no longer installs a global transition of its
    // own: which state should answer an event is a question the graph can be pointed at directly.
    private void AddEventRow(CanvasPanel content, RowCursor cursor, string eventName, string fsmKey, bool isAdded)
    {
        float available = Mathf.Max(0f, _scrollView.Size.x - FieldIndent - BlockRightGap);

        // Only an added event can be deleted - an original one is disabled from the graph instead (right-
        // click its transition), which stays revertible where a delete wouldn't be.
        if (isAdded)
        {
            available = Mathf.Max(0f, available - CloseButtonSize - SeqRowGap);

            CanvasButton deleteButton = content.Add(new CanvasButton($"Row{cursor.Count++}", _ui));
            deleteButton.NormalTint = _ui.DestructiveColor;
            deleteButton.ToggledTint = _ui.DestructiveColor;
            deleteButton.Tint = _ui.DestructiveColor;
            deleteButton.Text.Text = "x";
            deleteButton.Text.Color = Color.white;
            deleteButton.LocalPosition = new Vector2(FieldIndent + available + SeqRowGap, cursor.Y);
            deleteButton.Size = new Vector2(CloseButtonSize, RowHeight);
            deleteButton.Build();
            deleteButton.OnClicked += () =>
            {
                // An event declared here takes its own global transition (if it ever got one) with it -
                // RemoveEvent handles that ordering; an event that only ever existed as a global
                // transition has no declaration of FsmMaster's to remove and goes the other way.
                if (_editManager.IsAddedEvent(fsmKey, eventName))
                {
                    _editManager.RemoveEvent(fsmKey, eventName);
                    _showStatus("Event Removed", _ui.SuccessColor);
                }
                else
                {
                    _editManager.RemoveGlobalEvent(fsmKey, eventName);
                    _showStatus("Global Event Removed", _ui.SuccessColor);
                }

                RebuildContent(_cachedFsm, _cachedStateName);
            };
        }

        CanvasButton row = content.Add(new CanvasButton($"Row{cursor.Count++}", _ui));
        row.Text.Text = eventName;
        row.Text.Alignment = TextAnchor.MiddleLeft;
        row.Text.Overflow = HorizontalWrapMode.Overflow;
        row.LocalPosition = new Vector2(FieldIndent, cursor.Y);
        row.Size = new Vector2(available, RowHeight);

        // Green rather than CanvasButton's default toggled blue - the same green a matched state's body
        // pulses to on the graph, the action block below pulses to, and a search-opened tab's own button
        // pulses to, so a search reads as one indicator everywhere it shows up rather than three.
        row.ToggledTint = _ui.SearchHighlightColor;
        row.Toggled = eventName == _cachedHighlightedEventName;
        row.Build();
        row.OnClicked += () => PendingEventHighlightToggle = eventName;

        // Wired after Build for the same reason the Add box's own insert-drag is (see this panel's Build
        // override) - AddEventTrigger needs the row's GameObject to exist. A drag that never leaves the
        // row simply ends nowhere and leaves the click above to fire as usual.
        row.AddEventTrigger(EventTriggerType.BeginDrag, e => BeginEventRowDrag(eventName, e));
        row.AddEventTrigger(EventTriggerType.Drag, MoveDragGhost);
        row.AddEventTrigger(EventTriggerType.EndDrag, e => EndEventRowDrag(fsmKey, e));

        cursor.Y += RowHeight;
    }

    // ---- Events tab drag-onto-a-state (makes an event global, leading to the state it's dropped on) ----

    private void BeginEventRowDrag(string eventName, PointerEventData e)
    {
        _eventRowDragName = eventName;
        ShowDragGhost(eventName, e);
    }

    // The graph is drawn in legacy IMGUI, not in this uGUI tree, so the drop target can't be hit-tested
    // with CanvasNode.IsPointOver the way the Sequencer tab's own drops are - the graph owns that answer
    // (see FsmGraphOverlay.TryResolveStateAtScreenPoint), which whoever built both this panel and the
    // overlay wires up. Without that hook the gesture simply does nothing.
    private void EndEventRowDrag(string fsmKey, PointerEventData e)
    {
        string? eventName = _eventRowDragName;
        _eventRowDragName = null;
        _dragGhost.ActiveSelf = false;

        if (eventName == null || ResolveGraphStateAtScreenPoint == null)
        {
            return;
        }

        // Same top-left conversion MoveDragGhost does - PointerEventData is in Unity's bottom-left screen
        // space, and every graph layout rect is in IMGUI's top-left one.
        string? stateName = ResolveGraphStateAtScreenPoint(fsmKey, new Vector2(e.position.x, Screen.height - e.position.y));
        if (stateName == null)
        {
            return;
        }

        if (!_editManager.AddGlobalEvent(fsmKey, eventName, stateName, out string failureReason))
        {
            _showStatus(failureReason, _ui.ErrorColor);
            return;
        }

        _showStatus($"Global Event Added -> {stateName}", _ui.SuccessColor);
        RebuildContent(_cachedFsm, _cachedStateName);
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

        // Editable like the scalar groups above, just not as a typed-in value: a GameObject variable holds a
        // reference, so its row shows the object's address and offers the loaded-object picker (see
        // AddNamedVariableRow's own object branch). It's the one reference-typed variable that can be
        // repointed at all, since an address is something this panel can offer a real choice of.
        AddNamedVariableGroup(content, cursor, fsmKey, "GameObject", variables.GameObjectVariables);

        // The remaining reference/collection-typed variables stay outside
        // FsmEditManager.SupportedVariableTypes (see FsmEditManager.ApplyVariableOverride) - always
        // read-only, own bespoke display untouched.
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

    // FsmArray stores every element as a boxed value keyed by its own ElementType, not as a per-element
    // NamedVariable - every element type a whole variable of the same type can be edited as is editable
    // here too, in the same string form (see FsmEditManager.SupportedArrayElementTypes); an array of
    // anything else keeps the single-row joined-string read-only display.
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

            void ApplyElementText(string text)
            {
                try
                {
                    _editManager.SetVariableArrayElement(fsmKey, variableName, capturedIndex, text);
                }
                catch (Exception e)
                {
                    _logger.LogWarning($"[FsmMaster] Failed to set '{variableName}[{capturedIndex}]': {e.Message}");
                }
            }

            if (array.ElementType == VariableType.Bool)
            {
                AddBoolRow(content, cursor, elementLabel, () => Convert.ToBoolean(array.Get(capturedIndex)), dotIndent,
                    newValue => ApplyElementText(newValue.ToString(CultureInfo.InvariantCulture)));
                continue;
            }

            string formatted = FsmEditManager.FormatArrayElement(array.ElementType, element);
            string ReadCurrentElementText() =>
                capturedIndex < array.Length ? FsmEditManager.FormatArrayElement(array.ElementType, array.Get(capturedIndex)) : formatted;

            // Every element of a GameObject-typed array is its own object reference, shown and picked
            // exactly like a GameObject variable's own row - an address is not something to be expected to
            // type out. No variable-reference reserve for the same reason a variable row has none: an
            // element of a variable doesn't reference another variable.
            if (array.ElementType == VariableType.GameObject)
            {
                AddGameObjectValueRow(content, cursor, elementLabel, null, dotIndent, isOwnerDefault: false, variableReserve: 0f,
                    ReadCurrentElementText, ApplyElementText, () => false);
                continue;
            }

            Color valueColor = ValueColorFor(element);
            AddTextFieldRow(content, cursor, elementLabel, ReadCurrentElementText, valueColor, dotIndent, text =>
            {
                ApplyElementText(text);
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

        AddVariableTypeHeaderRow(content, cursor, fsmKey, typeName);

        foreach (T variable in items)
        {
            AddNamedVariableRow(content, cursor, fsmKey, variable);
        }

        EndBlock(block, cursor);
    }

    // A variable type block's header, with a green "+" on its right edge that declares another variable of
    // that type - the mirror of each added variable row's own red "x" (see AddAddedVariableRowChrome), same
    // pairing the Actions tab already uses. Types FsmEditManager can't declare from a type choice alone (see
    // its AddableVariableTypes) get the plain header every other section has: no button rather than one that
    // would only ever report why it can't work.
    private void AddVariableTypeHeaderRow(CanvasPanel content, RowCursor cursor, string fsmKey, string typeName)
    {
        if (!FsmEditManager.IsAddableVariableType(typeName))
        {
            AddSectionHeaderRow(content, cursor, typeName, RowIndent);
            return;
        }

        float gap = UICommon.ScaleWidth(4f);
        float available = Mathf.Max(0f, _scrollView.Size.x - RowIndent - BlockRightGap);
        float rowY = cursor.Y;

        CanvasButton addButton = content.Add(new CanvasButton($"Row{cursor.Count++}", _ui));
        addButton.NormalTint = _ui.ConstructiveColor;
        addButton.ToggledTint = _ui.ConstructiveColor;
        addButton.Tint = _ui.ConstructiveColor;
        addButton.Text.Text = "+";
        addButton.Text.Color = Color.white;
        addButton.LocalPosition = new Vector2(RowIndent + available - CloseButtonSize, rowY);
        addButton.Size = new Vector2(CloseButtonSize, HeaderRowHeight);
        addButton.Build();
        addButton.OnClicked += () => CommitAddVariableOfType(fsmKey, typeName);

        // Advances the cursor itself, so it goes last - the button above is placed at the row's own captured
        // top instead.
        AddSectionHeaderRow(content, cursor, typeName, RowIndent, rightReserve: CloseButtonSize + gap);
    }

    private void AddNamedVariableRow(CanvasPanel content, RowCursor cursor, string fsmKey, NamedVariable variable)
    {
        string variableName = variable.Name;

        // Only a variable FsmMaster declared itself can be renamed or deleted - an original one is edited by
        // value only (see FsmEditManager.RenameVariable/RemoveVariable for why). Captured before the rows
        // below are built, since both the name column's contents and the label they're given depend on it.
        bool isAdded = _editManager.IsAddedVariable(fsmKey, variableName);
        float rowY = cursor.Y;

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

        // An added variable's name column is an editable field plus a delete button rather than a label, so
        // the row helpers below are handed a blank label and leave that column to it.
        string rowLabel = variableName;
        if (isAdded)
        {
            AddAddedVariableRowChrome(content, cursor, dotIndent, rowY, fsmKey, variableName);
            rowLabel = "";
        }

        // TryFormatValue is also the editability gate here - every type this method is ever called for
        // (see AddNamedVariableGroup's call sites above) is in FsmEditManager.SupportedVariableTypes,
        // so this always succeeds in practice; kept as a real check (not asserted) so this stays correct
        // if a caller is ever added for a type outside that set.
        if (!FsmEditManager.TryFormatValue(variable, out string formatted))
        {
            AddReadOnlyRow(content, cursor, rowLabel, () => FsmEditManager.TryFormatValue(variable, out string current) ? current : formatted, _ui.ReadOnlyColor, dotIndent);
            return;
        }

        string variableType = variable.VariableType.ToString();
        string ReadCurrentVariableText() => FsmEditManager.TryFormatValue(variable, out string current) ? current : formatted;

        void ApplyVariableText(string text)
        {
            try
            {
                _editManager.SetVariable(fsmKey, variableName, variableType, text);
            }
            catch (Exception e)
            {
                _logger.LogWarning($"[FsmMaster] Failed to set variable '{variableName}': {e.Message}");
            }
        }

        // A GameObject variable holds a reference rather than a value, so it gets the loaded-object picker
        // instead of a bare text box - the same row every GameObject-holding action field gets. No
        // variable-reference reserve to leave room for: a variable doesn't reference another variable.
        if (variable is FsmGameObject)
        {
            AddGameObjectValueRow(content, cursor, rowLabel, null, dotIndent, isOwnerDefault: false, variableReserve: 0f,
                ReadCurrentVariableText, ApplyVariableText, () => false);
            return;
        }

        if (IsBoolLike(variable))
        {
            AddBoolRow(content, cursor, rowLabel, () => ToBool(variable), dotIndent,
                newValue => ApplyVariableText(newValue.ToString(CultureInfo.InvariantCulture)));
            return;
        }

        Color valueColor = ValueColorFor(variable);
        AddTextFieldRow(content, cursor, rowLabel, ReadCurrentVariableText, valueColor, dotIndent, text =>
        {
            ApplyVariableText(text);
            return ReadCurrentVariableText();
        });
    }

    // The name column of a row for a variable FsmMaster declared itself: an editable name field and a red
    // "x" that deletes the variable, both drawn inside exactly the stretch of row a plain name label would
    // have taken (see ComputeColumns' label column), so the value column lines up with every other row's
    // regardless of which rows are added ones. Positioned from the row's own captured top rather than
    // cursor.Y, since the row helper this shares a line with is what advances the cursor.
    private void AddAddedVariableRowChrome(CanvasPanel content, RowCursor cursor, float indent, float rowY, string fsmKey, string variableName)
    {
        (float labelWidth, _, _) = ComputeColumns(indent);
        float nameWidth = Mathf.Max(0f, labelWidth - CloseButtonSize - SeqRowGap);

        // Same box-behind-a-field pairing every editable value row uses (see AddTextFieldRow) - without it
        // the name would read as a label rather than as something that can be typed over.
        CanvasImage background = content.Add(new CanvasImage($"Row{cursor.Count++}", _ui) { Tint = _ui.ButtonNormal });
        background.LocalPosition = new Vector2(indent, rowY);
        background.Size = new Vector2(nameWidth, RowHeight);
        background.AddBorder(_ui.PanelBorder);
        background.Build();

        CanvasTextField nameField = content.Add(new CanvasTextField($"Row{cursor.Count++}", _ui));
        nameField.Text = variableName;
        nameField.Color = _ui.TextColor;
        nameField.Overflow = HorizontalWrapMode.Overflow;
        nameField.LocalPosition = new Vector2(indent + ValueBoxInset, rowY);
        nameField.Size = new Vector2(Mathf.Max(0f, nameWidth - ValueBoxInset * 2f), RowHeight);
        nameField.Build();
        nameField.OnSubmit += text =>
        {
            string newName = text.Trim();
            if (newName == variableName)
            {
                nameField.Text = variableName;
                return;
            }

            if (!_editManager.RenameVariable(fsmKey, variableName, newName, out string failureReason))
            {
                // Plain Text setter, not UpdateDefaultText, for the reason given in AddTextFieldRow - and
                // put back rather than left as typed, so a rejected name doesn't read as having stuck.
                _showStatus(failureReason, _ui.ErrorColor);
                nameField.Text = variableName;
                return;
            }

            // Watching a variable is keyed by name (see FsmVariableTracker), so a rename has to carry the
            // entry across or the monitor would sit waiting on a name nothing declares any more.
            if (_tracker.IsVariableTracked(fsmKey, variableName))
            {
                _tracker.UntrackVariable(fsmKey, variableName);
                _tracker.TrackVariable(fsmKey, newName);
            }

            _showStatus("Variable Renamed", _ui.SuccessColor);
            RebuildContent(_cachedFsm, _cachedStateName);
        };

        CanvasButton deleteButton = content.Add(new CanvasButton($"Row{cursor.Count++}", _ui));
        deleteButton.NormalTint = _ui.DestructiveColor;
        deleteButton.ToggledTint = _ui.DestructiveColor;
        deleteButton.Tint = _ui.DestructiveColor;
        deleteButton.Text.Text = "x";
        deleteButton.Text.Color = Color.white;
        deleteButton.LocalPosition = new Vector2(indent + nameWidth + SeqRowGap, rowY);
        deleteButton.Size = new Vector2(CloseButtonSize, RowHeight);
        deleteButton.Build();
        deleteButton.OnClicked += () =>
        {
            // Untracked first: the tracker resolves a watched variable by name on every poll, and this is
            // about to make that name unresolvable.
            if (_tracker.IsVariableTracked(fsmKey, variableName))
            {
                _tracker.UntrackVariable(fsmKey, variableName);
            }

            _editManager.RemoveVariable(fsmKey, variableName);
            _showStatus("Variable Removed", _ui.SuccessColor);
            RebuildContent(_cachedFsm, _cachedStateName);
        };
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

        string fsmKey = _cachedFsm.FsmKey;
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

    // ---- "Add Event" box ----

    // Declares the typed event on the FSM, with nothing wired to it - it can then be picked for any
    // action's event field, or dragged onto a state to make it a global event leading there (see
    // EndEventRowDrag). No state needs to be selected for this, unlike the global transition this box used
    // to install. The name is taken verbatim (minus surrounding whitespace) rather than matched against an
    // existing-events list: the whole point is naming an event this FSM doesn't have yet, which very often
    // is one another FSM already sends.
    private void CommitAddEvent()
    {
        if (_cachedFsm?.Component == null)
        {
            _showStatus("No Live Fsm Selected", _ui.ErrorColor);
            return;
        }

        string fsmKey = _cachedFsm.FsmKey;
        if (!_editManager.AddEvent(fsmKey, _addEventNameField.LiveText, out string failureReason))
        {
            _showStatus(failureReason, _ui.ErrorColor);
            return;
        }

        _showStatus("Event Added", _ui.SuccessColor);
        _addEventNameField.Text = "";

        RebuildContent(_cachedFsm, _cachedStateName);
    }

    // ---- "Add Variable" box ----

    // Declares a variable of the box's currently-picked type, named by whatever was typed into the box - or,
    // with the name left blank, by the same generated name a type block's own "+" would have used, so the
    // box works as a one-click "give me another one of these" too. Names are free-form: unlike an event, a
    // variable name is only ever resolved against this FSM's own variables, so there's nothing to match it
    // against beyond the collision check FsmEditManager.AddVariable already does.
    private void CommitAddVariable()
    {
        if (_cachedFsm?.Component == null)
        {
            _showStatus("No Live Fsm Selected", _ui.ErrorColor);
            return;
        }

        string fsmKey = _cachedFsm.FsmKey;
        string typedName = _addVariableNameField.LiveText;
        string variableName = typedName.Trim().Length > 0 ? typedName : _editManager.MakeAddedVariableName(fsmKey, _addVariableTypeName);

        if (!_editManager.AddVariable(fsmKey, _addVariableTypeName, variableName, out string failureReason))
        {
            _showStatus(failureReason, _ui.ErrorColor);
            return;
        }

        _showStatus($"{_addVariableTypeName} Variable Added", _ui.SuccessColor);
        _addVariableNameField.Text = "";
        _addVariableTypePicker.Hide();

        RebuildContent(_cachedFsm, _cachedStateName);
    }

    // The per-type "+" on a variable type block's own header (see AddVariableTypeHeaderRow) - same edit as
    // the add box above, with the type taken from the block that was clicked and the name generated, since
    // there's nowhere on a header row to type one. It can be renamed in place afterwards, which is the point
    // of the name field on every added variable's row (see AddAddedVariableRowChrome).
    private void CommitAddVariableOfType(string fsmKey, string variableTypeName)
    {
        string variableName = _editManager.MakeAddedVariableName(fsmKey, variableTypeName);
        if (!_editManager.AddVariable(fsmKey, variableTypeName, variableName, out string failureReason))
        {
            _showStatus(failureReason, _ui.ErrorColor);
            return;
        }

        _showStatus($"{variableTypeName} Variable Added", _ui.SuccessColor);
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

            // Same reasoning as the arrow button's own reposition call: a filter narrowing/widening the
            // match count changes the popup's Size, which the flip decision depends on.
            _addActionPicker.PositionRelativeTo(0f, _addActionBox.LocalPosition.y, _addActionBox.Size.y, 2f);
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
        _actionInsertFsmKey = _cachedFsm.FsmKey;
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

        // An object reference reads as its address (see FsmGameObjectPath), which is text, not a number -
        // and a GameObject-typed slot holding nothing is null, which only its declared type could tell apart
        // from any other unset value, so the slot type is asked as well as the value.
        if (value is FsmGameObject or FsmOwnerDefault || unwrapped is GameObject)
        {
            return _ui.StringValueColor;
        }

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
        // The label column is a column position, not a clip - names are drawn in Overflow mode, so this
        // fraction only decides where the value column starts. Kept a little under half the row so short
        // field names (the common case) don't sit a whole empty column away from their own value, while
        // still leaving the longest names room before they run under the value box drawn over them.
        float available = Mathf.Max(0f, _scrollView.Size.x - indent - BlockRightGap);
        float labelWidth = available * 0.44f;
        float valueX = indent + labelWidth + UICommon.ScaleWidth(4);
        float valueWidth = Mathf.Max(0f, _scrollView.Size.x - BlockRightGap - valueX);
        return (labelWidth, valueX, valueWidth);
    }

    // How wide a compact "[N]" bracketed box needs to be for a value with this many digits - used for the
    // array length control (see AddArrayLengthRow), which sits right after the array's own name instead of
    // out at ComputeColumns' fixed value column the way every other row's box does.
    private const float CompactBracketBaseWidthDesign = 26f;
    private const float CompactBracketDigitWidthDesign = 7f;

    private static float CompactBracketWidth(int digitCount)
    {
        int extraDigits = Mathf.Max(0, digitCount - 1);
        return UICommon.ScaleWidth(CompactBracketBaseWidthDesign + extraDigits * CompactBracketDigitWidthDesign);
    }

    // Where a value goes when it doesn't fit the value column beside its own field name: onto its own
    // line(s) directly below that name, indented past it, with the panel's whole remaining width to wrap
    // into instead of the ~half of it ComputeColumns leaves a value. A long string, a joined array or a
    // component/asset path is unreadable clipped to that column, and the alternative - letting it run on
    // in Overflow mode - draws it straight over the label of whatever row sits to the right/below.
    //
    // The field name itself does not move, and neither does the variable-reference tag/arrow drawn at the
    // right end of that name's row (see AddVariableReferenceOverlay) - only the value drops, which is also
    // why these lines take the column's full width rather than reserving a strip at their own right end.
    private (float X, float Width) StackedValueColumn(float indent)
    {
        float x = indent + StackedValueIndent;
        return (x, Mathf.Max(0f, _scrollView.Size.x - BlockRightGap - x));
    }

    // Records the value column a row helper laid its row out against, for the caller that decorates the row
    // afterwards - see ValueBoxPlacement.
    private static void SetPlacement(ValueBoxPlacement? placement, float x, float y, float width)
    {
        if (placement == null)
        {
            return;
        }

        placement.X = x;
        placement.Y = y;
        placement.Width = width;
    }

    // Whether a value's text needs that treatment. Measured off the Text component the row has already
    // built for it: Unity computes preferredWidth from an unconstrained layout regardless of the
    // component's own wrap mode, so this is the width the value would want on one line, against the width
    // it actually has. Decided once per rebuild rather than every frame - a row's height would otherwise
    // change under the layout that positioned it (and under a drag reorder's captured rest positions)
    // whenever a live value happened to cross the threshold.
    //
    // A column with no width at all is the one case that stays inline: it means this panel has been laid
    // out against a zero Screen width (which has been observed on the frame the UI is first built - see the
    // design-constants comment at the top of this file), and wrapping into an equally widthless column
    // below would only turn every value into a column of single characters until the real layout arrives.
    private static bool ValueOverflowsColumn(Text? measured, float availableWidth) =>
        measured != null && availableWidth > 0f && measured.preferredWidth > availableWidth;

    // Total height a stacked value's own lines need, wrapped at the width it's just been given. Read back
    // off the Text component rather than estimated from a character count: Unity wraps on word boundaries,
    // so the line count isn't a division. preferredHeight measures against the component's current rect
    // width, so the caller must have assigned the stacked width before calling this.
    //
    // Rounded up to a whole number of rows so a stacked value still lands on the same row grid every other
    // row uses, which also leaves the wrapped block a little vertical air at both ends (its text stays
    // vertically centered in whatever height it gets).
    private static float StackedValueHeight(Text? measured)
    {
        float wrapped = measured?.preferredHeight ?? 0f;
        return Mathf.Max(RowHeight, Mathf.Ceil(wrapped / RowHeight) * RowHeight);
    }

    // Keeps a stacked value honest as its text changes under it: unlike an inline value - which is free to
    // grow, since its row's height doesn't depend on it - a stacked one that outgrows the lines this
    // rebuild sized it for would draw over the rows below (CanvasText overflows vertically), so ask for a
    // rebuild instead. Grow-only: a value that got *shorter* just leaves a blank line until the next
    // rebuild, which is a far better trade than re-laying out the whole tab on every frame a ticking value
    // happens to shed a digit.
    //
    // Held off while the user is in the middle of something a rebuild would interrupt - typing in a field
    // (which the rebuild would destroy mid-edit), a reorder drag (whose captured rest positions the rebuild
    // would invalidate), or a variable picker (which RebuildContent closes outright). A value one line too
    // tall for a moment longer is not worth any of those.
    private void TrackStackedValueHeight(Text? measured, float allocatedHeight)
    {
        if (measured == null)
        {
            return;
        }

        _valueRefreshers.Add(() =>
        {
            if (CanvasTextField.AnyFieldFocused || _rowPicker.IsOpen || _actionDragSourceIndex >= 0)
            {
                return;
            }

            if (measured.preferredHeight > allocatedHeight)
            {
                _rebuildRequested = true;
            }
        });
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
    // without needing a full RebuildContent (see BuildActionsRows). rightReserve stops the title short of
    // the section's own right edge, for a header sharing its row with a button (see
    // AddVariableTypeHeaderRow); zero for every other caller, which spans the full width as before.
    private void AddSectionHeaderRow(CanvasPanel content, RowCursor cursor, string title, float indent, Func<Color>? colorProvider = null,
        float rightReserve = 0f)
    {
        CanvasText header = content.Add(new CanvasText($"Row{cursor.Count++}", _ui));
        header.Text = title;
        header.Font = _ui.HeaderFont;
        header.FontStyle = FontStyle.Bold;
        header.Color = colorProvider != null ? colorProvider() : _ui.TypeBadgeColor;
        header.Overflow = HorizontalWrapMode.Overflow;
        header.LocalPosition = new Vector2(indent, cursor.Y);
        header.Size = new Vector2(Mathf.Max(0f, _scrollView.Size.x - indent - BlockRightGap - rightReserve), HeaderRowHeight);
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
        RegisterTooltip(header, action.Tooltip);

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

    // Divider marking where an action's public parameters end and its private runtime fields begin. Runs
    // from the block's own row indent (unlike AddArraySeparatorRow's field-indented, array-scoped line) at
    // the label color those private rows themselves use, so it reads as introducing the group below it -
    // this is what tells the two apart now that private rows carry no per-row marker of their own.
    private void AddPrivateFieldSeparatorRow(CanvasPanel content, RowCursor cursor)
    {
        cursor.Y += PrivateFieldSeparatorGap;

        CanvasImage line = content.Add(new CanvasImage($"Row{cursor.Count++}", _ui));
        line.Tint = _ui.HiddenFieldLabelColor;
        line.LocalPosition = new Vector2(RowIndent, cursor.Y);
        line.Size = new Vector2(Mathf.Max(0f, _scrollView.Size.x - RowIndent - BlockRightGap), PrivateFieldSeparatorHeight);
        line.Build();

        cursor.Y += PrivateFieldSeparatorHeight + PrivateFieldSeparatorGap;
    }

    // An array's own name label, with its element count as an editable field in the value column (the
    // same input box every other editable row uses - see AddTextFieldRow) - the "Add new elements to
    // existing arrays" feature's entry point. Submitting a count grows or shrinks the array by the
    // difference; onSetLength is expected to call FsmEditManager's Add/RemoveVariableArrayElement(At) or
    // Add/RemoveActionFieldArrayElement(At) once per element of that difference and then RebuildContent -
    // changing the element count can't be reflected via a _valueRefreshers update alone the way an
    // in-place value edit can. Rebuilding from inside a submit handler is the same thing the Sequencer
    // block's loop-count field does (see SubmitLoopCount).
    private void AddArrayLengthRow(CanvasPanel content, RowCursor cursor, string label, Color labelColor, float indent, Func<int> readLength, Action<int> onSetLength, Func<bool>? isDisabled = null, string tooltip = "")
    {
        bool startsDisabled = isDisabled != null && isDisabled();
        Color textColor = startsDisabled ? _ui.ActionDisabledTextColor : labelColor;

        // Unlike every other row, the count field sits right after the array's own name - "name [N]" - rather
        // than out at ComputeColumns' fixed value column, so the two read as one line naming both the array
        // and how many elements it has. "[" is drawn as part of the name label itself (rather than a sibling
        // of its own) so its width is included for free when the label's own preferredWidth is measured below.
        string prefix = $"{label} [";
        CanvasText labelText = content.Add(new CanvasText($"Row{cursor.Count++}", _ui));
        labelText.Text = prefix;
        labelText.Color = textColor;
        labelText.Overflow = HorizontalWrapMode.Overflow;
        labelText.LocalPosition = new Vector2(indent, cursor.Y);
        labelText.Size = new Vector2(Mathf.Max(0f, _scrollView.Size.x - indent - BlockRightGap), RowHeight);
        labelText.Build();
        RegisterTooltip(labelText, tooltip);

        // preferredWidth is measured off the label's own font/text, independent of the (deliberately
        // oversized, Overflow-drawn) rect it was just built with - see CanvasText's own preferredWidth-based
        // horizontal-scrollbar tracking for the same technique.
        float prefixWidth = labelText.TextComponent != null ? labelText.TextComponent.preferredWidth : 0f;
        float valueX = indent + prefixWidth;
        float valueWidth = CompactBracketWidth(Mathf.Max(1, readLength().ToString(CultureInfo.InvariantCulture).Length));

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

        CanvasText closeBracket = content.Add(new CanvasText($"Row{cursor.Count++}", _ui));
        closeBracket.Text = "]";
        closeBracket.Color = textColor;
        closeBracket.Overflow = HorizontalWrapMode.Overflow;
        closeBracket.LocalPosition = new Vector2(valueX + valueWidth, cursor.Y);
        closeBracket.Size = new Vector2(UICommon.ScaleWidth(10f), RowHeight);
        closeBracket.Build();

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
                closeBracket.Color = disabled ? _ui.ActionDisabledTextColor : labelColor;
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
    private void AddReadOnlyRow(CanvasPanel content, RowCursor cursor, string label, Func<string> readValue, Color valueColor, float indent, Color? labelColor = null, Func<bool>? isDisabled = null, float valueReserve = 0f, string tooltip = "", ValueBoxPlacement? placement = null)
    {
        (float labelWidth, float valueX, float valueWidth) = ComputeColumns(indent);
        SetPlacement(placement, valueX, cursor.Y, valueWidth);

        CanvasText labelText = content.Add(new CanvasText($"Row{cursor.Count++}", _ui));
        labelText.Text = label;
        labelText.Color = isDisabled != null && isDisabled() ? _ui.ActionDisabledTextColor : (labelColor ?? _ui.TextColor);
        labelText.Overflow = HorizontalWrapMode.Overflow;
        labelText.LocalPosition = new Vector2(indent, cursor.Y);
        labelText.Size = new Vector2(labelWidth, RowHeight);
        labelText.Build();
        RegisterTooltip(labelText, tooltip);

        CanvasText valueText = content.Add(new CanvasText($"Row{cursor.Count++}", _ui));
        valueText.Text = readValue();
        valueText.Color = isDisabled != null && isDisabled() ? _ui.ActionDisabledTextColor : valueColor;
        valueText.Overflow = HorizontalWrapMode.Overflow;
        valueText.LocalPosition = new Vector2(valueX, cursor.Y);

        // valueReserve keeps the text clear of the variable-reference tag/arrow drawn over this same
        // stretch of row (see AddVariableReferenceOverlay); zero for every other caller.
        float inlineValueWidth = Mathf.Max(0f, valueWidth - valueReserve);
        valueText.Size = new Vector2(inlineValueWidth, RowHeight);
        valueText.Build();

        // Too long for that column - drop the whole value onto wrapped lines of its own below the label
        // (see StackedValueColumn) and grow this row by their height. The reserve above no longer applies:
        // the tag/arrow stay up on the label's row, so nothing is drawn over the lines the value moves to.
        float rowHeight = RowHeight;
        float stackedHeight = 0f;
        if (ValueOverflowsColumn(valueText.TextComponent, inlineValueWidth))
        {
            (float stackedX, float stackedWidth) = StackedValueColumn(indent);
            valueText.Overflow = HorizontalWrapMode.Wrap;
            valueText.LocalPosition = new Vector2(stackedX, cursor.Y + RowHeight);
            valueText.Size = new Vector2(stackedWidth, RowHeight);

            stackedHeight = StackedValueHeight(valueText.TextComponent);
            valueText.Size = new Vector2(stackedWidth, stackedHeight);
            rowHeight += stackedHeight;
        }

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

        // After the refresher that assigns the text, so it measures this frame's value, not last frame's.
        if (stackedHeight > 0f)
        {
            TrackStackedValueHeight(valueText.TextComponent, stackedHeight);
        }

        cursor.Y += rowHeight;
    }

    // readCurrent is re-invoked every frame (see _valueRefreshers), same reasoning as AddReadOnlyRow.
    // isDisabled: see AddReadOnlyRow's own comment - also greys the toggle button's background/text.
    // valueReserve: how much of the toggle's right end is overlaid by something else (the
    // variable-reference tag/arrow - see AddVariableReferenceOverlay). The button keeps its full width, so
    // that overlay still sits inside the one box, but its True/False label centers in the space left over
    // rather than in the whole box - centered on the box, the label drifts right under the tag and reads
    // as off-centre for the space it actually has. Zero for every other caller, which centers as before.
    private void AddBoolRow(CanvasPanel content, RowCursor cursor, string label, Func<bool> readCurrent, float indent, Action<bool> onToggle, Color? labelColor = null, Func<bool>? isDisabled = null, float valueReserve = 0f, string tooltip = "", ValueBoxPlacement? placement = null)
    {
        (float labelWidth, float valueX, float valueWidth) = ComputeColumns(indent);
        SetPlacement(placement, valueX, cursor.Y, valueWidth);

        CanvasText labelText = content.Add(new CanvasText($"Row{cursor.Count++}", _ui));
        labelText.Text = label;
        labelText.Color = isDisabled != null && isDisabled() ? _ui.ActionDisabledTextColor : (labelColor ?? _ui.TextColor);
        labelText.Overflow = HorizontalWrapMode.Overflow;
        labelText.LocalPosition = new Vector2(indent, cursor.Y);
        labelText.Size = new Vector2(labelWidth, RowHeight);
        labelText.Build();
        RegisterTooltip(labelText, tooltip);

        CanvasButton toggle = content.Add(new CanvasButton($"Row{cursor.Count++}", _ui));
        toggle.Toggled = readCurrent();
        toggle.Text.Text = toggle.Toggled.ToString();

        // Overflow, not CanvasText's default Wrap: CanvasText overflows vertically, so a narrow toggle whose
        // label wrapped onto a second line would spill over the rows above and below this one.
        toggle.Text.Overflow = HorizontalWrapMode.Overflow;
        toggle.LocalPosition = new Vector2(valueX, cursor.Y);
        toggle.Size = new Vector2(valueWidth, RowHeight);
        if (valueReserve > 0f)
        {
            toggle.LabelWidth = Mathf.Max(0f, valueWidth - valueReserve);
        }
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
    // comment - also greys the input box's background to look more deselected/inert. Returns the field it
    // built, for the one caller that needs to know whether the user is focused on it right now (see
    // AddActionFieldRow's variable-reference overlay); every other caller ignores it.
    private CanvasTextField AddTextFieldRow(CanvasPanel content, RowCursor cursor, string label, Func<string> readCurrent, Color valueColor, float indent, Func<string, string> onSubmit, Color? labelColor = null, Func<bool>? isDisabled = null, float valueReserve = 0f, string tooltip = "", ValueBoxPlacement? placement = null)
    {
        (float labelWidth, float valueX, float valueWidth) = ComputeColumns(indent);
        SetPlacement(placement, valueX, cursor.Y, valueWidth);

        CanvasText labelText = content.Add(new CanvasText($"Row{cursor.Count++}", _ui));
        labelText.Text = label;
        labelText.Color = isDisabled != null && isDisabled() ? _ui.ActionDisabledTextColor : (labelColor ?? _ui.TextColor);
        labelText.Overflow = HorizontalWrapMode.Overflow;
        labelText.LocalPosition = new Vector2(indent, cursor.Y);
        labelText.Size = new Vector2(labelWidth, RowHeight);
        labelText.Build();
        RegisterTooltip(labelText, tooltip);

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
        valueField.LocalPosition = new Vector2(valueX + ValueBoxInset, cursor.Y);

        // Narrower than the box it sits in by valueReserve, so the typed value stops short of the
        // variable-reference tag/arrow drawn over the right end of that same box (see
        // AddVariableReferenceOverlay) - the box itself stays full width, so both read as one field.
        // Zero for every other caller, which then fills the box as before.
        float inlineValueWidth = Mathf.Max(0f, valueWidth - ValueBoxInset * 2f - valueReserve);
        valueField.Size = new Vector2(inlineValueWidth, RowHeight);
        valueField.Build();
        valueField.OnSubmit += text =>
        {
            // Plain Text setter, not UpdateDefaultText - the field is still focused at this point
            // (InputField.onSubmit fires before onEndEdit), and UpdateDefaultText no-ops while focused.
            valueField.Text = onSubmit(text);
        };

        // Same drop-below-the-label treatment a read-only value gets when it doesn't fit its column (see
        // AddReadOnlyRow), box and all - the field stays fully editable there, just wrapped over as many
        // lines as its value needs and given the panel's whole width to use. MultiLine is what makes those
        // lines wrap rather than run off the right edge; Return still commits, so nothing about how this
        // row is edited changes.
        float rowHeight = RowHeight;
        float stackedHeight = 0f;
        if (ValueOverflowsColumn(valueField.TextComponent, inlineValueWidth))
        {
            (float stackedX, float stackedWidth) = StackedValueColumn(indent);
            float stackedTextWidth = Mathf.Max(0f, stackedWidth - ValueBoxInset * 2f);
            valueField.MultiLine = true;
            valueField.Overflow = HorizontalWrapMode.Wrap;
            valueField.LocalPosition = new Vector2(stackedX + ValueBoxInset, cursor.Y + RowHeight);
            valueField.Size = new Vector2(stackedTextWidth, RowHeight);

            stackedHeight = StackedValueHeight(valueField.TextComponent);
            valueField.Size = new Vector2(stackedTextWidth, stackedHeight);
            background.LocalPosition = new Vector2(stackedX, cursor.Y + RowHeight);
            background.Size = new Vector2(stackedWidth, stackedHeight);
            rowHeight += stackedHeight;
        }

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

        // After the refresher that assigns the text - see AddReadOnlyRow's own call.
        if (stackedHeight > 0f)
        {
            TrackStackedValueHeight(valueField.TextComponent, stackedHeight);
        }

        cursor.Y += rowHeight;
        return valueField;
    }
}
