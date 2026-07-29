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
//  2. Its target has to resolve to the FSM being searched from, or be a broadcast that reaches
//     everything. Otherwise every unrelated object in the room that happens to send a common event name
//     ("HIT", "LAND", "WAKE") lights up, which is most of them.
//
// Filter 2 is a best-effort static read of parameters that are only truly known at send time: a target
// GameObject can come from a variable that isn't populated yet, and the bespoke senders build their
// target internally from data this can't see. Unresolvable always resolves to "yes, it could reach you"
// - a false positive costs one extra highlighted state, a false negative hides the answer the search
// exists to find.
internal static class FsmEventSenders
{
    // Marker substrings, all matched case-insensitively against a *field* name unless noted:
    // - Event: an FsmString holding the event's name (SendEventByName.sendEvent,
    //   BroadcastEvent.broadcastEvent, SendEventToRegister.EventName). Checked against the field name so
    //   a sender's unrelated string parameters - SendEventToFsm.fsmName being the one that would collide -
    //   can't match an event that happens to share their value.
    // - Fsm: an FsmString naming which FSM on the target object should receive the event.
    // - Hierarchy: a bool/FsmBool that widens the target from one object to its subtree or its parents.
    private const string EventFieldMarker = "event";
    private const string FsmNameFieldMarker = "fsmname";
    private static readonly string[] HierarchyFieldMarkers = { "children", "recursive", "upwards" };

    // Type names that widen the target the same way the hierarchy flags above do, for the senders that
    // bake the behaviour into a dedicated action instead of exposing a flag.
    private static readonly string[] HierarchyTypeMarkers = { "Children", "Upwards", "Recursive" };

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
    // origin is the FSM the search was started from. A null origin skips filter 2 entirely, which is what
    // happens when the searched-from FSM has since been destroyed - better a broad result than none.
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

    // Mirrors the dispatch in Fsm.Event(FsmEventTarget, FsmEvent) case for case. The two template cases
    // resolve against runtime-only relationships (a host FSM, a live sub-FSM list) that a static read of
    // the action can't see, so they fall through to "could reach".
    private static bool EventTargetReaches(FsmEventTarget eventTarget, Fsm senderFsm, PlayMakerFSM origin)
    {
        bool sendingToSelf = ReferenceEquals(senderFsm.FsmComponent, origin);
        if (sendingToSelf && eventTarget.excludeSelf != null && eventTarget.excludeSelf.Value)
        {
            return false;
        }

        switch (eventTarget.target)
        {
            case FsmEventTarget.EventTarget.Self:
                return sendingToSelf;

            case FsmEventTarget.EventTarget.BroadcastAll:
                return true;

            case FsmEventTarget.EventTarget.GameObject:
                return ReachesGameObject(
                    ResolveOwnerDefault(eventTarget.gameObject, senderFsm),
                    origin,
                    includeSubtree: eventTarget.sendToChildren != null && eventTarget.sendToChildren.Value);

            case FsmEventTarget.EventTarget.GameObjectFSM:
                return ReachesGameObject(ResolveOwnerDefault(eventTarget.gameObject, senderFsm), origin, includeSubtree: false)
                    && MatchesFsmName(eventTarget.fsmName, origin);

            case FsmEventTarget.EventTarget.FSMComponent:
                return eventTarget.fsmComponent == null || ReferenceEquals(eventTarget.fsmComponent, origin);

            default:
                return true;
        }
    }

    // The bespoke senders that carry no FsmEventTarget still spell their target out as ordinary
    // parameters - an owner/GameObject to send to, sometimes an FSM name to pick one component on it,
    // sometimes a flag widening it to that object's subtree. An action with none of those (the register
    // senders, the radius senders) is treated as reaching everything, since nothing here can narrow it.
    private static bool ParametersReach(FsmActionInfo action, Fsm senderFsm, PlayMakerFSM origin)
    {
        GameObject? target = null;
        bool sawTarget = false;
        bool includeSubtree = MentionsAny(action.ActionType.Name, HierarchyTypeMarkers);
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

                case FsmBool flag when MentionsAny(field.FieldName, HierarchyFieldMarkers):
                    includeSubtree |= flag.Value;
                    break;

                case bool flag when MentionsAny(field.FieldName, HierarchyFieldMarkers):
                    includeSubtree |= flag;
                    break;
            }
        }

        if (!sawTarget)
        {
            return true;
        }

        return ReachesGameObject(target, origin, includeSubtree) && MatchesFsmName(fsmName, origin);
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

    // A null target is the "not decided yet" case - an unset parameter, or one fed from a variable that
    // hasn't been populated at the moment of the search - and reads as unconstrained rather than as a
    // miss. BroadcastEvent's own optional gameObject is the deliberate example: left empty it really does
    // go to every FSM in the scene.
    private static bool ReachesGameObject(GameObject? target, PlayMakerFSM origin, bool includeSubtree)
    {
        if (target == null)
        {
            return true;
        }

        if (ReferenceEquals(target, origin.gameObject))
        {
            return true;
        }

        // Both directions: sendToChildren-style targets walk down from the target, the Upwards senders
        // walk up from it, and which one a given action means isn't reliably readable from here.
        return includeSubtree
            && (origin.transform.IsChildOf(target.transform) || target.transform.IsChildOf(origin.transform));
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
