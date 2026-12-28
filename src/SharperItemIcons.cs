using System;
using System.Globalization;
using System.Linq;
using BepInEx.Unity.IL2CPP;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace Codex.Spt.SharperIcons
{
    [BepInPlugin(Id, "ahav4ik-SharperItemIcons", "4.0.6")]
    [BepInDependency("com.sptushonka.core", ">=5.0.0 <5.1.0")]
    [BepInProcess("EscapeFromTarkov.exe")]
    [BepInDependency(CamoPluginId, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(TransmogPluginId, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency(FultonPluginId, BepInDependency.DependencyFlags.SoftDependency)]
    public sealed partial class Plugin : BasePlugin
    {
        public const string Id = "local.codex.spt.sharperitemicons";

        private const int MaximumIconEdge = 4096;
        private const long PixelBudget = 8L * 1024 * 1024;
        private const float NativePixelsPerUnit = 100f;
        // 4.0.5 changes residency only. Keep 4.0.4 disk thumbnails compatible.
        private const string TargetAssemblyId = "SPT5-48982-4.0.4";
        private const int StockScale = 10;
        private const int MaximumScale = 20;
        private static readonly string[] ScaleOptions = Enumerable.Range(StockScale, MaximumScale - StockScale + 1)
            .Select(tenths => tenths == StockScale ? "1.0 (Off)" : (tenths / 10m).ToString("0.0", CultureInfo.InvariantCulture))
            .ToArray();
        private static int scale = StockScale;
        private static int maximumTextureSize = MaximumIconEdge;
        private static BepInEx.Logging.ManualLogSource PluginLog;

        private ConfigEntry<string> resolution;
        private static bool patchesReady;

        private sealed class ScaleOptionList : AcceptableValueList<string>
        {
            public ScaleOptionList() : base(ScaleOptions) { }

            public override object Clamp(object value)
            {
                if (CatalogBusy && lockedSelection != null) { return lockedSelection; }
                return NormalizeScaleOption(value as string);
            }
        }

        public override void Load()
        {
            PluginLog = Log;
            resolution = Config.Bind("Inventory", "Icon resolution", ScaleOptions[0],
                new ConfigDescription("Item thumbnails for the inventory, traders and flea market.",
                    new ScaleOptionList(), new ConfigurationManagerAttributes
                    {
                        CustomDrawer = entry => DrawCatalogControls((ConfigEntry<string>)entry)
                    }));

            try
            {
                var build = System.Diagnostics.FileVersionInfo.GetVersionInfo(BepInEx.Paths.ExecutablePath);
                if (build.FilePrivatePart != 48982)
                    throw new NotSupportedException("Expected client build 48982, found " + build.FileVersion);
                if (SystemInfo.maxTextureSize > 0) maximumTextureSize = Math.Min(SystemInfo.maxTextureSize, MaximumIconEdge);
                ReadCatalogState(ReadConfiguredScale(resolution));
                InitSessionCache();
                AddComponent<IconPump>();
                InstallPatches();
                patchesReady = true;
                catalogAvailable = true;
                Log.LogInfo("Active item thumbnail resolution x" + ScaleLabel(scale) + ".");
            }
            catch (Exception error)
            {
                patchesReady = false;
                checkStatus = "Unavailable. See the BepInEx log.";
                Log.LogError("Sharper item icons were disabled because the game patches could not be installed: " + error);
            }
        }

        internal static void Tick()
        {
            if (!patchesReady) return;
            try
            {
                PumpLiveRefresh();
            }
            catch (Exception error) { LogRenderError(error); }
            try
            {
                PumpCatalog();
            }
            catch (Exception error)
            {
                queuedOperation = null;
                catalogError = error.GetBaseException().Message;
                if (catalogJob != null) catalogJob.StopReason = "interrupted by an error";
                LogRenderError(error);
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
                    return new IntVec2 { X = width, Y = height };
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

    }

    public sealed class IconPump : MonoBehaviour
    {
        public IconPump(IntPtr pointer) : base(pointer) { }
        public void Update() => Plugin.Tick();
    }
}
