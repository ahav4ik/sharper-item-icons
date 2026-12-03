using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Diz.Binding;
using EFT;
using EFT.InventoryLogic;
using HarmonyLib;
using UnityEngine;

namespace Codex.Spt.SharperIcons
{
    public sealed partial class Plugin
    {
        private static readonly AsyncLocal<int> LiveRenderScale = new AsyncLocal<int>();
        private static readonly ConditionalWeakTable<ItemIcon, LiveIconRequest> LiveIconRequests =
            new ConditionalWeakTable<ItemIcon, LiveIconRequest>();
        private static readonly LinkedList<LiveIconRequest> LiveRefreshQueue = new LinkedList<LiveIconRequest>();
        private static readonly FieldInfo IconChangedSubscribers = AccessTools.DeclaredField(typeof(BindableEvent), "_onChange");

        private static WeakReference<ItemIconCreator> liveCreator;
        private static LiveIconRequest liveRenderingRequest;
        private static Task<Sprite> liveRenderingTask;
        private static int liveRenderingScale;
        private static int pendingStartupRequests;
        private static int liveRevision;
        private static bool liveCacheBypass;
        private static bool liveScanPending;
        private static bool loggedLiveFailure;

        private sealed class LiveIconRequest
        {
            internal readonly ItemIconCreator Creator;
            internal readonly ItemIcon Icon;
            internal readonly WeakReference<Item> Item;
            internal readonly IntVec2 OriginalSize;
            internal int AppliedScale;
            internal int FailedRevision = -1;
            internal bool Queued;

            internal LiveIconRequest(ItemIconCreator creator, ItemIcon icon, Item item, IntVec2 originalSize)
            {
                Creator = creator;
                Icon = icon;
                Item = new WeakReference<Item>(item);
                OriginalSize = originalSize;
            }
        }

        private static void InstallLivePatches(Harmony harmony)
        {
            var getIcon = AccessTools.DeclaredMethod(typeof(ItemIconCreator), "GetItemIcon",
                new[] { typeof(Item), typeof(IntVec2).MakeByRefType(), typeof(bool) });
            if (getIcon == null)
            {
                throw new MissingMethodException("ItemIconCreator.GetItemIcon");
            }

            if (IconChangedSubscribers == null)
            {
                PluginLog.LogWarning("Missing inventory icon subscriber field. Live apply will refresh all tracked thumbnails.");
            }
            harmony.Patch(getIcon, prefix: PatchMethod("GetLiveItemIcon"), postfix: PatchMethod("TrackReturnedIcon"),
                transpiler: PatchMethod("TrackStartupRequests"));
        }

        private static int GetEffectiveRenderScale(object creator)
        {
            if (!(creator is ItemIconCreator))
            {
                return StockScale;
            }
            int requested = LiveRenderScale.Value;
            return requested != 0 ? requested : UsesPluginCache(creator) ? startupScale : StockScale;
        }

        private static IEnumerable<CodeInstruction> TrackStartupRequests(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var load = FindIconCall(code, "LoadFromUserCacheAsync");
            load.opcode = OpCodes.Call;
            load.operand = AccessTools.DeclaredMethod(typeof(Plugin), "StartTrackedCacheLoad");
            var render = FindIconCall(code, "FillIconWithNewSpriteAsync");
            render.opcode = OpCodes.Call;
            render.operand = AccessTools.DeclaredMethod(typeof(Plugin), "StartTrackedRender");
            return code;
        }

        private static bool GetLiveItemIcon(ItemIconCreator __instance, Item item,
            bool forcedGeneration, ref ItemIcon __result)
        {
            if (!liveCacheBypass)
            {
                return true;
            }

            int hash = IconsHash.GetItemHash(item);
#pragma warning disable 618 // The original lookup checks this field on the installed build.
            bool inRaid = InGameStatus.InRaid;
#pragma warning restore 618
            ItemIcon icon;
            if (!forcedGeneration && __instance.TryGetCachedIcon(hash, out icon) && (inRaid || !icon.IsGeneratedInRaid))
            {
                __result = icon;
                return false;
            }

            icon = new ItemIcon(hash) { IsGeneratedInRaid = inRaid };
            __instance._memoryCacheIndex[hash] = icon;
            __result = icon;
            return false;
        }

        private static void TrackReturnedIcon(ItemIconCreator __instance, Item item, ref IntVec2 size, ItemIcon __result)
        {
            if (__result == null || item == null)
            {
                return;
            }

            ItemIconCreator previousCreator;
            if (liveCreator == null || !liveCreator.TryGetTarget(out previousCreator) || previousCreator != __instance)
            {
                liveCreator = new WeakReference<ItemIconCreator>(__instance);
            }

            LiveIconRequest request;
            if (LiveIconRequests.TryGetValue(__result, out request))
            {
                request.Item.SetTarget(item);
            }
            else
            {
                request = new LiveIconRequest(__instance, __result, item, size);
                request.AppliedScale = liveCacheBypass ? 0 : startupScale;
                LiveIconRequests.Add(__result, request);
            }
            QueueLiveIcon(request, true);
        }

        private static Task StartTrackedCacheLoad(IconCreatorBase<Item, ItemIcon> creator, ItemIcon icon,
            string path, IntVec2 size)
        {
            return TrackStartupRequest(() => creator.LoadFromUserCacheAsync(icon, path, size));
        }

        private static Task StartTrackedRender(IconCreatorBase<Item, ItemIcon> creator, ItemIcon icon, Item item,
            IntVec2 size, bool requireZeroMip, bool saveToFile)
        {
            return TrackStartupRequest(() => creator.FillIconWithNewSpriteAsync(icon, item, size, requireZeroMip, saveToFile));
        }

        private static async Task TrackStartupRequest(Func<Task> start)
        {
            Interlocked.Increment(ref pendingStartupRequests);
            int previousScale = LiveRenderScale.Value;
            LiveRenderScale.Value = startupScale;
            try
            {
                await start();
            }
            finally
            {
                LiveRenderScale.Value = previousScale;
                Interlocked.Decrement(ref pendingStartupRequests);
            }
        }

        private static void ScheduleLiveRefresh()
        {
            // Native requests already in flight keep their startup scale. Later requests use memory only.
            liveCacheBypass = true;
            liveRevision++;
            liveScanPending = true;
        }

        private static void QueueVisibleIcons()
        {
            liveScanPending = false;
            ItemIconCreator creator;
            if (liveCreator == null || !liveCreator.TryGetTarget(out creator))
            {
                return;
            }

            foreach (var icon in creator._memoryCacheIndex.Values)
            {
                LiveIconRequest request;
                if (LiveIconRequests.TryGetValue(icon, out request) &&
                    (IconChangedSubscribers == null || IconChangedSubscribers.GetValue(icon.Changed) != null))
                {
                    QueueLiveIcon(request, false);
                }
            }
        }

        private static void QueueLiveIcon(LiveIconRequest request, bool priority)
        {
            if (!liveCacheBypass || request.Queued || request == liveRenderingRequest || request.FailedRevision == liveRevision ||
                (request.AppliedScale == scale && request.Icon.Sprite != null))
            {
                return;
            }

            var existing = request.Icon.Sprite;
            if (existing != null && !IsManagedThumbnail(existing))
            {
                return;
            }

            request.Queued = true;
            if (priority)
            {
                LiveRefreshQueue.AddFirst(request);
            }
            else
            {
                LiveRefreshQueue.AddLast(request);
            }
        }

        private static bool IsManagedThumbnail(Sprite sprite)
        {
            return sprite != null && IsManagedItemThumbnailTexture(sprite.texture);
        }

        private static bool IsCurrentIcon(LiveIconRequest request)
        {
            ItemIcon current;
            return request.Creator.TryGetCachedIcon(request.Icon.Hash, out current) && current == request.Icon;
        }

        private static void PumpLiveRefresh()
        {
            if (liveRenderingTask != null)
            {
                if (!liveRenderingTask.IsCompleted)
                {
                    return;
                }
                CompleteLiveIcon();
            }

            if (Volatile.Read(ref pendingStartupRequests) != 0)
            {
                return;
            }
            if (liveScanPending)
            {
                QueueVisibleIcons();
            }

            while (LiveRefreshQueue.Count != 0)
            {
                var request = LiveRefreshQueue.First.Value;
                LiveRefreshQueue.RemoveFirst();
                request.Queued = false;
                Item item;
                if (!IsCurrentIcon(request) || !request.Item.TryGetTarget(out item) ||
                    (request.AppliedScale == scale && request.Icon.Sprite != null) ||
                    (request.Icon.Sprite != null && !IsManagedThumbnail(request.Icon.Sprite)))
                {
                    continue;
                }

                int previousScale = LiveRenderScale.Value;
                LiveRenderScale.Value = scale;
                try
                {
                    if (IconsHash.GetItemHash(item) != request.Icon.Hash)
                    {
                        continue;
                    }
                    liveRenderingTask = request.Creator.GetItemSpriteAsync(item, request.OriginalSize);
                    liveRenderingRequest = request;
                    liveRenderingScale = scale;
                    return;
                }
                catch (Exception error)
                {
                    request.FailedRevision = liveRevision;
                    LogLiveFailure(error);
                }
                finally
                {
                    LiveRenderScale.Value = previousScale;
                }
            }
        }

        private static void CompleteLiveIcon()
        {
            var task = liveRenderingTask;
            var request = liveRenderingRequest;
            liveRenderingTask = null;
            liveRenderingRequest = null;

            try
            {
                var sprite = task.GetAwaiter().GetResult();
                if (!IsCurrentIcon(request) || liveRenderingScale != scale)
                {
                    ReleaseLiveSprite(sprite);
                    if (IsCurrentIcon(request))
                    {
                        QueueLiveIcon(request, true);
                    }
                    return;
                }

                if (sprite == null)
                {
                    request.FailedRevision = liveRevision;
                    return;
                }

                var previousSprite = request.Icon.Sprite;
                request.AppliedScale = liveRenderingScale;
                sprite.texture.filterMode = FilterMode.Trilinear;
                request.Icon.Sprite = sprite;
                try
                {
                    request.Icon.Changed.Invoke();
                }
                finally
                {
                    if (previousSprite != sprite)
                    {
                        ReleaseLiveSprite(previousSprite);
                    }
                }
            }
            catch (Exception error)
            {
                request.FailedRevision = liveRevision;
                LogLiveFailure(error);
            }
        }

        private static void ReleaseLiveSprite(Sprite sprite)
        {
            if (IsManagedThumbnail(sprite))
            {
                UnityEngine.Object.Destroy(sprite.texture);
                UnityEngine.Object.Destroy(sprite);
            }
        }

        private static void LogLiveFailure(Exception error)
        {
            if (!loggedLiveFailure)
            {
                loggedLiveFailure = true;
                PluginLog.LogWarning("An inventory thumbnail could not be refreshed: " + error);
            }
        }
    }
}
