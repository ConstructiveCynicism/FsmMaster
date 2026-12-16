// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Reflection;
using HutongGames.PlayMaker;
using UnityEngine;

namespace FsmMaster;

// The generalized edit/undo engine every FsmMaster mutation funnels through: variable overrides, action
// field overrides, state neutering, transition retargeting/disabling, and sequencer installs. Each FsmKey
// (see FsmIdentity) gets its pristine values captured lazily on first touch, so ResetFsm can restore a live
// FSM without a scene reload. All mutation is done via PlayMakerFsmOps's existing extension methods
// rather than re-implementing state/transition/action bookkeeping it already provides.
internal sealed class FsmEditManager
{
    private static readonly string[] ExitEventPriority = { "CANCEL", "FINISHED", "NEXT" };

    private static readonly HashSet<VariableType> SupportedVariableTypes = new()
    {
        VariableType.Float, VariableType.Int, VariableType.Bool, VariableType.String,
        VariableType.Vector2, VariableType.Vector3, VariableType.Rect, VariableType.Quaternion,
        VariableType.Color, VariableType.Enum,

        // Not a value that can be typed: a GameObject-typed variable/parameter is read and written as an
        // address in the loaded hierarchy instead (see FsmGameObjectPath), which is what lets an edit to
        // one round-trip through the same invariant-string overrides as every other type here.
        VariableType.GameObject,
    };

    // Element types supported for per-element editing of an Array-typed FSM variable. The same set as
    // SupportedVariableTypes, reached a different way: FsmArray.Values stores every element as a boxed
    // value keyed only by ElementType (HutongGames.PlayMaker.FsmArray - Values/Get/Set/SaveChanges), with
    // no per-element NamedVariable wrapper to delegate to. The Vector4-packed types (vector/rect/
    // quaternion/color) are boxed back out as their real types by FsmArray's own Load, and repacked by its
    // Save, so an element of one round-trips through exactly the plain-float-list format FormatFloats/
    // ParseFloats already use for a whole variable of that type - no cast of ours ever sees the Vector4.
    // Object/Material/Texture stay out for the same reason they're out of SupportedVariableTypes: there is
    // nothing to pick a value from.
    private static readonly HashSet<VariableType> SupportedArrayElementTypes = new()
    {
        VariableType.Float, VariableType.Int, VariableType.Bool, VariableType.String,
        VariableType.Vector2, VariableType.Vector3, VariableType.Rect, VariableType.Quaternion,
        VariableType.Color, VariableType.Enum, VariableType.GameObject,
    };

    private readonly IFsmLog _logger;
    private readonly Dictionary<string, List<Fsm>> _liveInstances = new();

    // Base FsmKeys that some instance key (see FsmIdentity) has narrowed at some point this session - a
    // pinned tab, edit set or layout. Only for these does an activation hook go on to work out which copy
    // just went live; every other FSM pays nothing for the feature. Never pruned: a string per pinned key.
    private readonly HashSet<string> _pinnedBaseKeys = new();
    private readonly Dictionary<string, FsmPristineSnapshot> _pristine = new();

    // The edits currently in effect per FsmKey, as opposed to _pristine's "what to restore" - this is what a
    // caller (e.g. a "save all changes" action) serializes to FsmSaveDataStore.
    private readonly Dictionary<string, FsmEditSet> _activeEdits = new();

    // The same pair as _activeEdits/_pristine, for the visual-only overrides that are deliberately NOT edits
    // (see FsmLayoutSet): what each key's graph currently looks like, and what it looked like as authored.
    // Kept apart from the two above so Reset - which is "Reset Edits", and only that - leaves a hand-arranged
    // graph alone, and so a layout can be saved and reloaded on its own without dragging an edit set along.
    private readonly Dictionary<string, FsmLayoutSet> _layouts = new();
    private readonly Dictionary<string, FsmLayoutSet> _layoutPristine = new();

    // FsmKeys whose stored layout has already been looked for on disk this session - one read per key, no
    // matter how many times its tab is opened or how often its instances come and go.
    private readonly HashSet<string> _layoutLoadAttempted = new();

    // FsmKeys whose layout has changed since the last write. Flushed from PollPendingActivations rather than
    // written at the call site: one node drag applies through every live instance of the key, and a group
    // drag through every selected state as well, so writing per apply would turn one gesture into dozens of
    // file writes.
    private readonly HashSet<string> _layoutsToSave = new();

    // True while a stored (or undone) layout is being replayed onto live instances, which is what stops that
    // replay from marking the layout dirty and writing straight back out what it just read in.
    private bool _applyingStoredLayout;

    // Null on a loader that supplies no layout persistence at all - layouts then live for the session and
    // never reach disk, rather than each call site having to check.
    private readonly FsmLayoutSaveConfig? _layoutSaveConfig;

    // Every (state, event) slot that some FsmKey currently has a disabled transition on, flattened across
    // every edit set - the lookup the Fsm.ProcessEvent feed filters on before it does anything per-FSM.
    // See OnEventProcessed for why that filter is worth keeping, and RefreshDisabledTransitionIndex for
    // why it's rebuilt wholesale rather than maintained per call site.
    private readonly HashSet<(string StateName, string EventName)> _disabledTransitionSlots = new();

    // Per-FsmKey undo history - each entry is a closure that replays whichever manager call reverts the
    // edit that pushed it (e.g. undoing a SetVariable call re-invokes SetVariable with the prior value).
    private readonly Dictionary<string, Stack<Action>> _undoStacks = new();

    // The mirror image of the above, and built out of exactly the same closures: because every undo
    // entry is itself a call back into an ordinary edit method, replaying one produces a perfectly good
    // "put it back the way it was" closure of its own - it just has to be routed to the other stack
    // rather than suppressed. See _historyMode and Undo/Redo.
    private readonly Dictionary<string, Stack<Action>> _redoStacks = new();
    private HistoryMode _historyMode = HistoryMode.Recording;

    // Non-null only while a group gesture is running through RunAsOneHistoryStep: the counterparts its
    // edits record land here instead of on a stack, and the group pushes one entry replaying all of them
    // when it finishes. Orthogonal to _historyMode, which still decides which stack that one entry goes on.
    private List<Action>? _batchedUndo;

    // Where PushUndo sends the entry an edit method produces, which is the whole difference between a
    // fresh edit, an undo and a redo - the edit methods themselves are identical in all three cases.
    private enum HistoryMode
    {
        // A fresh edit: push onto the undo stack and drop the redo stack, since anything recorded there
        // was a future that this edit has now replaced.
        Recording,

        // Replaying an undo entry: push onto the redo stack, leaving the undo stack alone (Undo already
        // popped the entry being replayed off it).
        Undoing,

        // Replaying a redo entry: push back onto the undo stack, but without Recording's redo-stack
        // clear, so redoing several steps in a row keeps working.
        Redoing,
    }

    // FsmKeys with an edit that couldn't be physically installed on some live instance yet because that
    // instance's owning GameObject hasn't activated (InstallSequencer/DisableState both hit this - see
    // their own comments). Retried every frame from PollPendingActivations rather than relying on a
    // one-shot Harmony hook on Fsm's own Preprocess(): neither fsm.Preprocessed nor a Preprocess()
    // postfix reliably predicts the moment a given FsmStateAction is actually safe to touch (see
    // InstallSequencer's comment on state.Actions' lazy-load timing), whereas re-running the real apply
    // call is correct regardless of why the earlier attempt didn't stick.
    private readonly HashSet<string> _pendingActivationFsmKeys = new();

    // One-shot "waiting for this instance to leave stateName" subscriptions - see
    // RebuildStateActionsSafely's own comment for the one case (an active sequence state) where a
    // structural action edit defers the actual state.Actions swap rather than doing it immediately.
    // Same per-TFM split as FsmActiveStateTracker (net35's PlayMaker build has no Fsm.StateChanged
    // field at all, and net472's Core.dll is shared by hk1432, which also lacks it, so both route through
    // FsmStateChangeBridge instead - see that class's own header comment).
    private sealed class PendingActionRebuild
    {
        public string StateName = "";
    #if NET35 || NET472
        // initialized to suppress CS0649 warning when the field isn't assigned in some build configs
        public Action<Fsm, FsmState>? BridgeHandler = null;
    #else
        // initialized to suppress CS0649 warning when the field isn't assigned in some build configs
        public Action<FsmState>? Handler = null;
    #endif
    }

    private readonly Dictionary<Fsm, PendingActionRebuild> _pendingActionRebuilds = new();

    // Bumped by every method that actually mutates a live Fsm (variable/action-field overrides, state
    // neutering, transition retargeting, sequencer installs, and ResetFsm's restore) - FsmGraphOverlay
    // compares this against the value it last rebuilt its node/transition layout cache from, so a live
    // edit made from outside the graph itself (the right panel's Save/Load/Undo/Reset buttons, or a
    // saved edit set reapplied on scene load) still shows up without the graph's own explicit
    // InvalidateGraphCaches() call, which only covers edits the graph made directly (drag/right-click).
    public int EditGeneration { get; private set; }

    private void BumpEditGeneration()
    {
        EditGeneration++;
        RefreshDisabledTransitionIndex();
    }

    // Bumped only by the edits that add or delete a state (AddState/RemoveState and the wholesale restores
    // that undo either). Kept apart from EditGeneration because the two invalidate very different things:
    // a bump here means an already-collected FsmInfo no longer lists the FSM's states correctly, and the
    // only way to fix that is to walk the live object graph again - see FsmGraphOverlay.ResolveFsmInfo,
    // which is why this exists rather than the graph invalidating its own collection at each call site.
    // Doing it that way would have missed every path the graph isn't the one driving: Undo/Redo, Reset,
    // and a saved edit set imported or reapplied on scene load.
    public int StateStructureGeneration { get; private set; }

    private void BumpStateStructureGeneration() => StateStructureGeneration++;

    // Bumped alongside every per-state revision below, so a holder of collected FSM data can rule out
    // "nothing has changed any state's actions since I last looked" with one int compare rather than a
    // per-state dictionary probe every frame - see FsmGraphOverlay.SyncActionData.
    public int ActionDataGeneration { get; private set; }

    // Per-state counterpart to EditGeneration, bumped only by the edits that change which actions a state
    // holds, or which event one of those actions names or aims at: add/remove/reorder, an event-field or
    // variable-reference edit, an event-array element added or removed, the exit action a state disable
    // injects, a sequencer install, and the wholesale restores that undo any of those.
    //
    // Collected action data caches each field's VALUE (FsmDataCollector.CollectActions), and the values
    // carrying an event are objects PlayMaker swaps out rather than writes through - assigning an event
    // field means putting a different FsmEvent in it, so a copy collected beforehand keeps naming the old
    // event, and a newly added action isn't in that copy at all. Anything holding collected data therefore
    // has to re-read a state before trusting its event data again, which is what keeps the graph's own
    // "who sends this event" search answering off the FSM as it is now rather than as it loaded.
    //
    // Kept per state, rather than folded into EditGeneration, so that re-read costs one state's action
    // walk for the state actually edited instead of a whole FSM's on every value edit.
    private readonly Dictionary<(string FsmKey, string StateName), int> _actionDataRevisions = new();

    public int GetActionDataRevision(string fsmKey, string stateName) =>
        _actionDataRevisions.TryGetValue((fsmKey, stateName), out int revision) ? revision : 0;

    private void BumpActionDataRevision(string fsmKey, string stateName)
    {
        (string, string) key = (fsmKey, stateName);
        _actionDataRevisions.TryGetValue(key, out int revision);
        _actionDataRevisions[key] = revision + 1;
        ActionDataGeneration++;
    }

    // Every state of one key that an edit has ever changed the actions of - the set a wholesale restore
    // (ResetFsm/RevertAllForUnload) has just put back, which is as much a change to what should be read off
    // the live FSM as the edits themselves were. Entries are bumped rather than dropped: a revision that
    // went back to "none recorded" would read as 0, which is what a holder that never refreshed anything
    // already carries, so the restore would go unnoticed.
    private void BumpActionDataRevisionsForFsm(string fsmKey)
    {
        foreach ((string FsmKey, string StateName) key in _actionDataRevisions.Keys.Where(k => k.FsmKey == fsmKey).ToArray())
        {
            BumpActionDataRevision(key.FsmKey, key.StateName);
        }
    }

    public FsmEditManager(IFsmLog logger, FsmLayoutSaveConfig? layoutSaveConfig = null)
    {
        _logger = logger;
        _layoutSaveConfig = layoutSaveConfig;
        FsmEventDispatchBridge.EventProcessed += OnEventProcessed;
    }

    // Called whenever the plugin (re)discovers live FSMs (Awake, each sceneLoaded) - wholesale
    // replacement of every tracked FsmKey's live instance list, not just the keys present in this
    // scan. The caller always passes every PlayMakerFSM currently alive (FindObjectsByType scans the
    // whole loaded object graph, not just whichever scene just finished loading), so any FsmKey
    // missing from instancesByKey is genuinely gone. Leaving a missing key's old list in place would
    // keep FsmVariableTracker (and anything else calling GetLiveInstances) reading frozen values off
    // Fsm instances whose owning GameObject was already destroyed - Fsm is a plain C# object, not a
    // UnityEngine.Object, so it never becomes Unity's fake-null and nothing else would ever catch
    // this.
    public void ReplaceLiveInstances(Dictionary<string, List<Fsm>> instancesByKey)
    {
        _liveInstances.Clear();
        foreach (KeyValuePair<string, List<Fsm>> entry in instancesByKey)
        {
            _liveInstances[entry.Key] = entry.Value;
        }

        PruneStaleSnapshotEntries();
    }

    // Drops InjectedExitActions/InstalledSequencers entries left behind by a previous scene visit.
    // Each scene (re)load hands DisableState/InstallSequencer a brand new PlayMakerFSM/Fsm/FsmState/
    // FsmStateAction object graph for the same FsmKey (see FsmIdentity), and both of those methods
    // unconditionally append to these lists rather than replace - without this, reapplying a persisted
    // DisableState/Sequencer edit on every revisit (see FsmMasterPlugin.ApplyPersistedEdits)
    // would keep appending forever while the previous scene's now-destroyed Fsm graph stays reachable,
    // and therefore un-collectible, through the reference this class itself holds. Called right after
    // _liveInstances is replaced above, so "alive" always reflects the freshly (re)scanned scene.
    private void PruneStaleSnapshotEntries()
    {
        foreach (KeyValuePair<string, FsmPristineSnapshot> entry in _pristine)
        {
            var alive = new HashSet<Fsm>(GetLiveInstances(entry.Key));

            entry.Value.InjectedExitActions.RemoveAll(action => !alive.Contains(action.State.Fsm));
            entry.Value.InstalledSequencers.RemoveAll(pair => !alive.Contains(pair.Sequencer.State.Fsm));

            // Captured pristine action arrays are keyed by their owning Fsm and hold that instance's whole
            // FsmStateAction graph, so a destroyed instance's entry would keep the whole thing alive for
            // the rest of the session. Dropping it is also correct on its own terms: if this FSM comes
            // back (a respawn, a re-entered room), the new instance starts unedited, and its own first
            // structural edit captures its own pristine order fresh.
            foreach (Dictionary<Fsm, FsmStateAction[]> perInstance in entry.Value.OriginalActionOrders.Values)
            {
                foreach (Fsm stale in perInstance.Keys.Where(instance => !alive.Contains(instance)).ToArray())
                {
                    perInstance.Remove(stale);
                }
            }
        }

        if (_pendingActionRebuilds.Count > 0)
        {
            var allAlive = new HashSet<Fsm>(_liveInstances.Values.SelectMany(list => list));
            foreach (Fsm stale in _pendingActionRebuilds.Keys.Where(fsm => !allAlive.Contains(fsm)).ToArray())
            {
                UnsubscribePendingRebuild(stale);
            }
        }
    }

    public List<Fsm> GetLiveInstances(string fsmKey)
    {
        if (_liveInstances.TryGetValue(fsmKey, out List<Fsm>? instances))
        {
            return instances;
        }

        // An instance key's list is derived from its base key's on first use rather than built by the
        // scene scan: ReplaceLiveInstances only ever sees FsmKey groups, and most scans involve no pinned
        // key at all. Stored once derived so the per-frame readers (FsmVariableTracker) don't redo the
        // address lookups; a copy that appears later reaches it through ReconcileAndApplyLiveInstance.
        if (FsmIdentity.TrySplitInstanceKey(fsmKey, out string baseKey, out string instancePath))
        {
            NoteKeyOfInterest(fsmKey);
            var derived = new List<Fsm>();
            if (_liveInstances.TryGetValue(baseKey, out List<Fsm>? baseInstances))
            {
                foreach (Fsm fsm in baseInstances)
                {
                    if (FsmIdentity.GetInstancePath(fsm.FsmComponent) == instancePath)
                    {
                        derived.Add(fsm);
                    }
                }
            }

            _liveInstances[fsmKey] = derived;
            return derived;
        }

        return new List<Fsm>();
    }

    // Records that fsmKey's base key has a pinned copy somewhere, so the activation hooks start resolving
    // which copy each newly live instance of it is (see ReconcileAndApplyLiveInstance). No-op for a plain key.
    private void NoteKeyOfInterest(string fsmKey)
    {
        if (FsmIdentity.TrySplitInstanceKey(fsmKey, out string baseKey, out _))
        {
            _pinnedBaseKeys.Add(baseKey);
        }
    }

    // Called by FsmActivatedPatch's Postfix (FsmMasterPlugin.cs) right before it reapplies a pending edit
    // set, to keep _liveInstances in sync for FSMs built from an FsmTemplate. PlayMakerFSM.Awake() calls
    // InitTemplate(), which replaces the component's Fsm field with a brand new Fsm object wrapping the
    // template the moment its owning GameObject first activates - the placeholder Fsm the initial
    // FindObjectsByType scan captured for this component
    // (see ReplaceLiveInstances) becomes an orphaned object nothing in PlayMaker will ever run again.
    // Without this, ApplyEditSet keeps reapplying edits to that discarded reference while the real,
    // just-activated fsm never receives them - matching how FsmDataCollector.CollectFsmInfo instead always
    // re-reads component.Fsm live rather than caching it, which is why editing the same FSM through the
    // panel while it's still inactive already behaves correctly. Matches the existing entry to replace by
    // owning PlayMakerFSM component, not by Fsm reference, since the reference is exactly what changed.
    public void ReconcileLiveInstance(string fsmKey, Fsm fsm)
    {
        if (!_liveInstances.TryGetValue(fsmKey, out List<Fsm>? instances))
        {
            instances = new List<Fsm>();
            _liveInstances[fsmKey] = instances;
        }

        instances.RemoveAll(existing => existing != fsm && existing.FsmComponent == fsm.FsmComponent);

        if (!instances.Contains(fsm))
        {
            instances.Add(fsm);
        }
    }

    // Convenience wrapper for the two loader hooks that both need this exact pairing (Fsm.Preprocess and
    // PlayMakerFSM.OnEnable - see each platform's own FsmActivationPatches.cs). Preprocess alone isn't a
    // reliable enough signal to hang this on: Fsm.preprocessed is [SerializeField], so Unity's Instantiate
    // clones it verbatim from the source object - a clone of an already-preprocessed template (e.g. a
    // pooled prefab, or any "Preprocessed"-bucket template) starts with preprocessed already true and
    // therefore never runs Preprocess() at all, ever, meaning FsmActivatedPatch's Postfix never fires for
    // it either. OnEnable has no such gate and fires reliably regardless, so it calls this too. Safe to
    // call from both/repeatedly: ReconcileLiveInstance already dedupes, and ApplyEditSet already tolerates
    // repeat calls with the same edit set elsewhere (PollPendingActivations calls it every frame for
    // exactly this class of "wasn't safe to touch yet" problem).
    public void ReconcileAndApplyLiveInstance(string fsmKey, Fsm fsm)
    {
        ReconcileLiveInstance(fsmKey, fsm);

        if (GetActiveEditSet(fsmKey) is { } editSet)
        {
            ApplyEditSet(editSet);
        }

        // A brand new instance of this key (a scene revisit, a pooled respawn, a clone) arrives with the
        // positions and colors the FSM was authored with, so whatever layout is in effect has to be put back
        // onto it. Only ever a dictionary probe for a key with no layout, which is nearly all of them - the
        // disk read that could populate it happens once, when a tab is opened (see EnsureLayoutLoaded).
        if (_layouts.TryGetValue(fsmKey, out FsmLayoutSet? layout) && !layout.IsEmpty)
        {
            ApplyLayoutToInstance(fsmKey, fsm, layout);
        }

        // A copy of a key someone has pinned (see _pinnedBaseKeys) also goes live under its own instance
        // key, so a pinned edit set or layout reaches exactly the copy it names and nothing else.
        if (_pinnedBaseKeys.Contains(fsmKey))
        {
            string instancePath = FsmIdentity.GetInstancePath(fsm.FsmComponent);
            if (instancePath.Length > 0)
            {
                string instanceKey = FsmIdentity.GetInstanceKey(fsmKey, instancePath);

                // An address names one object, so the list is replaced rather than merged: whatever sat
                // under it before was this same object's previous Fsm (see ReconcileLiveInstance's note on
                // template-built instances swapping their Fsm on first activation).
                _liveInstances[instanceKey] = new List<Fsm> { fsm };

                if (GetActiveEditSet(instanceKey) is { } instanceEditSet)
                {
                    ApplyEditSet(instanceEditSet);
                }

                if (_layouts.TryGetValue(instanceKey, out FsmLayoutSet? instanceLayout) && !instanceLayout.IsEmpty)
                {
                    ApplyLayoutToInstance(instanceKey, fsm, instanceLayout);
                }
            }
        }
    }

    // Called every frame from FsmMasterPlugin.Update() - retries every FsmKey that InstallSequencer or
    // DisableState had to leave partly unapplied because some live instance's owning GameObject hadn't
    // activated yet. This exists instead of relying solely on FsmActivatedPatch's one-shot Postfix
    // because neither fsm.Preprocessed nor a Preprocess() hook has proven to reliably fire/predict the
    // moment a given instance is actually safe to touch (see InstallSequencer's own comment) - re-running
    // the real apply call converges regardless of why the earlier attempt didn't stick.
    public void PollPendingActivations()
    {
        // Not gated on the pending-activation set below: this is the once-per-frame tick every loader
        // already has, and it is the only thing a layout auto-save needs (see _layoutsToSave). Costs one
        // count check per frame when nothing has been rearranged.
        FlushLayoutSaves();

        if (_pendingActivationFsmKeys.Count == 0)
        {
            return;
        }

        foreach (string fsmKey in _pendingActivationFsmKeys.ToArray())
        {
            _pendingActivationFsmKeys.Remove(fsmKey);

            if (GetActiveEditSet(fsmKey) is not { } editSet)
            {
                continue;
            }

            // Mirrors what FsmActivatedPatch's Postfix does for the one instance it fires for: an
            // instance built from an FsmTemplate gets a brand new Fsm object swapped into its owning
            // PlayMakerFSM the moment it first activates (see ReconcileLiveInstance's own comment), so
            // the Fsm reference already sitting in _liveInstances can be an orphaned placeholder even once
            // the object is active - re-read every tracked component's current Fsm fresh (PlayMakerFSM.Fsm
            // is never cached, unlike this class's own list) and reconcile before reapplying.
            foreach (Fsm stale in GetLiveInstances(fsmKey).ToArray())
            {
                if (stale.FsmComponent is { } component && component.Fsm is { } fresh)
                {
                    ReconcileLiveInstance(fsmKey, fresh);
                }
            }

            ApplyEditSet(editSet);
        }
    }

    // Every FsmKey with at least one edit currently in effect this session.
    public ICollection<string> GetEditedFsmKeys() => _activeEdits.Keys;

    // Every FsmEditSet with at least one edit currently in effect this session - the data behind each
    // loader's public GetActiveEdits() API (see e.g. FsmMasterPlugin.GetActiveEdits on Silksong), which
    // hands the result to FsmSaveDataStore.SerializeEditSets to turn it into JSON for other mods.
    public List<FsmEditSet> GetAllActiveEditSets() => new(_activeEdits.Values);

    public FsmEditSet? GetActiveEditSet(string fsmKey) =>
        _activeEdits.TryGetValue(fsmKey, out FsmEditSet? set) ? set : null;

    // Drops fsmKey's _activeEdits entry once every override list on it has been emptied back out -
    // called after EnableState/EnableTransition/RemoveSequencer remove what may have been the only edit
    // recorded for this key, so GetEditedFsmKeys (and anything reading it, e.g. FsmGraphOverlay's "Fsm
    // Edits Active" indicator) stops reporting a key that no longer has any edit in effect. Ad-hoc
    // SetVariable/SetActionField overrides also call this once their value has been dialed back to match
    // the pristine one, so manually undoing an edit by hand (without the Reset button) clears the
    // indicator - and the saved edit set - the same way Reset does.
    private void PruneActiveEditSetIfEmpty(string fsmKey)
    {
        if (_activeEdits.TryGetValue(fsmKey, out FsmEditSet? set) && set.IsEmpty)
        {
            _activeEdits.Remove(fsmKey);
        }
    }

    // Records editSet as the active edit set for its FsmKey without touching any live Fsm - lets a caller
    // that knows what edits *should* be in effect for a key before any matching instance exists yet (e.g.
    // DebugModCompat priming a savestate's target edits before Silksong tears down and rebuilds the room)
    // register that intent early. FsmActivatedPatch's Postfix (FsmMasterPlugin.cs) already calls
    // GetActiveEditSet/ApplyEditSet for every Fsm the moment it finishes Preprocess(), so once this has run,
    // the very first instance built for fsmKey picks up the primed edits before its own Start()/OnEnter -
    // no separate apply pass, and nothing left to race.
    public void PrimeActiveEditSet(FsmEditSet editSet)
    {
        NoteKeyOfInterest(editSet.FsmKey);
        _activeEdits[editSet.FsmKey] = editSet;
    }

    // Applies every variable override, action field override, disabled state, transition retarget, and
    // sequencer override in editSet to every live Fsm instance sharing editSet.FsmKey.
    public void ApplyEditSet(FsmEditSet editSet)
    {
        // GetLiveInstances rather than the dictionary directly: a pinned set's instance key is derived
        // from its base key's group on first use (see GetLiveInstances).
        NoteKeyOfInterest(editSet.FsmKey);
        List<Fsm> instances = GetLiveInstances(editSet.FsmKey);
        if (instances.Count == 0)
        {
            _logger.LogWarning($"[FsmMaster] Fsm key '{editSet.FsmKey}' is disconnected (no live instances in the current scene); skipping edit set.");
            return;
        }

        // editSet is frequently the exact same FsmEditSet instance tracked in _activeEdits (e.g.
        // FsmActivatedPatch's Postfix calls GetActiveEditSet then feeds the result straight back in
        // here), and every Apply*/DisableState/InstallSequencer call below mutates that live instance's
        // own override lists via RemoveAll+Add. Enumerating editSet's lists directly in that case means
        // mutating a List<T> while foreach is iterating it, which throws InvalidOperationException on
        // the very first entry. Snapshotting each list up front decouples the enumeration from whatever
        // GetOrCreateActiveEditSet(fsmKey) further down mutates, whether or not it's the same object.
        var variableAdditions = editSet.VariableAdditions.ToArray();
        var variableOverrides = editSet.VariableOverrides.ToArray();
        var actionFieldBindings = editSet.ActionFieldBindings.ToArray();
        var actionFieldOverrides = editSet.ActionFieldOverrides.ToArray();
        var actionEnabledOverrides = editSet.ActionEnabledOverrides.ToArray();
        var actionReorders = editSet.ActionReorders.ToArray();
        var actionStructureOps = editSet.ActionStructureOps.ToArray();
        var disabledStates = editSet.DisabledStates.ToArray();
        var stateAdditions = editSet.StateAdditions.ToArray();
        var statePositions = editSet.StatePositions.ToArray();
        var stateColors = editSet.StateColors.ToArray();
        var transitionRetargets = editSet.TransitionRetargets.ToArray();
        var stateTransitionAdditions = editSet.StateTransitionAdditions.ToArray();
        var eventAdditions = editSet.EventAdditions.ToArray();
        var globalEventAdditions = editSet.GlobalEventAdditions.ToArray();
        var sequencerOverrides = editSet.SequencerOverrides.ToArray();

        // A reorder needs the exact same safe/deferred rebuild path as a structural insert/remove (see
        // RebuildStateActions' own comment on why - both fold into the same replay now), so a state with
        // either counts as "structurally edited" for this pass.
        var structurallyEditedStates = new HashSet<string>();
        foreach (ActionStructureOp op in actionStructureOps)
        {
            structurallyEditedStates.Add(op.StateName);
        }

        foreach (ActionReorder ov in actionReorders)
        {
            structurallyEditedStates.Add(ov.StateName);
        }

        // Structural ops and reorders have to be copied into the tracked active edit set before anything
        // below runs, unlike every other override kind here: those are self-recording (ApplyVariableOverride
        // and friends each add themselves to the active set as part of applying), but a structural op isn't
        // applied item-by-item - RebuildStateActions replays the whole recorded op history for a state out
        // of the active edit set. So an edit set that came from somewhere other than that set - a loaded
        // save being the case that matters - would have its ops read back as an empty history and rebuild
        // the state straight back to pristine, silently dropping every added, removed, and reordered action.
        // Ops for a state the incoming set touches replace whatever was recorded for it rather than
        // appending, so loading a save over hand-made edits to the same state yields the saved list, not
        // both histories concatenated.
        FsmEditSet activeSet = GetOrCreateActiveEditSet(editSet.FsmKey);
        if (!ReferenceEquals(activeSet, editSet))
        {
            activeSet.ActionStructureOps.RemoveAll(op => structurallyEditedStates.Contains(op.StateName));
            activeSet.ActionReorders.RemoveAll(r => structurallyEditedStates.Contains(r.StateName));
            activeSet.ActionStructureOps.AddRange(actionStructureOps);
            activeSet.ActionReorders.AddRange(actionReorders);
        }

        foreach (Fsm fsm in instances)
        {
            // Before everything else here without exception: a state this set created is the state every
            // other entry naming it resolves against, from its own actions right through to the
            // transitions wired into it, and none of those can find a state that isn't on the FSM yet.
            foreach (StateAddition addition in stateAdditions)
            {
                ApplyStateAddition(editSet.FsmKey, fsm, addition);
            }

            // Replayed before every other per-action override below - those address an action by its
            // *current* ActionIndex (kept in sync with any reorder via RemapActionIndicesForMove at edit
            // time), so the action array needs to already be in its final order before field/enabled
            // overrides or sequencer installs resolve their own indices against it.
            foreach (string stateName in structurallyEditedStates)
            {
                FsmState? structuralState = fsm.GetState(stateName);
                if (structuralState != null)
                {
                    RebuildStateActionsSafely(editSet.FsmKey, fsm, stateName, structuralState);
                }
            }

            // Before both the value overrides and the field references below: either can name a variable
            // this set declares itself, and neither can resolve one that isn't on the FSM yet.
            foreach (VariableAddition addition in variableAdditions)
            {
                ApplyVariableAddition(editSet.FsmKey, fsm, addition);
            }

            foreach (VariableOverride ov in variableOverrides)
            {
                ApplyVariableOverride(editSet.FsmKey, fsm, ov);
            }

            // Before the field value overrides below: re-pointing a field replaces the object it holds, so
            // a value override recorded for that same field has to write into the object the reference
            // change settled on rather than into the one it just swapped out.
            foreach (ActionFieldBinding binding in actionFieldBindings)
            {
                ApplyActionFieldBinding(editSet.FsmKey, fsm, binding);
            }

            foreach (ActionFieldOverride ov in actionFieldOverrides)
            {
                ApplyActionFieldOverride(editSet.FsmKey, fsm, ov);
            }

            foreach (ActionEnabledOverride ov in actionEnabledOverrides)
            {
                ApplyActionEnabledOverride(editSet.FsmKey, fsm, ov);
            }

            foreach (string stateName in disabledStates)
            {
                DisableState(editSet.FsmKey, fsm, stateName);
            }

            // Order-independent of everything else in this method - a move touches only FsmState.Position,
            // which nothing else here reads or writes.
            foreach (StatePositionOverride move in statePositions)
            {
                ApplyStatePositionOverride(editSet.FsmKey, fsm, move);
            }

            // Order-independent for the same reason the moves above are - a recolour touches only
            // FsmState.ColorIndex, which nothing else here reads or writes.
            foreach (StateColorOverride color in stateColors)
            {
                ApplyStateColorOverride(editSet.FsmKey, fsm, color);
            }

            // Before the global additions below: a set can hold both a declaration and the global
            // transition later dragged onto a state for that same event, and the two have to land in that
            // order or the transition would declare the event itself and own the declaration.
            foreach (EventAddition addition in eventAdditions)
            {
                ApplyEventAddition(editSet.FsmKey, fsm, addition);
            }

            // Before the retargets below, not after: a set can hold both an addition and a later
            // retarget/disable of that same added event, and the retarget can only find a transition to
            // move once the addition has installed it.
            foreach (GlobalEventAddition addition in globalEventAdditions)
            {
                ApplyGlobalEventAddition(editSet.FsmKey, fsm, addition);
            }

            // Before the retargets below for the same reason the global additions are: a set can hold both
            // an addition and a later retarget/disable of that same transition, and the retarget can only
            // find a transition to move once the addition has created it.
            foreach (StateTransitionAddition addition in stateTransitionAdditions)
            {
                ApplyStateTransitionAddition(editSet.FsmKey, fsm, addition);
            }

            foreach (TransitionRetarget retarget in transitionRetargets)
            {
                ApplyTransitionRetarget(editSet.FsmKey, fsm, retarget);
            }

            foreach (SequencerOverride seq in sequencerOverrides)
            {
                InstallSequencer(editSet.FsmKey, fsm, seq);
            }
        }

        _logger.LogInfo($"[FsmMaster] Applied edit set for fsm key '{editSet.FsmKey}' to {instances.Count} live instance(s): "
            + $"{variableAdditions.Length} added-variable, "
            + $"{variableOverrides.Length} variable, {actionFieldOverrides.Length} action-field, {actionFieldBindings.Length} action-field-reference, "
            + $"{actionEnabledOverrides.Length} action-enabled, "
            + $"{actionReorders.Length} action-reorder, {actionStructureOps.Length} action-structure, {disabledStates.Length} disabled-state, "
            + $"{stateAdditions.Length} added-state, {statePositions.Length} state-position, {stateColors.Length} state-color, "
            + $"{transitionRetargets.Length} transition, {stateTransitionAdditions.Length} added-transition, "
            + $"{eventAdditions.Length} added-event, "
            + $"{globalEventAdditions.Length} global-event, {sequencerOverrides.Length} sequencer override(s).");
    }

    // The disabled-transition check for one live component: its shared key, and - only when some copy of
    // that key has been pinned - the instance key naming exactly this copy.
    private bool IsTransitionDisabledForComponent(PlayMakerFSM component, string stateName, string eventName)
    {
        string fsmKey = FsmIdentity.GetFsmKey(component);
        if (IsTransitionDisabled(fsmKey, stateName, eventName))
        {
            return true;
        }

        if (!_pinnedBaseKeys.Contains(fsmKey))
        {
            return false;
        }

        string instancePath = FsmIdentity.GetInstancePath(component);
        return instancePath.Length > 0 && IsTransitionDisabled(FsmIdentity.GetInstanceKey(fsmKey, instancePath), stateName, eventName);
    }

    // Restores every live instance of fsmKey to its pristine snapshot and drops all edit/undo bookkeeping
    // for that key, so a subsequent edit starts from a clean slate.
    //
    // The graph layout is deliberately left exactly as it is - this is the Edit menu's "Reset Edits", and a
    // hand-arranged, hand-colored graph is not an edit (see FsmLayoutSet). ResetLayout is the separate
    // control for putting that back.
    public void ResetFsm(string fsmKey)
    {
        if (!_pristine.TryGetValue(fsmKey, out FsmPristineSnapshot? snapshot))
        {
            return;
        }

        List<Fsm> instances = GetLiveInstances(fsmKey);
        bool hadAddedStates = snapshot.AddedStates.Count > 0;
        RestoreSnapshot(snapshot, instances);
        if (hadAddedStates)
        {
            BumpStateStructureGeneration();
        }

        _pristine.Remove(fsmKey);
        _activeEdits.Remove(fsmKey);
        _undoStacks.Remove(fsmKey);
        _redoStacks.Remove(fsmKey);
        BumpActionDataRevisionsForFsm(fsmKey);
        BumpEditGeneration();
    }

    // Reverts every edit applied this session without touching persisted JSON, so a ScriptEngine hot-reload
    // unload/reload cycle doesn't leave live FSMs double-patched.
    public void RevertAllForUnload()
    {
        // Before the restores below, while _layouts still describes what is on screen - a reload that
        // dropped an unwritten drag would lose it for good, since nothing else remembers it.
        FlushLayoutSaves();
        RestoreAllLayouts();

        foreach (KeyValuePair<string, FsmPristineSnapshot> entry in _pristine)
        {
            _liveInstances.TryGetValue(entry.Key, out List<Fsm>? instances);
            RestoreSnapshot(entry.Value, instances ?? new List<Fsm>());
            BumpActionDataRevisionsForFsm(entry.Key);
            if (entry.Value.AddedStates.Count > 0)
            {
                BumpStateStructureGeneration();
            }
        }

        foreach (Fsm fsm in _pendingActionRebuilds.Keys.ToArray())
        {
            UnsubscribePendingRebuild(fsm);
        }

        _pristine.Clear();
        _liveInstances.Clear();
        _activeEdits.Clear();
        _undoStacks.Clear();
        _redoStacks.Clear();
        _layouts.Clear();
        _layoutPristine.Clear();
        _layoutLoadAttempted.Clear();

        // Paired with the constructor's subscription, and the reason this manager can be torn down and
        // rebuilt (Silksong's ScriptEngine reload does exactly that) without the loader's ProcessEvent
        // hook still reaching a dead instance. Not folded into RefreshDisabledTransitionIndex below:
        // clearing _activeEdits above doesn't run through BumpEditGeneration, and this is a teardown
        // rather than an edit anyway.
        FsmEventDispatchBridge.EventProcessed -= OnEventProcessed;
        _disabledTransitionSlots.Clear();
        FsmEventDispatchBridge.Listening = false;
    }

    // ---- Undo / Redo ----

    public bool HasUndo(string fsmKey) => Depth(_undoStacks, fsmKey) > 0;

    public bool HasRedo(string fsmKey) => Depth(_redoStacks, fsmKey) > 0;

    // Pops and replays the most recent undoable edit for fsmKey. Replayed entries are themselves calls
    // back into this same class's edit methods (e.g. SetVariable with the prior value), so the entries
    // those calls produce in turn are what the redo stack is made of - HistoryMode.Undoing is what
    // routes them there instead of straight back onto the undo stack, which would make Undo a no-op
    // that just toggled the same edit forever.
    public void Undo(string fsmKey)
    {
        Replay(_undoStacks, _redoStacks, fsmKey, HistoryMode.Undoing);
    }

    // The exact mirror of Undo, off the stack Undo fills.
    public void Redo(string fsmKey)
    {
        Replay(_redoStacks, _undoStacks, fsmKey, HistoryMode.Redoing);
    }

    // One replay step: pop `from`, run it with pushes routed to `into`, and give up on the rest of
    // `into` if this step recorded nothing there.
    //
    // That last part is what keeps the two stacks honest with each other. A handful of edits revert
    // through a path that records no counterpart of its own - AddAction/RemoveAction both undo via
    // UndoLastActionStructureOp, and sequencer installs were never on the undo stack at all - so an
    // undo can legitimately produce no redo entry. Leaving whatever was already on the redo stack in
    // place would then let the next Redo replay an older step out of order, on top of an FSM that step
    // no longer describes. Dropping the stack instead makes the step simply un-redoable, which is
    // honest about the gap rather than papering over it with the wrong edit.
    private void Replay(Dictionary<string, Stack<Action>> from, Dictionary<string, Stack<Action>> into, string fsmKey, HistoryMode mode)
    {
        if (!from.TryGetValue(fsmKey, out Stack<Action>? stack) || stack.Count == 0)
        {
            return;
        }

        int before = Depth(into, fsmKey);

        Action entry = stack.Pop();
        _historyMode = mode;
        try
        {
            entry();
        }
        finally
        {
            _historyMode = HistoryMode.Recording;
        }

        if (Depth(into, fsmKey) == before)
        {
            into.Remove(fsmKey);
        }
    }

    private static int Depth(Dictionary<string, Stack<Action>> stacks, string fsmKey) =>
        stacks.TryGetValue(fsmKey, out Stack<Action>? stack) ? stack.Count : 0;

    // Runs a sequence of ordinary edits as ONE history step: the counterparts they record are collected
    // instead of pushed, and a single entry replaying all of them (in reverse - the counterpart of a
    // sequence is its steps' counterparts, backwards) is pushed once at the end. Any group gesture that
    // ends up calling a per-item edit method in a loop needs this, for the same reason ResetLayout and
    // MoveStates each record one step rather than one per state: without it, Undo walks the group apart an
    // item at a time, and - since each of those replays pushes its own counterpart - the redo stack ends up
    // describing a partial state of the FSM that never existed.
    //
    // The composite entry re-enters this method when it's replayed, so undoing a group produces exactly one
    // redo entry (and vice versa), which is also what Replay's "this step recorded nothing" bookkeeping
    // expects. A group whose members recorded no counterparts at all pushes nothing, the same honest gap
    // AddAction/RemoveAction already leave.
    public void RunAsOneHistoryStep(string fsmKey, Action edits)
    {
        // A nested group joins the one already running rather than starting its own - the outer gesture is
        // the one the user made, and two entries for it would defeat the point.
        if (_batchedUndo != null)
        {
            edits();
            return;
        }

        var collected = new List<Action>();
        _batchedUndo = collected;
        try
        {
            edits();
        }
        finally
        {
            _batchedUndo = null;
        }

        if (collected.Count == 0)
        {
            return;
        }

        PushUndo(fsmKey, () => RunAsOneHistoryStep(fsmKey, () =>
        {
            for (int i = collected.Count - 1; i >= 0; i--)
            {
                collected[i]();
            }
        }));
    }

    private void PushUndo(string fsmKey, Action undo)
    {
        // Inside a group (see RunAsOneHistoryStep), counterparts are collected rather than pushed - the
        // whole group becomes one entry once it finishes. The redo stack is deliberately left alone here
        // too: that invalidation belongs to the single entry the group pushes at the end, not to each of
        // the edits inside it.
        if (_batchedUndo != null)
        {
            _batchedUndo.Add(undo);
            return;
        }

        // An edit made normally invalidates every recorded redo: those entries describe undoing steps
        // that are no longer the most recent thing that happened to this FSM.
        if (_historyMode == HistoryMode.Recording)
        {
            _redoStacks.Remove(fsmKey);
        }

        Push(_historyMode == HistoryMode.Undoing ? _redoStacks : _undoStacks, fsmKey, undo);
    }

    private static void Push(Dictionary<string, Stack<Action>> stacks, string fsmKey, Action entry)
    {
        if (!stacks.TryGetValue(fsmKey, out Stack<Action>? stack))
        {
            stack = new Stack<Action>();
            stacks[fsmKey] = stack;
        }

        stack.Push(entry);
    }

    // ---- Ad-hoc single-value edits (the UI's own entry points) ----

    // Applies one variable edit to every live instance sharing fsmKey (the same per-instance loop
    // shape ApplyEditSet already uses for a whole edit set) - the entry point FsmActiveStatePanel's
    // text fields/toggle buttons call directly, without building a full FsmEditSet themselves.
    public void SetVariable(string fsmKey, string variableName, string variableType, string stringValue)
    {
        string? previousValue = GetCurrentVariableValue(fsmKey, variableName);

        var ov = new VariableOverride { VariableType = variableType, Name = variableName, StringValue = stringValue };
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            ApplyVariableOverride(fsmKey, fsm, ov);
        }

        if (previousValue != null)
        {
            PushUndo(fsmKey, () => SetVariable(fsmKey, variableName, variableType, previousValue));
        }
    }

    // Same shape as SetVariable, for one field on a specific state's action instead of a whole variable.
    public void SetActionField(string fsmKey, string stateName, int actionIndex, string expectedActionTypeName, string fieldName, string stringValue)
    {
        string? previousValue = GetCurrentActionFieldValue(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName);

        var ov = new ActionFieldOverride
        {
            StateName = stateName,
            ActionIndex = actionIndex,
            ExpectedActionTypeName = expectedActionTypeName,
            FieldName = fieldName,
            StringValue = stringValue,
        };
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            ApplyActionFieldOverride(fsmKey, fsm, ov);
        }

        if (previousValue != null)
        {
            PushUndo(fsmKey, () => SetActionField(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, previousValue));
        }
    }

    // Same shape as SetActionField, for the action's own Enabled flag rather than one of its reflected
    // fields - the graph overlay/Actions-tab entry point for "toggle this action on/off" without
    // disabling the whole state (see DisableState for the coarser, whole-state neutering path).
    public void SetActionEnabled(string fsmKey, string stateName, int actionIndex, string expectedActionTypeName, bool enabled)
    {
        bool? previousValue = GetCurrentActionEnabledValue(fsmKey, stateName, actionIndex, expectedActionTypeName);

        var ov = new ActionEnabledOverride
        {
            StateName = stateName,
            ActionIndex = actionIndex,
            ExpectedActionTypeName = expectedActionTypeName,
            Enabled = enabled,
        };
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            ApplyActionEnabledOverride(fsmKey, fsm, ov);
        }

        if (previousValue.HasValue)
        {
            bool previous = previousValue.Value;
            PushUndo(fsmKey, () => SetActionEnabled(fsmKey, stateName, actionIndex, expectedActionTypeName, previous));
        }
    }

    // Moves the action currently at fromIndex to sit at toIndex within stateName, shifting every action
    // in between by one - the Actions tab's drag-to-reorder gesture's commit step (FsmActiveStatePanel's
    // own live drag preview never touches FsmEditManager until the drop). Unlike SetVariable/
    // SetActionField/SetActionEnabled this has no meaningful "previous value" to read back; a list move
    // is its own inverse when replayed with the two indices swapped, so undo just replays that. Requires
    // at least one live instance to read the state's current action count from - the Actions tab that
    // calls this only ever shows actions for an FSM that's currently live, so there's nothing meaningful
    // to record for a key with none.
    //
    // Used to reassign state.Actions directly to a reordered array on every live instance, unconditionally
    // - that fought PlayMaker's own FsmState.activeActionIndex (a raw int the engine's ActivateActions
    // keeps across frames while a state is active - decompiled source: .claude/agent-context/silksong/
    // Playmaker/decompiled/HutongGames.PlayMaker/FsmState.cs), causing both a silent revert to original
    // order and an outright crash under Save. Now this only ever records the reorder itself (an
    // ActionReorder, same as before) and hands off to RebuildLiveStateActions - the same safe, deferred
    // apply path AddAction/RemoveAction already use (see RebuildStateActionsSafely), which folds the
    // reorder into RebuildStateActions' own replay instead of writing state.Actions out from under a
    // currently-active state. OriginalIndices now indexes into that replay's post-structural-op "current"
    // list rather than the raw pristine array, so a reorder composes correctly with any AddAction/
    // RemoveAction already applied to the same state - see RebuildStateActions' own comment.
    //
    // Returns true if the move is recorded but not yet visible on the live action array because the state
    // is mid-run (see RebuildLiveStateActions) - the Actions tab uses that to tell the user the reorder is
    // waiting on the state rather than letting it look like the drag was simply ignored.
    public bool MoveAction(string fsmKey, string stateName, int fromIndex, int toIndex)
    {
        Fsm? sample = GetLiveInstances(fsmKey).FirstOrDefault();
        FsmState? state = sample != null ? sample.GetState(stateName) : null;
        if (state == null)
        {
            return false;
        }

        int count = state.Actions.Length;
        if (count == 0)
        {
            return false;
        }

        fromIndex = Mathf.Clamp(fromIndex, 0, count - 1);
        toIndex = Mathf.Clamp(toIndex, 0, count - 1);
        if (fromIndex == toIndex)
        {
            return false;
        }

        // Every other override addressing an action in this state by ActionIndex (field/enabled overrides,
        // neutered-action bookkeeping) needs to move along with the action it targets - otherwise a later
        // Reset/apply would silently land on whichever action now sits at that index instead of the one it
        // was originally recorded against.
        RemapActionIndicesForMove(fsmKey, stateName, fromIndex, toIndex);

        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        ActionReorder? existingReorder = active.ActionReorders.Find(r => r.StateName == stateName);
        List<int> order = existingReorder != null
            ? new List<int>(existingReorder.OriginalIndices)
            : Enumerable.Range(0, count).ToList();

        int moved = order[fromIndex];
        order.RemoveAt(fromIndex);
        order.Insert(toIndex, moved);

        active.ActionReorders.RemoveAll(r => r.StateName == stateName);

        // A move back to identity order (e.g. undo, or manually dragging an action back where it started)
        // drops the reorder entry entirely rather than keeping a no-op one around - same convention as
        // every other ad-hoc override collapsing back to "no edit" (see PruneActiveEditSetIfEmpty's own
        // comment).
        bool isIdentity = true;
        for (int i = 0; i < order.Count; i++)
        {
            if (order[i] != i)
            {
                isIdentity = false;
                break;
            }
        }

        if (!isIdentity)
        {
            active.ActionReorders.Add(new ActionReorder { StateName = stateName, OriginalIndices = order });
        }

        bool deferred = RebuildLiveStateActions(fsmKey, stateName);
        PruneActiveEditSetIfEmpty(fsmKey);
        PushUndo(fsmKey, () => MoveAction(fsmKey, stateName, toIndex, fromIndex));
        return deferred;
    }

    // Every currently loaded, concrete, constructible FsmStateAction type - backs the Actions tab's "Add
    // New Action" search box. DisplayName is what to show/filter against; TypeName is what to pass back
    // into AddAction (and is what ends up serialized on ActionStructureOp.ActionTypeName).
    public List<(string DisplayName, string TypeName)> GetAvailableActionTypes() =>
        FsmActionTypeCatalog.GetAvailableActionTypes()
            .Select(entry => (entry.DisplayName, entry.FullName))
            .ToList();

    // Inserts a brand-new actionTypeName instance into stateName's action list at index (current-array
    // space, i.e. after every earlier ActionStructureOp for this state has already applied) on every live
    // instance sharing fsmKey. Unlike MoveAction above, this is NOT applied by reassigning state.Actions
    // to an arbitrary permutation - see RebuildStateActions for how add/remove instead replay an
    // append-only op history onto the pristine action order, and RebuildStateActionsSafely for why the
    // actual array swap is deferred rather than immediate when stateName is the instance's current active
    // state (the same activeActionIndex hazard MoveAction's own comment documents, just avoided instead
    // of accepted).
    // Returns true if the insert is recorded but deferred, same meaning as MoveAction's own return.
    public bool AddAction(string fsmKey, string stateName, int index, string actionTypeName)
    {
        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        RemapActionIndicesForInsert(active, stateName, index);
        active.ActionStructureOps.Add(new ActionStructureOp
        {
            StateName = stateName,
            IsInsert = true,
            Index = index,
            ActionTypeName = actionTypeName,
        });

        bool deferred = RebuildLiveStateActions(fsmKey, stateName);
        PushUndo(fsmKey, () => UndoLastActionStructureOp(fsmKey, stateName));
        return deferred;
    }

    // Removes the action at index (current-array space) from stateName's action list - either an
    // original action or one AddAction previously inserted. expectedActionTypeName guards against
    // removing the wrong action if indices have drifted since the caller last read them, same convention
    // as ActionFieldOverride/ActionEnabledOverride.
    // Returns true if the removal is recorded but deferred, same meaning as MoveAction's own return.
    public bool RemoveAction(string fsmKey, string stateName, int index, string expectedActionTypeName)
    {
        Fsm? sample = GetLiveInstances(fsmKey).FirstOrDefault();
        FsmState? sampleState = sample != null ? sample.GetState(stateName) : null;
        if (sampleState == null || index < 0 || index >= sampleState.Actions.Length
            || sampleState.Actions[index].GetType().Name != expectedActionTypeName)
        {
            // Logged rather than silently dropped: from the user's side this is a delete button that did
            // nothing, and the only way it can happen is a genuine drift between what the panel last drew
            // and the live array (a pending deferred rebuild, or the FSM going away mid-click).
            _logger.LogWarning($"[FsmMaster] No '{expectedActionTypeName}' action at index {index} of state '{stateName}' on fsm key '{fsmKey}'; nothing removed.");
            return false;
        }

        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        RemapActionIndicesForRemove(active, stateName, index);
        active.ActionStructureOps.Add(new ActionStructureOp
        {
            StateName = stateName,
            IsInsert = false,
            Index = index,
            ExpectedActionTypeName = expectedActionTypeName,
        });

        bool deferred = RebuildLiveStateActions(fsmKey, stateName);
        PushUndo(fsmKey, () => UndoLastActionStructureOp(fsmKey, stateName));
        return deferred;
    }

    // Both AddAction's and RemoveAction's undo reduce to the same operation: drop the most recent
    // ActionStructureOp recorded for stateName (the LIFO undo stack guarantees it's the one this closure
    // was pushed for - nothing else could have inserted a later same-state entry ahead of it) and rebuild
    // every live instance from what remains. A removed original's fields come back intact this way,
    // rebuilt straight from the pristine clone - no need to hand-reconstruct them; an inserted action just
    // stops existing again. The index shift each forward op applied to any co-located field/enabled
    // override gets un-shifted the same way, with roles swapped (undoing an insert shifts back down like a
    // remove would; undoing a remove shifts back up like an insert would) - see RemapActionIndicesForInsert/
    // RemapActionIndicesForRemove. One known, accepted gap: undoing a RemoveAction of an original action
    // that itself had a field/enabled override recorded won't bring that override back (it was dropped, not
    // remembered, when the removal first ran) - the action's fields still come back correct (pristine), just
    // not any edit that had been layered on top of it before it was removed.
    private void UndoLastActionStructureOp(string fsmKey, string stateName)
    {
        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        int foundAt = -1;
        for (int i = active.ActionStructureOps.Count - 1; i >= 0; i--)
        {
            if (active.ActionStructureOps[i].StateName == stateName)
            {
                foundAt = i;
                break;
            }
        }

        if (foundAt < 0)
        {
            return;
        }

        ActionStructureOp op = active.ActionStructureOps[foundAt];
        active.ActionStructureOps.RemoveAt(foundAt);

        if (op.IsInsert)
        {
            RemapActionIndicesForRemove(active, stateName, op.Index);
        }
        else
        {
            RemapActionIndicesForInsert(active, stateName, op.Index);
        }

        PruneActiveEditSetIfEmpty(fsmKey);
        RebuildLiveStateActions(fsmKey, stateName);
    }

    // Returns true if at least one live instance couldn't apply the edit yet and is now waiting for that
    // state to be left (see RebuildStateActionsSafely) - the edit is recorded either way, but the live
    // action array, and so anything the UI reads back off it, won't reflect it until then. Callers use
    // this to tell the user why the list they're looking at didn't change.
    private bool RebuildLiveStateActions(string fsmKey, string stateName)
    {
        bool deferred = false;
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            FsmState? state = fsm.GetState(stateName);
            if (state != null)
            {
                deferred |= RebuildStateActionsSafely(fsmKey, fsm, stateName, state);
            }
        }

        return deferred;
    }

    // Shifts the recorded ActionIndex of every ActionFieldOverride/ActionEnabledOverride addressing
    // stateName in the ACTIVE (current-array-space) edit set up by one, for every index >= insertIndex -
    // the AddAction/RemoveAction counterpart to RemapActionIndicesForMove, below. Deliberately doesn't
    // touch snapshot.OriginalValues.*/NeuteredActionIndices the way RemapActionIndicesForMove does for
    // ActionReorder's own reasons - those address the PRISTINE array a Reset restores to (RestoreSnapshot
    // reassigns state.Actions straight from OriginalActionOrders), which a structural insert/remove never
    // touches (see RebuildStateActions), so they stay correct unshifted.
    private static void RemapActionIndicesForInsert(FsmEditSet active, string stateName, int insertIndex)
    {
        foreach (ActionFieldOverride ov in active.ActionFieldOverrides)
        {
            if (ov.StateName == stateName && ov.ActionIndex >= insertIndex)
            {
                ov.ActionIndex++;
            }
        }

        foreach (ActionFieldBinding ov in active.ActionFieldBindings)
        {
            if (ov.StateName == stateName && ov.ActionIndex >= insertIndex)
            {
                ov.ActionIndex++;
            }
        }

        foreach (ActionEnabledOverride ov in active.ActionEnabledOverrides)
        {
            if (ov.StateName == stateName && ov.ActionIndex >= insertIndex)
            {
                ov.ActionIndex++;
            }
        }
    }

    // The remove-side counterpart - shifts every index > removeIndex down by one, and drops any override
    // that addressed removeIndex itself (its target no longer exists).
    private static void RemapActionIndicesForRemove(FsmEditSet active, string stateName, int removeIndex)
    {
        active.ActionFieldOverrides.RemoveAll(ov => ov.StateName == stateName && ov.ActionIndex == removeIndex);
        active.ActionFieldBindings.RemoveAll(ov => ov.StateName == stateName && ov.ActionIndex == removeIndex);
        active.ActionEnabledOverrides.RemoveAll(ov => ov.StateName == stateName && ov.ActionIndex == removeIndex);

        foreach (ActionFieldOverride ov in active.ActionFieldOverrides)
        {
            if (ov.StateName == stateName && ov.ActionIndex > removeIndex)
            {
                ov.ActionIndex--;
            }
        }

        foreach (ActionFieldBinding ov in active.ActionFieldBindings)
        {
            if (ov.StateName == stateName && ov.ActionIndex > removeIndex)
            {
                ov.ActionIndex--;
            }
        }

        foreach (ActionEnabledOverride ov in active.ActionEnabledOverrides)
        {
            if (ov.StateName == stateName && ov.ActionIndex > removeIndex)
            {
                ov.ActionIndex--;
            }
        }
    }

    // Rebuilds stateName's live action array on one instance by cloning the pristine order (see
    // GetOrCaptureOriginalActionOrder), replaying every ActionStructureOp recorded for this state in
    // order, then applying any recorded ActionReorder on top - never by reassigning state.Actions
    // straight to caller-picked objects, so callers only ever reach this through RebuildStateActionsSafely,
    // which defers the actual `state.Actions =` swap below until stateName isn't the instance's current
    // active state (see that method's own comment for why - this is the same activeActionIndex hazard
    // MoveAction's own comment documents). Newly inserted actions are constructed fresh every rebuild, so
    // any ActionFieldOverride/ActionEnabledOverride already recorded against one has to be reapplied
    // immediately after, or it'd revert to Reset() defaults - both are idempotent, so replaying them again
    // for actions that weren't freshly recreated is harmless.
    private void RebuildStateActions(string fsmKey, Fsm fsm, string stateName, FsmState state)
    {
        FsmStateAction[] pristine = GetOrCaptureOriginalActionOrder(fsmKey, fsm, stateName, state);
        var current = new List<FsmStateAction>(pristine);
        var newlyCreated = new List<FsmStateAction>();

        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        foreach (ActionStructureOp op in active.ActionStructureOps)
        {
            if (op.StateName != stateName)
            {
                continue;
            }

            if (op.IsInsert)
            {
                FsmStateAction? action = FsmActionTypeCatalog.TryCreateAction(op.ActionTypeName);
                if (action == null)
                {
                    _logger.LogWarning($"[FsmMaster] Could not construct action type '{op.ActionTypeName}' for state '{stateName}' on fsm '{fsm.Name}'; skipping.");
                    continue;
                }

                int insertAt = Mathf.Clamp(op.Index, 0, current.Count);
                current.Insert(insertAt, action);
                newlyCreated.Add(action);
            }
            else if (op.Index >= 0 && op.Index < current.Count)
            {
                current.RemoveAt(op.Index);
            }
        }

        // OriginalIndices addresses this SAME post-structural-op list (MoveAction reads its starting
        // `count` from the live, already-rebuilt action array), not the raw pristine array from above - a
        // reorder recorded before a later AddAction/RemoveAction on the same state would only stay
        // internally consistent if both were computed against the same space, and current-array space is
        // what the Actions tab's drag-to-reorder gesture actually shows the user.
        ActionReorder? reorder = active.ActionReorders.Find(r => r.StateName == stateName);
        if (reorder != null)
        {
            if (reorder.OriginalIndices.Count == current.Count)
            {
                var reordered = new List<FsmStateAction>(current.Count);
                foreach (int index in reorder.OriginalIndices)
                {
                    reordered.Add(current[index]);
                }

                current = reordered;
            }
            else
            {
                _logger.LogWarning($"[FsmMaster] Action reorder for state '{stateName}' on fsm '{fsm.Name}' expects {reorder.OriginalIndices.Count} action(s) but found {current.Count}; skipping.");
            }
        }

        state.Actions = current.ToArray();
        foreach (FsmStateAction action in newlyCreated)
        {
            action.Init(state);
        }

        // A state that's mid-run keeps its own list of actions still executing (FsmState.ActiveActions),
        // held as direct object references and iterated by OnUpdate/OnEvent/OnGUI independently of the
        // array just swapped in - so an action removed by this rebuild would otherwise keep running for
        // the rest of the state's visit despite no longer existing in it. Dropping it here is equivalent
        // to it having finished: the state's own CheckAllActionsFinished sees the shorter list on its
        // next tick and finishes normally if nothing else is still blocking. Newly inserted actions are
        // deliberately NOT entered mid-visit - they start participating the next time the state is
        // entered, matching how PlayMaker itself only ever runs an action from OnEnter/ActivateActions.
        if (state.Active)
        {
            for (int i = state.ActiveActions.Count - 1; i >= 0; i--)
            {
                if (Array.IndexOf(state.Actions, state.ActiveActions[i]) < 0)
                {
                    state.ActiveActions.RemoveAt(i);
                }
            }
        }

        // Snapshotted before iterating, not enumerated live - ApplyActionEnabledOverride (and, in
        // principle, ApplyActionFieldOverride) mutates this exact active edit set's own override lists via
        // RemoveAll+Add as part of its own "drop the edit once dialed back to pristine" bookkeeping, which
        // throws InvalidOperationException on a live foreach the moment it runs. Same reasoning as
        // ApplyEditSet's own top-of-method snapshotting.
        foreach (ActionFieldOverride ov in active.ActionFieldOverrides.ToArray())
        {
            if (ov.StateName == stateName)
            {
                ApplyActionFieldOverride(fsmKey, fsm, ov);
            }
        }

        foreach (ActionEnabledOverride ov in active.ActionEnabledOverrides.ToArray())
        {
            if (ov.StateName == stateName)
            {
                ApplyActionEnabledOverride(fsmKey, fsm, ov);
            }
        }

        BumpActionDataRevision(fsmKey, stateName);
        BumpEditGeneration();
    }

    // Guards RebuildStateActions against the activeActionIndex hazard MoveAction's own comment documents,
    // but only where that hazard is real. FsmState's per-frame runner iterates its own ActiveActions list
    // of live object references (OnUpdate/OnEvent/OnGUI/OnExit) and never indexes back into the Actions
    // array; activeActionIndex is only ever dereferenced against that array for a SEQUENCE state, which
    // resumes at Actions[activeActionIndex] as each action finishes (decompiled source:
    // .claude/agent-context/silksong/Playmaker/decompiled/HutongGames.PlayMaker/FsmState.cs -
    // CheckAllActionsFinished/ActivateActions). So the swap is safe to do immediately for any state
    // that isn't both active right now and a sequence - which is the overwhelmingly common case, and
    // notably the case the Actions tab is normally showing, since a user editing a state usually has
    // that state selected precisely because it's the one currently running. Deferring it there made
    // every add/delete/reorder on the running state look like it had done nothing at all.
    //
    // For the genuine active-sequence case the swap still waits for a one-shot "this instance changed
    // state" signal (same per-TFM source FsmActiveStateTracker uses) and rebuilds once stateName is no
    // longer the live cursor's target. The edit itself is already recorded either way, so the UI's own
    // re-read of the live array (FsmDataCollector.RefreshStateActions) just keeps showing the old list
    // until the state is next left - accepted, and far rarer than the case above.
    //
    // Returns true when the rebuild had to be deferred, so the caller can report the wait rather than
    // leave the user looking at an unchanged action list with no explanation.
    private bool RebuildStateActionsSafely(string fsmKey, Fsm fsm, string stateName, FsmState state)
    {
        if (fsm.ActiveStateName != stateName || !state.IsSequence)
        {
            RebuildStateActions(fsmKey, fsm, stateName, state);
            return false;
        }

        _logger.LogInfo($"[FsmMaster] WAITING ON STATE EXIT: '{stateName}' on fsm '{fsm.Name}' is an active sequence state; "
            + "its action-list rebuild is recorded and will apply the next time that state is left.");

        if (_pendingActionRebuilds.TryGetValue(fsm, out PendingActionRebuild? existing))
        {
            // Already waiting for this instance to leave some state - RebuildStateActions itself always
            // re-reads the active edit set fresh when it finally runs, so a second deferred edit queued
            // for the same state before the first fires just rides along; a deferred edit for a
            // *different* state needs its own wait, since the state that eventually changes might not be
            // the one that unblocks it.
            if (existing.StateName == stateName)
            {
                return true;
            }

            UnsubscribePendingRebuild(fsm);
        }

        var pending = new PendingActionRebuild { StateName = stateName };

        void OnStateEntered()
        {
            UnsubscribePendingRebuild(fsm);
            FsmState? currentState = fsm.GetState(stateName);
            if (currentState != null)
            {
                RebuildStateActionsSafely(fsmKey, fsm, stateName, currentState);
            }
        }

#if NET35 || NET472
        pending.BridgeHandler = (changedFsm, _) =>
        {
            if (ReferenceEquals(changedFsm, fsm))
            {
                OnStateEntered();
            }
        };
        FsmStateChangeBridge.StateEntered += pending.BridgeHandler;
#else
        pending.Handler = _ => OnStateEntered();
        fsm.StateChanged += pending.Handler;
#endif
        _pendingActionRebuilds[fsm] = pending;
        return true;
    }

    private void UnsubscribePendingRebuild(Fsm fsm)
    {
        if (!_pendingActionRebuilds.TryGetValue(fsm, out PendingActionRebuild? pending))
        {
            return;
        }

#if NET35 || NET472
        FsmStateChangeBridge.StateEntered -= pending.BridgeHandler;
#else
        fsm.StateChanged -= pending.Handler;
#endif
        _pendingActionRebuilds.Remove(fsm);
    }

    // Same shape as SetVariable, for one element of an Array-typed variable - see
    // ApplyVariableArrayElementOverride and SupportedArrayElementTypes for what's actually editable.
    public void SetVariableArrayElement(string fsmKey, string variableName, int arrayIndex, string elementStringValue)
    {
        string? previousValue = GetCurrentVariableArrayElementValue(fsmKey, variableName, arrayIndex);

        var ov = new VariableOverride
        {
            VariableType = VariableType.Array.ToString(),
            Name = variableName,
            ArrayIndex = arrayIndex,
            StringValue = elementStringValue,
        };
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            ApplyVariableOverride(fsmKey, fsm, ov);
        }

        if (previousValue != null)
        {
            PushUndo(fsmKey, () => SetVariableArrayElement(fsmKey, variableName, arrayIndex, previousValue));
        }
    }

    // Same shape as SetActionField, for one element of a Fsm<Type>[]-typed field.
    public void SetActionFieldArrayElement(string fsmKey, string stateName, int actionIndex, string expectedActionTypeName, string fieldName, int arrayIndex, string elementStringValue)
    {
        string? previousValue = GetCurrentActionFieldArrayElementValue(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, arrayIndex);

        var ov = new ActionFieldOverride
        {
            StateName = stateName,
            ActionIndex = actionIndex,
            ExpectedActionTypeName = expectedActionTypeName,
            FieldName = fieldName,
            ArrayIndex = arrayIndex,
            StringValue = elementStringValue,
        };
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            ApplyActionFieldOverride(fsmKey, fsm, ov);
        }

        if (previousValue != null)
        {
            PushUndo(fsmKey, () => SetActionFieldArrayElement(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, arrayIndex, previousValue));
        }
    }

    // ---- Undo-capture lookups ----
    // Read the current live value the same way the edit path itself does (FormatNamedVariable/
    // FormatArrayElement/TryFormatValue), so the value handed to PushUndo round-trips through the same
    // parser the forward edit used. Return null (skip pushing undo) rather than guessing when nothing
    // live matches - e.g. the field/variable was never found, matching how the edit methods above already
    // no-op with a warning in that case.

    private string? GetCurrentVariableValue(string fsmKey, string variableName)
    {
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            NamedVariable? variable = fsm.Variables.FindVariable(variableName);
            if (variable != null && SupportedVariableTypes.Contains(variable.VariableType))
            {
                return FormatNamedVariable(variable);
            }
        }

        return null;
    }

    private string? GetCurrentVariableArrayElementValue(string fsmKey, string variableName, int arrayIndex)
    {
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            if (fsm.Variables.FindVariable(variableName) is FsmArray array && arrayIndex < array.Length)
            {
                return FormatArrayElement(array.ElementType, array.Get(arrayIndex));
            }
        }

        return null;
    }

    private string? GetCurrentActionFieldValue(string fsmKey, string stateName, int actionIndex, string expectedActionTypeName, string fieldName)
    {
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            if (!TryFindActionField(fsm, stateName, actionIndex, expectedActionTypeName, fieldName, out FsmStateAction? action, out FieldInfo? field))
            {
                continue;
            }

            // An event field's own "current value" is the name of the event it holds (empty for none) -
            // read the same way the edit path writes it, so undo replays a name rather than nothing.
            if (IsEventSlot(field.FieldType))
            {
                return FsmDataCollector.DescribeEventName(field.GetValue(action));
            }

            // Slot-aware for the same reason ApplyActionFieldOverride is: a plain GameObject field holding
            // nothing still has an address ("") to undo back to.
            if (TryFormatSlotValue(field.FieldType, field.GetValue(action), out string formatted))
            {
                return formatted;
            }
        }

        return null;
    }

    private string? GetCurrentActionFieldArrayElementValue(string fsmKey, string stateName, int actionIndex, string expectedActionTypeName, string fieldName, int arrayIndex)
    {
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            if (!TryFindActionField(fsm, stateName, actionIndex, expectedActionTypeName, fieldName, out FsmStateAction? action, out FieldInfo? field)
                || field.GetValue(action) is not Array array
                || arrayIndex >= array.Length)
            {
                continue;
            }

            // See GetCurrentActionFieldValue's matching branch.
            if (array.GetType().GetElementType() is { } elementType && IsEventSlot(elementType))
            {
                return FsmDataCollector.DescribeEventName(array.GetValue(arrayIndex));
            }

            if (TryFormatValue(array.GetValue(arrayIndex), out string formatted))
            {
                return formatted;
            }
        }

        return null;
    }

    private bool? GetCurrentActionEnabledValue(string fsmKey, string stateName, int actionIndex, string expectedActionTypeName)
    {
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            if (TryFindAction(fsm, stateName, actionIndex, expectedActionTypeName, out FsmStateAction? action))
            {
                return action.Enabled;
            }
        }

        return null;
    }

    // Looks up the action at (stateName, actionIndex), failing if the action's runtime type no longer
    // matches expectedActionTypeName (the FSM was edited since the override was recorded) - the
    // field-free half of TryFindActionField, for edits that target the action itself (Enabled) rather
    // than one of its reflected fields.
    private static bool TryFindAction(Fsm fsm, string stateName, int actionIndex, string expectedActionTypeName,
        [NotNullWhen(true)] out FsmStateAction? action)
    {
        action = null;

        FsmState? state = fsm.GetState(stateName);
        if (state == null || actionIndex < 0 || actionIndex >= state.Actions.Length)
        {
            return false;
        }

        FsmStateAction candidate = state.Actions[actionIndex];
        if (candidate.GetType().Name != expectedActionTypeName)
        {
            return false;
        }

        action = candidate;
        return true;
    }

    // Looks up the action at (stateName, actionIndex) and the named field on it, failing if the action's
    // runtime type no longer matches expectedActionTypeName (the FSM was edited since the override was
    // recorded) or the field doesn't exist.
    private static bool TryFindActionField(Fsm fsm, string stateName, int actionIndex, string expectedActionTypeName, string fieldName,
        [NotNullWhen(true)] out FsmStateAction? action, [NotNullWhen(true)] out FieldInfo? field)
    {
        action = null;
        field = null;

        FsmState? state = fsm.GetState(stateName);
        if (state == null || actionIndex < 0 || actionIndex >= state.Actions.Length)
        {
            return false;
        }

        FsmStateAction candidate = state.Actions[actionIndex];
        if (candidate.GetType().Name != expectedActionTypeName)
        {
            return false;
        }

        FieldInfo? candidateField = candidate.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (candidateField == null)
        {
            return false;
        }

        action = candidate;
        field = candidateField;
        return true;
    }

    // ---- Variables ----

    // Applies one variable override to a single live Fsm instance: captures the pristine value on first
    // touch, assigns the new value, and records the override in that instance's active edit set.
    public void ApplyVariableOverride(string fsmKey, Fsm fsm, VariableOverride ov)
    {
        NamedVariable? variable = fsm.Variables.FindVariable(ov.Name);
        if (variable == null)
        {
            _logger.LogWarning($"[FsmMaster] Variable '{ov.Name}' not found on fsm '{fsm.Name}'; skipping.");
            return;
        }

        if (ov.ArrayIndex >= 0)
        {
            ApplyVariableArrayElementOverride(fsmKey, fsm, variable, ov);
            return;
        }

        if (!SupportedVariableTypes.Contains(variable.VariableType))
        {
            _logger.LogWarning($"[FsmMaster] Variable '{ov.Name}' on fsm '{fsm.Name}' has unsupported type '{variable.VariableType}' (object/array-reference variables are out of scope for this pass); skipping.");
            return;
        }

        if (variable.VariableType.ToString() != ov.VariableType)
        {
            _logger.LogWarning($"[FsmMaster] Variable '{ov.Name}' on fsm '{fsm.Name}' is now type '{variable.VariableType}', expected '{ov.VariableType}'; skipping.");
            return;
        }

        FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);
        VariableOverride? pristineEntry = snapshot.OriginalValues.VariableOverrides.Find(v => v.Name == ov.Name && v.ArrayIndex == -1);
        if (pristineEntry == null)
        {
            pristineEntry = new VariableOverride
            {
                VariableType = variable.VariableType.ToString(),
                Name = ov.Name,
                StringValue = FormatNamedVariable(variable),
            };
            snapshot.OriginalValues.VariableOverrides.Add(pristineEntry);
        }

        AssignNamedVariable(variable, ov.StringValue);

        // Re-read the live value through the same canonical formatter the pristine snapshot was captured
        // with (rather than string-comparing ov.StringValue directly), since a user-typed value can differ
        // textually from FormatNamedVariable's output (e.g. "1.0" vs "1") while still being the same value.
        // If the edit now matches pristine, drop it from the active set instead of recording it, so manually
        // dialing a variable back to its original value clears the "Fsm Edits Active" indicator and the
        // saved edit set the same way the Reset button does.
        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        active.VariableOverrides.RemoveAll(v => v.Name == ov.Name && v.ArrayIndex == -1);
        string formattedAfter = FormatNamedVariable(variable);

        // Same case ApplyActionFieldOverride spells out for an object-holding action field: an address naming
        // nothing loaded here leaves the variable pointing where it did, which the comparison below would read
        // as a no-op and drop - quietly losing the edit from a preset loaded in the wrong room the moment that
        // preset was saved again. Keep it recorded so it applies on the next visit to the room it names.
        bool unresolvedObject = variable.VariableType == VariableType.GameObject && formattedAfter != ov.StringValue;

        if (unresolvedObject || formattedAfter != pristineEntry.StringValue)
        {
            active.VariableOverrides.Add(ov);
        }

        PruneActiveEditSetIfEmpty(fsmKey);
        BumpEditGeneration();
    }

    // ---- Added variables ----

    // The variable types the Variables tab can declare from a type choice alone. Narrower than
    // SupportedVariableTypes: an Enum variable needs a backing enum type and an Array one an element type,
    // neither of which a type name on its own supplies, and an Object/Material/Texture one needs a value
    // there's nowhere to pick from - see PlayMakerFsmOps.AddVariable. A GameObject one belongs here even
    // though it also starts without a value: it starts as "no object", which is a real value for that type
    // (the same one a cleared reference has), and the row it gets offers a choice of every loaded object.
    private static readonly VariableType[] AddableVariableTypes =
    {
        VariableType.Float, VariableType.Int, VariableType.Bool, VariableType.String,
        VariableType.Vector2, VariableType.Vector3, VariableType.Rect, VariableType.Quaternion,
        VariableType.Color, VariableType.GameObject,
    };

    // Matched by name rather than parsed with Enum.TryParse, which net35 doesn't have - the type tag every
    // edit record carries is a VariableType.ToString() either way (see VariableOverride.VariableType).
    private static bool TryResolveAddableVariableType(string variableTypeName, out VariableType type)
    {
        foreach (VariableType candidate in AddableVariableTypes)
        {
            if (candidate.ToString() == variableTypeName)
            {
                type = candidate;
                return true;
            }
        }

        type = VariableType.Unknown;
        return false;
    }

    internal static bool IsAddableVariableType(string variableTypeName) =>
        TryResolveAddableVariableType(variableTypeName, out _);

    // (display, value) pairs for the Variables tab's own type picker, in the order declared above rather
    // than sorted - the simple scalar types people reach for most come first that way.
    public List<(string DisplayName, string Value)> GetAddableVariableTypes()
    {
        var result = new List<(string DisplayName, string Value)>();
        foreach (VariableType type in AddableVariableTypes)
        {
            string name = type.ToString();
            result.Add((name, name));
        }

        return result;
    }

    // Whether this variable is one FsmMaster declared itself, which is what decides whether the Variables
    // tab offers to rename or delete it - an original variable has neither, since there'd be nothing to put
    // back on reset.
    public bool IsAddedVariable(string fsmKey, string variableName) =>
        GetActiveEditSet(fsmKey)?.VariableAdditions.Exists(v => v.Name == variableName) == true;

    // A name for a variable the user asked for by type alone (the "+" on a type block's own header), free on
    // whichever FSM fsmKey names. Counts up rather than reusing a gap, so adding three in a row reads in the
    // order they were made.
    public string MakeAddedVariableName(string fsmKey, string variableTypeName)
    {
        string baseName = $"New{variableTypeName}";
        Fsm? sample = GetLiveInstances(fsmKey).FirstOrDefault();
        if (sample == null)
        {
            return baseName;
        }

        string candidate = baseName;
        int suffix = 2;
        while (sample.Variables.FindVariable(candidate) != null)
        {
            candidate = baseName + suffix.ToString(CultureInfo.InvariantCulture);
            suffix++;
        }

        return candidate;
    }

    // Declares a new variable on every live instance sharing fsmKey - the Variables tab's add box and
    // per-type "+" entry point. Rejected (and reported, so the tab can say why) rather than silently
    // no-oped when the name is blank or taken, or the type isn't one that can be built from a type choice:
    // a name collision would leave two variables PlayMaker's own lookup can't tell apart.
    public bool AddVariable(string fsmKey, string variableTypeName, string variableName, out string failureReason)
    {
        variableName = variableName.Trim();
        if (variableName.Length == 0)
        {
            failureReason = "Variable name is empty";
            return false;
        }

        if (!TryResolveAddableVariableType(variableTypeName, out VariableType type))
        {
            failureReason = $"Can't add a '{variableTypeName}' variable";
            return false;
        }

        Fsm? sample = GetLiveInstances(fsmKey).FirstOrDefault();
        if (sample == null)
        {
            failureReason = "FSM is not live in this scene";
            return false;
        }

        if (sample.Variables.FindVariable(variableName) != null)
        {
            failureReason = $"'{variableName}' already exists here";
            return false;
        }

        var addition = new VariableAddition { VariableType = type.ToString(), Name = variableName };
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            ApplyVariableAddition(fsmKey, fsm, addition);
        }

        PushUndo(fsmKey, () => RemoveVariable(fsmKey, variableName));
        failureReason = "";
        return true;
    }

    // Applies one variable addition to a single live Fsm instance. An addition already present on this
    // instance (a saved set loaded over the same edit made by hand) is left alone rather than declared a
    // second time under the same name, which PlayMaker's own name lookup couldn't tell apart.
    public void ApplyVariableAddition(string fsmKey, Fsm fsm, VariableAddition addition)
    {
        if (string.IsNullOrEmpty(addition.Name))
        {
            return;
        }

        if (!TryResolveAddableVariableType(addition.VariableType, out VariableType type))
        {
            _logger.LogWarning($"[FsmMaster] Variable '{addition.Name}' has unsupported added type '{addition.VariableType}' on fsm '{fsm.Name}'; skipping.");
            return;
        }

        FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);
        bool alreadyAddedByUs = snapshot.AddedVariables.Contains(addition.Name);
        NamedVariable? existing = fsm.Variables.FindVariable(addition.Name);

        // A saved set naming a variable this FSM declares on its own (an FSM that gained one since the set
        // was saved, or a set loaded onto the wrong FSM) must not be recorded as ours - reset deletes
        // everything in AddedVariables outright, which would take the FSM's own variable with it.
        if (existing != null && !alreadyAddedByUs)
        {
            _logger.LogWarning($"[FsmMaster] Fsm '{fsm.Name}' already declares a variable named '{addition.Name}'; skipping that addition.");
            return;
        }

        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        active.VariableAdditions.RemoveAll(v => v.Name == addition.Name);
        active.VariableAdditions.Add(addition);

        if (!alreadyAddedByUs)
        {
            snapshot.AddedVariables.Add(addition.Name);
        }

        if (existing == null && fsm.AddVariable(type, addition.Name) == null)
        {
            _logger.LogWarning($"[FsmMaster] Failed to declare '{addition.VariableType}' variable '{addition.Name}' on fsm '{fsm.Name}'.");
            return;
        }

        BumpEditGeneration();
    }

    // Deletes a variable AddVariable added, on every live instance sharing fsmKey. Only ever removes
    // FsmMaster's own additions - a variable the FSM shipped with has no delete path at all, since there
    // would be no way to put it (or anything reading it) back.
    public void RemoveVariable(string fsmKey, string variableName)
    {
        FsmEditSet? active = GetActiveEditSet(fsmKey);
        VariableAddition? addition = active?.VariableAdditions.Find(v => v.Name == variableName);
        if (active == null || addition == null)
        {
            _logger.LogWarning($"[FsmMaster] Variable '{variableName}' wasn't added by FsmMaster on fsm key '{fsmKey}'; nothing removed.");
            return;
        }

        // Any action field pointed at this variable has to stop reading it first, and over a copy of the
        // list since dropping a reference rewrites it (see ApplyActionFieldBinding). Dropping the reference
        // leaves that field holding the value it was last showing; deleting the variable out from under it
        // instead would leave the field reading an object the FSM no longer declares, invisibly.
        foreach (ActionFieldBinding binding in active.ActionFieldBindings.FindAll(b => b.VariableName == variableName))
        {
            SetActionFieldBinding(fsmKey, binding.StateName, binding.ActionIndex, binding.ExpectedActionTypeName,
                binding.FieldName, binding.ArrayIndex, "");
        }

        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            fsm.RemoveVariable(variableName);
        }

        active.VariableAdditions.Remove(addition);

        // Any value edit made to it dies with it - both the live override and the pristine entry, which
        // records the default value the variable was created with and now has nothing to restore onto.
        active.VariableOverrides.RemoveAll(v => v.Name == variableName);
        if (_pristine.TryGetValue(fsmKey, out FsmPristineSnapshot? snapshot))
        {
            snapshot.AddedVariables.Remove(variableName);
            snapshot.OriginalValues.VariableOverrides.RemoveAll(v => v.Name == variableName);
        }

        PruneActiveEditSetIfEmpty(fsmKey);

        // Undo re-declares the variable under the same name and type, but its value starts at that type's
        // default and no field is re-pointed at it - a delete is deliberately not a reversible edit here,
        // only a repeatable one.
        PushUndo(fsmKey, () => AddVariable(fsmKey, addition.VariableType, variableName, out _));
        BumpEditGeneration();
    }

    // Renames a variable AddVariable added, on every live instance sharing fsmKey. Only additions can be
    // renamed: an original variable's name is what every action, transition and saved edit on the FSM
    // addresses it by, and PlayMaker resolves those by name at load time, so renaming one would silently
    // detach the FSM's own wiring from it.
    public bool RenameVariable(string fsmKey, string variableName, string newName, out string failureReason)
    {
        newName = newName.Trim();

        FsmEditSet? active = GetActiveEditSet(fsmKey);
        VariableAddition? addition = active?.VariableAdditions.Find(v => v.Name == variableName);
        if (active == null || addition == null)
        {
            failureReason = $"'{variableName}' wasn't added by FsmMaster";
            return false;
        }

        if (newName.Length == 0)
        {
            failureReason = "Variable name is empty";
            return false;
        }

        if (newName == variableName)
        {
            failureReason = "";
            return true;
        }

        Fsm? sample = GetLiveInstances(fsmKey).FirstOrDefault();
        if (sample == null)
        {
            failureReason = "FSM is not live in this scene";
            return false;
        }

        if (sample.Variables.FindVariable(newName) != null)
        {
            failureReason = $"'{newName}' already exists here";
            return false;
        }

        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            fsm.Variables.FindVariable(variableName)?.SetVariableName(fsm, newName);
        }

        addition.Name = newName;

        // Every recorded edit addresses a variable by name, so each one that named this variable has to
        // follow the rename - otherwise a Save/Load round trip (or a scene reload reapplying the set) would
        // look for a variable no live FSM declares any more and drop that edit with a warning.
        foreach (VariableOverride ov in active.VariableOverrides)
        {
            if (ov.Name == variableName)
            {
                ov.Name = newName;
            }
        }

        foreach (ActionFieldBinding binding in active.ActionFieldBindings)
        {
            if (binding.VariableName == variableName)
            {
                binding.VariableName = newName;
            }
        }

        if (_pristine.TryGetValue(fsmKey, out FsmPristineSnapshot? snapshot))
        {
            int index = snapshot.AddedVariables.IndexOf(variableName);
            if (index >= 0)
            {
                snapshot.AddedVariables[index] = newName;
            }

            foreach (VariableOverride ov in snapshot.OriginalValues.VariableOverrides)
            {
                if (ov.Name == variableName)
                {
                    ov.Name = newName;
                }
            }
        }

        PushUndo(fsmKey, () => RenameVariable(fsmKey, newName, variableName, out _));
        BumpEditGeneration();
        failureReason = "";
        return true;
    }

    // ---- Array elements ----
    // FsmArray (variable-typed arrays) and Fsm<Type>[] (action-field arrays) are unrelated shapes -
    // FsmArray stores every element as a boxed primitive keyed by its own ElementType (no per-element
    // NamedVariable to delegate to), while a Fsm<Type>[] field's elements already ARE NamedVariable
    // instances the same as any other field - see AssignArrayElement vs. AssignActionFieldArrayElement.

    private void ApplyVariableArrayElementOverride(string fsmKey, Fsm fsm, NamedVariable variable, VariableOverride ov)
    {
        if (variable is not FsmArray array)
        {
            _logger.LogWarning($"[FsmMaster] Variable '{ov.Name}' on fsm '{fsm.Name}' is not an array; skipping element edit.");
            return;
        }

        if (!SupportedArrayElementTypes.Contains(array.ElementType))
        {
            _logger.LogWarning($"[FsmMaster] Variable '{ov.Name}' on fsm '{fsm.Name}' has unsupported array element type '{array.ElementType}'; skipping.");
            return;
        }

        if (ov.ArrayIndex > array.Length)
        {
            _logger.LogWarning($"[FsmMaster] Variable '{ov.Name}' on fsm '{fsm.Name}' array index {ov.ArrayIndex} would leave a gap (length {array.Length}); skipping.");
            return;
        }

        // ArrayIndex == array.Length (one past the end) is AddVariableArrayElement's own append path -
        // both a fresh "+" click and a saved edit set being reapplied on scene load land here identically,
        // since a persisted append override is otherwise indistinguishable from an ordinary element edit.
        bool isNewElement = ov.ArrayIndex == array.Length;
        if (isNewElement)
        {
            FsmPristineSnapshot growSnapshot = GetOrCreateSnapshot(fsmKey);
            if (!growSnapshot.OriginalVariableArrayLengths.ContainsKey(ov.Name))
            {
                growSnapshot.OriginalVariableArrayLengths[ov.Name] = array.Length;
            }

            array.Resize(array.Length + 1);
        }

        FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);
        VariableOverride? pristineEntry = snapshot.OriginalValues.VariableOverrides.Find(v => v.Name == ov.Name && v.ArrayIndex == ov.ArrayIndex);
        if (pristineEntry == null && !isNewElement)
        {
            pristineEntry = new VariableOverride
            {
                VariableType = ov.VariableType,
                Name = ov.Name,
                ArrayIndex = ov.ArrayIndex,
                StringValue = FormatArrayElement(array.ElementType, array.Get(ov.ArrayIndex)),
            };
            snapshot.OriginalValues.VariableOverrides.Add(pristineEntry);
        }

        AssignArrayElement(array, ov.ArrayIndex, ov.StringValue);

        // See ApplyVariableOverride's matching comment - compares through the canonical formatter rather
        // than ov.StringValue directly, so dialing an element back to its original value clears the edit.
        // A newly appended element has no pristine value to compare against and is always kept: dropping
        // it here would leave nothing recording that this slot should exist, silently shrinking the array
        // back down the next time this override list is rebuilt from scratch.
        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        active.VariableOverrides.RemoveAll(v => v.Name == ov.Name && v.ArrayIndex == ov.ArrayIndex);
        string formattedAfter = FormatArrayElement(array.ElementType, array.Get(ov.ArrayIndex));

        // Same "an object override whose target isn't loaded here is still an edit" case ApplyActionFieldOverride
        // spells out: the assignment left the element alone, so the comparison below would read it as a no-op and
        // drop it, losing the edit the moment the set was saved from a room the target doesn't exist in.
        bool unresolvedObject = array.ElementType == VariableType.GameObject && formattedAfter != ov.StringValue;

        if (isNewElement || pristineEntry == null || unresolvedObject || formattedAfter != pristineEntry.StringValue)
        {
            active.VariableOverrides.Add(ov);
        }

        PruneActiveEditSetIfEmpty(fsmKey);
        BumpEditGeneration();
    }

    // The state panel's "+" button entry point for an FsmArray variable - appends one new element (the
    // element type's default value) to every live instance sharing fsmKey. Routes through the same
    // ApplyVariableOverride/ApplyVariableArrayElementOverride path SetVariableArrayElement uses, just
    // addressed one index past the array's current end, which that method's own isNewElement branch
    // treats as an append rather than an out-of-range edit.
    public void AddVariableArrayElement(string fsmKey, string variableName)
    {
        Fsm? sample = GetLiveInstances(fsmKey).FirstOrDefault();
        if (sample == null)
        {
            _logger.LogWarning($"[FsmMaster] Fsm key '{fsmKey}' has no live instances; can't add an element to '{variableName}'.");
            return;
        }

        if (sample.Variables.FindVariable(variableName) is not FsmArray sampleArray)
        {
            _logger.LogWarning($"[FsmMaster] Variable '{variableName}' on fsm '{sample.Name}' is not an array; can't add an element.");
            return;
        }

        if (!SupportedArrayElementTypes.Contains(sampleArray.ElementType))
        {
            _logger.LogWarning($"[FsmMaster] Variable '{variableName}' on fsm '{sample.Name}' has unsupported array element type '{sampleArray.ElementType}'; can't add an element.");
            return;
        }

        int newIndex = sampleArray.Length;
        var ov = new VariableOverride
        {
            VariableType = VariableType.Array.ToString(),
            Name = variableName,
            ArrayIndex = newIndex,
            StringValue = DefaultArrayElementStringValue(sampleArray.ElementType),
        };
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            ApplyVariableOverride(fsmKey, fsm, ov);
        }

        PushUndo(fsmKey, () => RemoveVariableArrayElementAt(fsmKey, variableName, newIndex));
    }

    // The state panel's "-" button entry point - removes the element at index from an FsmArray-typed
    // variable, on every live instance sharing fsmKey. Unlike an ordinary value edit this works on ANY
    // index, including one that existed before this session ever touched the array - every other
    // per-element override recorded for this variable (both the active edit set and the pristine
    // snapshot) is renumbered to match the shift (see RenumberVariableArrayIndices), and the tracked
    // pristine length is adjusted down too if the removed slot was one of the array's original elements,
    // since there's no value-diff way to "bring back" a deleted slot on Reset. Also AddVariableArrayElement's
    // own undo target - removing the exact element index just appended is a special case of this same
    // general removal. No undo counterpart of its own, matching RemoveSequencer's own precedent in this
    // file: a removed element's value is really gone, the same way a removed sequencer pattern entry is.
    public void RemoveVariableArrayElementAt(string fsmKey, string variableName, int index)
    {
        bool removedAny = false;
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            if (fsm.Variables.FindVariable(variableName) is FsmArray array && index >= 0 && index < array.Length)
            {
                for (int i = index; i < array.Length - 1; i++)
                {
                    array.Set(i, array.Get(i + 1));
                }

                array.Resize(array.Length - 1);
                removedAny = true;
            }
        }

        if (!removedAny)
        {
            _logger.LogWarning($"[FsmMaster] Variable '{variableName}' has no array element at index {index}; nothing removed.");
            return;
        }

        RenumberVariableArrayIndices(fsmKey, variableName, index);
        PruneActiveEditSetIfEmpty(fsmKey);
        BumpEditGeneration();
    }

    private void RenumberVariableArrayIndices(string fsmKey, string variableName, int removedIndex)
    {
        if (_activeEdits.TryGetValue(fsmKey, out FsmEditSet? active))
        {
            active.VariableOverrides.RemoveAll(v => v.Name == variableName && v.ArrayIndex == removedIndex);
            foreach (VariableOverride ov in active.VariableOverrides)
            {
                if (ov.Name == variableName && ov.ArrayIndex > removedIndex)
                {
                    ov.ArrayIndex--;
                }
            }
        }

        if (_pristine.TryGetValue(fsmKey, out FsmPristineSnapshot? snapshot))
        {
            snapshot.OriginalValues.VariableOverrides.RemoveAll(v => v.Name == variableName && v.ArrayIndex == removedIndex);
            foreach (VariableOverride ov in snapshot.OriginalValues.VariableOverrides)
            {
                if (ov.Name == variableName && ov.ArrayIndex > removedIndex)
                {
                    ov.ArrayIndex--;
                }
            }

            // A removed element below the tracked pristine length permanently changes the array's own
            // baseline shape - there's no value-diff way to "bring back" a deleted original element, so
            // the tracked length comes down to match instead of leaving Reset trying to restore a slot
            // that's gone for good. A removed element at/above the tracked length is just undoing part
            // of this session's own append and leaves the original baseline untouched.
            if (snapshot.OriginalVariableArrayLengths.TryGetValue(variableName, out int originalLength) && removedIndex < originalLength)
            {
                snapshot.OriginalVariableArrayLengths[variableName] = originalLength - 1;
            }
        }
    }

    // What a freshly appended element holds before anything is typed into it. Matches what FsmArray's own
    // Save writes for a null element of each type (see its per-type switch), so growing an array by one and
    // reading the new slot straight back reports the same value either way rather than a value that only
    // appears once the edit set is replayed.
    private static string DefaultArrayElementStringValue(VariableType elementType) => elementType switch
    {
        VariableType.Float => "0",
        VariableType.Int => "0",
        VariableType.Bool => false.ToString(CultureInfo.InvariantCulture),
        VariableType.String => "",
        VariableType.Vector2 => FormatFloats(0f, 0f),
        VariableType.Vector3 => FormatFloats(0f, 0f, 0f),
        VariableType.Rect => FormatFloats(0f, 0f, 0f, 0f),
        VariableType.Quaternion => FormatFloats(0f, 0f, 0f, 1f),
        VariableType.Color => FormatFloats(1f, 1f, 1f, 1f),
        VariableType.Enum => "0",

        // The address of "no object" - the one address that clears a reference rather than leaving it
        // alone (see AssignArrayElement's GameObject case).
        VariableType.GameObject => "",
        _ => throw new NotSupportedException($"Array element type '{elementType}' is not supported for editing."),
    };

    private static void AssignArrayElement(FsmArray array, int index, string stringValue)
    {
        if (!TryParseArrayElement(array, stringValue, out object? parsed))
        {
            return;
        }

        array.Set(index, parsed);

        // Set() alone only updates FsmArray's boxed Values[] cache (and, in-editor only, an internal
        // Save call) - SaveChanges is the public call that flushes every boxed value back into the
        // real typed backing arrays (floatValues/intValues/etc.) PlayMaker actions actually read from
        // at runtime.
        array.SaveChanges();
    }

    internal static bool IsSupportedArrayElementType(VariableType elementType) => SupportedArrayElementTypes.Contains(elementType);

    // The string form of one element, in the same format the whole-variable path uses for that type (see
    // FormatNamedVariable), so an element and a variable of the same type read and parse identically.
    internal static string FormatArrayElement(VariableType elementType, object? rawValue) => elementType switch
    {
        VariableType.Float => Convert.ToSingle(rawValue, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture),
        VariableType.Int => Convert.ToInt32(rawValue, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        VariableType.Bool => Convert.ToBoolean(rawValue).ToString(CultureInfo.InvariantCulture),
        VariableType.String => rawValue as string ?? "",

        // FsmArray boxes these back out as their real types rather than as the Vector4 it stores them in,
        // so each is read exactly as its whole-variable counterpart is.
        VariableType.Vector2 => FormatVector2(rawValue),
        VariableType.Vector3 => FormatVector3(rawValue),
        VariableType.Rect => FormatRect(rawValue),
        VariableType.Quaternion => FormatQuaternion(rawValue),
        VariableType.Color => FormatColor(rawValue),

        // Same underlying-int form FormatNamedVariable uses for an FsmEnum, and for the same reason: the
        // backing enum type is the array's, not the element's, so an element carries only the value.
        VariableType.Enum => Convert.ToInt32(rawValue ?? 0, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        VariableType.GameObject => FsmDataCollector.DescribeGameObjectValue(rawValue),
        _ => throw new NotSupportedException($"Array element type '{elementType}' is not supported for editing."),
    };

    private static string FormatVector2(object? rawValue)
    {
        var value = rawValue is Vector2 v ? v : Vector2.zero;
        return FormatFloats(value.x, value.y);
    }

    private static string FormatVector3(object? rawValue)
    {
        var value = rawValue is Vector3 v ? v : Vector3.zero;
        return FormatFloats(value.x, value.y, value.z);
    }

    private static string FormatRect(object? rawValue)
    {
        var value = rawValue is Rect r ? r : new Rect(0f, 0f, 0f, 0f);
        return FormatFloats(value.x, value.y, value.width, value.height);
    }

    private static string FormatQuaternion(object? rawValue)
    {
        var value = rawValue is Quaternion q ? q : Quaternion.identity;
        return FormatFloats(value.x, value.y, value.z, value.w);
    }

    private static string FormatColor(object? rawValue)
    {
        var value = rawValue is Color c ? c : Color.white;
        return FormatFloats(value.r, value.g, value.b, value.a);
    }

    // False means "this string names nothing to write here", which leaves the element as it is rather than
    // clearing it - the same policy AssignNamedVariable applies to a GameObject variable, and reached for
    // the same two ordinary reasons (a preset loaded in a room its target doesn't exist in, and a
    // hand-typed address with a typo in it). The array is passed rather than just its ElementType because
    // an Enum element's value only means anything against the array's own backing enum type.
    private static bool TryParseArrayElement(FsmArray array, string stringValue, out object? parsed)
    {
        parsed = null;

        switch (array.ElementType)
        {
            case VariableType.Float:
                parsed = float.Parse(stringValue, CultureInfo.InvariantCulture);
                return true;
            case VariableType.Int:
                parsed = int.Parse(stringValue, CultureInfo.InvariantCulture);
                return true;
            case VariableType.Bool:
                parsed = bool.Parse(stringValue);
                return true;
            case VariableType.String:
                parsed = stringValue;
                return true;
            case VariableType.Vector2:
                float[] v2 = ParseFloats(stringValue, 2);
                parsed = new Vector2(v2[0], v2[1]);
                return true;
            case VariableType.Vector3:
                float[] v3 = ParseFloats(stringValue, 3);
                parsed = new Vector3(v3[0], v3[1], v3[2]);
                return true;
            case VariableType.Rect:
                float[] r = ParseFloats(stringValue, 4);
                parsed = new Rect(r[0], r[1], r[2], r[3]);
                return true;
            case VariableType.Quaternion:
                float[] q = ParseFloats(stringValue, 4);
                parsed = new Quaternion(q[0], q[1], q[2], q[3]);
                return true;
            case VariableType.Color:
                float[] c = ParseFloats(stringValue, 4);
                parsed = new Color(c[0], c[1], c[2], c[3]);
                return true;

            // An array whose backing enum type was never set reports PlayMaker's own None placeholder
            // instead (FsmArray.InitObjectType), which is an enum and takes the value fine; anything else
            // is a shape Enum.ToObject would throw on, so it declines rather than throwing mid-replay.
            case VariableType.Enum:
                Type? enumType = array.ObjectType;
                if (enumType == null || !enumType.IsEnum)
                {
                    return false;
                }

                parsed = Enum.ToObject(enumType, int.Parse(stringValue, CultureInfo.InvariantCulture));
                return true;

            case VariableType.GameObject:
                if (!FsmGameObjectPath.TryResolve(stringValue, out GameObject? resolved))
                {
                    return false;
                }

                parsed = resolved;
                return true;

            default:
                throw new NotSupportedException($"Array element type '{array.ElementType}' is not supported for editing.");
        }
    }

    // ---- Action fields ----

    // Applies one field-level override to a specific action on a single live Fsm instance: captures the
    // pristine value on first touch, assigns the new value via reflection, and records the override in
    // that instance's active edit set.
    public void ApplyActionFieldOverride(string fsmKey, Fsm fsm, ActionFieldOverride ov)
    {
        FsmState? state = fsm.GetState(ov.StateName);
        if (state == null || ov.ActionIndex < 0 || ov.ActionIndex >= state.Actions.Length)
        {
            _logger.LogWarning($"[FsmMaster] State '{ov.StateName}' action index {ov.ActionIndex} not found on fsm '{fsm.Name}'; skipping.");
            return;
        }

        FsmStateAction action = state.Actions[ov.ActionIndex];
        if (action.GetType().Name != ov.ExpectedActionTypeName)
        {
            _logger.LogWarning($"[FsmMaster] Action at '{ov.StateName}'[{ov.ActionIndex}] on fsm '{fsm.Name}' is '{action.GetType().Name}', expected '{ov.ExpectedActionTypeName}'; skipping.");
            return;
        }

        FieldInfo? field = action.GetType().GetField(ov.FieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (field == null)
        {
            _logger.LogWarning($"[FsmMaster] Field '{ov.FieldName}' not found on action '{ov.ExpectedActionTypeName}'; skipping.");
            return;
        }

        object? currentValue = field.GetValue(action);

        if (ov.ArrayIndex >= 0)
        {
            ApplyActionFieldArrayElementOverride(fsmKey, action, field, ov, currentValue);
            return;
        }

        // An event field is neither a NamedVariable nor a plain value: it holds an FsmEvent (or nothing at
        // all), and its "value" is that event's name, resolved back through PlayMaker's interning table on
        // assignment. Routed out before TryFormatValue, which deliberately doesn't cover it - see
        // ApplyActionFieldEventOverride.
        if (IsEventSlot(field.FieldType))
        {
            ApplyActionFieldEventOverride(fsmKey, action, field, null, ov);
            return;
        }

        if (!TryFormatSlotValue(field.FieldType, currentValue, out string formattedCurrent))
        {
            _logger.LogWarning($"[FsmMaster] Field '{ov.FieldName}' on '{ov.ExpectedActionTypeName}' has unsupported type '{currentValue?.GetType().Name ?? "null"}'; skipping.");
            return;
        }

        FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);
        ActionFieldOverride? pristineEntry = snapshot.OriginalValues.ActionFieldOverrides.Find(f =>
            f.StateName == ov.StateName && f.ActionIndex == ov.ActionIndex && f.FieldName == ov.FieldName && f.ArrayIndex == -1);
        if (pristineEntry == null)
        {
            pristineEntry = new ActionFieldOverride
            {
                StateName = ov.StateName,
                ActionIndex = ov.ActionIndex,
                ExpectedActionTypeName = ov.ExpectedActionTypeName,
                FieldName = ov.FieldName,
                StringValue = formattedCurrent,
            };
            snapshot.OriginalValues.ActionFieldOverrides.Add(pristineEntry);
        }

        TryAssignFieldValue(action, field, currentValue, ov.StringValue);

        // See ApplyVariableOverride's matching comment - re-format the live value through the same
        // TryFormatValue path the pristine snapshot was captured with, so dialing a field back to its
        // original value (by hand, without Reset) drops the edit instead of leaving a no-op override behind.
        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        active.ActionFieldOverrides.RemoveAll(f =>
            f.StateName == ov.StateName && f.ActionIndex == ov.ActionIndex && f.FieldName == ov.FieldName && f.ArrayIndex == -1);
        bool applied = TryFormatSlotValue(field.FieldType, field.GetValue(action), out string formattedAfter);

        // An object override whose target isn't loaded here didn't change the live value at all (see
        // AssignNamedVariable's GameObject case, which leaves the field alone rather than clearing it) - so
        // the comparison above would read it as a no-op and drop it, which would quietly lose the edit from a
        // preset loaded in the wrong room the moment that preset was saved again. It's still an edit: keep it
        // recorded, so it applies for real on the next visit to the room its target lives in.
        bool unresolvedObject = IsGameObjectSlot(field.FieldType) && applied && formattedAfter != ov.StringValue;

        if (!applied || formattedAfter != pristineEntry.StringValue || unresolvedObject)
        {
            active.ActionFieldOverrides.Add(ov);
        }

        PruneActiveEditSetIfEmpty(fsmKey);
        BumpEditGeneration();
    }

    // Whether a field (or array element) declared as this type holds an event the action fires, rather
    // than a value of its own - the one action-field shape that isn't a NamedVariable and isn't a plain
    // CLR value either. Internal so the panel's own "which row helper does this field get" decision reads
    // the same answer this class edits against.
    internal static bool IsEventSlot(Type slotType) => slotType == typeof(FsmEvent);

    // Applies one event-name edit to a single action's event field, or to one element of an FsmEvent[]
    // field (array non-null). Deliberately kept out of TryFormatValue/TryAssignFieldValue's switch: those
    // answer "what value does this hold and how is it parsed back", and an event holds no value - the
    // string here is a name, and assigning it means putting the interned FsmEvent of that name into the
    // field, since everything that eventually matches the fired event matches it by reference (see
    // PlayMakerFsmOps.AddGlobalEventTransition for the same reasoning applied to transitions).
    // A blank name clears the field back to null, which is how PlayMaker itself represents "no event".
    //
    // Recorded as an ordinary ActionFieldOverride so it round-trips through Save/Load, undo and Reset with
    // every other field edit; only the apply/restore step differs.
    private void ApplyActionFieldEventOverride(string fsmKey, FsmStateAction action, FieldInfo field, Array? array, ActionFieldOverride ov,
        bool isNewElement = false)
    {
        string currentName = FsmDataCollector.DescribeEventName(array != null ? array.GetValue(ov.ArrayIndex) : field.GetValue(action));

        FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);
        ActionFieldOverride? pristineEntry = snapshot.OriginalValues.ActionFieldOverrides.Find(f =>
            f.StateName == ov.StateName && f.ActionIndex == ov.ActionIndex && f.FieldName == ov.FieldName && f.ArrayIndex == ov.ArrayIndex);
        if (pristineEntry == null && !isNewElement)
        {
            pristineEntry = new ActionFieldOverride
            {
                StateName = ov.StateName,
                ActionIndex = ov.ActionIndex,
                ExpectedActionTypeName = ov.ExpectedActionTypeName,
                FieldName = ov.FieldName,
                ArrayIndex = ov.ArrayIndex,
                StringValue = currentName,
            };
            snapshot.OriginalValues.ActionFieldOverrides.Add(pristineEntry);
        }

        FsmEvent? replacement = ParseEventValue(ov.StringValue);
        if (array != null)
        {
            array.SetValue(replacement, ov.ArrayIndex);
        }
        else
        {
            field.SetValue(action, replacement);
        }

        // Same "an edit dialed back by hand stops being an edit" rule every other override here follows.
        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        active.ActionFieldOverrides.RemoveAll(f =>
            f.StateName == ov.StateName && f.ActionIndex == ov.ActionIndex && f.FieldName == ov.FieldName && f.ArrayIndex == ov.ArrayIndex);
        if (pristineEntry == null || (replacement?.Name ?? "") != pristineEntry.StringValue)
        {
            active.ActionFieldOverrides.Add(ov);
        }

        PruneActiveEditSetIfEmpty(fsmKey);
        BumpActionDataRevision(fsmKey, ov.StateName);
        BumpEditGeneration();
    }

    // "" clears the slot rather than storing an event with an empty name - an action reads a null event
    // field as "no event configured", which an empty-named one wouldn't be.
    private static FsmEvent? ParseEventValue(string eventName)
    {
        string trimmed = eventName.Trim();
        return trimmed.Length == 0 ? null : FsmEvent.GetFsmEvent(trimmed);
    }

    // A Fsm<Type>[] field's elements already ARE NamedVariable instances (PlayMaker action fields never
    // expose a raw primitive array), so this reuses TryFormatValue/AssignNamedVariable exactly as the
    // whole-field path does, just applied to one element instead of the field itself - the field
    // reference never changes.
    private void ApplyActionFieldArrayElementOverride(string fsmKey, FsmStateAction action, FieldInfo field, ActionFieldOverride ov, object? fieldValue)
    {
        if (fieldValue is not Array array)
        {
            _logger.LogWarning($"[FsmMaster] Field '{ov.FieldName}' on '{ov.ExpectedActionTypeName}' is not an array; skipping element edit.");
            return;
        }

        if (ov.ArrayIndex > array.Length)
        {
            _logger.LogWarning($"[FsmMaster] Field '{ov.FieldName}' on '{ov.ExpectedActionTypeName}' array index {ov.ArrayIndex} would leave a gap (length {array.Length}); skipping.");
            return;
        }

        // See ApplyVariableArrayElementOverride's matching comment - ArrayIndex == array.Length is
        // AddActionFieldArrayElement's append path. Unlike FsmArray, a Fsm<Type>[] field has no built-in
        // growth helper (PlayMaker action fields expose arrays as a plain C# array of NamedVariable
        // elements, not an FsmArray), so growing it means building a new, one-longer array by hand and
        // reassigning the field to it.
        bool isNewElement = ov.ArrayIndex == array.Length;
        if (isNewElement)
        {
            Type? elementType = field.FieldType.GetElementType();
            if (elementType == null)
            {
                _logger.LogWarning($"[FsmMaster] Field '{ov.FieldName}' on '{ov.ExpectedActionTypeName}' isn't an array field; skipping.");
                return;
            }

            FsmPristineSnapshot growSnapshot = GetOrCreateSnapshot(fsmKey);
            var lengthKey = (ov.StateName, ov.ActionIndex, ov.FieldName);
            if (!growSnapshot.OriginalActionFieldArrayLengths.ContainsKey(lengthKey))
            {
                growSnapshot.OriginalActionFieldArrayLengths[lengthKey] = array.Length;
            }

            Array grown = Array.CreateInstance(elementType, array.Length + 1);
            Array.Copy(array, grown, array.Length);

            // Every element type a PlayMaker action-field array ever holds is a reference type (FsmEvent,
            // FsmGameObject/FsmObject, every NamedVariable subtype) - Array.CreateInstance already
            // defaults the new slot to null, which is exactly the right "nothing assigned yet" value for
            // a type this class has no per-element editor for (FsmEvent is the concrete case that
            // motivated this - it isn't even a NamedVariable). Only construct a real instance when it's
            // actually something TryFormatValue/AssignNamedVariable can edit, so the new row comes up
            // with a usable value instead of null for no reason.
            if (typeof(NamedVariable).IsAssignableFrom(elementType) && TryFormatValue(Activator.CreateInstance(elementType), out _))
            {
                grown.SetValue(Activator.CreateInstance(elementType), array.Length);
            }

            field.SetValue(action, grown);
            array = grown;
        }

        // See ApplyActionFieldOverride's matching branch - an FsmEvent[] element is a named event, not a
        // value, so it's edited by name instead of through TryFormatValue/AssignNamedVariable. Placed
        // after the growth above so a freshly appended slot is a real index by the time it's assigned.
        if (array.GetType().GetElementType() is { } liveElementType && IsEventSlot(liveElementType))
        {
            ApplyActionFieldEventOverride(fsmKey, action, field, array, ov, isNewElement);
            return;
        }

        object? element = array.GetValue(ov.ArrayIndex);
        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);

        if (!TryFormatValue(element, out string formattedCurrent))
        {
            // A newly appended slot of a type this class can't format (FsmEvent, or a NamedVariable type
            // outside SupportedVariableTypes) - the append itself still needs to be recorded (there's no
            // per-element value to assign or compare against pristine) so the array's new length survives
            // Save/Load and Reset. An edit targeting an EXISTING index of an unsupported type should
            // never reach here - the UI only ever wires a per-element setter for elements TryFormatValue
            // already accepts - so that case stays a real warning-and-skip.
            if (isNewElement)
            {
                active.ActionFieldOverrides.RemoveAll(f =>
                    f.StateName == ov.StateName && f.ActionIndex == ov.ActionIndex && f.FieldName == ov.FieldName && f.ArrayIndex == ov.ArrayIndex);
                active.ActionFieldOverrides.Add(ov);
                PruneActiveEditSetIfEmpty(fsmKey);
                BumpEditGeneration();
                return;
            }

            _logger.LogWarning($"[FsmMaster] Field '{ov.FieldName}[{ov.ArrayIndex}]' on '{ov.ExpectedActionTypeName}' has unsupported type '{element?.GetType().Name ?? "null"}'; skipping.");
            return;
        }

        FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);
        ActionFieldOverride? pristineEntry = snapshot.OriginalValues.ActionFieldOverrides.Find(f =>
            f.StateName == ov.StateName && f.ActionIndex == ov.ActionIndex && f.FieldName == ov.FieldName && f.ArrayIndex == ov.ArrayIndex);
        if (pristineEntry == null && !isNewElement)
        {
            pristineEntry = new ActionFieldOverride
            {
                StateName = ov.StateName,
                ActionIndex = ov.ActionIndex,
                ExpectedActionTypeName = ov.ExpectedActionTypeName,
                FieldName = ov.FieldName,
                ArrayIndex = ov.ArrayIndex,
                StringValue = formattedCurrent,
            };
            snapshot.OriginalValues.ActionFieldOverrides.Add(pristineEntry);
        }

        // Guaranteed a NamedVariable of a supported type by the TryFormatValue check above.
        AssignNamedVariable((NamedVariable)element!, ov.StringValue);

        // See ApplyVariableArrayElementOverride's matching comment - a newly appended element has no
        // pristine value to compare against and is always kept in the active set.
        active.ActionFieldOverrides.RemoveAll(f =>
            f.StateName == ov.StateName && f.ActionIndex == ov.ActionIndex && f.FieldName == ov.FieldName && f.ArrayIndex == ov.ArrayIndex);
        if (isNewElement || pristineEntry == null || !TryFormatValue(element, out string formattedAfter) || formattedAfter != pristineEntry.StringValue)
        {
            active.ActionFieldOverrides.Add(ov);
        }

        PruneActiveEditSetIfEmpty(fsmKey);
        BumpEditGeneration();
    }

    // The state panel's "+" button entry point for a Fsm<Type>[] action field - appends one new element
    // (a freshly constructed default instance of the field's element type) to every live instance sharing
    // fsmKey. Same isNewElement-append routing as AddVariableArrayElement, through
    // ApplyActionFieldOverride/ApplyActionFieldArrayElementOverride.
    public void AddActionFieldArrayElement(string fsmKey, string stateName, int actionIndex, string expectedActionTypeName, string fieldName)
    {
        Fsm? sample = GetLiveInstances(fsmKey).FirstOrDefault();
        if (sample == null)
        {
            _logger.LogWarning($"[FsmMaster] Fsm key '{fsmKey}' has no live instances; can't add an element to '{stateName}'[{actionIndex}].{fieldName}.");
            return;
        }

        if (!TryFindActionField(sample, stateName, actionIndex, expectedActionTypeName, fieldName, out FsmStateAction? sampleAction, out FieldInfo? sampleField))
        {
            _logger.LogWarning($"[FsmMaster] Action at '{stateName}'[{actionIndex}] on fsm '{sample.Name}' is not '{expectedActionTypeName}', or field '{fieldName}' doesn't exist; can't add an element.");
            return;
        }

        if (sampleField.GetValue(sampleAction) is not Array sampleArray)
        {
            _logger.LogWarning($"[FsmMaster] Field '{fieldName}' on '{expectedActionTypeName}' is not an array; can't add an element.");
            return;
        }

        // elementType being unsupported (not a NamedVariable, or a NamedVariable type TryFormatValue
        // doesn't cover) no longer blocks the append - StringValue just stays "" and
        // ApplyActionFieldArrayElementOverride's own growth branch leaves the new slot at that type's
        // null default instead of trying to construct/format one (see its own comment).
        Type? elementType = sampleField.FieldType.GetElementType();
        if (elementType == null)
        {
            _logger.LogWarning($"[FsmMaster] Field '{fieldName}' on '{expectedActionTypeName}' isn't an array field; can't add an element.");
            return;
        }

        string defaultValue = typeof(NamedVariable).IsAssignableFrom(elementType) && TryFormatValue(Activator.CreateInstance(elementType), out string formatted)
            ? formatted
            : "";

        int newIndex = sampleArray.Length;
        var ov = new ActionFieldOverride
        {
            StateName = stateName,
            ActionIndex = actionIndex,
            ExpectedActionTypeName = expectedActionTypeName,
            FieldName = fieldName,
            ArrayIndex = newIndex,
            StringValue = defaultValue,
        };
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            ApplyActionFieldOverride(fsmKey, fsm, ov);
        }

        PushUndo(fsmKey, () => RemoveActionFieldArrayElementAt(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, newIndex));
    }

    // The state panel's "-" button entry point - removes the element at index from a Fsm<Type>[] action
    // field, on every live instance sharing fsmKey. Same "works on any index, including one that existed
    // before this session" and "no undo counterpart" reasoning as RemoveVariableArrayElementAt - see its
    // own comment. Also AddActionFieldArrayElement's own undo target.
    public void RemoveActionFieldArrayElementAt(string fsmKey, string stateName, int actionIndex, string expectedActionTypeName, string fieldName, int index)
    {
        bool removedAny = false;
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            if (TryFindActionField(fsm, stateName, actionIndex, expectedActionTypeName, fieldName, out FsmStateAction? action, out FieldInfo? field)
                && field.GetValue(action) is Array array
                && index >= 0 && index < array.Length)
            {
                Type elementType = array.GetType().GetElementType()!;
                Array shrunk = Array.CreateInstance(elementType, array.Length - 1);
                Array.Copy(array, 0, shrunk, 0, index);
                Array.Copy(array, index + 1, shrunk, index, array.Length - index - 1);
                field.SetValue(action, shrunk);
                removedAny = true;
            }
        }

        if (!removedAny)
        {
            _logger.LogWarning($"[FsmMaster] Field '{fieldName}' on '{expectedActionTypeName}' has no array element at index {index}; nothing removed.");
            return;
        }

        RenumberActionFieldArrayIndices(fsmKey, stateName, actionIndex, fieldName, index);
        PruneActiveEditSetIfEmpty(fsmKey);

        // The field now holds a different (shorter) array object, which for an FsmEvent[] field means the
        // state sends one event fewer than any copy collected before this says it does. The append side
        // needs no bump of its own: a new event slot is assigned through ApplyActionFieldEventOverride,
        // which bumps for the assignment.
        BumpActionDataRevision(fsmKey, stateName);
        BumpEditGeneration();
    }

    private void RenumberActionFieldArrayIndices(string fsmKey, string stateName, int actionIndex, string fieldName, int removedIndex)
    {
        if (_activeEdits.TryGetValue(fsmKey, out FsmEditSet? active))
        {
            active.ActionFieldOverrides.RemoveAll(f =>
                f.StateName == stateName && f.ActionIndex == actionIndex && f.FieldName == fieldName && f.ArrayIndex == removedIndex);
            foreach (ActionFieldOverride ov in active.ActionFieldOverrides)
            {
                if (ov.StateName == stateName && ov.ActionIndex == actionIndex && ov.FieldName == fieldName && ov.ArrayIndex > removedIndex)
                {
                    ov.ArrayIndex--;
                }
            }

            active.ActionFieldBindings.RemoveAll(f =>
                f.StateName == stateName && f.ActionIndex == actionIndex && f.FieldName == fieldName && f.ArrayIndex == removedIndex);
            foreach (ActionFieldBinding ov in active.ActionFieldBindings)
            {
                if (ov.StateName == stateName && ov.ActionIndex == actionIndex && ov.FieldName == fieldName && ov.ArrayIndex > removedIndex)
                {
                    ov.ArrayIndex--;
                }
            }
        }

        if (_pristine.TryGetValue(fsmKey, out FsmPristineSnapshot? snapshot))
        {
            snapshot.OriginalValues.ActionFieldOverrides.RemoveAll(f =>
                f.StateName == stateName && f.ActionIndex == actionIndex && f.FieldName == fieldName && f.ArrayIndex == removedIndex);
            foreach (ActionFieldOverride ov in snapshot.OriginalValues.ActionFieldOverrides)
            {
                if (ov.StateName == stateName && ov.ActionIndex == actionIndex && ov.FieldName == fieldName && ov.ArrayIndex > removedIndex)
                {
                    ov.ArrayIndex--;
                }
            }

            snapshot.OriginalValues.ActionFieldBindings.RemoveAll(f =>
                f.StateName == stateName && f.ActionIndex == actionIndex && f.FieldName == fieldName && f.ArrayIndex == removedIndex);
            foreach (ActionFieldBinding ov in snapshot.OriginalValues.ActionFieldBindings)
            {
                if (ov.StateName == stateName && ov.ActionIndex == actionIndex && ov.FieldName == fieldName && ov.ArrayIndex > removedIndex)
                {
                    ov.ArrayIndex--;
                }
            }

            RenumberCapturedBindingSlots(snapshot, stateName, actionIndex, fieldName, removedIndex);

            // See RenumberVariableArrayIndices's matching comment.
            var lengthKey = (stateName, actionIndex, fieldName);
            if (snapshot.OriginalActionFieldArrayLengths.TryGetValue(lengthKey, out int originalLength) && removedIndex < originalLength)
            {
                snapshot.OriginalActionFieldArrayLengths[lengthKey] = originalLength - 1;
            }
        }
    }

    // The captured-object half of RenumberActionFieldArrayIndices: the removed element's own captured
    // object is dropped (there's no slot left to put it back into) and every higher element's capture moves
    // down a slot with the elements themselves, so a later Reset restores each one to the index it now
    // occupies. Keyed by index, so this has to rewrite keys rather than mutate entries in place.
    private static void RenumberCapturedBindingSlots(FsmPristineSnapshot snapshot, string stateName, int actionIndex, string fieldName, int removedIndex)
    {
        var affected = new List<(string StateName, int ActionIndex, string FieldName, int ArrayIndex)>();
        foreach (KeyValuePair<(string StateName, int ActionIndex, string FieldName, int ArrayIndex), Dictionary<Fsm, CapturedFieldBinding>> entry
            in snapshot.OriginalActionFieldBindings)
        {
            if (entry.Key.StateName == stateName && entry.Key.ActionIndex == actionIndex && entry.Key.FieldName == fieldName
                && entry.Key.ArrayIndex >= removedIndex)
            {
                affected.Add(entry.Key);
            }
        }

        // Ascending, so each shift-down writes into a key the previous one has already vacated.
        affected.Sort((a, b) => a.ArrayIndex.CompareTo(b.ArrayIndex));

        foreach ((string StateName, int ActionIndex, string FieldName, int ArrayIndex) key in affected)
        {
            Dictionary<Fsm, CapturedFieldBinding> captured = snapshot.OriginalActionFieldBindings[key];
            snapshot.OriginalActionFieldBindings.Remove(key);
            if (key.ArrayIndex > removedIndex)
            {
                snapshot.OriginalActionFieldBindings[(key.StateName, key.ActionIndex, key.FieldName, key.ArrayIndex - 1)] = captured;
            }
        }
    }

    // Writes ov's recorded pristine value back onto the live action field (or array element), undoing
    // whatever ApplyActionFieldOverride/ApplyActionFieldArrayElementOverride did. No-ops quietly if the
    // state/action/field no longer matches, since a snapshot can outlive the action it was captured from.
    private static void RestoreActionField(Fsm fsm, ActionFieldOverride ov)
    {
        FsmState? state = fsm.GetState(ov.StateName);
        if (state == null || ov.ActionIndex < 0 || ov.ActionIndex >= state.Actions.Length)
        {
            return;
        }

        FsmStateAction action = state.Actions[ov.ActionIndex];
        FieldInfo? field = action.GetType().GetField(ov.FieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (field == null)
        {
            return;
        }

        object? currentValue = field.GetValue(action);

        if (ov.ArrayIndex >= 0)
        {
            if (currentValue is not Array array || ov.ArrayIndex >= array.Length)
            {
                return;
            }

            if (array.GetType().GetElementType() is { } elementType && IsEventSlot(elementType))
            {
                array.SetValue(ParseEventValue(ov.StringValue), ov.ArrayIndex);
            }
            else if (array.GetValue(ov.ArrayIndex) is NamedVariable nv)
            {
                AssignNamedVariable(nv, ov.StringValue);
            }

            return;
        }

        if (IsEventSlot(field.FieldType))
        {
            field.SetValue(action, ParseEventValue(ov.StringValue));
            return;
        }

        TryAssignFieldValue(action, field, currentValue, ov.StringValue);
    }

    // ---- Action field variable references ----

    // Points one action field (or one element of an array-typed one) at the FSM variable named
    // variableName on every live instance sharing fsmKey - "" drops the reference and leaves the field
    // holding its own inline value instead. The state panel's reference-picker entry point, mirroring
    // SetActionField's apply-to-every-live-instance shape.
    public void SetActionFieldBinding(string fsmKey, string stateName, int actionIndex, string expectedActionTypeName, string fieldName, int arrayIndex, string variableName)
    {
        // Whatever the field is showing right now is what it keeps if the reference is being dropped: the
        // referenced variable's current value is the value the user was just looking at, so falling back
        // to the field type's default here would read as the edit having wiped it.
        string literalValue = GetCurrentSlotValue(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, arrayIndex) ?? "";
        SetActionFieldBinding(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, arrayIndex, variableName, literalValue);
    }

    // literalValue is the inline value to leave in the field when variableName is "". Split out from the
    // public overload so undo can restore the exact value the field held before it was ever pointed at a
    // variable, rather than whatever value the reference happened to be showing when it was undone.
    //
    // Undo replays this by name and value, so undoing the very first reference change on a parameter that
    // PlayMaker had marked as unset ("none") leaves it holding that value rather than unset again - only
    // Reset, which restores the captured object itself (see FsmPristineSnapshot.OriginalActionFieldBindings),
    // puts an unset parameter back.
    private void SetActionFieldBinding(string fsmKey, string stateName, int actionIndex, string expectedActionTypeName, string fieldName, int arrayIndex,
        string variableName, string literalValue)
    {
        string? previousName = GetActionFieldVariableName(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, arrayIndex);
        string previousValue = GetCurrentSlotValue(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, arrayIndex) ?? "";

        var ov = new ActionFieldBinding
        {
            StateName = stateName,
            ActionIndex = actionIndex,
            ExpectedActionTypeName = expectedActionTypeName,
            FieldName = fieldName,
            ArrayIndex = arrayIndex,
            VariableName = variableName,
            LiteralValue = literalValue,
        };
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            ApplyActionFieldBinding(fsmKey, fsm, ov);
        }

        if (previousName != null)
        {
            PushUndo(fsmKey, () => SetActionFieldBinding(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, arrayIndex, previousName, previousValue));
        }
    }

    // The variable one action field/element currently reads and writes through: "" when it holds its value
    // inline instead, or null when it isn't a variable-referencing field at all (or nothing live resolves
    // this address), so a caller can tell "references nothing" apart from "can't reference anything".
    public string? GetActionFieldVariableName(string fsmKey, string stateName, int actionIndex, string expectedActionTypeName, string fieldName, int arrayIndex)
    {
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            if (TryResolveBindingSlot(fsm, stateName, actionIndex, expectedActionTypeName, fieldName, arrayIndex, out _, out _, out _, out _, out NamedVariable? current, out _))
            {
                return current?.Name ?? "";
            }
        }

        return null;
    }

    // Every variable on fsmKey's FSM the given field/element could be pointed at, as (display, name) pairs
    // for the panel's picker, sorted by name. Only variables the slot's own declared type accepts are
    // offered: PlayMaker's editor also allows cross-type references (an FsmFloat parameter reading an int
    // variable through a generated cast wrapper), but the FsmVariables overload that builds those wrappers
    // isn't present on every PlayMaker build this compiles against, so a wrong-typed reference is refused
    // here rather than half-supported.
    public List<(string DisplayName, string VariableName)> GetBindableVariables(string fsmKey, string stateName, int actionIndex, string expectedActionTypeName,
        string fieldName, int arrayIndex)
    {
        var result = new List<(string DisplayName, string VariableName)>();

        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            if (!TryResolveBindingSlot(fsm, stateName, actionIndex, expectedActionTypeName, fieldName, arrayIndex, out _, out _, out Type? slotType, out _, out _, out _))
            {
                continue;
            }

            foreach (NamedVariable variable in fsm.Variables.GetAllNamedVariables())
            {
                if (variable != null && !string.IsNullOrEmpty(variable.Name) && slotType.IsInstanceOfType(variable))
                {
                    result.Add((variable.Name, variable.Name));
                }
            }

            // One live instance is enough: duplicate instances sharing an FsmKey are the same FSM asset, so
            // they declare the same variables (only their values differ).
            break;
        }

        result.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    // Applies one reference change to a specific action field on a single live Fsm instance: captures the
    // object the slot held on first touch, swaps in the FSM's own variable (or a fresh inline instance),
    // and records the change in that instance's active edit set. Same pristine-capture/dedupe shape as
    // ApplyActionFieldOverride, against the slot's object identity rather than its value.
    public void ApplyActionFieldBinding(string fsmKey, Fsm fsm, ActionFieldBinding ov)
    {
        if (!TryResolveBindingSlot(fsm, ov.StateName, ov.ActionIndex, ov.ExpectedActionTypeName, ov.FieldName, ov.ArrayIndex,
                out FsmStateAction? action, out FieldInfo? field, out Type? slotType, out Array? array, out NamedVariable? current,
                out FsmOwnerDefault? ownerDefault))
        {
            _logger.LogWarning($"[FsmMaster] '{ov.StateName}'[{ov.ActionIndex}].{ov.FieldName}{FormatArrayIndexSuffix(ov.ArrayIndex)} on fsm '{fsm.Name}' isn't a '{ov.ExpectedActionTypeName}' field that can reference a variable; skipping.");
            return;
        }

        FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);
        var slotKey = (ov.StateName, ov.ActionIndex, ov.FieldName, ov.ArrayIndex);
        if (!snapshot.OriginalActionFieldBindings.TryGetValue(slotKey, out Dictionary<Fsm, CapturedFieldBinding>? perInstance))
        {
            perInstance = new Dictionary<Fsm, CapturedFieldBinding>();
            snapshot.OriginalActionFieldBindings[slotKey] = perInstance;
        }

        if (!perInstance.ContainsKey(fsm))
        {
            perInstance[fsm] = new CapturedFieldBinding
            {
                Variable = current,
                OwnerOption = ownerDefault?.OwnerOption,
            };
        }

        ActionFieldBinding? pristineEntry = snapshot.OriginalValues.ActionFieldBindings.Find(b => AddressesSameSlot(b, ov));
        if (pristineEntry == null)
        {
            pristineEntry = new ActionFieldBinding
            {
                StateName = ov.StateName,
                ActionIndex = ov.ActionIndex,
                ExpectedActionTypeName = ov.ExpectedActionTypeName,
                FieldName = ov.FieldName,
                ArrayIndex = ov.ArrayIndex,
                VariableName = current?.Name ?? "",
                LiteralValue = TryFormatValue(current, out string formattedCurrent) ? formattedCurrent : "",
            };
            snapshot.OriginalValues.ActionFieldBindings.Add(pristineEntry);
        }

        NamedVariable? replacement;
        if (ov.VariableName.Length > 0)
        {
            NamedVariable? variable = fsm.Variables.FindVariable(ov.VariableName);
            if (variable == null)
            {
                _logger.LogWarning($"[FsmMaster] Fsm '{fsm.Name}' has no variable '{ov.VariableName}'; leaving '{ov.StateName}'[{ov.ActionIndex}].{ov.FieldName} as it was.");
                return;
            }

            if (!slotType.IsInstanceOfType(variable))
            {
                _logger.LogWarning($"[FsmMaster] Variable '{ov.VariableName}' is a {variable.GetType().Name}, which '{ov.ExpectedActionTypeName}.{ov.FieldName}' can't reference (it takes a {slotType.Name}); skipping.");
                return;
            }

            replacement = variable;
        }
        else
        {
            replacement = CreateInlineVariable(slotType, current, ov.LiteralValue);
            if (replacement == null)
            {
                return;
            }
        }

        if (array != null)
        {
            array.SetValue(replacement, ov.ArrayIndex);
        }
        else if (ownerDefault != null)
        {
            // The reference lives on the parameter's inner FsmGameObject, so the field itself is left alone
            // (see TryResolveBindingSlot). Pointing it at a variable is also a choice to specify an object
            // rather than use the FSM's own, which is what PlayMaker's editor does for the same pick;
            // dropping the reference again puts that choice back where the captured literal says it was.
            ownerDefault.GameObject = (FsmGameObject)replacement;
            ownerDefault.OwnerOption = ov.VariableName.Length == 0 && FsmGameObjectPath.IsUseOwner(ov.LiteralValue)
                ? OwnerDefaultOption.UseOwner
                : OwnerDefaultOption.SpecifyGameObject;
        }
        else
        {
            field.SetValue(action, replacement);
        }

        // See ApplyActionFieldOverride's matching comment - a reference pointed back at whatever the field
        // started with drops the edit instead of leaving a no-op behind. For an inline slot that means the
        // value has to match too, since "holds its own value" isn't one state but a value per slot.
        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        active.ActionFieldBindings.RemoveAll(b => AddressesSameSlot(b, ov));
        bool matchesPristine = ov.VariableName == pristineEntry.VariableName
            && (ov.VariableName.Length > 0 || ov.LiteralValue == pristineEntry.LiteralValue);
        if (!matchesPristine)
        {
            active.ActionFieldBindings.Add(ov);
        }

        PruneActiveEditSetIfEmpty(fsmKey);

        // A reference edit replaces the object a slot holds, same as an event edit does - and one of the
        // slots it can re-point is the target parameter deciding which FSM an event-sending action reaches,
        // so a copy collected before this would keep resolving the send against the old object.
        BumpActionDataRevision(fsmKey, ov.StateName);
        BumpEditGeneration();
    }

    private static bool AddressesSameSlot(ActionFieldBinding a, ActionFieldBinding b) =>
        a.StateName == b.StateName && a.ActionIndex == b.ActionIndex && a.FieldName == b.FieldName && a.ArrayIndex == b.ArrayIndex;

    private static string FormatArrayIndexSuffix(int arrayIndex) =>
        arrayIndex >= 0 ? $"[{arrayIndex.ToString(CultureInfo.InvariantCulture)}]" : "";

    // A fresh, action-private variable instance for "stop referencing a variable, hold this value". Can't
    // reuse (or rename) the object the field currently holds: while it references a variable that object IS
    // the FSM's variable, shared with every other field pointing at it, so writing the literal into it
    // would change the variable instead of detaching from it.
    private NamedVariable? CreateInlineVariable(Type slotType, NamedVariable? current, string literalValue)
    {
        NamedVariable? fresh;
        try
        {
            fresh = Activator.CreateInstance(slotType) as NamedVariable;
        }
        catch (Exception e)
        {
            _logger.LogWarning($"[FsmMaster] Couldn't construct an inline {slotType.Name}: {e.Message}");
            return null;
        }

        if (fresh == null)
        {
            _logger.LogWarning($"[FsmMaster] {slotType.Name} isn't a variable type that can hold an inline value; skipping.");
            return null;
        }

        // Carries over what the slot IS rather than what it holds - an FsmObject with no ObjectType (or an
        // FsmEnum with no enum type, which PlayMaker exposes through this same property) can't hold a value
        // at all, and that constraint belongs to the action's parameter, not to the variable it referenced.
        if (current != null)
        {
            try
            {
                fresh.ObjectType = current.ObjectType;
            }
            catch (Exception e)
            {
                _logger.LogWarning($"[FsmMaster] Couldn't carry the object type over to an inline {slotType.Name}: {e.Message}");
            }
        }

        // An empty literal is left as the type's own default rather than parsed - for a string field ""
        // *is* the value, but for every numeric one it's "nothing was readable to carry over" (see
        // SetActionFieldBinding, which passes whatever TryFormatValue could read, or "" when it couldn't).
        if (literalValue.Length > 0)
        {
            try
            {
                AssignNamedVariable(fresh, literalValue);
            }
            catch (Exception e)
            {
                _logger.LogWarning($"[FsmMaster] Couldn't carry the value '{literalValue}' over to an inline {slotType.Name} ({e.Message}); left at its default.");
            }
        }

        return fresh;
    }

    // Resolves the address one reference edit targets down to the live objects that hold it: the action,
    // the field, the declared type of the slot itself (the field's own type, or its element type when the
    // target is one element of an array field), the array when it is, the NamedVariable currently in the
    // slot (null only for an array slot holding nothing), and the FsmOwnerDefault the slot lives inside
    // when the field is one. Fails for an address that no longer resolves or a slot that can't hold a
    // NamedVariable at all.
    private static bool TryResolveBindingSlot(Fsm fsm, string stateName, int actionIndex, string expectedActionTypeName, string fieldName, int arrayIndex,
        [NotNullWhen(true)] out FsmStateAction? action, [NotNullWhen(true)] out FieldInfo? field, [NotNullWhen(true)] out Type? slotType,
        out Array? array, out NamedVariable? current, out FsmOwnerDefault? ownerDefault)
    {
        slotType = null;
        array = null;
        current = null;
        ownerDefault = null;

        if (!TryFindActionField(fsm, stateName, actionIndex, expectedActionTypeName, fieldName, out action, out field))
        {
            return false;
        }

        object? value = field.GetValue(action);

        if (arrayIndex >= 0)
        {
            array = value as Array;
            if (array == null || arrayIndex >= array.Length)
            {
                return false;
            }

            slotType = field.FieldType.GetElementType();
            current = array.GetValue(arrayIndex) as NamedVariable;
        }
        else
        {
            slotType = field.FieldType;
            current = value as NamedVariable;

            // An FsmOwnerDefault isn't a NamedVariable itself, but the object half of it is one, and
            // PlayMaker's own editor lets that half read a GameObject variable exactly like a bare
            // FsmGameObject parameter does. So the slot being re-pointed is that inner FsmGameObject, not
            // the field, which is why the caller is handed the parameter it lives in as well: writing the
            // reference means assigning through it (see ApplyActionFieldBinding).
            if (current == null && value is FsmOwnerDefault owner)
            {
                ownerDefault = owner;
                current = owner.GameObject;
                slotType = typeof(FsmGameObject);
            }
        }

        // Whether the slot can hold a reference is its declared type's answer, not its current value's: a
        // parameter PlayMaker deserialized always holds an instance, but one on an action FsmMaster
        // constructed itself starts null and is still a slot a variable can be assigned into (the null is
        // simply replaced, exactly as an inline instance would be). Everything that genuinely can't
        // reference a variable - an FsmEvent, a plain GameObject, a plain int - is refused here.
        return slotType != null && typeof(NamedVariable).IsAssignableFrom(slotType);
    }

    private string? GetCurrentSlotValue(string fsmKey, string stateName, int actionIndex, string expectedActionTypeName, string fieldName, int arrayIndex) =>
        arrayIndex >= 0
            ? GetCurrentActionFieldArrayElementValue(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName, arrayIndex)
            : GetCurrentActionFieldValue(fsmKey, stateName, actionIndex, expectedActionTypeName, fieldName);

    // Puts the exact object one slot held before any reference edit back, undoing ApplyActionFieldBinding.
    // Looks the field up by name without the forward path's action-type check, matching RestoreActionField -
    // a snapshot can outlive the action it was captured from, so a no-longer-matching address is skipped
    // quietly rather than warned about.
    private static void RestoreActionFieldBinding(Fsm fsm, (string StateName, int ActionIndex, string FieldName, int ArrayIndex) slot, CapturedFieldBinding original)
    {
        FsmState? state = fsm.GetState(slot.StateName);
        if (state == null || slot.ActionIndex < 0 || slot.ActionIndex >= state.Actions.Length)
        {
            return;
        }

        FsmStateAction action = state.Actions[slot.ActionIndex];
        FieldInfo? field = action.GetType().GetField(slot.FieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (field == null)
        {
            return;
        }

        if (slot.ArrayIndex >= 0)
        {
            if (field.GetValue(action) is Array array && slot.ArrayIndex < array.Length)
            {
                array.SetValue(original.Variable, slot.ArrayIndex);
            }

            return;
        }

        if (original.Variable == null)
        {
            return;
        }

        // An FsmOwnerDefault field's reference lives on its inner FsmGameObject (see TryResolveBindingSlot),
        // so what was captured is that half rather than the field's own object - and the use-owner/specify
        // choice, which pointing the parameter at a variable also changed, goes back with it.
        if (field.GetValue(action) is FsmOwnerDefault ownerDefault && original.Variable is FsmGameObject originalObject)
        {
            ownerDefault.GameObject = originalObject;
            if (original.OwnerOption.HasValue)
            {
                ownerDefault.OwnerOption = original.OwnerOption.Value;
            }

            return;
        }

        field.SetValue(action, original.Variable);
    }

    // Applies one Enabled-flag override to a single live Fsm instance - same pristine-capture/dedupe
    // shape as ApplyActionFieldOverride, just against the action's own property instead of a reflected
    // field (see ActionEnabledOverride for why this can't reuse ActionFieldOverride's field lookup).
    public void ApplyActionEnabledOverride(string fsmKey, Fsm fsm, ActionEnabledOverride ov)
    {
        if (!TryFindAction(fsm, ov.StateName, ov.ActionIndex, ov.ExpectedActionTypeName, out FsmStateAction? action))
        {
            _logger.LogWarning($"[FsmMaster] Action at '{ov.StateName}'[{ov.ActionIndex}] on fsm '{fsm.Name}' is not '{ov.ExpectedActionTypeName}' or doesn't exist; skipping.");
            return;
        }

        FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);
        ActionEnabledOverride? pristineEntry = snapshot.OriginalValues.ActionEnabledOverrides.Find(a =>
            a.StateName == ov.StateName && a.ActionIndex == ov.ActionIndex);
        if (pristineEntry == null)
        {
            pristineEntry = new ActionEnabledOverride
            {
                StateName = ov.StateName,
                ActionIndex = ov.ActionIndex,
                ExpectedActionTypeName = ov.ExpectedActionTypeName,
                Enabled = action.Enabled,
            };
            snapshot.OriginalValues.ActionEnabledOverrides.Add(pristineEntry);
        }

        action.Enabled = ov.Enabled;

        // See ApplyVariableOverride's matching comment - drop the edit once dialed back to pristine
        // rather than recording a no-op override.
        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        active.ActionEnabledOverrides.RemoveAll(a => a.StateName == ov.StateName && a.ActionIndex == ov.ActionIndex);
        if (action.Enabled != pristineEntry.Enabled)
        {
            active.ActionEnabledOverrides.Add(ov);
        }

        PruneActiveEditSetIfEmpty(fsmKey);
        BumpEditGeneration();
    }

    // Writes ov's recorded pristine Enabled value back onto the live action, undoing
    // ApplyActionEnabledOverride. No-ops quietly if the state/action no longer matches.
    private static void RestoreActionEnabled(Fsm fsm, ActionEnabledOverride ov)
    {
        if (TryFindAction(fsm, ov.StateName, ov.ActionIndex, ov.ExpectedActionTypeName, out FsmStateAction? action))
        {
            action.Enabled = ov.Enabled;
        }
    }


    // Returns this live instance's action array exactly as it stood before FsmMaster ever restructured it,
    // capturing it lazily (once per instance) on that instance's first reorder/add/remove - the same
    // reasoning as every other Apply* method's pristine capture, just keyed by the owning Fsm object
    // instead of value-keyed, since duplicate FSM instances don't share FsmStateAction objects. See
    // FsmPristineSnapshot.OriginalActionOrders for why the key is the Fsm itself rather than each
    // action's own .State.Fsm back-reference.
    private FsmStateAction[] GetOrCaptureOriginalActionOrder(string fsmKey, Fsm fsm, string stateName, FsmState state)
    {
        FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);
        if (!snapshot.OriginalActionOrders.TryGetValue(stateName, out Dictionary<Fsm, FsmStateAction[]>? perInstance))
        {
            perInstance = new Dictionary<Fsm, FsmStateAction[]>();
            snapshot.OriginalActionOrders[stateName] = perInstance;
        }

        if (!perInstance.TryGetValue(fsm, out FsmStateAction[]? captured))
        {
            captured = (FsmStateAction[])state.Actions.Clone();
            perInstance[fsm] = captured;
        }

        return captured;
    }

    // Moves the recorded ActionIndex of every override addressing an action in stateName (field/enabled
    // overrides, neutered-action bookkeeping) the same way MoveAction just moved the action array itself -
    // otherwise the next Reset/reapply would resolve a stale index to whatever action now happens to sit
    // there instead of the one the override was actually recorded against. Same reindex rule a plain
    // List<T>.RemoveAt(from)+Insert(to) implies for every other element: the moved action's own overrides
    // jump straight to toIndex; everything strictly between from and to shifts one slot the other way;
    // anything outside that range is untouched.
    private void RemapActionIndicesForMove(string fsmKey, string stateName, int fromIndex, int toIndex)
    {
        static int Remap(int index, int from, int to)
        {
            if (index == from)
            {
                return to;
            }

            if (from < to)
            {
                return index > from && index <= to ? index - 1 : index;
            }

            return index >= to && index < from ? index + 1 : index;
        }

        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        foreach (ActionFieldOverride ov in active.ActionFieldOverrides)
        {
            if (ov.StateName == stateName)
            {
                ov.ActionIndex = Remap(ov.ActionIndex, fromIndex, toIndex);
            }
        }

        foreach (ActionFieldBinding ov in active.ActionFieldBindings)
        {
            if (ov.StateName == stateName)
            {
                ov.ActionIndex = Remap(ov.ActionIndex, fromIndex, toIndex);
            }
        }

        foreach (ActionEnabledOverride ov in active.ActionEnabledOverrides)
        {
            if (ov.StateName == stateName)
            {
                ov.ActionIndex = Remap(ov.ActionIndex, fromIndex, toIndex);
            }
        }

        // SequencerOverride.ActionIndex is deliberately NOT remapped here - despite the field name, it
        // holds a rank among this state's own Random-event-family actions (FsmActionSequencer.
        // IndexRandomEventAction), not a raw array position, and is recomputed live from the array's
        // current order on every read rather than dereferenced positionally like the overrides above.
        // Moving a Random-family action past a non-Random one never changes any rank; the gap is moving it
        // past one or more OTHER Random-family actions, which does shift their relative rank order and
        // isn't corrected here - a pre-existing sequencer install on one of that group could end up
        // addressing a different one. Flagging this as a known limitation rather than guessing at a fix.

        // snapshot.OriginalValues.ActionFieldOverrides/ActionEnabledOverrides are deliberately NOT
        // remapped here, for the same reason RemapActionIndicesForInsert/RemapActionIndicesForRemove skip
        // them: they address the PRISTINE array a Reset restores to (RestoreSnapshot reassigns
        // state.Actions straight from OriginalActionOrders before applying any of them), and a reorder no
        // longer permutes that array - it's folded into RebuildStateActions' replay on top of it instead
        // (see MoveAction). Shifting them here would leave every recorded pristine value pointing at the
        // wrong action the next time the FSM is reset.
        //
        // snapshot.OriginalValues.SequencerOverrides is never populated at all (sequencer pristine state
        // lives in InstalledSequencers/InjectedExitActions' object-reference bookkeeping instead - see
        // RemoveInstalledSequencerFor), so there's nothing to remap there either.
        //
        // NeuteredActionIndices IS remapped, unlike the two above: DisableState records it by scanning
        // the CURRENT live array, and EnableState re-reads it against that same current array, so it
        // moves with a reorder the way the active edit set's own indices do.
        FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);
        if (snapshot.NeuteredActionIndices.TryGetValue(stateName, out List<int>? neutered))
        {
            for (int i = 0; i < neutered.Count; i++)
            {
                neutered[i] = Remap(neutered[i], fromIndex, toIndex);
            }
        }
    }

    // ---- States ----

    // Creates a brand-new, empty state at (x, y) in PlayMaker's own editor-canvas space on every live
    // instance sharing fsmKey - the graph's right-click-on-empty-canvas gesture. The state arrives with no
    // actions, no transitions and nothing pointing at it; every one of those is an ordinary edit layered on
    // afterwards, so this method only has to make the state exist and be addressable by name.
    //
    // Rejected (and reported, so the caller can say why) rather than silently no-oped on a name that is
    // blank or already taken: every edit here addresses a state by name, so two states sharing one would
    // make every later edit ambiguous, and PlayMaker's own lookup (Fsm.GetState) would only ever find the
    // first of them.
    public bool AddState(string fsmKey, string stateName, float x, float y, out string failureReason)
    {
        stateName = stateName.Trim();
        if (stateName.Length == 0)
        {
            failureReason = "State name is empty";
            return false;
        }

        Fsm? sample = GetLiveInstances(fsmKey).FirstOrDefault();
        if (sample == null)
        {
            failureReason = "FSM is not live in this scene";
            return false;
        }

        if (sample.GetState(stateName) != null)
        {
            failureReason = $"'{stateName}' is already a state here";
            return false;
        }

        var addition = new StateAddition { StateName = stateName, X = x, Y = y };
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            ApplyStateAddition(fsmKey, fsm, addition);
        }

        PushUndo(fsmKey, () => RemoveState(fsmKey, stateName));
        failureReason = "";
        return true;
    }

    // Applies one state addition to a single live Fsm instance. Re-applying an addition the instance
    // already carries (a saved set loaded over the same edit made by hand) records it without creating a
    // second state of the same name - it just moves the one that's there, matching how re-applying a
    // transition addition retargets rather than duplicating.
    public void ApplyStateAddition(string fsmKey, Fsm fsm, StateAddition addition)
    {
        if (string.IsNullOrEmpty(addition.StateName))
        {
            return;
        }

        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        active.StateAdditions.RemoveAll(a => a.StateName == addition.StateName);
        active.StateAdditions.Add(addition);

        FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);
        if (!snapshot.AddedStates.Contains(addition.StateName))
        {
            snapshot.AddedStates.Add(addition.StateName);
        }

        FsmState? existing = fsm.GetState(addition.StateName);
        if (existing != null)
        {
            SetStatePosition(existing, addition.X, addition.Y);
        }
        else
        {
            fsm.AddState(addition.StateName, addition.X, addition.Y);
            BumpStateStructureGeneration();
        }

        BumpEditGeneration();
    }

    // Deletes a state AddState created, on every live instance sharing fsmKey. Only ever removes
    // FsmMaster's own additions - an authored state is neutered via DisableState instead, which stays
    // revertible, and there is no way back from deleting one outright.
    //
    // Every edit recorded against the state goes with it. Those fall into two groups: the ones that only
    // describe the state (its actions, its position) are simply dropped, since there is nothing left for
    // them to describe, while the ones that wired something *else* to it have to be undone through their
    // own removal path first - a transition into a state that has gone would be left permanently dead, and
    // a retarget onto it has an original destination that should come back rather than be forgotten.
    public void RemoveState(string fsmKey, string stateName)
    {
        FsmEditSet? active = GetActiveEditSet(fsmKey);
        StateAddition? addition = active?.StateAdditions.Find(a => a.StateName == stateName);
        if (active == null || addition == null)
        {
            _logger.LogWarning($"[FsmMaster] State '{stateName}' wasn't added by FsmMaster on fsm key '{fsmKey}'; nothing removed.");
            return;
        }

        // Undone before the state goes, so each of these restores/deletes against a graph that still
        // describes what it is talking about. RemoveStateTransition and EnableTransition both edit the
        // lists being scanned, hence the copies.
        foreach (StateTransitionAddition wired in active.StateTransitionAdditions.FindAll(a => a.StateName == stateName || a.ToState == stateName))
        {
            RemoveStateTransition(fsmKey, wired.StateName, wired.EventName);
        }

        foreach (GlobalEventAddition wired in active.GlobalEventAdditions.FindAll(a => a.ToState == stateName))
        {
            RemoveGlobalEvent(fsmKey, wired.EventName);
        }

        foreach (TransitionRetarget wired in active.TransitionRetargets.FindAll(t => t.NewToState == stateName || t.NewStateName == stateName))
        {
            EnableTransition(fsmKey, wired.StateName, wired.EventName);
        }

        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            // PlayMaker holds the state it is running as a direct reference, not by name, so an instance
            // sitting in this state keeps running it after the removal and can never re-enter it once it
            // leaves. Nothing here can fix that without forcing the FSM into some other state and changing
            // what the game does, so say so and delete anyway - it's what was asked for.
            if (fsm.ActiveStateName == stateName)
            {
                _logger.LogWarning($"[FsmMaster] Fsm '{fsm.Name}' is in state '{stateName}' right now; it will finish running that state and can't return to it once removed.");
            }

            fsm.RemoveState(stateName);
        }

        // Everything that only ever described this state. The pristine counterparts go too: an added
        // state's action array, node position and color were never anything a Reset would need to put back.
        active.StateAdditions.Remove(addition);
        active.StatePositions.RemoveAll(p => p.StateName == stateName);
        active.StateColors.RemoveAll(c => c.StateName == stateName);
        active.ActionStructureOps.RemoveAll(op => op.StateName == stateName);
        active.ActionReorders.RemoveAll(r => r.StateName == stateName);
        active.ActionFieldOverrides.RemoveAll(o => o.StateName == stateName);
        active.ActionFieldBindings.RemoveAll(b => b.StateName == stateName);
        active.ActionEnabledOverrides.RemoveAll(o => o.StateName == stateName);
        active.SequencerOverrides.RemoveAll(s => s.StateName == stateName);
        active.DisabledStates.Remove(stateName);

        if (_pristine.TryGetValue(fsmKey, out FsmPristineSnapshot? snapshot))
        {
            snapshot.AddedStates.Remove(stateName);
            snapshot.OriginalValues.StatePositions.RemoveAll(p => p.StateName == stateName);
            snapshot.OriginalValues.StateColors.RemoveAll(c => c.StateName == stateName);
            snapshot.OriginalActionOrders.Remove(stateName);
            snapshot.NeuteredActionIndices.Remove(stateName);
        }

        // An added state's node position and color live in the edit set (see ApplyStatePositionOverride), so
        // there is normally nothing here to drop - except for a layout loaded from disk that still names this
        // state, which would otherwise keep trying to place a state that no longer exists.
        RemoveLayoutEntriesForState(fsmKey, stateName);

        PruneActiveEditSetIfEmpty(fsmKey);

        // One step per thing undone, same shape RemoveEvent's own cascade already records: this entry
        // re-creates the state and each unwiring above left its own entry underneath, so walking Undo back
        // rebuilds the state first and then everything that pointed at it. The actions it held are the one
        // part that doesn't come back - their ops were dropped rather than remembered, and a replayed
        // action-undo entry for a state whose op history has gone finds nothing to undo and stops
        // (UndoLastActionStructureOp), which is the same accepted gap RemoveAction already documents.
        PushUndo(fsmKey, () => AddState(fsmKey, stateName, addition.X, addition.Y, out _));
        BumpActionDataRevisionsForFsm(fsmKey);
        BumpStateStructureGeneration();
        BumpEditGeneration();
    }

    // Whether this state exists on fsmKey only because FsmMaster created it - which is what decides
    // whether the graph's right-click deletes it or disables it, the same "added things are deleted,
    // authored things are disabled" split the Events and Variables tabs already draw.
    public bool IsAddedState(string fsmKey, string stateName) =>
        GetActiveEditSet(fsmKey)?.StateAdditions.Exists(a => a.StateName == stateName) ?? false;

    // A name no state on this FSM is using yet, for the graph gesture that creates one without asking for
    // a name first. Counts up rather than reusing a gap, so two states created in a row never swap names
    // when the first is deleted.
    public string GenerateStateName(string fsmKey)
    {
        const string baseName = "New State";
        Fsm? sample = GetLiveInstances(fsmKey).FirstOrDefault();
        if (sample == null || sample.GetState(baseName) == null)
        {
            return baseName;
        }

        for (int suffix = 2; ; suffix++)
        {
            string candidate = $"{baseName} {suffix}";
            if (sample.GetState(candidate) == null)
            {
                return candidate;
            }
        }
    }

    // ---- State layout ----
    //
    // Everything in this section records into an FsmLayoutSet rather than an FsmEditSet: FsmState.Position
    // and FsmState.ColorIndex are metadata PlayMaker's runtime never acts on, so none of it is an edit. It
    // still goes through the same undo machinery (a mis-drag is one Undo away) and the same per-instance
    // apply shape, but it is saved, loaded and reset on its own - see FsmLayoutStore, and ResetLayout below
    // for the counterpart to ResetFsm.

    // Moves one state's node to (x, y) in PlayMaker's own editor-canvas space on every live instance
    // sharing fsmKey - the graph overlay's drag-a-node entry point.
    public void MoveState(string fsmKey, string stateName, float x, float y)
    {
        Vector2? previous = GetCurrentStatePosition(fsmKey, stateName);

        var move = new StatePositionOverride { StateName = stateName, X = x, Y = y };
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            ApplyStatePositionOverride(fsmKey, fsm, move);
        }

        if (previous.HasValue)
        {
            PushUndo(fsmKey, () => MoveState(fsmKey, stateName, previous.Value.x, previous.Value.y));
        }
    }

    // The group counterpart to MoveState, for a multi-state selection dragged as one (see
    // FsmGraphOverlay's node drag): every node moves and the whole thing undoes in ONE history step, for
    // the same reason ResetLayout/RestoreLayout are one step rather than one per state - a per-state entry
    // would make Undo walk a rearranged layout back a node at a time, and, since each of those replays
    // pushes its own counterpart, leave the redo stack describing a partial layout that never existed.
    public void MoveStates(string fsmKey, List<StatePositionOverride> moves)
    {
        if (moves.Count == 0)
        {
            return;
        }

        // Every "where it was" is read before anything is written: the counterpart has to describe the
        // layout as it stood before this whole group moved, not part-way through applying it.
        var previous = new List<StatePositionOverride>(moves.Count);
        foreach (StatePositionOverride move in moves)
        {
            Vector2? before = GetCurrentStatePosition(fsmKey, move.StateName);
            if (before.HasValue)
            {
                previous.Add(new StatePositionOverride { StateName = move.StateName, X = before.Value.x, Y = before.Value.y });
            }
        }

        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            foreach (StatePositionOverride move in moves)
            {
                ApplyStatePositionOverride(fsmKey, fsm, move);
            }
        }

        if (previous.Count > 0)
        {
            PushUndo(fsmKey, () => MoveStates(fsmKey, previous));
        }
    }

    // Whether this key's graph has been arranged or recoloured at all - what the Edit menu's Reset Layout
    // row reports "nothing to do" off, and the same question the auto-save flush answers by writing a file
    // or deleting one.
    public bool HasLayoutOverrides(string fsmKey) =>
        _layouts.TryGetValue(fsmKey, out FsmLayoutSet? layout) && !layout.IsEmpty;

    // Puts every node this session moved or recoloured back the way the FSM authored it, dropping the
    // overrides rather than recording moves to the original coordinates - so a layout dialled all the way
    // back reports as unarranged again instead of leaving no-op entries behind in every save from then on.
    // Every actual edit is left alone, which is the whole reason this exists next to ResetFsm.
    //
    // The layout is reset (and restored) as ONE history step, not one per state: pushing a per-state
    // entry would make Undo walk a rearranged graph back a node at a time, and - since each of those
    // replays would push its own counterpart - leave the redo stack describing a partial layout that
    // never existed. RestoreLayout below is the exact mirror, so each direction records exactly one
    // counterpart, which is what Replay's own bookkeeping expects (see its comment).
    public void ResetLayout(string fsmKey)
    {
        if (!_layouts.TryGetValue(fsmKey, out FsmLayoutSet? layout) || layout.IsEmpty)
        {
            return;
        }

        FsmLayoutSet undone = layout.Copy();

        if (_layoutPristine.TryGetValue(fsmKey, out FsmLayoutSet? original))
        {
            foreach (Fsm fsm in GetLiveInstances(fsmKey))
            {
                foreach (StatePositionOverride position in original.StatePositions)
                {
                    RestoreStatePosition(fsm, position);
                }

                foreach (StateColorOverride color in original.StateColors)
                {
                    RestoreStateColor(fsm, color);
                }
            }

            _layoutPristine.Remove(fsmKey);
        }

        _layouts.Remove(fsmKey);

        // Dirty even though there is nothing left to write - an emptied layout deletes its file rather than
        // being left on disk to be reloaded on the next visit (see FsmLayoutStore.Save).
        MarkLayoutDirty(fsmKey);
        PushUndo(fsmKey, () => RestoreLayout(fsmKey, undone));
        BumpEditGeneration();
    }

    // Reapplies a whole captured layout in one step - only ever reached as ResetLayout's counterpart, so
    // it records exactly one of its own (a fresh move by hand goes through MoveState instead).
    private void RestoreLayout(string fsmKey, FsmLayoutSet layout)
    {
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            foreach (StatePositionOverride move in layout.StatePositions)
            {
                ApplyStatePositionOverride(fsmKey, fsm, move);
            }

            foreach (StateColorOverride color in layout.StateColors)
            {
                ApplyStateColorOverride(fsmKey, fsm, color);
            }
        }

        PushUndo(fsmKey, () => ResetLayout(fsmKey));
    }

    // Applies one state move to a single live Fsm instance, capturing where the state started on first
    // touch. Unlike DisableState there's no IsInitialized guard: Position is a plain serialized field on
    // FsmState, readable and writable without forcing the action-array deserialization an uninitialized
    // instance would otherwise be dragged through.
    public void ApplyStatePositionOverride(string fsmKey, Fsm fsm, StatePositionOverride move)
    {
        FsmState? state = fsm.GetState(move.StateName);
        if (state == null)
        {
            _logger.LogWarning($"[FsmMaster] State '{move.StateName}' not found on fsm '{fsm.Name}'; skipping move.");
            return;
        }

        Rect authored = state.Position;

        // A state FsmMaster created is described entirely by the edit set that created it, so its node
        // position belongs there too - a layout entry naming it would name a state that doesn't exist
        // wherever the layout is loaded without those edits. Every other state's position is layout.
        if (IsAddedState(fsmKey, move.StateName))
        {
            FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);
            if (!snapshot.OriginalValues.StatePositions.Exists(p => p.StateName == move.StateName))
            {
                snapshot.OriginalValues.StatePositions.Add(new StatePositionOverride
                {
                    StateName = move.StateName,
                    X = authored.x,
                    Y = authored.y,
                });
            }

            FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
            active.StatePositions.RemoveAll(p => p.StateName == move.StateName);
            active.StatePositions.Add(move);
        }
        else
        {
            FsmLayoutSet pristine = GetOrCreateLayoutPristine(fsmKey);
            if (!pristine.StatePositions.Exists(p => p.StateName == move.StateName))
            {
                pristine.StatePositions.Add(new StatePositionOverride
                {
                    StateName = move.StateName,
                    X = authored.x,
                    Y = authored.y,
                });
            }

            FsmLayoutSet layout = GetOrCreateLayout(fsmKey);
            layout.StatePositions.RemoveAll(p => p.StateName == move.StateName);
            layout.StatePositions.Add(move);
            MarkLayoutDirty(fsmKey);
        }

        SetStatePosition(state, move.X, move.Y);
        BumpEditGeneration();
    }

    private static void RestoreStatePosition(Fsm fsm, StatePositionOverride original)
    {
        FsmState? state = fsm.GetState(original.StateName);
        if (state != null)
        {
            SetStatePosition(state, original.X, original.Y);
        }
    }

    // Only the corner moves - the authored width is left alone and the height is ignored by the graph
    // entirely (node height is content-driven, see FsmGraphOverlay.ComputeNodeWorldHeight), so both are
    // read back off the live rect rather than carried in the edit.
    private static void SetStatePosition(FsmState state, float x, float y)
    {
        Rect position = state.Position;
        state.Position = new Rect(x, y, position.width, position.height);
    }

    private Vector2? GetCurrentStatePosition(string fsmKey, string stateName)
    {
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            FsmState? state = fsm.GetState(stateName);
            if (state != null)
            {
                return state.Position.position;
            }
        }

        return null;
    }

    // ---- State color ----

    // How many colors a state can be given - PlayMaker's own palette size, which is what FsmState.ColorIndex
    // indexes into. Fixed rather than read off the loader's IFsmGraphColorConfig: that palette is FsmMaster's
    // own re-tintable rendering of these eight, so it's the one that has to match this, not the other way
    // round.
    public const int StateColorCount = 8;

    // Recolours one state's node on every live instance sharing fsmKey - the state panel's color swatch
    // entry point. FsmState.ColorIndex is editor metadata the PlayMaker runtime only tints its own debug
    // GUI with, so like MoveState this changes nothing about how the FSM behaves; it goes through the same
    // machinery anyway so a colored-up graph saves, undoes and resets alongside the edits it was marking up.
    public void SetStateColor(string fsmKey, string stateName, int colorIndex)
    {
        int? previous = GetStateColorIndex(fsmKey, stateName);

        var color = new StateColorOverride { StateName = stateName, ColorIndex = colorIndex };
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            ApplyStateColorOverride(fsmKey, fsm, color);
        }

        if (previous.HasValue)
        {
            int restored = previous.Value;
            PushUndo(fsmKey, () => SetStateColor(fsmKey, stateName, restored));
        }
    }

    // What color a state is showing right now, read off the first live instance that has it - null for a
    // key with no live instance carrying that state, which is what the UI shows a swatch for at all off.
    public int? GetStateColorIndex(string fsmKey, string stateName)
    {
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            FsmState? state = fsm.GetState(stateName);
            if (state != null)
            {
                return Mathf.Clamp(state.ColorIndex, 0, StateColorCount - 1);
            }
        }

        return null;
    }

    // Applies one recolour to a single live Fsm instance, capturing the authored color on first touch. No
    // IsInitialized guard, same as ApplyStatePositionOverride: ColorIndex is a plain serialized field on
    // FsmState, readable and writable without forcing the action-array deserialization an uninitialized
    // instance would otherwise be dragged through.
    public void ApplyStateColorOverride(string fsmKey, Fsm fsm, StateColorOverride color)
    {
        FsmState? state = fsm.GetState(color.StateName);
        if (state == null)
        {
            _logger.LogWarning($"[FsmMaster] State '{color.StateName}' not found on fsm '{fsm.Name}'; skipping recolour.");
            return;
        }

        // Same split as ApplyStatePositionOverride above, for the same reason - see its comment.
        if (IsAddedState(fsmKey, color.StateName))
        {
            FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);
            if (!snapshot.OriginalValues.StateColors.Exists(c => c.StateName == color.StateName))
            {
                snapshot.OriginalValues.StateColors.Add(new StateColorOverride
                {
                    StateName = color.StateName,
                    ColorIndex = state.ColorIndex,
                });
            }

            FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
            active.StateColors.RemoveAll(c => c.StateName == color.StateName);
            active.StateColors.Add(color);
        }
        else
        {
            FsmLayoutSet pristine = GetOrCreateLayoutPristine(fsmKey);
            if (!pristine.StateColors.Exists(c => c.StateName == color.StateName))
            {
                pristine.StateColors.Add(new StateColorOverride
                {
                    StateName = color.StateName,
                    ColorIndex = state.ColorIndex,
                });
            }

            FsmLayoutSet layout = GetOrCreateLayout(fsmKey);
            layout.StateColors.RemoveAll(c => c.StateName == color.StateName);
            layout.StateColors.Add(color);
            MarkLayoutDirty(fsmKey);
        }

        state.ColorIndex = Mathf.Clamp(color.ColorIndex, 0, StateColorCount - 1);
        BumpEditGeneration();
    }

    private static void RestoreStateColor(Fsm fsm, StateColorOverride original)
    {
        FsmState? state = fsm.GetState(original.StateName);
        if (state != null)
        {
            state.ColorIndex = original.ColorIndex;
        }
    }

    // ---- Layout persistence ----

    // What fsmKey's graph currently looks like, or null if it has never been arranged - the read side for a
    // caller that wants to inspect or export a layout without going through the store.
    public FsmLayoutSet? GetLayout(string fsmKey) =>
        _layouts.TryGetValue(fsmKey, out FsmLayoutSet? layout) ? layout : null;

    // Reads fsmKey's stored layout and applies it, once per key per session. Called when a tab is opened for
    // the key (see FsmTabManager) rather than for every FSM a scene scan discovers: a layout is only ever
    // observable through the graph, and one file probe per FSM in the room - most of which are never looked
    // at - is not worth paying on every scene load.
    //
    // Nothing happens with auto-load off. A layout arranged by hand this session still applies to every
    // later instance of its key either way (see ReconcileAndApplyLiveInstance); the switch only decides
    // whether one is read back from a previous session.
    public void EnsureLayoutLoaded(string fsmKey)
    {
        // Opening a tab is also the first moment a pinned key becomes something the activation hooks
        // have to recognise (see _pinnedBaseKeys), whether or not a layout exists for it.
        NoteKeyOfInterest(fsmKey);

        if (_layoutSaveConfig is not { AutoLoad.Value: true } || !_layoutLoadAttempted.Add(fsmKey))
        {
            return;
        }

        FsmLayoutSet? stored;
        try
        {
            stored = FsmLayoutStore.Load(fsmKey);
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"[FsmMaster] Couldn't read the saved graph layout for '{fsmKey}' from '{FsmLayoutStore.GetFilePath(fsmKey)}': {ex.Message}");
            return;
        }

        if (stored == null || stored.IsEmpty)
        {
            return;
        }

        ApplyLayoutSet(stored);
        _logger.LogInfo($"[FsmMaster] Applied the saved graph layout for '{fsmKey}': {stored.StatePositions.Count} position(s), {stored.StateColors.Count} color(s).");
    }

    // Applies a whole layout to every live instance of its key and records it as the layout now in effect.
    // Entries are snapshotted first for the same reason ApplyEditSet snapshots its lists: layout is very
    // often the exact instance the per-state applies below are about to add to.
    //
    // markChanged separates the two callers: replaying what was just read off disk must not write it back
    // out again (auto-load would otherwise re-save on every scene load, forever), while a layout the user
    // pasted in is a change like any other and should be saved if auto-save is on.
    //
    // Entries are merged per state rather than replacing the layout wholesale, matching how pasting an edit
    // set applies on top of what's there: a state the incoming layout doesn't mention keeps where it is.
    public void ApplyLayoutSet(FsmLayoutSet layout, bool markChanged = false)
    {
        var positions = layout.StatePositions.ToArray();
        var colors = layout.StateColors.ToArray();

        bool wasApplyingStored = _applyingStoredLayout;
        _applyingStoredLayout = true;
        try
        {
            foreach (Fsm fsm in GetLiveInstances(layout.FsmKey))
            {
                foreach (StatePositionOverride position in positions)
                {
                    ApplyStatePositionOverride(layout.FsmKey, fsm, position);
                }

                foreach (StateColorOverride color in colors)
                {
                    ApplyStateColorOverride(layout.FsmKey, fsm, color);
                }
            }

            // Recorded even with no live instance to write through: the key's tab can be open while its FSM
            // is between rooms, and ReconcileAndApplyLiveInstance is what puts this onto the next instance.
            // Repeats what the applies above already did where there was an instance, and skips a state
            // FsmMaster added the same way they do - a stored layout naming one (this session's edits happen
            // to have created a state of that name) belongs to the edit set that created it, not here.
            FsmLayoutSet active = GetOrCreateLayout(layout.FsmKey);
            foreach (StatePositionOverride position in positions)
            {
                if (IsAddedState(layout.FsmKey, position.StateName))
                {
                    continue;
                }

                active.StatePositions.RemoveAll(p => p.StateName == position.StateName);
                active.StatePositions.Add(position);
            }

            foreach (StateColorOverride color in colors)
            {
                if (IsAddedState(layout.FsmKey, color.StateName))
                {
                    continue;
                }

                active.StateColors.RemoveAll(c => c.StateName == color.StateName);
                active.StateColors.Add(color);
            }

            if (active.IsEmpty)
            {
                _layouts.Remove(layout.FsmKey);
            }
        }
        finally
        {
            _applyingStoredLayout = wasApplyingStored;
        }

        // After the flag is back, since MarkLayoutDirty is exactly what it suppresses.
        if (markChanged)
        {
            MarkLayoutDirty(layout.FsmKey);
        }
    }

    // One instance's worth of the above - the path a respawned or newly cloned instance takes, where the
    // layout is already known and only this Fsm is missing it.
    private void ApplyLayoutToInstance(string fsmKey, Fsm fsm, FsmLayoutSet layout)
    {
        var positions = layout.StatePositions.ToArray();
        var colors = layout.StateColors.ToArray();

        bool wasApplyingStored = _applyingStoredLayout;
        _applyingStoredLayout = true;
        try
        {
            foreach (StatePositionOverride position in positions)
            {
                ApplyStatePositionOverride(fsmKey, fsm, position);
            }

            foreach (StateColorOverride color in colors)
            {
                ApplyStateColorOverride(fsmKey, fsm, color);
            }
        }
        finally
        {
            _applyingStoredLayout = wasApplyingStored;
        }
    }

    // Drops everything either half of the layout bookkeeping records about one state - for a state that has
    // just been deleted, where an entry left behind would be reapplied against every later instance and
    // written back out on every save.
    private void RemoveLayoutEntriesForState(string fsmKey, string stateName)
    {
        bool changed = false;
        if (_layouts.TryGetValue(fsmKey, out FsmLayoutSet? layout))
        {
            int removed = layout.StatePositions.RemoveAll(p => p.StateName == stateName);
            removed += layout.StateColors.RemoveAll(c => c.StateName == stateName);
            changed = removed > 0;

            if (layout.IsEmpty)
            {
                _layouts.Remove(fsmKey);
            }
        }

        if (_layoutPristine.TryGetValue(fsmKey, out FsmLayoutSet? pristine))
        {
            pristine.StatePositions.RemoveAll(p => p.StateName == stateName);
            pristine.StateColors.RemoveAll(c => c.StateName == stateName);
        }

        if (changed)
        {
            MarkLayoutDirty(fsmKey);
        }
    }

    private FsmLayoutSet GetOrCreateLayout(string fsmKey)
    {
        if (!_layouts.TryGetValue(fsmKey, out FsmLayoutSet? layout))
        {
            layout = new FsmLayoutSet { FsmKey = fsmKey };
            _layouts[fsmKey] = layout;
        }

        return layout;
    }

    private FsmLayoutSet GetOrCreateLayoutPristine(string fsmKey)
    {
        if (!_layoutPristine.TryGetValue(fsmKey, out FsmLayoutSet? pristine))
        {
            pristine = new FsmLayoutSet { FsmKey = fsmKey };
            _layoutPristine[fsmKey] = pristine;
        }

        return pristine;
    }

    // Queues fsmKey's layout for a write on the next frame. Replaying a stored or undone layout doesn't
    // count - that would write straight back out what was just read in, once per scene load forever.
    private void MarkLayoutDirty(string fsmKey)
    {
        if (_applyingStoredLayout || _layoutSaveConfig is not { AutoSave.Value: true })
        {
            return;
        }

        _layoutsToSave.Add(fsmKey);
    }

    // Writes every queued layout, dropping each key from the queue whether or not its write succeeded - a
    // disk that can't be written to would otherwise be retried every single frame, one log line at a time.
    private void FlushLayoutSaves()
    {
        if (_layoutsToSave.Count == 0)
        {
            return;
        }

        foreach (string fsmKey in _layoutsToSave.ToArray())
        {
            _layoutsToSave.Remove(fsmKey);

            try
            {
                FsmLayoutStore.Save(_layouts.TryGetValue(fsmKey, out FsmLayoutSet? layout)
                    ? layout
                    : new FsmLayoutSet { FsmKey = fsmKey });
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"[FsmMaster] Couldn't save the graph layout for '{fsmKey}' to '{FsmLayoutStore.GetFilePath(fsmKey)}': {ex.Message}");
            }
        }
    }

    // Puts every live instance's node positions and colors back the way its FSM authored them, without
    // touching the recorded layouts - the unload half of the layout's lifetime (see RevertAllForUnload).
    // Without it, a ScriptEngine reload would re-capture the *arranged* positions as if they were the
    // authored ones, and Reset Layout would then have nothing true left to restore.
    private void RestoreAllLayouts()
    {
        foreach (KeyValuePair<string, FsmLayoutSet> entry in _layoutPristine)
        {
            foreach (Fsm fsm in GetLiveInstances(entry.Key))
            {
                foreach (StatePositionOverride position in entry.Value.StatePositions)
                {
                    RestoreStatePosition(fsm, position);
                }

                foreach (StateColorOverride color in entry.Value.StateColors)
                {
                    RestoreStateColor(fsm, color);
                }
            }
        }
    }

    // ---- States ----

    // Applies to every live instance sharing fsmKey - the graph overlay's right-click-to-disable entry
    // point, mirroring the SetVariable/SetActionField "apply to every live instance" shape.
    public void DisableState(string fsmKey, string stateName)
    {
        bool wasAlreadyDisabled = _pristine.TryGetValue(fsmKey, out FsmPristineSnapshot? existing) && existing.NeuteredActionIndices.ContainsKey(stateName);

        bool appliedToAnyInstance = false;
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            FsmState? state = fsm.GetState(stateName);
            appliedToAnyInstance |= state != null && state.IsInitialized;
            DisableState(fsmKey, fsm, stateName);
        }

        // Reported here rather than from the per-instance overload, which PollPendingActivations re-runs
        // every frame until the object activates - warning from there would repeat the same line for as
        // long as the object stays inactive, which for a disabled state on something the player never
        // walks into is indefinitely.
        if (!appliedToAnyInstance)
        {
            _logger.LogWarning($"[FsmMaster] No live instance of '{fsmKey}' has activated yet; state '{stateName}' is recorded as disabled and will be neutered as soon as one does.");
        }

        if (!wasAlreadyDisabled)
        {
            PushUndo(fsmKey, () => EnableState(fsmKey, stateName));
        }
    }

    // Undoes one state's DisableState without resetting every other edit this session - re-enables the
    // actions DisableState neutered and removes the exit action it injected, on every live instance, then
    // clears this state's own bookkeeping once.
    public void EnableState(string fsmKey, string stateName)
    {
        bool isDisabled = _activeEdits.TryGetValue(fsmKey, out FsmEditSet? active) && active.DisabledStates.Contains(stateName);
        if (!isDisabled)
        {
            return;
        }

        // No recorded indices at all is the normal case for a state disabled while every live instance was
        // still inactive: DisableState records the edit set but deliberately touches no actions on an
        // uninitialized instance, so there's nothing to put back and only the bookkeeping below applies.
        if (_pristine.TryGetValue(fsmKey, out FsmPristineSnapshot? snapshot)
            && snapshot.NeuteredActionIndices.TryGetValue(stateName, out List<int>? neuteredIndices))
        {
            foreach (Fsm fsm in GetLiveInstances(fsmKey))
            {
                FsmState? state = fsm.GetState(stateName);

                // An instance that still hasn't activated has nothing disabled on it to restore, and
                // reading its Actions here would force the same null-Fsm deserialization DisableState
                // avoids - see its own IsInitialized guard.
                if (state == null || !state.IsInitialized)
                {
                    continue;
                }

                foreach (int i in neuteredIndices)
                {
                    if (i >= 0 && i < state.Actions.Length)
                    {
                        state.Actions[i].Enabled = true;
                    }
                }

                FsmStateAction? injectedExitAction = state.Actions.FirstOrDefault(a => a is SendExitEventAction);
                if (injectedExitAction != null)
                {
                    int idx = Array.IndexOf(state.Actions, injectedExitAction);
                    if (idx >= 0)
                    {
                        state.RemoveAction(idx);
                    }

                    snapshot.InjectedExitActions.Remove(injectedExitAction);
                }
            }

            snapshot.NeuteredActionIndices.Remove(stateName);
        }

        active!.DisabledStates.Remove(stateName);

        PruneActiveEditSetIfEmpty(fsmKey);
        PushUndo(fsmKey, () => DisableState(fsmKey, stateName));
        BumpActionDataRevision(fsmKey, stateName);
        BumpEditGeneration();
    }

    // Neuters one state on a single live Fsm instance: disables every action that was enabled and injects
    // a synthetic exit action so the state still transitions out via FindExitEvent's chosen event.
    public void DisableState(string fsmKey, Fsm fsm, string stateName)
    {
        FsmState? state = fsm.GetState(stateName);
        if (state == null)
        {
            _logger.LogWarning($"[FsmMaster] State '{stateName}' not found on fsm '{fsm.Name}'; skipping disable.");
            return;
        }

        // Nothing useful can be done to an instance whose owning GameObject has never been active, and
        // trying is actively harmful. FsmState.Actions is lazy: before Fsm.InitData() has run, state.Fsm
        // is still null, so the first read deserializes every action against a null Fsm - which logs
        // "get_actions: Fsm not initialized" plus one "Error Loading Action ... NullReferenceException"
        // per FsmVar/FsmEvent-typed field on every action in the state. InitData() then throws that whole
        // array away and reloads it, so every Enabled=false written here and any exit action injected
        // below would be discarded along with it. The edit set is still recorded below, and
        // FsmActivationPatches re-invokes this once the instance's own Preprocess() has run (InitData()
        // first, then the action init) - by which point there's a real action array to disable.
        if (!state.IsInitialized)
        {
            _pendingActivationFsmKeys.Add(fsmKey);
            RecordDisabledState(fsmKey, stateName);
            return;
        }

        if (state.Actions.Any(a => a is SendExitEventAction))
        {
            return; // this instance was already neutered this session
        }

        FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);

        // Skipped on a catch-up re-invocation (see below) - the first pass already disabled everything
        // that was enabled, so re-scanning "what's currently enabled" here a second time would find
        // nothing and silently overwrite the recorded indices with an empty list, leaving EnableState/
        // ResetFsm unable to restore them.
        if (!snapshot.NeuteredActionIndices.ContainsKey(stateName))
        {
            var disabledByUs = new List<int>();
            for (int i = 0; i < state.Actions.Length; i++)
            {
                if (state.Actions[i].Enabled)
                {
                    state.Actions[i].Enabled = false;
                    disabledByUs.Add(i);
                }
            }

            snapshot.NeuteredActionIndices[stateName] = disabledByUs;
        }

        FsmEvent? exitEvent = FindExitEvent(state);
        if (exitEvent != null)
        {
            var exitAction = new SendExitEventAction(exitEvent);
            state.AddAction(exitAction);
            snapshot.InjectedExitActions.Add(exitAction);
        }
        else
        {
            _logger.LogWarning($"[FsmMaster] State '{stateName}' on fsm '{fsm.Name}' has no CANCEL/FINISHED/NEXT transition and no FsmEvent-valued action field to fall back on; leaving it inert with no exit.");
        }

        RecordDisabledState(fsmKey, stateName);
    }

    private void RecordDisabledState(string fsmKey, string stateName)
    {
        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        if (!active.DisabledStates.Contains(stateName))
        {
            active.DisabledStates.Add(stateName);
        }

        // Disabling a state appends the synthetic exit action that fires its surviving exit event, so the
        // state now sends an event no copy collected before the disable knows about.
        BumpActionDataRevision(fsmKey, stateName);
        BumpEditGeneration();
    }

    // Priority order requested: a real CANCEL/FINISHED/NEXT transition (state-level or global) on the state
    // being neutered, else the last FsmEvent-valued field found while scanning the state's own actions in
    // original order (the same reflection walk FsmDataCollector.CollectActions uses for read-only display).
    // Internal (not private) so the graph overlay can ask "which one transition stays reachable" for a
    // disabled state, using this exact same priority - re-running this against an already-disabled state is
    // safe/idempotent, since SendExitEventAction stores its event in a private field the reflection walk
    // below never sees.
    internal static FsmEvent? FindExitEvent(FsmState state)
    {
        foreach (string candidate in ExitEventPriority)
        {
            // state.Transitions is populated straight from scene deserialization, so a state-level
            // match works even on an FSM that has never run Preprocess. state.Fsm, by contrast, is
            // [NonSerialized] on FsmState and stays null until Fsm.InitData() runs (Preprocess()'s own
            // owning Fsm reference is unrelated to this) - only reachable once the FSM's owning
            // GameObject has been active at least once. Guard the global-transition fallback on
            // state.IsInitialized instead of dereferencing state.Fsm directly (its own getter logs an
            // error and returns null rather than throwing, but calling GetGlobalTransition on that null
            // result would NRE) - an inactive FSM with only a global CANCEL/FINISHED/NEXT transition
            // just can't resolve its exit event yet; see DisableState's own IsInitialized branch for how
            // that gets caught up once the FSM activates.
            FsmTransition? transition = state.GetTransition(candidate)
                ?? (state.IsInitialized ? state.Fsm.GetGlobalTransition(candidate) : null);
            if (transition != null)
            {
                return transition.FsmEvent;
            }
        }

        // Same reason the global-transition fallback above is guarded, and the same guard: reading
        // state.Actions before InitData() has run deserializes every action against a null Fsm, logging a
        // NullReferenceException per event/variable-typed field on each one. An uninitialized state simply
        // has no action fallback available - the whole lookup is retried once its object activates.
        if (!state.IsInitialized)
        {
            return null;
        }

        FsmEvent? lastFound = null;
        foreach (FsmStateAction action in state.Actions)
        {
            foreach (FieldInfo field in action.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public))
            {
                switch (field.GetValue(action))
                {
                    case FsmEvent fsmEvent:
                        lastFound = fsmEvent;
                        break;
                    case FsmEvent[] { Length: > 0 } fsmEvents:
                        // fsmEvents[^1] (System.Index) isn't available on net35.
                        lastFound = fsmEvents[fsmEvents.Length - 1];
                        break;
                }
            }
        }

        return lastFound;
    }

    private sealed class SendExitEventAction : FsmStateAction
    {
        private readonly FsmEvent _exitEvent;

        public SendExitEventAction(FsmEvent exitEvent)
        {
            _exitEvent = exitEvent;
        }

        public override void OnEnter()
        {
            Fsm.Event(_exitEvent);
            Finish();
        }
    }

    // ---- Transitions (also covers "disable an event" and relocating a transition's origin state) ----

    // Applies one transition retarget to a single live Fsm instance: locates the transition (state-level
    // or global), captures the instructions to restore it on first touch, then relocates/retargets it or
    // removes it outright if retarget.NewToState is the disabled marker.
    public void ApplyTransitionRetarget(string fsmKey, Fsm fsm, TransitionRetarget retarget)
    {
        bool isGlobal = string.IsNullOrEmpty(retarget.StateName);
        FsmTransition? transition = isGlobal
            ? fsm.GetGlobalTransition(retarget.EventName)
            : fsm.GetTransition(retarget.StateName, retarget.EventName);

        if (transition == null)
        {
            string where = isGlobal ? "global transitions" : $"state '{retarget.StateName}'";
            _logger.LogWarning($"[FsmMaster] Transition for event '{retarget.EventName}' not found on {where} on fsm '{fsm.Name}'; skipping.");
            return;
        }

        string newEventName = EffectiveNewEventName(retarget);

        FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);
        if (!snapshot.OriginalValues.TransitionRetargets.Exists(t =>
                t.StateName == retarget.StateName && t.EventName == retarget.EventName))
        {
            bool disabling = retarget.NewToState == TransitionRetarget.DisabledMarker;

            // The instructions that would put this transition back exactly as found: locate it at wherever
            // this edit is about to send it (NewStateName/newEventName - or, for a pure disable, nowhere
            // ever moved it, so its own StateName/EventName), and relocate/retarget it back to its original
            // origin, event, and destination.
            snapshot.OriginalValues.TransitionRetargets.Add(new TransitionRetarget
            {
                StateName = disabling ? retarget.StateName : retarget.NewStateName,
                EventName = disabling ? retarget.EventName : newEventName,
                NewStateName = retarget.StateName,
                NewEventName = retarget.EventName,
                NewToState = transition.ToState,
            });
        }

        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        active.TransitionRetargets.RemoveAll(t => t.StateName == retarget.StateName && t.EventName == retarget.EventName);
        active.TransitionRetargets.Add(retarget);
        BumpEditGeneration();

        if (retarget.NewToState == TransitionRetarget.DisabledMarker)
        {
            RemoveTransitionAt(fsm, retarget.StateName, retarget.EventName);
            return;
        }

        RelocateTransition(fsm, retarget.StateName, retarget.NewStateName, retarget.EventName, newEventName, retarget.NewToState);
    }

    // Used only when replaying a pristine snapshot, whose StateName/NewStateName/EventName/NewEventName/
    // NewToState already encode "restore to here" directly (see the capture step above), so this needs no
    // lookup/existence check the way ApplyTransitionRetarget does for new edits.
    private static void RestoreTransition(Fsm fsm, TransitionRetarget original) =>
        RelocateTransition(fsm, original.StateName, original.NewStateName, original.EventName, EffectiveNewEventName(original), original.NewToState);

    // Moves a transition from one origin/event ("" state = global) to another, retargeting/creating it at
    // the new origin/event either way. A relocation stays in effect until something (only ever
    // RestoreTransition today) moves it back - PlayMaker has no notion of a transition remembering where it
    // "really" belongs.
    private static void RelocateTransition(Fsm fsm, string fromStateName, string toStateName, string fromEventName, string toEventName, string newToState)
    {
        if (fromStateName != toStateName || fromEventName != toEventName)
        {
            RemoveTransitionAt(fsm, fromStateName, fromEventName);
        }

        AddOrChangeTransitionAt(fsm, toStateName, toEventName, newToState);
    }

    // Blank NewEventName means "same event as before this edit" - every existing caller (plain ToState
    // retarget, relocate, disable) leaves NewEventName unset; only RetargetTransitionEvent's drag-onto-an-
    // existing-event-node rebind ever sets it to something different from EventName. Internal (not
    // private) so the graph overlay can reconcile its own (frozen at scene-load) snapshot rows against
    // the active edit set's current effective event name when rendering - see FsmGraphOverlay's
    // RebuildNodeLayoutCache.
    internal static string EffectiveNewEventName(TransitionRetarget retarget) =>
        string.IsNullOrEmpty(retarget.NewEventName) ? retarget.EventName : retarget.NewEventName;

    // Retargets a transition's ToState only, applied to every live instance sharing fsmKey - the graph
    // overlay's drag-an-endpoint-onto-a-different-state entry point. stateName == "" targets a global
    // transition, matching the convention used throughout this file.
    public void RetargetTransitionToState(string fsmKey, string stateName, string eventName, string newToState)
    {
        string? previousToState = GetCurrentTransitionToState(fsmKey, stateName, eventName);

        var retarget = new TransitionRetarget
        {
            StateName = stateName,
            EventName = eventName,
            NewStateName = stateName,
            NewToState = newToState,
        };

        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            ApplyTransitionRetarget(fsmKey, fsm, retarget);
        }

        if (previousToState != null)
        {
            PushUndo(fsmKey, () => RetargetTransitionToState(fsmKey, stateName, eventName, previousToState));
        }
    }

    private string? GetCurrentTransitionToState(string fsmKey, string stateName, string eventName)
    {
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            FsmTransition? transition = string.IsNullOrEmpty(stateName)
                ? fsm.GetGlobalTransition(eventName)
                : fsm.GetTransition(stateName, eventName);
            if (transition != null)
            {
                return transition.ToState;
            }
        }

        return null;
    }

    // Applies to every live instance sharing fsmKey - the graph overlay's right-click-to-disable entry
    // point for a single transition (state+event), as opposed to DisableState's whole-state neutering.
    // stateName == "" targets a global transition, matching the convention used throughout this file.
    public void DisableTransition(string fsmKey, string stateName, string eventName)
    {
        bool wasAlreadyDisabled = _pristine.TryGetValue(fsmKey, out FsmPristineSnapshot? existing)
            && existing.OriginalValues.TransitionRetargets.Exists(t => t.NewStateName == stateName && EffectiveNewEventName(t) == eventName);

        var retarget = new TransitionRetarget
        {
            StateName = stateName,
            EventName = eventName,
            NewStateName = stateName,
            NewToState = TransitionRetarget.DisabledMarker,
        };

        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            ApplyTransitionRetarget(fsmKey, fsm, retarget);
        }

        if (!wasAlreadyDisabled)
        {
            PushUndo(fsmKey, () => EnableTransition(fsmKey, stateName, eventName));
        }
    }

    // Undoes one transition's DisableTransition without resetting every other edit this session - looks up
    // the pristine entry captured when it was disabled and restores from it, then drops the bookkeeping for
    // just this one transition.
    public void EnableTransition(string fsmKey, string stateName, string eventName)
    {
        if (!_pristine.TryGetValue(fsmKey, out FsmPristineSnapshot? snapshot))
        {
            return;
        }

        TransitionRetarget? original = snapshot.OriginalValues.TransitionRetargets.Find(t =>
            t.NewStateName == stateName && EffectiveNewEventName(t) == eventName);
        if (original == null)
        {
            return;
        }

        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            RestoreTransition(fsm, original);
        }

        snapshot.OriginalValues.TransitionRetargets.Remove(original);

        if (_activeEdits.TryGetValue(fsmKey, out FsmEditSet? active))
        {
            active.TransitionRetargets.RemoveAll(t => t.StateName == stateName && t.EventName == eventName);
        }

        PruneActiveEditSetIfEmpty(fsmKey);
        PushUndo(fsmKey, () => DisableTransition(fsmKey, stateName, eventName));
        BumpEditGeneration();
    }

    // The destination a disabled transition pointed at before it was disabled, or null if this state/event
    // has no disable recorded. Disabling removes the transition from the live FSM outright (see
    // ApplyTransitionRetarget), so a fresh collection of the FSM no longer describes it at all - the graph
    // needs this to keep drawing the greyed-out row that the right-click to re-enable is aimed at. Keyed the
    // same way EnableTransition looks its own entry up, so the two can never disagree about which pristine
    // entry belongs to a given state/event.
    public string? GetDisabledTransitionOriginalToState(string fsmKey, string stateName, string eventName)
    {
        if (!_pristine.TryGetValue(fsmKey, out FsmPristineSnapshot? snapshot))
        {
            return null;
        }

        TransitionRetarget? original = snapshot.OriginalValues.TransitionRetargets.Find(t =>
            t.NewStateName == stateName && EffectiveNewEventName(t) == eventName);
        return original?.NewToState;
    }

    // Rebuilt wholesale from the active edit sets rather than maintained at each call site that disables or
    // re-enables a transition. Every one of those paths already funnels through BumpEditGeneration - the
    // graph's own right-click, Undo/Redo, Reset, an imported edit set, and a persisted one reapplied on
    // scene load alike - so hanging the rebuild there is what makes the index cover all of them instead of
    // just the two obvious ones. Edit sets are small and this only runs when an edit actually changes
    // something, so walking them is cheaper than getting the incremental bookkeeping subtly wrong.
    private void RefreshDisabledTransitionIndex()
    {
        _disabledTransitionSlots.Clear();
        foreach (FsmEditSet editSet in _activeEdits.Values)
        {
            foreach (TransitionRetarget retarget in editSet.TransitionRetargets)
            {
                if (retarget.NewToState == TransitionRetarget.DisabledMarker)
                {
                    _disabledTransitionSlots.Add((retarget.StateName, retarget.EventName));
                }
            }
        }

        FsmEventDispatchBridge.Listening = _disabledTransitionSlots.Count > 0;
    }

    // Fed by each loader's Fsm.ProcessEvent hook (see FsmEventDispatchBridge), i.e. once PlayMaker has had
    // its chance to transition on the event and either did or didn't.
    //
    // Disabling a transition removes it outright (see ApplyTransitionRetarget), which leaves the event with
    // nothing to match: PlayMaker drops it silently and the state carries on exactly as it was. For a state
    // whose actions run to completion that's the whole intent of disabling the transition. For a state
    // whose exit *is* that event, though, the action that fired it is usually one that never finishes
    // itself - it fires and waits to be switched out - so the state doesn't just stay put, it stalls with
    // the rest of its actions unreachable, and on a non-sequence state it goes on re-firing the dead event
    // every frame. Finishing that action is what lets the state fall through to whatever came after it,
    // which is the same thing PlayMaker would have done had the action finished on its own.
    //
    // Only the action that actually names the event is finished, never just whichever action happens to be
    // current: FsmState.activeAction is only assigned while entering actions, so an event fired from an
    // action's OnUpdate reads back as the LAST action the state entered rather than the one that fired,
    // and finishing that one would cut short something unrelated. The reflection walk is the same shape
    // FindExitEvent uses over a live state's actions, and runs only once the (state, event) slot has
    // already matched a disabled transition - the overwhelming majority of events never get this far.
    private void OnEventProcessed(Fsm fsm, FsmEvent fsmEvent)
    {
        // A transition did handle it (a global one, or a state-level one on a different instance's copy
        // of this state) - PlayMaker's own switch is pending and there's nothing stalled to unstick.
        if (fsm == null || fsmEvent == null || fsm.IsSwitchingState)
        {
            return;
        }

        FsmState? state = fsm.ActiveState;
        if (state == null)
        {
            return;
        }

        string eventName = fsmEvent.Name;
        if (!_disabledTransitionSlots.Contains((state.Name, eventName))
            && !_disabledTransitionSlots.Contains((string.Empty, eventName)))
        {
            return;
        }

        // The slot index is flattened across every FsmKey, so a match so far only says *some* FSM has this
        // (state, event) disabled. Confirming it's this one costs an FsmKey build, which is why it happens
        // here rather than before the index probe.
        PlayMakerFSM? component = fsm.FsmComponent;
        if (component == null || !IsTransitionDisabledForComponent(component, state.Name, eventName))
        {
            return;
        }

        // ActiveAction and ActiveActions have to be checked separately, and the first is the important
        // one: an action that fires an event from its OnEnter is still mid-OnEnter here, and PlayMaker
        // only adds it to ActiveActions once OnEnter has returned (FsmState.ActivateActions) - so at this
        // point the action that just fired is in ActiveAction alone. ActiveActions covers the other half,
        // an event fired later from OnUpdate.
        FinishIfNamesEvent(state.ActiveAction, fsmEvent);
        foreach (FsmStateAction action in state.ActiveActions)
        {
            FinishIfNamesEvent(action, fsmEvent);
        }
    }

    // Finish() only appends to the state's own finishedActions list (PlayMaker drains it separately in
    // RemoveFinishedActions), so calling it while walking ActiveActions doesn't modify what's being walked.
    private static void FinishIfNamesEvent(FsmStateAction? action, FsmEvent fsmEvent)
    {
        if (action != null && !action.Finished && ActionNamesEvent(action, fsmEvent))
        {
            action.Finish();
        }
    }

    private bool IsTransitionDisabled(string fsmKey, string stateName, string eventName)
    {
        if (!_activeEdits.TryGetValue(fsmKey, out FsmEditSet? active))
        {
            return false;
        }

        foreach (TransitionRetarget retarget in active.TransitionRetargets)
        {
            if (retarget.NewToState == TransitionRetarget.DisabledMarker
                && retarget.EventName == eventName
                && (retarget.StateName == stateName || retarget.StateName.Length == 0))
            {
                return true;
            }
        }

        return false;
    }

    // Whether one live action holds fsmEvent in any of its own FsmEvent-typed fields, array elements
    // included - the same two field shapes FindExitEvent scans for, read here as "is this the action that
    // just fired the event" rather than "what could this state exit on".
    private static bool ActionNamesEvent(FsmStateAction action, FsmEvent fsmEvent)
    {
        foreach (FieldInfo field in action.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public))
        {
            switch (field.GetValue(action))
            {
                case FsmEvent candidate when candidate == fsmEvent:
                    return true;
                case FsmEvent[] candidates:
                    foreach (FsmEvent candidate in candidates)
                    {
                        if (candidate == fsmEvent)
                        {
                            return true;
                        }
                    }

                    break;
            }
        }

        return false;
    }

    // Drag-a-transition-endpoint-onto-an-existing-event-node rebind: relocates the transition identified by
    // (stateName, eventName) to originate from newOwnerStateName ("" = global) and fire under newEventName
    // instead, keeping its current destination (toState - read by the caller from the live transition being
    // dragged, since every live instance is expected to share the same ToState for a given FSM template).
    // Whatever transition previously occupied the (newOwnerStateName, newEventName) slot is deleted first,
    // since PlayMaker only allows one transition per event on a given state/global list.
    public void RetargetTransitionEvent(string fsmKey, string stateName, string eventName, string newOwnerStateName, string newEventName, string toState)
    {
        bool isSameSlot = newOwnerStateName == stateName && newEventName == eventName;

        var retarget = new TransitionRetarget
        {
            StateName = stateName,
            EventName = eventName,
            NewStateName = newOwnerStateName,
            NewEventName = newEventName,
            NewToState = toState,
        };

        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            if (!isSameSlot)
            {
                FsmTransition? conflicting = string.IsNullOrEmpty(newOwnerStateName)
                    ? fsm.GetGlobalTransition(newEventName)
                    : fsm.GetTransition(newOwnerStateName, newEventName);
                if (conflicting != null)
                {
                    RemoveTransitionAt(fsm, newOwnerStateName, newEventName);
                }
            }

            ApplyTransitionRetarget(fsmKey, fsm, retarget);
        }

        // Note: if a conflicting transition occupied (newOwnerStateName, newEventName) and got deleted
        // above, this undo can't bring it back - it only knows how to move the dragged transition back
        // to its own prior slot, not resurrect a different one that was overwritten.
        if (!isSameSlot)
        {
            PushUndo(fsmKey, () => RetargetTransitionEvent(fsmKey, newOwnerStateName, newEventName, stateName, eventName, toState));
        }
    }

    private static void RemoveTransitionAt(Fsm fsm, string stateName, string eventName)
    {
        if (string.IsNullOrEmpty(stateName))
        {
            fsm.RemoveGlobalTransition(eventName);
        }
        else
        {
            fsm.RemoveTransition(stateName, eventName);
        }
    }

    // Retargets the transition at (stateName, eventName) if one already exists there; otherwise creates
    // it fresh, since ChangeTransition/ChangeGlobalTransition return false rather than creating one.
    private static void AddOrChangeTransitionAt(Fsm fsm, string stateName, string eventName, string toState)
    {
        bool isGlobal = string.IsNullOrEmpty(stateName);
        bool changed = isGlobal
            ? fsm.ChangeGlobalTransition(eventName, toState)
            : fsm.ChangeTransition(stateName, eventName, toState);

        if (!changed)
        {
            if (isGlobal)
            {
                fsm.AddGlobalTransition(eventName, toState);
            }
            else
            {
                fsm.AddTransition(stateName, eventName, toState);
            }
        }
    }

    // Creates a state-level transition for an event the state has none for, on every live instance sharing
    // fsmKey - the graph's drag-from-an-event-row gesture, where the row stands for an event the state's own
    // actions fire that nothing here catches. Rejected (and reported, so the caller can say why) rather than
    // silently no-oped when either state name doesn't resolve or the state already has a transition for that
    // event: an existing one is retargeted by dragging its endpoint (RetargetTransitionToState), and
    // PlayMaker allows only one transition per event on a state anyway.
    public bool AddStateTransition(string fsmKey, string stateName, string eventName, string toState, out string failureReason)
    {
        Fsm? sample = GetLiveInstances(fsmKey).FirstOrDefault();
        if (sample == null)
        {
            failureReason = "FSM is not live in this scene";
            return false;
        }

        FsmState? ownerState = sample.GetState(stateName);
        if (ownerState == null)
        {
            failureReason = $"No state named '{stateName}'";
            return false;
        }

        if (sample.GetState(toState) == null)
        {
            failureReason = $"No state named '{toState}'";
            return false;
        }

        if (eventName.Length == 0)
        {
            failureReason = "Event name is empty";
            return false;
        }

        if (ownerState.GetTransition(eventName) != null)
        {
            failureReason = $"'{stateName}' already has a transition for '{eventName}'";
            return false;
        }

        var addition = new StateTransitionAddition { StateName = stateName, EventName = eventName, ToState = toState };
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            ApplyStateTransitionAddition(fsmKey, fsm, addition);
        }

        PushUndo(fsmKey, () => RemoveStateTransition(fsmKey, stateName, eventName));
        failureReason = "";
        return true;
    }

    // Applies one state-transition addition to a single live Fsm instance. Re-applying an addition already
    // present on this instance (a saved set loaded over the same edit made by hand) retargets the existing
    // transition instead of installing a second one for the same event, matching
    // ApplyGlobalEventAddition's own re-apply behavior.
    public void ApplyStateTransitionAddition(string fsmKey, Fsm fsm, StateTransitionAddition addition)
    {
        if (string.IsNullOrEmpty(addition.EventName) || string.IsNullOrEmpty(addition.StateName))
        {
            return;
        }

        if (fsm.GetState(addition.StateName) == null)
        {
            _logger.LogWarning($"[FsmMaster] Transition for event '{addition.EventName}' names missing state '{addition.StateName}' on fsm '{fsm.Name}'; skipping.");
            return;
        }

        if (fsm.GetState(addition.ToState) == null)
        {
            _logger.LogWarning($"[FsmMaster] Transition for event '{addition.EventName}' on state '{addition.StateName}' targets missing state '{addition.ToState}' on fsm '{fsm.Name}'; skipping.");
            return;
        }

        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        active.StateTransitionAdditions.RemoveAll(a => a.StateName == addition.StateName && a.EventName == addition.EventName);
        active.StateTransitionAdditions.Add(addition);

        FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);
        if (!snapshot.AddedStateTransitions.Contains((addition.StateName, addition.EventName)))
        {
            snapshot.AddedStateTransitions.Add((addition.StateName, addition.EventName));
        }

        AddOrChangeTransitionAt(fsm, addition.StateName, addition.EventName, addition.ToState);
        BumpEditGeneration();
    }

    // Deletes a state-level transition AddStateTransition created, on every live instance sharing fsmKey.
    // Only ever removes FsmMaster's own additions - an original transition is disabled via
    // DisableTransition (which keeps it restorable), never deleted here.
    public void RemoveStateTransition(string fsmKey, string stateName, string eventName)
    {
        FsmEditSet? active = GetActiveEditSet(fsmKey);
        StateTransitionAddition? addition = active?.StateTransitionAdditions.Find(a => a.StateName == stateName && a.EventName == eventName);
        if (active == null || addition == null)
        {
            _logger.LogWarning($"[FsmMaster] Transition for event '{eventName}' on state '{stateName}' wasn't added by FsmMaster on fsm key '{fsmKey}'; nothing removed.");
            return;
        }

        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            RemoveTransitionAt(fsm, stateName, eventName);
        }

        active.StateTransitionAdditions.Remove(addition);

        // Any retarget/disable layered on top of this transition dies with it - both the live edit and the
        // pristine entry that would otherwise restore it, since there is nothing left to restore to.
        active.TransitionRetargets.RemoveAll(t => t.StateName == stateName && t.EventName == eventName);
        _pristine.TryGetValue(fsmKey, out FsmPristineSnapshot? snapshot);
        snapshot?.AddedStateTransitions.Remove((stateName, eventName));
        snapshot?.OriginalValues.TransitionRetargets.RemoveAll(t => t.NewStateName == stateName && EffectiveNewEventName(t) == eventName);

        PruneActiveEditSetIfEmpty(fsmKey);
        PushUndo(fsmKey, () => AddStateTransition(fsmKey, stateName, eventName, addition.ToState, out _));
        BumpEditGeneration();
    }

    // ---- Events ----

    // Declares a brand-new event on every live instance sharing fsmKey, with nothing wired to it - the
    // Events tab's add box. Deliberately NOT a global transition: an event and a transition that responds
    // to it are two separate things, and which state (if any) should respond is a question the graph
    // answers better than a text box, by dragging the new event's row onto a state (see AddGlobalEvent).
    // So this only makes the name exist on the FSM, which is enough for an action's event field to name it
    // and for a sender elsewhere to be pointed at it.
    public bool AddEvent(string fsmKey, string eventName, out string failureReason)
    {
        eventName = eventName.Trim();
        if (eventName.Length == 0)
        {
            failureReason = "Event name is empty";
            return false;
        }

        Fsm? sample = GetLiveInstances(fsmKey).FirstOrDefault();
        if (sample == null)
        {
            failureReason = "FSM is not live in this scene";
            return false;
        }

        if (sample.DeclaresEventNamed(eventName))
        {
            failureReason = $"'{eventName}' is already an event here";
            return false;
        }

        var addition = new EventAddition { EventName = eventName };
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            ApplyEventAddition(fsmKey, fsm, addition);
        }

        PushUndo(fsmKey, () => RemoveEvent(fsmKey, eventName));
        failureReason = "";
        return true;
    }

    // Applies one event declaration to a single live Fsm instance. Re-applying a declaration the instance
    // already carries (a saved set loaded over the same edit made by hand) records it without declaring a
    // second one - the FSM's event list is a set of names, not an ordered history.
    public void ApplyEventAddition(string fsmKey, Fsm fsm, EventAddition addition)
    {
        if (string.IsNullOrEmpty(addition.EventName))
        {
            return;
        }

        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        active.EventAdditions.RemoveAll(a => a.EventName == addition.EventName);
        active.EventAdditions.Add(addition);

        FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);

        // Only a declaration this call actually added is ours to take back out again on Reset - an event
        // the FSM already listed (because it was declared by an earlier instance of the same key, or by
        // the global-transition edit below) keeps its declaration.
        if (fsm.AddEventDeclaration(addition.EventName) && !snapshot.AddedEvents.Contains(addition.EventName))
        {
            snapshot.AddedEvents.Add(addition.EventName);
        }

        BumpEditGeneration();
    }

    // Deletes an event AddEvent declared, on every live instance sharing fsmKey - along with the global
    // transition dragged onto a state for it, if any, since that transition would otherwise be left
    // responding to an event the FSM no longer lists. Only ever removes FsmMaster's own declarations; an
    // event the FSM shipped with is never deleted (its transitions are disabled from the graph instead,
    // which stays revertible).
    public void RemoveEvent(string fsmKey, string eventName)
    {
        FsmEditSet? active = GetActiveEditSet(fsmKey);
        EventAddition? addition = active?.EventAdditions.Find(a => a.EventName == eventName);
        if (active == null || addition == null)
        {
            _logger.LogWarning($"[FsmMaster] Event '{eventName}' wasn't added by FsmMaster on fsm key '{fsmKey}'; nothing removed.");
            return;
        }

        if (active.GlobalEventAdditions.Exists(a => a.EventName == eventName))
        {
            RemoveGlobalEvent(fsmKey, eventName);
        }

        // Same reasoning as the global transition above: a state transition created for this event would
        // otherwise be left responding to an event the FSM no longer lists.
        foreach (StateTransitionAddition added in active.StateTransitionAdditions.FindAll(a => a.EventName == eventName))
        {
            RemoveStateTransition(fsmKey, added.StateName, eventName);
        }

        _pristine.TryGetValue(fsmKey, out FsmPristineSnapshot? snapshot);
        bool removeDeclaration = snapshot?.AddedEvents.Contains(eventName) ?? false;

        if (removeDeclaration)
        {
            foreach (Fsm fsm in GetLiveInstances(fsmKey))
            {
                fsm.RemoveEventDeclaration(eventName);
            }
        }

        active.EventAdditions.Remove(addition);
        snapshot?.AddedEvents.Remove(eventName);

        PruneActiveEditSetIfEmpty(fsmKey);
        PushUndo(fsmKey, () => AddEvent(fsmKey, eventName, out _));
        BumpEditGeneration();
    }

    // Whether this event exists on fsmKey only because FsmMaster declared it (the Events tab's own add
    // box) - the one kind of event row that offers a delete button, same rule added variables follow.
    public bool IsAddedEvent(string fsmKey, string eventName) =>
        GetActiveEditSet(fsmKey)?.EventAdditions.Exists(a => a.EventName == eventName) ?? false;

    // Every event name this FSM knows, as (display, name) pairs for the panel's picker, sorted by name:
    // the events it declares plus every event any of its own transitions fires under, since a transition
    // can name an event the FSM's own list never declared. Scoped to this FSM rather than PlayMaker's
    // process-wide event table on purpose - the table holds every event of every FSM in the game, which
    // is thousands of rows of noise around the handful that mean anything here. An event outside this
    // list is still reachable by typing its name into the field directly, which is also how an event
    // nothing has ever fired gets used for the first time.
    public List<(string DisplayName, string EventName)> GetAvailableEvents(string fsmKey)
    {
        var seen = new HashSet<string>();
        var result = new List<(string DisplayName, string EventName)>();

        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            foreach (FsmEvent declared in fsm.Events)
            {
                if (declared != null && !string.IsNullOrEmpty(declared.Name) && seen.Add(declared.Name))
                {
                    result.Add((declared.Name, declared.Name));
                }
            }

            foreach (FsmTransition transition in fsm.GlobalTransitions)
            {
                if (!string.IsNullOrEmpty(transition.EventName) && seen.Add(transition.EventName))
                {
                    result.Add((transition.EventName, transition.EventName));
                }
            }

            foreach (FsmState state in fsm.States)
            {
                foreach (FsmTransition transition in state.Transitions)
                {
                    if (!string.IsNullOrEmpty(transition.EventName) && seen.Add(transition.EventName))
                    {
                        result.Add((transition.EventName, transition.EventName));
                    }
                }
            }

            // One live instance is enough - duplicates sharing an FsmKey are the same FSM asset, so they
            // declare the same events (same reasoning as GetBindableVariables).
            break;
        }

        result.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    // ---- Global events ----

    // Installs a brand-new global event on every live instance sharing fsmKey, leading to toState - the
    // Events tab's "add global event" entry point. Rejected (and reported, so the tab can say why) rather
    // than silently no-oped when the name is blank, the target state doesn't exist, or the FSM already has
    // a global transition for that event: an existing one is retargeted by dragging its pseudo-node on the
    // graph, not by adding a second transition for the same event, which PlayMaker doesn't allow anyway.
    public bool AddGlobalEvent(string fsmKey, string eventName, string toState, out string failureReason)
    {
        eventName = eventName.Trim();
        if (eventName.Length == 0)
        {
            failureReason = "Event name is empty";
            return false;
        }

        Fsm? sample = GetLiveInstances(fsmKey).FirstOrDefault();
        if (sample == null)
        {
            failureReason = "FSM is not live in this scene";
            return false;
        }

        if (sample.GetState(toState) == null)
        {
            failureReason = $"No state named '{toState}'";
            return false;
        }

        if (sample.GetGlobalTransition(eventName) != null)
        {
            failureReason = $"'{eventName}' is already a global event here";
            return false;
        }

        var addition = new GlobalEventAddition { EventName = eventName, ToState = toState };
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            ApplyGlobalEventAddition(fsmKey, fsm, addition);
        }

        PushUndo(fsmKey, () => RemoveGlobalEvent(fsmKey, eventName));
        failureReason = "";
        return true;
    }

    // Applies one global-event addition to a single live Fsm instance. Re-applying an addition already
    // present on this instance (a saved set loaded over the same edit made by hand) retargets the existing
    // transition instead of installing a second one for the same event.
    public void ApplyGlobalEventAddition(string fsmKey, Fsm fsm, GlobalEventAddition addition)
    {
        if (string.IsNullOrEmpty(addition.EventName))
        {
            return;
        }

        if (fsm.GetState(addition.ToState) == null)
        {
            _logger.LogWarning($"[FsmMaster] Global event '{addition.EventName}' targets missing state '{addition.ToState}' on fsm '{fsm.Name}'; skipping.");
            return;
        }

        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        active.GlobalEventAdditions.RemoveAll(a => a.EventName == addition.EventName);
        active.GlobalEventAdditions.Add(addition);

        FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);

        if (fsm.GetGlobalTransition(addition.EventName) != null)
        {
            fsm.ChangeGlobalTransition(addition.EventName, addition.ToState);
        }
        else
        {
            fsm.AddGlobalEventTransition(addition.EventName, addition.ToState, out bool declaredOnFsm);

            // First instance to actually install it decides whether the declaration is FsmMaster's to
            // remove again - duplicates of one FsmKey share a template, so they answer this identically.
            if (!snapshot.AddedGlobalEvents.ContainsKey(addition.EventName))
            {
                snapshot.AddedGlobalEvents[addition.EventName] = declaredOnFsm;
            }
        }

        BumpEditGeneration();
    }

    // Deletes a global event AddGlobalEvent added, on every live instance sharing fsmKey. Only ever
    // removes FsmMaster's own additions - an original global transition is disabled via DisableTransition
    // (which keeps it restorable), never deleted here.
    public void RemoveGlobalEvent(string fsmKey, string eventName)
    {
        FsmEditSet? active = GetActiveEditSet(fsmKey);
        GlobalEventAddition? addition = active?.GlobalEventAdditions.Find(a => a.EventName == eventName);
        if (active == null || addition == null)
        {
            _logger.LogWarning($"[FsmMaster] Global event '{eventName}' wasn't added by FsmMaster on fsm key '{fsmKey}'; nothing removed.");
            return;
        }

        bool removeDeclaration = _pristine.TryGetValue(fsmKey, out FsmPristineSnapshot? snapshot)
            && snapshot.AddedGlobalEvents.TryGetValue(eventName, out bool declared) && declared;

        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            fsm.RemoveGlobalEventTransition(eventName, removeDeclaration);
        }

        active.GlobalEventAdditions.Remove(addition);

        // Any retarget/disable layered on top of this transition dies with it - both the live edit and the
        // pristine entry that would otherwise restore a transition there is nothing left to restore to.
        active.TransitionRetargets.RemoveAll(t => t.StateName == "" && t.EventName == eventName);
        snapshot?.AddedGlobalEvents.Remove(eventName);
        snapshot?.OriginalValues.TransitionRetargets.RemoveAll(t => t.NewStateName == "" && EffectiveNewEventName(t) == eventName);

        PruneActiveEditSetIfEmpty(fsmKey);
        PushUndo(fsmKey, () => AddGlobalEvent(fsmKey, eventName, addition.ToState, out _));
        BumpEditGeneration();
    }

    // ---- Sequencer ----

    // UI entry point (the Sequencer window's own "apply immediately" convention, matching
    // SetVariable/SetActionField) - install-or-replace applied to every live instance sharing fsmKey.
    public void InstallSequencer(string fsmKey, SequencerOverride seq)
    {
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            InstallSequencer(fsmKey, fsm, seq);
        }
    }

    // seq.ActionIndex is a RANK, not a raw array index: "the Nth action in this state whose type name
    // contains 'Random'" (see FsmActionSequencer.IndexRandomEventAction). A raw array index would shift
    // out from under a second sequencer the moment a first one gets installed elsewhere in the same
    // state (InsertActionAfter shifts every later action's index by one) - rank stays stable regardless,
    // since a synthetic SequenceSendEventAction's own type name never contains "Random" and so never
    // participates in the count. This is what lets a state with more than one Random-event-family action
    // have each one independently installed/updated/removed without disturbing the others.
    public void InstallSequencer(string fsmKey, Fsm fsm, SequencerOverride seq)
    {
        FsmState? state = fsm.GetState(seq.StateName);
        if (state == null)
        {
            _logger.LogWarning($"[FsmMaster] State '{seq.StateName}' not found on fsm '{fsm.Name}'; skipping sequencer install.");
            return;
        }

        if (seq.Pattern.Count == 0)
        {
            _logger.LogWarning($"[FsmMaster] Sequencer pattern for state '{seq.StateName}' on fsm '{fsm.Name}' is empty; skipping.");
            return;
        }

        int idx = FsmActionSequencer.IndexRandomEventAction(state, seq.ActionIndex);
        if (idx < 0)
        {
            _logger.LogWarning($"[FsmMaster] No random-event action at rank {seq.ActionIndex} on state '{seq.StateName}' on fsm '{fsm.Name}'; skipping sequencer install.");
            return;
        }

        // Recorded up front, before the original.State guard below - a fsmKey can have multiple live
        // instances (e.g. several copies of the same enemy in a room), and this bookkeeping is shared
        // across all of them rather than per-instance, so an instance that can't be physically mutated
        // right now shouldn't stop the override from being recorded (and later reapplied via ApplyEditSet)
        // for every instance that can.
        FsmEditSet active = GetOrCreateActiveEditSet(fsmKey);
        active.SequencerOverrides.RemoveAll(s => s.StateName == seq.StateName && s.ActionIndex == seq.ActionIndex);
        active.SequencerOverrides.Add(seq);

        FsmStateAction original = state.Actions[idx];

        // Checked directly on the action rather than via fsm.Preprocessed: that flag was tried first and
        // turned out not to reliably predict this in practice (still saw the NRE below with it reading
        // true), most likely because state.Actions lazily builds its action array on first access -
        // something else in FsmMaster reading Actions before this Fsm's own Preprocess()/Awake() ever
        // runs would leave a fresh, un-Init'd action here even once Preprocessed later flips true.
        // FsmStateAction.State is only ever set by the action's own Init(FsmState) call, which is exactly
        // what PlayMakerFsmOps's InsertActionAfter dereferences, so checking it directly guarantees this
        // can't NRE regardless of why it's still unset. Skip the physical mutation and leave the override
        // recorded above; FsmActivatedPatch (FsmMasterPlugin.cs) reapplies it via ApplyEditSet once this
        // Fsm's own Preprocess() actually runs and Init's every action, so the override still lands on
        // this instance the moment it activates within the same scene - it just can't happen right now.
        if (original.State == null)
        {
            _logger.LogWarning($"[FsmMaster] Fsm '{fsm.Name}' hasn't activated yet (owning object inactive); sequencer override for state '{seq.StateName}' recorded but not installed on this instance.");
            _pendingActivationFsmKeys.Add(fsmKey);
            BumpEditGeneration();
            return;
        }

        // Tears down any sequencer already installed against this exact original action before
        // reinstalling, so this method doubles as a live-update path (reorder/add/remove a block,
        // change loop count) rather than only a one-shot "install if absent" - matched by object
        // reference (not state alone), so replacing this rank's sequencer never disturbs a different
        // rank's independently-installed one in the same state. The empty-pattern check above must stay
        // ahead of this call, or a would-be-empty replace would leave the original action disabled with
        // nothing installed in its place.
        RemoveInstalledSequencerFor(fsmKey, original, restoreOriginalEnabled: false);

        // RemoveInstalledSequencerFor only clears a sequencer this key's own InstalledSequencers
        // bookkeeping still references. A DebugMod savestate reload can desync that bookkeeping from
        // what is physically sitting in the live action array: PruneStaleSnapshotEntries drops the
        // tracked pair whenever the live Fsm object handed back by the fresh post-load rescan doesn't
        // match the one the pair was recorded against, but if the reload actually reused the same
        // live Fsm/state.Actions array untouched (a same-room load doesn't always tear the scene down),
        // the physical SequenceSendEventAction installed before the save is still sitting right where
        // it was even though the bookkeeping just forgot about it. Left in place, the insert below would
        // stack a second sequencer next to it and both would fire Fsm.Event on every state entry, which
        // is indistinguishable from the sequencer "not applying" - so sweep any such orphan out of the
        // array directly before installing, independent of whether bookkeeping remembers it.
        while (idx + 1 < state.Actions.Length && state.Actions[idx + 1] is SequenceSendEventAction)
        {
            state.RemoveAction(idx + 1);
        }

        original.Enabled = false;

        FsmEvent[] pattern = seq.Pattern.Select(FsmEvent.GetFsmEvent).ToArray();
        var sequencer = new SequenceSendEventAction(pattern, seq.RepeatCount, original, state);
        original.InsertActionAfter(sequencer);

        FsmPristineSnapshot snapshot = GetOrCreateSnapshot(fsmKey);
        snapshot.InstalledSequencers.Add((original, sequencer));

        BumpActionDataRevision(fsmKey, seq.StateName);
        BumpEditGeneration();
    }

    // Fully removes the sequencer installed at (stateName, actionRank) and restores the original
    // random-event action's Enabled=true, on every live instance sharing fsmKey - the Sequencer tab's
    // own entry point both for "the pattern list went empty" and for a block's own close button,
    // distinct from a live-update (see InstallSequencer's own RemoveInstalledSequencerFor call, which
    // tears down without restoring since it's about to reinstall a fresh sequencer immediately after).
    // No PushUndo counterpart - InstallSequencer never wired one up either, so sequencer edits stay
    // outside the undo stack.
    public void RemoveSequencer(string fsmKey, string stateName, int actionRank)
    {
        foreach (Fsm fsm in GetLiveInstances(fsmKey))
        {
            FsmState? state = fsm.GetState(stateName);
            if (state == null)
            {
                continue;
            }

            int idx = FsmActionSequencer.IndexRandomEventAction(state, actionRank);
            if (idx < 0)
            {
                continue;
            }

            RemoveInstalledSequencerFor(fsmKey, state.Actions[idx], restoreOriginalEnabled: true);
        }

        if (_activeEdits.TryGetValue(fsmKey, out FsmEditSet? active))
        {
            active.SequencerOverrides.RemoveAll(s => s.StateName == stateName && s.ActionIndex == actionRank);
        }

        PruneActiveEditSetIfEmpty(fsmKey);
        BumpActionDataRevision(fsmKey, stateName);
        BumpEditGeneration();
    }

    // Removes whichever SequenceSendEventAction is currently installed against this exact original
    // action (if any) and drops its FsmPristineSnapshot.InstalledSequencers bookkeeping entry - matched
    // by object reference, not by state alone, so a state with more than one independently-sequenced
    // Random-event-family action never has one's install/remove disturb another's.
    // restoreOriginalEnabled=false is used by InstallSequencer, which is about to disable the original
    // action again immediately anyway; true is used by RemoveSequencer's full "put it back" path.
    private void RemoveInstalledSequencerFor(string fsmKey, FsmStateAction original, bool restoreOriginalEnabled)
    {
        if (!_pristine.TryGetValue(fsmKey, out FsmPristineSnapshot? snapshot))
        {
            return;
        }

        int pairIndex = snapshot.InstalledSequencers.FindIndex(p => p.Original == original);
        if (pairIndex < 0)
        {
            return;
        }

        (FsmStateAction originalAction, FsmStateAction sequencer) = snapshot.InstalledSequencers[pairIndex];
        snapshot.InstalledSequencers.RemoveAt(pairIndex);

        if (restoreOriginalEnabled)
        {
            originalAction.Enabled = true;
        }

        FsmState state = sequencer.State;
        int idx = Array.IndexOf(state.Actions, sequencer);
        if (idx >= 0)
        {
            state.RemoveAction(idx);
        }
    }

    // ---- Snapshot plumbing ----

    private FsmPristineSnapshot GetOrCreateSnapshot(string fsmKey)
    {
        if (!_pristine.TryGetValue(fsmKey, out FsmPristineSnapshot? snapshot))
        {
            snapshot = new FsmPristineSnapshot();
            _pristine[fsmKey] = snapshot;
        }

        return snapshot;
    }

    private FsmEditSet GetOrCreateActiveEditSet(string fsmKey)
    {
        if (!_activeEdits.TryGetValue(fsmKey, out FsmEditSet? set))
        {
            set = new FsmEditSet { FsmKey = fsmKey };
            _activeEdits[fsmKey] = set;
        }

        return set;
    }

    // The core revert engine behind ResetFsm and RevertAllForUnload: puts every live instance in
    // instances back to snapshot's pristine state - reassigns overridden variables/action fields,
    // restores relocated transitions, re-enables actions DisableState neutered, and removes the exit
    // actions and sequencers this class injected.
    private static void RestoreSnapshot(FsmPristineSnapshot snapshot, List<Fsm> instances)
    {
        foreach (Fsm fsm in instances)
        {
            // Restored before every other per-action override below, mirroring ApplyEditSet's own
            // ordering (structural first) - reassigns the exact original array reference captured on
            // this instance's first reorder, so no recomputation is needed here at all.
            foreach (KeyValuePair<string, Dictionary<Fsm, FsmStateAction[]>> entry in snapshot.OriginalActionOrders)
            {
                FsmState? state = fsm.GetState(entry.Key);
                if (state == null)
                {
                    continue;
                }

                if (entry.Value.TryGetValue(fsm, out FsmStateAction[]? original))
                {
                    state.Actions = original;

                    // A state still mid-run holds its executing actions as direct references in its own
                    // ActiveActions list (see RebuildStateActions' matching cleanup) - anything this
                    // restore just took back out of the array has to stop running too, or a user-added
                    // action would keep executing for the rest of the state's visit after a Reset.
                    if (state.Active)
                    {
                        for (int i = state.ActiveActions.Count - 1; i >= 0; i--)
                        {
                            if (Array.IndexOf(original, state.ActiveActions[i]) < 0)
                            {
                                state.ActiveActions.RemoveAt(i);
                            }
                        }
                    }
                }
            }

            // Shrinks every array FsmMaster appended to this session back to its pristine length before
            // the per-element restores below run - AddVariableArrayElement/AddActionFieldArrayElement's
            // appended slots have no pristine VariableOverride/ActionFieldOverride entry of their own
            // (see those methods' own comments), so nothing else here would ever remove them.
            foreach (KeyValuePair<string, int> entry in snapshot.OriginalVariableArrayLengths)
            {
                if (fsm.Variables.FindVariable(entry.Key) is FsmArray array && array.Length > entry.Value)
                {
                    array.Resize(entry.Value);
                }
            }

            foreach (KeyValuePair<(string StateName, int ActionIndex, string FieldName), int> entry in snapshot.OriginalActionFieldArrayLengths)
            {
                FsmState? fieldState = fsm.GetState(entry.Key.StateName);
                if (fieldState == null || entry.Key.ActionIndex < 0 || entry.Key.ActionIndex >= fieldState.Actions.Length)
                {
                    continue;
                }

                FsmStateAction fieldAction = fieldState.Actions[entry.Key.ActionIndex];
                FieldInfo? arrayField = fieldAction.GetType().GetField(entry.Key.FieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (arrayField?.GetValue(fieldAction) is not Array liveArray || liveArray.Length <= entry.Value)
                {
                    continue;
                }

                Array shrunk = Array.CreateInstance(liveArray.GetType().GetElementType()!, entry.Value);
                Array.Copy(liveArray, shrunk, entry.Value);
                arrayField.SetValue(fieldAction, shrunk);
            }

            // Before every value restore below, mirroring ApplyEditSet's own ordering: a field whose
            // reference was changed has to be holding its original object again before the pristine value
            // recorded for it gets written, or the value would land in whatever object the reference change
            // left behind (and, where that object is one of the FSM's variables, in the variable itself).
            foreach (KeyValuePair<(string StateName, int ActionIndex, string FieldName, int ArrayIndex), Dictionary<Fsm, CapturedFieldBinding>> entry
                in snapshot.OriginalActionFieldBindings)
            {
                if (entry.Value.TryGetValue(fsm, out CapturedFieldBinding? originalBinding))
                {
                    RestoreActionFieldBinding(fsm, entry.Key, originalBinding);
                }
            }

            foreach (VariableOverride ov in snapshot.OriginalValues.VariableOverrides)
            {
                NamedVariable? variable = fsm.Variables.FindVariable(ov.Name);
                if (variable == null)
                {
                    continue;
                }

                if (ov.ArrayIndex >= 0)
                {
                    if (variable is FsmArray array && ov.ArrayIndex < array.Length)
                    {
                        AssignArrayElement(array, ov.ArrayIndex, ov.StringValue);
                    }

                    continue;
                }

                AssignNamedVariable(variable, ov.StringValue);
            }

            foreach (ActionFieldOverride ov in snapshot.OriginalValues.ActionFieldOverrides)
            {
                RestoreActionField(fsm, ov);
            }

            foreach (ActionEnabledOverride ov in snapshot.OriginalValues.ActionEnabledOverrides)
            {
                RestoreActionEnabled(fsm, ov);
            }

            foreach (StatePositionOverride original in snapshot.OriginalValues.StatePositions)
            {
                RestoreStatePosition(fsm, original);
            }

            foreach (StateColorOverride original in snapshot.OriginalValues.StateColors)
            {
                RestoreStateColor(fsm, original);
            }

            foreach (TransitionRetarget original in snapshot.OriginalValues.TransitionRetargets)
            {
                RestoreTransition(fsm, original);
            }

            // After the transition restores above, for the same reason the added global events below are:
            // restoring a disabled-then-added transition puts it back before this deletes it for good.
            foreach ((string StateName, string EventName) added in snapshot.AddedStateTransitions)
            {
                fsm.RemoveTransition(added.StateName, added.EventName);
            }

            // After the transition restores above, since restoring a disabled-then-added global event
            // puts its transition back before this deletes it for good.
            foreach (KeyValuePair<string, bool> added in snapshot.AddedGlobalEvents)
            {
                fsm.RemoveGlobalEventTransition(added.Key, added.Value);
            }

            // After the global transitions above, so an event that was declared here and later dragged
            // onto a state has its transition removed before the declaration it fires under goes.
            foreach (string addedEvent in snapshot.AddedEvents)
            {
                fsm.RemoveEventDeclaration(addedEvent);
            }

            // After the field-reference restores above, which have already put every field FsmMaster
            // re-pointed at one of these back on the object it originally held - so nothing is left reading
            // a variable by the time it's deleted.
            foreach (string addedVariable in snapshot.AddedVariables)
            {
                fsm.RemoveVariable(addedVariable);
            }

            // Last of the deletions: every transition FsmMaster created has already been removed and every
            // one it moved has already been put back, so nothing here is still naming a state about to go.
            foreach (string addedState in snapshot.AddedStates)
            {
                fsm.RemoveState(addedState);
            }
        }

        foreach (KeyValuePair<string, List<int>> entry in snapshot.NeuteredActionIndices)
        {
            foreach (Fsm fsm in instances)
            {
                FsmState? state = fsm.GetState(entry.Key);
                if (state == null)
                {
                    continue;
                }

                foreach (int i in entry.Value)
                {
                    if (i >= 0 && i < state.Actions.Length)
                    {
                        state.Actions[i].Enabled = true;
                    }
                }
            }
        }

        foreach (FsmStateAction exitAction in snapshot.InjectedExitActions)
        {
            FsmState state = exitAction.State;
            int idx = Array.IndexOf(state.Actions, exitAction);
            if (idx >= 0)
            {
                state.RemoveAction(idx);
            }
        }

        foreach ((FsmStateAction original, FsmStateAction sequencer) in snapshot.InstalledSequencers)
        {
            original.Enabled = true;
            FsmState state = sequencer.State;
            int idx = Array.IndexOf(state.Actions, sequencer);
            if (idx >= 0)
            {
                state.RemoveAction(idx);
            }
        }
    }

    // ---- Value formatting/parsing shared by variables and action fields ----
    // Every value round-trips as an invariant-culture string (see FsmEditModels) since JsonUtility can't
    // model a polymorphic value field.

    // Internal (not private) so FsmActiveStatePanel can reuse this exact switch as the single source of
    // truth for both "is this value editable" and "what string to display/prefill" - avoids the UI
    // re-implementing its own parallel type check that could drift out of sync with this one.
    internal static bool TryFormatValue(object? value, out string formatted)
    {
        switch (value)
        {
            case NamedVariable nv when SupportedVariableTypes.Contains(nv.VariableType):
                formatted = FormatNamedVariable(nv);
                return true;
            case bool b:
                formatted = b.ToString(CultureInfo.InvariantCulture);
                return true;
            case int i:
                formatted = i.ToString(CultureInfo.InvariantCulture);
                return true;
            case float f:
                formatted = f.ToString("R", CultureInfo.InvariantCulture);
                return true;
            case string s:
                formatted = s;
                return true;
            case Enum e:
                formatted = Convert.ToInt32(e).ToString(CultureInfo.InvariantCulture);
                return true;

            // The two object-holding shapes that aren't NamedVariables (an FsmGameObject parameter is one,
            // and is covered by the case above). Both describe the object they point at as an address in
            // the loaded hierarchy - see FsmDataCollector.DescribeGameObjectValue, which is also what the
            // panel's own rows read, so the two can't drift.
            case FsmOwnerDefault ownerDefault:
                formatted = FsmDataCollector.DescribeGameObjectValue(ownerDefault);
                return true;
            case GameObject gameObject:
                formatted = FsmDataCollector.DescribeGameObjectValue(gameObject);
                return true;
            default:
                formatted = "";
                return false;
        }
    }

    // TryFormatValue for a slot whose declared type is known - the whole-field path always has it in hand.
    // The only difference is a GameObject-holding slot with nothing assigned: a plain GameObject field
    // holding null has no value to type-switch on, but "points at nothing" is still a value it can be
    // edited away from, so its address ("") is read off the declared type instead of refused.
    internal static bool TryFormatSlotValue(Type slotType, object? value, out string formatted)
    {
        if (IsGameObjectSlot(slotType))
        {
            formatted = FsmDataCollector.DescribeGameObjectValue(value);
            return true;
        }

        return TryFormatValue(value, out formatted);
    }

    // Whether a field declared as this type holds a GameObject reference rather than a value of its own.
    // Internal so the panel's "which row helper does this field get" decision (see
    // FsmDataCollector.DescribeGameObjectSlot) reads the same answer this class edits against, exactly as
    // IsEventSlot is shared.
    internal static bool IsGameObjectSlot(Type slotType) =>
        slotType == typeof(FsmGameObject) || slotType == typeof(FsmOwnerDefault) || slotType == typeof(GameObject);

    private static bool TryAssignFieldValue(FsmStateAction action, FieldInfo field, object? currentValue, string stringValue)
    {
        // Ahead of the value switch, since a plain GameObject field with nothing assigned is null and can't
        // be recognised from its value - the mirror of TryFormatSlotValue's own declared-type branch. An
        // address that resolves to nothing loaded leaves the field as it is (see AssignGameObjectSlot).
        if (field.FieldType == typeof(GameObject))
        {
            if (FsmGameObjectPath.TryResolve(stringValue, out GameObject? resolved))
            {
                field.SetValue(action, resolved);
            }

            return true;
        }

        switch (currentValue)
        {
            case NamedVariable nv when SupportedVariableTypes.Contains(nv.VariableType):
                AssignNamedVariable(nv, stringValue);
                return true;
            case bool:
                field.SetValue(action, bool.Parse(stringValue));
                return true;
            case int:
                field.SetValue(action, int.Parse(stringValue, CultureInfo.InvariantCulture));
                return true;
            case float:
                field.SetValue(action, float.Parse(stringValue, CultureInfo.InvariantCulture));
                return true;
            case string:
                field.SetValue(action, stringValue);
                return true;
            case Enum:
                field.SetValue(action, Enum.ToObject(field.FieldType, int.Parse(stringValue, CultureInfo.InvariantCulture)));
                return true;
            case FsmOwnerDefault ownerDefault:
                AssignOwnerDefault(ownerDefault, stringValue);
                return true;
            default:
                return false;
        }
    }

    // Writes one address into an FsmOwnerDefault: the "use owner" sentinel switches the parameter back to
    // targeting the FSM's own GameObject, and anything else makes it a specified-object parameter pointing
    // at that address ("" being the specified-but-nothing case PlayMaker itself allows). Assigning through
    // the inner FsmGameObject rather than replacing it keeps a parameter that reads a variable reading that
    // variable, which is the same rule every other value edit here follows.
    private static void AssignOwnerDefault(FsmOwnerDefault ownerDefault, string stringValue)
    {
        if (FsmGameObjectPath.IsUseOwner(stringValue))
        {
            ownerDefault.OwnerOption = OwnerDefaultOption.UseOwner;
            return;
        }

        if (ownerDefault.GameObject == null || !FsmGameObjectPath.TryResolve(stringValue, out GameObject? resolved))
        {
            return;
        }

        ownerDefault.OwnerOption = OwnerDefaultOption.SpecifyGameObject;
        ownerDefault.GameObject.Value = resolved;
    }

    private static string FormatNamedVariable(NamedVariable variable) => variable.VariableType switch
    {
        VariableType.Float => ((FsmFloat)variable).Value.ToString("R", CultureInfo.InvariantCulture),
        VariableType.Int => ((FsmInt)variable).Value.ToString(CultureInfo.InvariantCulture),
        VariableType.Bool => ((FsmBool)variable).Value.ToString(CultureInfo.InvariantCulture),
        VariableType.String => ((FsmString)variable).Value ?? "",
        VariableType.Vector2 => FormatFloats(((FsmVector2)variable).Value.x, ((FsmVector2)variable).Value.y),
        VariableType.Vector3 => FormatFloats(((FsmVector3)variable).Value.x, ((FsmVector3)variable).Value.y, ((FsmVector3)variable).Value.z),
        VariableType.Rect => FormatFloats(((FsmRect)variable).Value.x, ((FsmRect)variable).Value.y, ((FsmRect)variable).Value.width, ((FsmRect)variable).Value.height),
        VariableType.Quaternion => FormatFloats(((FsmQuaternion)variable).Value.x, ((FsmQuaternion)variable).Value.y, ((FsmQuaternion)variable).Value.z, ((FsmQuaternion)variable).Value.w),
        VariableType.Color => FormatFloats(((FsmColor)variable).Value.r, ((FsmColor)variable).Value.g, ((FsmColor)variable).Value.b, ((FsmColor)variable).Value.a),
        // NamedVariable.ToInt() is a Silksong-only PlayMaker addition (absent from hk1221/hk1432's
        // build - see platform-inventory.md's surface delta table), so this goes through the enum's
        // own boxed Value via Convert.ToInt32 instead, which works identically on every TFM.
        VariableType.Enum => Convert.ToInt32(((FsmEnum)variable).Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        VariableType.GameObject => FsmDataCollector.DescribeGameObjectValue(variable),
        _ => "",
    };

    private static void AssignNamedVariable(NamedVariable variable, string stringValue)
    {
        switch (variable.VariableType)
        {
            case VariableType.Float:
                ((FsmFloat)variable).Value = float.Parse(stringValue, CultureInfo.InvariantCulture);
                break;
            case VariableType.Int:
                ((FsmInt)variable).Value = int.Parse(stringValue, CultureInfo.InvariantCulture);
                break;
            case VariableType.Bool:
                ((FsmBool)variable).Value = bool.Parse(stringValue);
                break;
            case VariableType.String:
                ((FsmString)variable).Value = stringValue;
                break;
            case VariableType.Vector2:
                float[] v2 = ParseFloats(stringValue, 2);
                ((FsmVector2)variable).Value = new Vector2(v2[0], v2[1]);
                break;
            case VariableType.Vector3:
                float[] v3 = ParseFloats(stringValue, 3);
                ((FsmVector3)variable).Value = new Vector3(v3[0], v3[1], v3[2]);
                break;
            case VariableType.Rect:
                float[] r = ParseFloats(stringValue, 4);
                ((FsmRect)variable).Value = new Rect(r[0], r[1], r[2], r[3]);
                break;
            case VariableType.Quaternion:
                float[] q = ParseFloats(stringValue, 4);
                ((FsmQuaternion)variable).Value = new Quaternion(q[0], q[1], q[2], q[3]);
                break;
            case VariableType.Color:
                float[] c = ParseFloats(stringValue, 4);
                ((FsmColor)variable).Value = new Color(c[0], c[1], c[2], c[3]);
                break;
            case VariableType.Enum:
                var fsmEnum = (FsmEnum)variable;
                fsmEnum.Value = (Enum)Enum.ToObject(fsmEnum.EnumType, int.Parse(stringValue, CultureInfo.InvariantCulture));
                break;

            // An address naming nothing currently loaded leaves the variable pointing where it already
            // did, rather than clearing it or throwing. Both ways of getting here are ordinary: a preset
            // saved in one room being loaded in another, and a hand-typed path with a typo in it - and
            // neither is worth wiping a live reference over. "" is the one value that does clear it, since
            // that's the address of "no object" (see FsmGameObjectPath.TryResolve).
            case VariableType.GameObject:
                if (FsmGameObjectPath.TryResolve(stringValue, out GameObject? resolved))
                {
                    ((FsmGameObject)variable).Value = resolved;
                }

                break;
        }
    }

    // string.Join(string, IEnumerable<string>) isn't available on net35 - only the string[] overload is.
    private static string FormatFloats(params float[] values) =>
        string.Join(",", values.Select(v => v.ToString("R", CultureInfo.InvariantCulture)).ToArray());

    private static float[] ParseFloats(string s, int count)
    {
        string[] parts = s.Split(',');
        var result = new float[count];
        for (int i = 0; i < count && i < parts.Length; i++)
        {
            result[i] = float.Parse(parts[i].Trim(), CultureInfo.InvariantCulture);
        }

        return result;
    }
}
