// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Generic;
using HutongGames.PlayMaker;
using UnityEngine;

namespace FsmMaster;

// Per-tab state for the right panel's FSM tab strip - a class (not a struct) so FsmGraphOverlay can
// mutate an open tab's pan/zoom/selection in place while it's the active tab, and so switching away
// from it and back later restores exactly where the user left off.
internal sealed class FsmTabState
{
    public string FsmKey = "";

    // Whether FsmKey is an instance key naming one copy of an FSM rather than every copy sharing a name -
    // see FsmIdentity. Everything keyed by FsmKey (edits, saves, layout) is then scoped to that copy.
    public bool IsInstancePinned => FsmIdentity.IsInstanceKey(FsmKey);

    // May go null (and IsLive false) if this tab's backing FSM disappears on a scene transition -
    // kept open as a placeholder rather than auto-closed (see FsmTabManager.RebindAfterRefresh),
    // reconnecting automatically if the player returns to a scene containing this FsmKey again.
    public PlayMakerFSM? Component;
    public bool IsLive = true;

    // Pinned tabs keep their graph drawn by FsmGraphOverlay even while a different tab is active -
    // see FsmGraphOverlay.OnGUI, which draws every pinned-but-inactive tab's graph as a non-interactive
    // "ghost" behind the active tab's own interactive one. Unrelated to IsLive/Component above (a
    // pinned tab whose FSM has gone not-live simply draws nothing, same as an unpinned one would).
    public bool IsPinned;

    // Set by this tab's own minimize button in the tab strip (FsmTabStripPanel) - suppresses just this
    // tab's graph drawing (see FsmGraphOverlay.OnGUI), replacing the old single global graph Hide/Show
    // toggle. The tab itself stays open and selectable; only its graph stops rendering.
    public bool IsMinimized;

    // Captured at open time so the tab's label survives a moment where Component is transiently null
    // (e.g. mid scene-transition, before RebindAfterRefresh runs).
    public string GameObjectNameForLabel = "";
    public string FsmNameForLabel = "";

    public Vector2 PanWorldCenter;
    public float Zoom = 1f;
    public string? SelectedStateName;

    // Every state selected on this tab, the one SelectedStateName names included - a group gathered by
    // modifier-clicking nodes or dragging a marquee over them (see FsmGraphOverlay.HandleMarqueeSelect),
    // and moved/disabled/deleted as one. SelectedStateName stays the group's *primary*: the state the side
    // panel shows and the one whose outgoing transitions get the selection outline, both of which describe
    // exactly one state. Held by reference by the overlay for the duration of a DrawGraph call, like
    // VisitedSearchMatches below, so unlike the scalar fields above it needs no write-back step.
    public readonly HashSet<string> SelectedStateNames = new();

    // Set by the graph overlay when a transition click resolves to a specific action (see
    // FsmGraphOverlay's transition hit-testing) - consumed and cleared by FsmMasterPlugin.Update once it's
    // called FsmActiveStatePanel.ScrollToAction, the same one-shot "request" shape SelectedStateName's own
    // producer/consumer split already uses.
    public int? PendingScrollActionIndex;

    // Set alongside PendingScrollActionIndex when that request came from clicking a search-matched state
    // rather than from an ordinary transition click - makes the panel blink that action as the search's
    // answer instead of only scrolling to it. Consumed and cleared together with the index above.
    public bool PendingScrollActionIsSearchMatch;

    // Name of the event whose Events-tab row was last clicked, or null if none is highlighted. Read by
    // FsmGraphOverlay (see its own _highlightedEventName) to ring every state whose action sends this
    // event, and by FsmActiveStatePanel.Refresh to draw that same event's row Toggled. Set on every tab
    // whose FSM sends the clicked event (own tab and every other live FSM in the scene alike - see
    // FsmGraphOverlay.HighlightEventAcrossScene), toggled off the same way by
    // FsmGraphOverlay.ClearEventHighlightAcrossScene - persisted here rather than only in
    // FsmActiveStatePanel/FsmGraphOverlay so it survives a tab switch and away-and-back the same way
    // SelectedStateName does.
    public string? HighlightedEventName;

    // True for a tab HighlightEventAcrossScene opened (or found already open) for a live FSM other than
    // the one the player was looking at when they clicked the event - drives FsmTabStripPanel's pulsing-
    // attention animation on that tab's own select button. Cleared the moment this tab is actually
    // focused (FsmTabManager.Focus), whichever way that happens - a manual tab-strip click included.
    // Never causes the tab itself to close; only the animation and (via ClearEventHighlightAcrossScene)
    // the event ring stop.
    public bool EventHighlightBlink;

    // States on this tab the player has already selected during the current search - permanently retired
    // from the search highlight, not merely suppressed while they stay selected. The highlight marks
    // matches the player hasn't looked at yet, so once one has been opened it should stay quiet even
    // after they move on to another state; without this the whole set relights the moment the selection
    // moves, since FsmGraphOverlay rebuilds its match list from the FSM's own actions every frame.
    // Emptied whenever HighlightedEventName changes, so a fresh search starts with every match live again.
    public readonly HashSet<string> VisitedSearchMatches = new();

    // Name of the event this tab searched for whose scan finished having matched nothing, or null. Set
    // only on the tab the search was started from, and alongside HighlightedEventName rather than
    // instead of it - an empty search stays armed and its pseudo-node stays selected exactly like a
    // successful one, this only adds the report that nothing came back. FsmGraphOverlay flashes that
    // pseudo-node's fill in SearchNoResultColor a few times, starting at NoResultBlinkStartTime, then
    // leaves it looking like any other selected pseudo-node. Cleared by anything that supersedes the
    // answer: starting another search, selecting a state, or toggling the event off.
    public string? NoResultEventName;

    // Time.unscaledTime at which NoResultEventName was set - the flash is a fixed number of pulses from
    // this point (see FsmGraphOverlay.NoResultBlinkCount), not a permanent animation, so it reads as the
    // search reporting back rather than as a persistent error state on the graph.
    public float NoResultBlinkStartTime;
}
