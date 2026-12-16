// SPDX-License-Identifier: EUPL-1.2
using UnityEngine;

namespace FsmMaster;

// Runtime-generated style resources + palette for FsmMaster's right panel - instance-owned (built in
// FsmMasterPlugin.Awake, torn down via Destroy() in OnDestroy) rather than static, so a ScriptEngine
// reload can never accumulate orphaned Texture2D/Sprite instances across reloads. Every widget
// constructor takes a UICommon reference rather than reading shared static fields, for the same
// reason. Palette is FsmMaster's own dark/translucent theme.
internal sealed class UICommon
{
    public Texture2D SolidTexture { get; }
    public Sprite SolidSprite { get; }

    // Toggle-dot indicator sprites (CanvasToggleDot) - a soft-edged filled disc for "on" and a thin
    // outline ring for "off", procedurally generated the same way SolidTexture is rather than baked
    // resource files, so there's nothing extra to ship or track through a ScriptEngine reload beyond
    // the Texture2D/Sprite pairs already disposed in Destroy() below.
    public Texture2D DotFilledTexture { get; }
    public Sprite DotFilledSprite { get; }
    public Texture2D DotRingTexture { get; }
    public Sprite DotRingSprite { get; }

    public Font? BodyFont { get; }
    public Font? HeaderFont { get; }

    public Color PanelBackground { get; } = new(28f / 255f, 30f / 255f, 36f / 255f, 0.92f);

    // Floating popups (FsmMenuDropdown, FsmOpenDropdown, FsmFlatListPicker) and every dialog hung off a
    // menu-bar title button (Save/Load/Preferences/Panels/Docks) read against pure black rather than
    // PanelBackground's blue-grey tint, so anything opened from the menu bar reads as distinctly
    // "floating over" the panel behind it instead of blending into it.
    public Color DropdownBackground { get; } = new(0f, 0f, 0f, 0.92f);
    public Color PanelBorder { get; } = new(70f / 255f, 74f / 255f, 84f / 255f, 1f);
    public Color ButtonNormal { get; } = new(42f / 255f, 45f / 255f, 53f / 255f, 0.95f);

    // Resting fill for every clickable block inside a floating list popup - the selectable rows
    // (FsmOpenDropdown's scene/object/FSM rows, FsmFlatListPicker's action-type/variable/variable-type
    // rows) and that popup's own chrome buttons (Back, the page arrows) alike, so the whole popup reads
    // as one dark surface instead of a black list wrapped in light-grey controls. A neutral dark grey
    // rather than ButtonNormal's lighter blue-grey, and opaque where DropdownBackground is only 0.92, so
    // nothing from the scene behind the popup bleeds through a label. Rows keep CanvasButton's hover
    // border and ButtonActive toggle tint, so only the resting state changes.
    public Color DropdownRowNormal { get; } = new(26f / 255f, 26f / 255f, 28f / 255f, 1f);

    public Color ButtonActive { get; } = new(58f / 255f, 98f / 255f, 150f / 255f, 0.95f);
    public Color AccentColor { get; } = new(120f / 255f, 170f / 255f, 235f / 255f, 1f);
    public Color TextColor { get; } = new(230f / 255f, 230f / 255f, 235f / 255f, 1f);
    public Color ScrollTrackColor { get; } = new(50f / 255f, 53f / 255f, 61f / 255f, 0.6f);

    // CanvasTextField's InputField selection/caret colors - Unity's own engine defaults (a low-alpha
    // light-blue selection, caret tinted to match the text color) are tuned for light-themed UI and
    // are hard to see against this dark palette. Selection alpha is high (0.7) rather than a
    // typical editor's ~0.3-0.45, since it also has to stay legible under the panel's own pastel
    // per-type value text colors (NumericValueColor/StringValueColor/etc.) - a lighter wash blended
    // into those didn't read as a distinct "this is selected" block.
    public Color SelectionColor { get; } = new(120f / 255f, 170f / 255f, 235f / 255f, 1.0f);
    public Color CaretColor { get; } = new(120f / 255f, 170f / 255f, 235f / 255f, 1f);

    // Type/value color-coding for the Actions/Events/Variables panel (FsmActiveStatePanel).
    public Color TypeBadgeColor { get; } = new(110f / 255f, 196f / 255f, 182f / 255f, 1f);
    public Color NumericValueColor { get; } = new(140f / 255f, 190f / 255f, 225f / 255f, 1f);
    public Color StringValueColor { get; } = new(210f / 255f, 160f / 255f, 120f / 255f, 1f);
    public Color ReadOnlyColor { get; } = new(140f / 255f, 140f / 255f, 145f / 255f, 0.75f);

    // The "(VariableName)" tag drawn at the right end of an action field's value line when that field
    // reads one of the FSM's own named variables (FsmActiveStatePanel.AddVariableReferenceOverlay) - a
    // muted violet, deliberately not any of the per-type value colors above, since it labels where the
    // value beside it comes from rather than being part of the value itself.
    public Color VariableReferenceColor { get; } = new(185f / 255f, 155f / 255f, 220f / 255f, 1f);

    // Everything below this point is FsmActiveStatePanel's right-click-disabled-action look
    // (FsmEditManager.SetActionEnabled) - applied ONLY to a disabled action's own header/rows, never to
    // an enabled action or to the Variables tab, which keep the normal palette above untouched.

    // A disabled action's own header/type-name text (AddActionHeaderRow) - a dark red "this is off"
    // flag, replacing TypeBadgeColor's teal for that one header only.
    public Color ActionNameColor { get; } = new(140f / 255f, 45f / 255f, 45f / 255f, 1f);

    // A disabled action's field labels, editable value text, bool true/false text, and Sequencer button
    // label all share this one grey (AddActionFieldRow/AddActionFieldArrayRows/AddActionHeaderRow) -
    // distinct from ReadOnlyColor, which marks a field PlayMaker itself won't let this mod edit; a
    // disabled action's fields stay fully editable, they're just currently skipped by PlayMaker. Also
    // used for CanvasToggleDot's fill/ring tint on that action's own tracking dots.
    public Color ActionDisabledTextColor { get; } = new(140f / 255f, 140f / 255f, 145f / 255f, 0.75f);

    // Flat fill for a disabled action's own bool-toggle button and its editable text fields' input-box
    // background - replaces ButtonNormal/ButtonActive there so neither looks like a normal, "live"
    // control while the action is off; much lower alpha than ButtonNormal so an editable field reads as
    // an inert, deselected value at rest rather than a button.
    public Color ActionDisabledFieldBackgroundColor { get; } = new(42f / 255f, 45f / 255f, 53f / 255f, 0.35f);

    // A disabled action's own Sequencer button (AddActionHeaderRow, Random-event-family actions only) -
    // replaces ButtonNormal/ButtonActive there too, darker when the sequencer block is closed ("off")
    // and lighter when it's open ("on"), so the button still communicates its own toggle state without
    // using the normal blue ButtonActive, which elsewhere in this panel means "enabled and focused."
    public Color ActionDisabledSequencerOffColor { get; } = new(35f / 255f, 35f / 255f, 38f / 255f, 0.7f);
    public Color ActionDisabledSequencerOnColor { get; } = new(75f / 255f, 75f / 255f, 80f / 255f, 0.85f);

    // FsmActiveStatePanel's per-action/per-variable-type outline blocks (CanvasSectionBlock) - a subtle
    // step up from PanelBackground so a block reads as its own surface without competing with
    // AccentColor/ButtonActive's stronger blue, which already means "focused/toggled-on" elsewhere in
    // this panel. Selected is a desaturated navy rather than AccentColor's own bright blue, so it reads
    // as "this block has focus" without competing with that same stronger blue elsewhere in the panel.
    public Color SectionBlockColor { get; } = new(36f / 255f, 39f / 255f, 46f / 255f, 0.5f);
    public Color SectionBlockSelectedColor { get; } = new(48f / 255f, 58f / 255f, 80f / 255f, 0.8f);

    // An action's block background once right-click-disabled (FsmEditManager.SetActionEnabled) - flatter
    // and darker than SectionBlockColor so a disabled action visually recedes.
    public Color SectionBlockDisabledColor { get; } = new(26f / 255f, 27f / 255f, 30f / 255f, 0.6f);

    // Same, but for a disabled action's block that's ALSO the currently-selected one - a dark grey-navy
    // blend of SectionBlockDisabledColor's grey and SectionBlockSelectedColor's navy, rather than either
    // one winning outright, so a selected-and-disabled action still reads as both at once.
    public Color SectionBlockSelectedDisabledColor { get; } = new(34f / 255f, 38f / 255f, 48f / 255f, 0.75f);

    // An action block currently being drag-reordered (FsmActiveStatePanel's own Actions-tab drag, not
    // this action's Enabled state or its own selection) - full alpha, unlike every other SectionBlock*
    // color above, so the floating block reads as solid rather than letting whatever it's currently
    // overlapping show through. Takes priority over Selected/Disabled while dragging (see
    // CanvasSectionBlock.RefreshTint) since a block being dragged is never usefully "still selected" or
    // "still disabled" to the eye at the same time.
    public Color SectionBlockDraggingColor { get; } = new(52f / 255f, 62f / 255f, 86f / 255f, 1f);

    // An action block blinked to say an edit couldn't be applied to it yet (see
    // CanvasSectionBlock.FlashColor) - a muted, desaturated red rather than ErrorColor's brighter one,
    // since this is a whole background rather than a line of text and has to stay readable with rows
    // drawn on top of it.
    public Color SectionBlockBlockedColor { get; } = new(96f / 255f, 44f / 255f, 48f / 255f, 0.9f);

    // The single green every part of an event search marks with: a matched state's pulsing body on the
    // graph (IFsmGraphColorConfig.SearchBackgroundColor's default is this same value), the select button
    // of a tab a search opened, and the action block below. Dark and muted rather than a bright green
    // because in all three places it's a background carrying text, not a label.
    public Color SearchHighlightColor { get; } = new(44f / 255f, 92f / 255f, 52f / 255f, 1f);

    // An action block pulsed to point out that this is the action a search was looking for - the same
    // green, at the alpha the blocked red above uses, since both sit behind the same rows.
    public Color SectionBlockSearchColor { get; } = new(44f / 255f, 92f / 255f, 52f / 255f, 0.9f);

    // Label color for an action field PlayMaker never serializes/shows in its own editor (private
    // runtime bookkeeping like Wait's startTime/timer) - see FsmActionFieldInfo.IsHidden. A muted
    // violet rather than ReadOnlyColor's gray, since these fields aren't read-only (they use the same
    // editable row types as any other field) and shouldn't look like one at a glance.
    public Color HiddenFieldLabelColor { get; } = new(170f / 255f, 145f / 255f, 210f / 255f, 0.9f);

    // FsmRightPanel's transient save/load status line (ConfirmSave/ConfirmLoad) - distinct from
    // ButtonActive's blue (which already means "toggled on" elsewhere in this panel), so a completed
    // save/load reads as its own kind of feedback rather than another selection highlight.
    public Color SuccessColor { get; } = new(130f / 255f, 205f / 255f, 140f / 255f, 1f);
    public Color ErrorColor { get; } = new(225f / 255f, 120f / 255f, 120f / 255f, 1f);

    // Backgrounds for the white-glyph action buttons that create or destroy something: the tab strip's
    // and Sequencer block's close "x", each action header's delete "x", the Add-action box's "+".
    // Deliberately deeper/less saturated than the Success/Error status-text pair above - those are read
    // as small colored text against the panel background and need the extra lightness, while these are
    // filled button backgrounds carrying white text, where the same lightness reads as glaring.
    public Color DestructiveColor { get; } = new(150f / 255f, 58f / 255f, 58f / 255f, 1f);
    public Color ConstructiveColor { get; } = new(62f / 255f, 128f / 255f, 74f / 255f, 1f);

    // Tab strip's per-tab minimize "-" glyph (FsmTabStripPanel), sitting immediately left of that tab's
    // own close "x" - a filled background with white text, same as the close button beside it, so the
    // two read as a matched pair of controls rather than one looking like an afterthought.
    public Color WarningColor { get; } = new(225f / 255f, 205f / 255f, 90f / 255f, 1f);

    public int FontSize => ScaleHeight(13);
    public int HeaderFontSize => ScaleHeight(15);

    // CanvasToggleDot's on-screen diameter - kept equal to the current body font size so a toggle dot
    // (the "add to monitor" dots in FsmActiveStatePanel, the pin dot in FsmTabStripPanel) reads as part
    // of the same line of text it sits beside rather than a separately-scaled control.
    public float DotSize => FontSize;

    public UICommon()
    {
        SolidTexture = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
        SolidTexture.SetPixel(0, 0, Color.white);
        SolidTexture.Apply();

        SolidSprite = Sprite.Create(SolidTexture, new Rect(0f, 0f, 1f, 1f), Vector2.zero);
        SolidSprite.hideFlags = HideFlags.HideAndDontSave;

        (DotFilledTexture, DotFilledSprite, DotRingTexture, DotRingSprite) = CreateDotSprites();

        // The six owned UnityEngine.Objects: the solid texture/sprite pair above and the two dot
        // texture/sprite pairs just created. Counted as one group since they are created and destroyed
        // together; Destroy below decrements each individually.
        LeakCounters.UiCommonObjectsCreated += 6;

        // Unity's own built-in font, present in every player regardless of what fonts the host game or
        // the OS supply (see FsmFonts for the two names it goes by). If even that is missing, any font
        // the game has loaded beats drawing nothing.
        BodyFont = FsmFonts.GetBuiltinFont() ?? FindAnyLoadedFont();

        // Looks up Silksong's own bold display font by name among the game's currently loaded fonts.
        // Falls back silently to BodyFont if not found - a missing header font is a cosmetic
        // degradation, not a crash.
        HeaderFont = FindLoadedFont("TrajanPro-Bold") ?? BodyFont;
    }

    // Generates the filled-disc/outline-ring pair CanvasToggleDot swaps between, by pixel distance
    // from center - same on-the-fly Texture2D approach as SolidTexture above, just with an alpha
    // mask instead of a flat fill, so both are disposed the same way in Destroy() and neither needs
    // a baked resource file shipped alongside the DLL.
    private static (Texture2D FilledTexture, Sprite FilledSprite, Texture2D RingTexture, Sprite RingSprite) CreateDotSprites()
    {
        const int size = 24;
        const float ringThickness = 2.5f;

        var filledTexture = new Texture2D(size, size) { hideFlags = HideFlags.HideAndDontSave };
        var ringTexture = new Texture2D(size, size) { hideFlags = HideFlags.HideAndDontSave };

        var center = new Vector2(size / 2f, size / 2f);
        float outerRadius = size / 2f - 1f;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dist = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), center);

                float filledAlpha = Mathf.Clamp01(outerRadius - dist + 1f);
                float ringAlpha = dist <= outerRadius && dist >= outerRadius - ringThickness ? 1f : 0f;

                filledTexture.SetPixel(x, y, new Color(1f, 1f, 1f, filledAlpha));
                ringTexture.SetPixel(x, y, new Color(1f, 1f, 1f, ringAlpha));
            }
        }

        filledTexture.Apply();
        ringTexture.Apply();

        var filledSprite = Sprite.Create(filledTexture, new Rect(0f, 0f, size, size), new Vector2(0.5f, 0.5f));
        filledSprite.hideFlags = HideFlags.HideAndDontSave;

        var ringSprite = Sprite.Create(ringTexture, new Rect(0f, 0f, size, size), new Vector2(0.5f, 0.5f));
        ringSprite.hideFlags = HideFlags.HideAndDontSave;

        return (filledTexture, filledSprite, ringTexture, ringSprite);
    }

    private static Font? FindAnyLoadedFont()
    {
        foreach (Font font in Resources.FindObjectsOfTypeAll<Font>())
        {
            if (font != null)
            {
                return font;
            }
        }

        return null;
    }

    private static Font? FindLoadedFont(string name)
    {
        foreach (Font font in Resources.FindObjectsOfTypeAll<Font>())
        {
            if (font != null && font.name == name)
            {
                return font;
            }
        }

        return null;
    }

    public static int ScaleWidth(int unscaled) => Mathf.RoundToInt(unscaled * Screen.width / 1920f);
    public static int ScaleHeight(int unscaled) => Mathf.RoundToInt(unscaled * Screen.height / 1080f);

    // Float overloads for layout math that shouldn't round to whole pixels (row heights, indents) -
    // the existing int overloads above are kept as-is for pixel-perfect panel margins/sizes.
    public static float ScaleWidth(float unscaled) => unscaled * Screen.width / 1920f;
    public static float ScaleHeight(float unscaled) => unscaled * Screen.height / 1080f;

    public void Destroy()
    {
        if (SolidSprite != null)
        {
            Object.Destroy(SolidSprite);
            LeakCounters.UiCommonObjectsDestroyed++;
        }

        if (SolidTexture != null)
        {
            Object.Destroy(SolidTexture);
            LeakCounters.UiCommonObjectsDestroyed++;
        }

        if (DotFilledSprite != null)
        {
            Object.Destroy(DotFilledSprite);
            LeakCounters.UiCommonObjectsDestroyed++;
        }

        if (DotFilledTexture != null)
        {
            Object.Destroy(DotFilledTexture);
            LeakCounters.UiCommonObjectsDestroyed++;
        }

        if (DotRingSprite != null)
        {
            Object.Destroy(DotRingSprite);
            LeakCounters.UiCommonObjectsDestroyed++;
        }

        if (DotRingTexture != null)
        {
            Object.Destroy(DotRingTexture);
            LeakCounters.UiCommonObjectsDestroyed++;
        }
    }
}
