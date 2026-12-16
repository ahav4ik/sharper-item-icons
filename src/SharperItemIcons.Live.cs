using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Diz.Binding;
using EFT.InventoryLogic;
using EFT.UI.DragAndDrop;
using HarmonyLib;
using UnityEngine;

namespace Codex.Spt.SharperIcons
{
    public sealed partial class Plugin
    {
        private static readonly AsyncLocal<int> RenderScale = new AsyncLocal<int>();
        private static readonly ConditionalWeakTable<ItemIcon, IconRequest> IconRequests =
            new ConditionalWeakTable<ItemIcon, IconRequest>();
        private static readonly Queue<IconRequest> RefreshQueue = new Queue<IconRequest>();
        private static readonly System.Reflection.FieldInfo IconChangedSubscribers =
            AccessTools.DeclaredField(typeof(BindableEvent), "_onChange");

        private static WeakReference<ItemIconCreator> currentCreator;
        private static IconRequest refreshTarget;
        private static bool refreshTargetReused;
        private static int refreshRevision;
        private static bool scanPending;
        private static IconRequest renderingRequest;
        private static Sprite priorLiveSprite;

        private sealed class IconRequest
        {
            internal readonly ItemIconCreator Creator;
            internal readonly ItemIcon Icon;
            internal readonly WeakReference<Item> Item = new WeakReference<Item>(null);
            internal Task Pending;
            internal IntVec2 Size;
            internal int? FactoryScaleFactor;
            internal int Revision;
            internal bool Queued;

            internal IconRequest(ItemIconCreator creator, ItemIcon icon)
            {
                Creator = creator;
                Icon = icon;
            }
        }

        private static void InstallLivePatches(Harmony harmony)
        {
            var creator = typeof(IconCreatorBase<Item, ItemIcon>);
            var getIcon = AccessTools.DeclaredMethod(typeof(ItemIconCreator), "GetItemIcon",
                new[] { typeof(Item), typeof(IntVec2).MakeByRefType(), typeof(bool) });
            harmony.Patch(getIcon, postfix: PatchMethod("TrackReturnedIcon"), transpiler: PatchMethod("UseRefreshLookup"));
            harmony.Patch(AccessTools.DeclaredMethod(creator, "FillIconWithNewSpriteAsync"),
                prefix: PatchMethod("BeginRender"), postfix: PatchMethod("TrackRender"), finalizer: PatchMethod("EndRender"));
            harmony.Patch(AccessTools.DeclaredMethod(creator, "LoadFromUserCacheAsync"), postfix: PatchMethod("TrackCacheLoad"));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ItemViewFactory), "LoadItemIcon"),
                postfix: PatchMethod("TrackFactoryIcon"), transpiler: PatchMethod("MarkFactoryFallback"));
        }

        private static IEnumerable<CodeInstruction> UseRefreshLookup(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var iconConstructor = AccessTools.DeclaredConstructor(typeof(ItemIcon), new[] { typeof(int) });
            var create = code.Single(instruction => instruction.opcode == OpCodes.Newobj &&
                Equals(instruction.operand, iconConstructor));
            create.opcode = OpCodes.Call;
            create.operand = AccessTools.DeclaredMethod(typeof(Plugin), "CreateOrReuseIcon");
            var cacheType = typeof(IconCreatorBase<Item, ItemIcon>);
            var memoryLookup = AccessTools.DeclaredMethod(cacheType, "TryGetCachedIcon");
            var memory = code.Single(instruction => instruction.Calls(memoryLookup));
            memory.opcode = OpCodes.Call;
            memory.operand = AccessTools.DeclaredMethod(typeof(Plugin), "TryGetMemoryIcon");

            // The transMOGGED renderer reads the memory cache only.
            var diskLookup = AccessTools.DeclaredMethod(cacheType, "TryGetIconPath");
            var disk = code.SingleOrDefault(instruction => instruction.Calls(diskLookup));
            if (disk != null)
            {
                InsertBefore(code, disk, new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Ldarg_2));
                disk.opcode = OpCodes.Call;
                disk.operand = AccessTools.DeclaredMethod(typeof(Plugin), "TryGetDiskIcon");
            }
            return code;
        }

        private static bool TryGetMemoryIcon(IconCreatorBase<Item, ItemIcon> creator, int hash, out ItemIcon icon)
        {
            if (activeCatalogProbe != null || IsRefreshTarget(creator, hash))
            {
                icon = null;
                return false;
            }
            return creator.TryGetCachedIcon(hash, out icon);
        }

        private static bool IsRefreshTarget(IconCreatorBase<Item, ItemIcon> creator, int hash)
        {
            return refreshTarget != null && refreshTarget.Creator == creator && refreshTarget.Icon.Hash == hash;
        }

        private static bool TryGetDiskIcon(IconCreatorBase<Item, ItemIcon> creator, int hash, out string path,
            Item item, ref IntVec2 size)
        {
            path = null;
            if (activeCatalogProbe != null)
            {
                return false;
            }
            return TryGetCatalogImage(item, hash, size, out path) ||
                (scale == StockScale && creator.TryGetIconPath(hash, out path));
        }

        private static ItemIcon CreateOrReuseIcon(int hash)
        {
            if (refreshTarget != null && !refreshTargetReused && refreshTarget.Icon.Hash == hash)
            {
                refreshTargetReused = true;
                return refreshTarget.Icon;
            }
            return new ItemIcon(hash);
        }

        private static bool BeginRender(object __instance, object icon, object item, IntVec2 size, ref bool saveToFile,
            ref Task __result, out int __state)
        {
            __state = RenderScale.Value;
            var creator = __instance as ItemIconCreator;
            if (creator == null)
            {
                return true;
            }
            return BeginItemRender(creator, (ItemIcon)icon, (Item)item, size, ref saveToFile, ref __result);
        }

        private static bool BeginItemRender(ItemIconCreator creator, ItemIcon icon, Item item, IntVec2 size,
            ref bool saveToFile, ref Task result)
        {
            if (TryStartCatalogRender(creator, icon, item, size, ref result))
            {
                return false;
            }
            RenderScale.Value = scale;
            saveToFile = saveToFile && scale == StockScale;
            return true;
        }

        private static void EndRender(int __state)
        {
            RenderScale.Value = __state;
        }

        private static int GetEffectiveRenderScale(object creator)
        {
            return creator is ItemIconCreator ? SelectedRenderScale() : StockScale;
        }

        private static IconRequest GetRequest(ItemIconCreator creator, ItemIcon icon)
        {
            var request = IconRequests.GetValue(icon, key => new IconRequest(creator, key));
            ItemIconCreator previousCreator;
            if (currentCreator == null || !currentCreator.TryGetTarget(out previousCreator) || previousCreator != creator)
            {
                currentCreator = new WeakReference<ItemIconCreator>(creator);
            }
            return request;
        }

        private static void TrackRender(object __instance, object icon, object item, IntVec2 size, Task __result)
        {
            var creator = __instance as ItemIconCreator;
            if (creator != null)
            {
                TrackRenderResult(creator, (ItemIcon)icon, (Item)item, size, __result);
            }
        }

        private static void TrackCamoRender(ItemIconCreator __0, ItemIcon icon, Item item, IntVec2 size, Task __result)
        {
            TrackRenderResult(__0, icon, item, size, __result);
        }

        private static void TrackRenderResult(ItemIconCreator creator, ItemIcon icon, Item item, IntVec2 size, Task task)
        {
            if (activeCatalogProbe != null && ReferenceEquals(activeCatalogProbe.Item, item))
            {
                return;
            }
            var request = GetRequest(creator, icon);
            request.Item.SetTarget(item);
            request.Size = size;
            request.Pending = task;
            request.Revision = refreshRevision;
        }

        private static void TrackCacheLoad(object __instance, object icon, string iconPath, Task __result)
        {
            var creator = __instance as ItemIconCreator;
            if (creator != null)
            {
                var request = GetRequest(creator, (ItemIcon)icon);
                request.Pending = __result;
                request.Revision = refreshRevision;
                TrackCatalogRead(iconPath, __result);
            }
        }

        private static void TrackReturnedIcon(ItemIconCreator __instance, Item item, ref IntVec2 size, ItemIcon __result)
        {
            if (item != null && __result != null && (activeCatalogProbe == null || !ReferenceEquals(activeCatalogProbe.Item, item)))
            {
                var request = GetRequest(__instance, __result);
                request.Item.SetTarget(item);
                request.Size = size;
                QueueRefresh(request);
            }
        }

        private static void TrackFactoryIcon(Item item, int scaleFactor, ItemIcon __result)
        {
            if (item == null || __result == null ||
                (activeCatalogProbe != null && ReferenceEquals(activeCatalogProbe.Item, item)))
            {
                return;
            }
            IconRequest request;
            if (IconRequests.TryGetValue(__result, out request))
            {
                request.Item.SetTarget(item);
                request.FactoryScaleFactor = scaleFactor;
                QueueRefresh(request);
            }
            else
            {
                TrackExternalIcon(item, scaleFactor, __result);
            }
        }

        private static void ScheduleRefresh()
        {
            refreshRevision++;
            scanPending = true;
        }

        private static void QueueRefresh(IconRequest request)
        {
            if (!request.Queued && request.Revision != refreshRevision)
            {
                request.Queued = true;
                RefreshQueue.Enqueue(request);
            }
        }

        private static void ScanVisibleIcons()
        {
            scanPending = false;
            ItemIconCreator creator;
            if (currentCreator == null || !currentCreator.TryGetTarget(out creator))
            {
                return;
            }

            foreach (var icon in creator._memoryCacheIndex.Values)
            {
                IconRequest request;
                if (IconRequests.TryGetValue(icon, out request) &&
                    (IconChangedSubscribers == null || IconChangedSubscribers.GetValue(icon.Changed) != null))
                {
                    QueueRefresh(request);
                }
            }
        }

        private static void PumpLiveRefresh()
        {
            if (renderingRequest != null)
            {
                if (!renderingRequest.Pending.IsCompleted)
                {
                    return;
                }
                var sprite = renderingRequest.Icon.Sprite;
                if (!ReferenceEquals(sprite, priorLiveSprite) && OwnsRenderedTexture(priorLiveSprite))
                {
                    UnityEngine.Object.Destroy(priorLiveSprite.texture);
                    UnityEngine.Object.Destroy(priorLiveSprite);
                }
                renderingRequest = null;
                priorLiveSprite = null;
            }

            if (scanPending)
            {
                ScanVisibleIcons();
                ScheduleExternalIconRefresh();
            }
            PumpExternalIconRefresh();

            int candidates = RefreshQueue.Count;
            while (candidates-- > 0)
            {
                var request = RefreshQueue.Dequeue();
                request.Queued = false;
                ItemIcon cached;
                Item item;
                if (request.Revision == refreshRevision || !request.Item.TryGetTarget(out item) ||
                    !request.Creator._memoryCacheIndex.TryGetValue(request.Icon.Hash, out cached) || cached != request.Icon)
                {
                    continue;
                }
                if (request.Pending != null && !request.Pending.IsCompleted)
                {
                    QueueRefresh(request);
                    continue;
                }

                var previousTask = request.Pending;
                var previousSprite = request.Icon.Sprite;
                request.Revision = refreshRevision;
                try
                {
                    refreshTarget = request;
                    if (request.FactoryScaleFactor.HasValue)
                    {
                        ItemViewFactory.LoadItemIcon(item, request.FactoryScaleFactor.Value, false);
                    }
                    else
                    {
                        var size = request.Size;
                        request.Creator.GetItemIcon(item, ref size, false);
                    }
                    if (request.Pending != previousTask)
                    {
                        renderingRequest = request;
                        priorLiveSprite = previousSprite;
                        return;
                    }
                }
                catch (Exception error)
                {
                    PluginLog.LogWarning("Could not refresh thumbnail " + request.Icon.Hash + ": " + error.Message);
                }
                finally
                {
                    refreshTarget = null;
                    refreshTargetReused = false;
                }
            }

        }
    }
}
