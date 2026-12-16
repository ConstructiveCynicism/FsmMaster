// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Generic;
using UnityEngine;

namespace FsmMaster;

// Groups a flat FsmSnapshot into scene -> object -> FSM for drill-down selection (the old list
// panel, and now the Open dropdown), sorted alphabetically at each level so callers never have to
// format or sort anything themselves.
internal static class FsmDrilldownHierarchy
{
    public static List<SceneGroup> Build(FsmSnapshot snapshot)
    {
        var scenesByName = new Dictionary<string, SceneGroup>();
        var objectsByScene = new Dictionary<string, Dictionary<int, ObjectGroup>>();

        // How many live, placed objects share each FsmKey - what tells the Open dropdown an FSM has
        // duplicates worth offering a this-copy-only row for (see FsmIdentity's instance keys). Templates
        // and prefabs are left out: an edit never reaches them, so they are never what the row is about.
        var liveCopiesByKey = new Dictionary<string, int>();
        foreach (FsmIdentityInfo fsm in snapshot.Fsms)
        {
            if (fsm.IsPrefab || fsm.Template != null || fsm.Component == null)
            {
                continue;
            }

            liveCopiesByKey.TryGetValue(fsm.FsmKey, out int count);
            liveCopiesByKey[fsm.FsmKey] = count + 1;
        }

        for (int i = 0; i < snapshot.Fsms.Count; i++)
        {
            FsmIdentityInfo fsm = snapshot.Fsms[i];

            // fsm.Component can already be destroyed (Unity fake-null) if this snapshot is being
            // rebuilt from a stale FsmSnapshot mid scene-transition, before RefreshSnapshot has
            // replaced it with a freshly-collected one - accessing .gameObject on it throws
            // NullReferenceException (see the identical guard in FsmGraphOverlay.ResolveFsmInfo).
            // A template asset has no component by construction and is grouped by its own instance ID
            // instead - it lands in a bucket of its own (see FsmGameObjectPath.TemplateBucket), so its ID
            // can't collide with a GameObject's within a group.
            int instanceId;
            if (fsm.Template != null)
            {
                instanceId = fsm.Template.GetInstanceID();
            }
            else if (fsm.Component == null)
            {
                continue;
            }
            else
            {
                instanceId = fsm.Component.gameObject.GetInstanceID();
            }

            // Five cases, bucketed under readable pseudo-scene names rather than an empty-string scene
            // entry in the Open dropdown's scene list - all decided by FsmDataCollector.CollectSnapshot,
            // since telling the last two apart needs PlayMaker state this layer can't reach:
            //  - a real, named, valid scene: used as-is.
            //  - a valid scene with no name (the normal shape of Unity's own DontDestroyOnLoad pseudo-
            //    scene on most platforms): "DontDestroyOnLoad".
            //  - no valid scene, but already preprocessed: "Preprocessed". Hundreds of genuinely live,
            //    persistent objects on these engine generations (charm-slot and Hunter's Journal UI
            //    templates, for instance) report an invalid scene despite having run Awake() for real.
            //  - no valid scene and never preprocessed: "Prefabs" - a template held in memory, listed so
            //    an FSM can be read (and its layout arranged) without a copy of it being in the room.
            //  - no object at all: "Templates" - an FSM template asset, which is authored FSM data with
            //    no owning object anywhere, read-only for the same reason.
            string sceneName = fsm.SceneBucket;

            if (!scenesByName.TryGetValue(sceneName, out SceneGroup? sceneGroup))
            {
                sceneGroup = new SceneGroup { SceneName = sceneName };
                scenesByName[sceneName] = sceneGroup;
                objectsByScene[sceneName] = new Dictionary<int, ObjectGroup>();
            }

            Dictionary<int, ObjectGroup> objectsById = objectsByScene[sceneName];
            if (!objectsById.TryGetValue(instanceId, out ObjectGroup? objectGroup))
            {
                objectGroup = new ObjectGroup { InstanceId = instanceId, Label = fsm.GameObjectName };
                objectsById[instanceId] = objectGroup;
                sceneGroup.Objects.Add(objectGroup);
            }

            objectGroup.FsmIndices.Add(i);
            objectGroup.FsmLabels.Add(fsm.FsmName);
            objectGroup.FsmLiveCopies.Add(!fsm.IsPrefab && liveCopiesByKey.TryGetValue(fsm.FsmKey, out int copies) ? copies : 1);
        }

        var sceneGroups = new List<SceneGroup>(scenesByName.Values);
        sceneGroups.Sort((a, b) => string.CompareOrdinal(a.SceneName, b.SceneName));

        foreach (SceneGroup sceneGroup in sceneGroups)
        {
            sceneGroup.Objects.Sort((a, b) => string.CompareOrdinal(a.Label, b.Label));

            foreach (ObjectGroup objectGroup in sceneGroup.Objects)
            {
                // FsmIndices/FsmLabels are parallel lists - sort a permutation of indices by label,
                // then rebuild both lists in that order so they stay aligned.
                var order = new List<int>(objectGroup.FsmLabels.Count);
                for (int i = 0; i < objectGroup.FsmLabels.Count; i++)
                {
                    order.Add(i);
                }

                order.Sort((a, b) => string.CompareOrdinal(objectGroup.FsmLabels[a], objectGroup.FsmLabels[b]));

                var sortedIndices = new List<int>(order.Count);
                var sortedLabels = new List<string>(order.Count);
                var sortedCopies = new List<int>(order.Count);
                foreach (int i in order)
                {
                    sortedIndices.Add(objectGroup.FsmIndices[i]);
                    sortedLabels.Add(objectGroup.FsmLabels[i]);
                    sortedCopies.Add(objectGroup.FsmLiveCopies[i]);
                }

                objectGroup.FsmIndices = sortedIndices;
                objectGroup.FsmLabels = sortedLabels;
                objectGroup.FsmLiveCopies = sortedCopies;
            }
        }

        return sceneGroups;
    }
}

// One entry per distinct loaded scene containing at least one live PlayMakerFSM instance - root
// level of the scene -> object -> FSM drill-down.
internal sealed class SceneGroup
{
    public string SceneName = "";
    public List<ObjectGroup> Objects = new();
}

// One entry per distinct GameObject (keyed by instance ID, not name - many enemy/object instances
// in this game share identical names) that has at least one live PlayMakerFSM.
internal sealed class ObjectGroup
{
    public int InstanceId;
    public string Label = "";
    public List<int> FsmIndices = new();
    public List<string> FsmLabels = new();

    // Parallel to the two above: how many live objects share that FSM's key, 1 when this is the only one.
    public List<int> FsmLiveCopies = new();
}
