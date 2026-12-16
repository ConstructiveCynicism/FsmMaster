// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using UnityEngine;

namespace FsmMaster;

// The "press a key" half of the Preferences dialog's keybind rows: which keys are bindable, which
// count as modifiers, and a mod-wide flag saying a binding is being listened for right now.
//
// That flag exists because the key a player presses to rebind the overlay toggle is very often the
// key currently bound to it. Without suppression, that press both records the new binding and fires
// the old one, closing the UI the dialog is sitting in. FsmGraphOverlay.Update checks Active for the
// same reason it checks CanvasTextField.AnyFieldFocused - a keystroke aimed at the UI is not a hotkey.
//
// Active stays true for the rest of the frame the binding lands on, not just up to the moment it's
// applied: the overlay's Update and this dialog's own OnUpdate both run in the same frame with no
// guaranteed order between them, so clearing the flag the instant a key is captured would still let
// an overlay Update scheduled after it see that same GetKeyDown.
internal static class FsmHotkeyCapture
{
    // Held rather than bound in their own right. Both sides of each pair are listed and recorded as
    // pressed rather than folded onto the left-hand spelling, since a shortcut matches the exact
    // KeyCodes it was built from - canonicalising would leave the right-hand key silently dead.
    private static readonly KeyCode[] ModifierKeys =
    {
        KeyCode.LeftControl, KeyCode.RightControl,
        KeyCode.LeftAlt, KeyCode.RightAlt, KeyCode.AltGr,
        KeyCode.LeftShift, KeyCode.RightShift,
        KeyCode.LeftCommand, KeyCode.RightCommand,
        KeyCode.LeftWindows, KeyCode.RightWindows,
    };

    private static KeyCode[]? _bindableKeys;
    private static bool _listening;
    private static int _appliedOnFrame = -1;

    public static bool Active => _listening || Time.frameCount <= _appliedOnFrame;

    public static void Begin() => _listening = true;

    // Ends a capture that produced a binding - the frame stamp is what covers an overlay Update
    // running later in this same frame.
    public static void End()
    {
        _listening = false;
        _appliedOnFrame = Time.frameCount;
    }

    // Ends a capture that produced nothing (the dialog closing, the row being clicked again). No
    // frame stamp: no key was consumed here, so there's nothing to suppress.
    public static void Cancel() => _listening = false;

    // The first bindable key pressed this frame, if any. Gated on anyKeyDown so the per-key scan only
    // runs on frames that could possibly produce a hit.
    public static bool TryReadKey(out KeyCode key)
    {
        key = KeyCode.None;
        if (!Input.anyKeyDown)
        {
            return false;
        }

        KeyCode[] keys = BindableKeys();
        for (int i = 0; i < keys.Length; i++)
        {
            if (Input.GetKeyDown(keys[i]))
            {
                key = keys[i];
                return true;
            }
        }

        return false;
    }

    public static KeyCode[] ReadHeldModifiers()
    {
        List<KeyCode> held = new List<KeyCode>();
        for (int i = 0; i < ModifierKeys.Length; i++)
        {
            if (Input.GetKey(ModifierKeys[i]))
            {
                held.Add(ModifierKeys[i]);
            }
        }

        return held.Count == 0 ? ArrayPolyfill.Empty<KeyCode>() : held.ToArray();
    }

    // Every KeyCode except None, the mouse buttons and the modifiers above. Mouse buttons are out
    // because the click that arms a capture would otherwise be the first thing it records, and a
    // mouse-bound hotkey would fight this mod's own entirely mouse-driven UI anyway.
    //
    // Built once from the enum rather than written out: KeyCode carries a few hundred members and a
    // hand-kept list would quietly lose whatever a newer Unity added. Duplicate-valued names
    // (LeftApple/LeftCommand and friends) are dropped so the scan doesn't poll the same key twice.
    private static KeyCode[] BindableKeys()
    {
        if (_bindableKeys != null)
        {
            return _bindableKeys;
        }

        Array all = Enum.GetValues(typeof(KeyCode));
        List<KeyCode> bindable = new List<KeyCode>(all.Length);
        foreach (object value in all)
        {
            KeyCode key = (KeyCode)value;
            if (key == KeyCode.None || IsMouseButton(key) || IsModifier(key) || bindable.Contains(key))
            {
                continue;
            }

            bindable.Add(key);
        }

        _bindableKeys = bindable.ToArray();
        return _bindableKeys;
    }

    private static bool IsMouseButton(KeyCode key) => key >= KeyCode.Mouse0 && key <= KeyCode.Mouse6;

    private static bool IsModifier(KeyCode key)
    {
        for (int i = 0; i < ModifierKeys.Length; i++)
        {
            if (ModifierKeys[i] == key)
            {
                return true;
            }
        }

        return false;
    }
}
