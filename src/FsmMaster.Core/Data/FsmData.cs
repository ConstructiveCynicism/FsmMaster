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
    public string FsmName { get; set; } = "";
    public string GameObjectName { get; set; } = "";
}

// Full reflected snapshot of one FSM's states/actions/transitions, collected on demand for whichever
// FSM a graph tab actually has open.
internal sealed class FsmInfo
{
    public PlayMakerFSM Component { get; set; } = null!;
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
}

// One state's own actions and outgoing transitions.
internal sealed class FsmStateInfo
{
    public FsmState State { get; set; } = null!;
    public string Name { get; set; } = "";
    public List<FsmActionInfo> Actions { get; set; } = new();
    public List<FsmTransitionInfo> Transitions { get; set; } = new();
}

// One state action instance plus its reflected field list.
internal sealed class FsmActionInfo
{
    public FsmStateAction Action { get; set; } = null!;
    public Type ActionType { get; set; } = null!;
    public List<FsmActionFieldInfo> Fields { get; set; } = new();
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

// One reflected field on an action, with its current value and display metadata.
internal sealed class FsmActionFieldInfo
{
    public string FieldName { get; set; } = "";
    public object? FieldValue { get; set; }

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
}

// One outgoing transition's triggering event and target state.
internal sealed class FsmTransitionInfo
{
    public string EventName { get; set; } = "";
    public string ToState { get; set; } = "";
}
