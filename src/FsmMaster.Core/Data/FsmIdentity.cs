// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using HutongGames.PlayMaker;

namespace FsmMaster;

// Groups live PlayMakerFSM components by a stable identity so edits made to one object apply to every
// scene-authored duplicate of it. Unity's editor "Duplicate" command appends " (1)", " (2)", etc. to the
// GameObject name (distinct from the "(Clone)" suffix runtime Instantiate calls append), so stripping that
// suffix recovers the shared base name duplicates were copied from.
//
// That grouping is the default and usually what's wanted - a preset for an enemy should reach every copy
// of it in the room. When it isn't, a key can be narrowed to exactly one copy: an *instance key* is the
// shared FsmKey plus the object's hierarchy address (see FsmGameObjectPath), "<FsmKey>@<scene>:<path>".
// The address is the one identity a scene-authored object has that survives a reload: the game assigns
// nothing persistent to a placed object at runtime, but its position in the hierarchy - including the
// "#n" occurrence suffix for siblings sharing a name - is the same every time the scene is built. A
// pinned edit set, tab, layout or save therefore carries the instance key as its FsmKey and flows through
// every existing per-key path unchanged; the only places that need to know about the split are the ones
// that match a key against live components, which go through the helpers below.
internal static class FsmIdentity
{
    // RegexOptions.Compiled throws ArgumentOutOfRangeException on hk1221's embedded Mono runtime
    // (confirmed live - its old System.Text.RegularExpressions build validates options against a
    // narrower bitmask that doesn't include Compiled) - this pattern is matched rarely enough (once per
    // discovered PlayMakerFSM component name, not a hot path) that the JIT-compiled fast path isn't
    // worth losing net35 support over.
#if NET35
    private static readonly Regex DuplicateSuffixPattern = new(@"^(?<base>.+) \(\d+\)$");
#else
    private static readonly Regex DuplicateSuffixPattern = new(@"^(?<base>.+) \(\d+\)$", RegexOptions.Compiled);
#endif

    // Separates the shared key from the instance address in an instance key. Neither half can contain it:
    // an FsmKey is "<object>::<fsm>" built from Unity object/FSM names, where '@' is legal, so the *first*
    // occurrence is taken as the split and the address (which never contains one - see
    // FsmGameObjectPath's own separators) is everything after it. A key whose object or FSM name itself
    // contains '@' is therefore never mistaken for an instance key unless an address follows.
    public const char InstanceSeparator = '@';

    public static string GetObjectBaseName(string gameObjectName)
    {
        Match match = DuplicateSuffixPattern.Match(gameObjectName);
        return match.Success ? match.Groups["base"].Value : gameObjectName;
    }

    public static string GetFsmKey(string baseObjectName, string fsmName) => $"{baseObjectName}::{fsmName}";

    public static string GetFsmKey(PlayMakerFSM component) =>
        GetFsmKey(GetObjectBaseName(component.gameObject.name), component.FsmName);

    // ---- Instance keys ----

    public static string GetInstanceKey(string fsmKey, string instancePath) => $"{fsmKey}{InstanceSeparator}{instancePath}";

    // The hierarchy address that pins a component to one copy, or "" for a component that can't be
    // addressed (destroyed, or a template with no object).
    public static string GetInstancePath(PlayMakerFSM? component) =>
        component == null ? "" : FsmGameObjectPath.Describe(component.gameObject);

    // The instance key for this exact component, or its plain FsmKey if it has no address.
    public static string GetInstanceKey(PlayMakerFSM component)
    {
        string fsmKey = GetFsmKey(component);
        string path = GetInstancePath(component);
        return path.Length == 0 ? fsmKey : GetInstanceKey(fsmKey, path);
    }

    public static bool IsInstanceKey(string key) => TrySplitInstanceKey(key, out _, out _);

    // The shared FsmKey an instance key narrows, or the key itself when it isn't one.
    public static string BaseKeyOf(string key) => TrySplitInstanceKey(key, out string baseKey, out _) ? baseKey : key;

    public static bool TrySplitInstanceKey(string key, out string fsmKey, out string instancePath)
    {
        // The address can only follow the FsmKey's own "::", and it always opens with a scene bucket
        // followed by FsmGameObjectPath's ':' before any '/' - so the first '@' after the "::" whose
        // remainder has that shape is the split. An object name containing '@' sits before the "::" and
        // is never considered; an FSM name containing '@' would only confuse this if what followed it
        // also looked like "<bucket>:<path>", which no real FSM name does.
        int keySeparator = key.IndexOf("::", StringComparison.Ordinal);
        int separator = keySeparator < 0 ? -1 : key.IndexOf(InstanceSeparator, keySeparator + 2);
        while (separator > 0 && separator < key.Length - 1)
        {
            int colon = key.IndexOf(':', separator + 1);
            int slash = key.IndexOf('/', separator + 1);
            if (colon > separator + 1 && (slash < 0 || colon < slash))
            {
                fsmKey = key.Substring(0, separator);
                instancePath = key.Substring(separator + 1);
                return true;
            }

            separator = key.IndexOf(InstanceSeparator, separator + 1);
        }

        fsmKey = key;
        instancePath = "";
        return false;
    }

    // Whether a live component is one of the FSMs a key names: every copy sharing the FsmKey for a plain
    // key, exactly the copy at the recorded address for an instance key.
    public static bool Matches(PlayMakerFSM? component, string key)
    {
        if (component == null)
        {
            return false;
        }

        if (!TrySplitInstanceKey(key, out string fsmKey, out string instancePath))
        {
            return GetFsmKey(component) == key;
        }

        return GetFsmKey(component) == fsmKey && GetInstancePath(component) == instancePath;
    }

    // Same test against an already-collected identity, which has its key and address to hand.
    public static bool Matches(FsmIdentityInfo identity, string key)
    {
        if (!TrySplitInstanceKey(key, out string fsmKey, out string instancePath))
        {
            return identity.FsmKey == key;
        }

        return identity.FsmKey == fsmKey && identity.Template == null && identity.InstancePath == instancePath;
    }

    // The components a key names within a scan's FsmKey groups: the group itself for a plain key, or the
    // members of the base key's group sitting at the instance address (one, in practice). Null when the
    // key names nothing in this scan.
    public static List<PlayMakerFSM>? FindInstances(Dictionary<string, List<PlayMakerFSM>> groupsByFsmKey, string key)
    {
        if (!TrySplitInstanceKey(key, out string fsmKey, out string instancePath))
        {
            return groupsByFsmKey.TryGetValue(key, out List<PlayMakerFSM>? group) ? group : null;
        }

        if (!groupsByFsmKey.TryGetValue(fsmKey, out List<PlayMakerFSM>? baseGroup))
        {
            return null;
        }

        List<PlayMakerFSM>? matches = null;
        foreach (PlayMakerFSM component in baseGroup)
        {
            if (component != null && GetInstancePath(component) == instancePath)
            {
                matches ??= new List<PlayMakerFSM>(1);
                matches.Add(component);
            }
        }

        return matches;
    }

    public static bool GroupContains(Dictionary<string, List<PlayMakerFSM>> groupsByFsmKey, string key)
    {
        List<PlayMakerFSM>? instances = FindInstances(groupsByFsmKey, key);
        return instances != null && instances.Count > 0;
    }

    // The last segment of an instance address - the object's own name as placed, "#n" suffix included -
    // which is how a pinned tab tells the player which copy it is looking at.
    public static string DescribeInstance(string instancePath)
    {
        int slash = instancePath.LastIndexOf('/');
        string leaf = slash >= 0 ? instancePath.Substring(slash + 1) : instancePath;
        int colon = leaf.IndexOf(':');
        return colon >= 0 && slash < 0 ? leaf.Substring(colon + 1) : leaf;
    }

    // The Fsm instances an edit for each key should actually be applied to, given the FsmKey groups a
    // scan produced. Prefab templates are dropped here rather than at discovery: they belong in the FSM
    // list and in a graph tab (an FSM's structure is worth reading whether or not a copy of it is
    // currently placed in the room), but not in the set an edit writes through. A template shares its
    // key with the live copies instantiated from it, so leaving one in would mean every ordinary edit to
    // a live object also reached into an FSM that has never been initialised - PlayMaker deserialises an
    // uninitialised state's actions against a null Fsm and logs an error per action field while doing it.
    public static Dictionary<string, List<Fsm>> CollectLiveInstances(Dictionary<string, List<PlayMakerFSM>> groupsByFsmKey)
    {
        var instancesByKey = new Dictionary<string, List<Fsm>>(groupsByFsmKey.Count);
        foreach (KeyValuePair<string, List<PlayMakerFSM>> group in groupsByFsmKey)
        {
            var instances = new List<Fsm>(group.Value.Count);
            foreach (PlayMakerFSM component in group.Value)
            {
                if (!FsmDataCollector.IsPrefabFsm(component))
                {
                    instances.Add(component.Fsm);
                }
            }

            instancesByKey[group.Key] = instances;
        }

        return instancesByKey;
    }

    public static Dictionary<string, List<PlayMakerFSM>> DiscoverFsmGroups(IEnumerable<PlayMakerFSM> components)
    {
        var groups = new Dictionary<string, List<PlayMakerFSM>>();

        foreach (PlayMakerFSM component in components)
        {
            string key = GetFsmKey(component);
            if (!groups.TryGetValue(key, out List<PlayMakerFSM>? list))
            {
                list = new List<PlayMakerFSM>();
                groups[key] = list;
            }

            list.Add(component);
        }

        return groups;
    }
}
