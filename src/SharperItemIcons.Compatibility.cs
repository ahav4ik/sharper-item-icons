using System;
using System.Reflection;
using BepInEx.Unity.IL2CPP;
using EFT.InventoryLogic;
using EFT.UI.DragAndDrop;
using SPTushonka.Reflection.Patching;
using UnityEngine;

namespace Codex.Spt.SharperIcons
{
    public sealed partial class Plugin
    {
        private const string CamoPluginId = "7Bpencil.WeaponCamoAndStickers";
        private const string TransmogPluginId = "com.fums.transmogged";
        private const string FultonPluginId = "com.tylevo.tsc2.fulton";

        private static void InstallPatches()
        {
            InstallCameraPatches();
            var lookup = new LookupPatch();
            var factory = new FactoryPatch();
            lookup.Enable();
            factory.Enable();
            if (!lookup.IsActive || !factory.IsActive)
                throw new MissingMethodException("SPT could not activate both thumbnail hooks.");
            PluginLog.LogInfo("Enabled ItemIconCreator.GetItemIcon and ItemViewFactory.LoadItemIcon for 48982.");
            // Delegate callback in inventory views. Keep the camera and cache paths usable
            // even if another UI mod replaces this optional layout callback.
            try { new InventoryLayoutPatch().Enable(); }
            catch (Exception error) { PluginLog.LogWarning("Inventory layout guard unavailable: " + error.Message); }
            foreach (string id in new[] { CamoPluginId, TransmogPluginId, FultonPluginId })
                if (IL2CPPChainloader.Instance.Plugins.ContainsKey(id))
                    PluginLog.LogInfo("Detected " + id + ". Using the shared item sprite path.");
        }

        private sealed class LookupPatch : ModulePatch
        {
            protected override MethodBase GetTargetMethod() =>
                typeof(ItemIconCreator).GetMethod(nameof(ItemIconCreator.GetItemIcon));

            [PatchPrefix]
            private static bool Before(ItemIconCreator __instance, Item item, ref IntVec2 size,
                bool forcedGeneration, ref ItemIcon __result)
            {
                if (!patchesReady || item == null || __result != null) return true;
                try
                {
                    var probe = activeCatalogProbe;
                    if (probe != null && probe.Item.Pointer == item.Pointer)
                    {
                        var icon = new ItemIcon(IconsHash.GetItemHash(item), false);
                        if (TryStartCatalogRender(__instance, icon, item, size, probe))
                        {
                            __result = icon;
                            return false;
                        }
                    }
                    if (activeCatalogProbe != null || scale == StockScale) return true;
                    __result = RequestLiveIcon(__instance, item, size, forcedGeneration);
                    return __result == null;
                }
                catch (Exception error)
                {
                    LogRenderError(error);
                    return true;
                }
            }

            [PatchPostfix]
            private static void After(ItemIconCreator __instance, Item item, ref IntVec2 size, ItemIcon __result)
            {
                if (!patchesReady || item == null || __result == null || activeCatalogProbe != null) return;
                try
                {
                    if (!Tracked.ContainsKey(__result.Pointer) && __result.Sprite != null &&
                        !__instance._memoryCacheIndex.ContainsKey(__result.Hash))
                        TrackIcon(null, item, size, __result, true);
                    else TrackIcon(__instance, item, size, __result, false);
                }
                catch (Exception error) { LogRenderError(error); }
            }
        }

        // Only repair an image if the client used the enhanced pixel count as the
        // UI size. Leave already-correct, custom-scaled and stretched views untouched.
        internal static bool NeedsSizeRepair(IntVec2 original, IntVec2 pixels, int tenths,
            float imageWidth, float imageHeight, float slotWidth, float slotHeight)
        {
            if (GetSpriteScale(pixels.X, pixels.Y, original, tenths) <= StockScale) return false;
            if (Math.Abs(imageWidth - pixels.X) > 1f || Math.Abs(imageHeight - pixels.Y) > 1f) return false;
            return (Math.Abs(slotWidth - original.X) <= 2f && Math.Abs(slotHeight - original.Y) <= 2f) ||
                   (Math.Abs(slotHeight - original.X) <= 2f && Math.Abs(slotWidth - original.Y) <= 2f);
        }

        private sealed class InventoryLayoutPatch : ModulePatch
        {
            protected override MethodBase GetTargetMethod() =>
                typeof(ItemView).GetMethod(nameof(ItemView.IconChangedHandler));

            [PatchPostfix]
            private static void After(ItemView __instance)
            {
                if (!patchesReady || scale == StockScale || __instance == null) return;
                try
                {
                    var icon = __instance._itemIcon;
                    if (icon == null || !Tracked.TryGetValue(icon.Pointer, out var request) ||
                        request.External || request.Display == null) return;
                    var image = __instance.MainImage;
                    var slot = __instance.RectTransform;
                    if (image == null || slot == null || image.sprite != request.Display) return;
                    var rect = image.rectTransform;
                    if (rect == null || rect == slot) return;
                    var local = rect.localScale;
                    if (Math.Abs(Math.Abs(local.x) - 1f) > 0.01f || Math.Abs(Math.Abs(local.y) - 1f) > 0.01f) return;
                    var bounds = rect.rect;
                    var parent = slot.rect;
                    var packed = request.Display.rect;
                    var pixels = new IntVec2 { X = (int)packed.width, Y = (int)packed.height };
                    if (!NeedsSizeRepair(request.Size, pixels, scale, bounds.width, bounds.height,
                        parent.width, parent.height)) return;
                    rect.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, request.Size.X);
                    rect.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, request.Size.Y);
                    if (LoggedSources.Add("layout-repair"))
                        PluginLog.LogInfo($"Adjusted item image from {pixels.X}x{pixels.Y} to {request.Size.X}x{request.Size.Y} UI units.");
                }
                catch (Exception error)
                {
                    if (LoggedSources.Add("layout-error")) LogRenderError(error);
                }
            }
        }

        private sealed class FactoryPatch : ModulePatch
        {
            protected override MethodBase GetTargetMethod() =>
                typeof(ItemViewFactory).GetMethod(nameof(ItemViewFactory.LoadItemIcon));

            [PatchPostfix]
            private static void After(Item item, int scaleFactor, ItemIcon __result)
            {
                if (!patchesReady || item == null || __result == null || activeCatalogProbe != null) return;
                try
                {
                    if (!Tracked.TryGetValue(__result.Pointer, out var request) || request.External)
                        TrackIcon(null, item, scaleFactor * ItemViewFactory.GetCellPixelSize(item.CalculateCellSize()), __result, true);
                }
                catch (Exception error) { LogRenderError(error); }
            }
        }
    }
}
