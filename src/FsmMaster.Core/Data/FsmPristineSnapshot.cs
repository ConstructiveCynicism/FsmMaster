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
    public Dictionary<string, int> OriginalVariableArrayLengths { get; } = new();
    public Dictionary<(string StateName, int ActionIndex, string FieldName), int> OriginalActionFieldArrayLengths { get; } = new();
}
