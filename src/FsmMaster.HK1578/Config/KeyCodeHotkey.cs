// SPDX-License-Identifier: EUPL-1.2
using UnityEngine;

namespace FsmMaster;

// IFsmHotkey wrapper over a plain KeyCode property - this loader generation has no
// KeyboardShortcut-equivalent modifier-combo type either, so this is a single key polled with
// Input.GetKeyDown, no modifier-combo support. Matches every other loader's own defaults, none of
// which actually used a modifier combo, so nothing is lost here.
//
// Get/set go through ConfigGetter/ConfigSetter rather than Func/Action for the reason FieldConfigValue
// documents.
internal sealed class KeyCodeHotkey : IFsmHotkey
{
    private readonly string _displayName;
    private readonly ConfigGetter<KeyCode> _getKeyCode;
    private readonly ConfigSetter<KeyCode> _setKeyCode;

    public KeyCodeHotkey(string displayName, ConfigGetter<KeyCode> getKeyCode, ConfigSetter<KeyCode> setKeyCode)
    {
        _displayName = displayName;
        _getKeyCode = getKeyCode;
        _setKeyCode = setKeyCode;
    }

    public string DisplayName => _displayName;

    public bool SupportsModifiers => false;

    public string Describe() => FsmHotkeyText.Describe(_getKeyCode(), null);

    // Modifiers are always empty here - SupportsModifiers above tells the binding editor not to record
    // them, since this loader's settings have nowhere to put them.
    public void Rebind(KeyCode key, KeyCode[]? modifiers) => _setKeyCode(key);

    public bool IsDown()
    {
        KeyCode keyCode = _getKeyCode();
        return keyCode != KeyCode.None && Input.GetKeyDown(keyCode);
    }
}
