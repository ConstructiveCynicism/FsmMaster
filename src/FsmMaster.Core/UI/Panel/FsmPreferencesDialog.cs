// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace FsmMaster;

// The Settings menu's Preferences popup - an in-game editor for the graph-rendering detail settings
// behind IFsmGraphPerformanceConfig plus the mod's keybinds, anchored below the Settings title the same
// way FsmExportDialog and FsmImportDialog anchor below theirs, and following the same show/hide/
// outside-click contract.
//
// These settings are the ones with no in-game home on most of the targets FsmMaster ships to: only the
// Silksong loader has a general settings UI (BepInEx's Configuration Manager) able to reach the render
// styles at all, and the value of being able to drop from Detailed to Standard boxes is highest at
// exactly the moment a large FSM's graph is already too expensive to sit through a restart for. The
// keybind rows are the same story from the other end - the HK generations with a mod-settings menu
// already offer a rebind there, but hk1221 has none at all, so without these its hotkeys could only be
// changed by editing a settings file between sessions.
//
// The two style rows cycle on click rather than opening a picker of their own. Each has three values or
// fewer, so a cycle reaches any of them in at most two clicks - cheaper to use, and much cheaper to
// build, than a third popup layered over this one.
internal sealed class FsmPreferencesDialog : CanvasPanel
{
    // 236 rather than something roomier so the dialog still fits between the owning panel's own 10px
    // content insets at that panel's minimum width (FsmRightPanel.MinPanelWidth, 260) - staying inside
    // the panel rect is what lets the graph overlay's vignette leave this popup alone, since the hole
    // already cut for the panel covers it. See the clamp in Show, which enforces the same at any width.
    private const float Width = 236f;
    private const float HeaderHeight = 22f;
    private const float RowHeight = 26f;
    private const float RowGap = 4f;
    private const float Padding = 8f;
    private const float EdgeMargin = 10f;
    private const float LabelWidth = 96f;
    private const float DotSize = 12f;

    // A keybind row is laid out as its name on one line and the binding button full-width on the next,
    // rather than as one of the label/value rows above: a modifier combo ("LeftControl + G") does not
    // fit the ~130px a value column leaves at this dialog's width, and a binding that renders clipped is
    // the one thing a rebinding UI must not do.
    private const float KeybindLabelHeight = 18f;

    private const string CapturePrompt = "Press a key...";

    private readonly IFsmGraphPerformanceConfig _performance;
    private readonly IFsmConfigValue<bool> _autoLoadConfig;
    private readonly CanvasButton _anchorButton;
    private readonly CanvasButton _lineStyleButton;
    private readonly CanvasButton _boxStyleButton;
    private readonly CanvasToggleDot _diagnosticsDot;
    private readonly CanvasToggleDot _autoLoadLastEditsDot;
    private readonly UICommon _ui;
    private readonly List<IFsmHotkey> _hotkeys;
    private readonly List<CanvasButton> _hotkeyButtons = new List<CanvasButton>();

    // Index into _hotkeys of the row currently listening for a key, or -1. See FsmHotkeyCapture for why
    // the mod-wide "a binding is being listened for" flag lives there rather than here.
    private int _capturingIndex = -1;

    public FsmPreferencesDialog(UICommon ui, IFsmGraphPerformanceConfig performance, IFsmConfigValue<bool> autoLoadConfig, List<IFsmHotkey> hotkeys, CanvasButton anchorButton) : base("PreferencesDialog")
    {
        _ui = ui;
        _performance = performance;
        _autoLoadConfig = autoLoadConfig;
        _hotkeys = hotkeys;
        _anchorButton = anchorButton;
        ActiveSelf = false;

        CanvasImage background = Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.DropdownBackground });
        background.AddBorder(ui.PanelBorder);

        CanvasText header = Add(new CanvasText("Header", ui) { Text = "Preferences" });
        header.Font = ui.HeaderFont;
        header.FontStyle = FontStyle.Bold;
        header.Alignment = TextAnchor.MiddleLeft;
        header.LocalPosition = new Vector2(Padding, Padding);
        header.Size = new Vector2(Width - Padding * 2f, HeaderHeight);

        float rowY = Padding * 2f + HeaderHeight;

        _lineStyleButton = AddSettingRow(ui, "Line Style", rowY, out _);
        _lineStyleButton.OnClicked += () =>
        {
            _performance.LineStyle.Value = NextLineStyle(_performance.LineStyle.Value);
            SyncValues();
        };

        rowY += RowHeight + RowGap;
        _boxStyleButton = AddSettingRow(ui, "Box Style", rowY, out _);
        _boxStyleButton.OnClicked += () =>
        {
            _performance.BoxStyle.Value = NextBoxStyle(_performance.BoxStyle.Value);
            SyncValues();
        };

        // Diagnostics is a plain on/off, laid out dot-then-label the same way Auto Load Last Edits is
        // below rather than through AddSettingRow's label/value columns, so the two checkable rows in
        // this dialog share one look instead of Diagnostics reading as a value picker next to it.
        rowY += RowHeight + RowGap;
        CanvasButton diagnosticsRow = Add(new CanvasButton("DiagnosticsRow", ui));
        diagnosticsRow.Text.Text = "";
        diagnosticsRow.NormalTint = Color.clear;
        diagnosticsRow.Tint = Color.clear;
        diagnosticsRow.RemoveBorder();
        diagnosticsRow.LocalPosition = new Vector2(Padding, rowY);
        diagnosticsRow.Size = new Vector2(Width - Padding * 2f, RowHeight);
        diagnosticsRow.OnClicked += ToggleDiagnostics;

        CanvasText diagnosticsLabel = Add(new CanvasText("DiagnosticsLabel", ui) { Text = "Diagnostics" });
        diagnosticsLabel.Alignment = TextAnchor.MiddleLeft;
        diagnosticsLabel.Overflow = HorizontalWrapMode.Overflow;
        diagnosticsLabel.LocalPosition = new Vector2(Padding + DotSize + 6f, rowY);
        diagnosticsLabel.Size = new Vector2(Width - Padding * 2f - DotSize - 6f, RowHeight);

        _diagnosticsDot = Add(new CanvasToggleDot("DiagnosticsDot", ui));
        _diagnosticsDot.LocalPosition = new Vector2(Padding, rowY + (RowHeight - DotSize) / 2f);
        _diagnosticsDot.Size = new Vector2(DotSize, DotSize);
        _diagnosticsDot.OnClicked += ToggleDiagnostics;

        // Auto Load Last Edits is a global toggle, not tied to any one tab's FSM (the old "Auto Load
        // Config" row, formerly its own checkable row on the Settings menu). Default-on per
        // autoLoadConfig's own default - see each loader's settings wiring. Laid out dot-then-label
        // rather than through AddSettingRow's label/value columns: the label text is too long to fit
        // AddSettingRow's fixed LabelWidth without wrapping onto a second line and colliding with
        // whatever's laid out below it.
        rowY += RowHeight + RowGap;
        CanvasButton autoLoadRow = Add(new CanvasButton("AutoLoadLastEditsRow", ui));
        autoLoadRow.Text.Text = "";
        autoLoadRow.NormalTint = Color.clear;
        autoLoadRow.Tint = Color.clear;
        autoLoadRow.RemoveBorder();
        autoLoadRow.LocalPosition = new Vector2(Padding, rowY);
        autoLoadRow.Size = new Vector2(Width - Padding * 2f, RowHeight);
        autoLoadRow.OnClicked += ToggleAutoLoadLastEdits;

        CanvasText autoLoadLabel = Add(new CanvasText("AutoLoadLastEditsLabel", ui) { Text = "Auto Load Last Edits" });
        autoLoadLabel.Alignment = TextAnchor.MiddleLeft;
        autoLoadLabel.Overflow = HorizontalWrapMode.Overflow;
        autoLoadLabel.LocalPosition = new Vector2(Padding + DotSize + 6f, rowY);
        autoLoadLabel.Size = new Vector2(Width - Padding * 2f - DotSize - 6f, RowHeight);

        _autoLoadLastEditsDot = Add(new CanvasToggleDot("AutoLoadLastEditsDot", ui));
        _autoLoadLastEditsDot.LocalPosition = new Vector2(Padding, rowY + (RowHeight - DotSize) / 2f);
        _autoLoadLastEditsDot.Size = new Vector2(DotSize, DotSize);
        _autoLoadLastEditsDot.OnClicked += ToggleAutoLoadLastEdits;

        rowY += RowHeight + RowGap;
        rowY = AddKeybindSection(ui, rowY);

        // Set last rather than up front: how tall this dialog is depends on how many hotkeys the loader
        // handed over. A background sizes itself off its parent when the tree is built, which is well
        // after this constructor returns, so nothing here needs re-laying out.
        Size = new Vector2(Width, rowY + Padding);

        OnUpdate += PollHotkeyCapture;
        OnUpdate += CloseOnOutsideClick;
    }

    // The keybind list, under its own divider and sub-header. Returns the y the next thing would start
    // at, so the caller sizes the dialog off one running value whether or not this section exists.
    private float AddKeybindSection(UICommon ui, float rowY)
    {
        if (_hotkeys.Count == 0)
        {
            return rowY;
        }

        CanvasImage divider = Add(new CanvasImage("KeybindsDivider", ui) { Tint = ui.PanelBorder });
        divider.LocalPosition = new Vector2(Padding, rowY);
        divider.Size = new Vector2(Width - Padding * 2f, 1f);

        rowY += 1f + RowGap;

        CanvasText keybindsHeader = Add(new CanvasText("KeybindsHeader", ui) { Text = "Keybinds" });
        keybindsHeader.Font = ui.HeaderFont;
        keybindsHeader.FontStyle = FontStyle.Bold;
        keybindsHeader.Alignment = TextAnchor.MiddleLeft;
        keybindsHeader.LocalPosition = new Vector2(Padding, rowY);
        keybindsHeader.Size = new Vector2(Width - Padding * 2f, HeaderHeight);

        rowY += HeaderHeight + RowGap;

        for (int i = 0; i < _hotkeys.Count; i++)
        {
            int index = i;
            string nodeName = $"Keybind{index}";

            CanvasText label = Add(new CanvasText($"{nodeName}Label", ui) { Text = _hotkeys[index].DisplayName });
            label.Alignment = TextAnchor.MiddleLeft;
            label.Overflow = HorizontalWrapMode.Overflow;
            label.LocalPosition = new Vector2(Padding, rowY);
            label.Size = new Vector2(Width - Padding * 2f, KeybindLabelHeight);

            rowY += KeybindLabelHeight;

            CanvasButton bindButton = Add(new CanvasButton($"{nodeName}Value", ui));
            bindButton.LocalPosition = new Vector2(Padding, rowY);
            bindButton.Size = new Vector2(Width - Padding * 2f, RowHeight);
            bindButton.OnClicked += () => BeginCapture(index);
            _hotkeyButtons.Add(bindButton);

            rowY += RowHeight + RowGap;
        }

        CanvasText hint = Add(new CanvasText("KeybindsHint", ui) { Text = "Backspace clears, Escape cancels." });
        hint.Alignment = TextAnchor.MiddleLeft;
        hint.Overflow = HorizontalWrapMode.Overflow;
        hint.FontSize = 11;
        hint.Color = ui.ReadOnlyColor;
        hint.LocalPosition = new Vector2(Padding, rowY);
        hint.Size = new Vector2(Width - Padding * 2f, KeybindLabelHeight);

        return rowY + KeybindLabelHeight;
    }

    // One "Label   [ value ]" row. Returns the value control so the caller can wire its click, and
    // reports where that control starts so a row using something other than the button (the check dot)
    // can line up with the ones that do.
    private CanvasButton AddSettingRow(UICommon ui, string label, float y, out float valueX)
    {
        string nodeName = label.Replace(" ", "");

        CanvasText labelText = Add(new CanvasText($"{nodeName}Label", ui));
        labelText.Text = label;
        labelText.Alignment = TextAnchor.MiddleLeft;
        labelText.LocalPosition = new Vector2(Padding, y);
        labelText.Size = new Vector2(LabelWidth, RowHeight);

        valueX = Padding + LabelWidth;

        CanvasButton valueButton = Add(new CanvasButton($"{nodeName}Value", ui));
        valueButton.LocalPosition = new Vector2(valueX, y);
        valueButton.Size = new Vector2(Width - valueX - Padding, RowHeight);
        return valueButton;
    }

    private void ToggleDiagnostics()
    {
        _performance.DiagnosticsEnabled.Value = !_performance.DiagnosticsEnabled.Value;
        SyncValues();
    }

    private void ToggleAutoLoadLastEdits()
    {
        _autoLoadConfig.Value = !_autoLoadConfig.Value;
        SyncValues();
    }

    // Clicking the row already listening stops listening, so a row armed by accident can be backed out
    // of with the same click that armed it.
    private void BeginCapture(int index)
    {
        if (_capturingIndex == index)
        {
            CancelCapture();
            return;
        }

        _capturingIndex = index;
        FsmHotkeyCapture.Begin();
        SyncValues();
    }

    private void CancelCapture()
    {
        if (_capturingIndex < 0)
        {
            return;
        }

        _capturingIndex = -1;
        FsmHotkeyCapture.Cancel();
        SyncValues();
    }

    // Escape and Backspace are handled ahead of the general scan, which is what reserves them: Escape
    // can't be bound (it's how a mis-clicked row is escaped) and Backspace/Delete unbind instead of
    // binding themselves.
    private void PollHotkeyCapture()
    {
        if (_capturingIndex < 0)
        {
            return;
        }

        if (Input.GetKeyDown(KeyCode.Escape))
        {
            CancelCapture();
            return;
        }

        if (Input.GetKeyDown(KeyCode.Backspace) || Input.GetKeyDown(KeyCode.Delete))
        {
            ApplyCapture(KeyCode.None, ArrayPolyfill.Empty<KeyCode>());
            return;
        }

        if (FsmHotkeyCapture.TryReadKey(out KeyCode key))
        {
            ApplyCapture(
                key,
                _hotkeys[_capturingIndex].SupportsModifiers
                    ? FsmHotkeyCapture.ReadHeldModifiers()
                    : ArrayPolyfill.Empty<KeyCode>());
        }
    }

    private void ApplyCapture(KeyCode key, KeyCode[] modifiers)
    {
        _hotkeys[_capturingIndex].Rebind(key, modifiers);
        _capturingIndex = -1;
        FsmHotkeyCapture.End();
        SyncValues();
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
        // Read fresh on every open rather than only when this dialog itself writes them: on the Silksong
        // loader these are live ConfigEntrys that Configuration Manager (or a reloaded config file) can
        // change behind this popup's back while it's closed.
        SyncValues();

        // Clamped inside the owning panel rather than hung straight off the anchor the way the File
        // menu's dialogs are: the Settings title is the rightmost one in the menu bar, far enough along
        // that an unclamped popup this wide would hang off the panel at any width.
        float parentWidth = Parent != null ? Parent.Size.x : Width + EdgeMargin * 2f;
        float maxX = Mathf.Max(EdgeMargin, parentWidth - EdgeMargin - Width);

        LocalPosition = new Vector2(
            Mathf.Clamp(_anchorButton.LocalPosition.x, EdgeMargin, maxX),
            _anchorButton.LocalPosition.y + _anchorButton.Size.y + 4f);
        ActiveSelf = true;
        transform!.SetAsLastSibling();
    }

    // Drops any in-progress capture rather than leaving it armed behind a closed dialog, where it would
    // keep swallowing the overlay hotkey with no visible row to explain why.
    public void Hide()
    {
        CancelCapture();
        ActiveSelf = false;
    }

    private void SyncValues()
    {
        _lineStyleButton.Text.Text = _performance.LineStyle.Value.ToString();
        _boxStyleButton.Text.Text = _performance.BoxStyle.Value.ToString();
        _diagnosticsDot.On = _performance.DiagnosticsEnabled.Value;
        _autoLoadLastEditsDot.On = _autoLoadConfig.Value;

        for (int i = 0; i < _hotkeyButtons.Count; i++)
        {
            CanvasButton button = _hotkeyButtons[i];
            if (i == _capturingIndex)
            {
                button.Text.Text = CapturePrompt;
                button.Text.Color = _ui.AccentColor;
                continue;
            }

            string binding = _hotkeys[i].Describe();
            button.Text.Text = binding;
            button.Text.Color = binding == FsmHotkeyText.Unbound ? _ui.ReadOnlyColor : _ui.TextColor;
        }
    }

    // Written out rather than derived from Enum.GetValues so the cycle order is the declaration order
    // (most detailed to cheapest) by construction, and stays that way if a value is ever inserted in the
    // middle of either enum.
    private static GraphLineStyle NextLineStyle(GraphLineStyle style)
    {
        switch (style)
        {
            case GraphLineStyle.Thick: return GraphLineStyle.Thin;
            case GraphLineStyle.Thin: return GraphLineStyle.Straight;
            default: return GraphLineStyle.Thick;
        }
    }

    private static GraphBoxStyle NextBoxStyle(GraphBoxStyle style) =>
        style == GraphBoxStyle.Detailed ? GraphBoxStyle.Standard : GraphBoxStyle.Detailed;

    // Polls raw Input rather than routing through EventSystem, matching every other popup anchored in
    // this panel - excludes clicks on the anchor title button itself, since that click's own handler
    // already decides the resulting state.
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
