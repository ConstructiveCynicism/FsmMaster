// SPDX-License-Identifier: EUPL-1.2
namespace FsmMaster;

// Everything the View menu switches on and off, in one object shared between the menu rows that write
// it and the widgets that read it. It's owned by the loader rather than by any one panel because the
// things it controls don't share a parent: the monitor panel is a sibling of the right panel, so the
// only place that sees both is whoever built them, and the main panel's own visibility belongs to the
// graph overlay.
//
// ShowMainPanel is deliberately the graph overlay's existing minimal-view state rather than a second,
// independent flag (see FsmGraphOverlay.SelectionUiVisible) - the View menu row and the
// toggle-minimal-view hotkey are one switch. A flag of its own would let the row hide the panel that
// holds the only control able to bring it back.
//
// Revision is bumped on every change and polled by whatever has to rebuild when one of these flips,
// rather than exposing an event to subscribe to: polling a revision key is what the rest of the UI
// already does, and it leaves nothing to unhook on a ScriptEngine reload.
//
// Most of these are settings rather than session state, so they're read from (and written straight back
// to) a loader-provided store - see IFsmViewOptionsConfig for which ones and why the other two aren't.
// A loader that passes none keeps the old per-session behavior, which is also what the defaults below
// still describe.
internal sealed class FsmViewOptions
{
    private readonly IFsmViewOptionsConfig? _config;

    private bool _showMainPanel = true;
    private bool _showMonitorPanel = true;
    private bool _showInternalFields = true;
    private bool _showTooltips = true;
    private bool _showFullObjectPath = true;
    private bool _showActionsDock = true;
    private bool _showEventsDock = true;
    private bool _showVariablesDock = true;
    private bool _showSequencerDock = true;
    private bool _objectPickActive;

    public int Revision { get; private set; }

    public FsmViewOptions(IFsmViewOptionsConfig? config = null)
    {
        _config = config;
        if (config == null)
        {
            return;
        }

        // Assigned to the fields directly rather than through the properties: this is the starting
        // state, not a change to one, so it must not bump Revision or write every value straight back
        // out to the store it was just read from.
        _showMonitorPanel = config.ShowMonitorPanel.Value;
        _showInternalFields = config.ShowInternalFields.Value;
        _showTooltips = config.ShowTooltips.Value;
        _showFullObjectPath = config.ShowFullObjectPath.Value;
        _showActionsDock = config.ShowActionsDock.Value;
        _showEventsDock = config.ShowEventsDock.Value;
        _showVariablesDock = config.ShowVariablesDock.Value;
        _showSequencerDock = config.ShowSequencerDock.Value;

        // The Docks rows refuse to turn the last dock off (see VisibleDockCount), so an all-off set can
        // only arrive from a hand-edited settings file - but arriving that way it would leave the panel
        // showing nothing at all, with the only control able to fix it being the same rows that would
        // then refuse to help. Turning Actions back on is the same recovery the dialog's own guard
        // exists to make unnecessary.
        if (VisibleDockCount == 0)
        {
            _showActionsDock = true;
            config.ShowActionsDock.Value = true;
        }
    }

    public bool ShowMainPanel
    {
        get => _showMainPanel;
        set => Set(ref _showMainPanel, value);
    }

    public bool ShowMonitorPanel
    {
        get => _showMonitorPanel;
        set => Set(ref _showMonitorPanel, value, _config?.ShowMonitorPanel);
    }

    // Whether the Actions tab lists an action's private runtime bookkeeping fields alongside its
    // authored parameters - see FsmActionFieldInfo.IsHidden. On by default, matching the behavior
    // before this was switchable.
    public bool ShowInternalFields
    {
        get => _showInternalFields;
        set => Set(ref _showInternalFields, value, _config?.ShowInternalFields);
    }

    // Whether resting the pointer on an action or field name pops that member's own PlayMaker
    // [Tooltip] text - see FsmActiveStatePanel.UpdateTooltip.
    public bool ShowTooltips
    {
        get => _showTooltips;
        set => Set(ref _showTooltips, value, _config?.ShowTooltips);
    }

    // Whether a GameObject-holding row shows its whole hierarchy path (see FsmGameObjectPath.DisplayName)
    // or just the object's own name (its last path segment). On by default, matching the behavior before
    // this was switchable.
    public bool ShowFullObjectPath
    {
        get => _showFullObjectPath;
        set => Set(ref _showFullObjectPath, value, _config?.ShowFullObjectPath);
    }

    public bool ShowActionsDock
    {
        get => _showActionsDock;
        set => Set(ref _showActionsDock, value, _config?.ShowActionsDock);
    }

    public bool ShowEventsDock
    {
        get => _showEventsDock;
        set => Set(ref _showEventsDock, value, _config?.ShowEventsDock);
    }

    public bool ShowVariablesDock
    {
        get => _showVariablesDock;
        set => Set(ref _showVariablesDock, value, _config?.ShowVariablesDock);
    }

    public bool ShowSequencerDock
    {
        get => _showSequencerDock;
        set => Set(ref _showSequencerDock, value, _config?.ShowSequencerDock);
    }

    // Whether the graph overlay is currently in click-an-object-on-screen pick mode - set by the File
    // menu's own row, cleared by the overlay once a pick lands or is cancelled. It lives here for the same
    // reason ShowMainPanel does: the row that turns it on is in the right panel and the code that acts on
    // it is the graph overlay, and this object is the only thing both already hold.
    public bool ObjectPickActive
    {
        get => _objectPickActive;
        set => Set(ref _objectPickActive, value);
    }

    // How many of the active-state panel's four sub-tabs are currently switched on. The Docks rows
    // refuse to turn the last one off (see FsmRightPanel.AddDockRow): a panel showing no sub-tab at all
    // displays nothing and gives no indication of which tab to switch back on.
    public int VisibleDockCount =>
        (_showActionsDock ? 1 : 0)
        + (_showEventsDock ? 1 : 0)
        + (_showVariablesDock ? 1 : 0)
        + (_showSequencerDock ? 1 : 0);

    // persisted is null both for the two flags that deliberately aren't stored and for a loader that
    // passed no store at all.
    private void Set(ref bool field, bool value, IFsmConfigValue<bool>? persisted = null)
    {
        if (field != value)
        {
            field = value;

            if (persisted != null)
            {
                persisted.Value = value;
            }

            Revision++;
        }
    }
}
