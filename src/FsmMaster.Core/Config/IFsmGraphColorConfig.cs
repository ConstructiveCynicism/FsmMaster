// SPDX-License-Identifier: EUPL-1.2
using UnityEngine;

namespace FsmMaster;

// Every named color FsmGraphOverlay draws the graph with, so the whole palette can be retuned by the
// loader's own settings UI without a recompile. See the Silksong loader's FsmGraphColorConfig for the
// concrete defaults each entry binds.
public interface IFsmGraphColorConfig
{
    IFsmConfigValue<Color>[] StateColors { get; }

    IFsmConfigValue<Color>[] TransitionColors { get; }

    IFsmConfigValue<Color> GlobalTransitionColor { get; }

    IFsmConfigValue<Color> VignetteColor { get; }

    IFsmConfigValue<Color> GlobalPseudoNodeColor { get; }

    IFsmConfigValue<Color> GlobalPseudoNodeOutlineColor { get; }

    IFsmConfigValue<Color> GlobalPseudoNodeTextColor { get; }

    IFsmConfigValue<Color> NodeOutlineColor { get; }

    IFsmConfigValue<Color> TransitionRowBackgroundColor { get; }

    IFsmConfigValue<Color> ActiveStateColor { get; }

    IFsmConfigValue<Color> ActiveTitleBackgroundColor { get; }

    IFsmConfigValue<Color> ActiveTitleTextColor { get; }

    IFsmConfigValue<Color> SelectedStateColor { get; }

    // Pulsed over the title band and transition rows of every state a search matched - currently the
    // Events-tab / global pseudo-node "who sends this event" search, see FsmGraphOverlay's
    // _highlightedEventName/_searchMatchStateNames. The node's whole body rather than a ring around it,
    // so a match is still findable at the zoom a large FSM gets read at. Dark enough by default to keep
    // the state's own title/event text legible on top of it at every point in the pulse - it replaces
    // the node's own fill for as long as the search is up, not just for a frame.
    IFsmConfigValue<Color> SearchBackgroundColor { get; }

    // Flashed over the fill of the searched event's own pseudo-node when a search finishes having
    // matched nothing - see FsmGraphOverlay's _noResultEventName. A few slow pulses only, then the node
    // settles back to looking like any other selected pseudo-node; the SelectedStateColor ring around it
    // is untouched, since an empty search still owns the selection.
    IFsmConfigValue<Color> SearchNoResultColor { get; }

    IFsmConfigValue<Color> DisabledOutlineColor { get; }

    IFsmConfigValue<Color> DisabledTitleTextColor { get; }

    IFsmConfigValue<Color> DisabledEventTextColor { get; }

    IFsmConfigValue<Color> DisabledTransitionLineColor { get; }

    IFsmConfigValue<Color> DragTransitionColor { get; }
}
