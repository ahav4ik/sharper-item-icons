using System;
using System.Collections.Generic;
using EFT.InventoryLogic;
using UnityEngine;

namespace Codex.Spt.SharperIcons
{
    // Entries move between an active view and this store. At most one owner can
    // release a texture. No wall clock, scene pointer or menu count in this cache.
    internal sealed class IdleImages<TKey, TValue>
    {
        private readonly LinkedList<(TKey Key, TValue Value, long Cost)> order = new();
        private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value, long Cost)>> index = new();
        private readonly Action<TValue> release;
        public long Bytes { get; private set; }
        public int Count => index.Count;
        public IdleImages(Action<TValue> release) { this.release = release; }

        public bool TryTake(TKey key, out TValue value)
        {
            if (!index.Remove(key, out var node)) { value = default; return false; }
            order.Remove(node);
            Bytes -= node.Value.Cost;
            value = node.Value.Value;
            return true;
        }

        public void Put(TKey key, TValue value, long bytes)
        {
            if (bytes <= 0) throw new ArgumentOutOfRangeException(nameof(bytes));
            if (TryTake(key, out var prior)) release(prior);
            index.Add(key, order.AddLast((key, value, bytes)));
            Bytes += bytes;
        }

        public int Trim(long available)
        {
            int before = Count;
            while (Bytes > available && order.First != null)
            {
                TryTake(order.First.Value.Key, out var image);
                release(image);
            }
            return before - Count;
        }
    }

    public sealed partial class Plugin
    {
        private readonly record struct LiveKey(string Template, int Hash, int X, int Y, bool Raid,
            IntPtr StaticSource = default, uint StaticVersion = 0);
        private readonly record struct ReadyImage(Sprite Sprite, string Variant);
        private static readonly IdleImages<LiveKey, ReadyImage> Idle = new(image => DestroyCapture(image.Sprite, false));
        private const long MiB = 1024L * 1024;
        private static long imageBudget = 256 * MiB, activeBytes;
        private static int reusedActive, reusedIdle, reads, renders, evicted;
        private static float nextCacheLog;
        private static bool cacheChanged;

        internal static long SessionBudget(int graphicsMiB) =>
            Math.Clamp(graphicsMiB / 12L, 256L, 1536L) * MiB;

        private static void InitSessionCache()
        {
            try { imageBudget = SessionBudget(SystemInfo.graphicsMemorySize); }
            catch (Exception ex) { PluginLog.LogWarning("Using the fallback icon budget. " + ex.Message); }
            PluginLog.LogInfo($"Session icon cache {imageBudget / MiB} MiB. No idle expiry.");
        }

        private static void ReportSessionCache(float now)
        {
            if (!cacheChanged || now < nextCacheLog) return;
            nextCacheLog = now + 10;
            cacheChanged = false;
            PluginLog.LogInfo($"Session icons totals: active hits {reusedActive}, restored {reusedIdle}, " +
                $"disk reads {reads}, camera requests {renders}, pressure evictions {evicted}, " +
                $"idle {Idle.Count}, estimated {(activeBytes + Idle.Bytes) / MiB} MiB.");
        }

        private static LiveKey StaticKey(Item item, IntVec2 size, Sprite source) =>
            new(IdText(item.TemplateId), IconsHash.GetItemHash(item), size.X, size.Y, IsInRaid(),
                source.Pointer, source.texture.updateCount);

        private static bool RestoreImage(IconRequest r, bool force = false)
        {
            if (scale == StockScale || !Idle.TryTake(r.Key, out var entry)) return false;
            if (entry.Sprite == null || entry.Sprite.texture == null ||
                (force && (entry.Variant == null || entry.Variant != GetModelVariant(r.Item))))
            {
                DestroyCapture(entry.Sprite, false);
                return false;
            }
            r.Variant = entry.Variant;
            r.Revision = refreshRevision;
            SetDisplay(r, entry.Sprite, true);
            reusedIdle++;
            cacheChanged = true;
            return true;
        }

        private static void ForgetMapping(IconRequest r)
        {
            if (!r.External && DisplayCache.TryGetValue(r.Key, out var existing) && existing == r)
                DisplayCache.Remove(r.Key);
        }

        private static void ParkOrRelease(IconRequest r)
        {
            activeBytes -= r.Bytes;
            if (!r.OwnsDisplay) return;
            if (r.Bytes > 0 && r.Key.Template != null &&
                scale > StockScale && r.ReadyRevision == refreshRevision && r.Revision == refreshRevision &&
                r.Display != null && r.Display.texture != null)
            {
                Idle.Put(r.Key, new ReadyImage(r.Display, r.Variant), r.Bytes);
                cacheChanged = true;
            }
            else DestroyCapture(r.Display, r.BorrowedTexture);
        }

        private static void TrimIdle()
        {
            if (Idle.Bytes + activeBytes <= imageBudget) return;
            evicted += Idle.Trim(Math.Max(0, imageBudget - activeBytes));
            cacheChanged = true;
        }

        private static long PinPrivateImage(Sprite sprite)
        {
            var texture = sprite.texture;
            // The native UI drops its last reference on screen changes. Only pin
            // plugin-owned resources. DestroyCapture releases them explicitly.
            sprite.hideFlags |= HideFlags.DontUnloadUnusedAsset;
            texture.hideFlags |= HideFlags.DontUnloadUnusedAsset;
            return (long)texture.width * texture.height * (texture.mipmapCount > 1 ? 6L : 4L);
        }
    }
}


