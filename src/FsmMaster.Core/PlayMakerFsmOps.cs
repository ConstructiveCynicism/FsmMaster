// SPDX-License-Identifier: EUPL-1.2
// Portions derived from Silksong.FsmUtil, Copyright (c) silksong-modding, licensed under the EUPL-1.2.
// Modifications Copyright (c) 2026 ConstructiveCynicism. Modified since 2026-07-20.
using System;
using HutongGames.PlayMaker;
using UnityEngine;

namespace FsmMaster;

// Trimmed-down port of the Silksong.FsmUtil extension methods this project used to pull in from
// NuGet - only the state/transition/action operations FsmMaster actually calls, with the
// PlayMakerFSM-typed overloads and generic array helpers dropped. See the SPDX header above.
// Shared across every loader (including net35 targets with no FsmUtil package of their own) so the
// edit layer never depends on a platform-specific NuGet package for basic FSM graph mutation.
internal static class PlayMakerFsmOps
{
    public static FsmState? GetState(this Fsm fsm, string stateName)
    {
        foreach (FsmState state in fsm.States)
        {
            if (state.Name == stateName)
            {
                return state;
            }
        }

        return null;
    }

    public static FsmState MustGetState(this Fsm fsm, string stateName)
    {
        FsmState? state = fsm.GetState(stateName);
        if (state == null)
        {
            throw new InvalidOperationException($"State {stateName} not found in FSM {fsm.Name}");
        }

        return state;
    }

    // ---- States ----

    // Height is layout metadata the graph never reads back (node height is content-driven), so this is
    // only ever what PlayMaker's own editor would show; the width, by contrast, is what the graph draws a
    // new node at, so it's taken from whatever this FSM's own states were authored with rather than fixed
    // here - a node the same width as its neighbours reads as part of the same graph.
    private const float NewStateHeight = 40f;
    private const float FallbackStateWidth = 100f;

    // Declares a brand-new, completely empty state on this Fsm: no actions, no transitions, nothing
    // pointing at it. Everything that makes it do something is layered on afterwards through the ordinary
    // action/transition edits.
    //
    // Actions is assigned explicitly rather than left for the lazy getter to fill: reading FsmState.Actions
    // with no array set deserializes the state's ActionData against the live Fsm, and while a fresh
    // ActionData holds nothing to deserialize, going through that path at all makes an empty state's
    // behaviour depend on PlayMaker's own load routine for no gain. Set here it never runs.
    public static FsmState AddState(this Fsm fsm, string stateName, float x, float y)
    {
        var state = new FsmState(fsm)
        {
            Name = stateName,
            Actions = new FsmStateAction[0],
            Transitions = new FsmTransition[0],
            Position = new Rect(x, y, AuthoredStateWidth(fsm), NewStateHeight),
        };

        fsm.States = AppendToArray(fsm.States, state);
        return state;
    }

    // The counterpart to AddState - only ever called for a state that call actually created, since a state
    // the FSM shipped with has no way back once its actions and transitions are gone.
    //
    // Any transition still naming this state is left holding a name that resolves to nothing, which is what
    // an unreachable destination already looks like to PlayMaker (Fsm.DoTransition treats it as "not
    // handled" and carries on). The generation with a cached destination reference has to be told, though:
    // that reference would otherwise keep the removed state reachable, and switching into a state the FSM
    // no longer lists is a far worse outcome than a dead transition.
    public static bool RemoveState(this Fsm fsm, string stateName)
    {
        FsmState? state = fsm.GetState(stateName);
        if (state == null)
        {
            return false;
        }

        fsm.States = RemoveFromArray(fsm.States, s => s.Name == stateName);
        UnlinkTransitionsTo(fsm, stateName);
        return true;
    }

    private static void UnlinkTransitionsTo(Fsm fsm, string stateName)
    {
    #if !NET35
        foreach (FsmTransition transition in fsm.GlobalTransitions)
        {
            if (transition.ToState == stateName)
            {
                transition.ToFsmState = null;
            }
        }

        foreach (FsmState state in fsm.States)
        {
            foreach (FsmTransition transition in state.Transitions)
            {
                if (transition.ToState == stateName)
                {
                    transition.ToFsmState = null;
                }
            }
        }
    #endif
    }

    private static float AuthoredStateWidth(Fsm fsm)
    {
        foreach (FsmState state in fsm.States)
        {
            float width = state.Position.width;
            if (width > 0f)
            {
                return width;
            }
        }

        return FallbackStateWidth;
    }

    public static FsmTransition? GetTransition(this FsmState state, string eventName)
    {
        foreach (FsmTransition transition in state.Transitions)
        {
            if (transition.EventName == eventName)
            {
                return transition;
            }
        }

        return null;
    }

    public static FsmTransition? GetTransition(this Fsm fsm, string stateName, string eventName) =>
        fsm.MustGetState(stateName).GetTransition(eventName);

    public static FsmTransition? GetGlobalTransition(this Fsm fsm, string globalEventName)
    {
        foreach (FsmTransition transition in fsm.GlobalTransitions)
        {
            if (transition.EventName == globalEventName)
            {
                return transition;
            }
        }

        return null;
    }

    // The interned event lookup (FsmEvent.GetFsmEvent) is used here, matching AddTransition below - state-
    // level transitions are found by interned-event equality elsewhere in the codebase, so a global
    // transition built this way is safe to match against by name.
    public static FsmEvent AddTransition(this Fsm fsm, string stateName, string eventName, string toState)
    {
        FsmState state = fsm.MustGetState(stateName);
        FsmEvent fsmEvent = FsmEvent.GetFsmEvent(eventName);
        var transition = new FsmTransition
        {
            ToState = toState,
            FsmEvent = fsmEvent,
        };
        LinkTransitionTarget(fsm, transition);
        state.Transitions = AppendToArray(state.Transitions, transition);

        return fsmEvent;
    }

    // Points a transition's cached destination-state reference at whatever state its ToState currently
    // names. On the PlayMaker generation that has one, taking a transition reads only that cached reference
    // (Fsm.DoTransition), and it's resolved once per FSM while the object initialises (Fsm.InitData), which
    // has long since run by the time any transition is created or retargeted at runtime - so a fresh
    // transition would be ignored outright (null reference, event silently swallowed) and a retargeted one
    // would keep sending the FSM to its old destination, no matter what ToState says.
    //
    // agent-context: the older PlayMaker builds (hk1221/hk1315/hk1432, all net35 here) have no such cached
    // reference at all - checked for the field/property in each platform's own PlayMaker.dll under
    // .claude/agent-context/<platform>/Managed - and resolve the destination by name as the transition is
    // taken, so there is nothing to keep in sync on those.
    private static void LinkTransitionTarget(Fsm fsm, FsmTransition transition)
    {
    #if !NET35
        transition.ToFsmState = string.IsNullOrEmpty(transition.ToState) ? null : fsm.GetState(transition.ToState);
    #endif
    }

    // Deliberately non-interned, matching the existing (pre-shim) behavior: this builds a plain
    // `new FsmEvent(...)` rather than going through the interning table, so a global transition added
    // this way won't be found by name-based `==` against PlayMakerGlobals' interned event list while the
    // FSM is playing. FsmGraphOverlay already special-cases this when matching transitions for display.
    public static FsmEvent AddGlobalTransition(this Fsm fsm, string globalEventName, string toState)
    {
        var fsmEvent = new FsmEvent(globalEventName) { IsGlobal = true };
        var transition = new FsmTransition
        {
            ToState = toState,
            FsmEvent = fsmEvent,
        };
        LinkTransitionTarget(fsm, transition);
        fsm.GlobalTransitions = AppendToArray(fsm.GlobalTransitions, transition);

        return fsmEvent;
    }

    // Installs a global transition for an event the FSM has no global transition for yet, and returns
    // whether the FSM's own event list had to be extended to declare it (see RemoveGlobalEventTransition,
    // which needs to know whether that declaration is ours to take back out again).
    //
    // Unlike AddGlobalTransition above this goes through PlayMaker's interning table, because a global
    // transition added while the game is running is only ever reachable if it holds the SAME FsmEvent
    // instance the sender resolved: Fsm.ProcessEvent matches global transitions by reference equality
    // against the event a broadcast/send resolved by name (Fsm.BroadcastEvent -> FsmEvent.GetFsmEvent),
    // and the once-per-Fsm re-resolve that would otherwise fix a non-interned event up
    // (Fsm.InitData/InitEvents) has long since run by then. GetFsmEvent's FsmEvent overload is the one
    // that registers an unseen name in that table - its string overload hands back an unregistered
    // throwaway instead. An event name that already exists is reused exactly as-is rather than being
    // promoted to global: the table is process-wide and shared with every other FSM, and globality is a
    // PlayMaker editor/authoring concept that event dispatch itself never consults.
    public static FsmEvent AddGlobalEventTransition(this Fsm fsm, string eventName, string toState, out bool declaredOnFsm)
    {
        FsmEvent fsmEvent = FsmEvent.FindEvent(eventName) ?? FsmEvent.GetFsmEvent(new FsmEvent(eventName) { IsGlobal = true });

        var transition = new FsmTransition
        {
            ToState = toState,
            FsmEvent = fsmEvent,
        };
        LinkTransitionTarget(fsm, transition);
        fsm.GlobalTransitions = AppendToArray(fsm.GlobalTransitions, transition);

        declaredOnFsm = !DeclaresEvent(fsm, eventName);
        if (declaredOnFsm)
        {
            fsm.Events = AppendToArray(fsm.Events, fsmEvent);
        }

        return fsmEvent;
    }

    // The counterpart to AddGlobalEventTransition. removeDeclaration must only be true when that call
    // reported adding the declaration itself - an event the FSM already declared before FsmMaster touched
    // it stays declared, since other transitions and actions on the same FSM may still name it.
    public static void RemoveGlobalEventTransition(this Fsm fsm, string eventName, bool removeDeclaration)
    {
        fsm.RemoveGlobalTransition(eventName);

        if (removeDeclaration)
        {
            fsm.Events = RemoveFromArray(fsm.Events, e => e != null && e.Name == eventName);
        }
    }

    // Declares an event on this FSM without wiring any transition to it - the FSM now lists the event
    // (so it can be picked for an action's event field, or dragged onto a state to become a global
    // transition later) but nothing responds to it yet. False when the FSM already declares that name,
    // in which case there's nothing to add and nothing for a later removal to take back out.
    //
    // Goes through PlayMaker's process-wide interning table for the same reason
    // AddGlobalEventTransition does: whatever eventually fires or listens for this event matches it by
    // FsmEvent reference, so a declaration holding a private instance of the same name would never line
    // up with the event a sender resolves.
    public static bool AddEventDeclaration(this Fsm fsm, string eventName)
    {
        if (DeclaresEvent(fsm, eventName))
        {
            return false;
        }

        fsm.Events = AppendToArray(fsm.Events, FsmEvent.FindEvent(eventName) ?? FsmEvent.GetFsmEvent(new FsmEvent(eventName)));
        return true;
    }

    // The counterpart to AddEventDeclaration - only ever called for a declaration that call actually
    // added, matching RemoveGlobalEventTransition's own removeDeclaration contract.
    public static void RemoveEventDeclaration(this Fsm fsm, string eventName)
    {
        fsm.Events = RemoveFromArray(fsm.Events, e => e != null && e.Name == eventName);
    }

    public static bool DeclaresEventNamed(this Fsm fsm, string eventName) => DeclaresEvent(fsm, eventName);

    private static bool DeclaresEvent(Fsm fsm, string eventName)
    {
        foreach (FsmEvent declared in fsm.Events)
        {
            if (declared != null && declared.Name == eventName)
            {
                return true;
            }
        }

        return false;
    }

    public static bool ChangeTransition(this Fsm fsm, string stateName, string eventName, string toState)
    {
        FsmTransition? transition = fsm.MustGetState(stateName).GetTransition(eventName);
        if (transition == null)
        {
            return false;
        }

        transition.ToState = toState;
        LinkTransitionTarget(fsm, transition);
        return true;
    }

    public static bool ChangeGlobalTransition(this Fsm fsm, string globalEventName, string toState)
    {
        FsmTransition? transition = fsm.GetGlobalTransition(globalEventName);
        if (transition == null)
        {
            return false;
        }

        transition.ToState = toState;
        LinkTransitionTarget(fsm, transition);
        return true;
    }

    public static void RemoveTransition(this Fsm fsm, string stateName, string eventName)
    {
        FsmState state = fsm.MustGetState(stateName);
        state.Transitions = RemoveFromArray(state.Transitions, t => t.EventName == eventName);
    }

    public static void RemoveGlobalTransition(this Fsm fsm, string globalEventName)
    {
        fsm.GlobalTransitions = RemoveFromArray(fsm.GlobalTransitions, t => t.EventName == globalEventName);
    }

    // ---- Variables ----
    // An FSM's variables live in one typed array per variable type (FsmVariables.FloatVariables and
    // friends), so declaring or deleting one means replacing the array for that one type and then telling
    // FsmVariables to forget whatever name lookup it had built - see RefreshVariableLookup.

    // Declares a brand-new variable of the given type on this Fsm and returns it. Null for any type this
    // can't build from a type choice alone: Enum needs a backing enum type, Array an element type, and
    // Object/Material/Texture a value there's nowhere to pick from yet, so none of those are offered as
    // addable (see FsmEditManager.AddableVariableTypes). A GameObject one starts holding no object, which
    // the panel's own object picker is then how a target gets chosen.
    public static NamedVariable? AddVariable(this Fsm fsm, VariableType type, string name)
    {
        FsmVariables variables = fsm.Variables;
        NamedVariable? created;

        switch (type)
        {
            case VariableType.Float:
            {
                var variable = new FsmFloat();
                variables.FloatVariables = AppendToArray(variables.FloatVariables, variable);
                created = variable;
                break;
            }
            case VariableType.Int:
            {
                var variable = new FsmInt();
                variables.IntVariables = AppendToArray(variables.IntVariables, variable);
                created = variable;
                break;
            }
            case VariableType.Bool:
            {
                var variable = new FsmBool();
                variables.BoolVariables = AppendToArray(variables.BoolVariables, variable);
                created = variable;
                break;
            }
            case VariableType.String:
            {
                var variable = new FsmString();
                variables.StringVariables = AppendToArray(variables.StringVariables, variable);
                created = variable;
                break;
            }
            case VariableType.Vector2:
            {
                var variable = new FsmVector2();
                variables.Vector2Variables = AppendToArray(variables.Vector2Variables, variable);
                created = variable;
                break;
            }
            case VariableType.Vector3:
            {
                var variable = new FsmVector3();
                variables.Vector3Variables = AppendToArray(variables.Vector3Variables, variable);
                created = variable;
                break;
            }
            case VariableType.Rect:
            {
                var variable = new FsmRect();
                variables.RectVariables = AppendToArray(variables.RectVariables, variable);
                created = variable;
                break;
            }
            case VariableType.Quaternion:
            {
                var variable = new FsmQuaternion();
                variables.QuaternionVariables = AppendToArray(variables.QuaternionVariables, variable);
                created = variable;
                break;
            }
            case VariableType.Color:
            {
                var variable = new FsmColor();
                variables.ColorVariables = AppendToArray(variables.ColorVariables, variable);
                created = variable;
                break;
            }
            case VariableType.GameObject:
            {
                var variable = new FsmGameObject();
                variables.GameObjectVariables = AppendToArray(variables.GameObjectVariables, variable);
                created = variable;
                break;
            }
            default:
                return null;
        }

        // Named after construction rather than through the string constructor: that constructor also flips
        // UseVariable on, which is a statement about an action *parameter* reading some variable, not about
        // a variable the FSM itself declares.
        created.SetVariableName(fsm, name);
        return created;
    }

    // Deletes a variable declared on this Fsm, by name. False when nothing of that name is declared or it's
    // of a type AddVariable can't create, so a caller can never delete a variable FsmMaster couldn't have
    // added in the first place.
    public static bool RemoveVariable(this Fsm fsm, string name)
    {
        FsmVariables variables = fsm.Variables;
        NamedVariable? existing = variables.FindVariable(name);
        if (existing == null)
        {
            return false;
        }

        switch (existing.VariableType)
        {
            case VariableType.Float:
                variables.FloatVariables = RemoveFromArray(variables.FloatVariables, v => v != null && v.Name == name);
                break;
            case VariableType.Int:
                variables.IntVariables = RemoveFromArray(variables.IntVariables, v => v != null && v.Name == name);
                break;
            case VariableType.Bool:
                variables.BoolVariables = RemoveFromArray(variables.BoolVariables, v => v != null && v.Name == name);
                break;
            case VariableType.String:
                variables.StringVariables = RemoveFromArray(variables.StringVariables, v => v != null && v.Name == name);
                break;
            case VariableType.Vector2:
                variables.Vector2Variables = RemoveFromArray(variables.Vector2Variables, v => v != null && v.Name == name);
                break;
            case VariableType.Vector3:
                variables.Vector3Variables = RemoveFromArray(variables.Vector3Variables, v => v != null && v.Name == name);
                break;
            case VariableType.Rect:
                variables.RectVariables = RemoveFromArray(variables.RectVariables, v => v != null && v.Name == name);
                break;
            case VariableType.Quaternion:
                variables.QuaternionVariables = RemoveFromArray(variables.QuaternionVariables, v => v != null && v.Name == name);
                break;
            case VariableType.Color:
                variables.ColorVariables = RemoveFromArray(variables.ColorVariables, v => v != null && v.Name == name);
                break;
            case VariableType.GameObject:
                variables.GameObjectVariables = RemoveFromArray(variables.GameObjectVariables, v => v != null && v.Name == name);
                break;
            default:
                return false;
        }

        RefreshVariableLookup(variables);
        return true;
    }

    // Renames a declared variable in place, keeping the FSM's own name lookup in step with it. Every action
    // field reading the variable holds this exact object (see FsmDataCollector.DescribeBinding), so nothing
    // else has to be re-pointed - a field pointed at it keeps reading it under its new name.
    //
    // PlayMaker's newer builds refuse the Name setter outright (it only logs a warning telling you to use
    // SetName instead), while the older builds every Hollow Knight target ships have no SetName at all and
    // a Name setter that simply assigns - hence the split rather than one call that works everywhere.
    public static void SetVariableName(this NamedVariable variable, Fsm fsm, string name)
    {
    #if NET35 || NET472
        variable.Name = name;
    #else
        variable.SetName(name);
    #endif

        RefreshVariableLookup(fsm.Variables);
    }

    // Newer PlayMaker builds resolve a variable by name through a cached name -> variable dictionary built
    // once on first use, so a variable added, deleted or renamed behind its back stays invisible (or stays
    // findable under a name nothing declares) until that cache is dropped. The older builds the Hollow
    // Knight targets ship scan the typed arrays on every lookup instead, with no cache to drop and no
    // Reinitialize to call.
    private static void RefreshVariableLookup(FsmVariables variables)
    {
    #if !NET35 && !NET472
        variables.Reinitialize();
    #endif
    }

    public static void AddAction(this FsmState state, FsmStateAction action)
    {
        state.Actions = AppendToArray(state.Actions, action);
        action.Init(state);
    }

    public static bool RemoveAction(this FsmState state, int index)
    {
        FsmStateAction[] actions = state.Actions;
        if (index < 0 || index >= actions.Length)
        {
            return false;
        }

        var newActions = new FsmStateAction[actions.Length - 1];
        Array.Copy(actions, 0, newActions, 0, index);
        Array.Copy(actions, index + 1, newActions, index, actions.Length - index - 1);
        state.Actions = newActions;
        return true;
    }

    // Splices newAction into state.Actions at index, shifting every action currently at or after that
    // position one slot later - the arbitrary-index counterpart to AddAction (always appends) and
    // InsertActionAfter (always relative to an existing action), for callers that need to land a new
    // action at a caller-computed position instead.
    public static void InsertActionAt(this FsmState state, int index, FsmStateAction newAction)
    {
        FsmStateAction[] actions = state.Actions;
        index = index < 0 ? 0 : index > actions.Length ? actions.Length : index;
        var newActions = new FsmStateAction[actions.Length + 1];
        Array.Copy(actions, 0, newActions, 0, index);
        newActions[index] = newAction;
        Array.Copy(actions, index, newActions, index + 1, actions.Length - index);
        state.Actions = newActions;
        newAction.Init(state);
    }

    public static void InsertActionAfter(this FsmStateAction action, FsmStateAction newAction)
    {
        FsmState state = action.State;
        int index = Array.IndexOf(state.Actions, action);
        FsmStateAction[] actions = state.Actions;
        var newActions = new FsmStateAction[actions.Length + 1];
        Array.Copy(actions, 0, newActions, 0, index + 1);
        newActions[index + 1] = newAction;
        Array.Copy(actions, index + 1, newActions, index + 2, actions.Length - index - 1);
        state.Actions = newActions;
        newAction.Init(state);
    }

    private static T[] AppendToArray<T>(T[] array, T value)
    {
        var newArray = new T[array.Length + 1];
        Array.Copy(array, newArray, array.Length);
        newArray[array.Length] = value;
        return newArray;
    }

    private static T[] RemoveFromArray<T>(T[] array, Predicate<T> shouldRemove)
    {
        int removedCount = 0;
        foreach (T item in array)
        {
            if (shouldRemove(item))
            {
                removedCount++;
            }
        }

        if (removedCount == 0)
        {
            return array;
        }

        var newArray = new T[array.Length - removedCount];
        int writeIndex = 0;
        foreach (T item in array)
        {
            if (!shouldRemove(item))
            {
                newArray[writeIndex++] = item;
            }
        }

        return newArray;
    }
}
