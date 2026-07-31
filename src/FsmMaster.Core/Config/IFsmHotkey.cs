// SPDX-License-Identifier: EUPL-1.2
using UnityEngine;

namespace FsmMaster;

// A single configurable keyboard shortcut, polled once per frame. The Silksong loader backs this
// with BepInEx's ConfigEntry<KeyboardShortcut>.Value.IsDown(); the HK loaders with a plain KeyCode
// held in their own settings object.
//
// Beyond polling, a hotkey has to be able to describe and replace its own binding: Settings >
// Preferences edits keybinds in game, which is the only way to reach them at all on the loaders with
// no settings UI of their own.
public interface IFsmHotkey
{
    bool IsDown();

    // Row label in the Preferences dialog's keybind list - taken from whatever the loader already
    // named this setting, so the in-game row and the settings file agree.
    string DisplayName { get; }

    // The current binding as text: "F3", "LeftControl + G", or "Unbound".
    string Describe();

    // False on the loaders storing a bare KeyCode with nowhere to put a modifier combo (every HK
    // generation). The binding editor then ignores modifier keys entirely rather than recording a
    // combo the loader would silently drop half of.
    bool SupportsModifiers { get; }

    // Replaces the binding, persisting it through the loader's own settings storage. KeyCode.None
    // unbinds. modifiers is always empty when SupportsModifiers is false.
    void Rebind(KeyCode key, KeyCode[]? modifiers);
}

// Shared formatting for the above, so a binding reads the same on every loader instead of each
// implementation spelling out its own combo separator.
internal static class FsmHotkeyText
{
    public const string Unbound = "Unbound";

    public static string Describe(KeyCode key, KeyCode[]? modifiers)
    {
        if (key == KeyCode.None)
        {
            return Unbound;
        }

        string text = KeyName(key);
        if (modifiers != null)
        {
            for (int i = 0; i < modifiers.Length; i++)
            {
                text = KeyName(modifiers[i]) + " + " + text;
            }
        }

        return text;
    }

    // KeyCode's own names are readable as-is except for the two number rows, which spell themselves
    // "Alpha4"/"Keypad4" rather than as what's printed on the key.
    public static string KeyName(KeyCode key)
    {
        string name = key.ToString();
        if (name.Length == 6 && name.StartsWith("Alpha"))
        {
            return name.Substring(5);
        }

        if (name.Length > 6 && name.StartsWith("Keypad"))
        {
            return "Num " + name.Substring(6);
        }

        return name;
    }
}
