// SPDX-License-Identifier: EUPL-1.2
namespace FsmMaster;

// The two switches behind layout persistence (see FsmLayoutStore), bundled so the edit manager, the right
// panel and the Preferences dialog each take one parameter rather than a pair of loose config values.
// Both default to on in every loader's own settings wiring: a graph arranged by hand is worth keeping
// without having to ask for it, and neither switch can change what an FSM actually does.
//
// A loader that supplies none of this at all (a future one, or a test) leaves layouts in memory for the
// session and never touches disk - see FsmEditManager's own null handling.
internal sealed class FsmLayoutSaveConfig
{
    public FsmLayoutSaveConfig(IFsmConfigValue<bool> autoSave, IFsmConfigValue<bool> autoLoad)
    {
        AutoSave = autoSave;
        AutoLoad = autoLoad;
    }

    // Writes a key's layout back to disk shortly after it changes - see FsmEditManager.PollPendingActivations,
    // which is where the write actually happens so one drag gesture costs one write rather than one per
    // node per instance.
    public IFsmConfigValue<bool> AutoSave { get; }

    // Reads a key's stored layout back the first time a tab is opened for it this session, and reapplies it
    // to every later instance of that key (scene revisit, pooled respawn) for as long as the session lasts.
    public IFsmConfigValue<bool> AutoLoad { get; }
}
