// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEngine;

namespace FsmMaster;

// Scene-name lookup used everywhere the mod labels something by the scene it came from. Mod-added/custom
// scenes (a randomizer's generated room, a debug/test scene assembled at runtime) have been seen to not
// follow the standard level-scene naming this mod otherwise assumes, and - unlike the already-handled
// null case (Scene.name queried before the initial scene finishes loading, see FsmMasterPlugin.Awake) -
// aren't guaranteed to even return cleanly when queried. Routes every caller through one place so an
// errored lookup consistently falls back to the literal "unknown" scene name rather than each call site
// guessing its own fallback (or, worse, letting the exception propagate out of a UI button click).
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

// Persists FSM edits as JSON, one file per (FsmKey, save name) pair under a per-FsmKey subfolder - so a
// single FsmKey can hold several independently named configurations (e.g. "aggressive" vs "passive"
// variants of the same enemy FSM) rather than exactly one save overwriting itself every time. Uses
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
    // Internal rather than private so FsmLayoutStore builds its own file names the same way - both write
    // under DataDirectory, and a key that had to be sanitized for one has to be sanitized identically for
    // the other or the two would disagree about which file belongs to which FSM.
    internal static string SanitizeForFileName(string value)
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

    // The one place a stored path starts from, so the one-time lift out of the old scene-foldered layout
    // hangs off it rather than off each entry point separately.
    private static string GetFsmDirectory(string fsmKey)
    {
        MigrateSceneFolders();
        return Path.Combine(DataDirectory, SanitizeForFileName(fsmKey));
    }

    public static string GetFilePath(string fsmKey, string saveName) =>
        Path.Combine(GetFsmDirectory(fsmKey), $"{SanitizeForFileName(saveName)}.json");

    // Loads one named save from disk, or null if no such (fsmKey, saveName) file exists.
    public static FsmEditSet? Load(string fsmKey, string saveName)
    {
        string filePath = GetFilePath(fsmKey, saveName);
        if (!File.Exists(filePath))
        {
            return null;
        }

        return FromWire(JsonUtility.FromJson<FsmEditSetWire>(File.ReadAllText(filePath)));
    }

    // ---- One-time lift out of the old scene-foldered layout ----
    // Saves used to live under DataDirectory/<scene>/<fsmKey>/<name>.json. An FsmKey names an object and
    // an FSM on it, never a room (see FsmIdentity.GetFsmKey), so that extra level split one FSM's presets
    // across every room it had ever been saved in and made none of them reachable from any of the others -
    // which is exactly what a preset for a recurring enemy wants to be. Old files are moved up into the
    // flat layout rather than left orphaned; where two rooms both hold a save of the same name for the
    // same key they really are two different configurations, so the losing one keeps its room name as a
    // suffix instead of being overwritten.
    //
    // Nothing here deletes a file it hasn't already copied, so a failure part-way leaves whatever is left
    // exactly where it was and the next call picks up from there.
    private static bool _migrated;

    private static void MigrateSceneFolders()
    {
        if (_migrated)
        {
            return;
        }

        _migrated = true;
        if (!Directory.Exists(DataDirectory))
        {
            return;
        }

        try
        {
            foreach (string sceneDirectory in Directory.GetDirectories(DataDirectory))
            {
                // An old scene folder holds FsmKey folders and no saves of its own; a current FsmKey
                // folder holds saves and no folders. Everything else this mod writes under
                // DataDirectory (its config files, the diagnostics CSV) is a file, not a directory -
                // except the layout folder, which is named out explicitly rather than left to be told
                // apart by its contents (an empty one would otherwise read as an old scene folder).
                if (Directory.GetFiles(sceneDirectory, "*.json").Length > 0
                    || string.Equals(Path.GetFileName(sceneDirectory), FsmLayoutStore.LayoutFolderName, StringComparison.Ordinal))
                {
                    continue;
                }

                string sceneName = SanitizeForFileName(Path.GetFileName(sceneDirectory));
                foreach (string fsmDirectory in Directory.GetDirectories(sceneDirectory))
                {
                    MigrateFsmFolder(fsmDirectory, sceneName);
                }

                if (Directory.GetFileSystemEntries(sceneDirectory).Length == 0)
                {
                    Directory.Delete(sceneDirectory);
                }
            }
        }
        catch (Exception)
        {
            // A save/load button click must not turn into an unhandled exception over presets from an
            // older layout; whatever hasn't moved yet is still readable in place once the cause (a
            // read-only file, a folder held open) is gone, since the next process start retries.
        }
    }

    private static void MigrateFsmFolder(string fsmDirectory, string sceneName)
    {
        // The folder name was already sanitized when it was written, so it is reused as-is rather than
        // put through SanitizeForFileName a second time (which would be lossy for a key whose own
        // characters had been replaced).
        string targetDirectory = Path.Combine(DataDirectory, Path.GetFileName(fsmDirectory));
        if (!Directory.Exists(targetDirectory))
        {
            Directory.CreateDirectory(targetDirectory);
        }

        foreach (string filePath in Directory.GetFiles(fsmDirectory, "*.json"))
        {
            string targetPath = Path.Combine(targetDirectory, Path.GetFileName(filePath));
            if (File.Exists(targetPath))
            {
                targetPath = Path.Combine(targetDirectory, $"{Path.GetFileNameWithoutExtension(filePath)} ({sceneName}).json");
                if (File.Exists(targetPath))
                {
                    // Both names are taken already - leave this one where it is rather than inventing a
                    // third spelling for it. It stays readable on disk, which is all that's promised.
                    continue;
                }
            }

            File.Move(filePath, targetPath);
        }

        if (Directory.GetFileSystemEntries(fsmDirectory).Length == 0)
        {
            Directory.Delete(fsmDirectory);
        }
    }

    // Every save name that exists for one FsmKey, discovered by listing that FsmKey's own subfolder rather
    // than a separate manifest - this is what populates the Load dialog's row list. Sorted
    // case-insensitively so the list order doesn't depend on filesystem enumeration order.
    public static List<string> ListSaveNames(string fsmKey)
    {
        var result = new List<string>();
        string fsmDirectory = GetFsmDirectory(fsmKey);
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
    // pinnedSceneName is the scene this save should be restricted to on auto-load, or "" for none - see
    // FsmEditSet.SceneName.
    public static string Save(string saveName, FsmEditSet edits, string pinnedSceneName)
    {
        string fsmDirectory = GetFsmDirectory(edits.FsmKey);
        if (!Directory.Exists(fsmDirectory))
        {
            Directory.CreateDirectory(fsmDirectory);
        }

        string json = JsonUtility.ToJson(ToWire(edits, pinnedSceneName), prettyPrint: true);
        File.WriteAllText(GetFilePath(edits.FsmKey, saveName), json);
        return json;
    }

    // Same wire shape Save() writes to disk, without touching the filesystem - the Export Edit Set
    // dialog's "Copy Edit Set To JSON" button (see FsmRightPanel.CopyActiveEditsToClipboard), which puts
    // this directly on the clipboard instead of under a named save slot.
    // pinnedSceneName overrides what the set itself records, the same way Save's does - the Export dialog's
    // Global switch has to mean the same thing whether the set is going to a file or to the clipboard.
    public static string ToJson(FsmEditSet edits, string? pinnedSceneName = null) =>
        JsonUtility.ToJson(ToWire(edits, pinnedSceneName), prettyPrint: true);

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

    // Deletes every named save for one FsmKey, plus its remembered last-chosen entry (used by
    // FsmMasterPlugin.ResetFsm) - so the next time this FSM turns up, it comes up unmodified instead of
    // having any of its saved configurations reapplied to it.
    public static void ClearAllSavesForFsm(string fsmKey)
    {
        string fsmDirectory = GetFsmDirectory(fsmKey);
        if (Directory.Exists(fsmDirectory))
        {
            Directory.Delete(fsmDirectory, recursive: true);
        }

        LastChosenByFsmKey.Remove(fsmKey);
    }

    // Every FsmEditSet that should auto-reapply for the FSMs a scan just found - one per fsmKey in
    // fsmKeysPresent that has a remembered last-chosen save name (see SetLastChosenSaveName), skipping any
    // fsmKey with no such choice recorded rather than guessing which of its (possibly several) named saves
    // to use.
    //
    // A save that names a scene is additionally skipped anywhere but that scene (see FsmEditSet.SceneName).
    // Only auto-load applies that rule: loading a save by hand from the Import dialog is the user asking
    // for this exact set here, whatever room they happen to be standing in.
    public static List<FsmEditSet> LoadLastChosen(IEnumerable<string> fsmKeysPresent, string currentSceneName)
    {
        var result = new List<FsmEditSet>();

        // fsmKeysPresent is already filtered to open tabs whose FsmKey is actually live in the scene
        // that just loaded (see FsmMasterPlugin.ApplyPersistedEdits) - most scene loads have
        // none, and this in-memory lookup is essentially free in that case.
        List<string> keys = fsmKeysPresent is List<string> list ? list : fsmKeysPresent.ToList();
        if (keys.Count == 0 || LastChosenByFsmKey.Count == 0)
        {
            return result;
        }

        foreach (string fsmKey in keys)
        {
            if (!LastChosenByFsmKey.TryGetValue(fsmKey, out string? saveName))
            {
                continue;
            }

            FsmEditSet? editSet = Load(fsmKey, saveName);
            if (editSet == null || IsPinnedElsewhere(editSet, currentSceneName))
            {
                continue;
            }

            result.Add(editSet);
        }

        return result;
    }

    // A set with no scene recorded is pinned to nothing and applies everywhere - which is every save
    // written before pinning existed, and every one the user didn't tick the Export dialog's box for.
    // Compared ordinally: both sides come from Scene.name (see FsmSceneNaming), which is an identifier
    // rather than display text.
    private static bool IsPinnedElsewhere(FsmEditSet editSet, string currentSceneName) =>
        editSet.SceneName.Length > 0 && !string.Equals(editSet.SceneName, currentSceneName, StringComparison.Ordinal);

    public static string? GetLastChosenSaveName(string fsmKey) =>
        LastChosenByFsmKey.TryGetValue(fsmKey, out string? saveName) ? saveName : null;

    // Recorded whenever the user explicitly saves or loads a named configuration for this FsmKey (see
    // FsmRightPanel's save/load dialog handlers) - the next save/load supersedes whatever was chosen
    // before, and this is what LoadLastChosen reapplies on the next scene load.
    public static void SetLastChosenSaveName(string fsmKey, string saveName) =>
        LastChosenByFsmKey[fsmKey] = saveName;

    // ---- Last-chosen-save-per-FsmKey manifest ----
    // Kept in memory only, not written to disk - a "last chosen" configuration should auto-reapply across
    // scene loads within the current game session, but not carry over into the next time the game itself
    // is launched. Resets naturally on process exit; a fresh Dictionary here on plugin load (Awake) would
    // be redundant since ScriptEngine reloads re-execute this static initializer along with the rest of
    // the assembly.
    private static readonly Dictionary<string, string> LastChosenByFsmKey = new();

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

    // Internal, like JoinPairs/SplitPairs below, so FsmLayoutStore writes the same self-labeled entry
    // format rather than inventing a second one for the same kind of data.
    internal const string PairSeparator = "; ";
    internal const string KeyValueSeparator = "=";
    private const string PatternSeparator = ", ";

    [Serializable]
    private sealed class FsmEditSetWire
    {
        public string FsmKey = "";

        // Blank on a file written before saves stopped being foldered by scene, and on any save the user
        // didn't pin to one - JsonUtility gives back the field's own "" default for a missing string, so
        // an old file reads as unpinned with no version check needed. See FsmEditSet.SceneName.
        public string SceneName = "";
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
        public List<string> StateColors = new();
        public List<string> TransitionRetargets = new();
        public List<string> StateTransitionAdditions = new();
        public List<string> EventAdditions = new();
        public List<string> GlobalEventAdditions = new();
        public List<string> SequencerOverrides = new();
    }

    // keysAndValues alternates key, value, key, value, ... e.g. JoinPairs("state", "Camp Idle", "field",
    // "MinReactDelay") -> "state=Camp Idle; field=MinReactDelay". Self-labeled so the file is directly
    // readable and each entry is independent of field order.
    internal static string JoinPairs(params string[] keysAndValues)
    {
        var parts = new List<string>(keysAndValues.Length / 2);
        for (int i = 0; i + 1 < keysAndValues.Length; i += 2)
        {
            parts.Add($"{keysAndValues[i]}{KeyValueSeparator}{keysAndValues[i + 1]}");
        }

        return string.Join(PairSeparator, parts.ToArray());
    }

    internal static Dictionary<string, string> SplitPairs(string joined)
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

    // sceneNameOverride is how Save stamps the pin the user chose in the Export dialog without writing it
    // onto the live edit set it was handed - GetActiveEditSet returns the manager's own instance, and a
    // save is not supposed to change what is currently in effect.
    private static FsmEditSetWire ToWire(FsmEditSet edits, string? sceneNameOverride = null)
    {
        var wire = new FsmEditSetWire { FsmKey = edits.FsmKey, SceneName = sceneNameOverride ?? edits.SceneName };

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

        foreach (StateColorOverride c in edits.StateColors)
        {
            wire.StateColors.Add(JoinPairs(
                "state", c.StateName,
                "color", c.ColorIndex.ToString(CultureInfo.InvariantCulture)));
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
        edits.SceneName = wire.SceneName;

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

        // Missing list entirely = a file saved before states could be recoloured; JsonUtility gives back the
        // field's own empty default in that case, so no version check is needed here.
        foreach (string s in wire.StateColors)
        {
            Dictionary<string, string> p = SplitPairs(s);
            edits.StateColors.Add(new StateColorOverride
            {
                StateName = p["state"],
                ColorIndex = int.Parse(p["color"], CultureInfo.InvariantCulture),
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
