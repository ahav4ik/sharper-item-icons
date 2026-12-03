using System;
using EFT;
using EFT.UI;
using EFT.UI.Matchmaker;
using HarmonyLib;

namespace Codex.Spt.SharperIcons
{
    public sealed partial class Plugin
    {
        private static void InstallMainMenuIconBindings(Harmony harmony)
        {
            var showMenu = AccessTools.DeclaredMethod(typeof(MenuScreen), "Show",
                new[] { typeof(Profile), typeof(MatchmakerPlayersController), typeof(ESessionMode) });
            if (showMenu == null)
                throw new MissingMethodException(typeof(MenuScreen).FullName, "Show");

            harmony.Patch(showMenu, postfix: PatchMethod("RegisterMainMenuGlyphs"));
        }

        private static void RegisterMainMenuGlyphs(MenuScreen __instance)
        {
            RegisterMainMenuButtonGlyphs(__instance._playerButton);
            RegisterMainMenuButtonGlyphs(__instance._tradeButton);
            RegisterMainMenuButtonGlyphs(__instance._hideoutButton);
            RegisterMainMenuButtonGlyphs(__instance._exitButton);
        }

        private static void RegisterMainMenuButtonGlyphs(DefaultUIButton button)
        {
            if (button == null)
                return;

            AddInterfaceIcon(button._iconImage, InterfaceIconGroup.MainMenu);
            AddInterfaceIcon(button._iconIdleImage, InterfaceIconGroup.MainMenu);
        }
    }
}
