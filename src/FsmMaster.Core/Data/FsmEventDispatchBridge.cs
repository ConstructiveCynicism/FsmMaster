// SPDX-License-Identifier: EUPL-1.2
using System;
using HutongGames.PlayMaker;

namespace FsmMaster;

// "This Fsm has just finished processing an event", forwarded from each loader's own hook on
// Fsm.ProcessEvent (a Harmony postfix on Silksong/hk1221, a MonoMod On.Fsm.ProcessEvent hook on
// hk1315/hk1432/hk1578 - the signature is identical on all five PlayMaker builds). Same shape, and the
// same reason, as FsmStateChangeBridge: Core needs a runtime notification that only a hooking library can
// produce, and Core itself depends on neither Harmony nor MonoMod.
//
// ProcessEvent is where an event either finds a transition or doesn't, and it's the only place that
// distinction is observable - PlayMaker drops an unhandled event silently, with no callback, no return
// value and (on the older PlayMaker builds every Hollow Knight version ships) no OutputEvents/
// OnOutputEvent surface to subscribe to. FsmEditManager uses it to notice a state firing an event whose
// transition FsmMaster has disabled; see its own OnEventProcessed.
//
// Listening is the hot-path guard, and it matters: every loader's hook runs on every event of every live
// FSM in the game, continuously. It stays false until some FSM actually has a disabled transition, so the
// cost of the hook for the overwhelmingly common "nothing is disabled" case is one static bool read
// before the delegate is ever touched. FsmEditManager owns the flag - it is the only subscriber - and
// clears it on unload alongside its own unsubscribe.
public static class FsmEventDispatchBridge
{
    public static bool Listening;

    public static event Action<Fsm, FsmEvent>? EventProcessed;

    public static void RaiseEventProcessed(Fsm instance, FsmEvent fsmEvent) => EventProcessed?.Invoke(instance, fsmEvent);
}
