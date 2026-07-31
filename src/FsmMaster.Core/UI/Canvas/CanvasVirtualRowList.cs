// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace FsmMaster;

// A scrolling list of uniform-height CanvasButton rows that only ever materialises the rows currently
// inside its viewport, reusing one fixed pool of widgets as the list is scrolled or its contents
// replaced.
//
// The naive alternative - destroy every row widget and build one per entry on each rebuild - is what
// the two dropdown popups here used to do, and it is far more expensive than the row count suggests.
// A CanvasButton is not one object: it is its background image, a four-strip border, a second
// four-strip hover border and a label, i.e. twelve GameObjects and eleven uGUI Graphics apiece. A
// fifty-row page is therefore ~600 GameObjects created (with a CanvasRenderer, RectTransform, Image/
// Text and often a CanvasGroup added to each) and ~600 destroyed on every single rebuild - and a
// rebuild runs on every keystroke typed into the popup's filter box, which is where the allocation
// churn came from. Worse, those Graphics stay resident for as long as the popup is open and are paid
// for every frame afterwards regardless: the canvas re-batches them, the RectMask2D re-culls each one,
// the GraphicRaycaster rect-tests each one per pointer event, and the per-frame CanvasNode subtree walk
// visits each one. That standing per-frame cost is what halved the frame rate while a dropdown was
// open, and it scales with the page size rather than with what is actually on screen.
//
// Virtualising fixes both halves at once: the widget count is bounded by the viewport (a dozen or so
// rows) instead of the page size, and scrolling or refiltering rebinds existing widgets' text and
// position rather than allocating anything. Rows are addressed by index through the two delegates
// SetRows is given, so no caller has to build a list of per-row closures either.
internal sealed class CanvasVirtualRowList
{
    // Extra rows kept bound above and below the viewport. A wheel tick moves the content by more than
    // one row height (see CanvasScrollView.ScrollSpeed), and Sync runs after the scroll position has
    // already moved, so binding exactly the visible window would briefly expose an unbound slot at the
    // leading edge.
    private const int OverscanRows = 2;

    private readonly UICommon _ui;
    private readonly CanvasScrollView _scrollView;
    private readonly CanvasPanel _container;
    private readonly Action<CanvasButton>? _styleRow;
    private readonly float _rowHeight;

    private readonly List<CanvasButton> _pool = new();

    // Which row index each pool slot currently shows, -1 for an unused slot. Read by the click handler
    // each row was given once at creation, so a click always reports the entry the row shows *now*
    // rather than whichever one it happened to be bound to when the handler was attached.
    private readonly List<int> _boundIndices = new();

    private Func<int, string>? _label;
    private Action<int>? _onClick;
    private int _rowCount;

    private int _boundFirst = -1;
    private int _boundCount = -1;
    private bool _rebindPending;

    // Top edge of each row relative to TopPadding, with a trailing entry for the end of the last row, so
    // entry i+1 minus entry i is row i's height. Populated by SetRows only while MeasureRowHeight is set;
    // left empty for the uniform-height case, which needs no per-row bookkeeping at all.
    private readonly List<float> _rowTops = new();

    // Row geometry within the scroll view's content panel. Set by the owner alongside its own layout
    // (both popups inset their rows differently), read on every rebind.
    public float RowX { get; set; }
    public float RowWidth { get; set; }
    public float TopPadding { get; set; }
    public float BottomPadding { get; set; }

    // Gives each row its own height instead of the uniform one this list was constructed with - for a
    // list whose labels wrap onto however many lines they need rather than being cut off at the row
    // width (see WrapRowText). Called once per row per SetRows, addressing rows by the same index the
    // label/click delegates use, so it must be set before the first SetRows and RowWidth (which is what
    // a wrapping owner measures against) must already be current when SetRows runs.
    public Func<int, float>? MeasureRowHeight { get; set; }

    // Whether row labels wrap onto further lines rather than overflowing past the row's own width. Only
    // read as pool slots are created, so it has to be set before the list is first synced; pair it with
    // MeasureRowHeight, since a wrapped label needs a row tall enough to show every line it produced.
    public bool WrapRowText { get; set; }

    public int Count => _rowCount;

    // Whether rows are individually measured (MeasureRowHeight) or all share the constructed row height.
    private bool Measured => _rowTops.Count > 0;

    // What the owner should size the scroll view's content panel to, so the paired scrollbar and
    // CanvasScrollView's own clamping see the full list rather than just the materialised part of it.
    public float ContentHeight => TopPadding + (Measured ? _rowTops[_rowTops.Count - 1] : _rowCount * _rowHeight) + BottomPadding;

    public CanvasVirtualRowList(UICommon ui, CanvasScrollView scrollView, CanvasPanel container, float rowHeight,
        Action<CanvasButton>? styleRow = null)
    {
        _ui = ui;
        _scrollView = scrollView;
        _container = container;
        _rowHeight = Mathf.Max(1f, rowHeight);
        _styleRow = styleRow;

        // On the scroll view rather than on the popup that owns this: a node's own OnUpdate handlers run
        // in the order they were added, and CanvasScrollView's wheel/clamp Poll is already registered on
        // it, so this runs immediately after the scroll position it depends on has been updated for this
        // frame. Registered on the owning popup instead, it would run a whole node earlier in the subtree
        // walk and so rebind against last frame's scroll offset.
        _scrollView.OnUpdate += Sync;
    }

    // Replaces the visible row set. count/label/onClick address the caller's own data by index; nothing
    // here holds a copy of it, so the caller is free to keep its entry list in whatever form it already
    // has.
    public void SetRows(int count, Func<int, string> label, Action<int> onClick)
    {
        _rowCount = Mathf.Max(0, count);
        _label = label;
        _onClick = onClick;

        // Measuring every row up front (rather than lazily, as rows are bound) is what lets any row's top
        // edge be known without materialising the ones above it - the whole point of virtualising. It is
        // bounded by the caller's page size, not by the full list length.
        _rowTops.Clear();
        if (MeasureRowHeight != null)
        {
            float top = 0f;
            _rowTops.Add(top);
            for (int i = 0; i < _rowCount; i++)
            {
                top += Mathf.Max(1f, MeasureRowHeight(i));
                _rowTops.Add(top);
            }
        }

        // The visible window can easily come out identical to the last one (a filter that narrowed the
        // list without scrolling it), but the entries behind it have changed, so the rows have to be
        // re-read even when Sync would otherwise consider itself up to date.
        _rebindPending = true;
    }

    // Brings the materialised rows in line with the current scroll offset. Called once per frame off the
    // scroll view (see the constructor) and again directly by the owner at the end of a rebuild, since a
    // rebuild changes the viewport and content heights this reads and the result should be on screen in
    // that same frame rather than one later.
    public void Sync()
    {
        float viewportHeight = _scrollView.Size.y;

        // Same clamp CanvasScrollView.Poll applies when content resizes, done here as well because this
        // has to agree with the scroll offset *now*: a rebuild that shortened the list leaves a stale
        // offset in place until that Poll next runs, and binding rows against it would scroll the list
        // past its own end for a frame.
        float maxScroll = Mathf.Max(0f, _container.Size.y - viewportHeight);
        Vector2 contentPosition = _container.LocalPosition;
        float clampedY = Mathf.Clamp(contentPosition.y, -maxScroll, 0f);
        if (clampedY != contentPosition.y)
        {
            _container.LocalPosition = new Vector2(contentPosition.x, clampedY);
        }

        float scrolled = -clampedY;
        int first;
        int count;
        if (Measured)
        {
            float top = scrolled - TopPadding;
            first = Mathf.Max(0, RowAt(top) - OverscanRows);
            int last = RowAt(top + viewportHeight) + OverscanRows;
            count = Mathf.Clamp(last - first + 1, 0, _rowCount - first);
        }
        else
        {
            first = Mathf.Max(0, Mathf.FloorToInt((scrolled - TopPadding) / _rowHeight) - OverscanRows);
            int window = Mathf.CeilToInt(viewportHeight / _rowHeight) + 1 + OverscanRows * 2;
            count = Mathf.Clamp(_rowCount - first, 0, window);
        }

        if (!_rebindPending && first == _boundFirst && count == _boundCount)
        {
            return;
        }

        _rebindPending = false;
        _boundFirst = first;
        _boundCount = count;

        EnsurePool(count);

        for (int slot = 0; slot < _pool.Count; slot++)
        {
            CanvasButton row = _pool[slot];
            if (slot >= count)
            {
                _boundIndices[slot] = -1;
                row.ClearHover();
                row.ActiveSelf = false;
                continue;
            }

            int index = first + slot;
            _boundIndices[slot] = index;

            // Every one of these setters is guarded against an unchanged value (see CanvasNode's
            // LocalPosition/Size and UnityEngine.UI.Text's own text setter), so a rebind that only moves
            // the window by a row or two leaves most of the pool's uGUI state - and its canvas geometry -
            // completely untouched.
            row.LocalPosition = new Vector2(RowX, TopPadding + (Measured ? _rowTops[index] : index * _rowHeight));
            row.Size = new Vector2(RowWidth, Measured ? _rowTops[index + 1] - _rowTops[index] : _rowHeight);
            row.Text.Text = _label!(index);
            row.ActiveSelf = true;
        }
    }

    // Index of the row the given offset (measured from the first row's top edge) falls in, clamped to the
    // list's own ends so an offset above or below the content still names a real row. Binary search rather
    // than a scan: this runs from Sync, i.e. potentially every frame while a list is being scrolled.
    private int RowAt(float offset)
    {
        int low = 0;
        int high = _rowCount - 1;
        while (low < high)
        {
            int mid = (low + high + 1) / 2;
            if (_rowTops[mid] <= offset)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        return Mathf.Max(0, low);
    }

    // Clears the hover highlight across the whole pool - for an owner hiding its popup, which leaves
    // whichever row was under the pointer highlighted with no exit event coming to undo it (see
    // CanvasButton.ClearHover). Deactivating a single row mid-scroll is handled in Sync itself.
    public void ClearHover()
    {
        foreach (CanvasButton row in _pool)
        {
            row.ClearHover();
        }
    }

    // Drops every pooled widget - for an owner tearing its popup down outright. Not needed on an ordinary
    // rebuild, which is the whole point of the pool.
    public void Clear()
    {
        foreach (CanvasButton row in _pool)
        {
            row.Destroy();
            _container.Remove(row);
        }

        _pool.Clear();
        _boundIndices.Clear();
        _rowTops.Clear();
        _rowCount = 0;
        _boundFirst = -1;
        _boundCount = -1;
    }

    // Grows the pool to the requested size and never shrinks it: the size needed is a function of the
    // viewport's height, which barely changes over a popup's life, so a pool that has settled stops
    // allocating entirely.
    private void EnsurePool(int required)
    {
        while (_pool.Count < required)
        {
            int slot = _pool.Count;
            CanvasButton row = _container.Add(new CanvasButton($"Row{slot}", _ui));
            _styleRow?.Invoke(row);
            row.Text.Alignment = TextAnchor.MiddleLeft;
            row.Text.Overflow = WrapRowText ? HorizontalWrapMode.Wrap : HorizontalWrapMode.Overflow;
            row.ActiveSelf = false;
            row.OnClicked += () =>
            {
                int index = _boundIndices[slot];
                if (index >= 0 && index < _rowCount)
                {
                    _onClick?.Invoke(index);
                }
            };

            // A pool grown before the owning tree has been built yet would otherwise build this widget
            // twice - once here and once when the container's own Build() recurses into its children.
            if (_container.GameObject != null)
            {
                row.Build();
            }

            _pool.Add(row);
            _boundIndices.Add(-1);
        }
    }
}
