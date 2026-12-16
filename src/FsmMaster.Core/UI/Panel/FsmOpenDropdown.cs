// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace FsmMaster;

// Scene -> Object -> FSM drill-down popup, anchored below the Open button - rebuilt fresh every time
// it's shown rather than kept in sync incrementally, since it's only open briefly. Reuses
// FsmDrilldownHierarchy for the actual scene/object/fsm grouping. Every row for the current level is
// still built up front rather than windowed/virtualized (unlike the old IMGUI list panel) -
// scene/object/fsm counts are small enough in practice that building them all is cheap - but the row
// list itself scrolls within a capped-height viewport (see RebuildRows) rather than growing this
// popup past whatever room is left inside the parent panel.
internal sealed class FsmOpenDropdown : CanvasPanel
{
    // Floor for the popup's width, wide enough to read a typical scene/object/FSM name on one line. The
    // popup is allowed to extend past the parent panel's own edges (see
    // FsmRightPanel.OpenDropdownScreenRect), so a panel narrower than this doesn't squeeze it - but a
    // panel wider than this does widen it, since the names being listed are long enough to be worth the
    // room whenever there is any (see UpdateWidth).
    private const float MinWidth = 340f;

    // Kept clear of the parent panel's right edge by the same inset the panel's own layout gives this
    // popup on the left (see FsmRightPanel's LocalPosition for it), so a widened popup sits centered in
    // the panel rather than flush against one side.
    private const float RightMargin = 10f;

    // Minimum height of a row. A row whose label wraps onto more than one line is measured and given
    // whatever height its lines actually need instead - see MeasureRowHeight.
    private const float RowHeight = 22f;
    private const float HeaderHeight = 22f;
    private const float SearchHeight = 22f;
    private const float FooterHeight = 22f;
    private const float BackButtonWidth = 70f;
    private const float ScrollbarWidth = 10f;
    private const float PageButtonWidth = 28f;

    // Gap left above the search box, between it and the header row - without it the box sat flush
    // against the header text with no breathing room.
    private const float SearchTopGap = 4f;

    // Left-edge inset for rows and the search box, matching ScrollbarWidth (the gutter already reserved
    // on the right - see rowsWidth below) so both sides of the popup carry the same-sized empty margin
    // instead of content snapping flush to the left while the right side had a much bigger gap from the
    // scrollbar gutter alone.
    private const float RowSideMargin = ScrollbarWidth;

    // Vertical breathing room added to a row's measured text height, so a wrapped label's lines don't sit
    // flush against the row's own top and bottom borders.
    private const float RowTextPadding = 6f;

    // Empty space left above the first row and below the last one inside the scrollable rows
    // container, so the list doesn't start/end flush against the search box above it or the popup's own
    // bottom border below it.
    private const float RowListPadding = 8f;

    // Some scene groups (e.g. hk1221's "Preprocessed" bucket - see FsmDrilldownHierarchy's own comment)
    // can run into the hundreds of objects - building/rendering every one of them as its own CanvasButton
    // at once was both slow and unusable to scroll through, unlike the small scene/object counts this
    // dropdown was originally designed around.
    private const int PageSize = 50;

    private enum Level
    {
        Scenes,
        Objects,
        Fsms,
    }

    private readonly UICommon _ui;
    private readonly FsmTabManager _tabManager;
    private readonly Func<FsmSnapshot?> _getSnapshot;
    private readonly CanvasButton _anchorButton;
    private readonly Action<string> _showStatus;

    private readonly CanvasImage _background;

    private readonly CanvasButton _backButton;
    private readonly CanvasText _headerText;
    private readonly CanvasImage _searchBackground;
    private readonly CanvasTextField _searchField;
    private readonly CanvasScrollView _rowsScrollView;
    private readonly CanvasScrollbar _rowsScrollbar;
    private readonly CanvasPanel _rowsContainer;
    private readonly CanvasVirtualRowList _rowList;

    // Throwaway empty label used only to measure how tall a row's text wraps to (see
    // CanvasText.MeasureWrappedHeight) - it never has any text of its own, so it renders nothing. It has
    // to be a real built label rather than a detached measurement helper because the wrapped height
    // depends on the font, font size and canvas scale the rows themselves are drawn with.
    private readonly CanvasText _rowMeasure;

    // The rows the current level/filter produced, and where in them this page starts. CanvasVirtualRowList
    // asks for a row's label and click by index as it rebinds its pooled widgets, so both have to outlive
    // the rebuild that produced them.
    private List<(string Label, Action OnClick)> _pageRows = new();
    private int _pageStart;

    private readonly CanvasButton _prevPageButton;
    private readonly CanvasButton _nextPageButton;
    private readonly CanvasText _pageLabelText;

    private float _width = MinWidth;
    private Level _level = Level.Scenes;
    private List<SceneGroup>? _sceneGroups;
    private int _selectedSceneIndex = -1;
    private int _selectedObjectIndex = -1;
    private int _pageIndex;
    private string _filter = "";
    private string _lastSearchText = "";

    public FsmOpenDropdown(UICommon ui, FsmTabManager tabManager, Func<FsmSnapshot?> getSnapshot, CanvasButton anchorButton, Action<string> showStatus)
        : base("OpenDropdown")
    {
        _ui = ui;
        _tabManager = tabManager;
        _getSnapshot = getSnapshot;
        _anchorButton = anchorButton;
        _showStatus = showStatus;
        ActiveSelf = false;
        Size = new Vector2(_width, HeaderHeight + SearchTopGap + SearchHeight + RowHeight);

        _background = Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.DropdownBackground });
        _background.AddBorder(ui.PanelBorder);

        _backButton = Add(new CanvasButton("Back", ui));
        ApplyRowTint(_backButton);
        _backButton.LocalPosition = Vector2.zero;
        _backButton.Size = new Vector2(BackButtonWidth, HeaderHeight);
        _backButton.Text.Text = "< Back";
        _backButton.OnClicked += GoBack;

        _headerText = Add(new CanvasText("Header", ui));
        _headerText.LocalPosition = new Vector2(BackButtonWidth + 4f, 0f);
        _headerText.Alignment = TextAnchor.MiddleLeft;
        _headerText.Overflow = HorizontalWrapMode.Overflow;

        // Same visible input-box background every other typeable field in this UI gets (see
        // FsmActiveStatePanel's own Add Action search field) - without one, the field renders as bare
        // text on the popup's own background and doesn't read as something you can click into.
        _searchBackground = Add(new CanvasImage("SearchBackground", ui) { Tint = ui.ButtonNormal });
        _searchBackground.AddBorder(ui.PanelBorder);
        _searchBackground.LocalPosition = new Vector2(RowSideMargin, HeaderHeight + SearchTopGap);

        _searchField = Add(new CanvasTextField("Search", ui));
        _searchField.LocalPosition = new Vector2(RowSideMargin + 4f, HeaderHeight + SearchTopGap);
        _searchField.Overflow = HorizontalWrapMode.Overflow;

        // Rows sit in a scrollable viewport rather than growing this panel's own Size without bound -
        // the popup is anchored inside FsmRightPanel, which the user can resize down to a small
        // MinPanelHeight, and a scene/object/FSM list can easily be taller than whatever room is left
        // below the anchor button (see the height clamp in RebuildRows). Width always reserves
        // ScrollbarWidth regardless of whether the scrollbar ends up visible, matching
        // FsmMonitorPanel/FsmActiveStatePanel's own scroll view + scrollbar pairing, rather than
        // reflowing row width whenever the row count crosses the overflow threshold.
        _rowsScrollView = Add(new CanvasScrollView("RowsScroll"));
        _rowsScrollView.LocalPosition = new Vector2(0f, HeaderHeight + SearchTopGap + SearchHeight);
        _rowsContainer = _rowsScrollView.SetContent(new CanvasPanel("Rows"));

        _rowsScrollbar = Add(new CanvasScrollbar("RowsScrollbar", ui) { ScrollView = _rowsScrollView });

        // Only the rows actually inside the viewport exist as widgets - a page of fifty CanvasButtons is
        // ~600 GameObjects, which is both a rebuild-time allocation spike (this list rebuilds on every
        // keystroke in the search box) and a standing per-frame cost for as long as the popup is open. See
        // CanvasVirtualRowList.
        // Rows wrap rather than overflowing: an object's label is a full hierarchy path and an FSM's is a
        // name plus its owner, either of which routinely runs past even a widened popup, and an
        // overflowing label just ran off the row's right edge and out of the popup entirely. Wrapping
        // means rows are no longer a uniform height, so the list is given a measurement callback to size
        // each one - see RowHeightAt.
        _rowMeasure = Add(new CanvasText("RowMeasure", ui));

        _rowList = new CanvasVirtualRowList(ui, _rowsScrollView, _rowsContainer, RowHeight, ApplyRowTint)
        {
            RowX = RowSideMargin,
            TopPadding = RowListPadding,
            BottomPadding = RowListPadding,
            WrapRowText = true,
            MeasureRowHeight = RowHeightAt,
        };

        // Only shown (ActiveSelf toggled in RebuildRows) when the current level's row count exceeds
        // PageSize - built once here like _backButton/_headerText rather than per RebuildRows, since
        // they're structural chrome, not data-driven rows.
        _prevPageButton = Add(new CanvasButton("PrevPage", ui));
        ApplyRowTint(_prevPageButton);
        _prevPageButton.Size = new Vector2(PageButtonWidth, FooterHeight);
        _prevPageButton.Text.Text = "<";
        _prevPageButton.OnClicked += () =>
        {
            _pageIndex = Mathf.Max(0, _pageIndex - 1);
            RebuildRows();
        };

        _nextPageButton = Add(new CanvasButton("NextPage", ui));
        ApplyRowTint(_nextPageButton);
        _nextPageButton.Size = new Vector2(PageButtonWidth, FooterHeight);
        _nextPageButton.Text.Text = ">";
        _nextPageButton.OnClicked += () =>
        {
            _pageIndex++;
            RebuildRows();
        };

        _pageLabelText = Add(new CanvasText("PageLabel", ui));
        _pageLabelText.Alignment = TextAnchor.MiddleCenter;
        _pageLabelText.Overflow = HorizontalWrapMode.Overflow;

        ApplyWidth();

        OnUpdate += CloseOnOutsideClick;
        // The panel this popup lives in is freely resizable, so the width it can occupy changes while it
        // is open, not just between opens - and a width change moves every row's wrap points, so it needs
        // the same full rebuild a filter change does rather than just a reflow.
        OnUpdate += () =>
        {
            if (ActiveSelf && UpdateWidth())
            {
                RebuildRows();
            }
        };
        // Mirrors FsmActiveStatePanel/FsmMonitorPanel's own pattern: the scrollbar can't decide its own
        // visibility (its OnUpdate only runs once already active - see CanvasScrollbar.ShouldBeVisible),
        // so the owning panel's OnUpdate (which always runs while the dropdown itself is shown) polls it
        // every frame instead.
        OnUpdate += () => _rowsScrollbar.ActiveSelf = _rowsScrollbar.ShouldBeVisible;
        // CanvasTextField has no "changed" event, only OnSubmit on Enter/click-away (see its own header
        // comment) - poll LiveText every frame instead, same as FsmActiveStatePanel's own Add Action
        // search field, so the list narrows live as the user types rather than only once they commit.
        OnUpdate += UpdateSearchFilter;
    }

    // Fills whatever width the parent panel has, down to MinWidth - the popup is anchored at a fixed
    // inset from the panel's left edge, so the room available to it is everything from there to the
    // panel's right edge less the matching inset. Returns whether the width actually changed, so a
    // caller polling this every frame only pays for a relayout when it did.
    private bool UpdateWidth()
    {
        float available = Parent != null ? Parent.Size.x - LocalPosition.x - RightMargin : MinWidth;
        float width = Mathf.Max(MinWidth, available);
        if (Mathf.Approximately(width, _width))
        {
            return false;
        }

        _width = width;
        ApplyWidth();
        return true;
    }

    // Pushes the current width into everything sized from it. The rows themselves are positioned per
    // rebuild (see RebuildRows), as are the footer's page controls; this covers the pieces that are
    // otherwise laid out once at construction.
    private void ApplyWidth()
    {
        float rowsWidth = _width - ScrollbarWidth;

        _headerText.Size = new Vector2(_width - BackButtonWidth - 8f, HeaderHeight);
        _searchBackground.Size = new Vector2(rowsWidth - RowSideMargin, SearchHeight);
        _searchField.Size = new Vector2(rowsWidth - RowSideMargin - 8f, SearchHeight);
        _pageLabelText.Size = new Vector2(rowsWidth - PageButtonWidth * 2f, FooterHeight);
        _rowList.RowWidth = rowsWidth - RowSideMargin;
    }

    // Height a row needs for its own label, wrapped into the current row width - a short name still gets
    // the plain RowHeight, a long one as many lines as it takes. Reads the same page-relative row the
    // list's label delegate does, so RebuildRows has to have settled _pageRows/_pageStart before handing
    // the list its new row count.
    private float RowHeightAt(int row)
    {
        float textHeight = _rowMeasure.MeasureWrappedHeight(RowLabelAt(row), _rowList.RowWidth);
        return Mathf.Max(RowHeight, textHeight + RowTextPadding);
    }

    private void UpdateSearchFilter()
    {
        if (!ActiveSelf)
        {
            return;
        }

        string text = _searchField.LiveText;
        if (text == _lastSearchText)
        {
            return;
        }

        _lastSearchText = text;
        _filter = text;
        _pageIndex = 0;
        RebuildRows();
    }

    // Every clickable block in this popup - the drill-down rows, the Back button and the page arrows -
    // shares one dark resting fill instead of the lighter ButtonNormal the rest of the panel's buttons
    // use. NormalTint has to be assigned before Tint: CanvasButton's constructor already set Tint from
    // ButtonNormal, so the second assignment is what actually darkens the button at rest.
    private void ApplyRowTint(CanvasButton button)
    {
        button.NormalTint = _ui.DropdownRowNormal;
        button.Tint = _ui.DropdownRowNormal;
    }

    public void Toggle()
    {
        if (ActiveSelf)
        {
            Hide();
        }
        else
        {
            Show();
        }
    }

    private void Show()
    {
        _level = Level.Scenes;
        _selectedSceneIndex = -1;
        _selectedObjectIndex = -1;
        _pageIndex = 0;
        ClearFilter();

        FsmSnapshot? snapshot = _getSnapshot();
        _sceneGroups = snapshot != null ? FsmDrilldownHierarchy.Build(snapshot) : new List<SceneGroup>();

        // Shown before the rows are built, not after: measuring how tall a row's text wraps to goes
        // through a label of this popup's own (see _rowMeasure), and a label that is not yet active in
        // the hierarchy hasn't resolved the Canvas whose scale that measurement is in. Nothing is drawn
        // in between - the rebuild below runs in this same frame, well before the canvas renders.
        ActiveSelf = true;
        RebuildRows();

        // uGUI/Canvas render (and raycast-hit) order follows sibling index within a shared parent -
        // this popup is already the last child added to FsmRightPanel (see its constructor), but
        // re-asserting SetAsLastSibling here on every open is a cheap, explicit guarantee that it
        // stays the topmost-rendered item even if a future change adds more siblings afterward.
        transform!.SetAsLastSibling();
    }

    private void Hide()
    {
        ActiveSelf = false;

        // The row widgets outlive a close now that they're pooled, so the one the pointer happened to be
        // over as it closed has to be told to drop its highlight - see CanvasVirtualRowList.ClearHover.
        _rowList.ClearHover();
    }

    // Polls raw Input rather than routing through EventSystem (matching CanvasScrollView/
    // CanvasHorizontalScrollStrip's own wheel polling) - excludes clicks on the anchor Open button
    // itself, since that click's own OnClicked handler (Toggle) already decides the resulting state;
    // without this exclusion the two could race within the same frame and flicker.
    private void CloseOnOutsideClick()
    {
        if (!ActiveSelf)
        {
            return;
        }

        if (Input.GetMouseButtonDown(0) && !IsMouseOver() && !_anchorButton.IsMouseOver())
        {
            Hide();
        }
    }

    // Clears the typed filter along with whatever it's currently narrowing (a level change, or reopening
    // the popup fresh) - a filter typed at one level has no meaning carried over to a different one.
    private void ClearFilter()
    {
        _filter = "";
        _lastSearchText = "";
        _searchField.Text = "";
    }

    private void GoBack()
    {
        _pageIndex = 0;
        ClearFilter();

        switch (_level)
        {
            case Level.Objects:
                _level = Level.Scenes;
                _selectedSceneIndex = -1;
                break;
            case Level.Fsms:
                _level = Level.Objects;
                _selectedObjectIndex = -1;
                break;
        }

        RebuildRows();
    }

    private void RebuildRows()
    {
        _backButton.ActiveSelf = _level != Level.Scenes;
        _headerText.Text = BuildHeaderText();

        UpdateWidth();
        float rowsWidth = _width - ScrollbarWidth;

        List<(string Label, Action OnClick)> allRows = BuildRowList();
        if (_filter.Length > 0)
        {
            allRows = allRows.FindAll(row => row.Label.IndexOf(_filter, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        int totalCount = allRows.Count;
        bool paginated = totalCount > PageSize;

        int pageCount = Mathf.Max(1, Mathf.CeilToInt(totalCount / (float)PageSize));
        _pageIndex = Mathf.Clamp(_pageIndex, 0, pageCount - 1);
        int startIndex = paginated ? _pageIndex * PageSize : 0;
        int endIndexExclusive = paginated ? Mathf.Min(startIndex + PageSize, totalCount) : totalCount;

        // Before SetRows, which measures each row's wrapped height off this same page slice.
        _pageRows = allRows;
        _pageStart = startIndex;
        _rowList.SetRows(endIndexExclusive - startIndex, RowLabelAt, InvokeRowAt);

        _rowsContainer.Size = new Vector2(rowsWidth, Mathf.Max(RowHeight, _rowList.ContentHeight));

        float footerHeight = paginated ? FooterHeight : 0f;

        // Caps the popup's own total height at whatever room is actually left below its anchor
        // position inside the parent panel (FsmRightPanel, which the user can freely resize down to a
        // small MinPanelHeight) - without this, a scene/object/FSM list long enough to need more room
        // than that just kept growing the popup straight past the panel's own bottom edge instead of
        // scrolling within it. Falls back to the unclamped natural height if this ever runs with no
        // parent yet (shouldn't happen in practice - FsmRightPanel always Add()s this before Show() can
        // run).
        float rowsTop = HeaderHeight + SearchTopGap + SearchHeight;
        float desiredHeight = rowsTop + _rowsContainer.Size.y + footerHeight;
        float maxHeight = Parent != null ? Mathf.Max(rowsTop + RowHeight + footerHeight, Parent.Size.y - LocalPosition.y) : desiredHeight;
        float totalHeight = Mathf.Min(desiredHeight, maxHeight);

        Size = new Vector2(_width, totalHeight);

        // Same reason as FsmFlatListPicker's own rebuild does this: IsBackground copies the parent's Size
        // only once, at Build() time, so a popup whose height changes per rebuild has to keep its
        // background/border in step by hand. The header and footer labels are bare text with no fill of
        // their own, so a stale background leaves them drawing over the panel content behind the popup.
        _background.Size = Size;

        float rowsViewportHeight = Mathf.Max(0f, totalHeight - rowsTop - footerHeight);
        _rowsScrollView.Size = new Vector2(rowsWidth, rowsViewportHeight);
        _rowsScrollbar.LocalPosition = new Vector2(rowsWidth, rowsTop);
        _rowsScrollbar.Size = new Vector2(ScrollbarWidth, rowsViewportHeight);

        _prevPageButton.ActiveSelf = paginated;
        _nextPageButton.ActiveSelf = paginated;
        _pageLabelText.ActiveSelf = paginated;
        if (paginated)
        {
            float footerY = rowsTop + rowsViewportHeight;
            _prevPageButton.LocalPosition = new Vector2(0f, footerY);
            _pageLabelText.LocalPosition = new Vector2(PageButtonWidth, footerY);
            _nextPageButton.LocalPosition = new Vector2(_width - PageButtonWidth, footerY);
            _pageLabelText.Text = $"({startIndex + 1}-{endIndexExclusive}) / {totalCount}";
        }

        // Last, once the viewport and content heights above are final - see the same call at the end of
        // FsmFlatListPicker.RebuildRows.
        _rowList.Sync();
    }

    // The two accessors CanvasVirtualRowList rebinds its pooled widgets through, addressing whatever page
    // of _pageRows this rebuild settled on. Methods rather than per-rebuild lambdas so the delegates
    // themselves are allocated once.
    private string RowLabelAt(int row) => _pageRows[_pageStart + row].Label;

    private void InvokeRowAt(int row) => _pageRows[_pageStart + row].OnClick();

    private List<(string Label, Action OnClick)> BuildRowList()
    {
        var rows = new List<(string, Action)>();
        if (_sceneGroups == null)
        {
            return rows;
        }

        switch (_level)
        {
            case Level.Scenes:
                for (int i = 0; i < _sceneGroups.Count; i++)
                {
                    int index = i;
                    rows.Add((_sceneGroups[i].SceneName, () =>
                    {
                        _selectedSceneIndex = index;
                        _level = Level.Objects;
                        _pageIndex = 0;
                        ClearFilter();
                        RebuildRows();
                    }));
                }

                break;

            case Level.Objects:
                SceneGroup scene = _sceneGroups[_selectedSceneIndex];
                for (int i = 0; i < scene.Objects.Count; i++)
                {
                    int index = i;
                    rows.Add((scene.Objects[i].Label, () =>
                    {
                        _selectedObjectIndex = index;
                        _level = Level.Fsms;
                        _pageIndex = 0;
                        ClearFilter();
                        RebuildRows();
                    }));
                }

                break;

            case Level.Fsms:
                ObjectGroup obj = _sceneGroups[_selectedSceneIndex].Objects[_selectedObjectIndex];
                for (int i = 0; i < obj.FsmLabels.Count; i++)
                {
                    int snapshotIndex = obj.FsmIndices[i];
                    int copies = obj.FsmLiveCopies[i];
                    if (copies <= 1)
                    {
                        rows.Add((obj.FsmLabels[i], () => OpenFsm(snapshotIndex, pinToInstance: false)));
                        continue;
                    }

                    // Several live objects share this FSM's key, so an edit made through the first row reaches
                    // all of them - the default, and usually what's wanted. The second row opens exactly this
                    // object's copy (see FsmIdentity's instance keys) for when it isn't.
                    rows.Add(($"{obj.FsmLabels[i]}  (all {copies} copies)", () => OpenFsm(snapshotIndex, pinToInstance: false)));
                    rows.Add(($"{obj.FsmLabels[i]}  (this copy only)", () => OpenFsm(snapshotIndex, pinToInstance: true)));
                }

                break;
        }

        return rows;
    }

    // Opens (or focuses, if already open) a tab for this FSM - the same FsmTabManager entry point the
    // old IMGUI list panel's leaf click uses (see FsmGraphOverlay.DrawFsmLeafList), so both drive one
    // shared notion of "what's currently open" rather than two parallel mechanisms.
    private void OpenFsm(int snapshotIndex, bool pinToInstance)
    {
        FsmSnapshot? snapshot = _getSnapshot();
        if (snapshot == null || snapshotIndex < 0 || snapshotIndex >= snapshot.Fsms.Count)
        {
            return;
        }

        _tabManager.OpenOrFocus(snapshot.Fsms[snapshotIndex], pinToInstance);
        _showStatus(pinToInstance ? "FSM Opened (this copy only)" : "FSM Opened");
        Hide();
    }

    private string BuildHeaderText() => _level switch
    {
        Level.Scenes => "Select a scene",
        Level.Objects => $"Scene: {_sceneGroups![_selectedSceneIndex].SceneName}",
        Level.Fsms => $"Object: {_sceneGroups![_selectedSceneIndex].Objects[_selectedObjectIndex].Label}",
        _ => "",
    };
}
