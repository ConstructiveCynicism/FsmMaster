// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using UnityEngine;

namespace FsmMaster;

// File > "Import" popup - the read side of FsmExportDialog, in the same two groups under the same divider.
// An edit set arrives either as JSON off the clipboard (the counterpart to "Copy Edit Set To JSON") or from
// one of the named saves FsmSaveDataStore.ListSaveNames finds for the active tab's FsmKey; a graph layout
// (see FsmLayoutSet) arrives from the clipboard or from that key's own single stored layout file.
//
// The layout rows are buttons rather than a list because there is exactly one stored layout per FsmKey -
// there is no reason to keep two arrangements of one graph and pick between them the way there is to keep
// an "aggressive" and a "passive" preset. Loading one applies on top of what's on screen, per state, so a
// state the incoming layout doesn't mention keeps where it is.
//
// The saved-file list is rebuilt fresh every time it's shown rather than kept in sync incrementally,
// matching FsmOpenDropdown's own "only open briefly" reasoning - the list is small and this isn't a
// performance-sensitive path.
internal sealed class FsmImportDialog : CanvasPanel
{
    private const float Width = 240f;
    private const float RowHeight = 24f;
    private const float HeaderHeight = 22f;
    private const float ButtonHeight = 26f;
    private const float Padding = 8f;

    private readonly UICommon _ui;
    private readonly CanvasButton _anchorButton;
    private readonly CanvasText _headerText;
    private readonly CanvasButton _pasteButton;
    private readonly CanvasButton _pasteLayoutButton;
    private readonly CanvasButton _loadLayoutButton;
    private readonly CanvasText _rowsHeaderText;
    private readonly CanvasPanel _rowsContainer;
    private readonly List<CanvasNode> _rowNodes = new();

    // Where the saved-file list starts, and so what RebuildRows adds its own row height to - one value
    // rather than the same three-term sum repeated in the constructor, in Show and in the Size assignment.
    private readonly float _rowsTop;

    private string _fsmKey = "";

    // fsmKey, saveName - raised when the user clicks one of the listed saves.
    public event Action<string, string>? OnSelected;

    // fsmKey - raised by Paste From Clipboard; the handler is responsible for reading and parsing
    // GUIUtility.systemCopyBuffer itself (see FsmRightPanel.ConfirmPaste), same division of labor as
    // FsmExportDialog's OnCopyJson/OnCopyCSharp.
    public event Action<string>? OnPaste;

    // fsmKey - the layout half: from the clipboard, and from this key's own stored layout file.
    public event Action<string>? OnPasteLayout;
    public event Action<string>? OnLoadLayout;

    public FsmImportDialog(UICommon ui, CanvasButton anchorButton) : base("ImportDialog")
    {
        _ui = ui;
        _anchorButton = anchorButton;
        ActiveSelf = false;

        CanvasImage background = Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.DropdownBackground });
        background.AddBorder(ui.PanelBorder);

        float y = 0f;

        _headerText = Add(new CanvasText("Header", ui) { Text = "Import" });
        _headerText.LocalPosition = new Vector2(6f, y);
        _headerText.Size = new Vector2(Width - 12f, HeaderHeight);
        _headerText.Alignment = TextAnchor.MiddleLeft;
        y += HeaderHeight;

        _pasteButton = AddButton(ui, "PasteButton", "Paste Edit Set", y, () => Raise(OnPaste));
        y += ButtonHeight;

        // Everything between here and the saved-file list is the graph layout, which is recorded, loaded and
        // reset separately from the edits - see FsmLayoutSet.
        CanvasImage divider = Add(new CanvasImage("LayoutDivider", ui) { Tint = ui.PanelBorder });
        divider.LocalPosition = new Vector2(Padding, y + Padding * 0.5f);
        divider.Size = new Vector2(Width - Padding * 2f, 1f);
        y += Padding;

        _pasteLayoutButton = AddButton(ui, "PasteLayoutButton", "Paste Layout", y, () => Raise(OnPasteLayout));
        y += ButtonHeight;

        _loadLayoutButton = AddButton(ui, "LoadLayoutButton", "Load Saved Layout", y, () => Raise(OnLoadLayout));
        y += ButtonHeight + Padding;

        _rowsHeaderText = Add(new CanvasText("RowsHeader", ui) { Text = "Saved Files:" });
        _rowsHeaderText.LocalPosition = new Vector2(6f, y);
        _rowsHeaderText.Size = new Vector2(Width - 12f, HeaderHeight);
        _rowsHeaderText.Alignment = TextAnchor.MiddleLeft;
        _rowsHeaderText.Color = _ui.ReadOnlyColor;
        y += HeaderHeight;

        _rowsTop = y;
        _rowsContainer = Add(new CanvasPanel("Rows"));
        _rowsContainer.LocalPosition = new Vector2(0f, _rowsTop);

        Size = new Vector2(Width, _rowsTop + RowHeight);

        OnUpdate += CloseOnOutsideClick;
    }

    private CanvasButton AddButton(UICommon ui, string nodeName, string label, float y, Action onClicked)
    {
        CanvasButton button = Add(new CanvasButton(nodeName, ui));
        button.Text.Text = label;
        button.LocalPosition = new Vector2(Padding, y);
        button.Size = new Vector2(Width - Padding * 2f, ButtonHeight);
        button.OnClicked += () => onClicked();
        return button;
    }

    // Read at click time rather than captured, so a handler attached after construction is still reached.
    private void Raise(Action<string>? handler)
    {
        handler?.Invoke(_fsmKey);
        Hide();
    }

    public void Show(string fsmKey)
    {
        _fsmKey = fsmKey;

        RebuildRows(FsmSaveDataStore.ListSaveNames(fsmKey));

        LocalPosition = new Vector2(_anchorButton.LocalPosition.x, _anchorButton.LocalPosition.y + _anchorButton.Size.y + 4f);
        ActiveSelf = true;
        transform!.SetAsLastSibling();
    }

    private void Hide() => ActiveSelf = false;

    private void RebuildRows(List<string> saveNames)
    {
        foreach (CanvasNode node in _rowNodes)
        {
            node.Destroy();
            _rowsContainer.Remove(node);
        }

        _rowNodes.Clear();

        if (saveNames.Count == 0)
        {
            CanvasText empty = _rowsContainer.Add(new CanvasText("Empty", _ui) { Text = "(no saved configurations)" });
            empty.LocalPosition = new Vector2(6f, 0f);
            empty.Size = new Vector2(Width - 12f, RowHeight);
            empty.Alignment = TextAnchor.MiddleLeft;
            empty.Color = _ui.ReadOnlyColor;
            empty.Build();
            _rowNodes.Add(empty);
        }
        else
        {
            float y = 0f;
            foreach (string saveName in saveNames)
            {
                CanvasButton button = _rowsContainer.Add(new CanvasButton($"Row{_rowNodes.Count}", _ui));
                button.LocalPosition = new Vector2(0f, y);
                button.Size = new Vector2(Width, RowHeight);
                button.Text.Text = saveName;
                button.Text.Alignment = TextAnchor.MiddleLeft;
                button.Text.Overflow = HorizontalWrapMode.Overflow;
                button.OnClicked += () => Select(saveName);
                button.Build();

                y += RowHeight;
                _rowNodes.Add(button);
            }
        }

        Size = new Vector2(Width, _rowsTop + Mathf.Max(RowHeight, _rowNodes.Count * RowHeight));
    }

    private void Select(string saveName)
    {
        OnSelected?.Invoke(_fsmKey, saveName);
        Hide();
    }

    // Polls raw Input rather than routing through EventSystem, matching FsmOpenDropdown's own outside-
    // click handling - excludes clicks on the anchor Import button itself, since that click's own
    // OnClicked handler (opening this dialog) already decides the resulting state.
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
