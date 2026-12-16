// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace FsmMaster;

// Makes FSM content that is not currently in memory reachable, by loading it out of the game's own
// content catalog.
//
// The mod discovers FSMs by asking the engine for every loaded PlayMakerFSM, and FSM templates by asking
// for every loaded FsmTemplate. Both are complete answers to "what is loaded", and both are the only
// answers available, but neither is the same question as "what exists": this game streams its content,
// so an asset only exists as an object once something has asked for it. Worse for templates than for
// prefabs - a template is a plain asset with no scene keeping it alive, so the engine's own unused-asset
// sweep drops any the current room's FSMs do not actually reference. No change to how discovery
// enumerates widens either bound; the objects genuinely are not there. Loading them is the only way, and
// that is what this does.
//
// There are two levels to load at, and both are needed. The content catalog indexes assets something
// addresses by name, which covers prefabs (LoadAssetAsync by location) but not FSM templates: nothing
// addresses a template, it is reached as a dependency of the FSM that runs it, so it has no location of
// its own and the catalog records no PlayMaker types at all. What the catalog does index is the bundles,
// so templates are read a whole bundle at a time instead - see LoadAssetsFromBundles.
//
// Bound by reflection rather than by referencing the content-catalog assemblies. Three reasons, in order
// of weight: this is the only project of the five whose game ships them at all, so a compile-time
// reference would have to be Silksong-only anyway; the surface used here is small and stable enough that
// binding it by name costs little; and a mismatch degrades to "this feature is unavailable" and a log
// line rather than to a plugin that will not load. Everything type-independent is resolved once in
// TryCreate, so a shape this does not recognise is reported at startup instead of at first use.
//
// Loading is not free and not reversible without bookkeeping, so every handle taken here is kept and
// released in ReleaseAll - see FsmMasterPlugin.OnDestroy, which calls it. Hot-reloading the plugin
// without that would leak a bundle's worth of memory per reload.
internal sealed class AddressablePrefabSource
{
    // Resolved once at construction. LoadAssetAsync is kept as its generic definition: the asset type is
    // per-call (prefabs are GameObjects, FSM templates are not), and so are the handle members below,
    // since each asset type produces its own closed handle type.
    private readonly PropertyInfo _resourceLocators;
    private readonly PropertyInfo _allLocations;
    private readonly PropertyInfo _primaryKey;
    private readonly PropertyInfo _resourceType;
    private readonly MethodInfo _loadAssetAsyncDefinition;

    private readonly IFsmLog _log;

    // Per asset type: the closed LoadAssetAsync and the WaitForCompletion/Release of the handle it
    // returns. Built on first use of a type and reused after, so the reflection cost is paid twice a
    // session rather than per load.
    private readonly Dictionary<Type, AssetTypeBinding> _bindingsByType = new();

    // One entry per asset this has loaded, so a second request for the same asset is a no-op and every
    // handle has somewhere to be released from. Keyed by type as well as key: the same key can name
    // assets of different types.
    private readonly Dictionary<string, object> _handlesByTypeAndKey = new();

    private sealed class AssetTypeBinding
    {
        public MethodInfo LoadAssetAsync = null!;
        public MethodInfo WaitForCompletion = null!;
        public MethodInfo Release = null!;

        // Optional, unlike the three above: a handle shape without it can still be loaded and released,
        // it just cannot be polled, so the incremental path falls back to treating it as already done.
        public PropertyInfo? IsDone;
    }

    private AddressablePrefabSource(
        IFsmLog log,
        PropertyInfo resourceLocators,
        PropertyInfo allLocations,
        PropertyInfo primaryKey,
        PropertyInfo resourceType,
        MethodInfo loadAssetAsyncDefinition)
    {
        _log = log;
        _resourceLocators = resourceLocators;
        _allLocations = allLocations;
        _primaryKey = primaryKey;
        _resourceType = resourceType;
        _loadAssetAsyncDefinition = loadAssetAsyncDefinition;
    }

    // Null when this game build's content system isn't the shape below - the caller treats that as "no
    // catalog available" and everything else carries on unchanged.
    public static AddressablePrefabSource? TryCreate(IFsmLog log)
    {
        try
        {
            Type? addressables = FindType("UnityEngine.AddressableAssets.Addressables");
            Type? locator = FindType("UnityEngine.AddressableAssets.ResourceLocators.IResourceLocator");
            Type? location = FindType("UnityEngine.ResourceManagement.ResourceLocations.IResourceLocation");
            if (addressables == null || locator == null || location == null)
            {
                log.LogInfo("[FsmMaster] Content catalog not present in this build; catalog loading is off.");
                return null;
            }

            PropertyInfo? resourceLocators = addressables.GetProperty("ResourceLocators", BindingFlags.Public | BindingFlags.Static);
            PropertyInfo? allLocations = locator.GetProperty("AllLocations");
            PropertyInfo? primaryKey = location.GetProperty("PrimaryKey");
            PropertyInfo? resourceType = location.GetProperty("ResourceType");

            // The by-location overload specifically, not the by-key one: a key can name assets of several
            // types, and the location already carries the type the catalog walk filtered on.
            MethodInfo? loadAssetAsync = null;
            foreach (MethodInfo candidate in addressables.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (candidate.Name != "LoadAssetAsync" || !candidate.IsGenericMethodDefinition)
                {
                    continue;
                }

                ParameterInfo[] parameters = candidate.GetParameters();
                if (parameters.Length == 1 && parameters[0].ParameterType == location)
                {
                    loadAssetAsync = candidate;
                    break;
                }
            }

            if (resourceLocators == null || allLocations == null || primaryKey == null
                || resourceType == null || loadAssetAsync == null)
            {
                log.LogWarning("[FsmMaster] Content catalog present but not the expected shape; catalog loading is off.");
                return null;
            }

            return new AddressablePrefabSource(log, resourceLocators, allLocations, primaryKey, resourceType, loadAssetAsync);
        }
        catch (Exception exception)
        {
            log.LogWarning("[FsmMaster] Could not bind to the content catalog; catalog loading is off. " + exception.Message);
            return null;
        }
    }

    // Every prefab the catalog knows about, by the key Load takes.
    public List<string> GetPrefabKeys() => GetKeys(typeof(GameObject));

    public bool TryLoadPrefab(string key) => TryLoad(key, typeof(GameObject));

    // Reading the catalog loads nothing: a location is a description of where an asset would come from,
    // which is exactly what makes listing the whole game's content affordable when loading all of it
    // would not be.
    //
    // Deduplicated, because one asset is commonly reachable under several keys (its address and each
    // label it carries), and sorted so the list is stable between calls.
    public List<string> GetKeys(Type assetType)
    {
        var keys = new List<string>(1024);
        var seen = new HashSet<string>();

        try
        {
            foreach (object location in EnumerateLocations(assetType))
            {
                if (_primaryKey.GetValue(location, null) is string key && seen.Add(key))
                {
                    keys.Add(key);
                }
            }
        }
        catch (Exception exception)
        {
            _log.LogWarning("[FsmMaster] Could not read the content catalog: " + exception.Message);
            return keys;
        }

        keys.Sort(StringComparer.Ordinal);
        return keys;
    }

    public bool IsLoaded(string key, Type assetType) => _handlesByTypeAndKey.ContainsKey(HandleKey(key, assetType));

    // Loads one asset so its FSM content becomes discoverable, and reports whether anything new arrived.
    // Blocks until the asset is in memory rather than completing on a later frame: this only ever runs
    // from a deliberate "show me this" action, where the alternative is a graph that stays empty for an
    // unpredictable number of frames, and the wait is one bundle read.
    //
    // The caller is responsible for rescanning afterwards - loading an asset does not make anything
    // notice it - see FsmMasterPlugin.LoadCatalogPrefab.
    public bool TryLoad(string key, Type assetType)
    {
        string handleKey = HandleKey(key, assetType);
        if (_handlesByTypeAndKey.ContainsKey(handleKey))
        {
            return false;
        }

        try
        {
            AssetTypeBinding? binding = GetBinding(assetType);
            if (binding == null)
            {
                return false;
            }

            object? location = FindLocation(key, assetType);
            if (location == null)
            {
                _log.LogWarning($"[FsmMaster] No {assetType.Name} named '{key}' in the content catalog.");
                return false;
            }

            object handle = binding.LoadAssetAsync.Invoke(null, new[] { location })!;

            // Kept for release whatever the outcome: a handle that failed to produce an asset is still a
            // valid handle holding whatever it did manage to load.
            _handlesByTypeAndKey[handleKey] = handle;

            if (binding.WaitForCompletion.Invoke(handle, null) == null)
            {
                _log.LogWarning($"[FsmMaster] {assetType.Name} '{key}' failed to load from the content catalog.");
                return false;
            }

            _log.LogInfo($"[FsmMaster] Loaded {assetType.Name} '{key}' from the content catalog.");
            return true;
        }
        catch (Exception exception)
        {
            _log.LogWarning($"[FsmMaster] Could not load '{key}': " + exception.Message);
            return false;
        }
    }

    // Loads whole content bundles whose name contains nameFilter, and pulls every asset of assetType out
    // of each one, spread across frames. This exists because the catalog does not index every asset in
    // the game: it indexes the ones something addresses by name, and an asset that is only ever reached
    // as a dependency of one of those - which is what an FSM template is - has no location of its own to
    // load. Its bundle does, so that is the level this works at.
    //
    // The filter is a bundle-name substring rather than a type, for the same reason: type is exactly what
    // the catalog does not record for these. It is supplied by the caller (and configurable there) rather
    // than fixed here, since the grouping it names is this game's build layout and nothing guarantees it.
    //
    // Written as an IEnumerator rather than a blocking call because there is no honest way to make this
    // quick: it walks the whole catalog and then reads dozens of bundles off disk. Both halves yield -
    // the catalog walk on a frame budget, each load by polling its own completion - so the game keeps
    // running throughout. onProgress reports a 0..1 fraction and a label for the caller to display;
    // onComplete reports how many assets of assetType were pulled in.
    //
    // Loaded assets are not tracked individually: the bundle handle owns them, and releasing it in
    // ReleaseAll releases them with it.
    public IEnumerator LoadAssetsFromBundlesRoutine(
        string nameFilter,
        Type assetType,
        Action<float, string>? onProgress,
        Action<int>? onComplete)
    {
        Type? bundleResource = FindType("UnityEngine.ResourceManagement.ResourceProviders.IAssetBundleResource");
        MethodInfo? getAssetBundle = bundleResource?.GetMethod("GetAssetBundle");
        AssetTypeBinding? binding = bundleResource == null ? null : GetBinding(bundleResource);
        if (bundleResource == null || getAssetBundle == null || binding == null)
        {
            _log.LogWarning("[FsmMaster] Content bundles are not the expected shape; cannot load them directly.");
            onComplete?.Invoke(0);
            yield break;
        }

        onProgress?.Invoke(0f, "Reading content catalog...");

        var keys = new List<string>(128);
        IEnumerator collect = CollectKeysRoutine(bundleResource, nameFilter, keys);
        while (collect.MoveNext())
        {
            yield return null;
        }

        if (keys.Count == 0)
        {
            _log.LogWarning($"[FsmMaster] No content bundles match '{nameFilter}'.");
            onComplete?.Invoke(0);
            yield break;
        }

        int loaded = 0;
        int bundles = 0;
        for (int i = 0; i < keys.Count; i++)
        {
            string key = keys[i];
            onProgress?.Invoke(i / (float)keys.Count, $"Loading bundle {i + 1} of {keys.Count}");

            // Starting a load and reading its result are separate steps with a yield between them, so each
            // is its own guarded helper - a yield cannot sit inside a try that has a catch clause.
            object? handle = BeginBundleLoad(key, bundleResource, binding);
            if (handle == null)
            {
                continue;
            }

            while (!IsHandleDone(binding, handle))
            {
                yield return null;
            }

            AssetBundle? bundle = ResolveBundle(key, binding, getAssetBundle, handle);
            if (bundle == null)
            {
                continue;
            }

            bundles++;

            // LoadAllAssetsAsync, not LoadAllAssets: having the bundle open is not the same as having its
            // contents loaded, and that deserialization is the expensive half - the synchronous form of it
            // is what made this stall in the first place.
            AssetBundleRequest? request = BeginLoadAllAssets(key, bundle, assetType);
            if (request == null)
            {
                continue;
            }

            while (!request.isDone)
            {
                onProgress?.Invoke((i + request.progress) / keys.Count, $"Loading bundle {i + 1} of {keys.Count}");
                yield return null;
            }

            loaded += CountLoaded(key, request);
        }

        onProgress?.Invoke(1f, $"Loaded {loaded} {assetType.Name}(s)");
        _log.LogInfo($"[FsmMaster] Read {bundles} bundle(s) matching '{nameFilter}' for {assetType.Name}.");
        onComplete?.Invoke(loaded);
    }

    // The catalog walk, sliced. Same frame budget the GameObject picker's own scan uses, and for the same
    // reason: this is thousands of locations and whatever is driving it has to keep drawing.
    private IEnumerator CollectKeysRoutine(Type assetType, string nameFilter, List<string> into)
    {
        const float frameBudgetSeconds = 0.002f;

        var seen = new HashSet<string>();
        float sliceEnd = Time.realtimeSinceStartup + frameBudgetSeconds;

        // Pulled one location at a time rather than through GetKeys, which walks the lot in one go.
        IEnumerator<object> locations = EnumerateLocations(assetType).GetEnumerator();
        while (true)
        {
            object? location = NextLocation(locations);
            if (location == null)
            {
                break;
            }

            if (_primaryKey.GetValue(location, null) is string key
                && key.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) >= 0
                && seen.Add(key))
            {
                into.Add(key);
            }

            if (Time.realtimeSinceStartup >= sliceEnd)
            {
                yield return null;
                sliceEnd = Time.realtimeSinceStartup + frameBudgetSeconds;
            }
        }

        into.Sort(StringComparer.Ordinal);
    }

    // Null both for "the walk is finished" and for "the walk threw", which the caller treats the same:
    // whatever has been collected so far is what there is.
    private object? NextLocation(IEnumerator<object> locations)
    {
        try
        {
            return locations.MoveNext() ? locations.Current : null;
        }
        catch (Exception exception)
        {
            _log.LogWarning("[FsmMaster] Could not read the content catalog: " + exception.Message);
            return null;
        }
    }

    private object? BeginBundleLoad(string key, Type bundleResource, AssetTypeBinding binding)
    {
        try
        {
            string handleKey = HandleKey(key, bundleResource);
            if (_handlesByTypeAndKey.TryGetValue(handleKey, out object? existing))
            {
                return existing;
            }

            object? location = FindLocation(key, bundleResource);
            if (location == null)
            {
                return null;
            }

            object handle = binding.LoadAssetAsync.Invoke(null, new[] { location })!;
            _handlesByTypeAndKey[handleKey] = handle;
            return handle;
        }
        catch (Exception exception)
        {
            _log.LogWarning($"[FsmMaster] Could not start loading bundle '{key}': " + exception.Message);
            return null;
        }
    }

    // A handle whose IsDone cannot be read is treated as done rather than polled forever. The load is
    // then reported as failed by the resolve step below, which is recoverable; a routine that never
    // finishes is not.
    private bool IsHandleDone(AssetTypeBinding binding, object handle)
    {
        try
        {
            return binding.IsDone == null || (bool)binding.IsDone.GetValue(handle, null)!;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private AssetBundle? ResolveBundle(string key, AssetTypeBinding binding, MethodInfo getAssetBundle, object handle)
    {
        try
        {
            object? resource = binding.WaitForCompletion.Invoke(handle, null);
            return resource == null ? null : getAssetBundle.Invoke(resource, null) as AssetBundle;
        }
        catch (Exception exception)
        {
            _log.LogWarning($"[FsmMaster] Could not open bundle '{key}': " + exception.Message);
            return null;
        }
    }

    private AssetBundleRequest? BeginLoadAllAssets(string key, AssetBundle bundle, Type assetType)
    {
        try
        {
            return bundle.LoadAllAssetsAsync(assetType);
        }
        catch (Exception exception)
        {
            _log.LogWarning($"[FsmMaster] Could not read bundle '{key}': " + exception.Message);
            return null;
        }
    }

    private int CountLoaded(string key, AssetBundleRequest request)
    {
        try
        {
            return request.allAssets.Length;
        }
        catch (Exception exception)
        {
            _log.LogWarning($"[FsmMaster] Could not count assets from bundle '{key}': " + exception.Message);
            return 0;
        }
    }

    // A histogram of what the catalog actually indexes, by asset type. Worth having permanently: the
    // catalog's contents are a property of how the game was built, not of anything visible from the
    // code, and "the type you are asking for has no entries at all" is otherwise indistinguishable from
    // "the load failed".
    public void LogCatalogSummary()
    {
        var byType = new Dictionary<string, int>();
        int total = 0;

        try
        {
            foreach (object? locator in Enumerate(_resourceLocators.GetValue(null, null)))
            {
                if (locator == null)
                {
                    continue;
                }

                foreach (object? location in Enumerate(_allLocations.GetValue(locator, null)))
                {
                    if (location == null)
                    {
                        continue;
                    }

                    total++;
                    string name = ((Type?)_resourceType.GetValue(location, null))?.FullName ?? "<none>";
                    byType.TryGetValue(name, out int count);
                    byType[name] = count + 1;
                }
            }
        }
        catch (Exception exception)
        {
            _log.LogWarning("[FsmMaster] Could not summarise the content catalog: " + exception.Message);
            return;
        }

        var report = new System.Text.StringBuilder(512);
        report.Append("[FsmMaster] Content catalog: ").Append(total).Append(" location(s) by asset type:");
        foreach (KeyValuePair<string, int> entry in byType)
        {
            report.Append("\n    ").Append(entry.Key).Append(" = ").Append(entry.Value);
        }

        _log.LogInfo(report.ToString());
    }

    // Hands every loaded asset back. Called from the plugin's OnDestroy, so a hot reload starts from the
    // same memory the game would have had without the mod - see this class's own header.
    public void ReleaseAll()
    {
        foreach (KeyValuePair<string, object> entry in _handlesByTypeAndKey)
        {
            try
            {
                entry.Value.GetType().GetMethod("Release", BindingFlags.Public | BindingFlags.Instance)
                    ?.Invoke(entry.Value, null);
            }
            catch (Exception exception)
            {
                _log.LogWarning($"[FsmMaster] Could not release '{entry.Key}': " + exception.Message);
            }
        }

        _handlesByTypeAndKey.Clear();
    }

    private AssetTypeBinding? GetBinding(Type assetType)
    {
        if (_bindingsByType.TryGetValue(assetType, out AssetTypeBinding? cached))
        {
            return cached;
        }

        MethodInfo load = _loadAssetAsyncDefinition.MakeGenericMethod(assetType);
        MethodInfo? waitForCompletion = load.ReturnType.GetMethod("WaitForCompletion", BindingFlags.Public | BindingFlags.Instance);
        MethodInfo? release = load.ReturnType.GetMethod("Release", BindingFlags.Public | BindingFlags.Instance);
        if (waitForCompletion == null || release == null)
        {
            _log.LogWarning($"[FsmMaster] Content catalog load handles for {assetType.Name} are not the expected shape.");
            return null;
        }

        var binding = new AssetTypeBinding
        {
            LoadAssetAsync = load,
            WaitForCompletion = waitForCompletion,
            Release = release,
            IsDone = load.ReturnType.GetProperty("IsDone", BindingFlags.Public | BindingFlags.Instance),
        };

        _bindingsByType[assetType] = binding;
        return binding;
    }

    private object? FindLocation(string key, Type assetType)
    {
        foreach (object location in EnumerateLocations(assetType))
        {
            if ((string?)_primaryKey.GetValue(location, null) == key)
            {
                return location;
            }
        }

        return null;
    }

    private IEnumerable<object> EnumerateLocations(Type assetType)
    {
        foreach (object? locator in Enumerate(_resourceLocators.GetValue(null, null)))
        {
            if (locator == null)
            {
                continue;
            }

            foreach (object? location in Enumerate(_allLocations.GetValue(locator, null)))
            {
                // Exact type match rather than assignability: the catalog records the concrete type each
                // location produces, and a subtype match would offer keys the typed load then rejects.
                if (location != null && (Type?)_resourceType.GetValue(location, null) == assetType)
                {
                    yield return location;
                }
            }
        }
    }

    private static string HandleKey(string key, Type assetType) => assetType.Name + ":" + key;

    // The catalog interfaces are only known here as System.Type, so their generic IEnumerable<T> members
    // are consumed through the non-generic interface every one of them also implements.
    private static IEnumerable Enumerate(object? sequence) => sequence as IEnumerable ?? ArrayPolyfill.Empty<object>();

    private static Type? FindType(string fullName)
    {
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type? found = assembly.GetType(fullName, throwOnError: false);
            if (found != null)
            {
                return found;
            }
        }

        return null;
    }
}
