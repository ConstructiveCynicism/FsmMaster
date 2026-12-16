// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace FsmMaster;

// One drop-down list of rows hung under a menu-bar title button - File/Edit/View/Settings, see
// FsmRightPanel's own menu bar. Rows are declared once at construction and never rebuilt, so opening a
// menu allocates nothing; the show/hide contract (an anchor button, raw-Input outside-click polling,
// SetAsLastSibling on reveal) deliberately matches FsmExportDialog/FsmImportDialog/FsmOpenDropdown rather
// than introducing a second popup convention alongside them.
//
// A row is a full-width transparent CanvasButton with an empty label, plus a separate CanvasText for
// the visible text: the text is non-interactable, so it never steals the click, and it can be indented
// past the check-mark column (which a CanvasButton's own centered label cannot be). A row with no
// action is that CanvasText alone, greyed - never a button - so nothing inert ever lights up under the
// pointer. A command row closes the menu on click; a checkable one deliberately doesn't, so a check can
// be seen to flip and several can be set in one visit.
//
// A submenu (AddSubmenu) expands INLINE, indenting its rows beneath the header that owns them, rather
// than flying out sideways as a popup of its own. That's a size decision, not a stylistic one: the
// owning panel is 355px wide by default and can be dragged down to 260, and these menus are 168 wide -
// so a side flyout has room on neither the left nor the right without either overlapping its own parent
// menu or escaping the panel rect. Escaping would additionally cost it a vignette hole of its own (the
// hole cut for the panel is what currently covers every popup in here - see
// FsmRightPanel.OpenDropdownScreenRect for the one exception and what it takes), which would have to be
// plumbed through all three loaders' OnGUI. Expanding in place needs none of that.
internal sealed class FsmMenuDropdown : CanvasPanel
{
    private const float Width = 168f;
    private const float RowHeight = 22f;
    private const float Padding = 4f;

    // Left gutter every row's label clears, whether or not that row has a check dot, so labels stay
    // aligned down the menu instead of stepping in and out around the checkable ones.
    private const float LabelIndent = 20f;
    private const float DotSize = 10f;
    private const float MarkerWidth = 12f;
    private const float AnchorGap = 4f;

    // How far an expanded submenu's own rows are pushed in from their header's left edge.
    private const float GroupIndent = 12f;

    // Matches FsmRightPanel's own 10px content inset, so a clamped menu lines up with the panel content
    // rather than touching its border.
    private const float EdgeMargin = 10f;

    private readonly UICommon _ui;
    private readonly CanvasButton _anchorButton;
    private readonly CanvasImage _background;

    // Every row in declaration order, which is also top-to-bottom order - see LayoutRows, the single
    // place row positions and visibility are decided.
    private readonly List<RowEntry> _rows = new();

    public bool IsOpen => ActiveSelf;

    // Handle to one already-built row, returned by AddRow so the owner can drive a checkable row's dot
    // without this class needing a name-to-row lookup. SetOn is a no-op for a row that has no dot.
    internal sealed class Row
    {
        private readonly CanvasToggleDot? _dot;

        internal Row(CanvasToggleDot? dot)
        {
            _dot = dot;
        }

        public void SetOn(bool on)
        {
            if (_dot != null)
            {
                _dot.On = on;
            }
        }
    }

    // A named, collapsible group of rows within the menu. Rows are added to it exactly as they'd be
    // added to the menu itself - the only difference is that they're indented and hidden while the
    // group is collapsed.
    internal sealed class Submenu
    {
        private readonly FsmMenuDropdown _menu;

        internal CanvasText? Marker;
        internal bool Expanded;

        internal Submenu(FsmMenuDropdown menu)
        {
            _menu = menu;
        }

        public Row AddRow(string label, Action? onClick, bool checkable = false) =>
            _menu.AddRow(label, onClick, checkable, this);
    }

    // One row's widgets, each with the y offset it sits at within the row, so LayoutRows can move a
    // whole row by rewriting one number per widget - the check dot's own vertical centering and the
    // label's flush-to-row-top placement both survive the move without being recomputed.
    private sealed class RowEntry
    {
        public readonly List<CanvasNode> Widgets = new();
        public readonly List<float> OffsetsY = new();

        // The group this row belongs to (null for a top-level row), and the group this row is the
        // header of (null for anything but a submenu header). A header is never itself inside another
        // group - this menu supports one level of nesting, which is all it's asked for.
        public Submenu? Group;
        public Submenu? Owner;

        public void Add(CanvasNode node, float offsetY)
        {
            Widgets.Add(node);
            OffsetsY.Add(offsetY);
        }
    }

    public FsmMenuDropdown(UICommon ui, string name, CanvasButton anchorButton) : base(name)
    {
        _ui = ui;
        _anchorButton = anchorButton;
        ActiveSelf = false;
        Size = new Vector2(Width, Padding * 2f);

        _background = Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.DropdownBackground });
        _background.AddBorder(ui.PanelBorder);

        OnUpdate += CloseOnOutsideClick;
    }

    // Appends a row and grows the menu to fit it. A null onClick makes the row inert (greyed, no click
    // target) - that's how a command whose backing implementation doesn't exist yet still takes its
    // final place in the menu. checkable gives the row an on/off dot and keeps the menu open when it's
    // clicked, since a check that vanishes the instant it flips can't be read. group is set only by
    // Submenu.AddRow, and puts the row inside that group.
    public Row AddRow(string label, Action? onClick, bool checkable = false, Submenu? group = null)
    {
        BuildRow(label, onClick, checkable, group, isHeaderFor: null, out CanvasToggleDot? dot);
        return new Row(dot);
    }

    // Appends a collapsible header row and returns the group it opens, for the caller to fill with
    // Submenu.AddRow exactly as it would fill this menu. Collapsed to start with, so a menu opens at the
    // same size every time regardless of what was expanded last.
    public Submenu AddSubmenu(string label)
    {
        var group = new Submenu(this);
        BuildRow(label, null, checkable: false, group: null, isHeaderFor: group, out _);
        return group;
    }

    // The disclosure marker is ASCII ">" / "v" rather than a "▸"/"▾"-style pair on purpose: the graph's
    // labels are baked out of the same dynamic font's atlas and non-Latin glyph coverage isn't verified
    // across all five targets, so nothing here reaches past the ASCII range the rest of the UI already
    // relies on.
    private void BuildRow(string label, Action? onClick, bool checkable, Submenu? group, Submenu? isHeaderFor, out CanvasToggleDot? dot)
    {
        string nodeName = label.Replace(" ", "");
        float indent = group != null ? GroupIndent : 0f;
        float innerWidth = Width - Padding * 2f - indent;

        // A header row has no onClick of its own but is still a live click target, so it gets a button
        // and full-strength label text the same as a command row would.
        bool enabled = onClick != null || isHeaderFor != null;

        var entry = new RowEntry { Group = group, Owner = isHeaderFor };

        if (enabled)
        {
            CanvasButton row = Add(new CanvasButton($"{nodeName}Row", _ui));

            // NormalTint has to be assigned before Tint: the constructor already set Tint from the
            // shared ButtonNormal palette, so only this second assignment gets the row to its
            // transparent resting state. RemoveBorder drops the resting border but leaves
            // CanvasButton's own hover border (a separate child), which is exactly the "flat until
            // hovered" look a menu row wants.
            row.NormalTint = Color.clear;
            row.Tint = Color.clear;
            row.RemoveBorder();
            row.LocalPosition = new Vector2(Padding + indent, 0f);
            row.Size = new Vector2(innerWidth, RowHeight);
            row.Text.Text = "";

            if (isHeaderFor != null)
            {
                row.OnClicked += () => ToggleGroup(isHeaderFor);
            }
            else if (onClick != null)
            {
                row.OnClicked += () => RunRowAction(onClick, checkable);
            }

            entry.Add(row, 0f);
        }

        CanvasText labelText = Add(new CanvasText($"{nodeName}Label", _ui));
        labelText.Text = label;
        labelText.Color = enabled ? _ui.TextColor : _ui.ReadOnlyColor;
        labelText.Alignment = TextAnchor.MiddleLeft;
        labelText.Overflow = HorizontalWrapMode.Overflow;
        labelText.LocalPosition = new Vector2(Padding + indent + LabelIndent, 0f);
        labelText.Size = new Vector2(innerWidth - LabelIndent - (isHeaderFor != null ? MarkerWidth : 0f), RowHeight);
        entry.Add(labelText, 0f);

        if (isHeaderFor != null)
        {
            CanvasText marker = Add(new CanvasText($"{nodeName}Marker", _ui));
            marker.Text = ">";
            marker.Color = labelText.Color;
            marker.Alignment = TextAnchor.MiddleRight;
            marker.Overflow = HorizontalWrapMode.Overflow;
            marker.LocalPosition = new Vector2(Width - Padding - MarkerWidth, 0f);
            marker.Size = new Vector2(MarkerWidth, RowHeight);
            entry.Add(marker, 0f);
            isHeaderFor.Marker = marker;
        }

        dot = null;
        if (checkable)
        {
            // Added after the row button so it sits in front of it and stays clickable - the button is
            // transparent but does block raycasts, so a dot behind it could be seen and not hit. Wired
            // to the same action for that reason.
            dot = Add(new CanvasToggleDot($"{nodeName}Dot", _ui));
            dot.LocalPosition = new Vector2(Padding + indent + (LabelIndent - DotSize) / 2f, 0f);
            dot.Size = new Vector2(DotSize, DotSize);
            dot.Tint = enabled ? _ui.AccentColor : _ui.ReadOnlyColor;
            if (onClick != null)
            {
                CanvasToggleDot clickedDot = dot;
                clickedDot.OnClicked += () => RunRowAction(onClick, checkable);
            }

            entry.Add(dot, (RowHeight - DotSize) / 2f);
        }

        _rows.Add(entry);
        LayoutRows();
    }

    // Assigns every row its position, hides the ones inside a collapsed group, and sizes the menu to
    // whatever's left showing. The single place any of that is decided, so adding a row at construction
    // and expanding a group at runtime go through exactly the same code.
    private void LayoutRows()
    {
        float y = Padding;

        foreach (RowEntry entry in _rows)
        {
            bool visible = entry.Group == null || entry.Group.Expanded;

            for (int i = 0; i < entry.Widgets.Count; i++)
            {
                CanvasNode widget = entry.Widgets[i];
                widget.ActiveSelf = visible;
                if (visible)
                {
                    widget.LocalPosition = new Vector2(widget.LocalPosition.x, y + entry.OffsetsY[i]);
                }
            }

            if (visible)
            {
                y += RowHeight;
            }
        }

        Size = new Vector2(Width, y + Padding);

        // IsBackground only copies the parent's Size once, at Build() time (see CanvasImage.Build), and
        // this menu's height changes with every row added and every group expanded - without this the
        // background/border would stay at the size it was last built at, leaving row labels drawn
        // straight over whatever the menu is floating above.
        _background.Size = Size;
    }

    private void ToggleGroup(Submenu group)
    {
        group.Expanded = !group.Expanded;

        if (group.Marker != null)
        {
            group.Marker.Text = group.Expanded ? "v" : ">";
        }

        LayoutRows();
    }

    private void RunRowAction(Action onClick, bool checkable)
    {
        onClick();

        if (!checkable)
        {
            Hide();
        }
    }

    public void Toggle()
    {
        if (IsOpen)
        {
            Hide();
        }
        else
        {
            Show();
        }
    }

    public void Show()
    {
        PositionUnderAnchor();
        ActiveSelf = true;
        transform!.SetAsLastSibling();
    }

    public void Hide() => ActiveSelf = false;

    // Hangs this menu just below its title button, clamped so it never spills past the owning panel's
    // right edge - the rightmost title's menu would otherwise hang outside the panel once it's resized
    // toward its minimum width. Staying inside the panel's rect is also what lets the graph overlay's
    // vignette leave this popup alone: the hole it already cuts for the panel covers it, unlike
    // FsmRightPanel.OpenDropdownScreenRect, which exists precisely because that popup does escape the
    // rect - and is the reason submenus expand inline instead of flying out (see the class comment).
    //
    // Public because the owner re-runs it on every panel resize/resolution change, not just on open.
    public void PositionUnderAnchor()
    {
        float parentWidth = Parent != null ? Parent.Size.x : Width + EdgeMargin * 2f;
        float maxX = Mathf.Max(EdgeMargin, parentWidth - EdgeMargin - Width);

        LocalPosition = new Vector2(
            Mathf.Clamp(_anchorButton.LocalPosition.x, EdgeMargin, maxX),
            _anchorButton.LocalPosition.y + _anchorButton.Size.y + AnchorGap);
    }

    // Polls raw Input rather than routing through EventSystem, matching the other popups anchored in
    // this panel - excludes clicks on the anchor title button itself, since that click's own OnClicked
    // handler already decides the resulting state. uGUI raises PointerClick on mouse-up, so a row click
    // that opens another popup is never undone by this check firing on the same frame.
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
}
