using System;
using System.Reflection;
using System.Collections.Generic;
using System.Threading.Tasks;
using EFT.InventoryLogic;
using SPTushonka.Reflection.Il2Cpp;
using SPTushonka.Reflection.Patching;
using UnityEngine;

namespace Codex.Spt.SharperIcons
{
    public sealed partial class Plugin
    {
        // In 3.0.0 the Mono transpiler changed the capture size AFTER SetupScene.
        // IL2CPP inlines CaptureSpriteOfModel. Keep the requested output on the native
        // task, substituting the original grid size only while framing that model.
        private sealed class FrameRequest
        {
            internal ItemIconCreator Creator;
            internal IntVec2 Original, Output;
            internal Texture2D CameraTexture;
            internal bool Framed;
        }

        private static FrameRequest pendingFrame;
        private static bool framingHook;
        private static bool warnedFraming;
        private static readonly HashSet<(int Width, int Height)> CameraDiagnostics = new();
        private static bool samplingWarning;
        private static bool copyHook;

        private static void InstallCameraPatches()
        {
            try
            {
                var patch = new ScenePatch();
                patch.Enable();
                framingHook = patch.IsActive;
                if (!framingHook) throw new MissingMethodException("SetupScene");
                PluginLog.LogInfo("Original item scene dimensions enabled for model captures.");
            }
            catch (Exception ex)
            {
                PluginLog.LogWarning("Original scene dimensions unavailable. Using the game framing. " + ex.Message);
            }
            try
            {
                var copy = new CameraCopyPatch();
                copy.Enable();
                copyHook = copy.IsActive;
            }
            catch (Exception ex) { PluginLog.LogWarning("Camera copy hook unavailable: " + ex.Message); }
            PluginLog.LogInfo("Sampling " + (ExtraSamples && framingHook && copyHook ? "Extra" : "Classic") + ".");
        }

        internal static bool MatchFrame(IntPtr owner, IntPtr caller, IntVec2 original, IntVec2 output, IntVec2 actual)
        {
            return owner != IntPtr.Zero && owner == caller && original.X > 0 && original.Y > 0 &&
                output.X > original.X && output.Y > original.Y && actual.X == output.X && actual.Y == output.Y;
        }

        private static async Task<(Sprite Image, bool Owned)> RenderModelAsync(ItemIconCreator creator, Item item, IntVec2 original, IntVec2 target, bool forCatalog = false)
        {
            if (target.X == original.X && target.Y == original.Y)
                return (await creator.GetItemSpriteAsync(item, original).AsManaged(), false);

            // Live and catalog renders share one queue. A timed-out task may finish
            // after its successor. Never clear the successor's request from that task.
            var capture = WorkingSize(target, maximumTextureSize, ExtraSamples && copyHook && framingHook);
            var frame = new FrameRequest { Creator = creator, Original = original, Output = capture };
            pendingFrame = frame;
            try
            {
                var sprite = await creator.GetItemSpriteAsync(item, capture).AsManaged();
                if (!IsModelCapture(sprite, capture)) return (sprite, false); // bundle or packed sprite
                bool fresh = frame.CameraTexture != null && frame.CameraTexture.Pointer == sprite.texture.Pointer;
                if (framingHook && !frame.Framed && !warnedFraming)
                {
                    warnedFraming = true;
                    PluginLog.LogWarning("No matching SetupScene. Check the camera diagnostics.");
                }
                bool reduce = capture.X != target.X || capture.Y != target.Y;
                bool trace = CameraDiagnostics.Count < 40 && CameraDiagnostics.Add((target.X, target.Y));
                if (trace)
                {
                    var scene = frame.Framed ? original : capture;
                    PluginLog.LogInfo($"Item capture {IdText(item.TemplateId)} scene {scene.X}x{scene.Y}, " +
                        $"readback {capture.X}x{capture.Y}, output {target.X}x{target.Y}, " +
                        $"camera match {fresh}, area requested {reduce}.");
                }
                if (!reduce) return (sprite, fresh);
                try
                {
                    if (!fresh || !frame.Framed)
                        throw new InvalidOperationException("The camera did not confirm the private supersampled texture.");
                    var resolved = ResolveModel(sprite, capture, target, forCatalog);
                    if (trace) PluginLog.LogInfo($"Extra completed {capture.X}x{capture.Y} -> {target.X}x{target.Y}.");
                    return (resolved, true);
                }
                catch (Exception ex)
                {
                    if (!samplingWarning || trace)
                    {
                        samplingWarning = true;
                        PluginLog.LogWarning("Retrying at classic resolution: " + ex.Message);
                    }
                    // Re-render with the original recipe. A large intermediate must never
                    // reach the static sprite path, the grid, or the saved catalog.
                    frame.Output = target;
                    frame.Framed = false;
                    frame.CameraTexture = null;
                    var retry = await creator.GetItemSpriteAsync(item, target).AsManaged();
                    return (retry, retry != null && frame.CameraTexture != null && retry.texture == frame.CameraTexture);
                }
                finally
                {
                    if (fresh)
                    {
                        UnityEngine.Object.Destroy(sprite.texture);
                        UnityEngine.Object.Destroy(sprite);
                    }
                }
            }
            finally { if (pendingFrame == frame) pendingFrame = null; }
        }

        private sealed class ScenePatch : ModulePatch
        {
            protected override MethodBase GetTargetMethod() =>
                typeof(IconCreatorBase<Item, ItemIcon>).GetMethod(nameof(ItemIconCreator.SetupScene));

            [PatchPrefix]
            private static void Before(IconCreatorBase<Item, ItemIcon> __instance, ref IntVec2 textureSize,
                out FrameRequest __state)
            {
                __state = null;
                var frame = pendingFrame;
                if (frame == null || frame.Framed || !MainThread.IsCurrent || __instance == null ||
                    !MatchFrame(frame.Creator.Pointer, __instance.Pointer, frame.Original, frame.Output, textureSize)) return;
                __state = frame;
                frame.Framed = true;
                textureSize = frame.Original;
            }

            // The client passes an in parameter. Restore the caller's value before
            // IconCamera.Render, including when a native or third-party hook throws.
            [PatchFinalizer]
            private static void Restore(ref IntVec2 textureSize, FrameRequest __state)
            {
                if (__state != null) textureSize = __state.Output;
            }
        }

        // 48982 creates a NEW texture in this call, after its native MSAA resolve
        // and Blit. Its name is not evidence of ownership. Never free other textures.
        private sealed class CameraCopyPatch : ModulePatch
        {
            protected override MethodBase GetTargetMethod() =>
                typeof(IconCamera).GetMethod(nameof(IconCamera.CopyRenderTextureToTexture));

            [PatchPostfix]
            private static void After(IconCamera __instance, int width, int height, Texture2D __result)
            {
                var frame = pendingFrame;
                if (frame == null || !frame.Framed || width != frame.Output.X || height != frame.Output.Y ||
                    !MainThread.IsCurrent || __result == null) return;
                if (frame.Creator._renderCamera?.Pointer == __instance.Pointer) frame.CameraTexture = __result;
            }
        }

        internal static int GetOversampling(IntVec2 size, int textureLimit)
        {
            return size.X <= textureLimit / 2 && size.Y <= textureLimit / 2 &&
                (long)size.X * size.Y * 4 <= PixelBudget ? 2 : 1;
        }

        internal static int GetSampleCount(IntVec2 size, int oversampling)
        {
            long renderPixels = (long)size.X * size.Y * oversampling * oversampling;
            for (int samples = 8; samples > 1; samples /= 2)
            {
                if (renderPixels * samples <= PixelBudget)
                {
                    return samples;
                }
            }
            return 1;
        }

        // 48982 already requests a 2x-by-2x, 8-sample camera before the CPU readback.
        // Only add samples if the full native target still fits the v3 allocation budget.
        internal static IntVec2 WorkingSize(IntVec2 target, int limit, bool extra)
        {
            if (!extra || target.X <= 0 || target.Y <= 0 || target.X > limit || target.Y > limit) return target;
            for (int quarters = 8; quarters > 4; quarters--)
            {
                var candidate = new IntVec2
                {
                    X = (target.X * quarters + 2) / 4,
                    Y = (target.Y * quarters + 2) / 4
                };
                if (GetOversampling(candidate, limit) == 2 && GetSampleCount(candidate, 2) == 8)
                    return candidate;
            }
            return target;
        }

        private static Sprite ResolveModel(Sprite source, IntVec2 capture, IntVec2 target, bool forCatalog)
        {
            Color32[] pixels;
            if (source.texture.isReadable)
            {
                var input = source.texture.GetPixels32();
                pixels = ResolveSpan(input.AsSpan(), capture, target);
                GC.KeepAlive(input);
            }
            else
            {
                var input = ReadCatalogPixels(source, StockScale, out var actual);
                if (actual.X != capture.X || actual.Y != capture.Y) throw new InvalidOperationException("Readback size mismatch.");
                pixels = AreaResolve(input, capture, target);
            }
            var texture = new Texture2D(target.X, target.Y, TextureFormat.RGBA32, false);
            try
            {
                texture.SetPixels32(pixels, 0);
                texture.filterMode = FilterMode.Bilinear;
                texture.wrapMode = TextureWrapMode.Clamp;
                texture.Apply(false, !forCatalog);
                return CreateModelSprite(texture, target, StockScale);
            }
            catch
            {
                UnityEngine.Object.Destroy(texture);
                throw;
            }
        }

        // Integrate each destination pixel's exact footprint in the higher-resolution
        // capture. Positive coverage weights only. Transparent RGB cannot bleed into edges.
        internal static Color32[] AreaResolve(Color32[] input, IntVec2 src, IntVec2 dst) => ResolveSpan(input, src, dst);

        private static Color32[] ResolveSpan(ReadOnlySpan<Color32> input, IntVec2 src, IntVec2 dst)
        {
            if (src.X < dst.X || src.Y < dst.Y || dst.X <= 0 || dst.Y <= 0 ||
                src.X > MaximumIconEdge || src.Y > MaximumIconEdge ||
                src.X * src.Y > PixelBudget || input.Length != src.X * src.Y)
                throw new ArgumentException("Invalid model resolve dimensions.");
            var output = new Color32[dst.X * dst.Y];
            long area = src.X * src.Y;
            for (int y = 0; y < dst.Y; ++y)
            {
                int bottom = y * src.Y, top = bottom + src.Y;
                for (int x = 0; x < dst.X; ++x)
                {
                    int left = x * src.X, right = left + src.X;
                    long sum = 0, red = 0, green = 0, blue = 0;
                    for (int j = bottom / dst.Y; j * dst.Y < top; ++j)
                    {
                        int dy = Math.Min(top, (j + 1) * dst.Y) - Math.Max(bottom, j * dst.Y);
                        for (int i = left / dst.X; i * dst.X < right; ++i)
                        {
                            int dx = Math.Min(right, (i + 1) * dst.X) - Math.Max(left, i * dst.X);
                            Color32 color = input[j * src.X + i];
                            long weight = (long)dx * dy * color.a;
                            sum += weight;
                            red += weight * color.r;
                            green += weight * color.g;
                            blue += weight * color.b;
                        }
                    }
                    long alpha = (sum + area / 2) / area;
                    if (alpha == 0) continue;
                    output[y * dst.X + x] = new Color32
                    {
                        r = (byte)((red + sum / 2) / sum),
                        g = (byte)((green + sum / 2) / sum),
                        b = (byte)((blue + sum / 2) / sum),
                        a = (byte)alpha
                    };
                }
            }
            return output;
        }
    }
}
