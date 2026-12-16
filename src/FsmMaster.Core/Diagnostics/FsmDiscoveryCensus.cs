// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace FsmMaster;

// One-shot audit of how complete a discovery scan actually was, written to the log whenever diagnostics
// are on (see FsmGraphOverlay.RefreshSnapshot, the only caller).
//
// The question this exists to answer is "which PlayMakerFSMs are loaded but did not make it into the
// snapshot, and what do they have in common". Discovery is built on Unity's own object enumeration, and
// each of the two calls available has its own exclusions: the scene-object query drops anything flagged
// not to be saved, and the all-loaded-objects query only ever reports what is currently resident in
// memory. Neither exclusion is visible from the resulting array, so the only way to size them is to
// enumerate the same population three different ways and diff the results:
//
//  - the array discovery actually produced;
//  - every loaded PlayMakerFSM, asked for by component type;
//  - every loaded PlayMakerFSM, found by walking every loaded GameObject instead.
//
// The third pass is the control for the second: if a component-typed query is skipping a class of object,
// asking the objects themselves is what shows it. They are expected to agree, and the report is worth
// far less on the day they do not.
//
// Owners are also bucketed by hide flags, since "flagged not to be saved" is the exclusion most likely to
// be silently eating live objects, and by scene validity, since that is what separates a template held in
// memory from something placed in a room (see FsmGameObjectPath.IsPrefabObject).
//
// Deliberately expensive - it walks every loaded GameObject in the process - and therefore only ever run
// once per scan, behind the diagnostics toggle, never per frame.
internal static class FsmDiscoveryCensus
{
    // Enough of the offenders to recognise what they are without turning one scan into a thousand log
    // lines. A histogram answers "how many"; these answer "of what".
    private const int SamplesPerBucket = 8;

    public static void Report(IFsmLog log, string sceneName, PlayMakerFSM[] discovered)
    {
        var discoveredIds = new HashSet<int>();
        foreach (PlayMakerFSM component in discovered)
        {
            if (component != null)
            {
                discoveredIds.Add(component.GetInstanceID());
            }
        }

        // Non-generic overloads throughout: the generic ones are not present on every Unity version this
        // compiles against (see FsmGameObjectPath.CollectRoots and LeakProfiler's census calls).
        Object[] byType = Resources.FindObjectsOfTypeAll(typeof(PlayMakerFSM));
        Object[] allGameObjects = Resources.FindObjectsOfTypeAll(typeof(GameObject));

        var byTypeIds = new HashSet<int>();
        var missedOwnerFlags = new Dictionary<HideFlags, int>();
        var missedSamples = new List<string>(SamplesPerBucket);
        int missedInScene = 0;
        int missedSceneless = 0;

        int inScene = 0;
        int persistentScene = 0;
        int scenelessPreprocessed = 0;
        int scenelessTemplate = 0;

        foreach (Object candidate in byType)
        {
            var component = (PlayMakerFSM)candidate;
            byTypeIds.Add(component.GetInstanceID());

            GameObject owner = component.gameObject;
            bool sceneless = FsmGameObjectPath.IsPrefabObject(owner);
            if (!sceneless)
            {
                if (string.IsNullOrEmpty(owner.scene.name))
                {
                    persistentScene++;
                }
                else
                {
                    inScene++;
                }
            }
            else if (component.Fsm.Preprocessed)
            {
                scenelessPreprocessed++;
            }
            else
            {
                scenelessTemplate++;
            }

            if (discoveredIds.Contains(component.GetInstanceID()))
            {
                continue;
            }

            if (sceneless)
            {
                missedSceneless++;
            }
            else
            {
                missedInScene++;
            }

            Increment(missedOwnerFlags, owner.hideFlags);
            if (missedSamples.Count < SamplesPerBucket)
            {
                missedSamples.Add(owner.name + " [" + component.FsmName + "] scene='"
                    + (sceneless ? "<none>" : owner.scene.name) + "' flags=" + owner.hideFlags);
            }
        }

        // The control pass, plus the hide-flag picture for owners the component query did report - the
        // "is every template really reachable" half of the question, which is about GameObjects rather
        // than about FSMs.
        var ownerFlags = new Dictionary<HideFlags, int>();
        var scenelessObjectFlags = new Dictionary<HideFlags, int>();
        int scenelessObjects = 0;
        int byWalk = 0;
        int byWalkOnly = 0;
        var byWalkOnlySamples = new List<string>(SamplesPerBucket);

        foreach (Object candidate in allGameObjects)
        {
            var gameObject = (GameObject)candidate;
            if (FsmGameObjectPath.IsPrefabObject(gameObject))
            {
                scenelessObjects++;
                Increment(scenelessObjectFlags, gameObject.hideFlags);
            }

            Component[] components = gameObject.GetComponents(typeof(PlayMakerFSM));
            if (components.Length == 0)
            {
                continue;
            }

            Increment(ownerFlags, gameObject.hideFlags);
            foreach (Component component in components)
            {
                byWalk++;
                if (byTypeIds.Contains(component.GetInstanceID()))
                {
                    continue;
                }

                byWalkOnly++;
                if (byWalkOnlySamples.Count < SamplesPerBucket)
                {
                    byWalkOnlySamples.Add(gameObject.name + " flags=" + gameObject.hideFlags);
                }
            }
        }

        var report = new StringBuilder(1024);
        report.Append("[FsmMaster] Discovery census for scene '").Append(sceneName).Append("':");
        report.Append("\n  FSMs: discovery reported ").Append(discovered.Length)
            .Append(", component query found ").Append(byType.Length)
            .Append(", GameObject walk found ").Append(byWalk)
            .Append(" (across ").Append(allGameObjects.Length).Append(" loaded GameObjects).");
        report.Append("\n  Component query breakdown: ").Append(inScene).Append(" in a named scene, ")
            .Append(persistentScene).Append(" persistent (unnamed scene), ")
            .Append(scenelessPreprocessed).Append(" sceneless but preprocessed, ")
            .Append(scenelessTemplate).Append(" sceneless templates.");
        report.Append("\n  Missed by discovery: ").Append(missedInScene + missedSceneless)
            .Append(" (").Append(missedInScene).Append(" with a scene, ")
            .Append(missedSceneless).Append(" without).");
        AppendHistogram(report, "  Missed owner hide flags", missedOwnerFlags);
        AppendSamples(report, "  Missed samples", missedSamples);
        report.Append("\n  Found by the GameObject walk but not by the component query: ").Append(byWalkOnly).Append('.');
        AppendSamples(report, "  Walk-only samples", byWalkOnlySamples);
        AppendHistogram(report, "  Hide flags of every FSM owner", ownerFlags);
        report.Append("\n  Sceneless GameObjects loaded: ").Append(scenelessObjects).Append('.');
        AppendHistogram(report, "  Hide flags of sceneless GameObjects", scenelessObjectFlags);
        AppendTemplateAssets(report);

        log.LogInfo(report.ToString());
    }

    // FSM templates are a second population entirely: a template is a ScriptableObject asset holding an Fsm,
    // not a component on a GameObject, so no amount of walking the object graph reaches one and discovery
    // has never reported them. They are counted here because they are FSM content a scan is silently
    // missing, and because their count is the measure of what listing them would be worth.
    private static void AppendTemplateAssets(StringBuilder report)
    {
        Object[] templates = Resources.FindObjectsOfTypeAll(typeof(FsmTemplate));
        report.Append("\n  FSM template assets resident (not reported by discovery at all): ")
            .Append(templates.Length).Append('.');

        int shown = 0;
        foreach (Object candidate in templates)
        {
            if (shown++ >= SamplesPerBucket)
            {
                break;
            }

            report.Append("\n    ").Append(candidate.name);
        }
    }

    private static void Increment(Dictionary<HideFlags, int> histogram, HideFlags flags)
    {
        histogram.TryGetValue(flags, out int count);
        histogram[flags] = count + 1;
    }

    private static void AppendHistogram(StringBuilder report, string label, Dictionary<HideFlags, int> histogram)
    {
        if (histogram.Count == 0)
        {
            return;
        }

        report.Append('\n').Append(label).Append(':');
        foreach (KeyValuePair<HideFlags, int> entry in histogram)
        {
            report.Append(' ').Append(entry.Key).Append('=').Append(entry.Value);
        }
    }

    private static void AppendSamples(StringBuilder report, string label, List<string> samples)
    {
        if (samples.Count == 0)
        {
            return;
        }

        report.Append('\n').Append(label).Append(':');
        foreach (string sample in samples)
        {
            report.Append("\n    ").Append(sample);
        }
    }
}
