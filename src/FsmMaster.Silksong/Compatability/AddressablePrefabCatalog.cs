// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Generic;

namespace FsmMaster;

// Presents the game's content catalog to the UI as an IFsmPrefabCatalog, so the prefab browser can list
// and load content without knowing anything about how it is stored - see AddressablePrefabSource, which
// is where the reflection binding and the handle bookkeeping actually live.
//
// Everything goes through the plugin rather than straight to the source: loading a prefab is only half
// the operation (a rescan is what makes its FSMs appear at all), the template load is a coroutine the
// plugin owns, and the source itself is released and dropped in OnDestroy - routing through the plugin
// keeps the one null check that covers all of that in one place. Holds no subscriptions of its own, so
// it needs no teardown beyond being dropped with the panel that holds it.
internal sealed class AddressablePrefabCatalog : IFsmPrefabCatalog
{
    private readonly FsmMasterPlugin _plugin;

    public AddressablePrefabCatalog(FsmMasterPlugin plugin) => _plugin = plugin;

    public List<string> GetPrefabKeys() => _plugin.GetCatalogPrefabKeys();

    public bool IsPrefabLoaded(string key) => _plugin.IsCatalogPrefabLoaded(key);

    public bool LoadPrefab(string key) => _plugin.LoadCatalogPrefab(key);

    public void LoadAllTemplates() => _plugin.LoadAllCatalogTemplates();
}
