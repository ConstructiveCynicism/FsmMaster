// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEngine;

namespace FsmMaster;

// Scene-name lookup used everywhere a save/load path gets built from a live scene. Mod-added/custom
// scenes (a randomizer's generated room, a debug/test scene assembled at runtime) have been seen to not
// follow the standard level-scene naming this mod otherwise assumes, and - unlike the already-handled
// null case (Scene.name queried before the initial scene finishes loading, see FsmMasterPlugin.Awake) -
// aren't guaranteed to even return cleanly when queried. Routes every caller through one place so an
// errored lookup consistently falls back to the literal "unknown" scene name rather than each call site
// guessing its own fallback (or, worse, letting the exception propagate out of a save/load button click).
internal static class FsmSceneNaming
{
    internal const string UnknownSceneName = "unknown";

    public static string GetSafeSceneName(Func<string?> getName, IFsmLog? logger = null)
    {
        try
        {
            return getName() ?? string.Empty;
        }
        catch (Exception ex)
        {
            logger?.LogWarning($"[FsmMaster] Failed to read scene name for a save/load path; using '{UnknownSceneName}': {ex.Message}");
            return UnknownSceneName;
        }
    }
}

// Persists FSM edits as JSON, one file per (scene, FsmKey, save name) triple under a per-scene, per-FsmKey
// subfolder - so a single FsmKey can hold several independently named configurations (e.g. "aggressive" vs
// "passive" variants of the same enemy FSM) rather than exactly one save overwriting itself every time. Uses
// UnityEngine.JsonUtility rather than a third-party JSON library, since JsonUtility ships inside
// UnityEngine.Modules (already a dependency here) and needs nothing new added to the mod's dependency list.
// Storage is rooted under Application.persistentDataPath rather than the BepInEx config folder, so a
// player's saved FSM edits travel with their game save data.
//
// Confirmed in-game: JsonUtility silently drops a List<T> field entirely (not even an empty "[]") whenever
// T is a custom class, regardless of nesting depth or whether the list is populated - List<string> serializes
// fine, List<ActionFieldOverride> (etc.) does not. FsmEditSet itself stays strongly typed for the rest of the
// mod (FsmEditManager, FsmPristineSnapshot, hotkeys); only at this persistence boundary each override is
// flattened into one self-labeled "key=value; key=value" string per FsmEditSetWire list entry, using the
// JsonUtility-safe List<string> shape - readable directly in the file and independent of field order.
internal static class FsmSaveDataStore
{
    // Also where FsmMasterPlugin points its own ConfigFile (see FsmMasterPlugin.Awake) - both the mod's
    // settings and its FSM edit presets live under this one folder rather than settings sitting under
    // BepInEx/config while presets sit under persistentDataPath.
    internal static readonly string DataDirectory = Path.Combine(Application.persistentDataPath, "FsmMasterData");

    // value has been observed null in the wild (Scene.name returning null instead of "" when queried
    // before the initial scene finishes loading - see FsmMasterPlugin.Awake) - treated the same as
    // empty rather than thrown on, since every caller here is building a folder/file name, not
    // validating user input.
    private static string SanitizeForFileName(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        foreach (char c in Path.GetInvalidFileNameChars())
        {
            value = value.Replace(c, '_');
        }

        return value;
    }

    private static string GetSceneDirectory(string sceneName) =>
        Path.Combine(DataDirectory, SanitizeForFileName(sceneName));

    private static string GetFsmDirectory(string sceneName, string fsmKey) =>
        Path.Combine(GetSceneDirectory(sceneName), SanitizeForFileName(fsmKey));

    public static string GetFilePath(string sceneName, string fsmKey, string saveName) =>
        Path.Combine(GetFsmDirectory(sceneName, fsmKey), $"{SanitizeForFileName(saveName)}.json");

    // Loads one named save from disk, or null if no such (scene, fsmKey, saveName) file exists.
    public static FsmEditSet? Load(string sceneName, string fsmKey, string saveName)
    {
        string filePath = GetFilePath(sceneName, fsmKey, saveName);
        if (!File.Exists(filePath))
        {
            return null;
        }

        return FromWire(JsonUtility.FromJson<FsmEditSetWire>(File.ReadAllText(filePath)));
    }

    // Every save name that exists for one FsmKey in a scene, discovered by listing that FsmKey's own
    // subfolder rather than a separate manifest - this is what populates the Load dialog's row list.
    // Sorted case-insensitively so the list order doesn't depend on filesystem enumeration order.
    public static List<string> ListSaveNames(string sceneName, string fsmKey)
    {
        var result = new List<string>();
        string fsmDirectory = GetFsmDirectory(sceneName, fsmKey);
        if (!Directory.Exists(fsmDirectory))
        {
            return result;
        }

        foreach (string filePath in Directory.GetFiles(fsmDirectory, "*.json"))
        {
            result.Add(Path.GetFileNameWithoutExtension(filePath));
        }

        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    // Returns the JSON text that was written, so a caller can log/inspect exactly what got persisted.
    public static string Save(string sceneName, string saveName, FsmEditSet edits)
    {
        string fsmDirectory = GetFsmDirectory(sceneName, edits.FsmKey);
        if (!Directory.Exists(fsmDirectory))
        {
            Directory.CreateDirectory(fsmDirectory);
        }

        string json = ToJson(edits);
        File.WriteAllText(GetFilePath(sceneName, edits.FsmKey, saveName), json);
        return json;
    }

    // Same wire shape Save() writes to disk, without touching the filesystem - the Export Edit Set
    // dialog's "Copy Edit Set To JSON" button (see FsmRightPanel.CopyActiveEditsToClipboard), which puts
    // this directly on the clipboard instead of under a named save slot.
    public static string ToJson(FsmEditSet edits) => JsonUtility.ToJson(ToWire(edits), prettyPrint: true);

    // The other direction of ToJson above - the Import Edit Set dialog's "Paste Edit Set From Clipboard"
    // button (see FsmRightPanel.ConfirmPaste). Returns null on anything JsonUtility can't parse into the
    // expected wire shape (e.g. clipboard text that isn't this format at all) rather than throwing, so
    // the caller can show a plain "paste failed" status instead of an unhandled exception reaching the
    // UI event dispatch - JsonUtility itself throws ArgumentException on malformed JSON.
    public static FsmEditSet? FromJson(string json)
    {
        try
        {
            FsmEditSetWire? wire = JsonUtility.FromJson<FsmEditSetWire>(json);
            return wire == null ? null : FromWire(wire);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // Deletes every named save for one FsmKey in a scene, plus its remembered last-chosen entry (used by
    // FsmMasterPlugin.ResetFsm) - so the next time this scene loads, this FsmKey comes up unmodified
    // instead of having any of its saved configurations reapplied to it.
    public static void ClearAllSavesForFsm(string sceneName, string fsmKey)
    {
        string fsmDirectory = GetFsmDirectory(sceneName, fsmKey);
        if (Directory.Exists(fsmDirectory))
        {
            Directory.Delete(fsmDirectory, recursive: true);
        }

        if (LastChosenByScene.TryGetValue(sceneName, out Dictionary<string, string>? manifest))
        {
            manifest.Remove(fsmKey);
        }
    }

    // Every FsmEditSet this scene should auto-reapply on load - one per fsmKey in fsmKeysPresent that has
    // a remembered last-chosen save name (see SetLastChosenSaveName), skipping any fsmKey with no such
    // choice recorded rather than guessing which of its (possibly several) named saves to use.
    public static List<FsmEditSet> LoadLastChosenForScene(string sceneName, IEnumerable<string> fsmKeysPresent)
    {
        var result = new List<FsmEditSet>();

        // fsmKeysPresent is already filtered to open tabs whose FsmKey is actually live in the scene
        // that just loaded (see FsmMasterPlugin.ApplyPersistedEditsForScene) - most scene loads have
        // none, and this in-memory lookup is essentially free in that case.
        List<string> keys = fsmKeysPresent is List<string> list ? list : fsmKeysPresent.ToList();
        if (keys.Count == 0 || !LastChosenByScene.TryGetValue(sceneName, out Dictionary<string, string>? manifest))
        {
            return result;
        }

        foreach (string fsmKey in keys)
        {
            if (!manifest.TryGetValue(fsmKey, out string? saveName))
            {
                continue;
            }

            FsmEditSet? editSet = Load(sceneName, fsmKey, saveName);
            if (editSet != null)
            {
                result.Add(editSet);
            }
        }

        return result;
    }

    public static string? GetLastChosenSaveName(string sceneName, string fsmKey) =>
        LastChosenByScene.TryGetValue(sceneName, out Dictionary<string, string>? manifest)
        && manifest.TryGetValue(fsmKey, out string? saveName)
            ? saveName
            : null;

    // Recorded whenever the user explicitly saves or loads a named configuration for this FsmKey (see
    // FsmRightPanel's save/load dialog handlers) - the next save/load supersedes whatever was chosen
    // before, and this is what LoadLastChosenForScene reapplies on the next scene load.
    public static void SetLastChosenSaveName(string sceneName, string fsmKey, string saveName)
    {
        if (!LastChosenByScene.TryGetValue(sceneName, out Dictionary<string, string>? manifest))
        {
            manifest = new Dictionary<string, string>();
            LastChosenByScene[sceneName] = manifest;
        }

        manifest[fsmKey] = saveName;
    }

    // ---- Last-chosen-save-per-FsmKey manifest ----
    // Kept in memory only, not written to disk - a "last chosen" configuration should auto-reapply across
    // scene loads within the current game session, but not carry over into the next time the game itself
    // is launched. Resets naturally on process exit; a fresh Dictionary here on plugin load (Awake) would
    // be redundant since ScriptEngine reloads re-execute this static initializer along with the rest of
    // the assembly.
    private static readonly Dictionary<string, Dictionary<string, string>> LastChosenByScene = new();

    // ---- In-memory serialization ----
    // No file I/O - lets a caller snapshot/restore a set of edits as a single string it stores
    // somewhere else entirely (e.g. FsmMaster's DebugMod savestate integration, which stashes this in a
    // savestate's own custom data rather than a file under DataDirectory). Reuses ToWire/FromWire below
    // rather than a second JSON shape.

    [Serializable]
    private sealed class FsmEditSetListWire
    {
        // Each entry is one FsmEditSetWire already flattened to its own JSON string via JsonUtility.ToJson
        // - see this file's opening comment on why JsonUtility drops a List<T> of a custom class outright.
        public List<string> EditSets = new();
    }

    public static string SerializeEditSets(IEnumerable<FsmEditSet> editSets)
    {
        var wire = new FsmEditSetListWire();
        foreach (FsmEditSet editSet in editSets)
        {
            wire.EditSets.Add(JsonUtility.ToJson(ToWire(editSet)));
        }

        return JsonUtility.ToJson(wire);
    }

    public static List<FsmEditSet> DeserializeEditSets(string json)
    {
        var result = new List<FsmEditSet>();
        FsmEditSetListWire? wire = JsonUtility.FromJson<FsmEditSetListWire>(json);
        if (wire == null)
        {
            return result;
        }

        foreach (string entry in wire.EditSets)
        {
            result.Add(FromWire(JsonUtility.FromJson<FsmEditSetWire>(entry)));
        }

        return result;
    }

    // ---- Wire format conversion ----

    private const string PairSeparator = "; ";
    private const string KeyValueSeparator = "=";
    private const string PatternSeparator = ", ";

    [Serializable]
    private sealed class FsmEditSetWire
    {
        public string FsmKey = "";
        public List<string> VariableAdditions = new();
        public List<string> VariableOverrides = new();
        public List<string> ActionFieldOverrides = new();
        public List<string> ActionFieldBindings = new();
        public List<string> ActionEnabledOverrides = new();
        public List<string> ActionReorders = new();
        public List<string> ActionStructureOps = new();
        public List<string> DisabledStates = new();
        public List<string> StateAdditions = new();
        public List<string> StatePositions = new();
        public List<string> TransitionRetargets = new();
        public List<string> StateTransitionAdditions = new();
        public List<string> EventAdditions = new();
        public List<string> GlobalEventAdditions = new();
        public List<string> SequencerOverrides = new();
    }

    // keysAndValues alternates key, value, key, value, ... e.g. JoinPairs("state", "Camp Idle", "field",
    // "MinReactDelay") -> "state=Camp Idle; field=MinReactDelay". Self-labeled so the file is directly
    // readable and each entry is independent of field order.
    private static string JoinPairs(params string[] keysAndValues)
    {
        var parts = new List<string>(keysAndValues.Length / 2);
        for (int i = 0; i + 1 < keysAndValues.Length; i += 2)
        {
            parts.Add($"{keysAndValues[i]}{KeyValueSeparator}{keysAndValues[i + 1]}");
        }

        return string.Join(PairSeparator, parts.ToArray());
    }

    private static Dictionary<string, string> SplitPairs(string joined)
    {
        var result = new Dictionary<string, string>();
        foreach (string part in joined.Split(new[] { PairSeparator }, StringSplitOptions.None))
        {
            int eq = part.IndexOf(KeyValueSeparator, StringComparison.Ordinal);
            if (eq >= 0)
            {
                result[part.Substring(0, eq)] = part.Substring(eq + 1);
            }
        }

        return result;
    }

    private static FsmEditSetWire ToWire(FsmEditSet edits)
    {
        var wire = new FsmEditSetWire { FsmKey = edits.FsmKey };

        foreach (VariableAddition addition in edits.VariableAdditions)
        {
            wire.VariableAdditions.Add(JoinPairs(
                "type", addition.VariableType,
                "name", addition.Name));
        }

        foreach (VariableOverride ov in edits.VariableOverrides)
        {
            wire.VariableOverrides.Add(JoinPairs(
                "type", ov.VariableType,
                "name", ov.Name,
                "array", ov.ArrayIndex.ToString(CultureInfo.InvariantCulture),
                "value", ov.StringValue));
        }

        foreach (ActionFieldOverride ov in edits.ActionFieldOverrides)
        {
            wire.ActionFieldOverrides.Add(JoinPairs(
                "state", ov.StateName,
                "action", ov.ActionIndex.ToString(CultureInfo.InvariantCulture),
                "type", ov.ExpectedActionTypeName,
                "field", ov.FieldName,
                "array", ov.ArrayIndex.ToString(CultureInfo.InvariantCulture),
                "value", ov.StringValue));
        }

        foreach (ActionFieldBinding binding in edits.ActionFieldBindings)
        {
            wire.ActionFieldBindings.Add(JoinPairs(
                "state", binding.StateName,
                "action", binding.ActionIndex.ToString(CultureInfo.InvariantCulture),
                "type", binding.ExpectedActionTypeName,
                "field", binding.FieldName,
                "array", binding.ArrayIndex.ToString(CultureInfo.InvariantCulture),
                "variable", binding.VariableName,
                "value", binding.LiteralValue));
        }

        foreach (ActionEnabledOverride ov in edits.ActionEnabledOverrides)
        {
            wire.ActionEnabledOverrides.Add(JoinPairs(
                "state", ov.StateName,
                "action", ov.ActionIndex.ToString(CultureInfo.InvariantCulture),
                "type", ov.ExpectedActionTypeName,
                "enabled", ov.Enabled.ToString(CultureInfo.InvariantCulture)));
        }

        foreach (ActionReorder ov in edits.ActionReorders)
        {
            wire.ActionReorders.Add(JoinPairs(
                "state", ov.StateName,
                "order", string.Join(PatternSeparator, ov.OriginalIndices.ConvertAll(i => i.ToString(CultureInfo.InvariantCulture)).ToArray())));
        }

        foreach (ActionStructureOp op in edits.ActionStructureOps)
        {
            wire.ActionStructureOps.Add(JoinPairs(
                "state", op.StateName,
                "insert", op.IsInsert.ToString(CultureInfo.InvariantCulture),
                "index", op.Index.ToString(CultureInfo.InvariantCulture),
                "actionType", op.ActionTypeName,
                "expectType", op.ExpectedActionTypeName));
        }

        wire.DisabledStates.AddRange(edits.DisabledStates);

        // "R" for the same reason the node positions below use it - where a state was created is a cursor
        // position, not a round number.
        foreach (StateAddition addition in edits.StateAdditions)
        {
            wire.StateAdditions.Add(JoinPairs(
                "state", addition.StateName,
                "x", addition.X.ToString("R", CultureInfo.InvariantCulture),
                "y", addition.Y.ToString("R", CultureInfo.InvariantCulture)));
        }

        // "R" rather than the default ToString: a node position dragged by hand is rarely a round number,
        // and the default format would quietly round the layout a little further on every save/load cycle.
        foreach (StatePositionOverride p in edits.StatePositions)
        {
            wire.StatePositions.Add(JoinPairs(
                "state", p.StateName,
                "x", p.X.ToString("R", CultureInfo.InvariantCulture),
                "y", p.Y.ToString("R", CultureInfo.InvariantCulture)));
        }

        foreach (TransitionRetarget t in edits.TransitionRetargets)
        {
            wire.TransitionRetargets.Add(JoinPairs(
                "state", t.StateName,
                "event", t.EventName,
                "newState", t.NewStateName,
                "newTo", t.NewToState,
                "newEvent", t.NewEventName));
        }

        foreach (StateTransitionAddition addition in edits.StateTransitionAdditions)
        {
            wire.StateTransitionAdditions.Add(JoinPairs(
                "state", addition.StateName,
                "event", addition.EventName,
                "to", addition.ToState));
        }

        foreach (EventAddition addition in edits.EventAdditions)
        {
            wire.EventAdditions.Add(JoinPairs("event", addition.EventName));
        }

        foreach (GlobalEventAddition addition in edits.GlobalEventAdditions)
        {
            wire.GlobalEventAdditions.Add(JoinPairs(
                "event", addition.EventName,
                "to", addition.ToState));
        }

        foreach (SequencerOverride seq in edits.SequencerOverrides)
        {
            wire.SequencerOverrides.Add(JoinPairs(
                "state", seq.StateName,
                "action", seq.ActionIndex.ToString(CultureInfo.InvariantCulture),
                "repeat", seq.RepeatCount.ToString(CultureInfo.InvariantCulture),
                "pattern", string.Join(PatternSeparator, seq.Pattern.ToArray())));
        }

        return wire;
    }

    private static FsmEditSet FromWire(FsmEditSetWire? wire)
    {
        var edits = new FsmEditSet();
        if (wire == null)
        {
            return edits;
        }

        edits.FsmKey = wire.FsmKey;

        // Missing list entirely = a file saved before variables could be added; JsonUtility gives back the
        // field's own empty default in that case, so no version check is needed here.
        foreach (string s in wire.VariableAdditions)
        {
            Dictionary<string, string> p = SplitPairs(s);
            edits.VariableAdditions.Add(new VariableAddition
            {
                VariableType = p["type"],
                Name = p["name"],
            });
        }

        foreach (string s in wire.VariableOverrides)
        {
            Dictionary<string, string> p = SplitPairs(s);
            edits.VariableOverrides.Add(new VariableOverride
            {
                VariableType = p["type"],
                Name = p["name"],
                // Missing "array" key = a file saved before per-element array editing existed - treat
                // as -1 (the whole value), same as ArrayOverride's own default.
                ArrayIndex = p.TryGetValue("array", out string? arrayIndex) ? int.Parse(arrayIndex, CultureInfo.InvariantCulture) : -1,
                StringValue = p["value"],
            });
        }

        foreach (string s in wire.ActionFieldOverrides)
        {
            Dictionary<string, string> p = SplitPairs(s);
            edits.ActionFieldOverrides.Add(new ActionFieldOverride
            {
                StateName = p["state"],
                ActionIndex = int.Parse(p["action"], CultureInfo.InvariantCulture),
                ExpectedActionTypeName = p["type"],
                FieldName = p["field"],
                ArrayIndex = p.TryGetValue("array", out string? arrayIndex) ? int.Parse(arrayIndex, CultureInfo.InvariantCulture) : -1,
                StringValue = p["value"],
            });
        }

        // Missing list entirely = a file saved before action fields could be re-pointed at a variable;
        // JsonUtility gives back the field's own empty default in that case, so no version check is needed.
        foreach (string s in wire.ActionFieldBindings)
        {
            Dictionary<string, string> p = SplitPairs(s);
            edits.ActionFieldBindings.Add(new ActionFieldBinding
            {
                StateName = p["state"],
                ActionIndex = int.Parse(p["action"], CultureInfo.InvariantCulture),
                ExpectedActionTypeName = p["type"],
                FieldName = p["field"],
                ArrayIndex = int.Parse(p["array"], CultureInfo.InvariantCulture),
                VariableName = p["variable"],
                LiteralValue = p["value"],
            });
        }

        foreach (string s in wire.ActionEnabledOverrides)
        {
            Dictionary<string, string> p = SplitPairs(s);
            edits.ActionEnabledOverrides.Add(new ActionEnabledOverride
            {
                StateName = p["state"],
                ActionIndex = int.Parse(p["action"], CultureInfo.InvariantCulture),
                ExpectedActionTypeName = p["type"],
                Enabled = bool.Parse(p["enabled"]),
            });
        }

        foreach (string s in wire.ActionReorders)
        {
            Dictionary<string, string> p = SplitPairs(s);
            var order = new List<int>();
            foreach (string token in p["order"].Split(new[] { PatternSeparator }, StringSplitOptions.None))
            {
                order.Add(int.Parse(token, CultureInfo.InvariantCulture));
            }

            edits.ActionReorders.Add(new ActionReorder { StateName = p["state"], OriginalIndices = order });
        }

        foreach (string s in wire.ActionStructureOps)
        {
            Dictionary<string, string> p = SplitPairs(s);
            edits.ActionStructureOps.Add(new ActionStructureOp
            {
                StateName = p["state"],
                IsInsert = bool.Parse(p["insert"]),
                Index = int.Parse(p["index"], CultureInfo.InvariantCulture),
                ActionTypeName = p.TryGetValue("actionType", out string? actionType) ? actionType : "",
                ExpectedActionTypeName = p.TryGetValue("expectType", out string? expectType) ? expectType : "",
            });
        }

        edits.DisabledStates.AddRange(wire.DisabledStates);

        // Missing list entirely = a file saved before states could be created; JsonUtility gives back the
        // field's own empty default in that case, so no version check is needed here.
        foreach (string s in wire.StateAdditions)
        {
            Dictionary<string, string> p = SplitPairs(s);
            edits.StateAdditions.Add(new StateAddition
            {
                StateName = p["state"],
                X = float.Parse(p["x"], CultureInfo.InvariantCulture),
                Y = float.Parse(p["y"], CultureInfo.InvariantCulture),
            });
        }

        // Missing list entirely = a file saved before states could be moved; JsonUtility gives back the
        // field's own empty default in that case, so no version check is needed here.
        foreach (string s in wire.StatePositions)
        {
            Dictionary<string, string> p = SplitPairs(s);
            edits.StatePositions.Add(new StatePositionOverride
            {
                StateName = p["state"],
                X = float.Parse(p["x"], CultureInfo.InvariantCulture),
                Y = float.Parse(p["y"], CultureInfo.InvariantCulture),
            });
        }

        foreach (string s in wire.TransitionRetargets)
        {
            Dictionary<string, string> p = SplitPairs(s);
            edits.TransitionRetargets.Add(new TransitionRetarget
            {
                StateName = p["state"],
                EventName = p["event"],
                NewStateName = p["newState"],
                NewToState = p["newTo"],
                // Missing "newEvent" key = a file saved before event-rebind editing existed - treat as ""
                // (same event as before this edit), matching TransitionRetarget.NewEventName's own default.
                NewEventName = p.TryGetValue("newEvent", out string? newEvent) ? newEvent : "",
            });
        }

        // Missing list entirely = a file saved before a transition could be created for an event a state's
        // actions fire; JsonUtility gives back the field's own empty default in that case, so no version
        // check is needed here.
        foreach (string s in wire.StateTransitionAdditions)
        {
            Dictionary<string, string> p = SplitPairs(s);
            edits.StateTransitionAdditions.Add(new StateTransitionAddition
            {
                StateName = p["state"],
                EventName = p["event"],
                ToState = p["to"],
            });
        }

        // Missing list entirely = a file saved before events could be declared without a transition;
        // JsonUtility gives back the field's own empty default in that case, so no version check is
        // needed here.
        foreach (string s in wire.EventAdditions)
        {
            edits.EventAdditions.Add(new EventAddition { EventName = SplitPairs(s)["event"] });
        }

        // Missing list entirely = a file saved before global events could be added; JsonUtility gives
        // back the field's own empty default in that case, so no version check is needed here.
        foreach (string s in wire.GlobalEventAdditions)
        {
            Dictionary<string, string> p = SplitPairs(s);
            edits.GlobalEventAdditions.Add(new GlobalEventAddition
            {
                EventName = p["event"],
                ToState = p["to"],
            });
        }

        foreach (string s in wire.SequencerOverrides)
        {
            Dictionary<string, string> p = SplitPairs(s);
            var seq = new SequencerOverride
            {
                StateName = p["state"],
                ActionIndex = int.Parse(p["action"], CultureInfo.InvariantCulture),
                RepeatCount = int.Parse(p["repeat"], CultureInfo.InvariantCulture),
            };

            if (p.TryGetValue("pattern", out string? pattern) && pattern.Length > 0)
            {
                seq.Pattern.AddRange(pattern.Split(new[] { PatternSeparator }, StringSplitOptions.None));
            }

            edits.SequencerOverrides.Add(seq);
        }

        return edits;
    }
}
