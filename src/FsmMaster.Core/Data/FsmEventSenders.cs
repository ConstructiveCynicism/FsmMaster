// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using System.Reflection;
using HutongGames.PlayMaker;
using UnityEngine;

namespace FsmMaster;

// "Which action could fire this event at the FSM I'm searching from?" - the lookup behind the Events-tab
// row click and the graph's global pseudo-node click (see FsmGraphOverlay.HighlightEventAcrossScene).
//
// Two filters, both necessary:
//
//  1. The action has to be a sender that can leave its own FSM. Almost every PlayMaker action carries an
//     event field of some kind - Wait's finishEvent, BoolTest's isTrue/isFalse, every Listen/Check
//     action's result event - and all of those fire into the FSM that owns the action, which is the FSM
//     the user is already looking at. Matching those listed the FSM's own internal wiring instead of the
//     cross-FSM senders that explain where an event actually comes from.
//  2. Its target has to be a broadcast that reaches every FSM, or resolve specifically to the FSM being
//     searched from. Otherwise every unrelated object in the room that happens to send a common event
//     name ("HIT", "LAND", "WAKE") lights up, which is most of them.
//
// Filter 2 is a static read of parameters that are only truly known at send time, so it is deliberately
// conservative: anything it cannot resolve to one of those two cases - a target fed from a variable
// that isn't populated yet, PlayMaker's host-FSM/sub-FSM targets (runtime-only relationships), the
// bespoke senders that build their target internally from data this can't see - counts as *not* a
// match. The alternative, treating unresolvable as "could reach you", is what made this search list
// most of the room: an FSM's own self-targeting wiring and every unrelated sender in the scene both
// came back as hits, which buries the one answer the search exists to find.
internal static class FsmEventSenders
{
    // Marker substrings, all matched case-insensitively against a *field* name unless noted:
    // - Event: an FsmString holding the event's name (SendEventByName.sendEvent,
    //   BroadcastEvent.broadcastEvent, SendEventToRegister.EventName). Checked against the field name so
    //   a sender's unrelated string parameters - SendEventToFsm.fsmName being the one that would collide -
    //   can't match an event that happens to share their value.
    // - Fsm: an FsmString naming which FSM on the target object should receive the event.
    // - Descendants/Ancestors: a bool/FsmBool widening the target from one object to its subtree or to
    //   its parent chain. Kept as two separate lists because the two directions are not interchangeable:
    //   PlayMaker's own sendToChildren only ever walks *down* from the target object (see
    //   Fsm.BroadcastEventToGameObject), so treating a downward send as if it could also reach the
    //   target's ancestors would match half the scene through any deep-enough hierarchy.
    private const string EventFieldMarker = "event";
    private const string FsmNameFieldMarker = "fsmname";
    private static readonly string[] DescendantFieldMarkers = { "children", "recursive" };
    private static readonly string[] AncestorFieldMarkers = { "upwards", "parent" };

    // Type names that widen the target the same way the hierarchy flags above do, for the senders that
    // bake the behaviour into a dedicated action instead of exposing a flag.
    private static readonly string[] DescendantTypeMarkers = { "Children", "Recursive" };
    private static readonly string[] AncestorTypeMarkers = { "Upwards", "Parent" };

    // Type-name marker for the bespoke senders whose whole job is reaching every FSM (BroadcastEvent and
    // friends). These are the one case where an *unresolved* target still counts as a match: an empty
    // gameObject parameter on a broadcast action means "everything in the scene", not "nothing".
    private const string BroadcastTypeMarker = "Broadcast";

    // Two independent sender signals, because no single one covers the real action set:
    //
    //  - A field of type FsmEventTarget. That type is PlayMaker's own "where does this event go" struct
    //    (Self / GameObject / GameObjectFSM / FSMComponent / BroadcastAll / HostFSM / SubFSMs), so any
    //    action exposing one is capable of leaving its own FSM by construction. Covers SendEvent,
    //    SendEventByName and its variants, and the game's own listener actions that forward a result
    //    event to a target.
    //  - Failing that, a type name mentioning SendEvent or Broadcast. The game ships a large family of
    //    bespoke senders (SendEventToFsm, SendEventToGameObject*, SendEventToRegister*, BroadcastEvent,
    //    ...) that build their target internally from a GameObject/FSM-name pair instead of exposing an
    //    FsmEventTarget, and there is no structural field pattern common to them - the naming is the
    //    only thing they share.
    private static readonly Dictionary<Type, bool> SenderByActionType = new();

    // Index of the first action in state that can send eventName to origin's FSM, or null if none can.
    // senderFsm is the FSM owning state (needed to resolve "use owner" targets against the right object);
    // origin is the FSM the search was started from. A null origin means there is nothing to aim at -
    // the searched-from FSM was destroyed mid-search - and skips filter 2 entirely, since narrowing
    // against a target that no longer exists would return nothing at all rather than a broad result.
    // First match wins, consistent with FsmEditManager.FindExitEvent's own first-match precedent.
    public static int? FindSendingActionIndex(FsmStateInfo state, Fsm senderFsm, PlayMakerFSM? origin, string eventName)
    {
        for (int actionIndex = 0; actionIndex < state.Actions.Count; actionIndex++)
        {
            FsmActionInfo action = state.Actions[actionIndex];
            if (!IsCrossFsmSender(action.ActionType) || !NamesEvent(action, eventName))
            {
                continue;
            }

            if (origin == null || CanReach(action, senderFsm, origin))
            {
                return actionIndex;
            }
        }

        return null;
    }

    // Index of the first action in state that names eventName at all, sender or not - the lookup behind
    // "clicked a transition, show me the action that fires it", where the answer is almost always an
    // ordinary self-targeting action (a Wait's finishEvent, a test's isTrue) and none of the filtering
    // above applies. Kept here beside its narrow sibling so the two stay visibly different things.
    public static int? FindActionIndexNamingEvent(FsmStateInfo state, string eventName)
    {
        for (int actionIndex = 0; actionIndex < state.Actions.Count; actionIndex++)
        {
            if (NamesEvent(state.Actions[actionIndex], eventName))
            {
                return actionIndex;
            }
        }

        return null;
    }

    // Every distinct event named by any of a state's actions, in the order they're first named - the
    // reverse of NamesEvent below, which answers the same question for one event at a time, and
    // deliberately built on the same three field shapes so the two can never disagree about what counts
    // as naming an event. This backs the graph's per-state event rows, so an action whose target
    // provably isn't owner itself (see TargetsSpecificOtherFsm) is skipped entirely: a send aimed at a
    // different FSM, or scattered scene-wide via a broadcast, was never going to have a transition set
    // up for it on this state either way, so listing it as "nothing on this state catches it" would flag
    // perfectly normal cross-FSM/broadcast communication as if it were dead wiring. Self-directed and
    // genuinely ambiguous (unresolved/variable-fed) targets are still included - only a send provably
    // aimed elsewhere is excluded, consistent with FsmEventSenders' existing conservative-unless-proven
    // stance (see the file banner).
    // The owner is nullable because a template asset has none. That only reaches the filter below through
    // actions, and a template's states are never initialized, so its action list is always empty and the
    // filter is never asked about a null owner.
    public static List<string> CollectNamedEvents(List<FsmActionInfo> actions, PlayMakerFSM? owner)
    {
        var named = new List<string>();
        foreach (FsmActionInfo action in actions)
        {
            if (TargetsSpecificOtherFsm(action, owner))
            {
                continue;
            }

            foreach (FsmActionFieldInfo field in action.Fields)
            {
                if (field.IsHidden)
                {
                    continue;
                }

                if (field.FieldValue is FsmEvent fsmEvent)
                {
                    AddNamedEvent(named, fsmEvent.Name);
                }
                else if (field.FieldValue is FsmEvent[] fsmEvents)
                {
                    foreach (FsmEvent? candidate in fsmEvents)
                    {
                        AddNamedEvent(named, candidate?.Name);
                    }
                }
                else if (field.FieldValue is FsmString fsmString && Mentions(field.FieldName, EventFieldMarker))
                {
                    AddNamedEvent(named, fsmString.Value);
                }
            }
        }

        return named;
    }

    private static void AddNamedEvent(List<string> named, string? eventName)
    {
        if (!string.IsNullOrEmpty(eventName) && !named.Contains(eventName!))
        {
            named.Add(eventName!);
        }
    }

    private static bool IsCrossFsmSender(Type actionType)
    {
        if (SenderByActionType.TryGetValue(actionType, out bool cached))
        {
            return cached;
        }

        bool isSender = FindPublicFieldOfType(actionType, typeof(FsmEventTarget)) != null;
        if (!isSender)
        {
            string typeName = actionType.Name;
            isSender = typeName.IndexOf("SendEvent", StringComparison.OrdinalIgnoreCase) >= 0
                || typeName.IndexOf("Broadcast", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        SenderByActionType[actionType] = isSender;
        return isSender;
    }

    // ---- Filter 1: does this action name the event at all ----

    // Compared by name rather than reference throughout: FsmEvent.GetFsmEvent only interns while
    // PlayMakerGlobals.IsPlaying, and PlayMakerFsmOps.AddGlobalTransition builds its events with
    // `new FsmEvent(...)` instead of going through that interning path.
    private static bool NamesEvent(FsmActionInfo action, string eventName)
    {
        foreach (FsmActionFieldInfo field in action.Fields)
        {
            // Private bookkeeping fields are never authored parameters, so an event name only ever
            // reaches another FSM through a public one.
            if (field.IsHidden)
            {
                continue;
            }

            if (field.FieldValue is FsmEvent fsmEvent)
            {
                if (fsmEvent.Name == eventName)
                {
                    return true;
                }
            }
            else if (field.FieldValue is FsmEvent[] fsmEvents)
            {
                foreach (FsmEvent? candidate in fsmEvents)
                {
                    if (candidate != null && candidate.Name == eventName)
                    {
                        return true;
                    }
                }
            }
            else if (field.FieldValue is FsmString fsmString
                && Mentions(field.FieldName, EventFieldMarker)
                && !string.IsNullOrEmpty(fsmString.Value)
                && fsmString.Value == eventName)
            {
                return true;
            }
        }

        return false;
    }

    // ---- Filter used by CollectNamedEvents: does this action provably send somewhere other than owner ----

    // Mirrors CanReach/EventTargetReaches/ParametersReach's shape but asks the opposite question against
    // a fixed target (the state's own owner) instead of an arbitrary search origin: not "could this reach
    // owner" but "is this provably aimed at something other than owner". Unresolved/ambiguous targets -
    // the same variable-fed or nameless cases CanReach treats as "not a match" - answer false here too,
    // so an event only drops out of CollectNamedEvents when its target is unambiguously somewhere else.
    private static bool TargetsSpecificOtherFsm(FsmActionInfo action, PlayMakerFSM? owner)
    {
        // No owner to compare against - a template asset - so nothing is provably aimed elsewhere, which
        // is the same answer every other unresolvable case here gives.
        if (owner == null || !IsCrossFsmSender(action.ActionType))
        {
            return false;
        }

        Fsm ownerFsm = owner.Fsm;
        foreach (FsmActionFieldInfo field in action.Fields)
        {
            if (!field.IsHidden && field.FieldValue is FsmEventTarget eventTarget)
            {
                return EventTargetIsSpecificOther(eventTarget, ownerFsm, owner);
            }
        }

        return ParametersTargetSpecificOther(action, ownerFsm, owner);
    }

    private static bool EventTargetIsSpecificOther(FsmEventTarget eventTarget, Fsm ownerFsm, PlayMakerFSM owner)
    {
        switch (eventTarget.target)
        {
            case FsmEventTarget.EventTarget.GameObject:
            {
                GameObject? resolved = ResolveOwnerDefault(eventTarget.gameObject, ownerFsm);
                return resolved != null && !ReferenceEquals(resolved, owner.gameObject);
            }

            case FsmEventTarget.EventTarget.GameObjectFSM:
            {
                GameObject? resolved = ResolveOwnerDefault(eventTarget.gameObject, ownerFsm);
                if (resolved == null)
                {
                    return false;
                }

                if (!ReferenceEquals(resolved, owner.gameObject))
                {
                    return true;
                }

                return !MatchesFsmName(eventTarget.fsmName, owner);
            }

            case FsmEventTarget.EventTarget.FSMComponent:
                return eventTarget.fsmComponent != null && !ReferenceEquals(eventTarget.fsmComponent, owner);

            // A scene-wide broadcast was never aimed at owner specifically - it has no transition set up
            // for it here any more than a targeted send to a different FSM does, so it's excluded the
            // same way. Self is explicitly self. HostFSM and SubFSMs resolve against runtime-only
            // relationships this can't read from the authored action, so neither can be shown to be
            // provably "somewhere else".
            case FsmEventTarget.EventTarget.BroadcastAll:
                return true;

            default:
                return false;
        }
    }

    private static bool ParametersTargetSpecificOther(FsmActionInfo action, Fsm ownerFsm, PlayMakerFSM owner)
    {
        GameObject? target = null;
        bool sawTarget = false;
        FsmString? fsmName = null;

        foreach (FsmActionFieldInfo field in action.Fields)
        {
            if (field.IsHidden)
            {
                continue;
            }

            switch (field.FieldValue)
            {
                case FsmOwnerDefault ownerDefault:
                    target = ResolveOwnerDefault(ownerDefault, ownerFsm);
                    sawTarget = true;
                    break;

                case FsmGameObject gameObject:
                    target = gameObject.Value;
                    sawTarget = true;
                    break;

                case PlayMakerFSM fsmComponent:
                    // A direct component reference is exact - no hierarchy or name matching applies.
                    return fsmComponent != null && !ReferenceEquals(fsmComponent, owner);

                case FsmString fsmString when Mentions(field.FieldName, FsmNameFieldMarker):
                    fsmName = fsmString;
                    break;
            }
        }

        if (!sawTarget || target == null)
        {
            // No resolvable target either means an unset/variable-fed parameter (ambiguous, not
            // excluded - the same conservative call as CanReach's mirror-image case below) or a bespoke
            // broadcast action, where an empty target means the whole scene rather than nothing. A
            // broadcast is no more aimed at owner specifically than a targeted send elsewhere, so it's
            // excluded the same way BroadcastAll is above.
            return Mentions(action.ActionType.Name, BroadcastTypeMarker);
        }

        if (!ReferenceEquals(target, owner.gameObject))
        {
            return true;
        }

        return !MatchesFsmName(fsmName, owner);
    }

    // ---- Filter 2: could what it sends land on origin ----

    private static bool CanReach(FsmActionInfo action, Fsm senderFsm, PlayMakerFSM origin)
    {
        foreach (FsmActionFieldInfo field in action.Fields)
        {
            if (!field.IsHidden && field.FieldValue is FsmEventTarget eventTarget)
            {
                return EventTargetReaches(eventTarget, senderFsm, origin);
            }
        }

        return ParametersReach(action, senderFsm, origin);
    }

    // Mirrors the dispatch in Fsm.Event(FsmEventTarget, FsmEvent) case for case.
    //
    // Three of the seven targets can never satisfy "broadcast, or specifically this FSM":
    //  - Self is the sending FSM feeding its own state machine. Even when the search happens to be
    //    running from that same FSM, that is internal wiring, which is exactly what filter 1 exists to
    //    strip out - listing it means the search answers "this FSM sends itself this event" instead of
    //    "here is who sends it to you".
    //  - HostFSM and SubFSMs resolve against runtime-only relationships (Fsm.Host, Fsm.SubFsmList) that
    //    aren't readable from the authored action, so neither can be shown to target the searcher.
    private static bool EventTargetReaches(FsmEventTarget eventTarget, Fsm senderFsm, PlayMakerFSM origin)
    {
        bool sendingToSelf = ReferenceEquals(senderFsm.FsmComponent, origin);
        if (sendingToSelf && eventTarget.excludeSelf != null && eventTarget.excludeSelf.Value)
        {
            return false;
        }

        switch (eventTarget.target)
        {
            case FsmEventTarget.EventTarget.BroadcastAll:
                return true;

            case FsmEventTarget.EventTarget.GameObject:
                return ReachesGameObject(
                    ResolveOwnerDefault(eventTarget.gameObject, senderFsm),
                    origin,
                    includeDescendants: eventTarget.sendToChildren != null && eventTarget.sendToChildren.Value,
                    includeAncestors: false);

            case FsmEventTarget.EventTarget.GameObjectFSM:
                return ReachesGameObject(
                        ResolveOwnerDefault(eventTarget.gameObject, senderFsm),
                        origin,
                        includeDescendants: false,
                        includeAncestors: false)
                    && MatchesFsmName(eventTarget.fsmName, origin);

            case FsmEventTarget.EventTarget.FSMComponent:
                return eventTarget.fsmComponent != null && ReferenceEquals(eventTarget.fsmComponent, origin);

            default:
                return false;
        }
    }

    // The bespoke senders that carry no FsmEventTarget still spell their target out as ordinary
    // parameters - an owner/GameObject to send to, sometimes an FSM name to pick one component on it,
    // sometimes a flag widening it to that object's subtree or its parents.
    //
    // An action whose target can't be pinned down from those - none present at all (the register
    // senders), or present but empty at the moment of the search - only counts if the action is a
    // broadcast by nature, where "no target" genuinely means the whole scene. Anything else is left out:
    // it is neither a broadcast nor demonstrably aimed at the searching FSM, which is the whole
    // criterion here.
    private static bool ParametersReach(FsmActionInfo action, Fsm senderFsm, PlayMakerFSM origin)
    {
        string actionTypeName = action.ActionType.Name;

        GameObject? target = null;
        bool sawTarget = false;
        bool includeDescendants = MentionsAny(actionTypeName, DescendantTypeMarkers);
        bool includeAncestors = MentionsAny(actionTypeName, AncestorTypeMarkers);
        FsmString? fsmName = null;

        foreach (FsmActionFieldInfo field in action.Fields)
        {
            if (field.IsHidden)
            {
                continue;
            }

            switch (field.FieldValue)
            {
                case FsmOwnerDefault ownerDefault:
                    target = ResolveOwnerDefault(ownerDefault, senderFsm);
                    sawTarget = true;
                    break;

                case FsmGameObject gameObject:
                    target = gameObject.Value;
                    sawTarget = true;
                    break;

                case PlayMakerFSM fsmComponent:
                    // A direct component reference is exact - no hierarchy or name matching applies.
                    return ReferenceEquals(fsmComponent, origin);

                case FsmString fsmString when Mentions(field.FieldName, FsmNameFieldMarker):
                    fsmName = fsmString;
                    break;

                case FsmBool flag when MentionsAny(field.FieldName, DescendantFieldMarkers):
                    includeDescendants |= flag.Value;
                    break;

                case FsmBool flag when MentionsAny(field.FieldName, AncestorFieldMarkers):
                    includeAncestors |= flag.Value;
                    break;

                case bool flag when MentionsAny(field.FieldName, DescendantFieldMarkers):
                    includeDescendants |= flag;
                    break;

                case bool flag when MentionsAny(field.FieldName, AncestorFieldMarkers):
                    includeAncestors |= flag;
                    break;
            }
        }

        if (!sawTarget || target == null)
        {
            return Mentions(actionTypeName, BroadcastTypeMarker);
        }

        return ReachesGameObject(target, origin, includeDescendants, includeAncestors)
            && MatchesFsmName(fsmName, origin);
    }

    private static GameObject? ResolveOwnerDefault(FsmOwnerDefault? ownerDefault, Fsm senderFsm)
    {
        if (ownerDefault == null)
        {
            return senderFsm.GameObject;
        }

        return ownerDefault.OwnerOption == OwnerDefaultOption.UseOwner
            ? senderFsm.GameObject
            : ownerDefault.GameObject?.Value;
    }

    // A null target is either an unset parameter or one fed from a variable that hasn't been populated
    // at the moment of the search. Neither is a match: PlayMaker drops a targeted send with an empty
    // GameObject outright (Fsm.BroadcastEventToGameObject and Fsm.SendEventToFsmOnGameObject both return
    // immediately on a null object), so nothing is delivered to anyone. The one case where an empty
    // target does mean "everyone" - a broadcast action - never reaches here; ParametersReach answers it
    // before calling this.
    private static bool ReachesGameObject(GameObject? target, PlayMakerFSM origin, bool includeDescendants, bool includeAncestors)
    {
        if (target == null)
        {
            return false;
        }

        if (ReferenceEquals(target, origin.gameObject))
        {
            return true;
        }

        // Descendants: a sendToChildren-style target walks down, so it reaches origin when origin sits
        // under it. Ancestors: an Upwards-style sender walks up from the target, reaching origin when
        // the target sits under origin instead.
        return (includeDescendants && origin.transform.IsChildOf(target.transform))
            || (includeAncestors && target.transform.IsChildOf(origin.transform));
    }

    // An empty FSM name means "whichever FSM is first on that object" (see Fsm.SendEventToFsmOnGameObject),
    // which this can't resolve without knowing the component order, so it counts as a match.
    private static bool MatchesFsmName(FsmString? fsmName, PlayMakerFSM origin)
    {
        return fsmName == null || string.IsNullOrEmpty(fsmName.Value) || fsmName.Value == origin.FsmName;
    }

    // ---- shared helpers ----

    private static FieldInfo? FindPublicFieldOfType(Type actionType, Type fieldType)
    {
        foreach (FieldInfo field in actionType.GetFields(BindingFlags.Instance | BindingFlags.Public))
        {
            if (fieldType.IsAssignableFrom(field.FieldType))
            {
                return field;
            }
        }

        return null;
    }

    private static bool Mentions(string name, string marker) =>
        name.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0;

    private static bool MentionsAny(string name, string[] markers)
    {
        foreach (string marker in markers)
        {
            if (Mentions(name, marker))
            {
                return true;
            }
        }

        return false;
    }
}
