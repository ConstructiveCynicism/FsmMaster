// SPDX-License-Identifier: EUPL-1.2
namespace FsmMaster;

// Persisted backing store for the View menu's own switches (FsmViewOptions), so a layout the player
// picked - monitor panel off, only the Actions dock open, tooltips off - is still there on the next
// launch instead of being rebuilt by hand every session.
//
// Not every FsmViewOptions flag is here. ShowMainPanel is the graph overlay's minimal-view state, which
// the toggle-minimal-view hotkey shares and RestoreFullView forces back on whenever the overlay is
// re-opened, so there is nothing stable to persist; ObjectPickActive is a one-shot arm signal that is
// always cleared by the time a session ends. The eight below are the ones a player sets once and
// expects to stay set.
public interface IFsmViewOptionsConfig
{
    IFsmConfigValue<bool> ShowMonitorPanel { get; }

    IFsmConfigValue<bool> ShowInternalFields { get; }

    IFsmConfigValue<bool> ShowTooltips { get; }

    IFsmConfigValue<bool> ShowFullObjectPath { get; }

    IFsmConfigValue<bool> ShowActionsDock { get; }

    IFsmConfigValue<bool> ShowEventsDock { get; }

    IFsmConfigValue<bool> ShowVariablesDock { get; }

    IFsmConfigValue<bool> ShowSequencerDock { get; }
}
