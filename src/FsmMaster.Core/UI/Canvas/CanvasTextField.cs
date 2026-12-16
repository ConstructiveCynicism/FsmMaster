// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace FsmMaster;

// Click-to-type, Enter-or-click-away-to-confirm text field. Each loader also installs a hook that
// suppresses the game's own input-module "select whatever the mouse is hovering" behavior while a
// field is focused - see FocusOnHoverSuppressionPatch in the Silksong/HK1221 loader projects (the
// underlying type/hooking library differs per platform, so that patch can't live here in Core).
//
// This is a CanvasNode that owns a child InteractiveLabel, rather than a CanvasText subclass with the
// InputField living directly on the same GameObject as the Text component. Unity's
// InputField.UpdateGeometry() lazily creates the caret/highlight visual as a brand-new GameObject
// parented to `textComponent.transform.parent`, then calls `SetAsFirstSibling()` on it. If Text lived
// directly on this node's own GameObject (a sibling of every other row inside the shared "Content"
// scroll panel), that parent would be Content itself - forcing the caret/highlight to sibling index 0
// of Content, rendered behind every row's own background image (added later, hence in front - see
// FsmRightPanel's sibling-order comment), making it permanently invisible regardless of its
// color/alpha. Giving the Text component its own dedicated child GameObject makes
// `textComponent.transform.parent` this node's own GameObject instead, so the injected caret becomes a
// private child scoped to just this one field, matching Unity's own canonical InputField prefab
// layout (background+InputField on the root, Text as a child), and can never be occluded by an
// unrelated row again.
internal sealed class CanvasTextField : CanvasNode
{
    public static bool AnyFieldFocused { get; private set; }

    private readonly UICommon _ui;
    private readonly InteractiveLabel _label;
    private readonly CanvasNode[] _childList;
    private InputField? _inputField;
    private Color _baseColor;
    private bool _submittedThisEdit;
    private bool _multiLine;

    public event Action<string>? OnSubmit;

    protected override bool Interactable => true;

    public string Text
    {
        get => _label.Text;
        set
        {
            _label.Text = value;

            // Keeps the live InputField buffer in sync with a programmatic assignment (e.g. a picker
            // selection callback writing the chosen display name into this field) - without this, if the
            // field is still focused when the assignment happens, the InputField's own internal buffer
            // still holds whatever was typed and can stomp this value back onto the shared Text component
            // (see the class header comment on why Text and _inputField share one Text component) the
            // next time it redraws.
            if (_inputField != null)
            {
                _inputField.text = value;
            }
        }
    }

    // Backed by _baseColor rather than reading _label.Color directly - the label's actual displayed
    // color is temporarily overridden to black while the user has an active text selection (see
    // UpdateSelectionTextColor), and callers setting/reading Color should see the real per-value-type
    // color they assigned, not whatever's momentarily on screen.
    public Color Color
    {
        get => _baseColor;
        set
        {
            _baseColor = value;
            _label.Color = value;
        }
    }

    public HorizontalWrapMode Overflow
    {
        get => _label.Overflow;
        set => _label.Overflow = value;
    }

    // Lets a field's text occupy more than one line - for a value too long to read on one (see
    // FsmActiveStatePanel.AddTextFieldRow, which drops such a value onto its own lines below its field
    // name). MultiLineSubmit, never MultiLineNewline: Return has to keep committing the edit exactly as it
    // does for a single-line field, since every consumer here parses the committed text as one value and
    // has no use for an embedded newline. Set the wrap mode via Overflow above alongside this rather than
    // relying on the InputField: newer UnityEngine.UI versions do force the text component to Wrap for a
    // multi-line field (EnforceTextHOverflow, called from the lineType setter), but the oldest game build
    // supported here ships a UnityEngine.UI that has no such method, and would leave the text unwrapped.
    public bool MultiLine
    {
        get => _multiLine;
        set
        {
            _multiLine = value;
            if (_inputField != null)
            {
                _inputField.lineType = value ? InputField.LineType.MultiLineSubmit : InputField.LineType.SingleLine;
            }
        }
    }

    // Exposes the underlying label's Text component read-only, so a caller can measure preferredWidth
    // (see FsmActiveStatePanel's horizontal-scrollbar content-width tracking) without this class having
    // to duplicate that measurement itself.
    public Text? TextComponent => _label.TextComponent;

    public CanvasTextField(string name, UICommon ui) : base(name)
    {
        _ui = ui;
        _label = new InteractiveLabel("Label", ui);
        _label.Parent = this;

        // _label's own constructor already picked up ui.TextColor - mirror that into _baseColor so
        // UpdateSelectionTextColor's per-frame restore (see below) doesn't stomp it back to
        // Color's default (fully transparent black) the instant this field exists.
        _baseColor = _label.Color;

        // Fixed for this node's whole lifetime - built once here instead of a yield-return ChildList()
        // override, which allocated a fresh compiler-generated enumerator on every call (see
        // CanvasNode.ChildList's own comment; this is walked every frame by CollectSubtree).
        _childList = new CanvasNode[] { _label };

        OnUpdate += UpdateSelectionTextColor;
    }

    // Unity's legacy InputField has no built-in notion of a distinct "selected text" color - the glyph
    // color drawn over the selection highlight is still just the label's own color, which can be hard
    // to read against SelectionColor for some of UICommon's own light, pastel value colors
    // (NumericValueColor/StringValueColor/etc.). Force the label to black for as long as a real
    // (non-collapsed) selection exists, and restore its actual color otherwise.
    private void UpdateSelectionTextColor()
    {
        if (_inputField == null)
        {
            return;
        }

        bool hasSelection = IsFocused() && _inputField.selectionAnchorPosition != _inputField.selectionFocusPosition;
        _label.Color = hasSelection ? Color.black : _baseColor;
    }

    protected override IEnumerable<CanvasNode> ChildList() => _childList;

    protected override void OnUpdateSize()
    {
        base.OnUpdateSize();
        _label.Size = Size;
    }

    public override void Build(Transform? rootParent = null)
    {
        base.Build(rootParent);

        _inputField = GameObject!.AddComponent<InputField>();
        _inputField.textComponent = _label.TextComponent;
        _inputField.transition = Selectable.Transition.None;
        _inputField.enabled = false;

        // Honors a MultiLine assignment made before this field was built as well as after it.
        _inputField.lineType = _multiLine ? InputField.LineType.MultiLineSubmit : InputField.LineType.SingleLine;

        // Engine defaults (a low-alpha light-blue selection, caret tinted to match the text color) are
        // tuned for light-themed UI and are hard to see against UICommon's dark palette.
        _inputField.selectionColor = _ui.SelectionColor;
        _inputField.customCaretColor = true;
        _inputField.caretColor = _ui.CaretColor;
        _inputField.caretWidth = (byte)Mathf.Max(1, UICommon.ScaleWidth(2));

#if !NET35 && !NET472
        // InputField.onSubmit doesn't exist on the older UnityEngine.UI.dll every HK1 game build ships
        // (confirmed against the real hk1221 build; net472 covers hk1432/hk1578, which ship the same
        // vintage UI package) - those TFMs fall through to onEndEdit's own !_submittedThisEdit branch
        // below for every commit, Enter-press included, matching this wrapper's pre-onSubmit behavior.
        _inputField.onSubmit.AddListener(text =>
        {
            _submittedThisEdit = true;
            Text = text;
            OnSubmit?.Invoke(text);
        });
#endif

        _inputField.onEndEdit.AddListener(_ =>
        {
            _inputField!.enabled = false;

            // onSubmit (Return key) already committed the typed value and fired OnSubmit above -
            // onEndEdit still fires right after it either way (see the comment on FsmActiveStatePanel's
            // own AddTextFieldRow), so only re-commit here for every OTHER way editing can end (clicking
            // a different button/field, this whole panel getting hidden mid-edit, etc.). Without this,
            // ending an edit by clicking away - rather than pressing Enter - silently discarded whatever
            // was typed: Unity's InputField writes keystrokes straight into the live text component,
            // bypassing this wrapper's own cached Text field entirely, so reading/restoring the stale
            // Text here (the previous behavior) both lost the edit and visibly snapped the label back to
            // its pre-edit value. On net35 (no onSubmit), this branch is unconditionally the only commit
            // path - _submittedThisEdit never gets set to true up above, so it always re-commits here.
            if (!_submittedThisEdit)
            {
                string typed = _inputField!.text;
                Text = typed;
                OnSubmit?.Invoke(typed);
            }

            _submittedThisEdit = false;
            AnyFieldFocused = false;
            TrySetInputLocked(false);
        });

        // Added on this node (the InputField's own root), not on _label directly - a raycast hit on
        // the label's Text graphic still reaches this via Unity's own hierarchy-bubbling pointer-down
        // dispatch (confirmed in UnityEngine.UI.dll: StandaloneInputModule.ProcessMousePress calls
        // ExecuteEvents.ExecuteHierarchy(..., pointerDownHandler), which walks up from the raycast hit
        // through ancestors looking for a handler).
        AddEventTrigger(EventTriggerType.PointerDown, _ =>
        {
            if (!IsFocused())
            {
                Activate();
            }
        });
    }

    public void Activate()
    {
        if (_inputField == null)
        {
            return;
        }

        _inputField.text = Text;
        _inputField.enabled = true;
        _inputField.Select();
        AnyFieldFocused = true;
        TrySetInputLocked(true);

        // InputField.Select() synchronously fires OnSelect -> ActivateInputField -> SelectAll
        // (confirmed by decompiling UnityEngine.UI.dll), selecting the entire text - collapse that
        // immediately to a caret at the end, in the same call. Deferring the collapse by a frame would
        // leave a window where anything reselecting this field before the deferred frame runs (or a
        // stray extra OnSelect) leaves the select-all state in place with nothing left to collapse it -
        // which reads as "the caret never shows up," since GenerateCaret only ever runs while the
        // selection is already collapsed. Setting caretPosition directly takes effect before this frame
        // renders at all, so there's nothing left to race and no flash of the initial full-text
        // selection to hide.
        _inputField.caretPosition = _inputField.text.Length;
    }

    // No-ops while focused so a background row refresh never overwrites text the user is actively
    // typing. NOT used to revert on a parse failure from within OnSubmit - at that point the field is
    // still focused (onSubmit fires before onEndEdit), so this guard would silently swallow the
    // revert; callers reverting from OnSubmit should assign the plain Text setter instead.
    public void UpdateDefaultText(string text)
    {
        if (IsFocused())
        {
            return;
        }

        Text = text;
        if (_inputField != null)
        {
            _inputField.text = text;
        }
    }

    public bool IsFocused() => _inputField != null && _inputField.enabled;

    // Unity's InputField writes keystrokes straight into its own live text buffer, bypassing this
    // wrapper's cached Text field entirely until a commit (onSubmit/onEndEdit) reassigns it - see the
    // onEndEdit listener's own comment in Build(). A caller that needs to react to text AS the user types
    // (e.g. a live-filtered results dropdown) has to read that live buffer directly instead of the Text
    // property, which is a frame or more stale while the field is focused.
    public string LiveText => IsFocused() && _inputField != null ? _inputField.text : Text;

    public override void Destroy()
    {
        if (IsFocused())
        {
            AnyFieldFocused = false;
            TrySetInputLocked(false);
        }

        base.Destroy();
    }

    // Unconditional release, for a path where this exact field never gets its own Destroy()/onEndEdit
    // called - GameObject.SetActive(false) on an ancestor (e.g. FsmRightPanel hiding on the
    // toggle-overlay hotkey) does not reliably fire onEndEdit. See FsmRightPanel.OnUpdateActive, the
    // caller of this method.
    public static void ForceReleaseFocus()
    {
        if (AnyFieldFocused)
        {
            AnyFieldFocused = false;
            TrySetInputLocked(false);
        }
    }

    // Best-effort attempt to stop typed keystrokes from also driving player movement/actions while a
    // field is focused. Confirmed via src/packages.lock.json and src/obj/project.assets.json that the
    // currently-locked Silksong.GameLibs version ships Unity.InputSystem*.dll, not InControl.dll, so
    // this cannot be a compile-time reference here. Resolved via reflection instead, and silently a
    // no-op if the type isn't found at runtime either (most likely explanation: this Silksong build
    // doesn't use InControl at all) - this assumption is unverified until checked in-game.
    //
    // On hk1221, InControl's types are compiled directly into Assembly-CSharp rather than shipped as
    // their own InControl.dll (confirmed - no such file exists in that build's Managed folder), so a
    // Type.GetType("InControl.InputManager, InControl") assembly-qualified lookup never finds it;
    // searching every loaded assembly for the type by name instead works regardless of which assembly
    // actually declares it. The real member is also PascalCase ("Enabled"), not "enabled" - confirmed
    // against InControl.InputManager.AnyKeyIsPressed's own casing elsewhere in the hk1221 reference
    // sources, and against FsmMasterDriver's own compile-time InputManager.Enabled reference on that
    // loader.
    private static bool s_resolutionAttempted;
    private static PropertyInfo? s_inputManagerEnabled;

    private static void TrySetInputLocked(bool locked)
    {
        if (!s_resolutionAttempted)
        {
            s_resolutionAttempted = true;
            try
            {
                Type? inputManagerType = null;
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    inputManagerType = assembly.GetType("InControl.InputManager");
                    if (inputManagerType != null)
                    {
                        break;
                    }
                }

                s_inputManagerEnabled = inputManagerType?.GetProperty("Enabled", BindingFlags.Public | BindingFlags.Static);
            }
            catch
            {
                s_inputManagerEnabled = null;
            }
        }

        if (s_inputManagerEnabled == null)
        {
            return;
        }

        try
        {
            // The 2-arg SetValue(object, object) overload is a .NET 4.5 addition, not present on net35 -
            // this 3-arg form (index: null, since this is a non-indexed property) works on every TFM.
            s_inputManagerEnabled.SetValue(null, !locked, null);
        }
        catch
        {
            // Stop retrying every keystroke if the property turned out not to behave as expected.
            s_inputManagerEnabled = null;
        }
    }
}

// A CanvasText that accepts raycasts - plain CanvasText defaults Interactable to false (correct for
// read-only labels, which should let clicks pass through to whatever's behind them), but
// CanvasTextField's own label is the actual click target that triggers Activate(), so it needs to stay
// a valid raycast target. CanvasNode.Build() adds a blocksRaycasts=false CanvasGroup to any
// non-interactive node, which would otherwise make this label's Text graphic untouchable by
// GraphicRaycaster entirely.
internal sealed class InteractiveLabel : CanvasText
{
    protected override bool Interactable => true;

    public InteractiveLabel(string name, UICommon ui) : base(name, ui)
    {
    }
}
