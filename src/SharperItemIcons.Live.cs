using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using EFT.InventoryLogic;
using SPTushonka.Reflection.Il2Cpp;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Codex.Spt.SharperIcons
{
    public sealed partial class Plugin
    {
        // Interop may return another managed wrapper for the same native object.
        // Keep the wrapper alive while its address is used as a key.
        private static readonly Dictionary<IntPtr, IconRequest> Tracked = new();
        private static readonly Dictionary<LiveKey, IconRequest> DisplayCache = new();
        private static readonly Queue<IconRequest> RefreshQueue = new();
        private static IconRequest renderingRequest;
        private static int refreshRevision, errors;
        private static readonly HashSet<string> LoggedSources = new();
        private static bool scanPending;
        private static float nextSweep;

        private sealed class IconRequest
        {
            internal ItemIconCreator Creator;
            internal Item Item;
            internal ItemIcon Icon;
            internal IntVec2 Size;
            internal bool External, Queued, Proxy;
            internal bool Force;
            internal int Revision;
            internal Sprite Original, Display;
            internal bool OwnsDisplay, BorrowedTexture;
            internal Task Pending;
            internal float Seen;
            internal float Started;
            internal LiveKey Key;
            internal long Bytes;
            internal int ReadyRevision = -1;
            internal string Variant;
            internal bool Visible => Icon._onChanged?._onChangeField != null;
        }

        private static void LogRenderError(Exception error)
        {
            if (++errors <= 8 || errors % 100 == 0)
                PluginLog.LogWarning("Thumbnail operation #" + errors + ": " + error);
        }

        // The game allocates a double-size render target. Keep its dimensions bounded too.
        private static IntVec2 ModelSize(IntVec2 size, int tenths)
        {
            CheckTextureBudget(size);
            int limit = Math.Min(MaximumIconEdge, maximumTextureSize / 2);
            if (size.X > limit || size.Y > limit || (long)size.X * size.Y > PixelBudget / 4)
                throw new InvalidOperationException("Model exceeds the safe camera target size.");
            var result = ChooseRenderSize(size, tenths, limit);
            while ((long)result.X * result.Y > PixelBudget / 4 && tenths > StockScale)
                result = ChooseRenderSize(size, --tenths, limit);
            return result;
        }

        private static bool IsModelCapture(Sprite sprite, IntVec2 size)
        {
            if (sprite == null || sprite.packed || sprite.texture == null) return false;
            var rect = sprite.rect;
            return rect.x == 0 && rect.y == 0 && rect.width == size.X && rect.height == size.Y &&
                sprite.texture.width == size.X && sprite.texture.height == size.Y &&
                sprite.pixelsPerUnit > 0;
        }

        // Named assets can be shared with a mod or a bundle. Only release runtime captures.
        private static bool DisposableCapture(Sprite sprite) =>
            string.IsNullOrEmpty(sprite.name) && string.IsNullOrEmpty(sprite.texture.name);

        private static ItemIcon RequestLiveIcon(ItemIconCreator creator, Item item, IntVec2 size, bool force)
        {
            if (size.X <= 0 || size.Y <= 0 || item.Prefab == null || string.IsNullOrEmpty(item.Prefab.path)) return null;
            if (size.X > maximumTextureSize / 2 || size.Y > maximumTextureSize / 2 ||
                (long)size.X * size.Y > PixelBudget / 4) return null;
            var hash = IconsHash.GetItemHash(item);
            bool raid = IsInRaid();
            var key = new LiveKey(IdText(item.TemplateId), hash, size.X, size.Y, raid);
            bool restored = false;
            if (!DisplayCache.TryGetValue(key, out var r))
            {
                r = new IconRequest { Creator = creator, Item = item, Size = size, Key = key,
                    Icon = new ItemIcon(hash, raid), Proxy = true, Revision = -1 };
                DisplayCache.Add(key, r);
                Tracked.Add(r.Icon.Pointer, r);
                restored = RestoreImage(r, force);
            }
            r.Creator = creator;
            r.Item = item;
            r.Seen = Time.realtimeSinceStartup;
            if (r.Revision == refreshRevision && r.ReadyRevision == refreshRevision && r.Display != null && r.Display.texture != null &&
                (!force || (r.Variant != null && r.Variant == GetModelVariant(item))))
            {
                if (r.Icon.Sprite != r.Display) r.Icon.Sprite = r.Display;
                if (!restored) reusedActive++;
                cacheChanged = true;
                return r.Icon;
            }
            if (r != renderingRequest) r.Force |= force;
            if (r != renderingRequest && (force || r.Icon.Sprite == null || r.Display == null ||
                r.Display.texture == null || r.ReadyRevision != refreshRevision)) r.Revision = -1;
            QueueRefresh(r);
            return r.Icon;
        }

        private static void TrackIcon(ItemIconCreator creator, Item item, IntVec2 size, ItemIcon icon, bool external)
        {
            if (!Tracked.TryGetValue(icon.Pointer, out var r))
            {
                r = new IconRequest { Creator = creator, Size = size, Icon = icon, External = external,
                    Revision = scale == StockScale ? refreshRevision : -1 };
                Tracked.Add(icon.Pointer, r);
            }
            r.Item = item;
            r.Seen = Time.realtimeSinceStartup;
            if (r.External && scale > StockScale && icon.Sprite != null && icon.Sprite != r.Display)
            {
                r.Original = icon.Sprite;
                r.Size = size;
                r.Key = StaticKey(item, size, r.Original);
                r.Revision = -1;
                if (RestoreImage(r)) return;
            }
            if (r != renderingRequest) QueueRefresh(r);
        }

        private static void ScheduleRefresh()
        {
            refreshRevision++;
            Idle.Trim(0);
            LoggedSources.Clear();
            CameraDiagnostics.Clear();
            scanPending = true;
            PluginLog.LogInfo("Applying x" + ScaleLabel(scale) + " to item icons, sampling " + (ExtraSamples ? "Extra" : "Classic") + ".");
        }

        private static void QueueRefresh(IconRequest r)
        {
            if (r.Queued || r == renderingRequest || r.Pending is { IsCompleted: false } || r.Revision == refreshRevision) return;
            r.Queued = true;
            RefreshQueue.Enqueue(r);
        }

        private static void Sweep(float now)
        {
            nextSweep = now + 5;
            foreach (var pair in Tracked.ToArray())
            {
                var r = pair.Value;
                // Detach old UI and item references, retaining the ready sprite.
                if (r.Queued || r == renderingRequest || r.Pending is { IsCompleted: false } ||
                    now - r.Seen < 5 || r.Visible) continue;
                ForgetMapping(r);
                Tracked.Remove(pair.Key);
                if (!r.Proxy && r.Display != null && r.Icon.Sprite == r.Display) r.Icon.Sprite = r.Original;
                ParkOrRelease(r);
            }
            TrimIdle();
        }

        private static void PumpLiveRefresh()
        {
            if (renderingRequest != null)
            {
                if (!renderingRequest.Pending.IsCompleted)
                {
                    if (Time.realtimeSinceStartup - renderingRequest.Started < CatalogIconTimeout) return;
                    PluginLog.LogWarning("Item renderer timed out. Continuing with the next visible icon.");
                    // Do not free the native request until its continuation has finished.
                    renderingRequest = null;
                    return;
                }
                var done = renderingRequest;
                renderingRequest = null;
                if (done.Pending.IsFaulted) LogRenderError(done.Pending.Exception.GetBaseException());
                done.Pending = null;
                QueueRefresh(done);
            }
            if (scanPending)
            {
                scanPending = false;
                foreach (var r in Tracked.Values)
                    if (r.Visible || (scale == StockScale && !r.Proxy && r.Display != null)) QueueRefresh(r);
            }
            float now = Time.realtimeSinceStartup;
            if (now > nextSweep && Tracked.Count != 0) Sweep(now);
            ReportSessionCache(now);
            if (CatalogRendererBusy || RefreshQueue.Count == 0) return;
            var budget = System.Diagnostics.Stopwatch.StartNew();
            int count = RefreshQueue.Count;
            while (count-- > 0 && budget.ElapsedMilliseconds < 3)
            {
                var r = RefreshQueue.Dequeue();
                r.Queued = false;
                if (r.Revision == refreshRevision) continue;
                if (!r.Proxy && r.Icon.Sprite == null && now - r.Seen < 10)
                {
                    QueueRefresh(r);
                    continue;
                }
                r.Revision = refreshRevision;
                renderingRequest = r;
                r.Started = now;
                r.Pending = RefreshOne(r, scale);
                if (!r.Pending.IsCompletedSuccessfully) return;
                renderingRequest = null;
                r.Pending = null;
            }
        }

        private static async Task RefreshOne(IconRequest r, int tenths)
        {
            Sprite next = null;
            bool owns = false, borrowed = false;
            bool force = r.Force;
            r.Force = false;
            try
            {
                if (!r.Proxy && (r.Display == null || r.Icon.Sprite != r.Display)) r.Original = r.Icon.Sprite;
                if (!r.Proxy && tenths == StockScale) next = r.Original;
                else if (r.External)
                {
                    if (r.Original != null)
                    {
                        r.Key = StaticKey(r.Item, r.Size, r.Original);
                        if (RestoreImage(r)) return;
                    }
                    next = GetStaticVariant(r.Original, tenths, r.Item, r.Size, 1);
                    owns = next != null && next != r.Original;
                }
                else
                {
                    var size = ModelSize(r.Size, tenths);
                    var creator = r.Creator;
                    var item = r.Item;
                    if (creator == null || item == null) return;
                    if (tenths > StockScale)
                    {
                        if (!r.Proxy)
                        {
                            ForgetMapping(r);
                            r.Key = new LiveKey(IdText(item.TemplateId), IconsHash.GetItemHash(item), r.Size.X, r.Size.Y, IsInRaid());
                            DisplayCache.TryAdd(r.Key, r);
                            if (!force && RestoreImage(r)) return;
                        }
                        r.Variant = GetModelVariant(item);
                    }
                    bool cached = false, camera = false;
                    if (!force && TryGetCatalogImage(item, IconsHash.GetItemHash(item), r.Size, out string path, r.Variant))
                    {
                        var image = activeIndex.Images[Path.GetFileName(path)];
                        if (image.Width == size.X && image.Height == size.Y)
                        {
                            reads++;
                            cacheChanged = true;
                            var read = Task.Run(() => ReadStoredPng(path, image));
                            TrackCatalogRead(path, read);
                            try { next = DecodeImage(await read, size, r.Size, tenths); }
                            catch (Exception ex) { LogRenderError(ex); }
                            cached = next != null;
                        }
                    }
                    if (!cached)
                    {
                        renders++;
                        cacheChanged = true;
                        var (source, privateCapture) = await RenderModelAsync(creator, item, r.Size, size);
                        if (IsModelCapture(source, size))
                        {
                            camera = true;
                            // Ownership governs cleanup only. A named texture still needs the same
                            // layout as its PNG counterpart, especially for loaded magazines and weapons.
                            bool disposable = privateCapture || DisposableCapture(source);
                            next = NormalizeCapture(source, r.Size, tenths, disposable);
                            owns = disposable || next != source;
                            borrowed = !disposable && next != source && next.texture == source.texture;
                        }
                        else
                        {
                            next = GetStaticVariant(source, tenths, item, r.Size, 1);
                            owns = next != null && next != source;
                        }
                    }
                    else owns = true;
                    if (next != null)
                    {
                        string origin = cached ? "cache" : camera ? (borrowed ? "camera/shared" : "camera") : "sprite";
                        if (LoggedSources.Add(origin + "/" + r.Size.X + "x" + r.Size.Y) && LoggedSources.Count <= 35)
                            PluginLog.LogInfo($"Item icon {IdText(item.TemplateId)} {r.Size.X}x{r.Size.Y} -> " +
                                $"{next.rect.width}x{next.rect.height}, PPU {next.pixelsPerUnit}, source {origin}, filter {next.texture.filterMode}.");
                    }
                }
                if (next == null && r.Proxy && r.Icon.Sprite == null)
                    throw new InvalidOperationException("Renderer returned no sprite for " + IdText(r.Item.TemplateId));
                if (next != null)
                {
                    if (r.Revision != refreshRevision)
                    {
                        if (owns && next != r.Display) DestroyCapture(next, borrowed);
                        return;
                    }
                    SetDisplay(r, next, owns, borrowed);
                    // A modification can change the native hash while the camera is busy.
                    // Do not retain that result under the old key.
                    if (!r.External && tenths > StockScale && r.Key.Hash != IconsHash.GetItemHash(r.Item))
                    {
                        ForgetMapping(r);
                        r.ReadyRevision = -1;
                    }
                }
            }
            catch (Exception ex)
            {
                LogRenderError(ex);
                r.ReadyRevision = -1;
                if (r.Proxy && r.Icon.Sprite == null)
                {
                    // Retry using the normal native provider at stock resolution. Never save an enhanced image there.
                    await r.Creator.FillIconWithNewSpriteAsync(r.Icon, r.Item, r.Size, false, false).AsManaged();
                    if (r.Icon.Sprite != null)
                    {
                        SetDisplay(r, r.Icon.Sprite, false);
                        r.ReadyRevision = -1;
                    }
                }
            }
        }

        private static void SetDisplay(IconRequest r, Sprite sprite, bool owns, bool borrowed = false)
        {
            var previous = r.Display;
            bool release = r.OwnsDisplay && previous != sprite;
            bool oldBorrowed = r.BorrowedTexture;
            long bytes = owns && !borrowed ? PinPrivateImage(sprite) : 0;
            activeBytes += bytes - r.Bytes;
            r.Bytes = bytes;
            r.ReadyRevision = r.Revision;
            r.Display = sprite;
            r.OwnsDisplay = owns;
            r.BorrowedTexture = borrowed;
            r.Icon.Sprite = sprite;
            if (release) DestroyCapture(previous, oldBorrowed);
        }

        internal static float ModelPixelsPerUnit(IntVec2 actual, IntVec2 original, int tenths)
        {
            int factor = GetSpriteScale(actual.X, actual.Y, original, tenths);
            return NativePixelsPerUnit * factor / 10f;
        }

        private static Sprite CreateModelSprite(Texture2D texture, IntVec2 original, int tenths)
        {
            var actual = new IntVec2 { X = texture.width, Y = texture.height };
            float ppu = ModelPixelsPerUnit(actual, original, tenths);
            var sprite = Sprite.Create(texture, new Rect(0, 0, actual.X, actual.Y), Vector2.zero,
                ppu);
            if (sprite == null) throw new InvalidOperationException("Could not create the item display sprite.");
            return sprite;
        }

        private static Sprite NormalizeCapture(Sprite source, IntVec2 original, int tenths, bool disposable)
        {
            if (tenths == StockScale) return source;
            var texture = source.texture;
            Texture2D owned = disposable ? texture : null;
            try
            {
                if (texture.filterMode == FilterMode.Point)
                {
                    // Keep bundle/shared texture settings local to this icon.
                    if (!disposable)
                    {
                        owned = CopySpritePixels(source, new IntVec2 { X = texture.width, Y = texture.height });
                        texture = owned;
                    }
                    texture.filterMode = FilterMode.Bilinear;
                }
                return CreateModelSprite(texture, original, tenths);
            }
            catch
            {
                if (owned != null) Object.Destroy(owned);
                throw;
            }
            finally
            {
                if (disposable) Object.Destroy(source);
            }
        }

        private static Sprite DecodeImage(byte[] bytes, IntVec2 size, IntVec2 original, int tenths)
        {
            if (bytes == null) return null;
            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            Sprite result = null;
            try
            {
                if (ImageConversion.LoadImage(texture, bytes, true) && texture.width == size.X && texture.height == size.Y)
                {
                    texture.filterMode = FilterMode.Bilinear;
                    result = CreateModelSprite(texture, original, tenths);
                }
                return result;
            }
            finally { if (result == null) Object.Destroy(texture); }
        }

        private static void DestroyCapture(Sprite sprite, bool borrowed)
        {
            if (sprite == null) return;
            if (!borrowed && sprite.texture != null)
            {
                Object.Destroy(sprite.texture);
            }
            Object.Destroy(sprite);
        }
    }
}
