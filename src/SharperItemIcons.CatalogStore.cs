using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Bootstrap;
using EFT.InventoryLogic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Codex.Spt.SharperIcons
{
    public sealed partial class Plugin
    {
        private const int CatalogSchema = 5;
        private const int CacheSchema = 1;
        private const int MaximumPngBytes = (int)(PixelBudget * 5);
        private static readonly List<Task> CatalogReads = new List<Task>();
        private static IconCache activeCache;
        private static IconCacheIndex activeIndex;
        private static CatalogSnapshot checkedCatalog;
        private static string originalGameCache;
        private static string rendererRevision;

        private static string CatalogImageRoot
        {
            get { return Path.Combine(BepInEx.Paths.BepInExRootPath, "cache", "SharperItemIcons"); }
        }

        private static string CatalogConfigRoot
        {
            get { return Path.Combine(BepInEx.Paths.ConfigPath, "SharperItemIcons"); }
        }

        private static string CheckedCatalogPath { get { return Path.Combine(CatalogConfigRoot, "checked-catalog.json"); } }
        private static string ActiveCachePath { get { return Path.Combine(CatalogConfigRoot, "active-cache.json"); } }

        private sealed class IconCache
        {
            public string Folder;
            public int Scale;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public int? DisplayScale;
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
            public int Format;
        }

        private sealed class IconCacheIndex
        {
            public int Schema = CacheSchema;
            public int Scale;
            public string RendererRevision;
            public Dictionary<string, IndexedThumbnail> Entries = new Dictionary<string, IndexedThumbnail>(StringComparer.Ordinal);
            public Dictionary<string, StoredThumbnail> Images = new Dictionary<string, StoredThumbnail>(StringComparer.Ordinal);
            internal readonly HashSet<string> SpriteKeys = new HashSet<string>(StringComparer.Ordinal);
            internal readonly HashSet<string> ModelKeys = new HashSet<string>(StringComparer.Ordinal);

            internal void IndexImageKeys()
            {
                foreach (string name in Images.Keys)
                {
                    var keys = name.StartsWith("sprite-", StringComparison.Ordinal) ? SpriteKeys : ModelKeys;
                    int suffix = name.LastIndexOf('-');
                    if (suffix > 0) { keys.Add(name.Substring(0, suffix) + ".png"); }
                }
            }
        }

        private sealed class IndexedThumbnail
        {
            public string Image;
            public string Revision;
        }

        private sealed class StoredThumbnail
        {
            public int Width;
            public int Height;
            public int Bytes;
            public string Digest;
        }

        private sealed class CatalogSnapshot
        {
            public int Schema;
            public DateTime CheckedUtc;
            public List<CatalogEntry> Entries;
        }

        private sealed class CatalogEntry
        {
            public string Kind;
            public string Id;
            public string TemplateId;
            public string Name;
            public string Prefab;
            public string ResolvedBundle;
            public string Revision;
            public bool ServiceTemplate;
            public string CheckStatus;
            public string CatalogChange;
            public string Image;
            public int? Width;
            public int? Height;
            public string Status = "pending";
            public string Details;

            internal string Key { get { return Kind + "/" + Id; } }
        }

        private sealed class OperationReport
        {
            public string Operation;
            public DateTime FinishedUtc;
            public decimal? Resolution;
            public int Total;
            public int Processed;
            public int Succeeded;
            public int Skipped;
            public int Failed;
            public int Pending;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public bool? CachePublished;
            public int? Staged;
            public int? Reused;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public int? AppliedEntries { get; set; }
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public int? Saved;
            public int Added;
            public int Changed;
            public int Removed;
            public string StopReason;
            public string Error;
            public string CleanupWarning;
            public List<CatalogEntry> Entries;
            public List<CatalogEntry> RemovedEntries;
        }

        private static string ReportPath(bool update)
        {
            return Path.Combine(CatalogConfigRoot, update ? "update-report.json" : "check-report.json");
        }

        private static T ReadJson<T>(string path) where T : class
        {
            if (!File.Exists(path))
            {
                return null;
            }
            try
            {
                return JsonConvert.DeserializeObject<T>(File.ReadAllText(path));
            }
            catch (Exception error)
            {
                PluginLog.LogWarning("Could not read " + Path.GetFileName(path) + ": " + error.Message);
                return null;
            }
        }

        private static void WriteJson(string path, object value)
        {
            var bytes = new UTF8Encoding(false).GetBytes(JsonConvert.SerializeObject(value, Formatting.Indented));
            WriteCatalogFile(path, bytes);
        }

        private static void ReadCatalogState(int configured)
        {
            checkedCatalog = ReadJson<CatalogSnapshot>(CheckedCatalogPath);
            if (checkedCatalog != null && (checkedCatalog.Schema != CatalogSchema || checkedCatalog.Entries == null ||
                checkedCatalog.Entries.Any(entry => entry == null || string.IsNullOrEmpty(entry.Id) ||
                    string.IsNullOrEmpty(entry.Revision)) ||
                checkedCatalog.Entries.Select(entry => entry.Key).Distinct(StringComparer.Ordinal).Count() != checkedCatalog.Entries.Count))
            {
                checkedCatalog = null;
            }
            activeCache = ReadCachePointer();
            if (activeCache == null)
            {
                activeCache = ImportLegacyCache(configured);
                try
                {
                    WriteJson(ActiveCachePath, activeCache);
                }
                catch (Exception error)
                {
                    PluginLog.LogWarning("Could not save the initial active resolution: " + error.Message);
                }
            }
            int? preferred = activeCache.DisplayScale;
            scale = preferred >= StockScale && preferred <= MaximumScale ? preferred.Value : activeCache.Scale;
            activeIndex = ReadCacheIndex(activeCache);
            var previousCheck = ReadJson<OperationReport>(ReportPath(false));
            var previousUpdate = ReadJson<OperationReport>(ReportPath(true));
            if (previousCheck != null) { checkStatus = FormatReport(previousCheck); }
            if (previousUpdate != null) { updateStatus = FormatReport(previousUpdate); }
            if (checkedCatalog == null && previousCheck != null)
            {
                checkStatus = "Check required to prepare the current catalog.";
            }
        }

        private static IconCache ReadCachePointer()
        {
            var cache = ReadJson<IconCache>(ActiveCachePath);
            int folderScale;
            return cache != null && cache.Scale >= StockScale && cache.Scale <= MaximumScale &&
                (cache.Folder == null || (TryParseCacheFolder(cache.Folder, out folderScale) && folderScale == cache.Scale))
                ? cache : null;
        }

        private static IconCacheIndex ReadCacheIndex(IconCache cache)
        {
            if (cache.Format != CacheSchema || cache.Folder == null) { return null; }
            var index = ReadJson<IconCacheIndex>(CatalogImagePath(cache, "index.json"));
            if (index == null || index.Schema != CacheSchema || index.Scale != cache.Scale || index.Images == null ||
                index.Entries == null || string.IsNullOrEmpty(index.RendererRevision) ||
                index.Images.Any(pair => !IsValidCacheImageName(pair.Key) || !IsValidStoredThumbnail(pair.Value)) ||
                index.Entries.Values.Any(entry => entry == null || string.IsNullOrEmpty(entry.Image) ||
                    !index.Images.ContainsKey(entry.Image) || string.IsNullOrEmpty(entry.Revision)))
            {
                PluginLog.LogWarning("The active thumbnail index is unavailable. The item renderer will generate thumbnails on demand.");
                return null;
            }
            index.IndexImageKeys();
            return index;
        }

        private static bool IsValidCacheImageName(string name)
        {
            return !string.IsNullOrEmpty(name) && name.Length <= 180 && name.EndsWith(".png", StringComparison.Ordinal) &&
                (name.StartsWith("model-", StringComparison.Ordinal) || name.StartsWith("sprite-", StringComparison.Ordinal)) &&
                name.Substring(0, name.Length - 4).All(character => char.IsLetterOrDigit(character) || character == '-');
        }

        private static bool IsValidStoredThumbnail(StoredThumbnail image)
        {
            return image != null && image.Width > 0 && image.Width <= MaximumIconEdge &&
                image.Height > 0 && image.Height <= MaximumIconEdge && (long)image.Width * image.Height <= PixelBudget &&
                image.Bytes >= 45 && image.Bytes <= MaximumPngBytes &&
                image.Digest != null && image.Digest.Length == 64;
        }

        private static IconCache ImportLegacyCache(int configured)
        {
            var previous = ReadJson<JObject>(Path.Combine(CatalogConfigRoot, "catalog.json"));
            var oldValue = previous == null ? null : previous["Resolution"];
            decimal oldResolution;
            int tenths = oldValue != null &&
                decimal.TryParse(oldValue.ToString(Formatting.None), NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out oldResolution) && oldResolution >= 1m && oldResolution <= 2m
                ? (int)(oldResolution * 10m) : configured;
            string folder = "x" + tenths.ToString(CultureInfo.InvariantCulture);
            return Directory.Exists(Path.Combine(CatalogImageRoot, folder))
                ? new IconCache { Folder = folder, Scale = tenths }
                : new IconCache { Scale = configured };
        }

        private static bool TryParseCacheFolder(string name, out int tenths)
        {
            tenths = 0;
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }
            if (name.Length == 3 && name[0] == 'x')
            {
                return ParseSupportedScale(name.Substring(1), out tenths);
            }
            Guid id;
            return name.Length == 39 && name.StartsWith("set-", StringComparison.Ordinal) && name[6] == '-' &&
                Guid.TryParseExact(name.Substring(7), "N", out id) && ParseSupportedScale(name.Substring(4, 2), out tenths);
        }

        private static bool ParseSupportedScale(string value, out int tenths)
        {
            return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out tenths) &&
                tenths >= StockScale && tenths <= MaximumScale;
        }

        private static IconCache CreateStagingCache(int tenths)
        {
            return new IconCache
            {
                Scale = tenths, Format = CacheSchema,
                Folder = "set-" + tenths.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")
            };
        }

        private static string FileRevision(string path)
        {
            if (string.IsNullOrEmpty(path)) { return ""; }
            try
            {
                Uri uri;
                if (Uri.TryCreate(path, UriKind.Absolute, out uri) && !uri.IsFile) { return path; }
                if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && uri != null) { path = uri.LocalPath; }
                string file = Path.IsPathRooted(path) ? path : Path.Combine(BepInEx.Paths.GameRootPath ?? "", path);
                var info = new FileInfo(file);
                return info.Exists ? path + "/" + info.Length.ToString(CultureInfo.InvariantCulture) +
                    "/" + info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) : path;
            }
            catch (IOException) { return path; }
            catch (ArgumentException) { return path; }
            catch (UnauthorizedAccessException) { return path; }
        }

        private static string GetRendererRevision()
        {
            if (rendererRevision == null)
            {
                var revision = new StringBuilder(TargetAssemblyId).Append('/').Append(CacheSchema).Append('/').Append(maximumTextureSize);
                foreach (var plugin in Chainloader.PluginInfos.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    if (plugin.Key == Id) { continue; }
                    revision.Append('\n').Append(plugin.Key).Append('/').Append(plugin.Value.Metadata.Version).Append('/')
                        .Append(FileRevision(plugin.Value.Location));
                }
                rendererRevision = HashText(revision.ToString());
            }
            return rendererRevision;
        }

        private static string HashText(string value)
        {
            ulong pathHash = 14695981039346656037UL;
            unchecked
            {
                foreach (char character in value ?? "")
                {
                    pathHash = (pathHash ^ character) * 1099511628211UL;
                }
            }
            return pathHash.ToString("x16", CultureInfo.InvariantCulture);
        }

        internal static string BuildCatalogFileName(string template, int variant, IntVec2 size, string resource, bool external)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}{1}-{2:x8}-{3}x{4}-{5}.png",
                external ? "sprite-" : "model-", template, variant, size.X, size.Y, HashText(resource));
        }

        private static string CatalogFileName(Item item, int hash, IntVec2 size, bool external)
        {
            var resource = item.Prefab;
            return BuildCatalogFileName(item.TemplateId.ToString(), hash, size,
                resource == null ? null : resource.path + "\n" + resource.rcid, external);
        }

        private static string CatalogFileWithVariant(string name, string variant)
        {
            return name.Substring(0, name.Length - 4) + "-" + variant + ".png";
        }

        private static string CatalogModelFileName(Item item, int hash, IntVec2 size)
        {
            return CatalogFileWithVariant(CatalogFileName(item, hash, size, false), GetModelVariant(item));
        }

        private static string GetModelVariant(Item item)
        {
            var revision = new StringBuilder();
            AppendModelParts(revision, item);
            return HashText(revision.ToString());
        }

        private static void AppendModelParts(StringBuilder revision, Item item)
        {
            var prefab = item.Prefab;
            revision.Append('[').Append(item.TemplateId).Append('/').Append(IconsHash.HashForItem(item)).Append('/')
                .Append(prefab == null ? null : prefab.path).Append('/').Append(prefab == null ? null : prefab.rcid).Append('\n');
            var collection = item as ContainerCollection;
            if (collection != null && !item.HideEntrails)
            {
                foreach (var container in collection.Containers)
                {
                    revision.Append(container.ID).Append('\n');
                    foreach (var child in container.Items) { AppendModelParts(revision, child); }
                }
            }
            revision.Append(']');
        }

        private static string CatalogImagePath(IconCache cache, string fileName)
        {
            return Path.Combine(CatalogImageRoot, cache.Folder, fileName);
        }

        private static bool TryGetCatalogImage(Item item, int hash, IntVec2 size, out string path)
        {
            path = null;
            if (!CanUsePreparedCache(scale) || item == null)
            {
                return false;
            }
            try
            {
                string name = CatalogFileName(item, hash, size, false);
                StoredThumbnail image;
                int? bytes = null;
                if (activeCache.Format != 0)
                {
                    if (!HasCompatibleIndex() || !activeIndex.ModelKeys.Contains(name))
                    {
                        return false;
                    }
                    name = CatalogFileWithVariant(name, GetModelVariant(item));
                    if (!activeIndex.Images.TryGetValue(name, out image)) { return false; }
                    bytes = image.Bytes;
                }
                string candidate = CatalogImagePath(activeCache, name);
                if (File.Exists(candidate) && (!bytes.HasValue || new FileInfo(candidate).Length == bytes.Value))
                {
                    path = candidate;
                    return true;
                }
            }
            catch (Exception error)
            {
                PluginLog.LogDebug("Could not look up a catalog thumbnail: " + error.Message);
            }
            return false;
        }

        private static bool HasCompatibleIndex()
        {
            return activeIndex != null && activeIndex.RendererRevision == GetRendererRevision();
        }

        private static bool CanUsePreparedCache(int tenths)
        {
            return tenths > StockScale && activeCache != null && activeCache.Folder != null && activeCache.Scale == tenths;
        }

        private static bool TryGetCatalogScale(string path, out int tenths)
        {
            tenths = 0;
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }
            var directory = Path.GetDirectoryName(path);
            return directory != null && string.Equals(Path.GetDirectoryName(directory), CatalogImageRoot,
                StringComparison.OrdinalIgnoreCase) && TryParseCacheFolder(Path.GetFileName(directory), out tenths);
        }

        private static void TrackCatalogRead(string path, Task read)
        {
            int ignored;
            if (read != null && !read.IsCompleted && TryGetCatalogScale(path, out ignored))
            {
                CatalogReads.RemoveAll(task => task.IsCompleted);
                CatalogReads.Add(read);
            }
        }

        internal static void WriteCatalogFile(string path, byte[] bytes)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            try
            {
                File.WriteAllBytes(temporary, bytes);
                if (File.Exists(path))
                {
                    File.Replace(temporary, path, null);
                }
                else
                {
                    File.Move(temporary, path);
                }
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
        }

        private static string HexDigest(byte[] hash)
        {
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }

        private static int ReadPngInteger(byte[] bytes, int offset)
        {
            return bytes[offset] << 24 | bytes[offset + 1] << 16 | bytes[offset + 2] << 8 | bytes[offset + 3];
        }

        private static bool MatchesPngHeader(byte[] bytes, int width, int height)
        {
            return bytes != null && bytes.Length >= 24 &&
                ReadPngInteger(bytes, 0) == unchecked((int)0x89504E47) && ReadPngInteger(bytes, 4) == 0x0D0A1A0A &&
                ReadPngInteger(bytes, 8) == 13 && ReadPngInteger(bytes, 12) == 0x49484452 &&
                ReadPngInteger(bytes, 16) == width && ReadPngInteger(bytes, 20) == height;
        }

        private static bool MatchesPngEnd(byte[] bytes, int offset)
        {
            return ReadPngInteger(bytes, offset) == 0 && ReadPngInteger(bytes, offset + 4) == 0x49454E44 &&
                ReadPngInteger(bytes, offset + 8) == unchecked((int)0xAE426082);
        }

        private static StoredThumbnail StorePng(string path, byte[] bytes, IntVec2 size)
        {
            if (!MatchesPngHeader(bytes, size.X, size.Y) || bytes.Length < 45 || bytes.Length > MaximumPngBytes ||
                !MatchesPngEnd(bytes, bytes.Length - 12))
            {
                throw new IOException("The thumbnail encoder did not return a valid PNG.");
            }
            using (var sha = SHA256.Create())
            {
                var image = new StoredThumbnail { Width = size.X, Height = size.Y, Bytes = bytes.Length,
                    Digest = HexDigest(sha.ComputeHash(bytes)) };
                WriteCatalogFile(path, bytes);
                return image;
            }
        }

        private static byte[] ReadStoredPng(string path, StoredThumbnail image)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                {
                    if (stream.Length != image.Bytes) { return null; }
                    var bytes = new byte[image.Bytes];
                    using (var reader = new BinaryReader(stream))
                    {
                        int count = reader.Read(bytes, 0, bytes.Length);
                        if (count != bytes.Length || !MatchesPngHeader(bytes, image.Width, image.Height) ||
                            !MatchesPngEnd(bytes, bytes.Length - 12)) { return null; }
                    }
                    using (var sha = SHA256.Create())
                    {
                        return HexDigest(sha.ComputeHash(bytes)) == image.Digest ? bytes : null;
                    }
                }
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private static void VerifyStagingCache(IconCache cache, IconCacheIndex index, CancellationToken cancellation)
        {
            var header = new byte[24];
            var tail = new byte[12];
            using (var sha = SHA256.Create())
            {
                foreach (var pair in index.Images)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!IsValidCacheImageName(pair.Key) || !IsValidStoredThumbnail(pair.Value))
                    {
                        throw new IOException("Invalid thumbnail index entry: " + pair.Key);
                    }
                    var image = pair.Value;
                    using (var stream = File.OpenRead(CatalogImagePath(cache, pair.Key)))
                    {
                        if (stream.Length != image.Bytes || stream.Read(header, 0, header.Length) != header.Length ||
                            !MatchesPngHeader(header, image.Width, image.Height))
                        {
                            throw new IOException("Incomplete staged PNG: " + pair.Key);
                        }
                        stream.Seek(-tail.Length, SeekOrigin.End);
                        if (stream.Read(tail, 0, tail.Length) != tail.Length || !MatchesPngEnd(tail, 0))
                        {
                            throw new IOException("Incomplete staged PNG: " + pair.Key);
                        }
                        stream.Position = 0;
                        if (HexDigest(sha.ComputeHash(stream)) != image.Digest)
                        {
                            throw new IOException("Staged PNG failed its integrity check: " + pair.Key);
                        }
                    }
                }
            }
            cancellation.ThrowIfCancellationRequested();
            WriteJson(CatalogImagePath(cache, "index.json"), index);
        }

        private static FileStream OpenCatalogLock()
        {
            Directory.CreateDirectory(CatalogConfigRoot);
            return new FileStream(Path.Combine(CatalogConfigRoot, "workflow.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        private static void ApplyDisplayResolution(int requested)
        {
            if (!catalogAvailable || CatalogBusy || !HasCheckedCatalog || requested < StockScale || requested > MaximumScale)
            {
                return;
            }
            try
            {
                if (requested != scale)
                {
                    using (OpenCatalogLock())
                    {
                        var onDisk = ReadCachePointer();
                        var saved = onDisk ?? new IconCache
                            { Folder = activeCache.Folder, Format = activeCache.Format, Scale = activeCache.Scale };
                        var index = saved.Folder == activeCache.Folder && saved.Format == activeCache.Format
                            ? activeIndex : ReadCacheIndex(saved);
                        saved.DisplayScale = requested;
                        WriteJson(ActiveCachePath, saved);
                        activeCache = saved;
                        activeIndex = index;
                        scale = requested;
                    }
                }
                ScheduleRefresh();
                applyStatus = requested == StockScale ? "Original resolution is in use." :
                    "Applied x" + ScaleLabel(requested) + ". Icons refresh as you see them.";
            }
            catch (Exception error)
            {
                applyStatus = "Could not save the display resolution: " + error.Message;
                PluginLog.LogWarning(applyStatus);
            }
        }

        private static void PublishPreparedCache(IconCache replacement, IconCacheIndex index)
        {
            var onDisk = ReadCachePointer();
            replacement.DisplayScale = onDisk == null ? scale : onDisk.DisplayScale ?? scale;
            WriteJson(ActiveCachePath, replacement);
            activeCache = replacement;
            activeIndex = index;
        }

        private static string FormatReport(OperationReport report)
        {
            string heading = report.Operation + (report.Resolution.HasValue ? " x" +
                report.Resolution.Value.ToString("0.0", CultureInfo.InvariantCulture) : "");
            string outcome = report.StopReason ?? (report.Failed > 0 ? "finished with errors" :
                report.Skipped > 0 ? "finished with skips" : "complete");
            string counts = report.Processed + "/" + report.Total +
                ", " + report.Succeeded + " OK, " + report.Skipped + " skipped, " + report.Failed + " failed";
            if (report.Pending > 0)
            {
                counts += ", " + report.Pending + " remaining";
            }
            if (report.Staged.HasValue)
            {
                counts += " | " + report.Staged.Value + " prepared, " + (report.Reused ?? 0) + " reused, " +
                    (report.Saved ?? report.AppliedEntries ?? 0) + " saved";
            }
            if (report.Operation.StartsWith("Update", StringComparison.Ordinal) &&
                report.Added + report.Changed + report.Removed > 0)
            {
                counts += " | " + report.Added + " added, " + report.Changed + " changed, " + report.Removed + " removed";
            }
            return heading + " " + outcome + " | " + counts +
                (report.CleanupWarning == null ? "" : " | cache cleanup incomplete");
        }

        private static Task FinalizeReport(CatalogJob job, OperationReport report)
        {
            string liveFolder = activeCache.Folder;
            var reads = CatalogReads.Where(read => !read.IsCompleted).ToArray();
            string oldGameCache = originalGameCache;
            return Task.Run(() =>
            {
                try
                {
                    if (report.CachePublished == true)
                    {
                        if (WaitForCatalogReads(reads))
                        {
                            RemoveOldCaches(liveFolder, oldGameCache);
                        }
                        else
                        {
                            report.CleanupWarning = "The game was still reading an older image. Old files will be eligible for cleanup on the next Update.";
                        }
                    }
                    else if (job.Staging != null)
                    {
                        DeleteIconCacheFolder(CatalogImageRoot, job.Staging.Folder);
                    }
                }
                catch (Exception error)
                {
                    report.CleanupWarning = error.Message;
                }
                WriteJson(ReportPath(job.Update), report);
            });
        }

        private static bool WaitForCatalogReads(Task[] reads)
        {
            try
            {
                return reads.Length == 0 || Task.WaitAll(reads, 2500);
            }
            catch (AggregateException error)
            {
                PluginLog.LogDebug("A previous thumbnail cache read failed: " + error.GetBaseException().Message);
                return reads.All(read => read.IsCompleted);
            }
        }

        private static void RemoveOldCaches(string keep, string gameCache)
        {
            if (Directory.Exists(CatalogImageRoot) && !IsLink(CatalogImageRoot))
            {
                foreach (string directory in Directory.GetDirectories(CatalogImageRoot))
                {
                    string name = Path.GetFileName(directory);
                    int ignored;
                    if (name != keep && TryParseCacheFolder(name, out ignored))
                    {
                        DeleteIconCacheFolder(CatalogImageRoot, name);
                    }
                }
            }
            if (!string.IsNullOrEmpty(gameCache) && Directory.Exists(gameCache) && !IsLink(gameCache))
            {
                foreach (string directory in Directory.GetDirectories(gameCache))
                {
                    string name = Path.GetFileName(directory);
                    if (IsOldPluginCache(name))
                    {
                        DeleteIconCacheFolder(gameCache, name);
                    }
                }
            }
        }

        private static bool IsOldPluginCache(string name)
        {
            if (!name.StartsWith(CacheNamespacePrefix, StringComparison.Ordinal))
            {
                return false;
            }
            string tail = name.Substring(CacheNamespacePrefix.Length);
            int suffix = tail.IndexOf('-');
            string number = suffix < 0 ? tail : tail.Substring(0, suffix);
            if (!ScaleOptions.Skip(1).Any(option =>
                string.Equals(option.TrimEnd('0').TrimEnd('.'), number, StringComparison.Ordinal)))
            {
                return false;
            }
            if (suffix < 0) { return true; }
            string generation = tail.Substring(suffix);
            int ignored;
            return generation == "-v4" || (generation.StartsWith("-v3-", StringComparison.Ordinal) &&
                int.TryParse(generation.Substring(4), NumberStyles.None, CultureInfo.InvariantCulture, out ignored));
        }

        private static bool IsLink(string path)
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }

        private static void DeleteIconCacheFolder(string root, string name)
        {
            int ignored;
            if (name == null || (!TryParseCacheFolder(name, out ignored) && !IsOldPluginCache(name)))
            {
                return;
            }
            string parent = Path.GetFullPath(root);
            string directory = Path.GetFullPath(Path.Combine(parent, name));
            if (!string.Equals(Path.GetDirectoryName(directory), parent, StringComparison.OrdinalIgnoreCase) ||
                !Directory.Exists(directory))
            {
                return;
            }
            if (IsLink(parent) || IsLink(directory) || Directory.GetDirectories(directory).Length != 0)
            {
                throw new IOException("Kept an unexpected cache directory: " + name);
            }
            var files = Directory.GetFiles(directory);
            if (files.Any(file => IsLink(file) || !IsOwnedCacheFile(file)))
            {
                throw new IOException("Kept a cache directory with unmanaged files: " + name);
            }
            foreach (string file in files)
            {
                File.Delete(file);
            }
            Directory.Delete(directory);
        }

        private static bool IsOwnedCacheFile(string path)
        {
            string name = Path.GetFileName(path);
            return name == "index.json" || name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                (name.EndsWith(".tmp", StringComparison.Ordinal) &&
                    (name.IndexOf(".png.", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        name.StartsWith("index.json.", StringComparison.Ordinal)));
        }
    }
}
