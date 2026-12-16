// SPDX-License-Identifier: EUPL-1.2
using GlobalEnums;

namespace FsmMaster;

// The game-side half of the unattended smoke run (see FsmSmokeTest in Core) for the modern Modding API
// loaders. Reads the same state the title screen's own save-slot buttons act on and loads a save the way
// they do, so a pass here means the mod came up in a room a player could have reached.
internal sealed class SmokeGame : ISmokeGame
{
    public bool IsAtMainMenu
    {
        get
        {
            // UnsafeInstance: GameManager.instance falls back to a scene search that logs an error for
            // every frame the manager doesn't exist yet, which is most of the title sequence.
            GameManager? gm = GameManager.UnsafeInstance;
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
            GameManager? gm = GameManager.UnsafeInstance;
            return gm != null && gm.gameState == GameState.PLAYING && gm.IsGameplayScene() && !gm.IsInSceneTransition;
        }
    }

    public string SceneName => GameManager.UnsafeInstance?.sceneName ?? "";

    public void BeginLoadSave(int slot)
    {
        GameManager gm = GameManager.instance;
#if HK1315
        // 1.3.1.5 predates the asynchronous LoadGame(slot, callback) and the LoadGameFromUI wrapper the
        // later builds added; its LoadGame is synchronous and returns whether the slot read, after which
        // the title screen's own button hides the profile menu and continues into the save.
        if (!gm.LoadGame(slot))
        {
            throw new System.InvalidOperationException($"GameManager.LoadGame({slot}) returned false - is there a save in that slot?");
        }

        UIManager.instance.ContinueGame();
        gm.ContinueGame();
#else
        // Exactly what a save-slot button's click runs: hides the menu, reads the slot asynchronously,
        // then ContinueGame() into it (or back to the main menu if the read failed, which IsInGameplay
        // then never reports and the runner times out on).
        gm.LoadGameFromUI(slot);
#endif
    }

    // The Modding API loads a mod once per process and has nothing like ScriptEngine's reload.
    public bool TryRequestReload() => false;
}
