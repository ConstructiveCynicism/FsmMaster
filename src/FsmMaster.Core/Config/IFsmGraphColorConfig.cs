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

    // Outer node ring drawn on every state a search matched - currently the Events-tab / global
    // pseudo-node "who sends this event" search, see FsmGraphOverlay's _highlightedEventName/
    // _searchMatchStateNames. Deliberately its own entry rather than reusing SelectedStateColor: the
    // ring is what leads the user to a state, and it clears the moment they select that state, so the
    // two must read as visually distinct.
    IFsmConfigValue<Color> SearchColor { get; }

    IFsmConfigValue<Color> DisabledOutlineColor { get; }

    IFsmConfigValue<Color> DisabledTitleTextColor { get; }

    IFsmConfigValue<Color> DisabledEventTextColor { get; }

    IFsmConfigValue<Color> DisabledTransitionLineColor { get; }

    IFsmConfigValue<Color> DragTransitionColor { get; }
}
