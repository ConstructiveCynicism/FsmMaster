// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace FsmMaster;

// File > "Load Prefab" popup: every prefab the game's content catalog knows of, whether or not it is in
// memory, one click bringing one in so its FSMs join the ordinary listing (see IFsmPrefabCatalog). It is
// the counterpart to the Open dropdown - that one lists what is loaded, this one lists what could be.
//
// Shaped like FsmOpenDropdown (search box, virtualised paged rows, anchored under the File title) and for
// the same reasons: the list is thousands of entries long, every row is a full asset key too wide to fit
// on one line, and the popup lives inside a panel the user can resize down to very little. The
// differences are that it is one flat level rather than a drill-down, and that clicking a row does not
// close it - loading several prefabs in a row is the normal case, and each load changes only the row's
// own marker.
//
// Unlike the Open dropdown this stays inside the parent panel's rect on both axes (see MinWidth and the
// height clamp in RebuildRows), so it needs no vignette hole of its own in any loader's OnGUI - the
// panel's own rect already covers it, and FsmRightPanel.AnyPopupOpen keeps the panel at full height
// while it is up.
internal sealed class FsmPrefabBrowserDialog : CanvasPanel
{
    // Floor for the popup's width, chosen to fit inside the parent panel at its own minimum width (see
    // FsmRightPanel.MinPanelWidth) less this popup's left inset and right margin - so it never hangs over
    // an edge, however narrow the panel is dragged.
    private const float MinWidth = 240f;
    private const float RightMargin = 10f;

    private const float RowHeight = 22f;
    private const float HeaderHeight = 22f;
    private const float SearchHeight = 22f;
    private const float TemplatesHeight = 24f;
    private const float FooterHeight = 22f;
    private const float ScrollbarWidth = 10f;
    private const float PageButtonWidth = 28f;
    private const float SearchTopGap = 4f;
    private const float TemplatesTopGap = 4f;

    private const float RowSideMargin = ScrollbarWidth;
    private const float RowTextPadding = 6f;
    private const float RowListPadding = 8f;

    // Same page size the other two row lists use. It bounds how many rows are measured per rebuild, which
    // matters here more than anywhere else in the UI: a content catalog runs to thousands of keys, and
    // wrapped rows are measured one at a time.
    private const int PageSize = 50;

    // Prefix on a row whose prefab has already been asked for. A leading marker rather than a trailing
    // one because these keys are long enough to wrap, and a suffix would land wherever the last line
    // happened to end.
    private const string LoadedMarker = "* ";

    private readonly UICommon _ui;
    private readonly IFsmPrefabCatalog _catalog;
    private readonly CanvasButton _anchorButton;
    private readonly Action<string, Color> _showStatus;

    private readonly CanvasImage _background;
    private readonly CanvasText _headerText;
    private readonly CanvasImage _searchBackground;
    private readonly CanvasTextField _searchField;
    private readonly CanvasButton _templatesButton;
    private readonly CanvasScrollView _rowsScrollView;
    private readonly CanvasScrollbar _rowsScrollbar;
    private readonly CanvasPanel _rowsContainer;
    private readonly CanvasVirtualRowList _rowList;

    // Throwaway empty label used only to measure how tall a row's text wraps to - same role, and same
    // must-be-a-real-built-label reason, as FsmOpenDropdown's own.
    private readonly CanvasText _rowMeasure;

    // The catalog's full key list, read once and kept: what the catalog contains is fixed for the
    // session (nothing here adds entries to it, only loads what is already listed), while reading it
    // walks every location the catalog holds - not something to repeat per open, let alone per keystroke.
    private List<string>? _allKeys;

    // The keys this filter left, and where in them the current page starts. Both outlive the rebuild that
    // produced them: CanvasVirtualRowList asks for a row's label and click by index as it rebinds.
    private List<string> _pageKeys = new();
    private int _pageStart;

    private readonly CanvasButton _prevPageButton;
    private readonly CanvasButton _nextPageButton;
    private readonly CanvasText _pageLabelText;

    private float _width = MinWidth;
    private int _pageIndex;
    private string _filter = "";
    private string _lastSearchText = "";

    public FsmPrefabBrowserDialog(UICommon ui, CanvasButton anchorButton, IFsmPrefabCatalog catalog,
        Action<string, Color> showStatus) : base("PrefabBrowser")
    {
        _ui = ui;
        _catalog = catalog;
        _anchorButton = anchorButton;
        _showStatus = showStatus;
        ActiveSelf = false;
        Size = new Vector2(_width, RowsTop + RowHeight);

        _background = Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.DropdownBackground });
        _background.AddBorder(ui.PanelBorder);

        _headerText = Add(new CanvasText("Header", ui));
        _headerText.LocalPosition = new Vector2(RowSideMargin, 0f);
        _headerText.Alignment = TextAnchor.MiddleLeft;
        _headerText.Overflow = HorizontalWrapMode.Overflow;

        // Same visible input-box background every other typeable field in this UI gets - without one the
        // field reads as a label rather than as something to click into.
        _searchBackground = Add(new CanvasImage("SearchBackground", ui) { Tint = ui.ButtonNormal });
        _searchBackground.AddBorder(ui.PanelBorder);
        _searchBackground.LocalPosition = new Vector2(RowSideMargin, HeaderHeight + SearchTopGap);

        _searchField = Add(new CanvasTextField("Search", ui));
        _searchField.LocalPosition = new Vector2(RowSideMargin + 4f, HeaderHeight + SearchTopGap);
        _searchField.Overflow = HorizontalWrapMode.Overflow;

        // FSM templates are the other half of what the catalog can bring in, and they are all-or-nothing
        // rather than one at a time (nothing addresses a template by name, so they come a whole bundle at
        // a time - see IFsmPrefabCatalog.LoadAllTemplates). Sitting here rather than in its own menu row
        // because it belongs with the prefab list for the same reason both exist: this is where the
        // content that isn't loaded yet gets loaded.
        _templatesButton = Add(new CanvasButton("LoadTemplates", ui));
        ApplyRowTint(_templatesButton);
        _templatesButton.LocalPosition = new Vector2(RowSideMargin, HeaderHeight + SearchTopGap + SearchHeight + TemplatesTopGap);
        _templatesButton.Text.Text = "Load All Fsm Templates";
        _templatesButton.OnClicked += LoadAllTemplates;

        _rowsScrollView = Add(new CanvasScrollView("RowsScroll"));
        _rowsScrollView.LocalPosition = new Vector2(0f, RowsTop);
        _rowsContainer = _rowsScrollView.SetContent(new CanvasPanel("Rows"));

        _rowsScrollbar = Add(new CanvasScrollbar("RowsScrollbar", ui) { ScrollView = _rowsScrollView });

        _rowMeasure = Add(new CanvasText("RowMeasure", ui));

        _rowList = new CanvasVirtualRowList(ui, _rowsScrollView, _rowsContainer, RowHeight, ApplyRowTint)
        {
            RowX = RowSideMargin,
            TopPadding = RowListPadding,
            BottomPadding = RowListPadding,
            WrapRowText = true,
            MeasureRowHeight = RowHeightAt,
        };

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
        // The panel this popup lives in is freely resizable, so the room available to it changes while it
        // is open, not only between opens - and the width is what rows wrap against, so a change needs the
        // same full rebuild a filter change does.
        OnUpdate += () =>
        {
            if (ActiveSelf && UpdateWidth())
            {
                RebuildRows();
            }
        };
        // The scrollbar can't decide its own visibility (its OnUpdate only runs once it's already active),
        // so this panel polls it - same pairing every other scroll view here uses.
        OnUpdate += () => _rowsScrollbar.ActiveSelf = _rowsScrollbar.ShouldBeVisible;
        // CanvasTextField has no "changed" event, only OnSubmit on Enter/click-away, so the filter is
        // polled per frame and the list narrows live as the user types.
        OnUpdate += UpdateSearchFilter;
    }

    // Top edge of the scrolling row list: everything above it is fixed chrome.
    private static float RowsTop => HeaderHeight + SearchTopGap + SearchHeight + TemplatesTopGap + TemplatesHeight;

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
        _pageIndex = 0;
        ClearFilter();

        // Read on first open rather than at construction: the catalog is bound by reflection against the
        // running game and reading it walks every location it holds, neither of which belongs on the path
        // that builds the panel at startup.
        _allKeys ??= _catalog.GetPrefabKeys();

        LocalPosition = new Vector2(10f, _anchorButton.LocalPosition.y + _anchorButton.Size.y + 4f);

        // Shown before the rows are built: measuring how tall a row's text wraps to goes through a label
        // of this popup's own, and a label not yet active in the hierarchy hasn't resolved the Canvas
        // whose scale that measurement is expressed in. Nothing is drawn in between - the rebuild runs in
        // this same frame.
        ActiveSelf = true;
        RebuildRows();

        transform!.SetAsLastSibling();
    }

    private void Hide()
    {
        ActiveSelf = false;

        // The row widgets outlive a close now that they're pooled, so whichever one the pointer was over
        // as it closed has to be told to drop its highlight - see CanvasVirtualRowList.ClearHover.
        _rowList.ClearHover();
    }

    // Fills whatever width the parent panel has, down to MinWidth - this popup is anchored at a fixed
    // inset from the panel's left edge, so the room available to it is everything from there to the
    // panel's right edge less the matching margin. Returns whether the width actually changed, so a caller
    // polling it per frame only pays for a relayout when it did.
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

    // Pushes the current width into everything sized from it. Rows and the footer's page controls are
    // placed per rebuild instead; this covers what is otherwise laid out once at construction.
    private void ApplyWidth()
    {
        float rowsWidth = _width - ScrollbarWidth;

        _headerText.Size = new Vector2(_width - RowSideMargin * 2f, HeaderHeight);
        _searchBackground.Size = new Vector2(rowsWidth - RowSideMargin, SearchHeight);
        _searchField.Size = new Vector2(rowsWidth - RowSideMargin - 8f, SearchHeight);
        _templatesButton.Size = new Vector2(rowsWidth - RowSideMargin, TemplatesHeight);
        _pageLabelText.Size = new Vector2(rowsWidth - PageButtonWidth * 2f, FooterHeight);
        _rowList.RowWidth = rowsWidth - RowSideMargin;
    }

    // Height a row needs for its own label wrapped into the current row width - a short key still gets the
    // plain RowHeight, a long one as many lines as it takes. Reads the same page-relative row the list's
    // label delegate does, so RebuildRows has to have settled _pageKeys/_pageStart first.
    private float RowHeightAt(int row)
    {
        float textHeight = _rowMeasure.MeasureWrappedHeight(RowLabelAt(row), _rowList.RowWidth);
        return Mathf.Max(RowHeight, textHeight + RowTextPadding);
    }

    // Every clickable block in this popup shares one dark resting fill instead of the lighter ButtonNormal
    // the rest of the panel's buttons use. NormalTint has to be assigned before Tint: CanvasButton's
    // constructor already set Tint from ButtonNormal, so the second assignment is what darkens it at rest.
    private void ApplyRowTint(CanvasButton button)
    {
        button.NormalTint = _ui.DropdownRowNormal;
        button.Tint = _ui.DropdownRowNormal;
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

    private void ClearFilter()
    {
        _filter = "";
        _lastSearchText = "";
        _searchField.Text = "";
    }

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

    // Brings one prefab in. The popup deliberately stays open: the whole point of a browser is loading
    // several, and the only thing a load changes here is the clicked row's own marker.
    private void LoadPrefab(string key)
    {
        if (_catalog.LoadPrefab(key))
        {
            _showStatus("Prefab Loaded", _ui.SuccessColor);
        }
        else if (_catalog.IsPrefabLoaded(key))
        {
            _showStatus("Already Loaded", _ui.WarningColor);
        }
        else
        {
            _showStatus("Load Failed", _ui.ErrorColor);
        }

        RebuildRows();
    }

    // Closes on the way out, unlike a prefab row: this one runs for many frames and reports itself through
    // the progress bar and a status line of its own when it finishes, so there is nothing to watch here.
    private void LoadAllTemplates()
    {
        _catalog.LoadAllTemplates();
        Hide();
    }

    private void RebuildRows()
    {
        UpdateWidth();
        float rowsWidth = _width - ScrollbarWidth;

        List<string> keys = _allKeys ?? new List<string>();
        if (_filter.Length > 0)
        {
            keys = keys.FindAll(key => key.IndexOf(_filter, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        int totalCount = keys.Count;
        _headerText.Text = _allKeys is { Count: > 0 }
            ? $"{totalCount} prefab(s), {LoadedMarker.Trim()} = loaded"
            : "No content catalog";

        bool paginated = totalCount > PageSize;
        int pageCount = Mathf.Max(1, Mathf.CeilToInt(totalCount / (float)PageSize));
        _pageIndex = Mathf.Clamp(_pageIndex, 0, pageCount - 1);
        int startIndex = paginated ? _pageIndex * PageSize : 0;
        int endIndexExclusive = paginated ? Mathf.Min(startIndex + PageSize, totalCount) : totalCount;

        // Before SetRows, which measures each row's wrapped height off this same page slice.
        _pageKeys = keys;
        _pageStart = startIndex;
        _rowList.SetRows(endIndexExclusive - startIndex, RowLabelAt, LoadRowAt);

        _rowsContainer.Size = new Vector2(rowsWidth, Mathf.Max(RowHeight, _rowList.ContentHeight));

        float footerHeight = paginated ? FooterHeight : 0f;

        // Capped at whatever room is left below this popup's own top edge inside the parent panel, which
        // the user can resize down to very little - without it a catalog page just grows the popup past
        // the panel's bottom edge instead of scrolling within it.
        float desiredHeight = RowsTop + _rowsContainer.Size.y + footerHeight;
        float maxHeight = Parent != null
            ? Mathf.Max(RowsTop + RowHeight + footerHeight, Parent.Size.y - LocalPosition.y)
            : desiredHeight;
        float totalHeight = Mathf.Min(desiredHeight, maxHeight);

        Size = new Vector2(_width, totalHeight);

        // IsBackground copies the parent's Size only once, at Build() time, so a popup whose height
        // changes per rebuild has to keep its background/border in step by hand - otherwise the header and
        // page labels, which carry no fill of their own, draw straight over the panel behind this popup.
        _background.Size = Size;

        float rowsViewportHeight = Mathf.Max(0f, totalHeight - RowsTop - footerHeight);
        _rowsScrollView.Size = new Vector2(rowsWidth, rowsViewportHeight);
        _rowsScrollbar.LocalPosition = new Vector2(rowsWidth, RowsTop);
        _rowsScrollbar.Size = new Vector2(ScrollbarWidth, rowsViewportHeight);

        _prevPageButton.ActiveSelf = paginated;
        _nextPageButton.ActiveSelf = paginated;
        _pageLabelText.ActiveSelf = paginated;
        if (paginated)
        {
            float footerY = RowsTop + rowsViewportHeight;
            _prevPageButton.LocalPosition = new Vector2(0f, footerY);
            _pageLabelText.LocalPosition = new Vector2(PageButtonWidth, footerY);
            _nextPageButton.LocalPosition = new Vector2(_width - PageButtonWidth, footerY);
            _pageLabelText.Text = $"({startIndex + 1}-{endIndexExclusive}) / {totalCount}";
        }

        // Last, once the viewport and content heights above are final - the row list reads both to decide
        // which slice to materialise, and doing it here puts the new rows on screen in this same frame.
        _rowList.Sync();
    }

    // The two accessors CanvasVirtualRowList rebinds its pooled widgets through, addressing whatever page
    // this rebuild settled on. Methods rather than per-rebuild lambdas so the delegates are allocated once.
    private string RowLabelAt(int row)
    {
        string key = _pageKeys[_pageStart + row];
        return _catalog.IsPrefabLoaded(key) ? LoadedMarker + key : key;
    }

    private void LoadRowAt(int row) => LoadPrefab(_pageKeys[_pageStart + row]);
}
