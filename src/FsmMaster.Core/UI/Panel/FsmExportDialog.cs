// SPDX-License-Identifier: EUPL-1.2
using System;
using UnityEngine;

namespace FsmMaster;

// File > "Export Edit Set" popup - the active tab's three ways to get its edit set out of the mod: save
// it to a named disk slot, or copy it to the clipboard as JSON or as a C# snippet (see
// FsmSaveDataStore.ToJson / FsmCSharpExporter.ToCSharp). Grown out of what used to be three separate File
// menu rows (one of them a save-name popup of its own) folded into one dialog, since all three act on the
// same "active tab's current edit set" and only Save actually needs the name field. Concept modeled on
// FsmOpenDropdown's own show/hide/outside-click pattern, matching FsmSaveDialog/FsmLoadDialog before it.
internal sealed class FsmExportDialog : CanvasPanel
{
    private const float Width = 240f;
    private const float HeaderHeight = 22f;
    private const float FieldHeight = 26f;
    private const float ButtonHeight = 26f;
    private const float Padding = 8f;

    private readonly CanvasButton _anchorButton;
    private readonly CanvasText _headerText;
    private readonly CanvasTextField _nameField;
    private readonly CanvasButton _saveButton;
    private readonly CanvasButton _copyJsonButton;
    private readonly CanvasButton _copyCSharpButton;

    private string _sceneName = "";
    private string _fsmKey = "";

    // sceneName, fsmKey, saveName - raised once the user confirms a non-blank name, either by clicking
    // Save Edit Set or pressing Enter in the field.
    public event Action<string, string, string>? OnSave;

    // fsmKey - raised by Copy As JSON / Copy As C#, which need no name.
    public event Action<string>? OnCopyJson;
    public event Action<string>? OnCopyCSharp;

    public FsmExportDialog(UICommon ui, CanvasButton anchorButton) : base("ExportDialog")
    {
        _anchorButton = anchorButton;
        ActiveSelf = false;
        Size = new Vector2(Width, HeaderHeight + FieldHeight + ButtonHeight * 3f + Padding * 6f);

        CanvasImage background = Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.DropdownBackground });
        background.AddBorder(ui.PanelBorder);

        _headerText = Add(new CanvasText("Header", ui) { Text = "Export edit set" });
        _headerText.LocalPosition = new Vector2(Padding, Padding);
        _headerText.Size = new Vector2(Width - Padding * 2f, HeaderHeight);
        _headerText.Alignment = TextAnchor.MiddleLeft;

        _nameField = Add(new CanvasTextField("NameField", ui));
        _nameField.LocalPosition = new Vector2(Padding, Padding * 2f + HeaderHeight);
        _nameField.Size = new Vector2(Width - Padding * 2f, FieldHeight);
        _nameField.OnSubmit += _ => ConfirmSave();

        _saveButton = Add(new CanvasButton("SaveButton", ui));
        _saveButton.Text.Text = "Save Edit Set To File";
        _saveButton.LocalPosition = new Vector2(Padding, Padding * 3f + HeaderHeight + FieldHeight);
        _saveButton.Size = new Vector2(Width - Padding * 2f, ButtonHeight);
        _saveButton.OnClicked += ConfirmSave;

        _copyJsonButton = Add(new CanvasButton("CopyJsonButton", ui));
        _copyJsonButton.Text.Text = "Copy Edit Set To JSON";
        _copyJsonButton.LocalPosition = new Vector2(Padding, Padding * 4f + HeaderHeight + FieldHeight + ButtonHeight);
        _copyJsonButton.Size = new Vector2(Width - Padding * 2f, ButtonHeight);
        _copyJsonButton.OnClicked += () => { OnCopyJson?.Invoke(_fsmKey); Hide(); };

        _copyCSharpButton = Add(new CanvasButton("CopyCSharpButton", ui));
        _copyCSharpButton.Text.Text = "Copy Edit Set To C#";
        _copyCSharpButton.LocalPosition = new Vector2(Padding, Padding * 5f + HeaderHeight + FieldHeight + ButtonHeight * 2f);
        _copyCSharpButton.Size = new Vector2(Width - Padding * 2f, ButtonHeight);
        _copyCSharpButton.OnClicked += () => { OnCopyCSharp?.Invoke(_fsmKey); Hide(); };

        OnUpdate += CloseOnOutsideClick;
    }

    public void Show(string sceneName, string fsmKey, string defaultSaveName)
    {
        _sceneName = sceneName;
        _fsmKey = fsmKey;
        _nameField.Text = defaultSaveName;

        LocalPosition = new Vector2(_anchorButton.LocalPosition.x, _anchorButton.LocalPosition.y + _anchorButton.Size.y + 4f);
        ActiveSelf = true;
        transform!.SetAsLastSibling();
        _nameField.Activate();
    }

    private void Hide()
    {
        // Mirrors FsmRightPanel.OnUpdateActive's own defensive release - hiding this dialog via
        // ActiveSelf = false doesn't reliably fire the focused InputField's own onEndEdit, so without
        // this a save/copy/cancel while still typing could leave FsmMaster's input lock stuck on.
        CanvasTextField.ForceReleaseFocus();
        ActiveSelf = false;
    }

    private void ConfirmSave()
    {
        string name = _nameField.Text.Trim();
        if (name.Length == 0)
        {
            return;
        }

        OnSave?.Invoke(_sceneName, _fsmKey, name);
        Hide();
    }

    // Polls raw Input rather than routing through EventSystem, matching FsmOpenDropdown's own outside-
    // click handling - excludes clicks on the anchor button itself, since that click's own OnClicked
    // handler (opening this dialog) already decides the resulting state.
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
