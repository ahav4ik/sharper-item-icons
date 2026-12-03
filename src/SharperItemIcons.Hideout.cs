using System;
using EFT.Hideout;
using HarmonyLib;
using UnityEngine.UI;

namespace Codex.Spt.SharperIcons
{
    public sealed partial class Plugin
    {
        private static void InstallHideoutIconBindings(Harmony harmony)
        {
            var show = AccessTools.DeclaredMethod(typeof(AreaPanel), "Show",
                new[] { typeof(AreaData), typeof(Action<AreaPanel>) });
            harmony.Patch(show, postfix: PatchMethod("RegisterHideoutMapIcons"));
        }

        private static void RegisterHideoutMapIcons(AreaPanel __instance)
        {
            if (!(__instance is AreaWorldPanel))
            {
                return;
            }

            AreaIcon marker = __instance.AreaIconCreated;
            if (marker == null)
            {
                return;
            }

            AddInterfaceIcon(marker._areaIconImage, InterfaceIconGroup.Hideout);

            // The exact lock field can be a container. Never register its children or backing art.
            var lockObject = marker.LockedIcon;
            if (lockObject != null)
            {
                AddInterfaceIcon(lockObject.GetComponent<Image>(), InterfaceIconGroup.Hideout);
            }
        }
    }
}
