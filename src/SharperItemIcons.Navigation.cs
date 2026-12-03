using System;
using EFT.UI;
using HarmonyLib;
using UnityEngine.UI;

namespace Codex.Spt.SharperIcons
{
    public sealed partial class Plugin
    {
        private static readonly string[] NavigationIconPaths =
        {
            "MainMenu/MainMenuButton/Icon",
            "Hideout/HideoutButton/Icon",
            "Character/CharacterButton/Icon",
            "Merchants/MerchantsButton/Icon",
            "FleaMarket/FleaMarketButton/Icon",
            "EditBuild/EditBuildButton/Icon",
            "Handbook/HandbookButton/Icon",
            "Chat/ChatButton/Icon",
            "News/NewsButton/Icon",
            "Settings/SettingsButton/Icon"
        };

        private static void InstallNavigationIconBindings(Harmony harmony)
        {
            var awake = AccessTools.DeclaredMethod(typeof(MenuTaskBar), "Awake", Type.EmptyTypes);
            if (awake == null)
            {
                throw new MissingMethodException(typeof(MenuTaskBar).FullName, "Awake");
            }
            harmony.Patch(awake, postfix: PatchMethod("BindNavigationIcons"));
        }

        private static void BindNavigationIcons(MenuTaskBar __instance)
        {
            var tabs = __instance.transform.Find("Tabs");
            if (tabs == null)
            {
                return;
            }

            foreach (string path in NavigationIconPaths)
            {
                var icon = tabs.Find(path);
                if (icon != null)
                {
                    var image = icon.GetComponent<Image>();
                    if (image != null)
                    {
                        AddInterfaceIcon(image, InterfaceIconGroup.Navigation);
                    }
                }
            }
        }
    }
}
