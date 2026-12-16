// SPDX-License-Identifier: EUPL-1.2
using System;
using UnityEngine;

namespace FsmMaster;

// File > "Export" popup - every way to get the active tab's recorded state out of the mod, in two groups
// under a divider. The edit set can be saved to a named disk slot or copied to the clipboard as JSON or as
// a C# snippet (see FsmSaveDataStore.ToJson / FsmCSharpExporter.ToCSharp); the graph layout - node
// positions and state colors, which are not edits (see FsmLayoutSet) - can be written to its own file or
// copied as JSON (FsmLayoutStore).
//
// The layout has no name field and no scene box of its own: there is one layout per FsmKey, not one per
// named save, and it is never pinned to a room. Saving it by hand is what auto-save does on its own - the
// button is here for a session with auto-save switched off, and to make the file's existence visible.
//
// Grown out of what used to be three separate File menu rows (one of them a save-name popup of its own)
// folded into one dialog, since all of them act on the same active tab and only Save needs the name field.
// Concept modeled on FsmOpenDropdown's own show/hide/outside-click pattern.
internal sealed class FsmExportDialog : CanvasPanel
{
    private const float Width = 240f;
    private const float HeaderHeight = 22f;
    private const float FieldHeight = 26f;
    private const float ButtonHeight = 26f;
    private const float PinRowHeight = 22f;
    private const float PinDotSize = 12f;
    private const float Padding = 8f;

    private readonly CanvasButton _anchorButton;
    private readonly CanvasText _headerText;
    private readonly CanvasTextField _nameField;
    private readonly CanvasToggleDot _globalDot;
    private readonly CanvasText _globalLabel;
    private readonly CanvasButton _saveButton;
    private readonly CanvasButton _copyJsonButton;
    private readonly CanvasButton _copyCSharpButton;
    private readonly CanvasButton _saveLayoutButton;
    private readonly CanvasButton _copyLayoutJsonButton;

    private string _fsmKey = "";
    private string _sceneName = "";

    // fsmKey, pinnedSceneName, saveName - raised once the user confirms a non-blank name, either by
    // clicking Save Edit Set or pressing Enter in the field. pinnedSceneName is "" while Global is on (the
    // default), and otherwise the scene the FSM was in when this dialog opened - see FsmEditSet.SceneName
    // for what a set naming a scene then does on auto-load.
    public event Action<string, string, string>? OnSave;

    // fsmKey, pinnedSceneName - raised by Copy As JSON / Copy As C#, which need no save name. They carry
    // the Global setting for the same reason Save does: the whole point of writing an edit set out is that
    // it can be read back in, and a copied set that silently dropped its scene would come back global.
    public event Action<string, string>? OnCopyJson;
    public event Action<string, string>? OnCopyCSharp;

    // fsmKey - the layout half, which needs neither a name nor a scene: one layout per FsmKey, never pinned.
    public event Action<string>? OnSaveLayout;
    public event Action<string>? OnCopyLayoutJson;

    public FsmExportDialog(UICommon ui, CanvasButton anchorButton) : base("ExportDialog")
    {
        _anchorButton = anchorButton;
        ActiveSelf = false;

        CanvasImage background = Add(new CanvasImage("Background", ui) { IsBackground = true, Tint = ui.DropdownBackground });
        background.AddBorder(ui.PanelBorder);

        // One running cursor rather than each widget re-deriving its own y from every row above it: with two
        // groups of buttons and a divider, the "Padding * 6f + HeaderHeight + FieldHeight + ..." form this
        // replaces had to be re-counted by hand on every insertion, and the dialog's own height with it.
        float y = Padding;

        _headerText = Add(new CanvasText("Header", ui) { Text = "Export" });
        _headerText.LocalPosition = new Vector2(Padding, y);
        _headerText.Size = new Vector2(Width - Padding * 2f, HeaderHeight);
        _headerText.Alignment = TextAnchor.MiddleLeft;
        y += HeaderHeight + Padding;

        _nameField = Add(new CanvasTextField("NameField", ui));
        _nameField.LocalPosition = new Vector2(Padding, y);
        _nameField.Size = new Vector2(Width - Padding * 2f, FieldHeight);
        // Only an actual Return saves. CanvasTextField raises OnSubmit for every way an edit can end, not
        // just Return - and on the two older UnityEngine.UI builds there is no onSubmit event to tell them
        // apart at all - so clicking any other control in this dialog arrives here first, the EventSystem
        // deselecting the field before it delivers the press. Without this guard, ticking the Global box
        // (or clicking Copy To JSON) also wrote the file and closed the dialog. Return is still held down
        // on the frame its own commit lands, which is what separates the two.
        _nameField.OnSubmit += _ =>
        {
            if (Input.GetKey(KeyCode.Return) || Input.GetKey(KeyCode.KeypadEnter))
            {
                ConfirmSave();
            }
        };
        y += FieldHeight + Padding;

        // A plain setting, not an action: it changes what the Save and Copy buttons below write, and does
        // nothing on its own. On by default - a preset is far more often written against an FSM than
        // against one placement of it, and saves are no longer foldered by scene at all (see
        // FsmSaveDataStore). Turning it off records the room the FSM is currently in, which restricts
        // auto-load to that room; loading the result by hand still works anywhere. Applies to the edit set alone: a layout describes the FSM's shape,
        // which is the same in every room it turns up in.
        _globalDot = Add(new CanvasToggleDot("GlobalDot", ui) { On = true });
        _globalDot.LocalPosition = new Vector2(Padding, y + (PinRowHeight - PinDotSize) * 0.5f);
        _globalDot.Size = new Vector2(PinDotSize, PinDotSize);
        _globalDot.OnClicked += () => _globalDot!.On = !_globalDot.On;

        _globalLabel = Add(new CanvasText("GlobalLabel", ui) { Text = "Global" });
        _globalLabel.LocalPosition = new Vector2(Padding + PinDotSize + 6f, y);
        _globalLabel.Size = new Vector2(Width - Padding * 2f - PinDotSize - 6f, PinRowHeight);
        _globalLabel.Alignment = TextAnchor.MiddleLeft;
        _globalLabel.Overflow = HorizontalWrapMode.Overflow;
        y += PinRowHeight + Padding;

        _saveButton = AddButton(ui, "SaveButton", "Save Edit Set To File", y, ConfirmSave);
        y += ButtonHeight + Padding;

        _copyJsonButton = AddButton(ui, "CopyJsonButton", "Copy Edit Set To JSON", y, () => RaiseForEditSet(OnCopyJson));
        y += ButtonHeight + Padding;

        _copyCSharpButton = AddButton(ui, "CopyCSharpButton", "Copy Edit Set To C#", y, () => RaiseForEditSet(OnCopyCSharp));
        y += ButtonHeight + Padding;

        // Everything below the divider is the graph layout, which is recorded, saved and reset separately
        // from the edits above it - see FsmLayoutSet.
        CanvasImage divider = Add(new CanvasImage("LayoutDivider", ui) { Tint = ui.PanelBorder });
        divider.LocalPosition = new Vector2(Padding, y);
        divider.Size = new Vector2(Width - Padding * 2f, 1f);
        y += 1f + Padding;

        _saveLayoutButton = AddButton(ui, "SaveLayoutButton", "Save Layout To File", y, () => Raise(OnSaveLayout));
        y += ButtonHeight + Padding;

        _copyLayoutJsonButton = AddButton(ui, "CopyLayoutJsonButton", "Copy Layout To JSON", y, () => Raise(OnCopyLayoutJson));
        y += ButtonHeight + Padding;

        Size = new Vector2(Width, y);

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

    // Every button but Save closes the dialog on its way out - the action is done, and there is nothing left
    // to fill in. Read at click time so a handler attached after construction is still reached.
    private void Raise(Action<string>? handler)
    {
        handler?.Invoke(_fsmKey);
        Hide();
    }

    // Same, for the two that write an edit set and so carry the Global setting with them.
    private void RaiseForEditSet(Action<string, string>? handler)
    {
        handler?.Invoke(_fsmKey, PinnedSceneName);
        Hide();
    }

    // "" while Global is on, meaning the written set applies wherever its FsmKey turns up.
    private string PinnedSceneName => _globalDot.On ? "" : _sceneName;

    // pinnedSceneName is whichever scene the save being offered already names, so reopening the dialog on a
    // preset saved with Global off comes up with it off rather than silently making it global on the next
    // save; "" comes up global. sceneName is the room the FSM is in right now, which is what turning Global
    // off would record.
    public void Show(string fsmKey, string sceneName, string pinnedSceneName, string defaultSaveName)
    {
        _fsmKey = fsmKey;
        _sceneName = sceneName;
        _nameField.Text = defaultSaveName;

        _globalDot.On = pinnedSceneName.Length == 0;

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

        OnSave?.Invoke(_fsmKey, PinnedSceneName, name);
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
