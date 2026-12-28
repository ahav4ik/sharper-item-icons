using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using EFT.InventoryLogic;
using EFT.UI.DragAndDrop;
using UnityEngine;

namespace Codex.Spt.SharperIcons
{
    public sealed partial class Plugin
    {
        private static readonly ConditionalWeakTable<Sprite, SourceSignature> StaticSignatures =
            new ConditionalWeakTable<Sprite, SourceSignature>();
        private sealed class SourceSignature
        {
            internal uint Version;
            internal string Value;
        }

        private static bool NeedsStaticScale(Sprite sprite, int tenths)
        {
            return tenths > StockScale && sprite != null;
        }

        private static Sprite GetStaticVariant(Sprite source, int tenths, Item item, IntVec2? nativeSize, int scaleFactor)
        {
            if (!NeedsStaticScale(source, tenths))
            {
                return source;
            }
            var texture = source.texture;
            if (texture == null) return source;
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

                }
            }
            catch (Exception error)
            {
                if (scaled != null) { UnityEngine.Object.Destroy(scaled); }
                if (copy != null) { UnityEngine.Object.Destroy(copy); }
                scaled = null;
                if (LoggedSources.Add("sprite-copy-failed")) PluginLog.LogWarning("Kept the source item sprite: " + error);
            }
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
            catch (Exception)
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

        // Build 48982 has the two-argument Blit. The scale/offset overload calls a missing
        // native entry point. Crop the atlas at native resolution before scaling the isolated tile.
        private static Texture2D CopyTextureRegion(Texture2D texture, Rect region, IntVec2 size, RectInt placement)
        {
            CheckTextureBudget(size);
            int tw = texture.width, th = texture.height;
            int left = ClampPixel(region.x, tw), bottom = ClampPixel(region.y, th);
            int width = ClampPixel(region.xMax, tw) - left, height = ClampPixel(region.yMax, th) - bottom;
            if (width <= 0 || height <= 0 || placement.width <= 0 || placement.height <= 0 ||
                placement.x < 0 || placement.y < 0 || placement.xMax > size.X || placement.yMax > size.Y)
                throw new InvalidOperationException("Invalid item sprite crop or padding.");
            bool full = left == 0 && bottom == 0 && width == tw && height == th;
            bool resize = width != placement.width || height != placement.height;
            var prior = RenderTexture.active;
            RenderTexture buffer = null;
            Texture2D crop = null, copy = null;
            try
            {
                if (!full)
                {
                    if (tw > maximumTextureSize || th > maximumTextureSize)
                        throw new InvalidOperationException("Item atlas exceeds the render target limit.");
                    buffer = RenderTexture.GetTemporary(tw, th, 0, RenderTextureFormat.ARGB32);
                    Graphics.Blit(texture, buffer);
                    RenderTexture.active = buffer;
                    if (resize)
                    {
                        CheckTextureBudget(new IntVec2 { X = width, Y = height });
                        crop = new Texture2D(width, height, TextureFormat.RGBA32, false);
                        crop.ReadPixels(new Rect(left, bottom, width, height), 0, 0, false);
                        crop.wrapMode = TextureWrapMode.Clamp;
                        crop.filterMode = FilterMode.Bilinear;
                        crop.Apply(false, false);
                        RenderTexture.active = prior;
                        RenderTexture.ReleaseTemporary(buffer);
                        buffer = null;
                    }
                }
                if (full || resize)
                {
                    buffer = RenderTexture.GetTemporary(placement.width, placement.height, 0, RenderTextureFormat.ARGB32);
                    Graphics.Blit(full ? texture : crop, buffer);
                    RenderTexture.active = buffer;
                    left = bottom = 0;
                }
                copy = new Texture2D(size.X, size.Y, TextureFormat.RGBA32, false);
                if (placement.width != size.X || placement.height != size.Y)
                    copy.SetPixels32(new Color32[size.X * size.Y], 0);
                copy.ReadPixels(new Rect(left, bottom, placement.width, placement.height), placement.x, placement.y, false);
                copy.Apply(false, false);
                return copy;
            }
            catch
            {
                if (copy != null) UnityEngine.Object.Destroy(copy);
                throw;
            }
            finally
            {
                RenderTexture.active = prior;
                if (buffer != null) RenderTexture.ReleaseTemporary(buffer);
                if (crop != null) UnityEngine.Object.Destroy(crop);
            }
        }

        private static Texture2D CopyPackedSprite(Sprite source, IntVec2 size)
        {
            // Tight and rotated atlases describe the image through its mesh and UVs.
            var texture = source.texture;
            Vector2[] uv = source.uv;
            Vector2[] vertices = source.vertices;
            ushort[] indices = source.triangles;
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
                Color32[] input = region.GetPixels32();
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
                catch (Exception)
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

    }
}
