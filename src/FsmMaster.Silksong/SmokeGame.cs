// SPDX-License-Identifier: EUPL-1.2
using System;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using GlobalEnums;

namespace FsmMaster;

// The game-side half of the unattended smoke run (see FsmSmokeTest in Core) for Silksong. Same shape as
// the Hollow Knight loaders' SmokeGame: read the title screen's state, then load a slot the way its own
// save-slot button does (GameManager.LoadGameFromUI hides the menu, reads the slot asynchronously and
// continues into it). This is also the one loader with a hot reload to exercise - see TryRequestReload.
internal sealed class SmokeGame : ISmokeGame
{
    private const string ScriptEngineGuid = "com.bepis.bepinex.scriptengine";

    public bool IsAtMainMenu
    {
        get
        {
            // SilentInstance, not instance - see FsmMasterPlugin.TryUnlockUiInput for why.
            GameManager? gm = GameManager.SilentInstance;
            UIManager? ui = UIManager.instance;
            return gm != null && ui != null
                && gm.GameState == GameState.MAIN_MENU
                && ui.menuState == MainMenuState.MAIN_MENU;
        }
    }

    public bool IsInGameplay
    {
        get
        {
            GameManager? gm = GameManager.SilentInstance;
            return gm != null && gm.GameState == GameState.PLAYING && gm.IsGameplayScene() && !gm.IsInSceneTransition;
        }
    }

    public string SceneName => GameManager.SilentInstance?.sceneName ?? "";

    public void BeginLoadSave(int slot) => GameManager.instance.LoadGameFromUI(slot);

    // BepInEx.Debug's ScriptEngine reloads every plugin in BepInEx/scripts on a hotkey - which is how this
    // mod is developed, and exactly the unload/reload cycle the Awake/OnDestroy symmetry rule exists for.
    // The same private ReloadPlugins() the hotkey calls is invoked here, found by reflection since
    // ScriptEngine is a dev-time plugin this project doesn't reference. False when ScriptEngine isn't
    // loaded, which is every install except a developer's.
    public bool TryRequestReload()
    {
        if (!Chainloader.PluginInfos.TryGetValue(ScriptEngineGuid, out PluginInfo? info) || info.Instance == null)
        {
            return false;
        }

        MethodInfo? reload = info.Instance.GetType().GetMethod("ReloadPlugins", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (reload == null)
        {
            return false;
        }

        reload.Invoke(info.Instance, Array.Empty<object>());
        return true;
    }
}
