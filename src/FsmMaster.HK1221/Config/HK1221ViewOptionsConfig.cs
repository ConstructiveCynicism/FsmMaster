// SPDX-License-Identifier: EUPL-1.2
namespace FsmMaster;

// IFsmViewOptionsConfig wrapper over FsmMasterGlobalSettings' own View-menu properties, so the panel and
// dock layout a player picked is still there next launch. This loader has no live settings UI able to
// change these behind the View menu's back (the Preferences dialog covers the graph-detail settings
// only), so the values are read once when FsmViewOptions is built and written straight through on every
// menu click after that.
internal sealed class HK1221ViewOptionsConfig : IFsmViewOptionsConfig
{
    public IFsmConfigValue<bool> ShowMonitorPanel { get; }
    public IFsmConfigValue<bool> ShowInternalFields { get; }
    public IFsmConfigValue<bool> ShowTooltips { get; }
    public IFsmConfigValue<bool> ShowFullObjectPath { get; }
    public IFsmConfigValue<bool> ShowActionsDock { get; }
    public IFsmConfigValue<bool> ShowEventsDock { get; }
    public IFsmConfigValue<bool> ShowVariablesDock { get; }
    public IFsmConfigValue<bool> ShowSequencerDock { get; }

    public HK1221ViewOptionsConfig(FsmMasterGlobalSettings settings)
    {
        ShowMonitorPanel = new FieldConfigValue<bool>(() => settings.ShowMonitorPanel, v => settings.ShowMonitorPanel = v);
        ShowInternalFields = new FieldConfigValue<bool>(() => settings.ShowInternalFields, v => settings.ShowInternalFields = v);
        ShowTooltips = new FieldConfigValue<bool>(() => settings.ShowTooltips, v => settings.ShowTooltips = v);
        ShowFullObjectPath = new FieldConfigValue<bool>(() => settings.ShowFullObjectPath, v => settings.ShowFullObjectPath = v);
        ShowActionsDock = new FieldConfigValue<bool>(() => settings.ShowActionsDock, v => settings.ShowActionsDock = v);
        ShowEventsDock = new FieldConfigValue<bool>(() => settings.ShowEventsDock, v => settings.ShowEventsDock = v);
        ShowVariablesDock = new FieldConfigValue<bool>(() => settings.ShowVariablesDock, v => settings.ShowVariablesDock = v);
        ShowSequencerDock = new FieldConfigValue<bool>(() => settings.ShowSequencerDock, v => settings.ShowSequencerDock = v);
    }
}
