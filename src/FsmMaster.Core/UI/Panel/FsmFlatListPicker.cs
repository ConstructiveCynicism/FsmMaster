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
    private const float Width = 220f;
    private const float RowHeight = 20f;
    private const float FooterHeight = 20f;
    private const float ScrollbarWidth = 10f;
    private const float PageButtonWidth = 26f;
    private const float MaxVisibleRows = 10f;
    private const int PageSize = 50;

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
    private readonly List<CanvasNode> _rowWidgets = new();

    private readonly CanvasButton _prevPageButton;
    private readonly CanvasButton _nextPageButton;
    private readonly CanvasText _pageLabelText;

    private string _filter = "";
    private int _pageIndex;

    public bool IsOpen => ActiveSelf;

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
        Size = new Vector2(Width, RowHeight);

        _background = Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.PanelBackground });
        _background.AddBorder(ui.PanelBorder);

        _rowsScrollView = Add(new CanvasScrollView("RowsScroll"));
        _rowsContainer = _rowsScrollView.SetContent(new CanvasPanel("Rows"));
        _rowsScrollbar = Add(new CanvasScrollbar("RowsScrollbar", ui) { ScrollView = _rowsScrollView });

        _prevPageButton = Add(new CanvasButton("PrevPage", ui));
        _prevPageButton.Size = new Vector2(PageButtonWidth, FooterHeight);
        _prevPageButton.Text.Text = "<";
        _prevPageButton.OnClicked += () =>
        {
            _pageIndex = Mathf.Max(0, _pageIndex - 1);
            RebuildRows();
        };

        _nextPageButton = Add(new CanvasButton("NextPage", ui));
        _nextPageButton.Size = new Vector2(PageButtonWidth, FooterHeight);
        _nextPageButton.Text.Text = ">";
        _nextPageButton.OnClicked += () =>
        {
            _pageIndex++;
            RebuildRows();
        };

        _pageLabelText = Add(new CanvasText("PageLabel", ui));
        _pageLabelText.Size = new Vector2(Width - ScrollbarWidth - PageButtonWidth * 2f, FooterHeight);
        _pageLabelText.Alignment = TextAnchor.MiddleCenter;
        _pageLabelText.Overflow = HorizontalWrapMode.Overflow;

        OnUpdate += CloseOnOutsideClick;
        OnUpdate += () => _rowsScrollbar.ActiveSelf = _rowsScrollbar.ShouldBeVisible;
    }

    // Shows every available entry, unfiltered - the arrow-button entry point.
    public void ShowAll()
    {
        _filter = "";
        _pageIndex = 0;
        RebuildRows();
        Reveal();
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

    // Shows (or, if already open, live-updates) the filtered list as the user types - a no-op rebuild if
    // filter hasn't actually changed since the last call, so this is safe to call every frame from the
    // search field's own polling loop.
    public void ShowFiltered(string filter)
    {
        if (ActiveSelf && _filter == filter)
        {
            return;
        }

        _filter = filter;
        _pageIndex = 0;
        RebuildRows();
        Reveal();
    }

    public void Hide() => ActiveSelf = false;

    // Whether the popup is currently pointed at this particular opener - lets a caller that shares one
    // picker across many rows (see FsmActiveStatePanel.OpenVariablePicker) tell "the same row asked again,
    // close" apart from "a different row asked, move".
    public bool IsAnchoredTo(CanvasNode node) => ReferenceEquals(_anchor, node);

    private void Reveal()
    {
        ActiveSelf = true;
        transform!.SetAsLastSibling();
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
        foreach (CanvasNode widget in _rowWidgets)
        {
            widget.Destroy();
            _rowsContainer.Remove(widget);
        }

        _rowWidgets.Clear();

        List<(string DisplayName, string Value)> matches = _getAllEntries();
        if (_filter.Length > 0)
        {
            matches = matches.FindAll(entry => entry.DisplayName.IndexOf(_filter, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        float rowsWidth = Width - ScrollbarWidth;
        int totalCount = matches.Count;
        bool paginated = totalCount > PageSize;
        int pageCount = Mathf.Max(1, Mathf.CeilToInt(totalCount / (float)PageSize));
        _pageIndex = Mathf.Clamp(_pageIndex, 0, pageCount - 1);
        int startIndex = paginated ? _pageIndex * PageSize : 0;
        int endIndexExclusive = paginated ? Mathf.Min(startIndex + PageSize, totalCount) : totalCount;

        float y = 0f;
        for (int i = startIndex; i < endIndexExclusive; i++)
        {
            (string displayName, string value) = matches[i];
            CanvasButton button = _rowsContainer.Add(new CanvasButton($"Row{_rowWidgets.Count}", _ui));
            button.LocalPosition = new Vector2(0f, y);
            button.Size = new Vector2(rowsWidth, RowHeight);
            button.Text.Text = displayName;
            button.Text.Alignment = TextAnchor.MiddleLeft;
            button.Text.Overflow = HorizontalWrapMode.Overflow;
            button.OnClicked += () =>
            {
                _onSelected((displayName, value));
                Hide();
            };
            button.Build();

            y += RowHeight;
            _rowWidgets.Add(button);
        }

        if (totalCount == 0)
        {
            CanvasText empty = _rowsContainer.Add(new CanvasText("Empty", _ui));
            empty.Text = "No matches";
            empty.Color = _ui.TextColor;
            empty.Alignment = TextAnchor.MiddleCenter;
            empty.LocalPosition = Vector2.zero;
            empty.Size = new Vector2(rowsWidth, RowHeight);
            empty.Build();
            _rowWidgets.Add(empty);
            y = RowHeight;
        }

        _rowsContainer.Size = new Vector2(rowsWidth, y);

        float footerHeight = paginated ? FooterHeight : 0f;
        float rowsViewportHeight = Mathf.Min(y, RowHeight * MaxVisibleRows);
        float totalHeight = rowsViewportHeight + footerHeight;

        Size = new Vector2(Width, totalHeight);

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
            _nextPageButton.LocalPosition = new Vector2(Width - PageButtonWidth, footerY);
            _pageLabelText.Text = $"({startIndex + 1}-{endIndexExclusive}) / {totalCount}";
        }
    }
}
