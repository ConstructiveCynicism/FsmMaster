// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using System.Reflection;
using HutongGames.PlayMaker;

namespace FsmMaster;

// Cheap, per-scene collection of every live FSM's identity, without any per-state/action detail.
internal sealed class FsmSnapshot
{
    public string SceneName { get; set; } = "";
    public List<FsmIdentityInfo> Fsms { get; set; } = new();
}

// Cheap identity-only entry for one live PlayMakerFSM - RefreshSnapshot builds one of these per FSM
// unconditionally on every scene load, so it deliberately carries no reflected state/action/field data
// (see FsmInfo for that). The full, reflection-heavy walk (FsmDataCollector.CollectFsmInfo) only ever
// runs on demand, for whichever one FSM a graph tab is actually open/focused on - see
// FsmGraphOverlay.ResolveFsmInfo - instead of eagerly for every FSM the scene scan discovers whether
// it's ever viewed or not.
internal sealed class FsmIdentityInfo
{
    public PlayMakerFSM Component { get; set; } = null!;

    // Set instead of Component when this entry describes an FSM template asset rather than a component on
    // an object - see FsmDataCollector.CollectTemplateIdentity. Exactly one of the two is ever set.
    public FsmTemplate? Template { get; set; }

    // The key this FSM is grouped and addressed by (see FsmIdentity.GetFsmKey), computed once at
    // collection rather than re-derived per call site: a template has no component to derive one from,
    // and deriving it runs a regex over the object name every time.
    public string FsmKey { get; set; } = "";

    public string FsmName { get; set; } = "";
    public string GameObjectName { get; set; } = "";

    // Which group this FSM is listed under in the Open dropdown - the owning object's scene, or one of
    // the pseudo-scene buckets FsmGameObjectPath declares. Decided here rather than by the UI, which
    // can't reach the PlayMaker state the prefab/preprocessed distinction is made from.
    public string SceneBucket { get; set; } = "";

    // Whether this FSM lives on a prefab template rather than on an object placed in a loaded scene:
    // inspectable, but not on screen and not something edits are applied to (see
    // FsmIdentity.CollectLiveInstances).
    public bool IsPrefab { get; set; }

    // The hierarchy address that pins this entry to one copy of its FsmKey (see FsmIdentity's instance
    // keys), "" for a template or a destroyed component. Derived on first read rather than at collection:
    // a scan produces one of these per live FSM and nearly all of them are never pinned.
    private string? _instancePath;

    public string InstancePath
    {
        get => _instancePath ??= Template != null ? "" : FsmIdentity.GetInstancePath(Component);
        set => _instancePath = value;
    }
}

// Full reflected snapshot of one FSM's states/actions/transitions, collected on demand for whichever
// FSM a graph tab actually has open.
internal sealed class FsmInfo
{
    public PlayMakerFSM Component { get; set; } = null!;

    // Null for everything placed in a scene; set only when this describes an FSM template asset, which has
    // no owning component at all (see FsmIdentityInfo.Template). Every editing path keys off Component and
    // so declines a template the same way it declines a destroyed one - a template is read-only by
    // construction, since there is no live Fsm for an edit to be written through.
    public FsmTemplate? Template { get; set; }

    // Same key FsmIdentityInfo carries, and the one every caller should use: a template has no component
    // to derive one from. See FsmIdentity.GetFsmKey.
    public string FsmKey { get; set; } = "";

    public Fsm Fsm { get; set; } = null!;
    public string FsmName { get; set; } = "";
    public string GameObjectName { get; set; } = "";
    public string ActiveStateName { get; set; } = "";
    public List<FsmStateInfo> States { get; set; } = new();
    public List<FsmTransitionInfo> GlobalTransitions { get; set; } = new();

    // True when this was collected from an Fsm that hadn't run InitData() yet (its owning GameObject has
    // never been active), in which case every state's Actions list is empty - see
    // FsmDataCollector.CollectStateInfo for why the actions can't be read at that point. States,
    // transitions and names are all deserialized data and are complete either way. Whoever caches an
    // FsmInfo has to re-collect once Fsm.Initialized turns true (see FsmGraphOverlay.ResolveFsmInfo) -
    // InitData() loads the real action array then, and this one would stay empty forever otherwise.
    public bool ActionsUnavailable { get; set; }

    // The FsmEditManager.ActionDataGeneration this collection's per-state action data was last reconciled
    // against - the cheap "has any edit touched any state's actions since then" gate in front of the
    // per-state check below. -1 for a collection that hasn't been stamped with one yet, which no generation
    // ever equals. See FsmGraphOverlay.SyncActionData.
    public int ActionDataGeneration { get; set; } = -1;
}

// One state's own actions and outgoing transitions.
internal sealed class FsmStateInfo
{
    public FsmState State { get; set; } = null!;

    // The component this state's FSM belongs to, or null for a template asset (which has none) - carried
    // here rather than read back off State.Fsm, whose getter logs an error for every state that hasn't
    // been initialized. See FsmDataCollector.CollectStateInfo.
    public PlayMakerFSM? Owner { get; set; }

    public string Name { get; set; } = "";
    public List<FsmActionInfo> Actions { get; set; } = new();
    public List<FsmTransitionInfo> Transitions { get; set; } = new();

    // Every event this state's own actions name, whether or not a transition here responds to one - see
    // FsmEventSenders.CollectNamedEvents. Derived from Actions, so it's rebuilt by the same collection (and
    // the same re-read, see ActionDataRevision below) rather than tracked separately. The graph draws a row
    // for each of these that no transition on this state already covers, which is what makes a newly added
    // SendEvent visible on the node instead of only in the Actions tab.
    public List<string> NamedEvents { get; set; } = new();

    // The FsmEditManager.GetActionDataRevision value Actions was last read at. An edit that changes which
    // actions this state holds - or which event one of them names - bumps that revision, and whoever is
    // holding this collection re-reads Actions (FsmDataCollector.RefreshStateActions) once the two differ.
    public int ActionDataRevision { get; set; }
}

// One state action instance plus its reflected field list.
internal sealed class FsmActionInfo
{
    public FsmStateAction Action { get; set; } = null!;
    public Type ActionType { get; set; } = null!;
    public List<FsmActionFieldInfo> Fields { get; set; } = new();

    // The action type's own [Tooltip] text (PlayMaker's own attribute, shown in its editor as the
    // description under the action's name), or "" if it declares none - see FsmDataCollector.GetTooltip.
    public string Tooltip { get; set; } = "";
}

// Whether one action field (or one element of an array-typed one) reads and writes through one of the
// FSM's own named variables, and which. PlayMaker resolves a parameter that was configured to reference a
// variable to the FSM's own NamedVariable instance while deserializing the action, so a referencing field
// literally *is* that variable and its Name is the reference; an unreferenced parameter keeps an
// action-private instance whose Name is empty. See FsmDataCollector.DescribeBinding.
internal sealed class FsmVariableBinding
{
    // False for a field that isn't a NamedVariable at all (FsmEvent, FsmOwnerDefault, a plain int, ...) -
    // nothing to reference, and nothing to offer a reference control for.
    public bool IsBindable { get; set; }

    // The referenced variable's name, or "" when the field holds its own inline value instead.
    public string VariableName { get; set; } = "";

    // PlayMaker's "None": an optional parameter explicitly left unset (its use-variable flag is on but it
    // names no variable), which actions read as "this parameter wasn't supplied" rather than as a value.
    public bool IsNone { get; set; }
}

// Whether one action field holds an event the action fires (or an array of them), which is a different
// kind of value from everything else on an action: an event is named, not typed, and the name is matched
// against the FSM's own event/transition list rather than parsed into a value. Answered from the field's
// declared type rather than its current value, since an unconfigured event field is simply null and can't
// report anything about itself - see FsmDataCollector.DescribeEventField.
internal sealed class FsmEventBinding
{
    // The field itself is one event.
    public bool IsEvent { get; set; }

    // The field is an array whose every element is one event (the RandomEvent/SendRandomEvent family).
    public bool IsEventArray { get; set; }
}

// Whether one action field holds a reference to a GameObject (or an array of them), which - like an event,
// and unlike every other value on an action - can't be typed as a value: the object itself only exists
// while the room it lives in is loaded, so it's read and written as an address in the loaded hierarchy
// instead (see FsmGameObjectPath). Answered from the field's declared type rather than its current value,
// since a field holding no object yet is simply null and can't report anything about itself - see
// FsmDataCollector.DescribeGameObjectSlot.
internal sealed class FsmGameObjectSlot
{
    // The field itself holds one object reference: an FsmGameObject parameter, a plain GameObject field, or
    // an FsmOwnerDefault (see IsOwnerDefault).
    public bool IsGameObject { get; set; }

    // The field is an FsmGameObject[] whose every element holds one object reference.
    public bool IsGameObjectArray { get; set; }

    // The field is an FsmOwnerDefault, which additionally carries the choice between targeting the FSM's own
    // GameObject and a specified one - so its picker offers a "Use Owner" row that a plain object field's
    // doesn't (see FsmGameObjectPath.UseOwnerValue).
    public bool IsOwnerDefault { get; set; }
}

// One reflected field on an action, with its current value and display metadata.
internal sealed class FsmActionFieldInfo
{
    public string FieldName { get; set; } = "";
    public object? FieldValue { get; set; }

    // Whether this field names an event the action fires - see FsmEventBinding. Always non-null; both
    // flags are false for a field that isn't event-typed at all.
    public FsmEventBinding Event { get; set; } = new();

    // Whether this field holds a reference to a GameObject - see FsmGameObjectSlot. Always non-null; every
    // flag is false for a field that holds no object.
    public FsmGameObjectSlot GameObjectSlot { get; set; } = new();

    // Whether this field currently reads/writes one of the FSM's named variables (and which one) as
    // opposed to holding its own inline value - see FsmVariableBinding. Always non-null; IsBindable is
    // false for a field that can't reference a variable at all.
    public FsmVariableBinding Binding { get; set; } = new();

    // The reflection handle CollectActions already had in hand when it read FieldValue - carried here
    // so a caller (FsmActiveStatePanel) can re-read a raw (non-NamedVariable) field's current value
    // after an edit without re-deriving GetType().GetField(name) itself.
    public FieldInfo Field { get; set; } = null!;

    // True for a field PlayMaker itself never serializes/shows in its editor (private runtime
    // bookkeeping like Wait's startTime/timer) - set from !FieldInfo.IsPublic in FsmDataCollector.
    // Purely a display hint for FsmActiveStatePanel; read/write/tracking treat these identically to
    // any other field.
    public bool IsHidden { get; set; }

    // The field's own [Tooltip] text (PlayMaker's own attribute, shown beside the parameter in its
    // editor), or "" if it declares none - see FsmDataCollector.GetTooltip.
    public string Tooltip { get; set; } = "";
}

// One outgoing transition's triggering event and target state.
internal sealed class FsmTransitionInfo
{
    public string EventName { get; set; } = "";
    public string ToState { get; set; } = "";
}
