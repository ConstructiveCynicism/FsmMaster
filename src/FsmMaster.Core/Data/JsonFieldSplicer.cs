// SPDX-License-Identifier: EUPL-1.2
using System;

namespace FsmMaster;

// Splices a single named object-valued field into (and back out of) another tool's own top-level JSON
// object, so FsmMaster's own savestate data can live inside the same file DebugMod already writes
// instead of a separate sidecar file - for loader generations (hk1221, hk1315/hk1432/hk1578) whose own
// DebugMod.SaveStateManager has no OnSave/BeforeLoad/AfterLoad events or custom-data dictionary to hook
// into (Silksong's DebugModCompat uses that dictionary directly instead - see its own customData usage,
// no splicing needed there). Works on the raw JSON text rather than a real parser: DebugMod's own
// SaveStateData is serialized with UnityEngine.JsonUtility, which - confirmed in-game - silently ignores
// any unrecognized top-level field on read, so splicing one more sibling field into its output is safe on
// the read side without needing to also extend DebugMod's own (inaccessible) class shape.
internal static class JsonFieldSplicer
{
    // Inserts "fieldName":<valueJson>, as the first member of json's top-level object. valueJson must
    // itself already be a complete, valid JSON value (an object here, always
    // FsmSaveDataStore.SerializeEditSets' own output) - never a bare string, so no escaping is needed on
    // the way in. Returns json unchanged if it doesn't look like a JSON object at all.
    public static string Inject(string json, string fieldName, string valueJson)
    {
        int braceIndex = json.IndexOf('{');
        if (braceIndex < 0)
        {
            return json;
        }

        return json.Substring(0, braceIndex + 1)
            + "\"" + fieldName + "\":" + valueJson + ","
            + json.Substring(braceIndex + 1);
    }

    // Returns the exact JSON substring previously Inject-ed under fieldName, or null if that field isn't
    // present - an older savestate saved before FsmMaster added this field, or one saved while FsmMaster
    // wasn't installed at all, both of which must come back empty rather than throw - or the surrounding
    // JSON is malformed. Scans by hand rather than using a real parser, respecting quoted-string content
    // (including escaped quotes) so a brace or quote character inside one of FsmMaster's own saved string
    // values can't be mistaken for the object's own structure.
    public static string? Extract(string json, string fieldName)
    {
        string marker = "\"" + fieldName + "\"";
        int markerIndex = json.IndexOf(marker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return null;
        }

        int valueStart = markerIndex + marker.Length;
        while (valueStart < json.Length && (char.IsWhiteSpace(json[valueStart]) || json[valueStart] == ':'))
        {
            valueStart++;
        }

        if (valueStart >= json.Length || json[valueStart] != '{')
        {
            return null;
        }

        bool inString = false;
        bool escapeNext = false;
        int depth = 0;
        int i = valueStart;
        for (; i < json.Length; i++)
        {
            char c = json[i];
            if (inString)
            {
                if (escapeNext)
                {
                    escapeNext = false;
                }
                else if (c == '\\')
                {
                    escapeNext = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (c == '"')
            {
                inString = true;
            }
            else if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                {
                    i++;
                    break;
                }
            }
        }

        return depth == 0 ? json.Substring(valueStart, i - valueStart) : null;
    }
}
