// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace FsmMaster;

// Persists the visual-only half of what FsmMaster records - where each state's node sits and what color it
// is drawn in (see FsmLayoutSet) - separately from the edit presets FsmSaveDataStore writes.
//
// Three things differ from an edit preset, and all three follow from a layout not changing what the FSM
// does:
//  - One file per FsmKey, not one per named save. There is no reason to keep two arrangements of the same
//    graph and pick between them the way there is for "aggressive" vs "passive" variants of an enemy, so
//    there's no name to choose and nothing to remember as last-chosen.
//  - No scene in the path and no scene recorded inside it. An FsmKey names an object and an FSM on it, and
//    that FSM has the same shape in every room it appears in, so a layout applies wherever the key turns up.
//  - Saved and loaded on its own, without being asked for - see FsmLayoutSaveConfig and the auto-save/
//    auto-load handling in FsmEditManager.
//
// Same storage root and same JsonUtility-safe flattening as FsmSaveDataStore (whose JoinPairs/SplitPairs
// this reuses rather than repeating): a List<T> of a custom class is silently dropped by JsonUtility, so
// each entry is written as one self-labeled "key=value; key=value" string.
internal static class FsmLayoutStore
{
    // Sits alongside the per-FsmKey preset folders under DataDirectory rather than inside them: those are
    // listed by name as a save slot each (see FsmSaveDataStore.ListSaveNames), and a layout is not one.
    internal const string LayoutFolderName = "Layouts";

    private static string LayoutDirectory => Path.Combine(FsmSaveDataStore.DataDirectory, LayoutFolderName);

    public static string GetFilePath(string fsmKey) =>
        Path.Combine(LayoutDirectory, $"{FsmSaveDataStore.SanitizeForFileName(fsmKey)}.json");

    // The stored layout for one FsmKey, or null if none has ever been written. Throws nothing on a file
    // that isn't the expected shape - a hand-edited or truncated layout reads as "no layout", which leaves
    // the graph as the FSM authored it rather than half-arranged.
    public static FsmLayoutSet? Load(string fsmKey)
    {
        string filePath = GetFilePath(fsmKey);
        if (!File.Exists(filePath))
        {
            return null;
        }

        try
        {
            FsmLayoutSetWire? wire = JsonUtility.FromJson<FsmLayoutSetWire>(File.ReadAllText(filePath));
            if (wire == null)
            {
                return null;
            }

            FsmLayoutSet layout = FromWire(wire);

            // The file name is what actually identifies the layout (the key inside is there to be readable),
            // so a copied or renamed file still applies to the FSM it was put under.
            layout.FsmKey = fsmKey;
            return layout;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // Writes fsmKey's layout, or deletes the file when there's nothing left to record - a graph put back the
    // way the FSM authored it should stop being restored on the next visit, not be restored as a set of
    // no-op entries.
    public static void Save(FsmLayoutSet layout)
    {
        if (layout.IsEmpty)
        {
            Delete(layout.FsmKey);
            return;
        }

        if (!Directory.Exists(LayoutDirectory))
        {
            Directory.CreateDirectory(LayoutDirectory);
        }

        File.WriteAllText(GetFilePath(layout.FsmKey), JsonUtility.ToJson(ToWire(layout), prettyPrint: true));
    }

    public static void Delete(string fsmKey)
    {
        string filePath = GetFilePath(fsmKey);
        if (File.Exists(filePath))
        {
            File.Delete(filePath);
        }
    }

    // The same wire shape Save writes, as a plain string with no file I/O - the Export dialog's "Copy Layout
    // To JSON" button, which is how a graph arrangement is handed to someone else (or pasted onto a second
    // FSM with the same states). Mirrors FsmSaveDataStore.ToJson for edit sets.
    public static string ToJson(FsmLayoutSet layout) => JsonUtility.ToJson(ToWire(layout), prettyPrint: true);

    // The other direction - the Import dialog's "Paste Layout" button. Returns null rather than throwing on
    // anything that isn't this format (JsonUtility itself throws ArgumentException on malformed JSON), so a
    // clipboard holding something else shows a "paste failed" status instead of reaching the UI event
    // dispatch as an unhandled exception. Also null for JSON that parses but describes no layout at all,
    // which is what an edit set pasted into the wrong button looks like from here.
    public static FsmLayoutSet? FromJson(string json)
    {
        try
        {
            FsmLayoutSetWire? wire = JsonUtility.FromJson<FsmLayoutSetWire>(json);
            if (wire == null)
            {
                return null;
            }

            FsmLayoutSet layout = FromWire(wire);
            return layout.IsEmpty ? null : layout;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // ---- Wire format ----

    [Serializable]
    private sealed class FsmLayoutSetWire
    {
        public string FsmKey = "";
        public List<string> StatePositions = new();
        public List<string> StateColors = new();
    }

    private static FsmLayoutSetWire ToWire(FsmLayoutSet layout)
    {
        var wire = new FsmLayoutSetWire { FsmKey = layout.FsmKey };

        // "R" rather than the default ToString, matching FsmSaveDataStore's own node positions: a node
        // dragged by hand is rarely a round number, and the default format would quietly round the layout a
        // little further on every save/load cycle - which here happens on its own, every session.
        foreach (StatePositionOverride p in layout.StatePositions)
        {
            wire.StatePositions.Add(FsmSaveDataStore.JoinPairs(
                "state", p.StateName,
                "x", p.X.ToString("R", CultureInfo.InvariantCulture),
                "y", p.Y.ToString("R", CultureInfo.InvariantCulture)));
        }

        foreach (StateColorOverride c in layout.StateColors)
        {
            wire.StateColors.Add(FsmSaveDataStore.JoinPairs(
                "state", c.StateName,
                "color", c.ColorIndex.ToString(CultureInfo.InvariantCulture)));
        }

        return wire;
    }

    private static FsmLayoutSet FromWire(FsmLayoutSetWire wire)
    {
        var layout = new FsmLayoutSet { FsmKey = wire.FsmKey };

        foreach (string s in wire.StatePositions)
        {
            Dictionary<string, string> p = FsmSaveDataStore.SplitPairs(s);

            // An entry missing a field it needs is skipped rather than defaulted: this file is hand-editable,
            // and a state placed at (0, 0) because a coordinate was mistyped is worse than one left where the
            // FSM put it.
            if (!p.TryGetValue("state", out string? stateName)
                || !p.TryGetValue("x", out string? x)
                || !p.TryGetValue("y", out string? y))
            {
                continue;
            }

            if (!TryParseFloat(x, out float parsedX) || !TryParseFloat(y, out float parsedY))
            {
                continue;
            }

            layout.StatePositions.Add(new StatePositionOverride { StateName = stateName, X = parsedX, Y = parsedY });
        }

        foreach (string s in wire.StateColors)
        {
            Dictionary<string, string> p = FsmSaveDataStore.SplitPairs(s);
            if (!p.TryGetValue("state", out string? stateName)
                || !p.TryGetValue("color", out string? color)
                || !int.TryParse(color, NumberStyles.Integer, CultureInfo.InvariantCulture, out int colorIndex))
            {
                continue;
            }

            layout.StateColors.Add(new StateColorOverride { StateName = stateName, ColorIndex = colorIndex });
        }

        return layout;
    }

    private static bool TryParseFloat(string value, out float result) =>
        float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result);
}
