// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;

namespace FsmMaster;

// Plain, flat DTOs for UnityEngine.JsonUtility, the only JSON serializer available given this mod's
// dependencies (no Newtonsoft/System.Text.Json package reference).
// JsonUtility cannot serialize Dictionary<> or polymorphic fields, so every value - regardless of the
// underlying PlayMaker variable/field CLR type - is round-tripped as an invariant-culture string and parsed
// back against the recorded type tag on load, instead of modelling one field per possible PlayMaker type.

// The JSON root - one of these is stored per scene (see FsmSaveDataStore), rather than one file covering
// every scene, so a scene's edits can be loaded/cleared without touching data for any other scene.
[Serializable]
internal sealed class SceneEdits
{
    public string SceneName = "";
    public List<FsmEditSet> FsmEdits = new();
}

// One instance of this is applied to every live PlayMakerFSM instance sharing FsmKey (see FsmIdentity), and
// also doubles as the in-memory shape of a pristine snapshot (see FsmPristineSnapshot) - "the values to
// restore" has the exact same shape as "the values to apply".
[Serializable]
internal sealed class FsmEditSet
{
    public string FsmKey = "";

    // The scene this set is pinned to, or "" for "applies wherever this FsmKey turns up" - saves are no
    // longer foldered by scene (see FsmSaveDataStore), so a preset for a recurring enemy follows it from
    // room to room by default. A set that names a scene is the opt-out: auto-load skips it everywhere
    // else, which is what a preset written against one specific encounter needs. Only ever consulted by
    // auto-load - explicitly picking a save from the Import dialog applies it regardless, since that is
    // the user asking for exactly this set right now.
    public string SceneName = "";
    public List<VariableAddition> VariableAdditions = new();
    public List<VariableOverride> VariableOverrides = new();
    public List<ActionFieldOverride> ActionFieldOverrides = new();
    public List<ActionFieldBinding> ActionFieldBindings = new();
    public List<ActionEnabledOverride> ActionEnabledOverrides = new();
    public List<ActionReorder> ActionReorders = new();
    public List<ActionStructureOp> ActionStructureOps = new();
    public List<string> DisabledStates = new();
    public List<StateAddition> StateAdditions = new();
    public List<StatePositionOverride> StatePositions = new();
    public List<StateColorOverride> StateColors = new();
    public List<TransitionRetarget> TransitionRetargets = new();
    public List<StateTransitionAddition> StateTransitionAdditions = new();
    public List<EventAddition> EventAdditions = new();
    public List<GlobalEventAddition> GlobalEventAdditions = new();
    public List<SequencerOverride> SequencerOverrides = new();

    // True once every override list has been emptied out again (EnableState/EnableTransition/
    // RemoveSequencer undoing the only edit that was ever made for this FsmKey) - FsmEditManager prunes
    // its _activeEdits entry once this goes true, rather than leaving a stale empty set that would keep
    // reporting this FsmKey as "edited" (GetEditedFsmKeys) forever.
    public bool IsEmpty =>
        VariableAdditions.Count == 0
        && VariableOverrides.Count == 0
        && ActionFieldOverrides.Count == 0
        && ActionFieldBindings.Count == 0
        && ActionEnabledOverrides.Count == 0
        && ActionReorders.Count == 0
        && ActionStructureOps.Count == 0
        && DisabledStates.Count == 0
        && StateAdditions.Count == 0
        && StatePositions.Count == 0
        && StateColors.Count == 0
        && TransitionRetargets.Count == 0
        && StateTransitionAdditions.Count == 0
        && EventAdditions.Count == 0
        && GlobalEventAdditions.Count == 0
        && SequencerOverrides.Count == 0;
}

// The visual-only half of what FsmMaster records, kept apart from FsmEditSet above: where an existing
// state's node sits on the graph and which of PlayMaker's eight colors it is drawn in. Neither changes
// anything about how the FSM behaves (FsmState.Position and FsmState.ColorIndex are editor metadata the
// runtime never acts on), which is why they are not edits and are not reset, saved, exported or pinned
// alongside them: arranging a big FSM's graph is how it gets read, and that work should survive resetting
// the edits it was done to explain.
//
// One of these per FsmKey, and deliberately no SceneName - a layout describes an FSM's shape, which is the
// same in every room the FSM turns up in, so unlike an edit set there is nothing here worth pinning to one
// scene (see FsmEditSet.SceneName for the opposite case).
//
// A state FsmMaster itself created is the exception that stays in the edit set: its StateAddition, its
// actions and its coordinates all describe something that only exists because of an edit, so a layout entry
// for it would name a state a layout-only load could never find. See FsmEditManager.ApplyStatePositionOverride,
// which is the single place that split is decided.
[Serializable]
internal sealed class FsmLayoutSet
{
    public string FsmKey = "";
    public List<StatePositionOverride> StatePositions = new();
    public List<StateColorOverride> StateColors = new();

    // Same role IsEmpty plays on FsmEditSet: a layout dialled all the way back is dropped rather than left
    // behind as an empty record, so nothing keeps reporting the key as laid out (and auto-save deletes its
    // file instead of writing an empty one).
    public bool IsEmpty => StatePositions.Count == 0 && StateColors.Count == 0;

    public FsmLayoutSet Copy()
    {
        var copy = new FsmLayoutSet { FsmKey = FsmKey };
        foreach (StatePositionOverride p in StatePositions)
        {
            copy.StatePositions.Add(new StatePositionOverride { StateName = p.StateName, X = p.X, Y = p.Y });
        }

        foreach (StateColorOverride c in StateColors)
        {
            copy.StateColors.Add(new StateColorOverride { StateName = c.StateName, ColorIndex = c.ColorIndex });
        }

        return copy;
    }
}

// A brand-new variable FsmMaster declared on an FSM that never had one, so actions can be re-pointed at it
// (see ActionFieldBinding) or its value driven by hand. Kept separate from VariableOverride for the same
// reason GlobalEventAddition is kept separate from TransitionRetarget: an override edits a value that was
// already there and can be undone by writing the old one back, while this has no original at all, so
// reverting it means deleting the variable outright (see FsmPristineSnapshot.AddedVariables).
//
// A rename rewrites Name in place rather than being recorded as its own edit - an added variable's name is
// only ever FsmMaster's own choice, so there's no original name for a reset to restore. Every other edit
// that addresses the variable by name is rewritten alongside it (see FsmEditManager.RenameVariable).
[Serializable]
internal sealed class VariableAddition
{
    public string VariableType = "";
    public string Name = "";
}

// A live-edited value for a single FSM variable (or one array element of it).
[Serializable]
internal sealed class VariableOverride
{
    public string VariableType = "";
    public string Name = "";

    // -1 = the whole variable's value (the original, non-array shape of this override); >= 0 = this
    // one element of an Array-typed variable, leaving every other element untouched.
    public int ArrayIndex = -1;
    public string StringValue = "";
}

// A live-edited value for a single field on a specific state's action (or one array element of it).
[Serializable]
internal sealed class ActionFieldOverride
{
    public string StateName = "";
    public int ActionIndex;
    public string ExpectedActionTypeName = "";
    public string FieldName = "";

    // -1 = the whole field's value; >= 0 = this one element of a Fsm<Type>[]-typed field (PlayMaker
    // action fields expose arrays this way - see FsmEditManager's array-element handling - never as a
    // raw primitive array or an Array-typed FsmVariable, which is a distinct, variable-only shape).
    public int ArrayIndex = -1;
    public string StringValue = "";
}

// Which of the FSM's own named variables a single action field (or one element of an array-typed one)
// reads and writes through - the "reference a variable instead of holding a value" choice PlayMaker's own
// editor exposes per parameter, as opposed to ActionFieldOverride's "what value does this field hold".
// Kept separate because the two aren't the same kind of change: a referencing field IS the FSM's variable
// object (see FsmDataCollector.DescribeBinding), so re-pointing one replaces the object the field holds
// rather than writing a value into it, which no string-valued ActionFieldOverride could express.
[Serializable]
internal sealed class ActionFieldBinding
{
    public string StateName = "";
    public int ActionIndex;
    public string ExpectedActionTypeName = "";
    public string FieldName = "";

    // -1 = the field itself; >= 0 = this one element of a Fsm<Type>[]-typed field, same convention as
    // ActionFieldOverride.ArrayIndex. An action with one element per tested variable (BoolTestMulti and
    // friends) references a different variable from each element, so elements need addressing separately.
    public int ArrayIndex = -1;

    // The variable to reference; "" = reference nothing and hold LiteralValue inline instead.
    public string VariableName = "";

    // The inline value the field holds while VariableName is "" - carried so dropping a reference leaves
    // the field holding the value it was last showing rather than its type's default. Ignored whenever
    // VariableName names a variable, since the variable owns the value then.
    public string LiteralValue = "";
}

// A live-edited Enabled flag for a single state's action - separate from ActionFieldOverride because
// FsmStateAction.Enabled is a base-class property with a private backing field, invisible to the
// reflection ActionFieldOverride relies on (GetField only walks a derived action type's own declared
// fields), not because it needs array-element or per-type-tag handling of its own.
[Serializable]
internal sealed class ActionEnabledOverride
{
    public string StateName = "";
    public int ActionIndex;
    public string ExpectedActionTypeName = "";
    public bool Enabled;
}

// A state's action order once at least one action has been moved from its original position - absolute
// rather than a delta, same reasoning as VariableOverride storing a final value instead of a diff.
// OriginalIndices[i] is the index of the action that now sits at position i, indexed into the SAME
// post-ActionStructureOp-replay list ActionStructureOp itself operates on (see
// FsmEditManager.RebuildStateActions) - not the raw pristine array, so a reorder composes correctly with
// any AddAction/RemoveAction already applied to the same state. Applied by folding this permutation into
// that same replay rather than ever reassigning FsmState.Actions directly and unconditionally, which used
// to fight PlayMaker's own activeActionIndex bookkeeping while a state was active (see
// FsmEditManager.MoveAction's own comment for the full history). One entry per StateName - a state with
// no ActionReorder entry is still in its original order.
[Serializable]
internal sealed class ActionReorder
{
    public string StateName = "";
    public List<int> OriginalIndices = new();
}

// One structural edit to a state's action list - either inserting a brand-new user-added action or
// removing an existing one (original or previously inserted). Recorded as an ordered, append-only
// history (FsmEditSet.ActionStructureOps) rather than a permutation table like ActionReorder above - see
// FsmEditManager.RebuildStateActions for how a state's live array is rebuilt by replaying this list from
// the pristine action order and then applying any ActionReorder on top, both within the same safe,
// deferred rebuild.
[Serializable]
internal sealed class ActionStructureOp
{
    public string StateName = "";
    public bool IsInsert;

    // Position in the CURRENT action array - i.e. after every earlier op in this state's own
    // ActionStructureOps entries has already been replayed - that this op targets.
    public int Index;

    // IsInsert: full CLR type name (Type.FullName) to instantiate via reflection.
    public string ActionTypeName = "";

    // !IsInsert: guards against removing the wrong action if the list has drifted since this op was
    // recorded, same convention as ActionFieldOverride/ActionEnabledOverride's ExpectedActionTypeName.
    public string ExpectedActionTypeName = "";
}

// A brand-new state FsmMaster created on an FSM that never had one - the graph's right-click-on-empty-
// canvas gesture. Kept separate from every other edit kind for the same reason GlobalEventAddition is kept
// separate from TransitionRetarget: there's no original to put back, so reverting means deleting the state
// outright (see FsmPristineSnapshot.AddedStates).
//
// The state arrives empty - no actions, no transitions, nothing pointing at it. Everything that makes it do
// something is an ordinary edit recorded on top: actions through ActionStructureOp, incoming/outgoing
// transitions through StateTransitionAddition (or a TransitionRetarget onto it), a hand-placed node through
// StatePositionOverride. That's why the coordinates are carried here as well as there: they're where the
// state is *created*, so a set replayed against a fresh instance puts the node where it was drawn even with
// no move ever recorded for it.
[Serializable]
internal sealed class StateAddition
{
    public string StateName = "";
    public float X;
    public float Y;
}

// Where one state's node sits on the graph canvas, once it has been dragged somewhere other than the
// position the FSM was authored with. Absolute rather than a delta, same reasoning as VariableOverride
// storing a final value instead of a diff, and one entry per StateName - a state with no entry here is
// still wherever the FSM put it.
//
// The stored coordinates are PlayMaker's own editor-canvas space (FsmState.Position), which is what the
// graph already lays out from, so a saved layout survives being reapplied against a fresh instance of the
// same FSM without needing any of the overlay's pan/zoom state recorded alongside it. Only the corner is
// kept: node height is content-driven (see FsmGraphOverlay.ComputeNodeWorldHeight) and the width is left as
// authored, so neither is a user-editable quantity there would be anything to restore.
//
// FsmState.Position is layout metadata PlayMaker's runtime never reads, so this changes nothing about how
// the FSM behaves - which is why it is recorded in an FsmLayoutSet rather than an FsmEditSet, and saved,
// loaded and reset separately from the edits (see FsmLayoutStore). It still goes through the ordinary
// edit/undo machinery rather than being kept as overlay-side view state, so a mis-drag is one Undo away.
// The one case that stays in the edit set is a state FsmMaster itself created - see FsmLayoutSet.
[Serializable]
internal sealed class StatePositionOverride
{
    public string StateName = "";
    public float X;
    public float Y;
}

// Which of PlayMaker's eight state colors one state's node is drawn in, once it has been recoloured by
// hand. One entry per StateName - a state with no entry here is still whatever color the FSM was authored
// with - and absolute rather than a delta, same reasoning as StatePositionOverride above.
//
// The second thing that changes nothing about how the FSM behaves: FsmState.ColorIndex is a hint to
// PlayMaker's own editor, which the runtime only ever reads to tint its debug GUI. Recorded in an
// FsmLayoutSet next to the node positions for that reason - grouping a big FSM's states by color is part of
// making sense of it, and that work outlives whatever edits were being explained by it.
[Serializable]
internal sealed class StateColorOverride
{
    public string StateName = "";

    // 0-7, matching the palette PlayMaker itself indexes with this (index 0 being its "no color set"
    // default). Clamped on apply rather than trusted, since this arrives from a hand-editable save file.
    public int ColorIndex;
}

// Covers both retargeting where a transition leads (its to-state) and relocating which state it leads
// from - a transition can be moved from one origin state to another (or to/from being a global transition,
// via "" = global) and stays relocated until undone. Disabling an event is expressed as a TransitionRetarget
// with NewToState == DisabledMarker rather than as its own edit kind - a disable, a pure retarget, and a
// full relocation all reduce to the same "this (state, event) transition now originates at NewStateName and
// leads to NewToState, and originally originated at StateName leading to Y" shape, so reset can restore any
// of them the same way.
[Serializable]
internal sealed class TransitionRetarget
{
    public const string DisabledMarker = "\0DISABLED";

    public string StateName = "";    // where the transition originates before this edit ("" = global)
    public string EventName = "";
    public string NewStateName = ""; // where it should originate after this edit ("" = global); same as
                                      // StateName for a pure retarget/disable that doesn't relocate it
    public string NewToState = "";

    // Which event this transition fires under after this edit - blank means "same as EventName"
    // (a plain ToState retarget/relocate/disable, never touching the event identity). Only a
    // drag-onto-an-existing-event-node rebind (see FsmEditManager.RetargetTransitionEvent) ever sets
    // this to something different from EventName.
    public string NewEventName = "";
}

// A brand-new event declared on an FSM that never listed one, with nothing wired to it yet - the Events
// tab's add box. On its own this only makes the name available: to an action's event field (see
// FsmEditManager.GetAvailableEvents), and to the drag-onto-a-state gesture that turns it into a global
// transition, which is recorded separately as a GlobalEventAddition on top of this. Kept apart from that
// for the same reason it's kept apart from TransitionRetarget - there's no original declaration to put
// back, so reverting means deleting the declaration outright (see FsmPristineSnapshot.AddedEvents).
[Serializable]
internal sealed class EventAddition
{
    public string EventName = "";
}

// A brand-new global event installed on an FSM that never declared one: a global transition (event ->
// ToState) plus, where the FSM didn't already declare the event, an entry in its own event list. Kept
// separate from TransitionRetarget even though both end up as a global transition - a retarget always
// moves a transition that already exists somewhere on the FSM and can be undone by putting it back,
// while this one has no original to restore, so reverting it means deleting the transition outright
// (see FsmPristineSnapshot.AddedGlobalEvents). Retargeting or disabling an added global event
// afterwards still records a normal TransitionRetarget on top of this, exactly like an original one.
[Serializable]
internal sealed class GlobalEventAddition
{
    public string EventName = "";
    public string ToState = "";
}

// A brand-new state-level transition on a state that had none for this event: the graph's drag-from-an
// -event-row gesture, where the row stands for an event the state's own actions fire with nothing here
// responding to it (see FsmStateInfo.NamedEvents). Kept separate from TransitionRetarget for the same
// reason GlobalEventAddition is - a retarget moves a transition that already exists and is undone by
// putting it back, while this one has no original, so reverting it deletes the transition outright (see
// FsmPristineSnapshot.AddedStateTransitions). Retargeting or disabling one afterwards still records an
// ordinary TransitionRetarget on top of it, exactly like an original transition.
//
// Deliberately doesn't declare the event on the FSM's own event list the way GlobalEventAddition can:
// nothing in event dispatch consults that list (Fsm.ProcessEvent matches a state's transitions against
// the fired event by reference), and the event is already named by an action right here, so there is no
// picker or listing this would newly make it available to.
[Serializable]
internal sealed class StateTransitionAddition
{
    public string StateName = "";
    public string EventName = "";
    public string ToState = "";
}

// A custom ordered event sequence installed in place of a RandomEvent-family action on a specific
// state's action (see FsmActionSequencer). Pattern is the flattened list of event names to cycle through.
[Serializable]
internal sealed class SequencerOverride
{
    public string StateName = "";
    public int ActionIndex;
    public List<string> Pattern = new();
    public int RepeatCount; // 0 = unlimited
}
