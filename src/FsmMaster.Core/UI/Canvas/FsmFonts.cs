// SPDX-License-Identifier: EUPL-1.2
using System;
using UnityEngine;

namespace FsmMaster;

// Where every Font the mod draws with comes from. Two sources, tried in order:
//
//  - An OS font (Font.CreateDynamicFontFromOSFont), for the graph's own glyph pass. Only works where
//    the host has one of the requested faces installed *and* Unity can enumerate it. Under Proton/Wine
//    the prefix typically carries a handful of substitute faces and Unity's font enumeration sees few
//    or none of them: depending on the Unity version the call then returns null, throws, or hands back
//    a Font that renders nothing at all. Any of those left the graph with no labels and an overlay that
//    threw every frame - the "does not work on Proton" report.
//  - Unity's own built-in font, which ships inside every player and needs nothing from the OS. The
//    resource was called "Arial.ttf" on every engine generation these games run on; Unity 2022.2+
//    renamed it "LegacyRuntime.ttf" and keeps the old name as an alias, so both are asked for.
//
// The built-in font belongs to the engine, so whoever gets it back must not Destroy() it - that is what
// the `owned` flag out of CreateOsFont reports.
internal static class FsmFonts
{
    private static readonly string[] BuiltinFontNames = ["Arial.ttf", "LegacyRuntime.ttf"];

    public static Font? GetBuiltinFont()
    {
        foreach (string name in BuiltinFontNames)
        {
            try
            {
                Font? font = Resources.GetBuiltinResource<Font>(name);
                if (font != null)
                {
                    return font;
                }
            }
            catch (Exception)
            {
                // A name this engine version doesn't have throws rather than returning null on some
                // versions - try the next one.
            }
        }

        return null;
    }

    // The first of `names` the OS can supply, or the built-in font when none of them render. `owned`
    // is true only for a Font this call created, which the caller is then responsible for destroying.
    public static Font? CreateOsFont(string[] names, int size, IFsmLog? log, out bool owned)
    {
        Font? font = null;
        try
        {
            font = Font.CreateDynamicFontFromOSFont(names, size);
        }
        catch (Exception ex)
        {
            log?.LogWarning($"[FsmMaster] OS font lookup threw ({ex.GetType().Name}: {ex.Message}); using Unity's built-in font.");
        }

        if (font != null && CanRender(font))
        {
            owned = true;
            return font;
        }

        if (font != null)
        {
            UnityEngine.Object.Destroy(font);
            log?.LogWarning("[FsmMaster] None of the requested OS fonts rendered; using Unity's built-in font.");
        }

        owned = false;
        Font? builtin = GetBuiltinFont();
        if (builtin == null)
        {
            log?.LogError("[FsmMaster] No usable font found - neither an OS font nor Unity's built-in one. Text will not draw.");
        }

        return builtin;
    }

    // A dynamic font backed by a face Unity couldn't actually open reports no glyph for anything, so one
    // ordinary character is enough to tell. Fonts Unity resolves through its own fallback chain pass
    // this too, which is fine: they draw.
    private static bool CanRender(Font font)
    {
        try
        {
            font.RequestCharactersInTexture("A");
            return font.GetCharacterInfo('A', out CharacterInfo info) && info.advance > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
