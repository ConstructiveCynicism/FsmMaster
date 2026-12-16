// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Generic;
using HutongGames.PlayMaker;

namespace FsmMaster;

// Everything needed to put one FsmKey's live instances back exactly as they were, captured lazily the first
// time any edit actually touches that key in this session (not proactively for every untouched FSM).
// OriginalValues reuses FsmEditSet's shape for the parts that round-trip as plain data
// (variables/action-fields/transitions), resolved back onto a live Fsm by name at restore time. The action
// lists below instead hold direct object references - FsmStateAction exposes its own owning .State/.Fsm
// back-references (HutongGames.PlayMaker.FsmStateAction), so restoring them doesn't need to re-match them
// against a particular live instance by position; each action already knows where it lives.
internal sealed class FsmPristineSnapshot
{
    public FsmEditSet OriginalValues { get; } = new();

    // stateName -> indices of actions FsmMaster disabled while neutering that state (duplicate FSM instances
    // are assumed structurally identical, so one shared index list applies to every instance's own actions).
    public Dictionary<string, List<int>> NeuteredActionIndices { get; } = new();

    // stateName -> owning Fsm -> that instance's captured original action array (duplicate FSM instances
    // each own their own FsmStateAction objects, unlike NeuteredActionIndices' shared index list, so this
    // can't be a single shared array - see FsmEditManager.RebuildStateActions). Captured lazily on that
    // instance's first reorder or AddAction/RemoveAction, in whatever order state.Actions was in at that
    // moment - which is always the true pristine order, since nothing else that touches state.Actions
    // before that first capture (Enabled toggling, DisableState, sequencer install) ever changes element
    // order, only appends/mutates in place.
    //
    // Keyed by the owning Fsm directly rather than matched back through each action's own .State.Fsm
    // back-reference: PlayMaker only sets that back-reference in FsmStateAction.Init, which runs from
    // FsmState.ActivateActions - so every action in a state the FSM has never actually entered still has
    // a null .State, which made the back-reference lookup both crash on restore and silently fail to find
    // an existing capture on a second edit (recapturing the ALREADY-EDITED array as "pristine").
    public Dictionary<string, Dictionary<Fsm, FsmStateAction[]>> OriginalActionOrders { get; } = new();

    // (state, action index, field, array index) -> owning Fsm -> the exact objects that field/element held
    // before FsmMaster first re-pointed it. Object references per instance, for the same reason
    // OriginalActionOrders keeps them: a referencing field holds the FSM's own variable object and an inline
    // one holds an action-private instance carrying that action's literal value plus PlayMaker's own None
    // flag (see FsmDataCollector.DescribeBinding), and no by-name/by-value record can reconstruct either
    // exactly. OriginalValues.ActionFieldBindings records the same slots in plain-data form alongside this,
    // which is what the "has this been dialed back to how it started" comparison reads; restoring is always
    // done from the objects captured here.
    public Dictionary<(string StateName, int ActionIndex, string FieldName, int ArrayIndex), Dictionary<Fsm, CapturedFieldBinding>> OriginalActionFieldBindings { get; } = new();

    // The synthetic exit action injected into each neutered state instance - one entry per live instance
    // touched, since every duplicate gets its own action object.
    public List<FsmStateAction> InjectedExitActions { get; } = new();

    // (originalAction, sequencerAction) for each sequencer installed - one entry per live instance touched.
    public List<(FsmStateAction Original, FsmStateAction Sequencer)> InstalledSequencers { get; } = new();

    // Length an Fsm-array-typed variable/action field had before FsmMaster ever appended to it this
    // session (see FsmEditManager.AddVariableArrayElement/AddActionFieldArrayElement), captured lazily on
    // the first append the same way every other pristine value here is. RestoreSnapshot resizes back down
    // to this length so Reset removes any element FsmMaster appended, not just the values already there
    // when the session started - value-only pristine capture (OriginalValues.VariableOverrides/
    // ActionFieldOverrides) has no notion of "this index shouldn't exist at all."
    // Global events FsmMaster added to this FsmKey that the FSM never had one for (see
    // FsmEditManager.AddGlobalEvent), mapped to whether the FSM's own event list had to be extended to
    // declare each one. Same "this shouldn't exist at all" case as the array lengths below rather than a
    // value to restore: nothing in OriginalValues could ever put back a transition that never existed, so
    // RestoreSnapshot deletes these outright. One shared list per key, on the same
    // structurally-identical-duplicates assumption as NeuteredActionIndices above.
    public Dictionary<string, bool> AddedGlobalEvents { get; } = new();

    // State-level transitions FsmMaster created on this FsmKey for an event the state had none for (see
    // FsmEditManager.AddStateTransition), as (state, event). Same "this shouldn't exist at all" case as the
    // added global events above - nothing in OriginalValues could restore a transition that never existed,
    // so RestoreSnapshot deletes these outright. One shared list per key, on the same
    // structurally-identical-duplicates assumption as NeuteredActionIndices above.
    public List<(string StateName, string EventName)> AddedStateTransitions { get; } = new();

    // Events FsmMaster declared on this FsmKey that the FSM never listed (see FsmEditManager.AddEvent),
    // with nothing wired to them beyond whatever later edits added. Same "this shouldn't exist at all"
    // case as the added global events above - a declaration that was never there can't be restored from a
    // recorded value, so RestoreSnapshot deletes these outright, after the global transitions above so an
    // event that became global too is unwired before its declaration goes.
    public List<string> AddedEvents { get; } = new();

    // Variables FsmMaster declared on this FsmKey that the FSM never had (see FsmEditManager.AddVariable),
    // by their current name - renaming an added variable rewrites the entry rather than adding a second one.
    // Same "this shouldn't exist at all" case as the added global events above: no recorded value could put
    // back a variable that was never declared, so RestoreSnapshot deletes these outright. One shared list
    // per key, on the same structurally-identical-duplicates assumption as NeuteredActionIndices above.
    public List<string> AddedVariables { get; } = new();

    // States FsmMaster created on this FsmKey that the FSM never had (see FsmEditManager.AddState). Same
    // "this shouldn't exist at all" case as the added global events above - no recorded value could put
    // back a state that was never authored, so RestoreSnapshot deletes these outright, after the added
    // transitions above so nothing is left pointing at a state that has gone. One shared list per key, on
    // the same structurally-identical-duplicates assumption as NeuteredActionIndices above.
    public List<string> AddedStates { get; } = new();

    public Dictionary<string, int> OriginalVariableArrayLengths { get; } = new();
    public Dictionary<(string StateName, int ActionIndex, string FieldName), int> OriginalActionFieldArrayLengths { get; } = new();
}

// What one variable-referencing slot held before FsmMaster first re-pointed it - see
// FsmPristineSnapshot.OriginalActionFieldBindings and FsmEditManager.RestoreActionFieldBinding.
internal sealed class CapturedFieldBinding
{
    // The exact object in the slot: the FSM's own variable if the slot referenced one, an action-private
    // instance if it held its own value, or null for an array slot that held nothing at all.
    public NamedVariable? Variable;

    // Set only for an FsmOwnerDefault field, whose variable reference lives on the inner FsmGameObject
    // (see FsmEditManager.TryResolveBindingSlot). Pointing such a parameter at a variable also makes it a
    // specified-object parameter rather than an owner one, so the choice it started with has to be captured
    // alongside the object or a reset would leave it specifying an object it never specified.
    public OwnerDefaultOption? OwnerOption;
}
