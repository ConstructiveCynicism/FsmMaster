// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using UnityEngine;

namespace FsmMaster;

// A small fixed list of on/off rows under one header, anchored below a menu-bar title the same way
// FsmPreferencesDialog is - used for the View menu's Panels and Docks rows, which used to expand inline
// as FsmMenuDropdown submenus. Rows are declared once at construction (see AddRow) and the dialog is
// sized to fit them immediately after, unlike FsmMenuDropdown's own rows, which can appear/disappear at
// runtime as a group expands - nothing here ever changes row count after construction.
internal sealed class FsmToggleListDialog : CanvasPanel
{
    private const float Width = 200f;
    private const float HeaderHeight = 22f;
    private const float RowHeight = 24f;
    private const float RowGap = 2f;
    private const float Padding = 8f;
    private const float EdgeMargin = 10f;
    private const float DotSize = 12f;

    private readonly UICommon _ui;
    private readonly CanvasButton _anchorButton;
    private readonly Action<string> _onRefused;
    private readonly List<ToggleRow> _rows = new();

    private sealed class ToggleRow
    {
        public readonly Func<bool> Read;
        public readonly Action<bool> Write;
        public readonly Func<string?>? RefuseTurningOff;
        public readonly CanvasToggleDot Dot;

        public ToggleRow(Func<bool> read, Action<bool> write, Func<string?>? refuseTurningOff, CanvasToggleDot dot)
        {
            Read = read;
            Write = write;
            RefuseTurningOff = refuseTurningOff;
            Dot = dot;
        }
    }

    public FsmToggleListDialog(UICommon ui, string header, CanvasButton anchorButton, Action<string> onRefused) : base($"{header}Dialog")
    {
        _ui = ui;
        _anchorButton = anchorButton;
        _onRefused = onRefused;
        ActiveSelf = false;
        Size = new Vector2(Width, HeaderHeight + Padding * 2f);

        CanvasImage background = Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.DropdownBackground });
        background.AddBorder(ui.PanelBorder);

        CanvasText headerText = Add(new CanvasText("Header", ui) { Text = header });
        headerText.Font = ui.HeaderFont;
        headerText.FontStyle = FontStyle.Bold;
        headerText.Alignment = TextAnchor.MiddleLeft;
        headerText.LocalPosition = new Vector2(Padding, Padding);
        headerText.Size = new Vector2(Width - Padding * 2f, HeaderHeight);

        OnUpdate += CloseOnOutsideClick;
    }

    // Appends one checkable row and grows the dialog to fit it. refuseTurningOff, when given, is
    // consulted only on a click that would turn the row off (never on) and returns the status message to
    // show instead of toggling - the Docks dialog uses this to keep at least one sub-tab visible, the
    // same rule FsmRightPanel.AddDockRow enforced when Docks was still an inline submenu.
    public void AddRow(string label, Func<bool> read, Action<bool> write, Func<string?>? refuseTurningOff = null)
    {
        string nodeName = label.Replace(" ", "");
        float y = Padding * 2f + HeaderHeight + _rows.Count * (RowHeight + RowGap);

        CanvasButton row = Add(new CanvasButton($"{nodeName}Row", _ui));
        row.NormalTint = Color.clear;
        row.Tint = Color.clear;
        row.RemoveBorder();
        row.Text.Text = "";
        row.LocalPosition = new Vector2(Padding, y);
        row.Size = new Vector2(Width - Padding * 2f, RowHeight);

        CanvasText labelText = Add(new CanvasText($"{nodeName}Label", _ui));
        labelText.Text = label;
        labelText.Alignment = TextAnchor.MiddleLeft;
        labelText.LocalPosition = new Vector2(Padding + DotSize + 6f, y);
        labelText.Size = new Vector2(Width - Padding * 2f - DotSize - 6f, RowHeight);

        CanvasToggleDot dot = Add(new CanvasToggleDot($"{nodeName}Dot", _ui));
        dot.LocalPosition = new Vector2(Padding, y + (RowHeight - DotSize) / 2f);
        dot.Size = new Vector2(DotSize, DotSize);

        var toggleRow = new ToggleRow(read, write, refuseTurningOff, dot);
        _rows.Add(toggleRow);

        row.OnClicked += () => Toggle(toggleRow);
        dot.OnClicked += () => Toggle(toggleRow);

        Size = new Vector2(Width, y + RowHeight + Padding);
    }

    private void Toggle(ToggleRow row)
    {
        if (row.Read() && row.RefuseTurningOff != null)
        {
            string? refusal = row.RefuseTurningOff();
            if (refusal != null)
            {
                _onRefused(refusal);
                return;
            }
        }

        row.Write(!row.Read());
        SyncValues();
    }

    private void SyncValues()
    {
        foreach (ToggleRow row in _rows)
        {
            row.Dot.On = row.Read();
        }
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

    public void Show()
    {
        SyncValues();

        float parentWidth = Parent != null ? Parent.Size.x : Width + EdgeMargin * 2f;
        float maxX = Mathf.Max(EdgeMargin, parentWidth - EdgeMargin - Width);

        LocalPosition = new Vector2(
            Mathf.Clamp(_anchorButton.LocalPosition.x, EdgeMargin, maxX),
            _anchorButton.LocalPosition.y + _anchorButton.Size.y + 4f);
        ActiveSelf = true;
        transform!.SetAsLastSibling();
    }

    public void Hide() => ActiveSelf = false;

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
