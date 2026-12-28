using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Configuration;
using Comfort.Common;
using Diz.DependencyManager;
using Diz.Resources;
using EFT;
using EFT.InventoryLogic;
using EFT.UI.DragAndDrop;
using UnityEngine;

namespace Codex.Spt.SharperIcons
{
    public sealed partial class Plugin
    {
        private const float CatalogIconTimeout = 20f;
        private const int MaximumUnfinishedRenders = 2;
        private const int MaximumQueuedWrites = 3;
        private static readonly List<CatalogProbe> UnfinishedRenders = new List<CatalogProbe>();
        private static GUIContent[] ScaleButtons;

        private static CatalogProbe activeCatalogProbe;
        private static CatalogJob catalogJob;
        private static CatalogOperation? queuedOperation;
        private static int queuedScale;
        private static string lockedSelection;
        private static bool catalogNeedsCheck;
        private static bool catalogAvailable;
        private static string checkStatus = "Ready. Check after the main menu loads.";
        private static string updateStatus = "Optional. Save thumbnails ahead of time.";
        private static string applyStatus;
        private static string catalogError;
        private static GUISkin catalogSkin;
        private static GUIStyle catalogHeading;
        private static GUIStyle catalogText;

        private enum CatalogOperation { Check, Update, UpdateChanges }

        private sealed class CatalogJob
        {
            internal CatalogOperation Operation;
            internal bool Update { get { return Operation != CatalogOperation.Check; } }
            internal bool ChangesOnly { get { return Operation == CatalogOperation.UpdateChanges; } }
            internal int Scale;
            internal ItemFactory Factory;
            internal ItemIconCreator Creator;
            internal List<CatalogEntry> Entries;
            internal Dictionary<string, Item> Presets;
            internal Dictionary<string, CatalogEntry> AwaitingValidation;
            internal readonly Dictionary<string, BundleRevision> Bundles = new Dictionary<string, BundleRevision>(StringComparer.Ordinal);
            internal readonly Dictionary<IntPtr, string> BundleStamps = new Dictionary<IntPtr, string>();
            internal int Validated;
            internal int Added;
            internal int Changed;
            internal int Removed;
            internal List<CatalogEntry> RemovedEntries;
            internal readonly List<ThumbnailWrite> Writes = new List<ThumbnailWrite>();
            internal readonly Queue<CatalogEntry> NeedsRender = new Queue<CatalogEntry>();
            internal readonly HashSet<string> BadPreviousImages = new HashSet<string>(StringComparer.Ordinal);
            internal readonly HashSet<string> CopiedImages = new HashSet<string>(StringComparer.Ordinal);
            internal IconCache Staging;
            internal IconCache PreviousCache;
            internal IconCacheIndex Index = new IconCacheIndex();
            internal IconCacheIndex PreviousIndex;
            internal Task VerifyingCache;
            internal CancellationTokenSource VerificationCancellation;
            internal int Next;
            internal int Succeeded;
            internal int Skipped;
            internal int Failed;
            internal int Reused;
            internal CatalogProbe Probe;
            internal CatalogEntry RenderingEntry;
            internal Task Finalizing;
            internal OperationReport Result;
            internal CatalogSnapshot PublishedSnapshot;
            internal string StopReason;
            internal string Error;
            internal float? BusySince;
            internal FileStream WorkflowLock;
        }

        private sealed class CatalogProbe
        {
            internal Item Item;
            internal int Scale;
            internal readonly float StartedAt = Time.realtimeSinceStartup;
            internal ItemIcon Icon;
            internal Task RenderTask;
            internal string NativeFile;
            internal string MissingResource;
            internal string AlternateBundle;
            internal Sprite RenderedSprite;
            internal bool CameraSized;
            internal readonly List<Sprite> OwnedSprites = new List<Sprite>();
        }

        private sealed class BundleRevision
        {
            internal string Key;
            internal string Stamp;
        }

        private sealed class ThumbnailWrite
        {
            internal string FileName;
            internal bool Copy;
            internal Task<StoredThumbnail> Task;
            internal readonly List<CatalogEntry> Entries = new List<CatalogEntry>();
        }

        // Configuration Manager discovers this tag by its field names.
        private sealed class ConfigurationManagerAttributes
        {
            public Action<ConfigEntryBase> CustomDrawer;
            public bool HideDefaultButton = true;
        }

        private static bool CatalogBusy { get { return catalogJob != null || queuedOperation.HasValue; } }

        private static void DrawCatalogControls(ConfigEntry<string> selected)
        {
            if (catalogSkin != GUI.skin || catalogHeading == null)
            {
                catalogSkin = GUI.skin;
                catalogText = new GUIStyle(GUI.skin.label) { wordWrap = true };
                catalogHeading = new GUIStyle(catalogText) { fontStyle = FontStyle.Bold };
            }
            bool enabled = GUI.enabled;
            bool busy = CatalogBusy;
            GUILayout.BeginVertical();
            try
            {
                GUILayout.BeginVertical(GUI.skin.box);
                GUILayout.Label("Check catalog", catalogHeading);
                GUI.enabled = enabled && catalogAvailable && !busy;
                if (GUILayout.Button("Check", GUILayout.ExpandWidth(false))) { QueueCatalogOperation(CatalogOperation.Check, selected); }
                GUI.enabled = enabled;
                GUILayout.Label(checkStatus, catalogText);
                GUILayout.EndVertical();

                GUILayout.Space(8);
                GUILayout.BeginVertical(GUI.skin.box);
                GUILayout.Label("Apply resolution", catalogHeading);
                GUI.enabled = enabled && catalogAvailable && !CatalogBusy;
                int current = ReadConfiguredScale(selected) - StockScale;
                ScaleButtons ??= ScaleOptions.Select(option => new GUIContent(option)).ToArray();
                int choice = GUILayout.SelectionGrid(current, ScaleButtons, 6);
                if (GUI.enabled && choice >= 0 && choice < ScaleOptions.Length && choice != current)
                {
                    selected.Value = ScaleOptions[choice];
                }
                int requested = ReadConfiguredScale(selected);
                bool ready = catalogAvailable && !CatalogBusy && HasCheckedCatalog;
                GUI.enabled = enabled;
                GUILayout.Label("Selected x" + ScaleLabel(requested) + "  ·  In use x" + ScaleLabel(scale), catalogHeading);
                GUI.enabled = enabled && ready;
                if (copyHook && framingHook)
                {
                    if (GUILayout.Button(ExtraSamples ? "Sampling: Extra" : "Sampling: Classic (3.0)", GUILayout.ExpandWidth(false))) { SwitchSampling(); }
                }
                else GUILayout.Label("Extra sampling unavailable. See BepInEx log.", catalogText);
                if (GUILayout.Button("Apply now", GUILayout.ExpandWidth(false))) { ApplyDisplayResolution(requested); }
                GUI.enabled = enabled;
                GUILayout.Label(!HasCheckedCatalog ? "Run Check to enable Apply now." :
                    applyStatus ?? "Open icons refresh first. Other icons refresh as you see them.", catalogText);
                GUILayout.EndVertical();

                GUILayout.Space(8);
                GUILayout.BeginVertical(GUI.skin.box);
                GUILayout.Label("Prepare thumbnails", catalogHeading);
                GUILayout.Label(activeCache == null || activeCache.Folder == null ? "Saved cache: none" :
                    !HasCompatibleIndex() ? "Previous cache inactive. Use Update to replace it, or render on demand." :
                    "Saved cache x" + ScaleLabel(activeCache.Scale), catalogText);
                GUILayout.BeginHorizontal();
                GUI.enabled = enabled && ready && requested > StockScale;
                if (GUILayout.Button("Update", GUILayout.ExpandWidth(false))) { QueueCatalogOperation(CatalogOperation.Update, selected); }
                GUI.enabled = enabled && ready && !CatalogBusy && CanUpdateChanges(requested);
                if (GUILayout.Button("Update changes", GUILayout.ExpandWidth(false)))
                {
                    QueueCatalogOperation(CatalogOperation.UpdateChanges, selected);
                }
                GUI.enabled = enabled;
                GUILayout.EndHorizontal();
                GUILayout.Label(updateStatus, catalogText);
                GUILayout.EndVertical();

                GUILayout.Space(8);
                GUI.enabled = enabled && CatalogBusy && (catalogJob == null || (catalogJob.Finalizing == null && catalogJob.StopReason == null));
                if (GUILayout.Button("Cancel", GUILayout.ExpandWidth(false))) { CancelCatalogOperation(); }
                GUI.enabled = enabled;
                if (!string.IsNullOrEmpty(catalogError)) { GUILayout.Label(catalogError, catalogText); }
                GUILayout.Label("Reports in BepInEx/config/SharperItemIcons", catalogText);
            }
            finally
            {
                GUI.enabled = enabled;
                GUILayout.EndVertical();
            }
        }

        private static bool HasCheckedCatalog { get { return checkedCatalog != null && !catalogNeedsCheck; } }

        private static bool CanUpdateChanges(int selected)
        {
            return selected > StockScale && activeCache != null && selected == activeCache.Scale && HasCompatibleIndex();
        }

        private static void QueueCatalogOperation(CatalogOperation operation, ConfigEntry<string> selection)
        {
            if (!catalogAvailable || CatalogBusy || (operation != CatalogOperation.Check && !HasCheckedCatalog))
            {
                return;
            }
            int selected = ReadConfiguredScale(selection);
            if (operation != CatalogOperation.Check && selected == StockScale) { return; }
            if (operation == CatalogOperation.UpdateChanges && !CanUpdateChanges(selected)) { return; }
            lockedSelection = selection.Value;
            queuedScale = selected;
            queuedOperation = operation;
        }

        private static void CancelCatalogOperation()
        {
            if (catalogJob != null)
            {
                if (catalogJob.Finalizing == null && catalogJob.StopReason == null) { catalogJob.StopReason = "cancelled"; }
            }
            else if (queuedOperation.HasValue)
            {
                var operation = queuedOperation.Value;
                queuedOperation = null;
                SetStatus(operation != CatalogOperation.Check, OperationLabel(operation) + " cancelled before starting.");
            }
        }

        private static bool CatalogRendererBusy
        {
            get { return catalogJob != null && catalogJob.Probe != null; }
        }

        private static bool IsInRaid()
        {
#pragma warning disable 618
            return InGameStatus.InRaid;
#pragma warning restore 618
        }

        private static void PumpCatalog()
        {
            for (int index = UnfinishedRenders.Count - 1; index >= 0; index--)
            {
                var probe = UnfinishedRenders[index];
                if (probe.RenderTask.IsCompleted)
                {
                    ObserveAndRelease(probe);
                    UnfinishedRenders.RemoveAt(index);
                }
            }

            if (catalogJob == null && queuedOperation.HasValue)
            {
                var operation = queuedOperation.Value;
                StartCatalogJob(operation, queuedScale);
                queuedOperation = null;
                return;
            }
            var job = catalogJob;
            if (job == null) { return; }
            if (job.Finalizing != null)
            {
                if (job.Finalizing.IsCompleted)
                {
                    if (job.Finalizing.IsFaulted)
                    {
                        catalogError = "Report or catalog save failed: " + job.Finalizing.Exception.GetBaseException().Message;
                        if (job.Result.CachePublished != true && job.Result.StopReason == null)
                        {
                            job.Result.StopReason = "could not save the results";
                        }
                    }
                    else if (job.PublishedSnapshot != null)
                    {
                        bool required = !HasCheckedCatalog;
                        checkedCatalog = job.PublishedSnapshot;
                        catalogNeedsCheck = false;
                        if (required) { updateStatus = "Optional. Update saves thumbnails ahead of time."; }
                    }
                    else if (job.Result.CleanupWarning != null)
                    {
                        catalogError = job.Result.CleanupWarning;
                    }
                    SetStatus(job.Update, FormatReport(job.Result));
                    PluginLog.LogInfo(FormatReport(job.Result));
                    if (job.WorkflowLock != null) { job.WorkflowLock.Dispose(); }
                    catalogJob = null;
                }
                return;
            }

            if (job.StopReason == null && (IsInRaid() || !Singleton<ItemFactory>.Instantiated || Singleton<ItemFactory>.Instance.Pointer != job.Factory.Pointer ||
                !Singleton<ItemIconCreator>.Instantiated || Singleton<ItemIconCreator>.Instance.Pointer != job.Creator.Pointer))
            {
                job.StopReason = job.StopReason ?? "stopped after leaving the main menu";
            }

            if (!job.Update) { PumpCatalogCheck(job); }
            else if (job.AwaitingValidation != null) { PumpCatalogValidation(job); }
            else { PumpCatalogUpdate(job); }
        }

        private static void StartCatalogJob(CatalogOperation operation, int requestedScale)
        {
            bool update = operation != CatalogOperation.Check;
            catalogError = null;
            if (IsInRaid() || !Singleton<ItemFactory>.Instantiated || !Singleton<ItemIconCreator>.Instantiated ||
                Singleton<ItemFactory>.Instance.ItemTemplates.Count == 0 || !HasBundleManifest(Singleton<ItemIconCreator>.Instance))
            {
                SetStatus(update, "Open the main menu after the item data loads.");
                return;
            }
            if (update && !HasCheckedCatalog)
            {
                updateStatus = "Check the item catalog first.";
                return;
            }
            if (update && requestedScale == StockScale) { return; }
            FileStream openedLock = null;
            try
            {
                openedLock = OpenCatalogLock();
                var factory = Singleton<ItemFactory>.Instance;
                var entries = factory.ItemTemplates.Where(pair => pair.Value == null || pair.Value._type != NodeType.Node)
                    .Select(pair =>
                {
                        string id = IdText(pair.Key);
                        return new CatalogEntry { Kind = "item", Id = id, TemplateId = id,
                            Name = pair.Value == null ? id : (pair.Value._name ?? id) };
                    }).OrderBy(e => e.Id, StringComparer.Ordinal).ToList();
                var presets = GetCatalogPresets(factory, entries);
                catalogJob = new CatalogJob
                {
                    Operation = operation, Scale = requestedScale, Factory = factory, Creator = Singleton<ItemIconCreator>.Instance,
                    Entries = entries, Presets = presets, WorkflowLock = openedLock,
                    AwaitingValidation = update ? checkedCatalog.Entries.ToDictionary(entry => entry.Key, StringComparer.Ordinal) : null,
                    PreviousCache = operation == CatalogOperation.UpdateChanges ? activeCache : null,
                    PreviousIndex = operation == CatalogOperation.UpdateChanges ? activeIndex : null
                };
                PluginLog.LogInfo(OperationLabel(operation) + " started with " + entries.Count + " entries including " + presets.Count + " presets/builds.");
                SetStatus(update, OperationLabel(operation) + " starting | " + entries.Count + " entries");
            }
            catch (Exception error)
            {
                if (openedLock != null) { openedLock.Dispose(); }
                SetStatus(update, "Could not open the item catalog.");
                catalogError = error.GetBaseException().Message;
                PluginLog.LogWarning("Could not open the item catalog: " + error);
            }
        }

        private static string OperationLabel(CatalogOperation operation)
        {
            return operation == CatalogOperation.Check ? "Check" :
                operation == CatalogOperation.UpdateChanges ? "Update changes" : "Update";
        }

        private static Dictionary<string, Item> GetCatalogPresets(ItemFactory factory, List<CatalogEntry> entries)
        {
            var result = new Dictionary<string, Item>(StringComparer.Ordinal);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (factory.SavedPresets != null)
            {
                foreach (var preset in factory.SavedPresets)
                {
                    if (preset != null && preset.Item != null && !string.IsNullOrEmpty(preset.Id) && ids.Add(preset.Id))
                    {
                        AddPreset(result, entries, "preset", preset.Id, preset.Name, preset.Item);
                    }
                }
            }
            if (factory.WeaponBuildsStorage?.WeaponBuilds != null)
            {
                foreach (var pair in factory.WeaponBuildsStorage.WeaponBuilds)
                {
                    string id = IdText(pair.Key);
                    if (pair.Value != null && pair.Value.Item != null && ids.Add(id))
                    {
                        AddPreset(result, entries, "build", id, pair.Value.HandbookName, pair.Value.Item);
                    }
                }
            }
            return result;
        }

        private static void AddPreset(Dictionary<string, Item> presets, List<CatalogEntry> entries,
            string kind, string id, string name, Item item)
        {
            presets.Add(kind + "/" + id, item);
            if (entries != null)
            {
                entries.Add(new CatalogEntry { Kind = kind, Id = id, Name = name, TemplateId = IdText(item.TemplateId) });
            }
        }

        private static void PumpCatalogCheck(CatalogJob job)
        {
            if (job.StopReason != null || job.Next == job.Entries.Count)
            {
                FinishCatalogJob(job);
                return;
            }

            var budget = Stopwatch.StartNew();
            int remainingThisFrame = 256;
            do
            {
                var entry = job.Entries[job.Next++];
                DescribeCatalogEntry(job, entry);
                Record(job, entry, entry.Status, entry.Details);
                if (job.Next == 1 || job.Next % 1000 == 0)
                    PluginLog.LogInfo("Check processed " + job.Next + "/" + job.Entries.Count + ", failures " + job.Failed);
            }
            while (job.Next < job.Entries.Count && --remainingThisFrame > 0 && budget.ElapsedMilliseconds < 4);
            ShowProgress(job);
        }

        private static void PumpCatalogValidation(CatalogJob job)
        {
            if (job.StopReason != null)
            {
                FinishCatalogJob(job);
                return;
            }

            var budget = Stopwatch.StartNew();
            int remainingThisFrame = 256;
            while (job.Validated < job.Entries.Count && remainingThisFrame-- > 0 && budget.ElapsedMilliseconds < 4)
            {
                var entry = job.Entries[job.Validated++];
                DescribeCatalogEntry(job, entry);
                CatalogEntry previous;
                if (!job.AwaitingValidation.TryGetValue(entry.Key, out previous))
                {
                    job.Added++;
                    entry.CatalogChange = "added";
                }
                else
                {
                    job.AwaitingValidation.Remove(entry.Key);
                    if (entry.Revision != previous.Revision)
                    {
                        job.Changed++;
                        entry.CatalogChange = "changed";
                    }
                }
                entry.CheckStatus = entry.Status;
                entry.Status = "pending";
            }
            updateStatus = OperationLabel(job.Operation) + " validating the catalog | " + job.Validated + "/" + job.Entries.Count;
            if (job.Validated != job.Entries.Count) { return; }

            job.Removed = job.AwaitingValidation.Count;
            if (job.Added + job.Changed + job.Removed > 0)
            {
                catalogNeedsCheck = true;
                job.StopReason = "requires a new Check";
                job.RemovedEntries = job.AwaitingValidation.Values.OrderBy(entry => entry.Key).ToList();
                FinishCatalogJob(job);
                return;
            }
            job.AwaitingValidation = null;
            job.BundleStamps.Clear();
            job.Bundles.Clear();
            if (job.Scale > StockScale)
            {
                job.Staging = CreateStagingCache(job.Scale);
                job.Index.Scale = job.Scale;
                job.Index.RendererRevision = GetRendererRevision();
            }
        }

        private static void DescribeCatalogEntry(CatalogJob job, CatalogEntry entry)
        {
            try
            {
                var revision = new StringBuilder();
                if (entry.Kind == "item")
                {
                    ItemTemplate template;
                    if (!job.Factory.ItemTemplates.TryGetValue(entry.TemplateId, out template) || template == null)
                    {
                        throw new InvalidOperationException("Missing item template.");
                    }
                    AppendTemplateRevision(job, revision, template);
                    entry.ServiceTemplate = string.IsNullOrEmpty(template.Prefab == null ? null : template.Prefab.path) &&
                        KnownServiceTemplates.Contains(entry.TemplateId);
                    CheckPrefab(job, entry, template.Prefab, DescribeDefaultPlates(job, revision, template));
                }
                else
                {
                    Item variant;
                    if (!job.Presets.TryGetValue(entry.Key, out variant))
                    {
                        throw new InvalidOperationException("This preset or build is no longer loaded.");
                    }
                    var parts = variant.GetAllItems().ToArray();
                    var positions = new Dictionary<IntPtr, int>();
                    revision.Append(IconsHash.GetItemHash(variant)).Append('\n');
                    foreach (var part in parts)
                    {
                        positions[part.Pointer] = positions.Count;
                        var address = part.Pointer == variant.Pointer ? null : part.CurrentAddress;
                        var parent = address == null ? null : address.Container;
                        int position;
                        revision.Append(parent != null && parent.ParentItem != null &&
                            positions.TryGetValue(parent.ParentItem.Pointer, out position) ? position : -1)
                            .Append('/').Append(parent == null ? null : parent.ID).Append('\n');
                        AppendTemplateRevision(job, revision, part.Template);
                        AppendResourceRevision(job, revision, part.Prefab);
                    }
                    CheckPrefab(job, entry, variant.Prefab, parts.Select(part => part.Prefab));
                }
                revision.Append(entry.Status).Append(entry.Details);
                entry.Revision = HashText(revision.ToString());
            }
            catch (Exception error)
            {
                entry.Status = "failed";
                entry.Details = error.GetBaseException().Message;
                entry.Revision = HashText(entry.Status + "\n" + entry.Details);
            }
        }

        // IL2CPP nullable wrappers must never flow into StringBuilder.Append(object).
        // Use the typed conversion for a concrete MongoID, including preset and build keys.
        private static string IdText(MongoID id)
        {
            if (id is null) return string.Empty;
            string text = id;
            return text ?? string.Empty;
        }

        private static void AppendTemplateRevision(CatalogJob job, StringBuilder revision, ItemTemplate template)
        {
            var parent = template.Parent;
            string parentId = parent is null ? string.Empty : IdText(parent._id);
            revision.Append(IdText(template._id)).Append('/').Append(parentId).Append('/')
                .Append(template.GetType().FullName).Append('/').Append(template.Width).Append('x').Append(template.Height).Append('/')
                .Append(template.ExtraSizeLeft).Append(',').Append(template.ExtraSizeRight).Append(',')
                .Append(template.ExtraSizeUp).Append(',').Append(template.ExtraSizeDown).Append(',')
                .Append(template.ExtraSizeForceAdd).Append('/').Append(template.HideEntrails).Append('/')
                .Append(template.MergesWithChildren).Append('/').Append(template.AnimationVariantsNumber).Append('\n');
            AppendResourceRevision(job, revision, template.Prefab);
            AppendResourceRevision(job, revision, template.UsePrefab);
        }

        private static IReadOnlyList<ResourceKey> DescribeDefaultPlates(CatalogJob job, StringBuilder revision, ItemTemplate template)
        {
            var compound = template as CompoundItemTemplate;
            if (compound == null || compound.Slots == null || compound.Slots.Length == 0)
            {
                return Array.Empty<ResourceKey>();
            }
            List<ResourceKey> plates = null;
            foreach (var slot in compound.Slots)
            {
                var filters = slot == null ? null : slot.Filters;
                if (filters == null || !filters.Any(filter => filter != null && filter.locked)) { continue; }
                MongoID plateId = null;
                foreach (var filter in filters)
                {
                    if (filter is null) continue;
                    var optional = filter.Plate;
                    if (optional is null || !optional.hasValue) continue;
                    plateId = optional.value;
                    break;
                }
                if (plateId is null) continue;
                if (!job.Factory.ItemTemplates.TryGetValue(plateId, out var plate) || plate is null)
                {
                    throw new InvalidOperationException("Missing default armor plate template: " + IdText(plateId));
                }
                revision.Append(slot.ID).Append('\n');
                AppendTemplateRevision(job, revision, plate);
                if (plates == null) { plates = new List<ResourceKey>(); }
                plates.Add(plate.Prefab);
            }
            return (IReadOnlyList<ResourceKey>)plates ?? Array.Empty<ResourceKey>();
        }

        private static void AppendResourceRevision(CatalogJob job, StringBuilder revision, ResourceKey resource)
        {
            if (resource == null || string.IsNullOrEmpty(resource.path))
            {
                revision.Append('\n');
                return;
            }
            revision.Append(resource.path).Append('\t').Append(resource.rcid).Append('\t')
                .Append(GetBundleRevision(job, resource.path).Stamp).Append('\n');
        }

        private static BundleRevision GetBundleRevision(CatalogJob job, string path)
        {
            BundleRevision revision;
            if (!job.Bundles.TryGetValue(path, out revision))
            {
                var nodes = job.Creator._easyAssets.System.Nodes;
                string key = MatchBundleKey(path, nodes.ContainsKey);
                revision = new BundleRevision
                {
                    Key = key, Stamp = key == null ? "missing" : key + "/" + StampBundle(job, nodes[key])
                };
                job.Bundles.Add(path, revision);
            }
            return revision;
        }

        private static string StampBundle(CatalogJob job, Node<IEasyBundle> node)
        {
            if (node == null) { return ""; }
            string stamp;
            if (job.BundleStamps.TryGetValue(node.Pointer, out stamp)) { return stamp; }
            job.BundleStamps[node.Pointer] = ""; // Protect against custom graphs with circular dependencies.
            var bundle = node.Data as EasyBundle;
            var revision = new StringBuilder(bundle == null ? "" : FileRevision(bundle._path));
            if (node.Dependencies != null)
            {
                foreach (var dependency in node.Dependencies)
                {
                    revision.Append('\n').Append(StampBundle(job, dependency));
                }
            }
            stamp = HashText(revision.ToString());
            job.BundleStamps[node.Pointer] = stamp;
            return stamp;
        }

        private static void CheckPrefab(CatalogJob job, CatalogEntry entry, ResourceKey prefab, IEnumerable<ResourceKey> parts)
        {
            entry.Prefab = prefab == null ? null : prefab.path;
            if (string.IsNullOrEmpty(entry.Prefab))
            {
                entry.Status = "skipped";
                entry.Details = entry.ServiceTemplate ? "Known service template with no inventory thumbnail." :
                    "No model reference. Update will check for a separate item sprite.";
                return;
            }
            entry.ResolvedBundle = GetBundleRevision(job, entry.Prefab).Key;
            if (entry.ResolvedBundle == null)
            {
                entry.Status = "failed";
                entry.Details = "Bundle missing from the client manifest: " + entry.Prefab;
                return;
            }
            foreach (var resource in parts)
            {
                if (resource != null && !string.IsNullOrEmpty(resource.path) &&
                    GetBundleRevision(job, resource.path).Key == null)
                {
                    entry.Status = "failed";
                    entry.Details = "Item part bundle missing: " + resource.path;
                    return;
                }
            }
            entry.Status = "verified";
            entry.Details = entry.Prefab == entry.ResolvedBundle ? null : "The manifest registers the bundle as " + entry.ResolvedBundle;
        }

        private static bool HasBundleManifest(ItemIconCreator creator)
        {
            var assets = creator._easyAssets;
            var graph = assets == null ? null : assets.System;
            return graph != null && graph.Nodes != null && graph.Nodes.Count > 0;
        }

        // These map containers, stock stash/pocket templates and shrapnel IDs have no inventory thumbnails.
        // An unknown mod template, or a known ID that now has a model, still goes through normal icon lookup.
        private static readonly HashSet<string> KnownServiceTemplates = new HashSet<string>(StringComparer.Ordinal)
        {
            "557ffd194bdc2d28148b457f", "55d7217a4bdc2d86028b456d", "566966cd4bdc2d0c4c8b4578", "566abbc34bdc2d92178b4576",
            "5675838d4bdc2d95058b456e", "578f8778245977358849a9b5", "578f8782245977354405a1e3", "578f879c24597735401e6bc6",
            "578f87a3245977356274f2cb", "578f87ad245977356274f2cc", "578f87b7245977356274f2cd", "5811ce572459770cba1a34ea",
            "5811ce662459770f6f490f32", "5811ce772459770e9e5f9532", "5909d24f86f77466f56e6855", "5909d36d86f774660f0bb900",
            "5909d45286f77465a8136dc6", "5909d4c186f7746ad34e805a", "5909d50c86f774659e6aaebe", "5909d5ef86f77467974efbd8",
            "5909d76c86f77471e53d2adf", "5909d7cf86f77470ee57d75a", "5909d89086f77472591234a0", "5909e4b686f7747f5b744fa4",
            "59139c2186f77411564f8e42", "5914944186f774189e5e76c2", "5937ef2b86f77408a47244b3", "59387ac686f77401442ddd61",
            "5943d9c186f7745a13413ac9", "5963866286f7747bf429b572", "5963866b86f7747bfa1c4462", "5996f6cb86f774678763a6ca",
            "5996f6d686f77467977ba6cc", "5996f6fc86f7745e585b4de3", "5ad74cf586f774391278f6f0", "5af99e9186f7747c447120b8",
            "5c0a596086f7747bef5731c2", "5d07b91b86f7745a077a9432", "5d6d2b5486f774785c2ba8ea", "5d6d2bb386f774785b07a77a",
            "5d6fd13186f77424ad2a8c69", "5d6fd45b86f774317075ed43", "5d6fe50986f77449d97f7463", "602543c13fee350cd564d032",
            "60c7272c204bc17802313365", "61a89e5445a2672acf66c877", "61a89e812cc17d60cc5f9879", "61aa1e6984ea0800645777f9",
            "61aa1e9a32a4743c3453d2cf", "61aa1ead84ea0800645777fd", "6223349b3136504a544d1608", "622334c873090231d904a9fc",
            "622334fa3136504a544d160c", "6223351bb5d97a7b2c635ca7", "627a4e6b255f7527fb05a0f6", "633ffb5d419dbf4bea7004c6",
            "63b35f281745dd52341e5da7", "64cbd95a29b9b4283e216ff5", "64d116f41a9c6143a956127d", "64d11702dd0cd96ab82c3280",
            "6582e6bb0c3b9823fe6d1840", "6582e6c6edf14c4c6023adf2", "6582e6d7b14c3f72eb071420", "658420d8085fea07e674cdb6",
            "65e080be269cbd5c5005e529", "65e5957613227bb7690ce9f6", "65e597266017f07a3204b775", "65e5972a13227bb7690cea07",
            "6602bcf19cc643f44a04274b", "66acff0a1d8e1083b303f5af", "66da1b49099cf6adcc07a36b", "66da1b546916142b3b022777",
            "66ec2aa6daf127599c0c31f1", "673c7b00cbf4b984b5099181", "67614e3a6a90e4f10b0b140d", "67654a6759116d347b0bfb86",
            "67ade494d748873e5f0161df", "67adf4a95247ac91530fcec7", "67adf4b81c58bd68b2002fec", "67adf4db515e3dd542077a1d",
            "67adf4eb110ba15da90c6413", "67adf54d1c58bd68b2002ff0", "67adf5752fc5ee84020a9940", "67adf5f7adc1f43b0702b826",
            "6a8d758da91ec469b7006699", "6a8d772580569cbd9a0332be", "6a8d775c1bfd020505051676", "6a8d777cac12ffbbc2013fe3",
            "6a8d8368ac12ffbbc201438d", "a8edfb0bce53d103d3f6219b", "a8edfb0bce53d103d3f62b9b"
        };

        private static string ResolveIconBundle(ItemIconCreator creator, string path, out bool known)
        {
            var assets = creator._easyAssets;
            var graph = assets == null ? null : assets.System;
            var nodes = graph == null ? null : graph.Nodes;
            known = nodes != null && nodes.Count > 0;
            return !known || string.IsNullOrEmpty(path) ? null : MatchBundleKey(path, nodes.ContainsKey);
        }

        internal static string MatchBundleKey(string path, Func<string, bool> contains)
        {
            if (contains(path))
            {
                return path;
            }
            const string duplicatedPrefix = "Items/";
            if (path.StartsWith(duplicatedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var stripped = path.Substring(duplicatedPrefix.Length);
                if (contains(stripped))
                {
                    return stripped;
                }
            }
            return null;
        }

        private static void PumpCatalogUpdate(CatalogJob job)
        {
            if (job.VerifyingCache != null)
            {
                if (job.StopReason != null) { job.VerificationCancellation.Cancel(); }
                if (job.VerifyingCache.IsCompleted)
                {
                    job.VerificationCancellation.Dispose();
                    if (job.VerifyingCache.IsFaulted)
                    {
                        StopForCacheError(job, "stopped because the new cache failed verification",
                            job.VerifyingCache.Exception.GetBaseException());
                    }
                    FinishCatalogJob(job);
                }
                return;
            }

            CompleteWrites(job);
            if (job.Probe != null)
            {
                var entry = job.RenderingEntry;
                try
                {
                    if (job.StopReason == null && !CompleteCatalogEntry(job, entry))
                    {
                        return;
                    }
                }
                catch (Exception error)
                {
                    Record(job, entry, "failed", error.GetBaseException().ToString());
                }
                ReleaseProbe(job);
                ShowProgress(job);
            }

            if (UnfinishedRenders.Count >= MaximumUnfinishedRenders)
            {
                job.StopReason = job.StopReason ?? "stopped because two game renders did not finish";
            }
            if (job.StopReason != null || (job.Next == job.Entries.Count && job.NeedsRender.Count == 0))
            {
                if (job.Writes.Count == 0)
                {
                    if (job.StopReason == null && job.Staging != null && job.Index.Images.Count > 0)
                    {
                        job.VerificationCancellation = new CancellationTokenSource();
                        var cancellation = job.VerificationCancellation.Token;
                        job.VerifyingCache = Task.Run(() => VerifyStagingCache(job.Staging, job.Index, cancellation), cancellation);
                        updateStatus = "Verifying the prepared thumbnail cache | " + job.Succeeded + " prepared";
                    }
                    else
                    {
                        FinishCatalogJob(job);
                    }
                }
                return;
            }

            var budget = Stopwatch.StartNew();
            while ((job.Next < job.Entries.Count || job.NeedsRender.Count > 0) && job.Writes.Count < MaximumQueuedWrites &&
                budget.ElapsedMilliseconds < 4)
            {
                bool retry = job.NeedsRender.Count > 0;
                var target = retry ? job.NeedsRender.Peek() : job.Entries[job.Next];
                if (target.ServiceTemplate)
                {
                    job.Next++;
                    Record(job, target, "skipped", target.Details);
                    continue;
                }
                if (!retry && TryCopyPreviousThumbnail(job, target, null))
                {
                    job.Next++;
                    continue;
                }
                if (WaitForItemRenderer(job)) { return; }

                if (retry) { job.NeedsRender.Dequeue(); } else { job.Next++; }
                try
                {
                    StartCatalogEntry(job, target);
                }
                catch (Exception error)
                {
                    Record(job, target, "failed", error.GetBaseException().ToString());
                    ReleaseProbe(job);
                }
                if (job.Probe != null) { break; }
            }
            ShowProgress(job);
        }

        private static bool WaitForItemRenderer(CatalogJob job)
        {
            if ((renderingRequest == null || renderingRequest.Pending.IsCompleted) && !job.Creator._isIconCreating)
            {
                job.BusySince = null;
                return false;
            }
            float now = Time.realtimeSinceStartup;
            if (!job.BusySince.HasValue) { updateStatus = "Waiting for the item renderer..."; }
            job.BusySince = job.BusySince ?? now;
            if (now - job.BusySince.Value >= CatalogIconTimeout)
            {
                job.StopReason = "stopped because the game renderer stayed busy";
            }
            return true;
        }

        private static bool TryCopyPreviousThumbnail(CatalogJob job, CatalogEntry entry, string spriteFile)
        {
            IndexedThumbnail previous;
            StoredThumbnail image;
            if (job.PreviousIndex == null || !job.PreviousIndex.Entries.TryGetValue(entry.Key, out previous) ||
                previous.Revision != entry.Revision || !job.PreviousIndex.Images.TryGetValue(previous.Image, out image) ||
                job.BadPreviousImages.Contains(previous.Image) ||
                (spriteFile == null ? !previous.Image.StartsWith("model-", StringComparison.Ordinal) : previous.Image != spriteFile))
            {
                return false;
            }
            string name = previous.Image;
            if (ReuseWrittenImage(job, entry, name)) { return true; }

            string source = CatalogImagePath(job.PreviousCache, name);
            string target = CatalogImagePath(job.Staging, name);
            var write = new ThumbnailWrite { FileName = name, Copy = true };
            write.Entries.Add(entry);
            write.Task = Task.Run(() =>
            {
                var bytes = ReadStoredPng(source, image);
                if (bytes == null) { return null; }
                WriteCatalogFile(target, bytes);
                return image;
            });
            job.Writes.Add(write);
            return true;
        }

        private static void StartCatalogEntry(CatalogJob job, CatalogEntry entry)
        {
            Item item;
            if (entry.Kind == "item")
            {
                ItemTemplate template;
                if (!job.Factory.ItemTemplates.TryGetValue(entry.TemplateId, out template) ||
                    template == null || template._type == NodeType.Node)
                {
                    Record(job, entry, "skipped", "The checked item template is no longer loaded.");
                    return;
                }
                item = job.Factory.CreateAndFillItem(entry.TemplateId);
            }
            else
            {
                Item preset;
                if (!job.Presets.TryGetValue(entry.Key, out preset))
                {
                    Record(job, entry, "skipped", "The checked preset or build is no longer loaded.");
                    return;
                }
                item = preset.CloneItem(null);
            }
            if (item == null)
            {
                Record(job, entry, "failed", "The game did not create an item from the checked entry.");
                return;
            }

            var prefab = item.Prefab;
            entry.Prefab = prefab == null ? null : prefab.path;
            var probe = new CatalogProbe { Item = item, Scale = job.Scale };
            job.Probe = probe;
            job.RenderingEntry = entry;
            activeCatalogProbe = probe;
            try
            {
                probe.Icon = ItemViewFactory.LoadItemIcon(item, 1, false);
            }
            finally
            {
                activeCatalogProbe = null;
            }
        }

        private static bool TryStartCatalogRender(ItemIconCreator creator, ItemIcon icon, Item item, IntVec2 size, CatalogProbe probe)
        {
            if (probe == null || probe.Item.Pointer != item.Pointer)
            {
                return false;
            }
            CheckTextureBudget(size);
            probe.NativeFile = CatalogModelFileName(item, icon.Hash, size);
            var resource = item.Prefab;
            foreach (var part in item.GetAllItems())
            {
                var key = part.Prefab;
                if (key == null || string.IsNullOrEmpty(key.path))
                {
                    continue;
                }
                bool known;
                string resolved = ResolveIconBundle(creator, key.path, out known);
                if (known && resolved == null)
                {
                    probe.MissingResource = "Bundle missing from the client manifest: " + key.path;
                    probe.RenderTask = Task.CompletedTask;
                    return true;
                }
                if (resolved != null && resolved != key.path && resource != null && key.path == resource.path)
                {
                    probe.AlternateBundle = resolved;
                }
            }
            probe.RenderTask = RenderCatalogThumbnail(creator, icon, item, size, probe);
            return true;
        }

        private static async Task RenderCatalogThumbnail(ItemIconCreator creator, ItemIcon icon, Item item, IntVec2 size, CatalogProbe probe)
        {
            var target = ModelSize(size, probe.Scale);
            var (sprite, privateCapture) = await RenderModelAsync(creator, item, size, target, forCatalog: true);
            probe.RenderedSprite = sprite;
            probe.CameraSized = IsModelCapture(sprite, target);
            if (probe.CameraSized && (privateCapture || DisposableCapture(sprite))) probe.OwnedSprites.Add(sprite);
            icon.Sprite = sprite;
        }

        private static bool CompleteCatalogEntry(CatalogJob job, CatalogEntry entry)
        {
            var probe = job.Probe;
            bool timedOut = Time.realtimeSinceStartup - probe.StartedAt >= CatalogIconTimeout;
            if (probe.RenderTask != null && !probe.RenderTask.IsCompleted)
            {
                if (!timedOut) { return false; }
                Record(job, entry, "failed", "The game renderer timed out.");
                return true;
            }
            if (probe.RenderTask != null) { probe.RenderTask.GetAwaiter().GetResult(); }
            if (job.StopReason != null) { return true; }

            var source = probe.Icon == null ? null : probe.Icon.Sprite;
            if (source == null)
            {
                if (probe.MissingResource != null)
                {
                    Record(job, entry, "failed", probe.MissingResource);
                    return true;
                }
                if (probe.Icon != null && probe.RenderTask == null && !timedOut &&
                    Time.realtimeSinceStartup - probe.StartedAt < 1.5f)
                {
                    return false;
                }
                Record(job, entry, "skipped", "The game or item mod did not provide an item thumbnail.");
                return true;
            }
            if (probe.AlternateBundle != null) { entry.ResolvedBundle = probe.AlternateBundle; }

            bool native = probe.NativeFile != null && probe.RenderedSprite != null && source.Pointer == probe.RenderedSprite.Pointer && probe.CameraSized;
            string name = probe.NativeFile;
            if (!native)
            {
                string key = CatalogFileName(probe.Item, IconsHash.GetItemHash(probe.Item),
                    ItemViewFactory.GetCellPixelSize(probe.Item.CalculateCellSize()), true);
                name = CatalogFileWithVariant(key, GetStaticSourceSignature(source));
                if (TryCopyPreviousThumbnail(job, entry, name)) { return true; }
            }
            if (ReuseWrittenImage(job, entry, name)) { return true; }

            IntVec2 size;
            Color32[] pixels = ReadCatalogPixels(source, native ? StockScale : job.Scale, out size);
            string path = CatalogImagePath(job.Staging, name);
            var write = new ThumbnailWrite { FileName = name };
            write.Task = Task.Run(() =>
            {
                var png = EncodePng(pixels, size.X, size.Y);
                return StorePng(path, png, size);
            });
            write.Entries.Add(entry);
            job.Writes.Add(write);
            return true;
        }

        private static bool ReuseWrittenImage(CatalogJob job, CatalogEntry entry, string name)
        {
            StoredThumbnail image;
            if (job.Index.Images.TryGetValue(name, out image))
            {
                RecordSavedImage(job, entry, name, image);
                return true;
            }
            var outstanding = job.Writes.FirstOrDefault(write => write.FileName == name);
            if (outstanding == null) { return false; }
            outstanding.Entries.Add(entry);
            return true;
        }

        private static void CompleteWrites(CatalogJob job)
        {
            for (int index = job.Writes.Count - 1; index >= 0; index--)
            {
                var write = job.Writes[index];
                if (!write.Task.IsCompleted) { continue; }
                if (write.Task.IsFaulted || write.Task.IsCanceled)
                {
                    var error = write.Task.IsFaulted ? write.Task.Exception.GetBaseException() : new IOException("The PNG write was interrupted.");
                    foreach (var entry in write.Entries) { Record(job, entry, "failed", "PNG write failed: " + error.Message); }
                    StopForCacheError(job, "stopped after a cache write failed", error);
                }
                else if (write.Task.Result == null)
                {
                    job.BadPreviousImages.Add(write.FileName);
                    if (job.StopReason == null)
                    {
                        foreach (var entry in write.Entries) { job.NeedsRender.Enqueue(entry); }
                    }
                }
                else
                {
                    var image = write.Task.Result;
                    if (write.Copy) { job.CopiedImages.Add(write.FileName); }
                    job.Index.Images[write.FileName] = image;
                    foreach (var entry in write.Entries) { RecordSavedImage(job, entry, write.FileName, image); }
                }
                job.Writes.RemoveAt(index);
            }
        }

        private static void StopForCacheError(CatalogJob job, string reason, Exception error)
        {
            job.StopReason = job.StopReason ?? reason;
            job.Error = job.Error ?? error.Message;
            catalogError = job.Error;
        }

        private static void RecordSavedImage(CatalogJob job, CatalogEntry entry, string name, StoredThumbnail image)
        {
            entry.Image = job.Staging.Folder + "/" + name;
            entry.Width = image.Width;
            entry.Height = image.Height;
            job.Index.Entries[entry.Key] = new IndexedThumbnail { Image = name, Revision = entry.Revision };
            bool reused = job.CopiedImages.Contains(name);
            if (reused) { job.Reused++; }
            Record(job, entry, reused ? "reused" : "prepared", null);
        }

        private static void ReleaseProbe(CatalogJob job)
        {
            var probe = job.Probe;
            job.Probe = null;
            job.RenderingEntry = null;
            if (probe == null) { return; }
            if (probe.RenderTask != null && !probe.RenderTask.IsCompleted)
            {
                UnfinishedRenders.Add(probe);
            }
            else
            {
                ObserveAndRelease(probe);
            }
        }

        private static void ObserveAndRelease(CatalogProbe probe)
        {
            if (probe.RenderTask != null && probe.RenderTask.IsFaulted)
            {
                PluginLog.LogDebug("Catalog renderer fault: " + probe.RenderTask.Exception.GetBaseException().Message);
            }
            foreach (var sprite in probe.OwnedSprites)
            {
                if (sprite != null)
                {
                    UnityEngine.Object.Destroy(sprite.texture);
                    UnityEngine.Object.Destroy(sprite);
                }
            }
            probe.OwnedSprites.Clear();
        }

        private static void Record(CatalogJob job, CatalogEntry entry, string status, string details)
        {
            entry.Status = status;
            entry.Details = details;
            switch (status)
            {
                case "failed": job.Failed++; break;
                case "skipped": job.Skipped++; break;
                default: job.Succeeded++; break;
            }
        }

        private static void ShowProgress(CatalogJob job)
        {
            SetStatus(job.Update, OperationLabel(job.Operation) + (job.Update ? " x" + ScaleLabel(job.Scale) : "") +
                " " + (job.Succeeded + job.Skipped + job.Failed) + "/" + job.Entries.Count + " | " +
                job.Succeeded + (job.Staging == null ? " OK" : " prepared") + ", " + job.Skipped + " skipped, " + job.Failed + " failed");
        }

        private static void SetStatus(bool update, string message)
        {
            if (update) { updateStatus = message; } else { checkStatus = message; }
        }

        private static void FinishCatalogJob(CatalogJob job)
        {
            bool published = false;
            if (job.Update && job.StopReason == null)
            {
                if (job.Succeeded == 0) job.StopReason = "no usable thumbnails, kept previous cache";
                else if (job.Staging == null || job.VerifyingCache == null || job.VerifyingCache.Status != TaskStatus.RanToCompletion)
                {
                    job.StopReason = "could not build a new cache";
                }
                else
                {
                    try
                    {
                        job.Index.IndexImageKeys();
                        PublishPreparedCache(job.Staging, job.Index);
                        published = true;
                    }
                    catch (Exception error)
                    {
                        StopForCacheError(job, "could not save the new cache", error);
                    }
                }
            }

            int processed = job.Succeeded + job.Skipped + job.Failed;
            var report = new OperationReport
            {
                Operation = OperationLabel(job.Operation), FinishedUtc = DateTime.UtcNow,
                Resolution = job.Update ? (decimal?)(job.Scale / 10m) : null,
                Total = job.Entries.Count, Processed = processed, Succeeded = job.Succeeded,
                Skipped = job.Skipped, Failed = job.Failed, Pending = job.Entries.Count - processed,
                CachePublished = job.Update ? (bool?)published : null,
                StopReason = job.StopReason, Error = job.Error, Entries = job.Entries,
                Staged = job.Update ? (int?)job.Index.Entries.Count : null,
                Reused = job.Update ? (int?)job.Reused : null,
                Saved = job.Update ? (int?)(published ? job.Succeeded : 0) : null,
                Added = job.Added, Changed = job.Changed, Removed = job.Removed, RemovedEntries = job.RemovedEntries
            };
            job.Result = report;
            SetStatus(job.Update, published ? "Saving the report and cleaning up the previous cache..." : "Saving the report...");
            if (job.Update || job.StopReason != null)
            {
                job.Finalizing = FinalizeReport(job, report);
                return;
            }

            var snapshot = new CatalogSnapshot { Schema = CatalogSchema, CheckedUtc = report.FinishedUtc, Entries = job.Entries };
            job.Finalizing = Task.Run(() =>
            {
                WriteJson(ReportPath(false), report);
                WriteJson(CheckedCatalogPath, snapshot);
                job.PublishedSnapshot = snapshot;
            });
        }
    }
}
