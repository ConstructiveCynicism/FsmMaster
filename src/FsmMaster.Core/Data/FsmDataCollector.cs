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
            fsms.Add(CollectIdentity(component));
        }

        CollectTemplateIdentities(fsms);

        return new FsmSnapshot { SceneName = sceneName, Fsms = fsms };
    }

    // The FSM templates currently resident, appended to whatever the loader's own scan found. Gathered
    // here rather than by each loader because a template is not a component: it is a ScriptableObject
    // asset holding an Fsm, so no walk of the object graph reaches one and every loader would otherwise
    // need the identical extra query. Listing them is worth the one call per scan - a template is the
    // authored source of an FSM that may have no copy placed anywhere in the game right now, and until
    // now none of them appeared anywhere in the mod.
    //
    // Appended last, so a template can never win the back-to-front resolve walk against a real component
    // sharing its key (see FsmGraphOverlay.ResolveFsmInfo) - and they carry their own scene bucket, so
    // they are never mistaken for something placed in a room.
    private static void CollectTemplateIdentities(List<FsmIdentityInfo> fsms)
    {
        // Non-generic overload: the generic one isn't present on every Unity version this compiles
        // against (see FsmGameObjectPath.CollectRoots).
        foreach (UnityEngine.Object candidate in UnityEngine.Resources.FindObjectsOfTypeAll(typeof(FsmTemplate)))
        {
            var template = (FsmTemplate)candidate;
            if (template.fsm == null)
            {
                continue;
            }

            fsms.Add(new FsmIdentityInfo
            {
                Template = template,
                FsmKey = FsmIdentity.GetFsmKey(template.name, template.fsm.Name),
                FsmName = template.fsm.Name,
                GameObjectName = template.name,
                SceneBucket = FsmGameObjectPath.TemplateBucket,
                IsPrefab = true,
            });
        }
    }

    // One snapshot entry. Also used for an FSM that goes live mid-scene (see
    // FsmGraphOverlay.TryAddFsm), so both paths classify an FSM the same way.
    public static FsmIdentityInfo CollectIdentity(PlayMakerFSM component)
    {
        bool isPrefab = IsPrefabFsm(component);
        return new FsmIdentityInfo
        {
            Component = component,
            FsmKey = FsmIdentity.GetFsmKey(component),
            FsmName = component.FsmName,
            GameObjectName = component.gameObject.name,
            SceneBucket = isPrefab
                ? FsmGameObjectPath.PrefabBucket
                : DescribeLiveSceneBucket(component.gameObject),
            IsPrefab = isPrefab,
        };
    }

    // Whether an FSM belongs to a prefab template held in memory rather than to a real, live object.
    // Two signals, because neither is sufficient on its own: an object placed in a loaded scene is
    // always live, and so is one that has already run Preprocess(), which only ever happens from a
    // component's own Awake()/Init() path. That second case is not rare - on these engine generations
    // hundreds of genuinely live, persistent objects (UI templates cloned at startup, for instance)
    // report no valid scene at all for the rest of the session.
    public static bool IsPrefabFsm(PlayMakerFSM component) =>
        FsmGameObjectPath.IsPrefabObject(component.gameObject) && !component.Fsm.Preprocessed;

    // The bucket a live FSM's object is listed under. Splits off the scene-less-but-preprocessed case
    // above, which addresses under the prefab bucket (an address can't depend on state that flips at
    // runtime) but is worth listing apart from the templates it would otherwise be buried among.
    private static string DescribeLiveSceneBucket(UnityEngine.GameObject gameObject) =>
        FsmGameObjectPath.IsPrefabObject(gameObject)
            ? FsmGameObjectPath.PreprocessedBucket
            : FsmGameObjectPath.SceneBucketName(gameObject.scene);

    public static FsmInfo CollectFsmInfo(PlayMakerFSM component)
    {
        Fsm fsm = component.Fsm;

        return new FsmInfo
        {
            Component = component,
            FsmKey = FsmIdentity.GetFsmKey(component),
            Fsm = fsm,
            FsmName = component.FsmName,
            GameObjectName = component.gameObject.name,
            ActiveStateName = component.ActiveStateName,
            States = CollectStates(fsm, component),
            GlobalTransitions = CollectTransitions(fsm.GlobalTransitions),
            ActionsUnavailable = !fsm.Initialized,
        };
    }

    // The same collection for a template asset. Everything a graph draws - states, transitions, names - is
    // deserialized data present on the template's own Fsm, so the walk is identical; what a template can
    // never have is an owning component, a running state, or (because its states are never initialized)
    // any action data at all. ActionsUnavailable says so, and unlike the placed-object case it never
    // resolves: nothing initializes a template, so a caller that re-collects on Fsm.Initialized simply
    // keeps getting the same answer rather than looping.
    public static FsmInfo CollectTemplateFsmInfo(FsmTemplate template)
    {
        Fsm fsm = template.fsm;

        return new FsmInfo
        {
            Template = template,
            FsmKey = FsmIdentity.GetFsmKey(template.name, fsm.Name),
            Fsm = fsm,
            FsmName = fsm.Name,
            GameObjectName = template.name,
            ActiveStateName = "",
            States = CollectStates(fsm, owner: null),
            GlobalTransitions = CollectTransitions(fsm.GlobalTransitions),
            ActionsUnavailable = true,
        };
    }

    private static List<FsmStateInfo> CollectStates(Fsm fsm, PlayMakerFSM? owner)
    {
        FsmState[] fsmStates = fsm.States;
        var states = new List<FsmStateInfo>(fsmStates.Length);
        foreach (FsmState state in fsmStates)
        {
            states.Add(CollectStateInfo(state, owner));
        }

        return states;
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
        state.NamedEvents = FsmEventSenders.CollectNamedEvents(state.Actions, state.Owner);
    }

    // The owner is passed in rather than read back off state.Fsm: that property logs an error for every
    // state whose Fsm hasn't been initialized, which is every state of a template and of any prefab whose
    // object has never been active - both of which are collected here routinely.
    private static FsmStateInfo CollectStateInfo(FsmState state, PlayMakerFSM? owner)
    {
        List<FsmActionInfo> actions = CollectStateActions(state);
        return new FsmStateInfo
        {
            State = state,
            Owner = owner,
            Name = state.Name,
            Actions = actions,
            NamedEvents = FsmEventSenders.CollectNamedEvents(actions, owner),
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
                    Binding = DescribeBinding(value, field.FieldType),
                    Event = DescribeEventField(field.FieldType),
                    GameObjectSlot = DescribeGameObjectSlot(field.FieldType),
                    Tooltip = GetTooltip(field),
                });
            }

            result.Add(new FsmActionInfo { Action = action, ActionType = actionType, Fields = fields, Tooltip = GetTooltip(actionType) });
        }

        return result;
    }

    // The author's own PlayMaker [Tooltip] text off an action type or one of its fields - both are
    // MemberInfo, and TooltipAttribute (AttributeTargets.All) applies to either - or "" if none is
    // declared. TooltipAttribute.Text is already HTML/markdown-stripped by PlayMaker itself (see its own
    // constructor), so this needs no further cleanup before being shown as plain text.
    private static string GetTooltip(MemberInfo member) =>
        (Attribute.GetCustomAttribute(member, typeof(TooltipAttribute)) as TooltipAttribute)?.Text ?? "";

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
    // declaredType is the slot's own type where the caller has it (the field's type, or an array field's
    // element type). It's what answers "could this reference a variable" for a slot that currently holds
    // nothing - an action FsmMaster constructed itself starts with null parameters, and a slot declared as
    // an FsmGameObject is worth offering the picker on whether or not PlayMaker has ever filled it in.
    public static FsmVariableBinding DescribeBinding(object? value, Type? declaredType = null)
    {
        // An FsmOwnerDefault parameter isn't a NamedVariable, but the object half of it is one and can
        // reference a GameObject variable exactly like a bare FsmGameObject parameter - that inner half is
        // the slot the edit layer re-points, so it's the one described here too (see
        // FsmEditManager.TryResolveBindingSlot).
        if (declaredType == typeof(FsmOwnerDefault))
        {
            declaredType = typeof(FsmGameObject);
            value = (value as FsmOwnerDefault)?.GameObject;
        }

        if (value is not NamedVariable variable)
        {
            return new FsmVariableBinding
            {
                IsBindable = declaredType != null && typeof(NamedVariable).IsAssignableFrom(declaredType),
            };
        }

        return new FsmVariableBinding
        {
            IsBindable = true,
            VariableName = variable.Name ?? "",
            IsNone = variable.IsNone,
        };
    }

    // Whether a field names an event, decided from its declared type rather than the value it currently
    // holds: PlayMaker leaves an unconfigured FsmEvent field null (there's no empty instance to inspect the
    // way there is for a NamedVariable parameter), and a field that can be given an event is worth offering
    // the event picker on whether or not one has been chosen yet.
    public static FsmEventBinding DescribeEventField(Type declaredType)
    {
        return new FsmEventBinding
        {
            IsEvent = declaredType == typeof(FsmEvent),
            IsEventArray = declaredType == typeof(FsmEvent[]),
        };
    }

    // The event name one field/element currently holds, or "" when it holds none. Takes a bare value (like
    // DescribeBinding) so an array element can be described without its own declared type in hand - which
    // element type it is has already been answered once for the whole field by DescribeEventField.
    public static string DescribeEventName(object? value) => value is FsmEvent fsmEvent ? fsmEvent.Name ?? "" : "";

    // Whether a field holds a GameObject reference, decided from its declared type for the same reason
    // DescribeEventField is: a plain GameObject field with nothing assigned yet is null, and a field that
    // can be given an object is worth offering the object picker on either way.
    //
    // Arrays are narrowed to FsmGameObject[] on purpose - PlayMaker action arrays are always Fsm<Type>[],
    // whose elements are NamedVariables the edit layer can write into one at a time (see
    // FsmEditManager.ApplyActionFieldArrayElementOverride). A GameObject[]/FsmOwnerDefault[] field, which
    // PlayMaker's own editor doesn't produce, keeps the read-only display it had.
    public static FsmGameObjectSlot DescribeGameObjectSlot(Type declaredType)
    {
        return new FsmGameObjectSlot
        {
            IsGameObject = FsmEditManager.IsGameObjectSlot(declaredType),
            IsGameObjectArray = declaredType == typeof(FsmGameObject[]),
            IsOwnerDefault = declaredType == typeof(FsmOwnerDefault),
        };
    }

    // The address of the object one field/element currently points at, or "" for none - the string form
    // every GameObject-holding slot is read and written through (see FsmGameObjectPath, and
    // FsmEditManager.TryFormatSlotValue, which formats the same three shapes for the edit layer). Takes a
    // bare value like DescribeBinding/DescribeEventName do, so an array element can be described without
    // its own declared type in hand.
    public static string DescribeGameObjectValue(object? value)
    {
        switch (value)
        {
            case FsmGameObject fsmGameObject:
                return FsmGameObjectPath.Describe(fsmGameObject.Value);

            // An FsmOwnerDefault carries the use-owner/specify-object choice as well as the object, so its
            // string form has to be able to say "owner": the resolved target isn't enough, since under
            // UseOwner that's the FSM's own GameObject and points at nothing the user chose.
            case FsmOwnerDefault ownerDefault:
                return ownerDefault.OwnerOption == OwnerDefaultOption.UseOwner
                    ? FsmGameObjectPath.UseOwnerValue
                    : FsmGameObjectPath.Describe(ownerDefault.GameObject?.Value);

            // Fully qualified rather than reached through a `using UnityEngine;` - that namespace declares a
            // TooltipAttribute of its own, which would collide with PlayMaker's here (see GetTooltip).
            case UnityEngine.GameObject gameObject:
                return FsmGameObjectPath.Describe(gameObject);

            default:
                return "";
        }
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
