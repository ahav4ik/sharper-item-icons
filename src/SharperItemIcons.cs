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

[assembly: AssemblyVersion("3.0.0.0")]

namespace Codex.Spt.SharperIcons
{
    [BepInPlugin(Id, "ahav4ik-SharperItemIcons", "3.0.0")]
    [BepInProcess("EscapeFromTarkov.exe")]
    [BepInDependency(CamoPluginId, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(TransmogPluginId, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(FultonPluginId, BepInDependency.DependencyFlags.SoftDependency)]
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
        private static int scale = StockScale;
        private static int maximumTextureSize = MaximumIconEdge;
        private static BepInEx.Logging.ManualLogSource PluginLog;

        private ConfigEntry<string> resolution;
        private bool patchesReady;

        private sealed class ScaleOptionList : AcceptableValueList<string>
        {
            public ScaleOptionList() : base(ScaleOptions) { }

            public override object Clamp(object value)
            {
                if (CatalogBusy && lockedSelection != null) { return lockedSelection; }
                return NormalizeScaleOption(value as string);
            }
        }

        private void Awake()
        {
            PluginLog = Logger;
            resolution = Config.Bind("Inventory", "Icon resolution", ScaleOptions[0],
                new ConfigDescription("Item thumbnails for the inventory, traders and flea market.",
                    new ScaleOptionList(), new ConfigurationManagerAttributes
                    {
                        CustomDrawer = entry => DrawCatalogControls((ConfigEntry<string>)entry)
                    }));

            maximumTextureSize = Math.Max(1, SystemInfo.maxTextureSize);
            var harmony = new Harmony(Id);
            try
            {
                ReadCatalogState(ReadConfiguredScale(resolution));
                InstallPatches(harmony);
                InstallOptionalPatches(harmony);
                patchesReady = true;
                catalogAvailable = true;
                Logger.LogInfo("Active item thumbnail resolution x" + ScaleLabel(scale) + ".");
            }
            catch (Exception error)
            {
                harmony.UnpatchSelf();
                checkStatus = "Unavailable. See the BepInEx log.";
                Logger.LogError("Sharper item icons were disabled because the game patches could not be installed: " + error);
            }
        }

        private void Update()
        {
            if (!patchesReady)
            {
                return;
            }

            PumpCatalog();
            if (!CatalogRendererBusy)
            {
                PumpLiveRefresh();
            }
        }

        private static int ReadConfiguredScale(ConfigEntry<string> entry)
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
            harmony.Patch(constructor, postfix: PatchMethod("RememberGameCachePath"));
            InstallLivePatches(harmony);
            InstallItemSpritePatches(harmony);
            InstallCatalogRendererPatches(harmony);
        }

        private static HarmonyMethod PatchMethod(string name)
        {
            return new HarmonyMethod(AccessTools.DeclaredMethod(typeof(Plugin), name));
        }

        private static void RememberGameCachePath(ItemIconCreator __instance)
        {
            originalGameCache = __instance._cachePath;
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
            var sprite = CreateSpriteAtScale(texture, originalSize, GetEffectiveRenderScale(creator), creator is ItemIconCreator);
            var probe = RenderingCatalogProbe.Value;
            if (probe != null && creator is ItemIconCreator && sprite != null)
            {
                probe.OwnedSprites.Add(sprite);
            }
            return sprite;
        }

        private static Sprite CreateCachedSprite(Texture2D texture, object creator, IntVec2 originalSize, string path)
        {
            int cachedScale = StockScale;
            int catalogScale;
            if (creator is ItemIconCreator && TryGetCatalogScale(path, out catalogScale))
            {
                cachedScale = catalogScale;
            }
            return CreateSpriteAtScale(texture, originalSize, cachedScale, creator is ItemIconCreator);
        }

        private static Sprite CreateSpriteAtScale(Texture2D texture, IntVec2 originalSize, int scaleTenths, bool itemIcon)
        {
            int spriteScale = scaleTenths > StockScale
                ? GetSpriteScale(texture.width, texture.height, originalSize, scaleTenths) : StockScale;
            var spriteArea = new Rect(0f, 0f, texture.width, texture.height);
            var sprite = Sprite.Create(texture, spriteArea, Vector2.zero, NativePixelsPerUnit * (spriteScale / 10f));
            if (itemIcon)
            {
                MarkScaledSprite(sprite, true);
            }
            return sprite;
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
            ScaleCaptureCalls(code, generator, FindIconCall(code, "method_3"), FindIconCall(code, "CreateSprite"));
            return code;
        }

        private static void ScaleCaptureCalls(List<CodeInstruction> code, ILGenerator generator,
            CodeInstruction renderCall, CodeInstruction spriteCall)
        {
            var renderSize = generator.DeclareLocal(typeof(IntVec2));

            // The original size stays available to recover the effective scale after rendering.
            InsertBefore(code, renderCall,
                new CodeInstruction(OpCodes.Ldarg_0), Call("GetRenderSize"),
                new CodeInstruction(OpCodes.Stloc, renderSize), new CodeInstruction(OpCodes.Ldloca, renderSize));

            InsertBefore(code, spriteCall, new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_2), new CodeInstruction(OpCodes.Ldobj, typeof(IntVec2)));
            spriteCall.operand = AccessTools.DeclaredMethod(typeof(Plugin), "CreateRenderedSprite");
        }

        private static IEnumerable<CodeInstruction> ScaleCachedSprite(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var code = instructions.ToList();
            var spriteCall = FindIconCall(code, "CreateSprite");
            var stateMachine = original.DeclaringType;
            InsertBefore(code, spriteCall,
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, AccessTools.DeclaredField(stateMachine, "IconCreatorBase")),
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, AccessTools.DeclaredField(stateMachine, "size")),
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, AccessTools.DeclaredField(stateMachine, "iconPath")));
            spriteCall.operand = AccessTools.DeclaredMethod(typeof(Plugin), "CreateCachedSprite");
            return code;
        }

        private static IEnumerable<CodeInstruction> LimitRenderTargets(IEnumerable<CodeInstruction> instructions)
        {
            return LimitTargetAllocations(instructions, OpCodes.Ldarg_1);
        }

        private static IEnumerable<CodeInstruction> LimitTargetAllocations(IEnumerable<CodeInstruction> instructions, OpCode sizeArgument)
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
                ReplaceWithRenderQuery(code, constant, sizeArgument, "ChooseOversampling");
            }
            ReplaceWithRenderQuery(code, samplesConstant, sizeArgument, "ChooseSampleCount");
            return code;
        }

        private static void ReplaceWithRenderQuery(List<CodeInstruction> code, CodeInstruction constant, OpCode sizeArgument, string method)
        {
            InsertBefore(code, constant, new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(sizeArgument));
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
