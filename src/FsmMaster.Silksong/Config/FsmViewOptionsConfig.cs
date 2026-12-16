// SPDX-License-Identifier: EUPL-1.2
using BepInEx.Configuration;

namespace FsmMaster;

// Persists the View menu's own switches across sessions - which panels and which of the active-state
// panel's sub-tabs are shown, and the three display toggles alongside them.
//
// Bound against the same separate UI-state config file the panel layout uses rather than the plugin's
// main config, for the same reason: these are written by clicking a menu row, not by editing a settings
// file, and they belong with the rest of the auto-managed UI state instead of among the settings a
// player actually goes looking for.
internal sealed class FsmViewOptionsConfig : IFsmViewOptionsConfig
{
    private const string Section = "View";

    public IFsmConfigValue<bool> ShowMonitorPanel { get; }
    public IFsmConfigValue<bool> ShowInternalFields { get; }
    public IFsmConfigValue<bool> ShowTooltips { get; }
    public IFsmConfigValue<bool> ShowFullObjectPath { get; }
    public IFsmConfigValue<bool> ShowActionsDock { get; }
    public IFsmConfigValue<bool> ShowEventsDock { get; }
    public IFsmConfigValue<bool> ShowVariablesDock { get; }
    public IFsmConfigValue<bool> ShowSequencerDock { get; }

    private FsmViewOptionsConfig(ConfigFile config)
    {
        ShowMonitorPanel = BindFlag(config, "Show Monitor Panel", "Whether the tracked-variable/state monitor panel is shown.");
        ShowInternalFields = BindFlag(config, "Show Internal Fields", "Whether the Actions tab lists an action's private runtime bookkeeping fields alongside its authored parameters.");
        ShowTooltips = BindFlag(config, "Show Tooltips", "Whether resting the pointer on an action or field name pops that member's own PlayMaker tooltip text.");
        ShowFullObjectPath = BindFlag(config, "Show Full Object Path", "Whether a GameObject-holding row shows the object's whole hierarchy path or just its own name.");
        ShowActionsDock = BindFlag(config, "Show Actions Dock", "Whether the active-state panel offers its Actions sub-tab.");
        ShowEventsDock = BindFlag(config, "Show Events Dock", "Whether the active-state panel offers its Events sub-tab.");
        ShowVariablesDock = BindFlag(config, "Show Variables Dock", "Whether the active-state panel offers its Variables sub-tab.");
        ShowSequencerDock = BindFlag(config, "Show Sequencer Dock", "Whether the active-state panel offers its Sequencer sub-tab.");
    }

    public static FsmViewOptionsConfig Bind(ConfigFile config) => new(config);

    // All eight default to on, matching what the View menu showed before any of this was remembered.
    private static IFsmConfigValue<bool> BindFlag(ConfigFile config, string key, string description) =>
        new BepInExConfigValue<bool>(config.Bind(Section, key, true, $"{description} Changed in-game from the View menu."));
}
