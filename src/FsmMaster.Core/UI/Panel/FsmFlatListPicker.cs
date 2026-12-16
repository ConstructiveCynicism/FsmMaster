// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace FsmMaster;

// Filtered flat-list popup of (display name, value) pairs, narrowed by whatever the user has typed.
// Modeled on FsmOpenDropdown's own row-list-in-a-capped-scroll-view/pagination shape, just a single flat
// level instead of a Scene->Object->Fsm drill-down. Two things in FsmActiveStatePanel use one:
//   - the Actions tab's "Add New Action" search box, over every FsmStateAction type
//     FsmEditManager.GetAvailableActionTypes() knows about - a fixed anchor and entry source, both given
//     once at construction;
//   - an action field's variable-reference arrow, over the FSM variables that field could reference
//     (FsmEditManager.GetBindableVariables) - a different anchor, entry source and callback per open row,
//     supplied by ShowAllFor.
internal sealed class FsmFlatListPicker : CanvasPanel
{
    // Floor for the popup's width. It widens to fill whatever room the panel it opens inside has (see
    // UpdateWidth) - the entries listed are frequently full GameObject hierarchy paths, which this
    // narrow default could only ever show a fragment of.
    private const float MinWidth = 220f;

    // Room left between the popup and the panel's own left/right edges once widened, so it reads as
    // sitting inside the panel rather than butting against its border. Both of this popup's placements -
    // left-aligned under a search box, right-aligned under a row's arrow - stay clear of one edge each,
    // and this keeps them clear of the other.
    private const float EdgeMargin = 12f;

    // Minimum height of a row. A row whose label wraps onto more than one line is measured and given
    // whatever height its lines need instead - see RowHeightAt.
    private const float RowHeight = 20f;
    private const float FooterHeight = 20f;
    private const float ScrollbarWidth = 10f;
    private const float PageButtonWidth = 26f;
    private const float MaxVisibleRows = 10f;
    private const int PageSize = 50;

    // Vertical breathing room added to a row's measured text height, so a wrapped label's lines don't sit
    // flush against the row's own top and bottom borders.
    private const float RowTextPadding = 4f;

    private readonly UICommon _ui;

    // Not readonly, unlike the rest of this popup's wiring: a picker reused across rows is re-pointed at
    // whichever row opened it (see ShowAllFor), so the outside-click check and the row callbacks follow the
    // row rather than the popup.
    private CanvasNode _anchor;
    private Func<List<(string DisplayName, string Value)>> _getAllEntries;
    private Action<(string DisplayName, string Value)> _onSelected;

    private readonly CanvasImage _background;

    private readonly CanvasScrollView _rowsScrollView;
    private readonly CanvasScrollbar _rowsScrollbar;
    private readonly CanvasPanel _rowsContainer;
    private readonly CanvasVirtualRowList _rowList;
    private readonly CanvasText _emptyText;

    // Throwaway empty label used only to measure how tall a row's text wraps to (see
    // CanvasText.MeasureWrappedHeight) - it never carries any text of its own, so it renders nothing. It
    // has to be a real built label because the wrapped height depends on the font, font size and canvas
    // scale the rows are actually drawn with.
    private readonly CanvasText _rowMeasure;

    private readonly CanvasButton _prevPageButton;
    private readonly CanvasButton _nextPageButton;
    private readonly CanvasText _pageLabelText;

    // The entry list the currently shown rows address, and where in it this page starts. Held as fields
    // rather than passed through per-row closures because CanvasVirtualRowList asks for a row's label and
    // click by index, on demand, as the pool is rebound - see the two delegates built once below.
    private List<(string DisplayName, string Value)> _matches = new();
    private int _pageStart;

    private string _filter = "";
    private int _pageIndex;
    private float _width = MinWidth;

    // Bumped by every Reveal. A row's click handler closes this popup once the selection callback it ran has
    // consumed the pick - but a callback can instead re-show it on a different list (the object picker's
    // scene -> object drill-down does exactly that, and so does its row back out again), and closing after
    // that would undo the step the click just took. Counting reveals is what tells the two apart without the
    // popup needing to know anything about what its callers are picking.
    private int _revealCount;

    public bool IsOpen => ActiveSelf;

    // Raised when the popup's width changed under an already-open picker, i.e. the panel it sits in was
    // resized. Where it sits is the caller's own decision - one of the two placements right-aligns the
    // popup against its own width (see FsmActiveStatePanel.RepositionRowPicker) - so a width change is
    // something only the caller can finish reacting to.
    public event Action? OnWidthChanged;

    // True while this popup is open and the pointer is inside it. It floats on top of the state panel's
    // own scroll view rather than beside it, so both would otherwise handle the same wheel tick - see
    // CanvasScrollView.ScrollSuppressed, which the panel points at this.
    public bool OwnsPointer => ActiveSelf && IsMouseOver();

    public FsmFlatListPicker(UICommon ui, string name, CanvasNode anchor, Func<List<(string DisplayName, string Value)>> getAllEntries,
        Action<(string DisplayName, string Value)> onSelected) : base(name)
    {
        _ui = ui;
        _anchor = anchor;
        _getAllEntries = getAllEntries;
        _onSelected = onSelected;
        ActiveSelf = false;
        Size = new Vector2(_width, RowHeight);

        _background = Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.DropdownBackground });
        _background.AddBorder(ui.PanelBorder);

        _rowsScrollView = Add(new CanvasScrollView("RowsScroll"));
        _rowsContainer = _rowsScrollView.SetContent(new CanvasPanel("Rows"));
        _rowsScrollbar = Add(new CanvasScrollbar("RowsScrollbar", ui) { ScrollView = _rowsScrollView });

        // Rows wrap rather than overflowing: the entries here are action type names and GameObject
        // hierarchy paths, both routinely longer than the popup is wide, and an overflowing label simply
        // ran off the row and was clipped away by the scroll view. Wrapping makes rows individually as
        // tall as their own text, which is what the measurement callback below is for.
        _rowMeasure = Add(new CanvasText("RowMeasure", ui));

        _rowList = new CanvasVirtualRowList(ui, _rowsScrollView, _rowsContainer, RowHeight, ApplyRowTint)
        {
            WrapRowText = true,
            MeasureRowHeight = RowHeightAt,
        };

        // Built once and toggled, rather than added and destroyed alongside the rows - it isn't one of
        // them (it stands in for their absence) and it never changes.
        _emptyText = _rowsContainer.Add(new CanvasText("Empty", ui));
        _emptyText.Text = "No matches";
        _emptyText.Color = ui.TextColor;
        _emptyText.Alignment = TextAnchor.MiddleCenter;
        _emptyText.LocalPosition = Vector2.zero;
        _emptyText.ActiveSelf = false;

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
        OnUpdate += () => _rowsScrollbar.ActiveSelf = _rowsScrollbar.ShouldBeVisible;
        // The panel this popup opens inside is freely resizable, so the room available to it changes
        // while it is open, not only between opens - and since the width is what rows wrap against, that
        // needs the same full rebuild a filter change does rather than just a reflow.
        OnUpdate += () =>
        {
            if (ActiveSelf && UpdateWidth())
            {
                RebuildRows();
                OnWidthChanged?.Invoke();
            }
        };
    }

    // Fills the panel this popup lives in, less a margin at either edge, down to MinWidth - past which it
    // keeps its floor and is allowed to hang over the panel's edge rather than becoming unreadable.
    // Returns whether the width actually changed, so a caller polling this per frame only pays for a
    // relayout when it did.
    private bool UpdateWidth()
    {
        float available = Parent != null ? Parent.Size.x - EdgeMargin * 2f : MinWidth;
        float width = Mathf.Max(MinWidth, available);
        if (Mathf.Approximately(width, _width))
        {
            return false;
        }

        _width = width;
        ApplyWidth();
        return true;
    }

    // Pushes the current width into everything sized from it. Row positions and the footer's page
    // controls are placed per rebuild instead (see RebuildRows); this covers what is otherwise laid out
    // once at construction.
    private void ApplyWidth()
    {
        float rowsWidth = _width - ScrollbarWidth;

        _emptyText.Size = new Vector2(rowsWidth, RowHeight);
        _pageLabelText.Size = new Vector2(rowsWidth - PageButtonWidth * 2f, FooterHeight);
        _rowList.RowWidth = rowsWidth;
    }

    // Height a row needs for its own label wrapped into the current row width - a short entry still gets
    // the plain RowHeight, a long path as many lines as it takes. Reads the same page-relative row the
    // list's label delegate does, so RebuildRows has to have settled _matches/_pageStart before handing
    // the list its new row count.
    private float RowHeightAt(int row)
    {
        float textHeight = _rowMeasure.MeasureWrappedHeight(RowLabelAt(row), _rowList.RowWidth);
        return Mathf.Max(RowHeight, textHeight + RowTextPadding);
    }

    // Every clickable block in this popup - the entry rows and the page arrows - shares one dark resting
    // fill instead of the lighter ButtonNormal the rest of the panel's buttons use. NormalTint has to be
    // assigned before Tint: CanvasButton's constructor already set Tint from ButtonNormal, so the second
    // assignment is what actually darkens the button at rest.
    private void ApplyRowTint(CanvasButton button)
    {
        button.NormalTint = _ui.DropdownRowNormal;
        button.Tint = _ui.DropdownRowNormal;
    }

    // Shows every available entry, unfiltered - the arrow-button entry point.
    public void ShowAll()
    {
        _filter = "";
        _pageIndex = 0;

        // Revealed before the rows are built, not after: measuring how tall a row's text wraps to goes
        // through a label of this popup's own (see _rowMeasure), and a label not yet active in the
        // hierarchy hasn't resolved the Canvas whose scale that measurement is expressed in. Nothing is
        // drawn in between - the rebuild runs in this same frame, before the canvas renders.
        Reveal();
        RebuildRows();
    }

    // ShowAll for a caller that has more than one thing to pick for (one per action field row), re-pointing
    // the popup at whichever one just asked for it. Position is the caller's own to set, since only it knows
    // where the row that opened this sits.
    public void ShowAllFor(CanvasNode anchor, Func<List<(string DisplayName, string Value)>> getAllEntries,
        Action<(string DisplayName, string Value)> onSelected)
    {
        _anchor = anchor;
        _getAllEntries = getAllEntries;
        _onSelected = onSelected;
        ShowAll();
    }

    // ShowFiltered for a caller that shares this popup across many rows, re-pointing it at whichever one just
    // asked - the same re-pointing ShowAllFor does, for the row kind whose list is long enough to need
    // narrowing as well as browsing (see FsmActiveStatePanel's object rows, which filter by whatever is typed
    // in the row's own value box).
    //
    // force is for a caller that swaps the entry source out from under an already-open popup without either
    // the anchor or the filter changing - the object picker's scene -> object drill-down, which stays on the
    // same row and the same (empty) filter and only changes which step's rows it wants. The no-op guard below
    // can't see that, so it has to be told; a caller that just re-asserts the same list every frame (the
    // type-to-filter refresher) leaves it alone.
    public void ShowFilteredFor(CanvasNode anchor, Func<List<(string DisplayName, string Value)>> getAllEntries,
        Action<(string DisplayName, string Value)> onSelected, string filter, bool force = false)
    {
        // A move from one row to another has to rebuild even when both asked for the same filter text - the
        // no-op guard below only compares the filter, which by then would be leaving rows built from the
        // previous row's entry source in place.
        bool moved = !ReferenceEquals(_anchor, anchor);

        _anchor = anchor;
        _getAllEntries = getAllEntries;
        _onSelected = onSelected;
        ShowFiltered(filter, moved || force);
    }

    // Shows (or, if already open, live-updates) the filtered list as the user types - a no-op rebuild if
    // filter hasn't actually changed since the last call, so this is safe to call every frame from the
    // search field's own polling loop.
    public void ShowFiltered(string filter, bool force = false)
    {
        if (!force && ActiveSelf && _filter == filter)
        {
            return;
        }

        _filter = filter;
        _pageIndex = 0;

        // Reveal before rebuild, same reason as ShowAll's own call pair.
        Reveal();
        RebuildRows();
    }

    // Re-reads the entry source and rebuilds the rows in place, keeping whatever filter is applied - for an
    // entry source whose contents can arrive while the popup is already open (see
    // FsmActiveStatePanel.AdvanceGameObjectCatalog, the only caller). A no-op while closed, since the next
    // ShowAll/ShowFiltered rebuilds from the source anyway.
    public void RefreshRows()
    {
        if (ActiveSelf)
        {
            RebuildRows();
        }
    }

    public void Hide()
    {
        ActiveSelf = false;

        // The row widgets outlive a close now that they're pooled, so the one the pointer happened to be
        // over as it closed has to be told to drop its highlight - see CanvasVirtualRowList.ClearHover.
        _rowList.ClearHover();
    }

    // Whether the popup is currently pointed at this particular opener - lets a caller that shares one
    // picker across many rows (see FsmActiveStatePanel.OpenVariablePicker) tell "the same row asked again,
    // close" apart from "a different row asked, move".
    public bool IsAnchoredTo(CanvasNode node) => ReferenceEquals(_anchor, node);

    private void Reveal()
    {
        _revealCount++;
        ActiveSelf = true;
        transform!.SetAsLastSibling();
    }

    // Places this popup relative to whatever row/box opened it - x is entirely the caller's call (some
    // anchors are left-aligned, some right-aligned), but the vertical side flips automatically: below the
    // anchor is the default, same as before this existed, except when the popup is tall enough that its
    // own bottom edge would land past the bottom of the game window, in which case it opens upward above
    // the anchor instead. anchorTop/anchorHeight are in this popup's parent's own local frame - the same
    // frame LocalPosition is already set in by every caller - and gap is whatever margin that caller wants
    // between the anchor and the popup on either side. Callers should call this again whenever the popup's
    // own Size might have changed since the last call (a live filter narrowing/widening the row count),
    // not just once at open time - see FsmActiveStatePanel's own call sites.
    public void PositionRelativeTo(float x, float anchorTop, float anchorHeight, float gap)
    {
        float belowY = anchorTop + anchorHeight + gap;
        float aboveY = anchorTop - gap - Size.y;

        // Parent is this popup's own coordinate frame's origin in screen space (see CanvasNode.Position) -
        // needed here because "past the game window" is a screen-space question, while anchorTop/
        // anchorHeight/Size are all still in the parent's local frame.
        float parentScreenY = Parent?.Position.y ?? 0f;
        float y = belowY;
        if (parentScreenY + belowY + Size.y > Screen.height && parentScreenY + aboveY >= 0f)
        {
            y = aboveY;
        }

        LocalPosition = new Vector2(x, y);
    }

    // Excludes clicks on the anchor itself (the search field/arrow button), same reasoning as
    // FsmOpenDropdown's own CloseOnOutsideClick - the anchor's own click handler already decides what
    // happens this frame, so closing here too would just race it.
    private void CloseOnOutsideClick()
    {
        if (!ActiveSelf)
        {
            return;
        }

        if (Input.GetMouseButtonDown(0) && !IsMouseOver() && !_anchor.IsMouseOver())
        {
            Hide();
        }
    }

    private void RebuildRows()
    {
        List<(string DisplayName, string Value)> matches = _getAllEntries();
        if (_filter.Length > 0)
        {
            matches = matches.FindAll(entry => entry.DisplayName.IndexOf(_filter, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        // Before SetRows, which measures each row's wrapped height off this same page slice.
        _matches = matches;

        UpdateWidth();
        float rowsWidth = _width - ScrollbarWidth;
        int totalCount = matches.Count;
        bool paginated = totalCount > PageSize;
        int pageCount = Mathf.Max(1, Mathf.CeilToInt(totalCount / (float)PageSize));
        _pageIndex = Mathf.Clamp(_pageIndex, 0, pageCount - 1);
        int startIndex = paginated ? _pageIndex * PageSize : 0;
        int endIndexExclusive = paginated ? Mathf.Min(startIndex + PageSize, totalCount) : totalCount;

        _pageStart = startIndex;
        _rowList.SetRows(endIndexExclusive - startIndex, RowLabelAt, SelectRowAt);

        _emptyText.ActiveSelf = totalCount == 0;

        float y = totalCount == 0 ? RowHeight : _rowList.ContentHeight;
        _rowsContainer.Size = new Vector2(rowsWidth, y);

        float footerHeight = paginated ? FooterHeight : 0f;
        float rowsViewportHeight = Mathf.Min(y, RowHeight * MaxVisibleRows);
        float totalHeight = rowsViewportHeight + footerHeight;

        Size = new Vector2(_width, totalHeight);

        // IsBackground only copies the parent's Size once, at Build() time (see CanvasImage.Build), and
        // this popup's height changes on every rebuild - without this the background/border stays frozen
        // at the single-row size it was built at. The row buttons each carry their own fill so they still
        // look right, but the footer's page label and the "No matches" line are bare text, which then
        // renders straight over whatever the popup is floating above.
        _background.Size = Size;

        _rowsScrollView.Size = new Vector2(rowsWidth, rowsViewportHeight);
        _rowsScrollbar.LocalPosition = new Vector2(rowsWidth, 0f);
        _rowsScrollbar.Size = new Vector2(ScrollbarWidth, rowsViewportHeight);

        _prevPageButton.ActiveSelf = paginated;
        _nextPageButton.ActiveSelf = paginated;
        _pageLabelText.ActiveSelf = paginated;
        if (paginated)
        {
            float footerY = rowsViewportHeight;
            _prevPageButton.LocalPosition = new Vector2(0f, footerY);
            _pageLabelText.LocalPosition = new Vector2(PageButtonWidth, footerY);
            _nextPageButton.LocalPosition = new Vector2(_width - PageButtonWidth, footerY);
            _pageLabelText.Text = $"({startIndex + 1}-{endIndexExclusive}) / {totalCount}";
        }

        // Last, once the viewport and content heights above are final - the row list reads both to decide
        // which slice of the page to materialise, and doing it here rather than leaving it to next frame's
        // scroll-view tick puts the new rows on screen in the same frame the rebuild happened.
        _rowList.Sync();
    }

    // The two accessors CanvasVirtualRowList rebinds its pooled widgets through, addressing whatever page
    // of _matches RebuildRows last settled on. Built as methods rather than per-rebuild lambdas so the
    // delegates themselves are allocated once.
    private string RowLabelAt(int row) => _matches[_pageStart + row].DisplayName;

    private void SelectRowAt(int row)
    {
        int revealsBefore = _revealCount;
        _onSelected(_matches[_pageStart + row]);

        // Only a callback that consumed the pick closes the popup. One that re-showed it instead has
        // already decided what should be on screen - see _revealCount.
        if (_revealCount == revealsBefore)
        {
            Hide();
        }
    }
}
