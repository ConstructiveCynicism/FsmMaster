// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;

namespace FsmMaster;

// IFsmHotkey wrapper over a BepInEx ConfigEntry<KeyboardShortcut>. The only loader whose storage can
// hold a modifier combo, so the only one reporting SupportsModifiers.
internal sealed class BepInExHotkey : IFsmHotkey
{
    private readonly ConfigEntry<KeyboardShortcut> _entry;

    public BepInExHotkey(ConfigEntry<KeyboardShortcut> entry)
    {
        _entry = entry;
    }

    // The config key itself ("Toggle Overlay"), so the in-game row and the config file name the same
    // setting rather than drifting apart as two hand-written strings.
    public string DisplayName => _entry.Definition.Key;

    public bool SupportsModifiers => true;

    public bool IsDown() => _entry.Value.IsDown();

    public string Describe()
    {
        KeyboardShortcut shortcut = _entry.Value;
        List<KeyCode> modifiers = new List<KeyCode>(shortcut.Modifiers);
        return FsmHotkeyText.Describe(shortcut.MainKey, modifiers.ToArray());
    }

    public void Rebind(KeyCode key, KeyCode[]? modifiers) =>
        _entry.Value = key == KeyCode.None
            ? KeyboardShortcut.Empty
            : new KeyboardShortcut(key, modifiers ?? ArrayPolyfill.Empty<KeyCode>());
}
