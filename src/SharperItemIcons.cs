using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using BepInEx;
using BepInEx.Configuration;
using EFT.InventoryLogic;
using HarmonyLib;
using UnityEngine;

[assembly: AssemblyVersion("2.1.2.0")]

namespace Codex.Spt.SharperIcons
{
    [BepInPlugin(Id, "ahav4ik-SharperItemIcons", "2.1.2")]
    [BepInProcess("EscapeFromTarkov.exe")]
    public sealed partial class Plugin : BaseUnityPlugin
    {
        public const string Id = "local.codex.spt.sharperitemicons";

        private const int MaximumIconEdge = 4096;
        private const long PixelBudget = 8L * 1024 * 1024;
        private const float NativePixelsPerUnit = 100f;
        private const string TargetAssemblyId = "cc2d80b0-6d5b-4cb1-a581-6d2cc901d4c7";
        private const string CacheNamespacePrefix = "Codex-SharperItemIcons-x";
        private const int StockScale = 10;
        private const int MaximumScale = 20;
        private static readonly string[] ScaleOptions = Enumerable.Range(StockScale, MaximumScale - StockScale + 1)
            .Select(tenths => tenths == StockScale ? "1.0 (Off)" : (tenths / 10m).ToString("0.0", CultureInfo.InvariantCulture))
            .ToArray();
        private static readonly ConditionalWeakTable<Texture2D, object> ItemThumbnailTextures = new ConditionalWeakTable<Texture2D, object>();

        private static int scale = 20;
        private static int startupScale = 20;
        private static int maximumTextureSize = MaximumIconEdge;
        private static BepInEx.Logging.ManualLogSource PluginLog;

        private ConfigEntry<string> resolution;
        private ConfigEntry<bool> liveApply;
        private volatile bool settingsPending;
        private bool patchesReady;

        private sealed class ScaleOptionList : AcceptableValueList<string>
        {
            public ScaleOptionList() : base(ScaleOptions) { }

            public override object Clamp(object value)
            {
                return NormalizeScaleOption(value as string);
            }
        }

        private void Awake()
        {
            PluginLog = Logger;
            resolution = Config.Bind("Inventory", "Icon resolution", ScaleOptions[0],
                new ConfigDescription("Resolution per axis for item thumbnails. " +
                    "Each startup multiplier has its own item cache. Large textures are capped to limit VRAM use.",
                    new ScaleOptionList()));
            liveApply = Config.Bind("Inventory", "Apply changes without restarting", false,
                "On: apply item and interface icon changes in the current session. Off: save them for the next launch.");
            ConfigureInterfaceIconOptions();

            startupScale = ReadConfiguredScale();
            scale = startupScale;
            maximumTextureSize = Math.Max(1, SystemInfo.maxTextureSize);
            var harmony = new Harmony(Id);
            try
            {
                InstallPatches(harmony);
                ApplyInterfaceIconOptions();
                Config.SettingChanged += OnSettingChanged;
                patchesReady = true;
                Logger.LogInfo("Resolution x" + ScaleLabel(scale) + "; live apply " + (liveApply.Value ? "on" : "off") + ".");
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf();
                Logger.LogError("Sharper item icons were disabled because the game patches could not be installed: " + error);
            }
        }

        private void OnSettingChanged(object sender, SettingChangedEventArgs args)
        {
            settingsPending = true;
        }

        private void Update()
        {
            if (!patchesReady)
            {
                return;
            }

            if (settingsPending)
            {
                settingsPending = false;
                if (liveApply.Value)
                {
                    ApplySettings();
                }
            }
            PumpLiveRefresh();
        }

        private void ApplySettings()
        {
            ApplyInterfaceIconOptions();
            int requestedScale = ReadConfiguredScale();
            if (requestedScale != scale)
            {
                scale = requestedScale;
                ScheduleLiveRefresh();
                Logger.LogInfo("Applied resolution x" + ScaleLabel(scale) + " in the current session.");
            }
        }

        private int ReadConfiguredScale()
        {
            return ConfiguredScale(resolution);
        }

        private static int ConfiguredScale(ConfigEntry<string> entry)
        {
            return StockScale + Math.Max(0, Array.IndexOf(ScaleOptions, entry.Value));
        }

        internal static string NormalizeScaleOption(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), ScaleOptions[0], StringComparison.OrdinalIgnoreCase))
            {
                return ScaleOptions[0];
            }

            string number = value.Trim();
            if (number.StartsWith("X", StringComparison.OrdinalIgnoreCase) || number.StartsWith("×", StringComparison.Ordinal))
            {
                number = number.Substring(1);
            }

            decimal factor;
            if (!decimal.TryParse(number.Replace('_', '.').Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out factor))
            {
                return ScaleOptions[0];
            }

            if (factor <= 1m) return ScaleOptions[0];
            if (factor >= 2m) return ScaleOptions[ScaleOptions.Length - 1];
            int tenths = (int)Math.Round(factor * 10m, MidpointRounding.AwayFromZero);
            return ScaleOptions[tenths - StockScale];
        }

        private static string ScaleLabel(int scaleTenths)
        {
            return (scaleTenths / 10m).ToString("0.#", CultureInfo.InvariantCulture);
        }

        private static string FolderName(int scaleTenths)
        {
            return CacheNamespacePrefix + ScaleLabel(scaleTenths);
        }

        internal static void InstallPatches(Harmony harmony)
        {
            if (typeof(ItemIconCreator).Module.ModuleVersionId != new Guid(TargetAssemblyId))
            {
                throw new NotSupportedException("This plugin was built for the installed SPT 4.1.6 / EFT 40743 client.");
            }

            var creatorType = typeof(IconCreatorBase<Item, ItemIcon>);
            var constructor = typeof(ItemIconCreator).GetConstructors(AccessTools.all)
                .Single(candidate => !candidate.IsStatic);
            var capture = AccessTools.DeclaredMethod(creatorType, "CaptureSpriteOfModel");
            var render = AccessTools.DeclaredMethod(creatorType, "method_3");
            var loadCache = AccessTools.DeclaredMethod(creatorType, "LoadFromUserCacheAsync");
            var stateMachine = loadCache.GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType;
            if (stateMachine.ContainsGenericParameters)
            {
                stateMachine = stateMachine.GetGenericTypeDefinition().MakeGenericType(typeof(Item), typeof(ItemIcon));
            }
            var moveNext = AccessTools.DeclaredMethod(stateMachine, "MoveNext");

            harmony.Patch(capture, transpiler: PatchMethod("ScaleCapture"));
            harmony.Patch(moveNext, transpiler: PatchMethod("ScaleCachedSprite"));
            harmony.Patch(render, transpiler: PatchMethod("LimitRenderTargets"));
            harmony.Patch(constructor, postfix: PatchMethod("RedirectCache"));
            InstallLivePatches(harmony);
            InstallInterfaceIconPatches(harmony);
        }

        private static HarmonyMethod PatchMethod(string name)
        {
            return new HarmonyMethod(AccessTools.DeclaredMethod(typeof(Plugin), name));
        }

        private static void RedirectCache(ItemIconCreator __instance)
        {
            if (startupScale <= StockScale)
            {
                return;
            }
            __instance._cachePath = Path.Combine(__instance._cachePath, FolderName(startupScale));
            __instance._indexPath = Path.Combine(__instance._cachePath, "index.json");
        }

        private static bool UsesPluginCache(object creator)
        {
            var itemCreator = creator as ItemIconCreator;
            return itemCreator != null && startupScale > StockScale &&
                Path.GetFileName(itemCreator._cachePath) == FolderName(startupScale);
        }

        private static IntVec2 GetRenderSize(ref IntVec2 size, object creator)
        {
            int renderScale = GetEffectiveRenderScale(creator);
            return renderScale > StockScale ? ChooseRenderSize(size, renderScale, maximumTextureSize) : size;
        }

        internal static IntVec2 ChooseRenderSize(IntVec2 size, int requestedScaleTenths, int textureLimit)
        {
            int edgeLimit = Math.Min(textureLimit, MaximumIconEdge);
            if (size.X <= 0 || size.Y <= 0 || size.X > edgeLimit || size.Y > edgeLimit)
            {
                return size;
            }

            for (int tenths = Math.Min(requestedScaleTenths, MaximumScale); tenths > StockScale; tenths--)
            {
                int width = ScalePixels(size.X, tenths);
                int height = ScalePixels(size.Y, tenths);
                if (width <= edgeLimit && height <= edgeLimit && (long)width * height <= PixelBudget)
                {
                    return new IntVec2(width, height);
                }
            }
            return size;
        }

        private static int ScalePixels(int pixels, int scaleTenths)
        {
            return (int)(((long)pixels * scaleTenths + 5) / 10);
        }

        internal static int GetSpriteScale(int width, int height, IntVec2 originalSize, int requestedScaleTenths)
        {
            if (originalSize.X <= 0 || originalSize.Y <= 0 || originalSize.X > MaximumIconEdge || originalSize.Y > MaximumIconEdge ||
                (width == originalSize.X && height == originalSize.Y))
            {
                return StockScale;
            }
            for (int tenths = Math.Min(requestedScaleTenths, MaximumScale); tenths > StockScale; tenths--)
            {
                if (width == ScalePixels(originalSize.X, tenths) && height == ScalePixels(originalSize.Y, tenths))
                {
                    return tenths;
                }
            }
            return StockScale;
        }

        private static Sprite CreateRenderedSprite(Texture2D texture, object creator, IntVec2 originalSize)
        {
            return CreateSpriteAtScale(texture, originalSize, GetEffectiveRenderScale(creator), creator is ItemIconCreator);
        }

        private static Sprite CreateCachedSprite(Texture2D texture, object creator, IntVec2 originalSize)
        {
            return CreateSpriteAtScale(texture, originalSize, UsesPluginCache(creator) ? startupScale : StockScale,
                creator is ItemIconCreator);
        }

        private static Sprite CreateSpriteAtScale(Texture2D texture, IntVec2 originalSize, int scaleTenths, bool itemThumbnail)
        {
            if (itemThumbnail)
            {
                ItemThumbnailTextures.GetOrCreateValue(texture);
            }
            int spriteScale = scaleTenths > StockScale
                ? GetSpriteScale(texture.width, texture.height, originalSize, scaleTenths) : StockScale;
            var spriteArea = new Rect(0f, 0f, texture.width, texture.height);
            return Sprite.Create(texture, spriteArea, Vector2.zero, NativePixelsPerUnit * (spriteScale / 10f));
        }

        private static bool IsManagedItemThumbnailTexture(Texture2D texture)
        {
            object marker;
            return !ReferenceEquals(texture, null) && ItemThumbnailTextures.TryGetValue(texture, out marker);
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

        private static int ChooseOversampling(object creator, ref IntVec2 size)
        {
            return GetEffectiveRenderScale(creator) > StockScale ? GetOversampling(size, maximumTextureSize) : 2;
        }

        private static int ChooseSampleCount(object creator, ref IntVec2 size)
        {
            return GetEffectiveRenderScale(creator) > StockScale ? GetSampleCount(size, GetOversampling(size, maximumTextureSize)) : 8;
        }

        private static IEnumerable<CodeInstruction> ScaleCapture(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            var renderCall = FindIconCall(code, "method_3");
            var spriteCall = FindIconCall(code, "CreateSprite");
            var renderSize = generator.DeclareLocal(typeof(IntVec2));

            // The original size stays available to recover the effective scale after rendering.
            InsertBefore(code, renderCall,
                new CodeInstruction(OpCodes.Ldarg_0), Call("GetRenderSize"),
                new CodeInstruction(OpCodes.Stloc, renderSize), new CodeInstruction(OpCodes.Ldloca, renderSize));

            InsertBefore(code, spriteCall, new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_2), new CodeInstruction(OpCodes.Ldobj, typeof(IntVec2)));
            spriteCall.operand = AccessTools.DeclaredMethod(typeof(Plugin), "CreateRenderedSprite");
            return code;
        }

        private static IEnumerable<CodeInstruction> ScaleCachedSprite(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var code = instructions.ToList();
            var spriteCall = FindIconCall(code, "CreateSprite");
            var stateMachine = original.DeclaringType;
            InsertBefore(code, spriteCall,
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, AccessTools.DeclaredField(stateMachine, "IconCreatorBase")),
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, AccessTools.DeclaredField(stateMachine, "size")));
            spriteCall.operand = AccessTools.DeclaredMethod(typeof(Plugin), "CreateCachedSprite");
            return code;
        }

        private static IEnumerable<CodeInstruction> LimitRenderTargets(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var oversamplingConstants = code.Take(code.FindIndex(instruction => IsCall(instruction, typeof(RenderTexture), "GetTemporary")))
                .Where(instruction => instruction.opcode == OpCodes.Ldc_I4_2).ToArray();
            var samplesConstant = code.Take(code.FindIndex(instruction => IsCall(instruction, typeof(RenderTexture), "GetTemporary")))
                .Single(instruction => instruction.opcode == OpCodes.Ldc_I4_8);
            if (oversamplingConstants.Length != 2)
            {
                throw new InvalidOperationException("The stock icon renderer's width and height multipliers were not found.");
            }

            foreach (var constant in oversamplingConstants)
            {
                ReplaceWithRenderQuery(code, constant, "ChooseOversampling");
            }
            ReplaceWithRenderQuery(code, samplesConstant, "ChooseSampleCount");
            return code;
        }

        private static void ReplaceWithRenderQuery(List<CodeInstruction> code, CodeInstruction constant, string method)
        {
            InsertBefore(code, constant, new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1));
            constant.opcode = OpCodes.Call;
            constant.operand = AccessTools.DeclaredMethod(typeof(Plugin), method);
        }

        private static CodeInstruction FindIconCall(IEnumerable<CodeInstruction> code, string name)
        {
            return code.Single(instruction => IsCall(instruction, typeof(IconCreatorBase<,>), name));
        }

        private static bool IsCall(CodeInstruction instruction, Type declaringType, string name)
        {
            var method = instruction.operand as MethodInfo;
            if (instruction.opcode != OpCodes.Call || method == null || method.Name != name)
            {
                return false;
            }
            Type methodType = method.DeclaringType;
            return (methodType.IsGenericType ? methodType.GetGenericTypeDefinition() : methodType) == declaringType;
        }

        private static CodeInstruction Call(string name)
        {
            return new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(Plugin), name));
        }

        private static void InsertBefore(List<CodeInstruction> code, CodeInstruction target, params CodeInstruction[] additions)
        {
            additions[0].labels.AddRange(target.labels);
            target.labels.Clear();
            code.InsertRange(code.IndexOf(target), additions);
        }
    }
}
