// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace FsmMaster;

// Filtered flat-list popup backing the Actions tab's "Add New Action" search box (FsmActiveStatePanel) -
// every FsmStateAction type FsmEditManager.GetAvailableActionTypes() currently knows about, narrowed by
// whatever the user has typed. Modeled on FsmOpenDropdown's own row-list-in-a-capped-scroll-view/
// pagination shape, just a single flat level instead of a Scene->Object->Fsm drill-down.
internal sealed class FsmActionTypePicker : CanvasPanel
{
    private const float Width = 220f;
    private const float RowHeight = 20f;
    private const float FooterHeight = 20f;
    private const float ScrollbarWidth = 10f;
    private const float PageButtonWidth = 26f;
    private const float MaxVisibleRows = 10f;
    private const int PageSize = 50;

    private readonly UICommon _ui;
    private readonly CanvasNode _anchor;
    private readonly Func<List<(string DisplayName, string TypeName)>> _getAllEntries;
    private readonly Action<(string DisplayName, string TypeName)> _onSelected;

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

    public FsmActionTypePicker(UICommon ui, CanvasNode anchor, Func<List<(string DisplayName, string TypeName)>> getAllEntries,
        Action<(string DisplayName, string TypeName)> onSelected) : base("ActionTypePicker")
    {
        _ui = ui;
        _anchor = anchor;
        _getAllEntries = getAllEntries;
        _onSelected = onSelected;
        ActiveSelf = false;
        Size = new Vector2(Width, RowHeight);

        CanvasImage background = Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.PanelBackground });
        background.AddBorder(ui.PanelBorder);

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

    // Shows every currently available action type, unfiltered - the arrow-button entry point.
    public void ShowAll()
    {
        _filter = "";
        _pageIndex = 0;
        RebuildRows();
        Reveal();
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

        List<(string DisplayName, string TypeName)> matches = _getAllEntries();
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
            (string displayName, string typeName) = matches[i];
            CanvasButton button = _rowsContainer.Add(new CanvasButton($"Row{_rowWidgets.Count}", _ui));
            button.LocalPosition = new Vector2(0f, y);
            button.Size = new Vector2(rowsWidth, RowHeight);
            button.Text.Text = displayName;
            button.Text.Alignment = TextAnchor.MiddleLeft;
            button.Text.Overflow = HorizontalWrapMode.Overflow;
            button.OnClicked += () =>
            {
                _onSelected((displayName, typeName));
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
