using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Bootstrap;
using EFT;
using EFT.InventoryLogic;
using HarmonyLib;
using UnityEngine;

namespace Codex.Spt.SharperIcons
{
    public sealed partial class Plugin
    {
        private const string CamoPluginId = "7Bpencil.WeaponCamoAndStickers";
        private const string TransmogPluginId = "com.fums.transmogged";
        private const string FultonPluginId = "com.tylevo.tsc2.fulton";
        private static readonly ConditionalWeakTable<Sprite, Dictionary<IntVec2, Sprite>> FultonSprites =
            new ConditionalWeakTable<Sprite, Dictionary<IntVec2, Sprite>>();
        private static readonly AsyncLocal<ItemIconCreator> RenderBundleCreator = new AsyncLocal<ItemIconCreator>();

        private static void InstallCatalogRendererPatches(Harmony harmony)
        {
            var render = RequireMethod(typeof(ItemIconCreator), "RenderModel");
            var stateMachine = render.GetCustomAttribute<AsyncStateMachineAttribute>().StateMachineType;
            harmony.Patch(RequireMethod(stateMachine, "MoveNext"), transpiler: PatchMethod("HandleOptionalPreviewPivot"));
            harmony.Patch(render, prefix: PatchMethod("BeginBundleAlias"), finalizer: PatchMethod("EndBundleAlias"));
            harmony.Patch(AccessTools.PropertyGetter(typeof(Item), "Prefab"), postfix: PatchMethod("UseBundleAlias"));
        }

        private static IEnumerable<CodeInstruction> HandleOptionalPreviewPivot(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var pivotIcon = AccessTools.DeclaredField(typeof(PreviewPivot), "Icon");
            var overrideIcon = AccessTools.DeclaredField(typeof(PreviewPivot.IconSettings), "overrideIcon");
            int replacements = 0;
            for (int index = 1; index < code.Count; index++)
            {
                if (code[index].opcode == OpCodes.Ldfld && Equals(code[index].operand, overrideIcon) &&
                    code[index - 1].opcode == OpCodes.Ldfld && Equals(code[index - 1].operand, pivotIcon))
                {
                    code[index - 1].opcode = OpCodes.Call;
                    code[index - 1].operand = AccessTools.DeclaredMethod(typeof(Plugin), "GetModelOverride");
                    code[index].opcode = OpCodes.Nop;
                    code[index].operand = null;
                    replacements++;
                }
            }
            if (replacements != 2)
            {
                throw new InvalidOperationException("The item renderer override-sprite reads changed.");
            }

            var invoke = AccessTools.DeclaredMethod(typeof(IconCreatorBase<Item, ItemIcon>.SpriteFactory), "Invoke");
            var capture = code.Single(instruction => instruction.Calls(invoke));
            capture.opcode = OpCodes.Call;
            capture.operand = AccessTools.DeclaredMethod(typeof(Plugin), "CaptureCatalogModel");
            return code;
        }

        private static Sprite GetModelOverride(PreviewPivot pivot)
        {
            return pivot == null || pivot.Icon == null ? null : pivot.Icon.overrideIcon;
        }

        private static Task<Sprite> CaptureCatalogModel(IconCreatorBase<Item, ItemIcon>.SpriteFactory render,
            GameObject model, PreviewPivot pivot)
        {
            if (RenderingCatalogProbe.Value != null)
            {
                var sprite = GetModelOverride(pivot);
                if (sprite != null) { return Task.FromResult(sprite); }
            }
            return render(model, pivot);
        }

        private static void BeginBundleAlias(ItemIconCreator __instance, out ItemIconCreator __state)
        {
            __state = RenderBundleCreator.Value;
            RenderBundleCreator.Value = __instance;
        }

        private static void EndBundleAlias(ItemIconCreator __state)
        {
            RenderBundleCreator.Value = __state;
        }

        private static void UseBundleAlias(ref ResourceKey __result)
        {
            var creator = RenderBundleCreator.Value;
            var resource = __result;
            if (creator == null || resource == null || string.IsNullOrEmpty(resource.path) ||
                !resource.path.StartsWith("Items/", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            bool known;
            string resolved = ResolveIconBundle(creator, resource.path, out known);
            if (known && resolved != null && resolved != resource.path)
            {
                __result = new ResourceKey { path = resolved, rcid = resource.rcid };
            }
        }

        private static void InstallOptionalPatches(Harmony harmony)
        {
            if (Chainloader.PluginInfos.ContainsKey(CamoPluginId))
            {
                var targets = new List<MethodInfo>();
                try
                {
                    var type = AccessTools.TypeByName(
                        "SevenBoldPencil.WeaponCamoAndStickers.Patch_ItemIconCreator_GetItemIcon");
                    var lookup = RequireMethod(type, "GetItemIcon");
                    var fill = RequireMethod(type, "FillIconWithNewSpriteAsync");
                    var capture = RequireMethod(type, "CaptureSpriteOfModel");
                    var render = RequireMethod(type, "method_3");
                    targets.AddRange(new[] { lookup, fill, capture, render });

                    harmony.Patch(lookup, transpiler: PatchMethod("UseRefreshLookup"));
                    harmony.Patch(fill, prefix: PatchMethod("BeginCamoRender"),
                        postfix: PatchMethod("TrackCamoRender"), finalizer: PatchMethod("EndRender"));
                    harmony.Patch(capture, transpiler: PatchMethod("ScaleCamoCapture"));
                    harmony.Patch(render, transpiler: PatchMethod("LimitCamoRenderTargets"));
                    PluginLog.LogInfo("Sharper thumbnails enabled for the Weapon Camo and Stickers renderer.");
                }
                catch (Exception error)
                {
                    foreach (var target in targets)
                    {
                        harmony.Unpatch(target, HarmonyPatchType.All, Id);
                    }
                    PluginLog.LogWarning("Could not patch the Weapon Camo and Stickers renderer: " + error.Message);
                }
            }

            if (Chainloader.PluginInfos.ContainsKey(TransmogPluginId))
            {
                MethodInfo render = null;
                try
                {
                    render = RequireMethod(AccessTools.TypeByName("Transmogged.Icons"), "Render");
                    harmony.Patch(render, transpiler: PatchMethod("UseRefreshLookup"));
                }
                catch (Exception error)
                {
                    if (render != null)
                    {
                        harmony.Unpatch(render, HarmonyPatchType.All, Id);
                    }
                    PluginLog.LogWarning("Could not enable live refresh for transMOGGED thumbnails: " + error.Message);
                }
            }

            if (Chainloader.PluginInfos.ContainsKey(FultonPluginId))
            {
                MethodInfo getSprite = null;
                try
                {
                    getSprite = RequireMethod(AccessTools.TypeByName("SamSWAT.FireSupport.ArysReloaded.Unity.FultonKitIcon"), "Get");
                    harmony.Patch(getSprite, prefix: PatchMethod("ScaleFultonSource"), postfix: PatchMethod("PreserveFultonLayout"));
                    PluginLog.LogInfo("Fulton kit thumbnails use the original high-resolution source.");
                }
                catch (Exception error)
                {
                    if (getSprite != null)
                    {
                        harmony.Unpatch(getSprite, HarmonyPatchType.All, Id);
                    }
                    PluginLog.LogWarning("The Fulton source hook is unavailable. The generic item sprite path still applies. " + error.Message);
                }
            }
        }

        private static MethodInfo RequireMethod(Type type, string name)
        {
            var method = type == null ? null : AccessTools.DeclaredMethod(type, name);
            if (method == null)
            {
                throw new MissingMethodException(name);
            }
            return method;
        }

        private static IEnumerable<CodeInstruction> ScaleCamoCapture(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            var renderCall = code.Single(instruction => instruction.opcode == OpCodes.Call &&
                ((MethodInfo)instruction.operand).Name == "method_3");
            ScaleCaptureCalls(code, generator, renderCall, FindIconCall(code, "CreateSprite"));
            return code;
        }

        private static IEnumerable<CodeInstruction> LimitCamoRenderTargets(IEnumerable<CodeInstruction> instructions)
        {
            return LimitTargetAllocations(instructions, OpCodes.Ldarg_2);
        }

        private static bool BeginCamoRender(ItemIconCreator __0, ItemIcon icon, Item item, IntVec2 size,
            ref bool saveToFile, ref Task __result, out int __state)
        {
            __state = RenderScale.Value;
            return BeginItemRender(__0, icon, item, size, ref saveToFile, ref __result);
        }

        private static void ScaleFultonSource(ref int __0, ref int __1, out IntVec2 __state)
        {
            __state = new IntVec2(__0, __1);
            int tenths = SelectedRenderScale();
            if (tenths > StockScale)
            {
                var size = ChooseRenderSize(__state, tenths, maximumTextureSize);
                __0 = size.X;
                __1 = size.Y;
            }
        }

        private static void PreserveFultonLayout(ref Sprite __result, IntVec2 __state)
        {
            if (__result == null || __state.X <= 0 || __state.Y <= 0 ||
                (__result.rect.width == __state.X && __result.rect.height == __state.Y))
            {
                return;
            }

            var variants = FultonSprites.GetValue(__result, key => new Dictionary<IntVec2, Sprite>());
            Sprite sprite;
            if (!variants.TryGetValue(__state, out sprite) || sprite == null)
            {
                var rect = __result.rect;
                try
                {
                    var pivot = new Vector2(__result.pivot.x / rect.width, __result.pivot.y / rect.height);
                    sprite = Sprite.Create(__result.texture, rect, pivot, __result.pixelsPerUnit * rect.width / __state.X,
                        0, SpriteMeshType.FullRect);
                    if (sprite == null)
                    {
                        return;
                    }
                    sprite.name = __result.name;
                    MarkScaledSprite(sprite, false);
                    variants[__state] = sprite;
                }
                catch (Exception error)
                {
                    PluginLog.LogDebug("Could not adjust the Fulton icon size: " + error.Message);
                    return;
                }
            }
            __result = sprite;
        }
    }
}
