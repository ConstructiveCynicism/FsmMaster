## Changelog

### Unreleased

- New target: Hollow Knight 1.5.12620 (the Unity 6 rebuild). Manual install
  only, from the GitHub release - it is not listed on modlinks.
- An FSM shared by several copies of an object can now be edited on one copy
  only: the Open dropdown offers "(this copy only)" next to "(all N copies)".
  Edits, saves and layouts made from such a tab follow that one copy.
- Graph layouts (node positions and state colors) are saved per FSM and
  reapplied automatically, separately from edit presets; Edit > Reset Layout
  puts them back.
- Silksong: File > Load Prefab browses the game's content catalog and loads
  prefabs and FSM templates that aren't in memory yet.
- Fonts fall back to Unity's built-in font when the OS can't supply one,
  which is what broke the overlay under Proton.
- Silksong's Thunderstore dependency now names the current BepInEx pack
  version.
- Thanks to capitalistspz and Noslepivy for the fixes they contributed.
- Licensing correction: FsmMaster is now licensed as a whole under the EUPL-1.2
  (previously MIT), with FsmUtil attribution restored. See the repository's
  `NOTICE` file for details.

### v0.3.5

- Performance overhaul for the graph overlay

### v0.3.2

- Fixed dependency issues with Debug Mod and FsmUtil

### v0.3.0

- Fixed a bug where same room savestates didn't load FSM edits
- Reset button now clears Sequencers
- Selected state transitions highlight correctly in thin line mode
- UI adjustments and bugfixes
- Adjusted background processes for Architect integration