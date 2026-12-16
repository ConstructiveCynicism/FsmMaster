// SPDX-License-Identifier: EUPL-1.2
using GlobalEnums;
using UnityEngine;

namespace FsmMaster;

// The game-side half of the unattended smoke run (see FsmSmokeTest in Core) for the 1.2.2.1 loader. This
// game build's GameManager.LoadGame is synchronous and returns whether the slot read; the title screen's
// own save-slot button then hides the profile menu and continues into the save, which is reproduced here.
internal sealed class SmokeGame : ISmokeGame
{
    // 1.2.2.1 has no UnsafeInstance, and GameManager.instance falls back to a scene search that logs an
    // error for every frame the manager doesn't exist yet - so the lookup is done here, once a second at
    // most, until it lands.
    private GameManager? _gm;
    private float _nextLookup;

    private GameManager? Gm
    {
        get
        {
            if (_gm == null && Time.realtimeSinceStartup >= _nextLookup)
            {
                _nextLookup = Time.realtimeSinceStartup + 1f;
                _gm = Object.FindObjectOfType<GameManager>();
            }

            return _gm;
        }
    }

    public bool IsAtMainMenu
    {
        get
        {
            GameManager? gm = Gm;
            UIManager? ui = UIManager.instance;
            return gm != null && ui != null
                && gm.gameState == GameState.MAIN_MENU
                && ui.menuState == MainMenuState.MAIN_MENU;
        }
    }

    public bool IsInGameplay
    {
        get
        {
            GameManager? gm = Gm;
            return gm != null && gm.gameState == GameState.PLAYING && gm.IsGameplayScene();
        }
    }

    public string SceneName => Gm?.sceneName ?? "";

    public void BeginLoadSave(int slot)
    {
        GameManager gm = Gm ?? GameManager.instance;
        if (!gm.LoadGame(slot))
        {
            throw new System.InvalidOperationException($"GameManager.LoadGame({slot}) returned false - is there a save in that slot?");
        }

        UIManager.instance.ContinueGame();
        gm.ContinueGame();
    }

    // The old Modding API loads a mod once per process and has nothing like ScriptEngine's reload.
    public bool TryRequestReload() => false;
}
