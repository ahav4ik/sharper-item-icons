using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using EFT.InventoryLogic;
using EFT.UI.DragAndDrop;
using HarmonyLib;
using UnityEngine;

namespace Codex.Spt.SharperIcons
{
    public sealed partial class Plugin
    {
        private static readonly ConditionalWeakTable<Sprite, SpriteMark> ProducedSprites =
            new ConditionalWeakTable<Sprite, SpriteMark>();
        private static readonly ConditionalWeakTable<Sprite, object> FactoryFallbacks =
            new ConditionalWeakTable<Sprite, object>();
        private static readonly ConditionalWeakTable<ItemIcon, object> FactoryFallbackIcons =
            new ConditionalWeakTable<ItemIcon, object>();
        private static readonly ConditionalWeakTable<Sprite, Dictionary<int, StaticVariant>> StaticVariants =
            new ConditionalWeakTable<Sprite, Dictionary<int, StaticVariant>>();
        private static readonly ConditionalWeakTable<Sprite, SourceSignature> StaticSignatures =
            new ConditionalWeakTable<Sprite, SourceSignature>();
        private static readonly ConditionalWeakTable<ItemIcon, ExternalIconRequest> ExternalIcons =
            new ConditionalWeakTable<ItemIcon, ExternalIconRequest>();
        private static readonly List<WeakReference<ExternalIconRequest>> SeenExternalIcons =
            new List<WeakReference<ExternalIconRequest>>();
        private static readonly Queue<ExternalIconRequest> ExternalRefresh = new Queue<ExternalIconRequest>();
        private static bool refreshingExternalIcon;

        private sealed class SpriteMark
        {
            internal readonly bool OwnsTexture;
            internal SpriteMark(bool ownsTexture) { OwnsTexture = ownsTexture; }
        }

        private sealed class StaticVariant
        {
            internal readonly int Revision;
            internal readonly uint SourceVersion;
            internal readonly Sprite Sprite;

            internal StaticVariant(int revision, uint sourceVersion, Sprite sprite)
            {
                Revision = revision;
                SourceVersion = sourceVersion;
                Sprite = sprite;
            }
        }

        private sealed class SourceSignature
        {
            internal uint Version;
            internal string Value;
        }

        private sealed class ExternalIconRequest
        {
            internal readonly ItemIcon Icon;
            internal readonly WeakReference<Item> Item = new WeakReference<Item>(null);
            internal int ScaleFactor;

            internal ExternalIconRequest(ItemIcon icon) { Icon = icon; }
        }

        private static void InstallItemSpritePatches(Harmony harmony)
        {
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ItemViewFactory), "GetItemSpriteAsync"),
                postfix: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(Plugin), "ScalePreviewSprite")) { priority = Priority.Last });

            // Scale only display reads. The game's item cache still owns and cleans up its original sprites.
            string[] views =
            {
                "EFT.UI.DragAndDrop.ItemView:IconChangedHandler",
                "EFT.UI.DragAndDrop.DraggedItemView:OnIconChanged",
                "EFT.HandBook.EntityIcon:IconChangedHandler",
                "EFT.UI.ItemIconView:OnIconChanged",
                "EFT.UI.SelectingItemView:IconChangedHandler",
                "EFT.UI.ItemWideView:Show",
                "EFT.UI.KeyCardItem:OnIconChanged",
                "EFT.UI.CardSelectionPanel:IconChangedHandler",
                "EFT.UI.ItemOnGrid+CG_Show:method_0",
                "EFT.ItemRequirementsPanel+CG_CreateItemsViews:method_0",
                "EFT.ItemRequirementsPanel+CG_Class1812:method_0",
                "EFT.ProfileEditor.UI.DressRoomEquipmentItemView+CG_Show:method_1"
            };
            foreach (string view in views)
            {
                var method = AccessTools.Method(view);
                if (method != null)
                {
                    harmony.Patch(method, transpiler: PatchMethod("UseScaledDisplaySprite"));
                }
            }
        }

        private static IEnumerable<CodeInstruction> UseScaledDisplaySprite(IEnumerable<CodeInstruction> instructions)
        {
            var getter = AccessTools.PropertyGetter(typeof(ItemIcon), "Sprite");
            var code = instructions.ToList();
            foreach (var instruction in code.Where(item => item.Calls(getter)))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.DeclaredMethod(typeof(Plugin), "ReadItemDisplaySprite");
            }
            return code;
        }

        private static IEnumerable<CodeInstruction> MarkFactoryFallback(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var setter = AccessTools.PropertySetter(typeof(ItemIcon), "Sprite");
            var assignment = code.Single(instruction => instruction.Calls(setter));
            assignment.opcode = OpCodes.Call;
            assignment.operand = AccessTools.DeclaredMethod(typeof(Plugin), "AssignFactoryFallback");
            return code;
        }

        private static void AssignFactoryFallback(ItemIcon icon, Sprite sprite)
        {
            FactoryFallbackIcons.GetOrCreateValue(icon);
            if (sprite != null)
            {
                FactoryFallbacks.GetOrCreateValue(sprite);
            }
            icon.Sprite = sprite;
        }

        private static bool HasFactoryFallbackIcon(ItemIcon icon)
        {
            object marker;
            return FactoryFallbackIcons.TryGetValue(icon, out marker);
        }

        private static bool IsFactoryFallback(Sprite sprite)
        {
            object ignored;
            return sprite != null && FactoryFallbacks.TryGetValue(sprite, out ignored);
        }

        private static int SelectedRenderScale()
        {
            int scoped = RenderScale.Value;
            return scoped == 0 ? scale : scoped;
        }

        private static void MarkScaledSprite(Sprite sprite, bool ownsTexture)
        {
            if (sprite != null)
            {
                ProducedSprites.GetValue(sprite, key => new SpriteMark(ownsTexture));
            }
        }

        private static bool OwnsRenderedTexture(Sprite sprite)
        {
            SpriteMark marker;
            return sprite != null && ProducedSprites.TryGetValue(sprite, out marker) && marker.OwnsTexture;
        }

        private static bool NeedsStaticScale(Sprite sprite, int tenths)
        {
            SpriteMark marker;
            return tenths > StockScale && sprite != null && !ProducedSprites.TryGetValue(sprite, out marker);
        }

        private static Sprite ReadItemDisplaySprite(ItemIcon icon)
        {
            var sprite = icon.Sprite;
            if (IsFactoryFallback(sprite) || !NeedsStaticScale(sprite, scale)) { return sprite; }
            IconRequest native;
            ExternalIconRequest external;
            Item item;
            if (IconRequests.TryGetValue(icon, out native) && native.Item.TryGetTarget(out item))
            {
                return GetStaticVariant(sprite, scale, item, native.Size, 1);
            }
            if (ExternalIcons.TryGetValue(icon, out external) && external.Item.TryGetTarget(out item))
            {
                return GetStaticVariant(sprite, scale, item, null, external.ScaleFactor);
            }
            return GetStaticVariant(sprite, scale, null, null, 1);
        }

        private static void ScalePreviewSprite(Item item, int scaleFactor, ref Task<Sprite> __result)
        {
            int tenths = SelectedRenderScale();
            if (tenths > StockScale && __result != null)
            {
                __result = ScalePreviewWhenReady(__result, tenths, item, scaleFactor);
            }
        }

        private static async Task<Sprite> ScalePreviewWhenReady(Task<Sprite> render, int tenths, Item item, int scaleFactor)
        {
            var sprite = await render;
            return IsFactoryFallback(sprite) ? sprite : GetStaticVariant(sprite, tenths, item, null, scaleFactor);
        }

        private static Sprite GetStaticVariant(Sprite source, int tenths, Item item, IntVec2? nativeSize, int scaleFactor)
        {
            if (!NeedsStaticScale(source, tenths))
            {
                return source;
            }
            var variants = StaticVariants.GetValue(source, key => new Dictionary<int, StaticVariant>());
            var texture = source.texture;
            if (texture == null) { return source; }
            uint version = texture.updateCount;
            StaticVariant variant;
            if (variants.TryGetValue(tenths, out variant) && variant.Revision == refreshRevision && variant.SourceVersion == version)
            {
                return variant.Sprite == null ? source : variant.Sprite;
            }

            Sprite scaled = null;
            Texture2D copy = null;
            try
            {
                var rect = source.rect;
                var originalSize = new IntVec2((int)rect.width, (int)rect.height);
                var targetSize = ChooseRenderSize(originalSize, tenths, maximumTextureSize);
                if (targetSize.X != originalSize.X || targetSize.Y != originalSize.Y)
                {
                    copy = LoadBakedSpritePixels(source, tenths, item, nativeSize, scaleFactor, targetSize) ??
                        CopySpritePixels(source, targetSize);
                    copy.filterMode = FilterMode.Bilinear;
                    var pivot = new Vector2(source.pivot.x / rect.width, source.pivot.y / rect.height);
                    float x = targetSize.X / rect.width;
                    float y = targetSize.Y / rect.height;
                    var border = source.border;
                    scaled = Sprite.Create(copy, new Rect(0, 0, targetSize.X, targetSize.Y), pivot,
                        source.pixelsPerUnit * x, 0, SpriteMeshType.FullRect,
                        new Vector4(border.x * x, border.y * y, border.z * x, border.w * y));
                    if (scaled == null)
                    {
                        throw new InvalidOperationException("Unity could not create the scaled sprite.");
                    }
                    copy.Apply(false, true);
                    MarkScaledSprite(scaled, false);
                }
            }
            catch (Exception error)
            {
                if (scaled != null) { UnityEngine.Object.Destroy(scaled); }
                if (copy != null) { UnityEngine.Object.Destroy(copy); }
                scaled = null;
                PluginLog.LogDebug("Kept the source item sprite: " + error.Message);
            }
            variants[tenths] = new StaticVariant(refreshRevision, version, scaled);
            return scaled == null ? source : scaled;
        }

        private static string GetStaticSourceSignature(Sprite source)
        {
            var stamp = StaticSignatures.GetValue(source, key => new SourceSignature());
            uint version = source.texture.updateCount;
            if (stamp.Value != null && stamp.Version == version) { return stamp.Value; }

            IntVec2 size;
            var pixels = ReadCatalogPixels(source, StockScale, out size);
            stamp.Value = HashSpritePixels(pixels, size);
            stamp.Version = version;
            return stamp.Value;
        }

        private static string HashSpritePixels(Color32[] pixels, IntVec2 size)
        {
            var bytes = new byte[8 + pixels.Length * 4];
            for (int i = 0; i < 4; i++)
            {
                bytes[i] = (byte)(size.X >> (i * 8));
                bytes[4 + i] = (byte)(size.Y >> (i * 8));
            }
            for (int i = 0; i < pixels.Length; i++)
            {
                int offset = 8 + i * 4;
                var pixel = pixels[i];
                bytes[offset] = pixel.r;
                bytes[offset + 1] = pixel.g;
                bytes[offset + 2] = pixel.b;
                bytes[offset + 3] = pixel.a;
            }
            using (var sha = SHA256.Create())
            {
                return HexDigest(sha.ComputeHash(bytes));
            }
        }

        private static Texture2D LoadBakedSpritePixels(Sprite source, int tenths, Item item,
            IntVec2? nativeSize, int scaleFactor, IntVec2 size)
        {
            if (item == null || tenths != scale || !CanUsePreparedCache(tenths) || !HasCompatibleIndex()) { return null; }
            Texture2D copy = null;
            try
            {
                var cellSize = nativeSize ?? (scaleFactor * ItemViewFactory.GetCellPixelSize(item.CalculateCellSize()));
                string key = CatalogFileName(item, IconsHash.GetItemHash(item), cellSize, true);
                if (!activeIndex.SpriteKeys.Contains(key)) { return null; }
                string name = CatalogFileWithVariant(key, GetStaticSourceSignature(source));
                StoredThumbnail image;
                if (!activeIndex.Images.TryGetValue(name, out image) || image.Width != size.X || image.Height != size.Y)
                {
                    return null;
                }
                var bytes = ReadStoredPng(CatalogImagePath(activeCache, name), image);
                if (bytes == null) { return null; }
                copy = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (ImageConversion.LoadImage(copy, bytes, false) && copy.width == size.X && copy.height == size.Y)
                {
                    return copy;
                }
            }
            catch (Exception error)
            {
                PluginLog.LogDebug("Could not reuse a prepared item sprite: " + error.Message);
            }
            if (copy != null) { UnityEngine.Object.Destroy(copy); }
            return null;
        }

        private static Texture2D CopySpritePixels(Sprite source, IntVec2 size)
        {
            CheckTextureBudget(size);
            Rect region;
            Vector2 offset;
            try
            {
                region = source.textureRect;
                offset = source.textureRectOffset;
            }
            catch (UnityException)
            {
                return CopyPackedSprite(source, size);
            }
            if (source.packed && source.packingRotation != SpritePackingRotation.None)
            {
                return CopyPackedSprite(source, size);
            }
            var placement = PlaceSpriteRegion(size, source.rect, region, offset);
            if (placement.width <= 0 || placement.height <= 0)
            {
                throw new InvalidOperationException("The sprite has no visible pixels in its original bounds.");
            }
            return CopyTextureRegion(source.texture, region, size, placement);
        }

        internal static RectInt PlaceSpriteRegion(IntVec2 size, Rect full, Rect region, Vector2 offset)
        {
            float sx = size.X / full.width;
            float sy = size.Y / full.height;
            int left = ClampPixel(offset.x * sx, size.X);
            int bottom = ClampPixel(offset.y * sy, size.Y);
            int right = ClampPixel((offset.x + region.width) * sx, size.X);
            int top = ClampPixel((offset.y + region.height) * sy, size.Y);
            return new RectInt(left, bottom, right - left, top - bottom);
        }

        private static int ClampPixel(float pixel, int limit)
        {
            return Math.Max(0, Math.Min(limit, (int)Math.Round(pixel, MidpointRounding.AwayFromZero)));
        }

        private static Texture2D CopyTextureRegion(Texture2D texture, Rect region, IntVec2 size, RectInt placement)
        {
            var activeTexture = RenderTexture.active;
            var buffer = RenderTexture.GetTemporary(placement.width, placement.height, 0, RenderTextureFormat.ARGB32);
            Texture2D copy = null;
            try
            {
                var uvScale = new Vector2(region.width / texture.width, region.height / texture.height);
                var uvOffset = new Vector2(region.x / texture.width, region.y / texture.height);
                Graphics.Blit(texture, buffer, uvScale, uvOffset);
                RenderTexture.active = buffer;
                copy = new Texture2D(size.X, size.Y, TextureFormat.RGBA32, false);
                if (placement.width != size.X || placement.height != size.Y)
                {
                    copy.SetPixels32(new Color32[size.X * size.Y]);
                }
                copy.ReadPixels(new Rect(0, 0, placement.width, placement.height), placement.x, placement.y);
                copy.Apply(false, false);
                return copy;
            }
            catch
            {
                if (copy != null)
                {
                    UnityEngine.Object.Destroy(copy);
                }
                throw;
            }
            finally
            {
                RenderTexture.active = activeTexture;
                RenderTexture.ReleaseTemporary(buffer);
            }
        }

        private static Texture2D CopyPackedSprite(Sprite source, IntVec2 size)
        {
            // Tight and rotated atlases describe the image through its mesh and UVs.
            var texture = source.texture;
            var uv = source.uv;
            var vertices = source.vertices;
            var indices = source.triangles;
            if (uv.Length == 0 || vertices.Length != uv.Length || indices.Length < 3)
            {
                throw new InvalidOperationException("The packed sprite has no usable image geometry.");
            }
            int x = Math.Max(0, (int)Math.Floor(uv.Min(point => point.x) * texture.width) - 1);
            int y = Math.Max(0, (int)Math.Floor(uv.Min(point => point.y) * texture.height) - 1);
            int right = Math.Min(texture.width, (int)Math.Ceiling(uv.Max(point => point.x) * texture.width) + 1);
            int top = Math.Min(texture.height, (int)Math.Ceiling(uv.Max(point => point.y) * texture.height) + 1);
            var regionSize = new IntVec2(right - x, top - y);
            CheckTextureBudget(regionSize);
            var region = CopyTextureRegion(texture, new Rect(x, y, regionSize.X, regionSize.Y), regionSize,
                new RectInt(0, 0, regionSize.X, regionSize.Y));
            try
            {
                var input = region.GetPixels32();
                var output = new Color32[size.X * size.Y];
                var bounds = source.rect;
                var pivot = source.pivot;
                for (int i = 0; i < vertices.Length; i++)
                {
                    Vector2 pixel = vertices[i] * source.pixelsPerUnit + pivot;
                    vertices[i] = new Vector2(pixel.x * size.X / bounds.width, pixel.y * size.Y / bounds.height);
                    uv[i] = new Vector2(uv[i].x * texture.width - x, uv[i].y * texture.height - y);
                }
                for (int i = 0; i + 2 < indices.Length; i += 3)
                {
                    int a = indices[i], b = indices[i + 1], c = indices[i + 2];
                    DrawPackedTriangle(output, size, input, regionSize, vertices[a], vertices[b], vertices[c], uv[a], uv[b], uv[c]);
                }

                var copy = new Texture2D(size.X, size.Y, TextureFormat.RGBA32, false);
                try
                {
                    copy.SetPixels32(output);
                    copy.Apply(false, false);
                    return copy;
                }
                catch
                {
                    UnityEngine.Object.Destroy(copy);
                    throw;
                }
            }
            finally
            {
                UnityEngine.Object.Destroy(region);
            }
        }

        private static void DrawPackedTriangle(Color32[] output, IntVec2 size, Color32[] input, IntVec2 texture,
            Vector2 a, Vector2 b, Vector2 c, Vector2 uvA, Vector2 uvB, Vector2 uvC)
        {
            Vector2 ab = b - a;
            Vector2 ac = c - a;
            float area = ab.x * ac.y - ab.y * ac.x;
            if (Math.Abs(area) < 0.0001f) { return; }
            int left = Math.Max(0, (int)Math.Floor(Math.Min(a.x, Math.Min(b.x, c.x))));
            int right = Math.Min(size.X - 1, (int)Math.Ceiling(Math.Max(a.x, Math.Max(b.x, c.x))));
            int bottom = Math.Max(0, (int)Math.Floor(Math.Min(a.y, Math.Min(b.y, c.y))));
            int top = Math.Min(size.Y - 1, (int)Math.Ceiling(Math.Max(a.y, Math.Max(b.y, c.y))));
            for (int y = bottom; y <= top; y++)
            {
                for (int x = left; x <= right; x++)
                {
                    var point = new Vector2(x + 0.5f - a.x, y + 0.5f - a.y);
                    float weightB = (point.x * ac.y - point.y * ac.x) / area;
                    float weightC = (ab.x * point.y - ab.y * point.x) / area;
                    float weightA = 1f - weightB - weightC;
                    if (weightA < -0.0001f || weightB < -0.0001f || weightC < -0.0001f) { continue; }
                    Vector2 texel = uvA * weightA + uvB * weightB + uvC * weightC;
                    output[y * size.X + x] = SamplePackedPixel(input, texture, texel);
                }
            }
        }

        private static Color32 SamplePackedPixel(Color32[] input, IntVec2 size, Vector2 uv)
        {
            float x = Math.Max(0f, Math.Min(size.X - 1f, uv.x - 0.5f));
            float y = Math.Max(0f, Math.Min(size.Y - 1f, uv.y - 0.5f));
            int x0 = (int)x, y0 = (int)y;
            int x1 = Math.Min(size.X - 1, x0 + 1), y1 = Math.Min(size.Y - 1, y0 + 1);
            Vector4 a = Vector4.Lerp(Premultiplied(input[y0 * size.X + x0]), Premultiplied(input[y0 * size.X + x1]), x - x0);
            Vector4 b = Vector4.Lerp(Premultiplied(input[y1 * size.X + x0]), Premultiplied(input[y1 * size.X + x1]), x - x0);
            Vector4 color = Vector4.Lerp(a, b, y - y0);
            if (color.w < 0.5f) { return new Color32(0, 0, 0, 0); }
            float unpremultiply = 255f / color.w;
            return new Color32(ToByte(color.x * unpremultiply), ToByte(color.y * unpremultiply),
                ToByte(color.z * unpremultiply), ToByte(color.w));
        }

        private static Vector4 Premultiplied(Color32 color)
        {
            float alpha = color.a / 255f;
            return new Vector4(color.r * alpha, color.g * alpha, color.b * alpha, color.a);
        }

        private static byte ToByte(float channel)
        {
            return (byte)Math.Min(255f, channel + 0.5f);
        }

        private static void CheckTextureBudget(IntVec2 size)
        {
            if (size.X <= 0 || size.Y <= 0 || size.X > maximumTextureSize || size.Y > maximumTextureSize ||
                size.X > MaximumIconEdge || size.Y > MaximumIconEdge || (long)size.X * size.Y > PixelBudget)
            {
                throw new InvalidOperationException("The sprite exceeds the thumbnail texture budget.");
            }
        }

        private static Color32[] ReadCatalogPixels(Sprite source, int tenths, out IntVec2 targetSize)
        {
            var rect = source.rect;
            var originalSize = new IntVec2((int)rect.width, (int)rect.height);
            targetSize = NeedsStaticScale(source, tenths)
                ? ChooseRenderSize(originalSize, tenths, maximumTextureSize) : originalSize;
            CheckTextureBudget(targetSize);
            var texture = source.texture;
            if (texture.isReadable && texture.width == targetSize.X && texture.height == targetSize.Y &&
                texture.width == originalSize.X && texture.height == originalSize.Y &&
                (!source.packed || source.packingRotation == SpritePackingRotation.None))
            {
                try
                {
                    return texture.GetPixels32();
                }
                catch (UnityException)
                {
                    // Some source texture formats require a render-target copy even when readable.
                }
            }
            var copy = CopySpritePixels(source, targetSize);
            try
            {
                return copy.GetPixels32();
            }
            finally
            {
                UnityEngine.Object.Destroy(copy);
            }
        }

        private static void TrackExternalIcon(Item item, int scaleFactor, ItemIcon icon)
        {
            if (refreshingExternalIcon || IsFactoryFallback(icon.Sprite))
            {
                return;
            }
            var request = ExternalIcons.GetValue(icon, key =>
            {
                var tracked = new ExternalIconRequest(key);
                if ((SeenExternalIcons.Count & 255) == 255)
                {
                    SeenExternalIcons.RemoveAll(old =>
                    {
                        ExternalIconRequest ignored;
                        return !old.TryGetTarget(out ignored);
                    });
                }
                SeenExternalIcons.Add(new WeakReference<ExternalIconRequest>(tracked));
                return tracked;
            });
            request.Item.SetTarget(item);
            request.ScaleFactor = scaleFactor;
        }

        private static void ScheduleExternalIconRefresh()
        {
            ExternalRefresh.Clear();
            for (int index = SeenExternalIcons.Count - 1; index >= 0; index--)
            {
                ExternalIconRequest request;
                if (!SeenExternalIcons[index].TryGetTarget(out request))
                {
                    SeenExternalIcons.RemoveAt(index);
                }
                else if (IconChangedSubscribers == null || IconChangedSubscribers.GetValue(request.Icon.Changed) != null)
                {
                    ExternalRefresh.Enqueue(request);
                }
            }
        }

        private static void PumpExternalIconRefresh()
        {
            if (ExternalRefresh.Count == 0)
            {
                return;
            }
            var request = ExternalRefresh.Dequeue();
            Item item;
            if (!request.Item.TryGetTarget(out item))
            {
                return;
            }

            try
            {
                refreshingExternalIcon = true;
                var refreshed = ItemViewFactory.LoadItemIcon(item, request.ScaleFactor, false);
                if (refreshed != null && refreshed.Sprite != null && !IsFactoryFallback(refreshed.Sprite))
                {
                    request.Icon.Sprite = refreshed.Sprite;
                    request.Icon.Changed.Invoke();
                }
            }
            catch (Exception error)
            {
                PluginLog.LogDebug("Kept an external item icon: " + error.Message);
            }
            finally
            {
                refreshingExternalIcon = false;
            }
        }
    }
}
