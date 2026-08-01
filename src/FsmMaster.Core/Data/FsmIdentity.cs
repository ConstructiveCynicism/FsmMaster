// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Generic;
using System.Text.RegularExpressions;
using HutongGames.PlayMaker;

namespace FsmMaster;

// Groups live PlayMakerFSM components by a stable identity so edits made to one object apply to every
// scene-authored duplicate of it. Unity's editor "Duplicate" command appends " (1)", " (2)", etc. to the
// GameObject name (distinct from the "(Clone)" suffix runtime Instantiate calls append), so stripping that
// suffix recovers the shared base name duplicates were copied from.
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

    public static string GetObjectBaseName(string gameObjectName)
    {
        Match match = DuplicateSuffixPattern.Match(gameObjectName);
        return match.Success ? match.Groups["base"].Value : gameObjectName;
    }

    public static string GetFsmKey(string baseObjectName, string fsmName) => $"{baseObjectName}::{fsmName}";

    public static string GetFsmKey(PlayMakerFSM component) =>
        GetFsmKey(GetObjectBaseName(component.gameObject.name), component.FsmName);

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
