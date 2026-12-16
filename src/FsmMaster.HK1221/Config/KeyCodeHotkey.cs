// SPDX-License-Identifier: EUPL-1.2
using UnityEngine;

namespace FsmMaster;

// IFsmHotkey wrapper over a plain KeyCode field - the old Modding API's IModSettings has no
// KeyboardShortcut-equivalent modifier-combo type (see FsmMasterGlobalSettings), so this is a single
// key polled with Input.GetKeyDown, no modifier-combo support. Matches the Silksong loader's own
// KeyboardShortcut defaults, neither of which actually used a modifier combo, so nothing is lost here.
//
// This loader has no mod-settings menu at all, so Settings > Preferences' keybind rows are the only
// way to rebind either hotkey without editing the settings file between sessions.
internal sealed class KeyCodeHotkey : IFsmHotkey
{
    private readonly string _displayName;
    private readonly System.Func<KeyCode> _getKeyCode;
    private readonly System.Action<KeyCode> _setKeyCode;

    public KeyCodeHotkey(string displayName, System.Func<KeyCode> getKeyCode, System.Action<KeyCode> setKeyCode)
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
