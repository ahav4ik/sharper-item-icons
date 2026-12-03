using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using EFT.UI.Health;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace Codex.Spt.SharperIcons
{
    public sealed partial class Plugin
    {
        private enum InterfaceIconGroup { Hud, Navigation, Hideout, MainMenu }

        private const int InterfaceTextureEdgeLimit = 4096;
        private const long InterfacePixelsPerGroup = 16L * 1024 * 1024;
        private const int InterfaceTextureCountLimit = 128;

        private static readonly ConditionalWeakTable<Image, InterfaceGroup> InterfaceImages =
            new ConditionalWeakTable<Image, InterfaceGroup>();
        private static readonly InterfaceGroup[] InterfaceGroups =
        {
            new InterfaceGroup("HUD resolution"), new InterfaceGroup("Bottom bar resolution"),
            new InterfaceGroup("Hideout markers resolution"), new InterfaceGroup("Main menu hover resolution")
        };

        private sealed class InterfaceGroup
        {
            internal readonly string Name;
            internal ConfigEntry<string> Option;
            internal int Scale = StockScale;
            internal long Pixels;
            internal bool ReportedFirstTexture;
            internal readonly List<WeakReference<Image>> Images = new List<WeakReference<Image>>();
            internal readonly Dictionary<int, InterfaceTexture> Textures = new Dictionary<int, InterfaceTexture>();

            internal InterfaceGroup(string name)
            {
                Name = name;
            }
        }

        private sealed class InterfaceTexture
        {
            internal readonly WeakReference<Texture2D> Source;
            internal readonly Texture2D Variant;
            internal readonly long Pixels;

            internal InterfaceTexture(Texture2D source, Texture2D variant, long pixels)
            {
                Source = new WeakReference<Texture2D>(source);
                Variant = variant;
                Pixels = pixels;
            }
        }

        private void ConfigureInterfaceIconOptions()
        {
            BindInterfaceIconOption(InterfaceIconGroup.Hud,
                "Weight, health, water and energy symbols in the character statistics row.");
            BindInterfaceIconOption(InterfaceIconGroup.Navigation,
                "Navigation symbols in the bottom menu bar.");
            BindInterfaceIconOption(InterfaceIconGroup.Hideout,
                "Module symbols on the hideout overview map, with the original opacity and effects.");
            BindInterfaceIconOption(InterfaceIconGroup.MainMenu,
                "The character, trade, hideout and exit symbols shown on hover in the main menu.");
        }

        private void BindInterfaceIconOption(InterfaceIconGroup groupId, string description)
        {
            var group = InterfaceGroups[(int)groupId];
            group.Option = Config.Bind("Interface icons", group.Name, ScaleOptions[0],
                new ConfigDescription(description, new ScaleOptionList()));
        }

        private static void ApplyInterfaceIconOptions()
        {
            foreach (var group in InterfaceGroups)
            {
                int selected = ConfiguredScale(group.Option);
                if (selected == group.Scale)
                {
                    continue;
                }

                group.Scale = selected;
                group.ReportedFirstTexture = false;
                foreach (var texture in group.Textures.Values)
                {
                    if (texture.Variant != null)
                    {
                        UnityEngine.Object.Destroy(texture.Variant);
                    }
                }
                group.Textures.Clear();
                group.Pixels = 0;
                for (int index = group.Images.Count - 1; index >= 0; index--)
                {
                    Image image;
                    if (!group.Images[index].TryGetTarget(out image) || image == null)
                    {
                        group.Images.RemoveAt(index);
                    }
                    else
                    {
                        image.SetMaterialDirty();
                    }
                }
            }
        }

        private static void AddInterfaceIcon(Image image, InterfaceIconGroup groupId)
        {
            InterfaceGroup registered;
            if (image == null || InterfaceImages.TryGetValue(image, out registered))
            {
                return;
            }

            var group = InterfaceGroups[(int)groupId];
            InterfaceImages.Add(image, group);
            group.Images.Add(new WeakReference<Image>(image));
            if (group.Scale > StockScale)
            {
                image.SetMaterialDirty();
            }
        }

        private static void InstallInterfaceIconPatches(Harmony harmony)
        {
            var updateMaterial = AccessTools.DeclaredMethod(typeof(Graphic), "UpdateMaterial", Type.EmptyTypes);
            harmony.Patch(updateMaterial, transpiler: PatchMethod("UseRegisteredInterfaceTexture"));
            var showStats = AccessTools.DeclaredMethod(typeof(HealthParametersPanel), "Show",
                new[] { typeof(EFT.HealthSystem.IBaseHealthController), typeof(EFT.InventoryLogic.Inventory), typeof(EFT.SkillManager) });
            harmony.Patch(showStats, postfix: PatchMethod("RegisterHudGlyphs"));
            InstallNavigationIconBindings(harmony);
            InstallHideoutIconBindings(harmony);
            InstallMainMenuIconBindings(harmony);
        }

        private static void RegisterHudGlyphs(HealthParametersPanel __instance)
        {
            RegisterHealthParameterGlyph(__instance._weight);
            RegisterHealthParameterGlyph(__instance._overallHealth);
            RegisterHealthParameterGlyph(__instance._hydration);
            RegisterHealthParameterGlyph(__instance._energy);
        }

        private static void RegisterHealthParameterGlyph(HealthParameterPanel parameter)
        {
            if (parameter != null)
            {
                AddInterfaceIcon(parameter._icon, InterfaceIconGroup.Hud);
            }
        }

        private static IEnumerable<CodeInstruction> UseRegisteredInterfaceTexture(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var setter = AccessTools.DeclaredMethod(typeof(CanvasRenderer), "SetTexture", new[] { typeof(Texture) });
            var setTexture = code.Single(instruction => instruction.Calls(setter));
            InsertBefore(code, setTexture, new CodeInstruction(OpCodes.Ldarg_0), Call("GetRegisteredInterfaceTexture"));
            return code;
        }

        private static Texture GetRegisteredInterfaceTexture(Texture original, Graphic graphic)
        {
            var image = graphic as Image;
            InterfaceGroup group;
            if (ReferenceEquals(image, null) || !InterfaceImages.TryGetValue(image, out group) || group.Scale <= StockScale)
            {
                return original;
            }

            var source = original as Texture2D;
            var sprite = image.overrideSprite;
            if (source == null || sprite == null || sprite.texture != source)
            {
                return original;
            }

            int key = source.GetInstanceID();
            InterfaceTexture entry;
            if (group.Textures.TryGetValue(key, out entry))
            {
                Texture2D previous;
                if (entry.Source.TryGetTarget(out previous) && previous == source)
                {
                    return entry.Variant != null ? entry.Variant : original;
                }

                group.Textures.Remove(key);
                group.Pixels -= entry.Pixels;
                if (entry.Variant != null)
                {
                    UnityEngine.Object.Destroy(entry.Variant);
                }
            }

            int width;
            int height;
            if (group.Textures.Count >= InterfaceTextureCountLimit ||
                !TryChooseInterfaceSize(source.width, source.height, group.Scale, maximumTextureSize,
                    InterfacePixelsPerGroup - group.Pixels, out width, out height))
            {
                return original;
            }

            bool usedCubic;
            var variant = CreateInterfaceIconTexture(source, width, height, out usedCubic);
            long pixels = variant == null ? 0 : (long)width * height;
            group.Pixels += pixels;
            group.Textures.Add(key, new InterfaceTexture(source, variant, pixels));
            if (variant != null && !group.ReportedFirstTexture && PluginLog != null)
            {
                group.ReportedFirstTexture = true;
                PluginLog.LogInfo(group.Name + " at x" + ScaleLabel(group.Scale) + ": " + source.name + " " +
                    source.width + "x" + source.height + " -> " + width + "x" + height + " (" +
                    (usedCubic ? "alpha-aware bicubic" : "bilinear fallback") + ").");
            }
            return variant != null ? variant : original;
        }

        internal static bool TryChooseInterfaceSize(int sourceWidth, int sourceHeight, int scaleTenths, int hardwareEdge,
            long availablePixels, out int width, out int height)
        {
            width = sourceWidth;
            height = sourceHeight;
            int edge = Math.Min(InterfaceTextureEdgeLimit, hardwareEdge);
            if (sourceWidth < 2 || sourceHeight < 2 || sourceWidth >= edge || sourceHeight >= edge)
            {
                return false;
            }

            for (int factor = Math.Min(scaleTenths, MaximumScale); factor > StockScale; factor--)
            {
                int candidateWidth = ScalePixels(sourceWidth, factor);
                int candidateHeight = ScalePixels(sourceHeight, factor);
                if (candidateWidth <= edge && candidateHeight <= edge && (long)candidateWidth * candidateHeight <= availablePixels &&
                    (candidateWidth > sourceWidth || candidateHeight > sourceHeight))
                {
                    width = candidateWidth;
                    height = candidateHeight;
                    return true;
                }
            }

            return false;
        }

        private static Texture2D CreateInterfaceIconTexture(Texture2D source, int width, int height, out bool usedCubic)
        {
            usedCubic = false;
            if ((long)width * height <= 1024 * 1024)
            {
                Texture2D variant = null;
                try
                {
                    Color32[] originalPixels = ReadInterfacePixels(source);
                    Color32[] scaledPixels = UpscaleInterfacePixels(originalPixels, source.width, source.height, width, height);
                    BleedTransparentInterfaceEdges(scaledPixels, width, height);
                    variant = NewInterfaceTexture(source, width, height);
                    variant.SetPixels32(scaledPixels);
                    variant.Apply(false, true);
                    usedCubic = true;
                    return variant;
                }
                catch (Exception)
                {
                    if (variant != null)
                    {
                        UnityEngine.Object.Destroy(variant);
                    }
                }
            }

            try
            {
                return CopyInterfaceTexture(source, width, height, FilterMode.Bilinear, false);
            }
            catch (Exception error)
            {
                if (PluginLog != null)
                {
                    PluginLog.LogWarning("Used the original interface icon after an upscale failed: " + error.Message);
                }
                return null;
            }
        }

        private static Color32[] ReadInterfacePixels(Texture2D source)
        {
            if (source.isReadable)
            {
                try
                {
                    return source.GetPixels32(0);
                }
                catch (UnityException)
                {
                    // Some readable compressed texture formats do not support GetPixels32.
                }
            }

            var readable = CopyInterfaceTexture(source, source.width, source.height, FilterMode.Point, true);
            try
            {
                return readable.GetPixels32(0);
            }
            finally
            {
                UnityEngine.Object.Destroy(readable);
            }
        }

        private static Texture2D NewInterfaceTexture(Texture2D source, int width, int height)
        {
            return new Texture2D(width, height, TextureFormat.RGBA32, false, !source.isDataSRGB)
            {
                name = "Sharper Item Icons: " + source.name,
                hideFlags = HideFlags.HideAndDontSave,
                filterMode = FilterMode.Bilinear,
                wrapModeU = source.wrapModeU,
                wrapModeV = source.wrapModeV
            };
        }

        private static Texture2D CopyInterfaceTexture(Texture2D source, int width, int height, FilterMode sampling, bool keepReadable)
        {
            RenderTexture active = RenderTexture.active;
            bool srgbWrite = GL.sRGBWrite;
            FilterMode filter = source.filterMode;
            RenderTexture buffer = null;
            Texture2D result = null;
            try
            {
                bool srgb = source.isDataSRGB;
                buffer = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32,
                    srgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                result = NewInterfaceTexture(source, width, height);
                source.filterMode = sampling;
                GL.sRGBWrite = buffer.sRGB;
                Graphics.Blit(source, buffer);
                RenderTexture.active = buffer;
                result.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                result.Apply(false, !keepReadable);
                return result;
            }
            catch
            {
                if (result != null)
                {
                    UnityEngine.Object.Destroy(result);
                }
                throw;
            }
            finally
            {
                source.filterMode = filter;
                GL.sRGBWrite = srgbWrite;
                RenderTexture.active = active;
                if (buffer != null)
                {
                    RenderTexture.ReleaseTemporary(buffer);
                }
            }
        }
    }
}
