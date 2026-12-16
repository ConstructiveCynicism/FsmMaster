// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace FsmMaster;

// The string form of a GameObject reference - "<scene>:<Root>/<Child>/<Leaf>" - used everywhere a
// GameObject-holding action field is read or written. Every FsmMaster edit round-trips as an invariant
// string (see FsmEditModels, and FsmEditManager's own formatting/parsing section), which a live object
// reference can't be: so an object is addressed by where it sits in the loaded hierarchy instead. That
// also lets a saved preset re-resolve its reference on a later visit to the same room, rather than naming
// an instance that stopped existing the moment the scene unloaded.
//
// Objects sharing a name with a sibling - very common here, where one parent holds several identically
// named enemies - get a "#<n>" occurrence suffix on that one segment, so no two objects share an address.
// Resolution is deliberately best-effort: a path that matches nothing loaded leaves the field holding
// whatever it already had rather than clearing it (see FsmEditManager.AssignNamedVariable's GameObject
// case), since "this preset was loaded in a different room" and "this path has a typo in it" both land
// here and neither is a reason to wipe a reference.
internal static class FsmGameObjectPath
{
    // What an FsmOwnerDefault field reads as while it targets the FSM's own GameObject rather than a
    // specified one. Not a path (it names no object at all), and it can't be confused with one either:
    // every real address contains the scene separator and this doesn't.
    public const string UseOwnerValue = "Use Owner";

    // What that same option is shown as, which is not what it's stored as: presets already saved carry the
    // stored form above, and PlayMaker's own name for the option is no help to anyone reading a row - the
    // object being pointed at is the FSM's own. Both spellings parse (see IsUseOwner), only the stored one is
    // ever written.
    public const string UseOwnerLabel = "Self";

    // The bucket a GameObject with no scene of its own is addressed under. Unity's DontDestroyOnLoad
    // pseudo-scene is a valid scene whose name is empty on most platforms; an object reporting no valid
    // scene at all belongs to the engine's unnamed asset pseudo-scene - the prefab templates sitting in
    // memory, plus the handful of objects this game builds before any scene claims them.
    public const string DontDestroyOnLoadBucket = "DontDestroyOnLoad";
    public const string PrefabBucket = "Prefabs";

    // What an FSM whose owning object has no scene but has already run Preprocess() is listed under
    // instead - a genuinely live, persistent instance rather than an unplaced template (see
    // FsmDataCollector.CollectSnapshot, the only place that can tell the two apart, and
    // FsmDrilldownHierarchy.Build, which groups by what it decided). Not used for addressing: an
    // address has to stay the same string for as long as the object exists, and Preprocessed flips from
    // false to true the first time the object is enabled.
    public const string PreprocessedBucket = "Preprocessed";

    // Where FSM template assets are listed. Not an addressable bucket at all, unlike the ones above: a
    // template has no GameObject and so no path to resolve, and nothing addresses one. It exists so the
    // Open dropdown can group them apart from anything that has an object behind it - see
    // FsmDataCollector.CollectTemplateIdentities.
    public const string TemplateBucket = "Templates";

    private const char SceneSeparator = ':';
    private const char PathSeparator = '/';
    private const char OccurrenceSeparator = '#';

    // Describe is called from the state panel's per-frame value refreshers, once per visible
    // GameObject-holding row, so the hierarchy walk and string building it does are cached by instance ID
    // rather than repeated every frame - the point of the cache is the allocations, not the walk.
    // Instance IDs are unique per object, so a hit is always the same object; only renaming or reparenting
    // that object makes an entry wrong, which InvalidateCache is for (called on every scene load and on
    // every catalog rescan - see FsmGameObjectCatalog.BeginScan).
    private const int MaxCachedPaths = 512;
    private static readonly Dictionary<int, string> CachedPaths = new();

    public static void InvalidateCache()
    {
        CachedPaths.Clear();
        _cachedRoots = null;
    }

    // The address of one live object, or "" for none. "" is also what an unresolvable object would produce,
    // which is the same thing as far as every caller is concerned: nothing to point at.
    public static string Describe(GameObject? gameObject)
    {
        // Unity's fake-null: a destroyed object compares equal to null through the == operator only.
        if (gameObject == null)
        {
            return "";
        }

        int instanceId = gameObject.GetInstanceID();
        if (CachedPaths.TryGetValue(instanceId, out string? cached))
        {
            return cached;
        }

        string path = BuildPath(gameObject);
        if (CachedPaths.Count >= MaxCachedPaths)
        {
            CachedPaths.Clear();
        }

        CachedPaths[instanceId] = path;
        return path;
    }

    // Which scene bucket an object is addressed under - see the bucket constants above.
    public static string SceneBucketName(Scene scene)
    {
        if (scene.IsValid())
        {
            return string.IsNullOrEmpty(scene.name) ? DontDestroyOnLoadBucket : scene.name;
        }

        return PrefabBucket;
    }

    // Whether an object belongs to no loaded scene at all: a prefab template held in memory rather than
    // something placed in a room. These are addressable and inspectable like anything else - editing a
    // template is how a change reaches every copy instantiated from it later - but they are deliberately
    // kept in a bucket of their own, since a room's worth of real objects is what a player is normally
    // looking for and there are far more templates loaded than there are objects in any one scene.
    public static bool IsPrefabObject(GameObject gameObject) => !gameObject.scene.IsValid();

    // Whether a string names the FSM's own object rather than a specific one - either spelling, since the
    // label is what a row shows and therefore what someone hand-editing that row is most likely to type back.
    public static bool IsUseOwner(string value)
    {
        string trimmed = value.Trim();
        return trimmed == UseOwnerValue || trimmed == UseOwnerLabel;
    }

    // The scene bucket an address is under, or "" for a string that carries none (the scene-less form, or the
    // use-owner sentinel).
    public static string SceneBucketOf(string value)
    {
        int separator = value.IndexOf(SceneSeparator);
        return separator > 0 ? value.Substring(0, separator) : "";
    }

    // How an address is shown, as opposed to stored: without its scene bucket. The scene is what makes an
    // address unambiguous across everything loaded, but it's also the one part of it a player already knows -
    // they're standing in the room - and it costs a third of a narrow value box to repeat. Round-trips through
    // TryResolve, which resolves a scene-less path against every bucket.
    public static string DisplayName(string value)
    {
        if (IsUseOwner(value))
        {
            return UseOwnerLabel;
        }

        int separator = value.IndexOf(SceneSeparator);
        return separator >= 0 ? value.Substring(separator + 1) : value;
    }

    // How an address is shown when the view options' "Full Object Path" toggle is off: just the object's
    // own name, with no scene and no ancestry - the last path segment of DisplayName, occurrence suffix
    // included since that's part of what makes the name the object's own. Still resolves typed back in,
    // the same as DisplayName does, since TryResolve matches a bare name against every loaded root/child.
    public static string LeafName(string value)
    {
        if (IsUseOwner(value))
        {
            return UseOwnerLabel;
        }

        string display = DisplayName(value);
        int lastSeparator = display.LastIndexOf(PathSeparator);
        return lastSeparator >= 0 ? display.Substring(lastSeparator + 1) : display;
    }

    // Walks one root's whole subtree, calling visit with each object and its own address. Used by
    // FsmGameObjectCatalog to build the picker's list: the address is composed as the walk descends, so
    // the whole catalog costs one pass rather than one upward walk per object.
    public static void VisitSubtree(string sceneBucket, GameObject root, Action<GameObject, string> visit)
    {
        var prefix = new StringBuilder(sceneBucket);
        prefix.Append(SceneSeparator);
        VisitSubtree(root.transform, prefix.ToString(), visit);
    }

    private static void VisitSubtree(Transform transform, string prefix, Action<GameObject, string> visit)
    {
        string path = prefix + SegmentFor(transform);
        visit(transform.gameObject, path);

        int childCount = transform.childCount;
        if (childCount == 0)
        {
            return;
        }

        string childPrefix = path + PathSeparator;
        for (int i = 0; i < childCount; i++)
        {
            VisitSubtree(transform.GetChild(i), childPrefix, visit);
        }
    }

    // Finds the object one address names. Returns true with a null result for "" (nothing selected, which
    // is a legitimate value); false means the address named something that isn't loaded, which is not the
    // same thing and must not be treated as "clear this field".
    //
    // The scene bucket is optional: a path with no bucket in front of it is tried against every bucket in
    // turn, first full match winning. That's what makes the scene-less form rows are shown (see DisplayName)
    // something that can be typed or pasted straight back in, and it's also how a hand-written path stays
    // usable after the room it names is entered from a different scene.
    public static bool TryResolve(string value, out GameObject? result)
    {
        result = null;

        string trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return true;
        }

        int separator = trimmed.IndexOf(SceneSeparator);
        string? sceneBucket = separator > 0 ? trimmed.Substring(0, separator) : null;
        string path = separator > 0 ? trimmed.Substring(separator + 1) : trimmed;
        if (path.Length == 0)
        {
            return false;
        }

        string[] segments = path.Split(PathSeparator);
        foreach (GameObject root in FindRoots(sceneBucket, segments[0]))
        {
            GameObject? current = root;
            for (int i = 1; current != null && i < segments.Length; i++)
            {
                current = FindChild(current.transform, segments[i]);
            }

            // Only a candidate whose whole path resolves counts: with no bucket given there can be several
            // same-named roots, and the one that owns the rest of the path isn't necessarily the first.
            if (current != null)
            {
                result = current;
                return true;
            }
        }

        return false;
    }

    private static string BuildPath(GameObject gameObject)
    {
        // Segments are collected leaf-first (a Transform only knows its parent) and written out in
        // reverse, rather than repeatedly prepending to a string.
        var segments = new List<string>(8);
        Transform? transform = gameObject.transform;
        while (transform != null)
        {
            segments.Add(SegmentFor(transform));
            transform = transform.parent;
        }

        var builder = new StringBuilder(SceneBucketName(gameObject.scene));
        builder.Append(SceneSeparator);
        for (int i = segments.Count - 1; i >= 0; i--)
        {
            builder.Append(segments[i]);
            if (i > 0)
            {
                builder.Append(PathSeparator);
            }
        }

        return builder.ToString();
    }

    // One path segment: the object's name, plus "#<n>" when earlier siblings share that name.
    private static string SegmentFor(Transform transform)
    {
        int occurrence = OccurrenceOf(transform);
        return occurrence == 0
            ? transform.name
            : transform.name + OccurrenceSeparator + occurrence.ToString(CultureInfo.InvariantCulture);
    }

    // How many same-named siblings come before this one. Root objects are ordered by their scene's own
    // root list, which is stable for as long as the scene stays loaded; a root with no scene to enumerate
    // (a prefab template) is counted against CollectRoots' own list instead, which is the same order
    // FindRoots resolves an occurrence index against. That order comes from
    // Resources.FindObjectsOfTypeAll and isn't promised to be stable across frames, so a template
    // address is only as unique as its own name once it has been stored and re-read - which is the same
    // best-effort contract every address here carries (see TryResolve).
    private static int OccurrenceOf(Transform transform)
    {
        Transform? parent = transform.parent;
        if (parent != null)
        {
            int occurrence = 0;
            int childCount = parent.childCount;
            for (int i = 0; i < childCount; i++)
            {
                Transform child = parent.GetChild(i);
                if (child == transform)
                {
                    return occurrence;
                }

                if (child.name == transform.name)
                {
                    occurrence++;
                }
            }

            return occurrence;
        }

        GameObject rootObject = transform.gameObject;
        int rootOccurrence = 0;
        if (rootObject.scene.IsValid())
        {
            foreach (GameObject root in RootsOf(rootObject.scene))
            {
                if (root.transform == transform)
                {
                    return rootOccurrence;
                }

                if (root.name == transform.name)
                {
                    rootOccurrence++;
                }
            }

            return rootOccurrence;
        }

        foreach ((string bucket, GameObject root) in CollectRoots())
        {
            if (root == null || bucket != PrefabBucket)
            {
                continue;
            }

            if (root == rootObject)
            {
                return rootOccurrence;
            }

            if (root.name == transform.name)
            {
                rootOccurrence++;
            }
        }

        return rootOccurrence;
    }

    // Every root object of one scene, or nothing at all when that scene can't be enumerated - an object
    // reporting no valid (or a not-yet-loaded) scene throws from GetRootGameObjects rather than reporting
    // an empty list, and neither is an error case worth surfacing here.
    public static GameObject[] RootsOf(Scene scene)
    {
        if (!scene.IsValid() || !scene.isLoaded)
        {
            return ArrayPolyfill.Empty<GameObject>();
        }

        try
        {
            return scene.GetRootGameObjects();
        }
        catch (Exception)
        {
            return ArrayPolyfill.Empty<GameObject>();
        }
    }

    // The last CollectRoots result and the frame it was gathered on. Resolving an address needs the root
    // list, and a whole edit set being applied (a preset load, a Reset) resolves one per override per live
    // instance - all within one frame, against a hierarchy that cannot change in between. Without this, each
    // of those would repeat the walk over every loaded GameObject below.
    private static int _cachedRootsFrame = -1;
    private static List<(string SceneBucket, GameObject Root)>? _cachedRoots;

    // Every root object currently loaded, paired with the scene bucket it's addressed under - the one
    // enumeration both the catalog and path resolution build on.
    //
    // SceneManager's own scene list is walked first, and then every remaining root found among all loaded
    // GameObjects: Unity's DontDestroyOnLoad pseudo-scene is not one of the scenes SceneManager reports,
    // yet the objects living in it are exactly the persistent ones worth pointing an FSM at. Roots with no
    // valid scene at all are the prefab templates held in memory; they come last, under their own bucket
    // (see IsPrefabObject), so they're reachable without being mixed in with the room the player is in.
    public static List<(string SceneBucket, GameObject Root)> CollectRoots()
    {
        if (_cachedRoots != null && _cachedRootsFrame == Time.frameCount)
        {
            return _cachedRoots;
        }

        var roots = new List<(string SceneBucket, GameObject Root)>(64);
        var seenScenes = new List<Scene>(8);

        int sceneCount = UnityEngine.SceneManagement.SceneManager.sceneCount;
        for (int i = 0; i < sceneCount; i++)
        {
            Scene scene = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
            if (!scene.IsValid() || !scene.isLoaded)
            {
                continue;
            }

            seenScenes.Add(scene);
            string bucket = SceneBucketName(scene);
            foreach (GameObject root in RootsOf(scene))
            {
                roots.Add((bucket, root));
            }
        }

        // Non-generic FindObjectsOfTypeAll, since the generic overload isn't present on every Unity
        // version this compiles against (see LeakProfiler's own census calls).
        foreach (UnityEngine.Object candidate in Resources.FindObjectsOfTypeAll(typeof(GameObject)))
        {
            var gameObject = (GameObject)candidate;
            if (gameObject.transform.parent != null)
            {
                continue;
            }

            Scene scene = gameObject.scene;
            if (scene.IsValid() && seenScenes.Contains(scene))
            {
                continue;
            }

            roots.Add((SceneBucketName(scene), gameObject));
        }

        _cachedRoots = roots;
        _cachedRootsFrame = Time.frameCount;
        return roots;
    }

    // The root object(s) one leading segment could name - exactly one when a scene bucket was given, and one
    // per bucket holding a matching root when none was, since occurrence indices are counted within a bucket.
    private static List<GameObject> FindRoots(string? sceneBucket, string segment)
    {
        ParseSegment(segment, out string name, out int occurrence);

        var found = new List<GameObject>(1);
        var matchesPerBucket = new Dictionary<string, int>();
        foreach ((string bucket, GameObject root) in CollectRoots())
        {
            if (root == null || root.name != name || (sceneBucket != null && bucket != sceneBucket))
            {
                continue;
            }

            matchesPerBucket.TryGetValue(bucket, out int matches);
            matchesPerBucket[bucket] = matches + 1;
            if (matches == occurrence)
            {
                found.Add(root);
            }
        }

        return found;
    }

    private static GameObject? FindChild(Transform parent, string segment)
    {
        ParseSegment(segment, out string name, out int occurrence);

        int matches = 0;
        int childCount = parent.childCount;
        for (int i = 0; i < childCount; i++)
        {
            Transform child = parent.GetChild(i);
            if (child.name == name && matches++ == occurrence)
            {
                return child.gameObject;
            }
        }

        return null;
    }

    // Splits "Name#2" back into its parts. A name genuinely containing '#' round-trips as long as what
    // follows the last one isn't a number - the suffix is only recognised when it parses as one.
    private static void ParseSegment(string segment, out string name, out int occurrence)
    {
        name = segment;
        occurrence = 0;

        int marker = segment.LastIndexOf(OccurrenceSeparator);
        if (marker > 0 && int.TryParse(segment.Substring(marker + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            name = segment.Substring(0, marker);
            occurrence = parsed;
        }
    }
}
