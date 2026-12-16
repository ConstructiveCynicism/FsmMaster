# FsmMaster for Hollow Knight and Silksong

A live PlayMaker FSM inspector and editor for Hollow Knight and Hollow Knight:
Silksong. View any FSM in the game as an interactive graph, edit its states,
variables, and transitions while the game runs, and save your edits to
reapply them later.

Press `F3` to toggle the overlay. You can bind a key for a monitor only mode.
Both are rebindable in-game via BepInEx's Configuration Manager (Silksong) or
the Modding API's own mod settings menu (Hollow Knight 1.3.1.5/1.4.3.2/1.5.78/1.5.12620);
on Hollow Knight 1.2.2.1, whose Modding API predates in-game settings menus,
rebind by editing the mod's saved settings file directly.

Source code and latest release available at [FsmMaster Github Repository](https://github.com/ConstructiveCynicism/FsmMaster)

For any questions or bug reports, please join the [Modding Discord](https://discord.gg/F6Y5TeFQ8j) or [Speedrunning Discord](https://discord.gg/3JtHPsBjHD).

---
- [FsmMaster for Hollow Knight and Silksong](#fsmmaster-for-hollow-knight-and-silksong)
  - [Features](#features)
  - [Coming Soon](#coming-soon)
  - [Controls](#controls)
    - [Panel Controls](#panel-controls)
    - [Graph Controls](#graph-controls)
    - [State Panel](#state-panel)
    - [Sequencer](#sequencer)
  - [Installation](#installation)
  - [Building and testing](#building-and-testing)
  - [Credits](#credits)
---

## Features
- Graphic, customizable UI with performance toggles for lower-end machines.
- FSM editing and viewing with live information - watch states, variables, and
  transitions update in real time as the FSM actually runs.
- Rebindable hotkeys (see above for how, per platform).
- Savestate support with DebugMod - active FSM edits are saved into and
  restored from savestates automatically.
- Custom RNG sequencing - replace an FSM's random event picks with a fixed,
  ordered sequence you control.
- Hidden variable editing, including variables PlayMaker doesn't normally expose in its own editor.
- Monitoring panel compatible with multiple simultaneous FSMs.
- Interactable graph - click and drag your way through an FSM's states,
  transitions, and events instead of reading raw data.
- Custom config saving/loading, with optional auto-load on scene change.

## Coming Soon
- Adaptive RNG, to make practicing attacks faster based on what you're struggling with
- Timer Mod integration, starting and stopping the timer based on Fsm values
- Sequencers for more actions

## Controls

### Panel Controls
- **Open** - choose an FSM to display.
- **Save** - save edits to file.
- **Load** - load edits from file.
- **Undo** - undo last edit.
- **Reset** - reset FSM to default.
- **Hide** - hide graph.
- **Auto** - load last saved file automatically upon scene change.

### Graph Controls
- **Scroll Wheel** - zoom.
- **Drag** - pan.
- **Click** - select a state, event, or transition.
- **Double Click** - change states.
- **Right Click** - disable a state or transition.
- **Click and Drag from a transition** - retarget it to a different state.

### State Panel
- Edit most basic variable types directly.
- Click the blue dot next to a variable to add it to the monitor panel.

### Sequencer
- Drag events to build a custom sequence, and rearrange them to replace an
  FSM's random event selection with a fixed pattern.

## Installation

| Game | Manager | Manual download | Install to |
|---|---|---|---|
| Silksong | [Thunderstore](https://thunderstore.io/c/hollow-knight-silksong/p/ConstructiveCynicism/FsmMaster) / [Cogfly](https://github.com/Nix-main/Cogfly/releases/latest) | [FsmMaster-silksong.zip](https://github.com/ConstructiveCynicism/FsmMaster/releases/latest/download/FsmMaster-silksong.zip) | `BepInEx/plugins/` |
| Hollow Knight 1.5.12620 (current Steam build) | — (manual only) | [FsmMaster-hk1512620.zip](https://github.com/ConstructiveCynicism/FsmMaster/releases/latest/download/FsmMaster-hk1512620.zip) | `hollow_knight_Data/Managed/Mods/` |
| Hollow Knight 1.5.78 | [Lumafly](https://themulhima.github.io/Lumafly/) / [Scarab](https://github.com/fifty-six/Scarab) | [FsmMaster-hk1578.zip](https://github.com/ConstructiveCynicism/FsmMaster/releases/latest/download/FsmMaster-hk1578.zip) | `hollow_knight_Data/Managed/Mods/` |
| Hollow Knight 1.4.3.2 | — (manual only) | [FsmMaster-hk1432.zip](https://github.com/ConstructiveCynicism/FsmMaster/releases/latest/download/FsmMaster-hk1432.zip) | `hollow_knight_Data/Managed/Mods/` |
| Hollow Knight 1.3.1.5 | — (manual only) | [FsmMaster-hk1315.zip](https://github.com/ConstructiveCynicism/FsmMaster/releases/latest/download/FsmMaster-hk1315.zip) | `hollow_knight_Data/Managed/Mods/` |
| Hollow Knight 1.2.2.1 | — (manual only) | [FsmMaster-hk1221.zip](https://github.com/ConstructiveCynicism/FsmMaster/releases/latest/download/FsmMaster-hk1221.zip) | `hollow_knight_Data/Managed/Mods/` |

Hollow Knight 1.5.12620 is installed by hand only: unzip `FsmMaster-hk1512620.zip` into
`hollow_knight_Data/Managed/Mods/` of a copy of the game with the Modding API for that version
installed. It is not listed on modlinks, so Lumafly and Scarab will not offer it.

> [!IMPORTANT]
> For moderation reasons, the Silksong version requires [Silksong.ModList](https://github.com/silksong-modding/Silksong.ModList) to be installed. This mod is included in the Silksong release download.
If Silksong.ModList is not installed, FsmMaster will silently fail to load.

> [!TIP]
> FsmMaster works standalone, but installing [DebugMod](https://github.com/hk-speedrunning/Silksong.DebugMod) (Silksong) or [DebugMod](https://github.com/TheMulhima/HollowKnight.DebugMod) (Hollow Knight) alongside it gives you
> savestate support - active FSM edits are automatically captured and restored
> when you save or load a savestate. I recommend installing DebugMod for the
> best experience.

## Building and testing

`dotnet build FsmMaster.sln` builds every target. The Hollow Knight targets need the game's own
assemblies: copy `LocalBuild.example.props` to `LocalBuild.props` and point each install root at a
real install (a Debug build then also deploys straight into that install's `Mods/` or
`BepInEx/scripts` folder). Without one, only the Silksong target builds, from NuGet.

A clean build is not evidence that a target works, so there is an unattended in-game check:

```powershell
.	ools\Invoke-SmokeTest.ps1 -Platform all          # or one of: silksong hk1221 hk1315 hk1432 hk1578 hk1512620
.	ools\Invoke-SmokeTest.ps1 -Platform hk1578 -Slot 2 -NoBuild
```

For each target the script builds and deploys the mod, backs up the game's save data, launches the
game with `FSMMASTER_SMOKE=1` in its environment, and waits. Inside the game the mod's own runner
(`FsmSmokeTest.cs`) waits for the title screen, loads the given save slot the way the title screen's
save-slot button does, opens the overlay and a graph tab for an FSM in the room, takes a screenshot,
writes `result.json`, and quits. The script then restores the save data exactly as it was (any file
the run created in the save folder is removed), copies the game's log next to the result, and prints a
pass/fail line per target. Results land in `smoke-results/<timestamp>/<platform>/`.

On Silksong the run also exercises hot reload: with the overlay up, the mod asks ScriptEngine to reload
it in place, and the reloaded instance has to bring the overlay back up on the same room before the
game quits. ScriptEngine's `LoadOnStart` is switched on for the run and restored afterwards.

The runner is compiled into every release but does nothing unless the environment variable is set.

## Credits

- Core development - ConstructiveCynicism
- Contributors - [capitalistspz](https://github.com/capitalistspz) (silencing the GameManager lookup log spam on Silksong), [Noslepivy](https://github.com/Noslepivy) (keeping a transition's cached destination state in step with its retarget)
- FSM edit helpers derived from [Silksong.FsmUtil](https://github.com/silksong-modding/Silksong.FsmUtil) - silksong-modding (EUPL-1.2)
- Graph layout and FSM visualization conventions inspired by [FSMExpress](https://github.com/nesrak1/FSMExpress) - nesrak1
- Built on DebugMod's savestate system - [Silksong.DebugMod](https://github.com/hk-speedrunning/Silksong.DebugMod) / [HollowKnight.DebugMod](https://github.com/TheMulhima/HollowKnight.DebugMod)

## License
> FsmMaster
> Copyright (c) 2026 ConstructiveCynicism
> Licensed under the **[EUPL-1.2](LICENSE)**.

This product includes code derived from Silksong.FsmUtil
Copyright (c) silksong-modding
Licensed under the EUPL-1.2 - https://github.com/silksong-modding/Silksong.FsmUtil
The derived code has been modified by ConstructiveCynicism since 2026-07-20.

Graph layout and FSM visualization conventions inspired by FSMExpress (nesrak1).
Built on Silksong.DebugMod's savestate system.

