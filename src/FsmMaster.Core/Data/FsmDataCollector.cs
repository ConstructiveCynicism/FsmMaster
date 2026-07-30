// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HutongGames.PlayMaker;

namespace FsmMaster;

// Walks the live PlayMakerFSM/Fsm object graph and returns plain structured data.
// Shared by both the console logger and the graph overlay, so it must not know or
// care how its output is displayed.
internal static class FsmDataCollector
{
    // Deliberately cheap - no reflection, no state/action walk - since this runs unconditionally on
    // every scene load regardless of whether the overlay is ever opened. The expensive per-FSM walk
    // (CollectFsmInfo) only ever runs on demand for whichever one FSM is actually being viewed - see
    // FsmGraphOverlay.ResolveFsmInfo.
    public static FsmSnapshot CollectSnapshot(string sceneName, PlayMakerFSM[] components)
    {
        var fsms = new List<FsmIdentityInfo>(components.Length);
        foreach (PlayMakerFSM component in components)
        {
            fsms.Add(new FsmIdentityInfo
            {
                Component = component,
                FsmName = component.FsmName,
                GameObjectName = component.gameObject.name,
            });
        }

        return new FsmSnapshot { SceneName = sceneName, Fsms = fsms };
    }

    public static FsmInfo CollectFsmInfo(PlayMakerFSM component)
    {
        Fsm fsm = component.Fsm;

        var states = new List<FsmStateInfo>(fsm.States.Length);
        foreach (FsmState state in fsm.States)
        {
            states.Add(CollectStateInfo(state));
        }

        return new FsmInfo
        {
            Component = component,
            Fsm = fsm,
            FsmName = component.FsmName,
            GameObjectName = component.gameObject.name,
            ActiveStateName = component.ActiveStateName,
            States = states,
            GlobalTransitions = CollectTransitions(fsm.GlobalTransitions),
            ActionsUnavailable = !fsm.Initialized,
        };
    }

    // Re-reads one already-collected state's live action array back into its FsmStateInfo. A collected
    // FsmInfo is cached for a whole scene visit (see FsmGraphOverlay.ResolveFsmInfo) because a state's
    // action list never changes on its own - but FsmEditManager's add/remove/reorder edits do change it,
    // so anything displaying that cached list has to refresh it after one of those rather than keep
    // drawing the action set the FSM had when the scene loaded. Only the actions are re-collected: a
    // structural action edit never adds, removes, or renames a state or a transition.
    public static void RefreshStateActions(FsmStateInfo state)
    {
        state.Actions = CollectStateActions(state.State);
    }

    private static FsmStateInfo CollectStateInfo(FsmState state)
    {
        return new FsmStateInfo
        {
            State = state,
            Name = state.Name,
            Actions = CollectStateActions(state),
            Transitions = CollectTransitions(state.Transitions),
        };
    }

    // FsmState.Actions is lazy: the first read deserializes the state's action data (ActionData.LoadActions)
    // against state.Fsm, which is [NonSerialized] and stays null until Fsm.InitData() runs - i.e. until the
    // owning GameObject has been active at least once. Reading it before then doesn't throw, it logs
    // "get_actions: Fsm not initialized: <state>" and then deserializes every action with a null Fsm, so each
    // FsmVar/FsmEvent-typed field on every action logs its own "Error Loading Action ... NullReferenceException"
    // - hundreds of error lines from one look at one inactive object, and a discarded action array to show for
    // it (InitData() re-runs LoadActions and replaces whatever this produced). Nothing here needs the actions
    // badly enough to pay that, so an uninitialized state simply reports none until it activates; FsmInfo
    // records that with ActionsUnavailable so a cached collection can be redone once it has.
    private static List<FsmActionInfo> CollectStateActions(FsmState state)
    {
        return state.IsInitialized ? CollectActions(state.Actions) : new List<FsmActionInfo>();
    }

    // Per-action-type reflection field list, memoized across every action instance/state/FSM this is
    // ever asked to collect - CollectSnapshot runs unconditionally on every scene load (i.e. every room
    // transition), and the same handful of PlayMaker action types (Wait, SendEvent, ...) recur across
    // dozens of enemies each carrying many actions, so re-running GetFields (which allocates a fresh
    // array every call) and the two filters below per *instance* rather than per *type* was pure,
    // repeated waste for data that never changes between calls for a given type.
    private static readonly Dictionary<Type, FieldInfo[]> RelevantFieldsByActionType = new();

    private static FieldInfo[] GetRelevantFields(Type actionType)
    {
        if (RelevantFieldsByActionType.TryGetValue(actionType, out FieldInfo[]? cached))
        {
            return cached;
        }

        // Public fields first, private ones after, each group keeping its own declared order. The
        // state panel draws a divider at that one boundary instead of tagging each private field
        // individually, which only works if reflection's interleaved order is normalised here -
        // GetFields returns metadata (declaration) order, which makes no accessibility guarantee.
        var relevant = new List<FieldInfo>();
        var nonPublic = new List<FieldInfo>();

        // NonPublic alongside Public surfaces an action's private runtime bookkeeping fields
        // (e.g. Wait's startTime/timer, which PlayMaker itself never serializes or shows in its
        // own editor) so they can be inspected/tracked/edited the same as any configured
        // parameter - see FsmActionFieldInfo.IsHidden.
        foreach (FieldInfo field in actionType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (field.DeclaringType == typeof(FsmStateAction))
            {
                continue;
            }

            // Skips auto-property backing fields (<Name>k__BackingField) that NonPublic would
            // otherwise surface under their ugly compiler-generated name - PlayMaker actions are
            // plain fields almost universally, but this guards against the rare action written
            // with a private auto-property instead.
            if (field.IsDefined(typeof(CompilerGeneratedAttribute), false))
            {
                continue;
            }

            if (field.IsPublic)
            {
                relevant.Add(field);
            }
            else
            {
                nonPublic.Add(field);
            }
        }

        relevant.AddRange(nonPublic);

        FieldInfo[] result = relevant.ToArray();
        RelevantFieldsByActionType[actionType] = result;
        return result;
    }

    private static List<FsmActionInfo> CollectActions(FsmStateAction[] actions)
    {
        var result = new List<FsmActionInfo>(actions.Length);

        foreach (FsmStateAction action in actions)
        {
            Type actionType = action.GetType();
            FieldInfo[] relevantFields = GetRelevantFields(actionType);
            var fields = new List<FsmActionFieldInfo>(relevantFields.Length);

            foreach (FieldInfo field in relevantFields)
            {
                object? value = field.GetValue(action);
                fields.Add(new FsmActionFieldInfo
                {
                    FieldName = field.Name,
                    FieldValue = value,
                    Field = field,
                    IsHidden = !field.IsPublic,
                    Binding = DescribeBinding(value),
                });
            }

            result.Add(new FsmActionInfo { Action = action, ActionType = actionType, Fields = fields });
        }

        return result;
    }

    // Reports whether one action-field value (or one element of an array-typed field, which is why this
    // takes a bare value rather than an FsmActionFieldInfo) currently reads and writes through one of the
    // FSM's own named variables.
    //
    // A field configured in PlayMaker's own editor to reference a variable doesn't store the variable's
    // name and look it up per read: while deserializing the action, PlayMaker swaps in the FSM's actual
    // NamedVariable instance for any parameter whose saved data carries a variable name (ActionData's
    // per-type parameter loaders hand back fsm.Variables' own object in that case, and the field's plain
    // literal instance otherwise). So the field's own Name is the reference, reading its value reads the
    // variable, and re-pointing it at a different variable means replacing the object the field holds -
    // see FsmEditManager.ApplyActionFieldBinding.
    //
    // Deliberately doesn't read NamedVariable.VariableType: it throws on the base class, and nothing here
    // needs it - the "can this reference a variable" question is answered by the field's own declared type
    // over in FsmEditManager, which is also what decides which variables are assignable to it.
    public static FsmVariableBinding DescribeBinding(object? value)
    {
        if (value is not NamedVariable variable)
        {
            return new FsmVariableBinding();
        }

        return new FsmVariableBinding
        {
            IsBindable = true,
            VariableName = variable.Name ?? "",
            IsNone = variable.IsNone,
        };
    }

    private static List<FsmTransitionInfo> CollectTransitions(FsmTransition[] transitions)
    {
        var result = new List<FsmTransitionInfo>(transitions.Length);

        foreach (FsmTransition transition in transitions)
        {
            result.Add(new FsmTransitionInfo { EventName = transition.EventName, ToState = transition.ToState });
        }

        return result;
    }
}
