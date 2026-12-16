// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Generic;

namespace FsmMaster;

// A source of FSM content that exists in the game's files but isn't currently in memory, so the UI can
// ask for it to be brought in. Discovery only ever reports what is loaded (see FsmDiscoveryCensus), and
// a game that streams its content only materialises an asset once something has asked for it - so
// without a seam like this, whole categories of FSM are simply unreachable rather than merely unlisted.
//
// A seam rather than a Core implementation because how content is catalogued is per-game, not per-loader
// in any shared way: only one of the five targets ships a content catalog at all. A loader with nothing
// to offer here supplies nothing, and the browser (and the File menu row that opens it) is not built -
// see FsmRightPanel's own constructor parameter.
internal interface IFsmPrefabCatalog
{
    // Every prefab the catalog knows of, by the key LoadPrefab takes. Expected to be stable for the
    // session: the browser reads it once per open and filters that list, rather than re-asking per
    // keystroke.
    List<string> GetPrefabKeys();

    // Whether this prefab has already been brought in through this catalog. Deliberately not "is this
    // prefab resident" - an asset the game itself loaded is not something the mod can account for - so
    // the browser reads it as "already asked for", which is exactly what decides whether loading it
    // again would do anything.
    bool IsPrefabLoaded(string key);

    // Brings one prefab into memory and rescans, so its FSMs show up in the ordinary listing. False both
    // for "it failed" and for "it was already loaded" - IsPrefabLoaded is what tells those apart.
    bool LoadPrefab(string key);

    // Loads every FSM template the catalog can reach, which is all-or-nothing rather than one at a time:
    // templates are not addressed individually, so they are read a whole content bundle at a time. May
    // take many frames and is expected to report its own progress; the caller gets no completion signal.
    void LoadAllTemplates();
}
