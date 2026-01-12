using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using ProtoBuf;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.API.Config;

namespace EntityGuard.src
{
    public class EntityGuardSystem : ModSystem
    {
        // Chat group used for all EntityGuard notifications. Using a non-zero group id prevents
        // our messages from being overwritten by other mods/systems that also use group 0.
        // IMPORTANT: groupId must correspond to a valid chat group on the client.
        // Large arbitrary IDs can crash the client HUD when it tries to route the message
        // to a non-existent chat group/tab. We keep this at 0 (default) to guarantee safety.
        public const int MessageGroupId = 0;
        public const string ModId = "entityguard";
        public const string ChannelName = "entityguard";
        public const string SaveKey = "entityguard-claims-v1";

        // Config + entity attribute keys (kept identical to the original mod for backwards compatibility)
        public const string ConfigFilename = "entityguard.json";
        public const string AttrGuid = "entityguard:guid";
        public const string AttrOwnerUid = "entityguard:owneruid";

        // Some earlier builds had typos (AttGuid/AttOwnerUid). Keep aliases so those references compile too.
        // (Safe because the underlying attribute keys are unchanged.)
        public const string AttGuid = AttrGuid;
        public const string AttOwnerUid = AttrOwnerUid;

        // Deed spam protection (server-side).
        // Prevents accidental double-activations and limits chat spam.
        const int DeedUseCooldownMs = 700;

        // How often we persist mod state to the engine's save (separate from the crash journal).
        const int AutosaveTickMs = 120_000;

        // Default cadence: one snapshot per claimed entity per minute (spread out).
        // (Actual value is configurable via EntityGuardConfig.SnapshotIntervalMs.)
        const int DefaultSnapshotIntervalMs = 60_000;
        const int SnapshotScanTickMs = 1_000;
        const int SnapshotPerScan = 2;

        // Safety net: scan for missing claimed entities.
        // (Actual values are configurable via EntityGuardConfig.MissingScanTickMs / MissingScanPerTick.)
        const int DefaultMissingScanTickMs = 5_000;
        const int DefaultMissingScanPerTick = 1;

        // Startup "spawn insurance" scan defaults.
        // These are exposed to users via config (EntityGuardConfig.StartupMissingScan*).
        const int DefaultStartupMissingScanDelayMs = 60_000;
        const int DefaultStartupMissingScanTickMs = 100;
        const int DefaultStartupMissingScanBatchSize = 5;

        // Crash-safe journal (ModData) files (per-world):
        //  - ModData/EntityGuard/<WorldFolder>/BinaryData/claims.bin
        //  - ModData/EntityGuard/<WorldFolder>/BinaryData/<EgGuid>.bin
        //
        // We keep SaveGame persistence as well, but the journal is written immediately and is used
        // as a recovery source if the server crashes between world saves.
        const string ModDataRootFolder = "EntityGuard";
        const string PlayerNotesSubfolder = "PlayerNotes";
        const string ScanLogSubfolder = "Scan log";
        const string BinaryDataSubfolder = "BinaryData";
        const string ClaimsBinFilename = "claims.bin";
        const string WorldMigrationSentinel = "_migrated-to-worldfolder.txt";

        // -----------------------
        // Crash journal + per-world ModData folder helpers
        // -----------------------
        string GetWorldIdSafe()
        {
            try
            {
                // Per-world uniqueness so singleplayer with many worlds doesn't collide.
                // This property exists in Vintage Story 1.21.x.
                return sapi?.World?.SavegameIdentifier;
            }
            catch
            {
                return null;
            }
        }

        string GetWorldNameSafe()
        {
            try
            {
                // Avoid hard dependency on a specific API field name by using reflection.
                // We try a few common properties across versions.
                object wm = sapi?.WorldManager;
                if (wm != null)
                {
                    var sgProp = wm.GetType().GetProperty("SaveGame");
                    var sg = sgProp?.GetValue(wm);
                    if (sg != null)
                    {
                        var wnProp = sg.GetType().GetProperty("WorldName") ?? sg.GetType().GetProperty("Name");
                        var wn = wnProp?.GetValue(sg) as string;
                        if (!string.IsNullOrWhiteSpace(wn)) return wn;
                    }
                }

                object world = sapi?.World;
                if (world != null)
                {
                    var cfgProp = world.GetType().GetProperty("Config");
                    var cfg = cfgProp?.GetValue(world);
                    if (cfg != null)
                    {
                        var wnProp = cfg.GetType().GetProperty("WorldName") ?? cfg.GetType().GetProperty("Name");
                        var wn = wnProp?.GetValue(cfg) as string;
                        if (!string.IsNullOrWhiteSpace(wn)) return wn;
                    }
                }
            }
            catch { }

            return null;
        }

        string GetWorldFolderSafe()
        {
            // User-friendly folder name (world name), made filesystem-safe.
            // If the world name cannot be determined, fall back to SavegameIdentifier.
            string name = SanitizeFilename(GetWorldNameSafe());
            if (!string.IsNullOrWhiteSpace(name) && name != "unknown") return name;

            string id = SanitizeFilename(GetWorldIdSafe());
            if (!string.IsNullOrWhiteSpace(id) && id != "unknown") return id;

            return "unknown";
        }

        string EnsureWorldRootIsForThisWorld(string worldRootDir)
        {
            try
            {
                if (string.IsNullOrEmpty(worldRootDir)) return worldRootDir;

                string worldId = GetWorldIdSafe() ?? "";
                string markerPath = Path.Combine(worldRootDir, "_worldid.txt");

                if (File.Exists(markerPath))
                {
                    string existing = (File.ReadAllText(markerPath) ?? "").Trim();
                    if (!string.IsNullOrEmpty(existing) && !string.Equals(existing, worldId, StringComparison.Ordinal))
                    {
                        // Folder name collision: same world name but different world id.
                        return null;
                    }
                }
                else
                {
                    File.WriteAllText(markerPath, worldId);
                }
            }
            catch { }

            return worldRootDir;
        }


        string GetWorldRootModDataDir()
        {
            string folderBase = GetWorldFolderSafe();
            string worldIdSafe = SanitizeFilename(GetWorldIdSafe());
            string suffix = (!string.IsNullOrWhiteSpace(worldIdSafe) && worldIdSafe != "unknown")
                ? (worldIdSafe.Length > 8 ? worldIdSafe.Substring(0, 8) : worldIdSafe)
                : null;

            // Prefer ModData under the main data path.
            try
            {
                string root = Path.Combine(GamePaths.DataPath, "ModData", ModDataRootFolder, folderBase);
                Directory.CreateDirectory(root);

                // If this folder name already belongs to a different world (same name collision), fall back to name_suffix.
                if (EnsureWorldRootIsForThisWorld(root) == null && !string.IsNullOrWhiteSpace(suffix))
                {
                    root = Path.Combine(GamePaths.DataPath, "ModData", ModDataRootFolder, folderBase + "_" + suffix);
                    Directory.CreateDirectory(root);
                    EnsureWorldRootIsForThisWorld(root);
                }

                // One-way migration from legacy layouts into the world folder.
                TryMigrateLegacyModData(root);

                return root;
            }
            catch
            {
                // Fallback keeps the feature working even if ModData is unavailable.
                string root = Path.Combine(GamePaths.ModConfig, ModDataRootFolder, folderBase);
                Directory.CreateDirectory(root);

                if (EnsureWorldRootIsForThisWorld(root) == null && !string.IsNullOrWhiteSpace(suffix))
                {
                    root = Path.Combine(GamePaths.ModConfig, ModDataRootFolder, folderBase + "_" + suffix);
                    Directory.CreateDirectory(root);
                    EnsureWorldRootIsForThisWorld(root);
                }

                TryMigrateLegacyModData(root);
                return root;
            }
        }


        string GetWorldModDataDir(string subfolder)
        {
            string root = GetWorldRootModDataDir();
            string dir = Path.Combine(root, subfolder);
            Directory.CreateDirectory(dir);
            return dir;
        }

        void TryMigrateLegacyModData(string worldRootDir)
        {
            try
            {
                if (string.IsNullOrEmpty(worldRootDir)) return;

                string sentinel = Path.Combine(worldRootDir, WorldMigrationSentinel);
                if (File.Exists(sentinel)) return;

                string dataRoot = Path.Combine(GamePaths.DataPath, "ModData", ModDataRootFolder);

                // Destinations
                string binDst = Path.Combine(worldRootDir, BinaryDataSubfolder);
                string notesDst = Path.Combine(worldRootDir, PlayerNotesSubfolder);
                string scanDst = Path.Combine(worldRootDir, ScanLogSubfolder);

                Directory.CreateDirectory(binDst);
                Directory.CreateDirectory(notesDst);
                Directory.CreateDirectory(scanDst);

                string worldId = GetWorldIdSafe();
                if (string.IsNullOrWhiteSpace(worldId)) worldId = "unknown";

                int copiedFiles = 0;

                // Helper: copy files preserving relative paths
                void CopyFiles(string srcDir, string dstDir, string pattern, bool recursive)
                {
                    if (string.IsNullOrEmpty(srcDir) || string.IsNullOrEmpty(dstDir)) return;
                    if (!Directory.Exists(srcDir)) return;

                    var opt = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                    foreach (var src in Directory.EnumerateFiles(srcDir, pattern, opt))
                    {
                        try
                        {
                            string baseDir = srcDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                            string rel = recursive ? src.Substring(baseDir.Length + 1) : Path.GetFileName(src);
                            string dst = Path.Combine(dstDir, rel);
                            string dstdir = Path.GetDirectoryName(dst);
                            if (!string.IsNullOrEmpty(dstdir)) Directory.CreateDirectory(dstdir);
                            if (!File.Exists(dst))
                            {
                                File.Copy(src, dst);
                                copiedFiles++;
                            }
                        }
                        catch { }
                    }
                }

                // -------- BinaryData migrations --------
                // From previous per-world-id layout (earlier crash journal version)
                CopyFiles(Path.Combine(dataRoot, BinaryDataSubfolder, worldId), binDst, "*.*", recursive: false);

                // From accidental flat BinaryData (if present)
                // (Only copy actual files, not nested per-world folders)
                CopyFiles(Path.Combine(dataRoot, BinaryDataSubfolder), binDst, "*.bin", recursive: false);

                // -------- PlayerNotes migrations --------
                // From previous per-world-id layout
                CopyFiles(Path.Combine(dataRoot, PlayerNotesSubfolder, worldId), notesDst, "*.json", recursive: false);

                // From legacy flat folder: ModData/EntityGuard/*.json
                // (This is how the mod historically stored per-player notes.)
                CopyFiles(dataRoot, notesDst, "*.json", recursive: false);

                // -------- Scan log migrations --------
                CopyFiles(Path.Combine(dataRoot, ScanLogSubfolder, worldId), scanDst, "*.*", recursive: true);

                // Flat scan log folder (rare but safe to copy)
                CopyFiles(Path.Combine(dataRoot, ScanLogSubfolder), scanDst, "*.*", recursive: true);

                File.WriteAllText(sentinel, $"Migrated legacy EntityGuard ModData into per-world folder at {DateTime.UtcNow:o}. Copied {copiedFiles} file(s). Legacy files were left in place.");
            }
            catch
            {
                // Never let migration break mod startup.
            }
        }

        string GetBinaryDataDir() => GetWorldModDataDir(BinaryDataSubfolder);

        string GetClaimsBinPath()
        {
            try { return Path.Combine(GetBinaryDataDir(), ClaimsBinFilename); }
            catch { return null; }
        }

        string GetSnapshotBinPath(string egGuid)
        {
            if (string.IsNullOrWhiteSpace(egGuid)) return null;
            try { return Path.Combine(GetBinaryDataDir(), egGuid + ".bin"); }
            catch { return null; }
        }

static long GetFileLastWriteUtcMs(string path)
        {
            try
            {
                var dt = File.GetLastWriteTimeUtc(path);
                if (dt == DateTime.MinValue || dt == DateTime.MaxValue) return 0;
                return dt.Ticks / TimeSpan.TicksPerMillisecond;
            }
            catch { return 0; }
        }

        static void AtomicWriteBytes(string path, byte[] data)
        {
            if (string.IsNullOrEmpty(path) || data == null) return;

            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.WriteThrough))
            {
                fs.Write(data, 0, data.Length);
                fs.Flush(true);
            }

            if (File.Exists(path))
            {
                string bak = path + ".bak";
                File.Replace(tmp, path, bak, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tmp, path);
            }
        }

        // AtomicWriteBytes creates "<file>.bak" backups (via File.Replace). Since we write many snapshot
        // files (<egGuid>.bin) over time, the world mod-data folder can accumulate a large number of
        // *.bin.bak files (one per snapshot, plus claims.bin.bak). Cap total backups to keep disk usage
        // reasonable. (Requested: keep at most 3 backup files.)
        void PruneBinBackups(int keepCount = 3)
        {
            if (keepCount < 0) keepCount = 0;

            string dir;
            try { dir = GetBinaryDataDir(); }
            catch { return; }

            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;

            try
            {
                var bakFiles = Directory.EnumerateFiles(dir, "*.bin.bak", SearchOption.TopDirectoryOnly)
                    .Select(p => new FileInfo(p))
                    .OrderByDescending(fi => fi.LastWriteTimeUtc)
                    .ToList();

                if (bakFiles.Count <= keepCount) return;

                foreach (var fi in bakFiles.Skip(keepCount))
                {
                    try { fi.Delete(); }
                    catch { /* best effort */ }
                }
            }
            catch { /* best effort */ }
        }

        void JournalPersistIfDue(bool force = false)
        {
            if (sapi == null) return;

            long nowUtc = UtcNowMs();
            if (!force && lastJournalPersistUtcMs != 0 && nowUtc - lastJournalPersistUtcMs < 5_000) return;

            try
            {
                // Ensure invariant claim position is enforced before persisting.
                foreach (var r in recordsByGuid.Values) NormalizeClaimRecordPosition(r);

                // Store claims without snapshot blobs. Snapshots are written to <guid>.bin files.
                var slim = new EntityGuardSaveData
                {
                    SavedUtcMs = nowUtc,
                    Records = recordsByGuid.Values
                        .Where(r => r != null)
                        .Select(r => new ClaimRecord
                        {
                            EgGuid = r.EgGuid,
                            OwnerUid = r.OwnerUid,
                            EntityCode = r.EntityCode,
                            LastKnownName = r.LastKnownName,
                            LastKnownEntityId = r.LastKnownEntityId,
                            SavedX = r.SavedX,
                            SavedY = r.SavedY,
                            SavedZ = r.SavedZ,
                            Dimension = r.Dimension,
                            ClaimX = r.ClaimX,
                            ClaimY = r.ClaimY,
                            ClaimZ = r.ClaimZ,
                            ClaimDimension = r.ClaimDimension,
                            ClaimPosSet = r.ClaimPosSet,
                            Snapshot = null,
                            LastSnapshotMs = r.LastSnapshotMs,
                            LastSnapshotUtcMs = r.LastSnapshotUtcMs,
                            LastSeenMs = r.LastSeenMs,
                            MarkedDead = r.MarkedDead,
                            NoteName = r.NoteName,
                            NoteAppearance = r.NoteAppearance,
                            NoteWearing = r.NoteWearing,
                            LastModifiedUtcMs = r.LastModifiedUtcMs
                        })
                        .ToList()
                };

                byte[] bytes = SerializerUtil.Serialize(slim);
                AtomicWriteBytes(GetClaimsBinPath(), bytes);
                PruneBinBackups(3);
                lastJournalPersistUtcMs = nowUtc;
            }
            catch (Exception e)
            {
                sapi?.Logger?.Warning("[EntityGuard] Failed writing crash journal index: {0}", e);
            }
        }

        void JournalWriteSnapshot(ClaimRecord rec)
        {
            if (rec == null || string.IsNullOrEmpty(rec.EgGuid)) return;
            if (rec.Snapshot == null || rec.Snapshot.Length == 0) return;

            try
            {
                string path = GetSnapshotBinPath(rec.EgGuid);
                AtomicWriteBytes(path, rec.Snapshot);
                PruneBinBackups(3);

                long nowUtc = UtcNowMs();
                rec.LastSnapshotUtcMs = Math.Max(rec.LastSnapshotUtcMs, nowUtc);
            }
            catch (Exception e)
            {
                sapi?.Logger?.Warning("[EntityGuard] Failed writing snapshot file for {0}: {1}", rec.EgGuid, e.Message);
            }
        }

        void JournalRemove(ClaimRecord rec)
        {
            if (rec == null || string.IsNullOrEmpty(rec.EgGuid)) return;
            try
            {
                string snapPath = GetSnapshotBinPath(rec.EgGuid);
                if (!string.IsNullOrEmpty(snapPath) && File.Exists(snapPath)) File.Delete(snapPath);
            }
            catch { }

            JournalPersistIfDue(force: true);
        }

        // Use real wall-clock time for cooldowns. This avoids edge cases where World.ElapsedMilliseconds
        // may stop advancing (pause) or reset (world reload), which can permanently "jam" the deed.
        static long UtcNowMs()
        {
            return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
        }

        /// <summary>
        /// Returns true if the deed may be used right now for this player; otherwise sends a cooldown notification
        /// and returns false. Uses wall clock time so it can't get stuck across pauses/reloads.
        /// </summary>
        public bool TryConsumeDeedCooldown(IServerPlayer player)
        {
            if (player == null) return false;

            string uid = player.PlayerUID;
            if (string.IsNullOrEmpty(uid)) return true;

            long now = UtcNowMs();
            if (lastDeedUseUtcMsByPlayerUid.TryGetValue(uid, out long last))
            {
                long dt = now - last;
                if (dt >= 0 && dt < DeedUseCooldownMs)
                {
                    NotifyPlayer(player, Lang.Get("entityguard:chat-entityguard-deed-cooldown"));
                    return false;
                }
            }

            lastDeedUseUtcMsByPlayerUid[uid] = now;
            return true;
        }

        ICoreServerAPI sapi;
        ICoreClientAPI capi;

        EntityGuardConfig config;

        
        // Cached server owner UID (used to lock down /eg access).
        string cachedServerOwnerUid = null;
        bool triedServerOwnerLookup = false;
IServerNetworkChannel serverChannel;
        IClientNetworkChannel clientChannel;

        readonly Dictionary<string, ClaimRecord> recordsByGuid = new Dictionary<string, ClaimRecord>(StringComparer.Ordinal);
        readonly Dictionary<string, HashSet<string>> guidsByOwner = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        // Player-entered claim labels/notes are additionally stored in ModData as per-player json.
        // This makes it easy to edit/inspect labels outside of the binary savegame data.
        // Files (per-world): VintagestoryData/ModData/EntityGuard/PlayerNotes/<SavegameIdentifier>/<PlayerName>.json
        readonly Dictionary<string, PlayerClaimNotesData> notesByOwnerUid = new Dictionary<string, PlayerClaimNotesData>(StringComparer.Ordinal);
        readonly Dictionary<string, string> notesFilePathByOwnerUid = new Dictionary<string, string>(StringComparer.Ordinal);

        static readonly JsonSerializerOptions PlayerNotesJsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip
        };

        // When we intentionally despawn an entity (e.g., admin Spawn which replaces the live instance),
        // we must not let OnEntityDespawn treat it as an accidental despawn and auto-respawn again.
        readonly HashSet<long> ignoreDespawnEntityIds = new HashSet<long>();

        // Per-player deed use cooldown tracking (wall clock ms).
        readonly Dictionary<string, long> lastDeedUseUtcMsByPlayerUid = new Dictionary<string, long>(StringComparer.Ordinal);

        readonly Dictionary<string, long> recentDespawnMsByGuid = new Dictionary<string, long>();
        // Extended grace window for admin/mod actions that temporarily despawn/replace an entity (e.g., teleport/spawn tools).
        readonly Dictionary<string, long> extendedDespawnGraceUntilMsByGuid = new Dictionary<string, long>();
        readonly List<string> snapshotOrder = new List<string>();
        int snapshotCursor = 0;
        int missingCursor = 0;

        // Missing/despawn scan control.
        // We always run an accelerated one-time "spawn insurance" pass after server startup.
        // If OnlyCheckMissingatStartup is true, that one-time pass is the ONLY missing scan.
        // If false, we re-enable the normal lazy/continuous scan after the startup pass completes.
        bool onlyCheckMissingAtStartup = false;
        bool missingScanEnabled = true;


        // Startup scan presentation / logging.
        bool silenceStartupScan = false;
        bool outputScanResults = true;

        // One-time startup scan state.
        long startupMissingScanListenerId = 0;
        bool startupMissingScanActive = false;
        DateTime startupMissingScanStartedAt;
        string startupMissingScanLogPath = null;
        int startupMissingScanBatchSize = DefaultStartupMissingScanBatchSize;
        int startupMissingScanTickMs = DefaultStartupMissingScanTickMs;
        readonly List<string> startupMissingScanKeys = new List<string>();
        int startupMissingScanProcessed = 0;
        int startupMissingScanTotal = 0;
        int startupMissingScanMissing = 0;
        int startupMissingScanRestored = 0;
        readonly List<string> startupMissingScanMissingLines = new List<string>();
        readonly List<string> startupMissingScanRestoredLines = new List<string>();

        long lastPersistMs = 0;
        // Crash journal writes are keyed by wall clock time, not world elapsed time.
        long lastJournalPersistUtcMs = 0;

        public override void Start(ICoreAPI api)
        {
            base.Start(api);
            api.RegisterItemClass("ItemEntityDeed", typeof(ItemEntityDeed));
        }

        public override void StartServerSide(ICoreServerAPI api)
        {
            sapi = api;

            // Load server config (and create a default file if missing).
            TryLoadOrCreateConfig();

            // Load persisted claims/snapshots.
            LoadFromSources();

            // Enforce whitelist rules (if configured) and remove any claims that are no longer allowed.
            // This happens BEFORE notes migration so we don't waste time migrating notes for claims we'll remove.
            EnforceWhitelistAfterLoad();

            // Populate ModData/EntityGuard/<PlayerName>.json from any existing saved notes.
            // This keeps claim labels stable and easy to edit, while still using GUIDs internally.
            MigrateNotesToModData();

            serverChannel = sapi.Network.RegisterChannel(ChannelName)
                .RegisterMessageType<EgListRequest>()
                .RegisterMessageType<EgListResponse>()
                .RegisterMessageType<EgSpawnRequest>()
                .RegisterMessageType<EgTeleportRequest>()
                .RegisterMessageType<EgUnclaimRequest>()
                .RegisterMessageType<EgAdminListRequest>()
                .RegisterMessageType<EgAdminListResponse>()
                .RegisterMessageType<EgAdminIndexRequest>()
                .RegisterMessageType<EgAdminIndexResponse>()
                .RegisterMessageType<EgAdminQueryRequest>()
                .RegisterMessageType<EgAdminSpawnRequest>()
                .RegisterMessageType<EgAdminTeleportRequest>()
                .RegisterMessageType<EgAdminUnclaimRequest>()
                .RegisterMessageType<EgActionResponse>()
                .RegisterMessageType<EgClaimInfoOpen>()
                .RegisterMessageType<EgClaimInfoSubmit>()
                .RegisterMessageType<EgOpenGui>()
                .SetMessageHandler<EgListRequest>(OnListRequest)
                .SetMessageHandler<EgSpawnRequest>(OnSpawnRequest)
                .SetMessageHandler<EgTeleportRequest>(OnTeleportRequest)
                .SetMessageHandler<EgUnclaimRequest>(OnUnclaimRequest)
                .SetMessageHandler<EgAdminListRequest>(OnAdminListRequest)
                .SetMessageHandler<EgAdminIndexRequest>(OnAdminIndexRequest)
                .SetMessageHandler<EgAdminQueryRequest>(OnAdminQueryRequest)
                .SetMessageHandler<EgAdminSpawnRequest>(OnAdminSpawnRequest)
                .SetMessageHandler<EgAdminTeleportRequest>(OnAdminTeleportRequest)
                .SetMessageHandler<EgAdminUnclaimRequest>(OnAdminUnclaimRequest)
                .SetMessageHandler<EgClaimInfoSubmit>(OnClaimInfoSubmit);

            sapi.Event.OnEntityDespawn += OnEntityDespawn;
            sapi.Event.OnEntityDeath += OnEntityDeath;

            RegisterEgCommands();

            // Missing/despawn scan mode.
            onlyCheckMissingAtStartup = config?.OnlyCheckMissingatStartup ?? false;
            silenceStartupScan = config?.SilenceStartupScan ?? false;
            outputScanResults = config?.OutputScanResults ?? true;
            // Never scan for "missing" entities until the server has had a chance to fully initialize.
            // This avoids false positives during initial world/entity load.
            missingScanEnabled = false;
            startupMissingScanActive = false;
            startupMissingScanKeys.Clear();
            startupMissingScanMissingLines.Clear();
            startupMissingScanRestoredLines.Clear();
            startupMissingScanProcessed = 0;
            startupMissingScanTotal = 0;
            startupMissingScanMissing = 0;
            startupMissingScanRestored = 0;

            sapi.Event.RegisterGameTickListener(_ => SnapshotScanTick(), SnapshotScanTickMs);
            sapi.Event.RegisterGameTickListener(_ => MissingScanTick(), GetMissingScanTickMs());
            sapi.Event.RegisterGameTickListener(_ => AutosaveTick(), AutosaveTickMs);
            // Clean up any orphaned entityguard attributes (e.g. after whitelist enforcement) to avoid
            // entities getting "stuck" unclaimable.
            sapi.Event.RegisterGameTickListener(_ => OrphanCleanupTick(), 10_000);

            // Always run a one-time accelerated scan once the server has had time to fully initialize.
            // "Fully started" is not explicitly signaled in VS 1.21.x, so we wait a longer grace period.
            // This avoids false "missing" reports while chunks/entities are still initializing.
            sapi.Event.RegisterCallback(_ => BeginStartupMissingScan(), GetStartupMissingScanDelayMs());

            sapi.Logger.Notification("[EntityGuard] Server started. Loaded {0} claimed entities.", recordsByGuid.Count);
        }

        void TryLoadOrCreateConfig()
        {
            try
            {
                config = sapi.LoadModConfig<EntityGuardConfig>(ConfigFilename);

                // Only create a config if one doesn't already exist.
                if (config == null)
                {
                    config = new EntityGuardConfig();
                    sapi.StoreModConfig(config, ConfigFilename);
                    sapi.Logger.Notification("[EntityGuard] Created default config: ModConfig/{0}", ConfigFilename);
                }
                else
                {
                    // Ensure new lists are non-null even if the user's json predates the field.
                    try
                    {
                        if (config.EntityClaimBlacklist == null) config.EntityClaimBlacklist = new List<string>();
                        // Do not auto-populate whitelist. Whitelist enforcement is gated by UseEntityClaimWhitelist.
                        if (config.EntityClaimWhitelist == null) config.EntityClaimWhitelist = new List<string>();
                    }
                    catch { }

                    // Lightweight migration: ensure new config keys show up in existing configs.
                    try
                    {
                        string cfgPath = Path.Combine(GamePaths.ModConfig, ConfigFilename);
                        if (File.Exists(cfgPath))
                        {
                            string json = File.ReadAllText(cfgPath);
                            bool missingKey =
                                !json.Contains("AllowedUsers") ||
                                !json.Contains("ProtectedPerUserMax") ||
                                !json.Contains("MaxClaimsPerServer") ||
                                !json.Contains("SnapshotIntervalMs") ||
                                !json.Contains("OnlyCheckMissingatStartup") ||
                                !json.Contains("StartupMissingScanDelayMs") ||
                                !json.Contains("StartupMissingScanTickMs") ||
                                !json.Contains("StartupMissingScanBatchSize") ||
                                !json.Contains("MissingScanTickMs") ||
                                !json.Contains("MissingScanPerTick") ||
                                !json.Contains("SilenceStartupScan") ||
                                !json.Contains("OutputScanResults") ||
                                !json.Contains("EntityClaimBlacklist") ||
                                !json.Contains("EntityClaimWhitelist") ||
                                !json.Contains("UseEntityClaimWhitelist");

                            if (missingKey)
                            {
                                sapi.StoreModConfig(config, ConfigFilename);
                            }
                        }
                    }
                    catch { }
                }
            }
            catch (Exception e)
            {
                // Don't overwrite a potentially user-modified (but currently invalid) config.
                sapi.Logger.Error("[EntityGuard] Could not load config. Using defaults (no file written).\n{0}", e);
                config = new EntityGuardConfig();
            }
        }

        int GetMaxClaimsPerServer()
        {
            // 0 or less means unlimited
            return config?.MaxClaimsPerServer ?? 0;
        }

        int GetSnapshotIntervalMs()
        {
            int v = config?.SnapshotIntervalMs ?? DefaultSnapshotIntervalMs;
            if (v <= 0) v = DefaultSnapshotIntervalMs;
            return Math.Max(1000, v);
        }

        int GetMissingScanTickMs()
        {
            int v = config?.MissingScanTickMs ?? DefaultMissingScanTickMs;
            if (v <= 0) v = DefaultMissingScanTickMs;
            // Avoid pathological values.
            return Math.Max(250, v);
        }

        int GetMissingScanPerTick()
        {
            int v = config?.MissingScanPerTick ?? DefaultMissingScanPerTick;
            if (v <= 0) v = DefaultMissingScanPerTick;
            return Math.Max(1, v);
        }

int GetDespawnGraceMs()
{
    // Grace window after a despawn/removal before we consider the claim truly missing.
    // Prevents fighting admin teleports/spawns that replace the live entity instance.
    int v = config?.DespawnGraceMs ?? 0;
    if (v <= 0) v = 5000;
    return Math.Max(250, v);
}



        int GetStartupMissingScanDelayMs()
        {
            int v = config?.StartupMissingScanDelayMs ?? DefaultStartupMissingScanDelayMs;
            if (v < 0) v = DefaultStartupMissingScanDelayMs;
            // Allow 0 to run immediately after server start.
            return Math.Max(0, v);
        }

        int GetStartupMissingScanTickMs()
        {
            int v = config?.StartupMissingScanTickMs ?? DefaultStartupMissingScanTickMs;
            if (v <= 0) v = DefaultStartupMissingScanTickMs;
            // Avoid pathological values.
            return Math.Max(10, v);
        }

        int GetStartupMissingScanBatchSize()
        {
            int v = config?.StartupMissingScanBatchSize ?? DefaultStartupMissingScanBatchSize;
            if (v <= 0) v = DefaultStartupMissingScanBatchSize;
            return Math.Max(1, v);
        }

        string GetEntityCodeForMatch(Entity target)
        {
            if (target == null) return null;

            // Some transient entities (projectiles, particles, etc.) can have null Properties on server.
            // Entity.Code is usually present even when Properties is incomplete.
            string code = null;
            try { code = target.Properties?.Code?.ToString(); } catch { /* ignore */ }
            if (!string.IsNullOrEmpty(code)) return code;

            try { code = target.Code?.ToString(); } catch { /* ignore */ }
            if (!string.IsNullOrEmpty(code)) return code;

            try { return target.Class; } catch { /* ignore */ }
            return null;
        }

        bool PatternListMatches(string hayLower, List<string> list, bool treatStarAsMatchAll, out string matchedPattern)
        {
            matchedPattern = null;
            if (string.IsNullOrEmpty(hayLower)) return false;
            if (list == null || list.Count == 0) return false;

            foreach (var raw in list)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string pat = raw.Trim();
                string patLower = pat.ToLowerInvariant();

                if (treatStarAsMatchAll && patLower == "*")
                {
                    matchedPattern = pat;
                    return true;
                }

                // Wildcard (glob) match if pattern contains '*' or '?'
                if (patLower.IndexOf('*') >= 0 || patLower.IndexOf('?') >= 0)
                {
                    if (GlobMatch(hayLower, patLower))
                    {
                        matchedPattern = pat;
                        return true;
                    }
                }
                else
                {
                    // Heuristic substring match.
                    if (hayLower.Contains(patLower))
                    {
                        matchedPattern = pat;
                        return true;
                    }
                }
            }

            return false;
        }

        bool IsEntityClaimWhitelisted(Entity target, out string matchedPattern)
        {
            matchedPattern = null;
            if (config == null) return true;
            // Whitelist is opt-in.
            if (!config.UseEntityClaimWhitelist) return true;

            var list = config.EntityClaimWhitelist;
            // When enabled, empty list means "deny all".
            if (list == null || list.Count == 0) return false;

            string code = GetEntityCodeForMatch(target);
            if (string.IsNullOrEmpty(code)) return false;

            string hay = code.ToLowerInvariant();

            // "*" means allow all.
            if (PatternListMatches(hay, list, treatStarAsMatchAll: true, out matchedPattern)) return true;

            // Otherwise require an explicit match.
            matchedPattern = null;
            return PatternListMatches(hay, list, treatStarAsMatchAll: false, out matchedPattern);
        }

        bool IsEntityClaimBlacklisted(Entity target, out string matchedPattern)
        {
            matchedPattern = null;
            var list = config?.EntityClaimBlacklist;
            if (list == null || list.Count == 0) return false;

            string code = GetEntityCodeForMatch(target);
            if (string.IsNullOrEmpty(code)) return false;

            string hay = code.ToLowerInvariant();
            return PatternListMatches(hay, list, treatStarAsMatchAll: true, out matchedPattern);
        }

static bool GlobMatch(string text, string pattern)
{
    if (text == null || pattern == null) return false;

    int t = 0;
    int p = 0;
    int star = -1;
    int match = 0;

    while (t < text.Length)
    {
        if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == text[t]))
        {
            p++;
            t++;
            continue;
        }

        if (p < pattern.Length && pattern[p] == '*')
        {
            star = p++;
            match = t;
            continue;
        }

        if (star != -1)
        {
            p = star + 1;
            t = ++match;
            continue;
        }

        return false;
    }

    while (p < pattern.Length && pattern[p] == '*') p++;
    return p == pattern.Length;
}


        bool IsServerOwner(IServerPlayer player)
        {
            if (player == null) return false;
            string ownerUid = GetServerOwnerUid();
            if (string.IsNullOrWhiteSpace(ownerUid)) return false;
            return string.Equals(ownerUid, player.PlayerUID, StringComparison.Ordinal);
        }

        string GetServerOwnerUid()
        {
            if (triedServerOwnerLookup) return cachedServerOwnerUid;
            triedServerOwnerLookup = true;

            try
            {
                if (sapi == null) return null;

                // We use reflection so this remains compatible across VS versions.
                object serverObj = null;
                var sapiType = sapi.GetType();

                var serverProp = sapiType.GetProperty("Server");
                if (serverProp != null) serverObj = serverProp.GetValue(sapi, null);

                if (serverObj == null)
                {
                    var serverField = sapiType.GetField("Server");
                    if (serverField != null) serverObj = serverField.GetValue(sapi);
                }

                // Some implementations may expose config directly on the API.
                object cfgObj = null;

                if (serverObj != null)
                {
                    cfgObj = ReadMember(serverObj, new[] { "Config", "ServerConfig", "config" });
                }

                if (cfgObj == null)
                {
                    cfgObj = ReadMember(sapi, new[] { "Config", "ServerConfig", "config" });
                }

                // Common names used for the server owner UID.
                var uid = ReadStringMember(cfgObj, new[]
                {
                    "OwnerUID", "OwnerUid", "ServerOwnerUID", "ServerOwnerUid", "OwnerPlayerUID", "OwnerPlayerUid",
                    "ServerOwnerPlayerUID", "ServerOwnerPlayerUid", "OwnerPlayerId", "OwnerId"
                });

                if (string.IsNullOrWhiteSpace(uid) && serverObj != null)
                {
                    uid = ReadStringMember(serverObj, new[]
                    {
                        "OwnerUID", "OwnerUid", "ServerOwnerUID", "ServerOwnerUid", "OwnerPlayerUID", "OwnerPlayerUid"
                    });
                }

                if (!string.IsNullOrWhiteSpace(uid))
                {
                    cachedServerOwnerUid = uid.Trim();
                    return cachedServerOwnerUid;
                }

                sapi.Logger?.Warning("[EntityGuard] Could not auto-detect server owner UID. Only users in entityguard.json AllowedUsers will be able to use /eg.");
            }
            catch (Exception e)
            {
                sapi?.Logger?.Warning("[EntityGuard] Error while detecting server owner UID: {0}", e.Message);
            }

            return cachedServerOwnerUid;
        }

        object ReadMember(object obj, string[] names)
        {
            if (obj == null || names == null) return null;
            var t = obj.GetType();

            foreach (var n in names)
            {
                if (string.IsNullOrWhiteSpace(n)) continue;
                var p = t.GetProperty(n);
                if (p != null)
                {
                    try { return p.GetValue(obj, null); } catch { }
                }
            }

            foreach (var n in names)
            {
                if (string.IsNullOrWhiteSpace(n)) continue;
                var f = t.GetField(n);
                if (f != null)
                {
                    try { return f.GetValue(obj); } catch { }
                }
            }

            return null;
        }

        string ReadStringMember(object obj, string[] names)
        {
            if (obj == null || names == null) return null;
            var t = obj.GetType();

            foreach (var n in names)
            {
                if (string.IsNullOrWhiteSpace(n)) continue;
                var p = t.GetProperty(n);
                if (p != null && p.PropertyType == typeof(string))
                {
                    try
                    {
                        var v = p.GetValue(obj, null) as string;
                        if (!string.IsNullOrWhiteSpace(v)) return v;
                    }
                    catch { }
                }
            }

            foreach (var n in names)
            {
                if (string.IsNullOrWhiteSpace(n)) continue;
                var f = t.GetField(n);
                if (f != null && f.FieldType == typeof(string))
                {
                    try
                    {
                        var v = f.GetValue(obj) as string;
                        if (!string.IsNullOrWhiteSpace(v)) return v;
                    }
                    catch { }
                }
            }

            return null;
        }

        bool IsAllowedEgUser(IServerPlayer player)
        {
            if (player == null) return false;

            // Only the server owner and whitelisted users may use /eg.
            if (IsServerOwner(player)) return true;

            var list = config?.AllowedUsers;
            if (list == null || list.Count == 0) return false;

            string name = player.PlayerName ?? "";
            string uid = player.PlayerUID ?? "";

            // Allow matching by username and also by UID (handy for offline/renames).
            for (int i = 0; i < list.Count; i++)
            {
                var entry = list[i];
                if (string.IsNullOrWhiteSpace(entry)) continue;

                if (string.Equals(entry, name, StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(entry, uid, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        public override void StartClientSide(ICoreClientAPI api)
        {
            capi = api;

            clientChannel = capi.Network.RegisterChannel(ChannelName)
                .RegisterMessageType<EgListRequest>()
                .RegisterMessageType<EgListResponse>()
                .RegisterMessageType<EgSpawnRequest>()
                .RegisterMessageType<EgTeleportRequest>()
                .RegisterMessageType<EgUnclaimRequest>()
                .RegisterMessageType<EgAdminListRequest>()
                .RegisterMessageType<EgAdminListResponse>()
                .RegisterMessageType<EgAdminIndexRequest>()
                .RegisterMessageType<EgAdminIndexResponse>()
                .RegisterMessageType<EgAdminQueryRequest>()
                .RegisterMessageType<EgAdminSpawnRequest>()
                .RegisterMessageType<EgAdminTeleportRequest>()
                .RegisterMessageType<EgAdminUnclaimRequest>()
                .RegisterMessageType<EgActionResponse>()
                .RegisterMessageType<EgClaimInfoOpen>()
                .RegisterMessageType<EgClaimInfoSubmit>()
                .RegisterMessageType<EgOpenGui>();

            clientChannel.SetMessageHandler<EgListResponse>(OnClientListResponse);
            clientChannel.SetMessageHandler<EgAdminListResponse>(OnClientAdminListResponse);
            clientChannel.SetMessageHandler<EgAdminIndexResponse>(OnClientAdminIndexResponse);
            clientChannel.SetMessageHandler<EgOpenGui>(OnClientOpenGui);
            clientChannel.SetMessageHandler<EgClaimInfoOpen>(OnClientClaimInfoOpen);
            clientChannel.SetMessageHandler<EgActionResponse>(OnClientActionResponse);
            // NOTE: Do NOT register /eg as a *client* command.
            // Some modpacks already use /eg, and client command name collisions crash mod startup.
            // We open the GUI via a server-side command + network packet instead.
        }


        void RegisterEgCommands()
        {
            try
            {
                sapi.ChatCommands.Create("eg")
                    .WithDescription("Open Entity Guard panel")
                    .RequiresPlayer()
                    .RequiresPrivilege("chat")
                            .HandleWith(args =>
                            {
                                var plr = args.Caller?.Player as IServerPlayer;
                                if (plr != null)
                                {
                                    if (!IsAllowedEgUser(plr))
                                    {
                                        Notify(plr, "Only whitelisted users and the server owner can use /eg on this server.");
                                        return TextCommandResult.Success();
                                    }

                                    serverChannel.SendPacket(new EgOpenGui(), plr);
                                }
                                return TextCommandResult.Success();
                            });
            }
            catch (Exception e)
            {
                sapi.Logger.Warning("[EntityGuard] Could not register /eg (already exists?): {0}", e.Message);
            }

            // Always provide a fallback command name.
            try
            {
                sapi.ChatCommands.Create("entityguard")
                    .WithDescription("Open Entity Guard panel")
                    .RequiresPlayer()
                    .RequiresPrivilege("chat")
                            .HandleWith(args =>
                            {
                                var plr = args.Caller?.Player as IServerPlayer;
                                if (plr != null)
                                {
                                    if (!IsAllowedEgUser(plr))
                                    {
                                        Notify(plr, "Only whitelisted users and the server owner can use /entityguard on this server.");
                                        return TextCommandResult.Success();
                                    }

                                    serverChannel.SendPacket(new EgOpenGui(), plr);
                                }
                                return TextCommandResult.Success();
                            });
            }
            catch (Exception e)
            {
                sapi.Logger.Warning("[EntityGuard] Could not register /entityguard: {0}", e.Message);
            }

            // Admin utility: purge all dead claims (optionally for a specific player)
            // /purgedead <playername>
            // /purgedead all
            try
            {
                sapi.ChatCommands.Create("purgedead")
                    .WithDescription("Force-unclaim all dead EntityGuard entities (for one player or for everyone)")
                    .RequiresPrivilege(Privilege.controlserver)
                    .WithArgs(sapi.ChatCommands.Parsers.Word("target"))
                    .HandleWith(OnPurgeDeadCommand);
            }
            catch (Exception e)
            {
                sapi.Logger.Warning("[EntityGuard] Could not register /purgedead: {0}", e.Message);
            }
        }

        TextCommandResult OnPurgeDeadCommand(TextCommandCallingArgs args)
        {
            string target = args?[0] as string;
            if (string.IsNullOrWhiteSpace(target))
            {
                return TextCommandResult.Error("Usage: /purgedead <playername|all>");
            }

            // "all" keyword: purge every dead claim in the world save.
            if (string.Equals(target, "all", StringComparison.OrdinalIgnoreCase))
            {
                int removed = PurgeDeadClaims(ownerUidFilter: null);
                PersistIfDue(force: true);
                return TextCommandResult.Success($"Purged {removed} dead claimed entities (all owners).");
            }

            // Resolve the target player's UID from last-known name.
            string ownerUid = null;
            string ownerName = target;
            try
            {
                var pdata = sapi?.PlayerData?.GetPlayerDataByLastKnownName(target);
                ownerUid = pdata?.PlayerUID;
                ownerName = pdata?.LastKnownPlayername ?? target;
            }
            catch
            {
                // ignore and fall through
            }

            if (string.IsNullOrEmpty(ownerUid) && sapi?.PlayerData?.PlayerDataByUid != null)
            {
                // Fallback: manual scan (case-insensitive match).
                foreach (var kvp in sapi.PlayerData.PlayerDataByUid)
                {
                    var pd = kvp.Value;
                    if (pd == null) continue;
                    if (string.Equals(pd.LastKnownPlayername, target, StringComparison.OrdinalIgnoreCase))
                    {
                        ownerUid = pd.PlayerUID;
                        ownerName = pd.LastKnownPlayername ?? target;
                        break;
                    }
                }
            }

            if (string.IsNullOrEmpty(ownerUid))
            {
                return TextCommandResult.Error($"Unknown player '{target}'. They must have joined this server at least once.");
            }

            int removedForPlayer = PurgeDeadClaims(ownerUidFilter: ownerUid);
            PersistIfDue(force: true);
            return TextCommandResult.Success($"Purged {removedForPlayer} dead claimed entities owned by {ownerName}.");
        }

        int PurgeDeadClaims(string ownerUidFilter)
        {
            if (sapi == null) return 0;

            int removed = 0;

            // Copy keys so we can safely mutate dictionaries.
            var allRecords = recordsByGuid.Values.ToList();
            foreach (var rec in allRecords)
            {
                if (rec == null) continue;
                if (string.IsNullOrEmpty(rec.EgGuid) || string.IsNullOrEmpty(rec.OwnerUid)) continue;

                if (!string.IsNullOrEmpty(ownerUidFilter) && !string.Equals(rec.OwnerUid, ownerUidFilter, StringComparison.Ordinal))
                {
                    continue;
                }

                bool isDead = rec.MarkedDead;

                // Extra safety: if the entity is currently loaded and not alive, treat as dead even if not flagged.
                if (!isDead && rec.LastKnownEntityId != 0)
                {
                    try
                    {
                        var ent = sapi.World.GetEntityById(rec.LastKnownEntityId);
                        if (ent != null && !ent.Alive) isDead = true;
                    }
                    catch
                    {
                        // ignore
                    }
                }

                if (!isDead) continue;

                // Remove persisted claim.
                recordsByGuid.Remove(rec.EgGuid);
                RemoveOwnerMapping(rec.OwnerUid, rec.EgGuid);
                snapshotOrder.Remove(rec.EgGuid);
                RemovePlayerNotes(rec.OwnerUid, null, rec.EgGuid);

                JournalRemove(rec);

                // If a matching live entity is currently loaded, also remove the ownership attribute.
                try
                {
                    if (rec.LastKnownEntityId != 0)
                    {
                        var ent = sapi.World.GetEntityById(rec.LastKnownEntityId);
                        if (ent != null)
                        {
                            string guid = ent.WatchedAttributes.GetString(AttrGuid, null);
                            if (string.Equals(guid, rec.EgGuid, StringComparison.Ordinal))
                            {
                                ent.WatchedAttributes.RemoveAttribute(AttrOwnerUid);
                            }
                        }
                    }
                }
                catch
                {
                    // ignore
                }

                removed++;
            }

            if (removed > 0)
            {
                // Safety: ensure indexes are consistent after bulk removals.
                RebuildIndexesFromRecords();
                PersistSoon();
            }
            return removed;
        }

        TextCommandResult OnEgCommand(TextCommandCallingArgs args)
        {
            var dlg = GetOrCreateDialog();
            if (dlg.IsOpened()) dlg.TryClose();
            dlg.TryOpen();
            dlg.RequestRefresh();
            return TextCommandResult.Success();
        }

        GuiDialogEntityGuard dialog;
        GuiDialogEntityGuardClaimInfo claimInfoDialog;
        GuiDialogEntityGuard GetOrCreateDialog()
        {
            if (dialog == null) dialog = new GuiDialogEntityGuard(capi, clientChannel);
            return dialog;
        }

        GuiDialogEntityGuardClaimInfo GetOrCreateClaimInfoDialog()
        {
            if (claimInfoDialog == null) claimInfoDialog = new GuiDialogEntityGuardClaimInfo(capi, clientChannel);
            return claimInfoDialog;
        }


        // -----------------------
        // Claim / Unclaim (server)
        // -----------------------
        public void ToggleClaim(IServerPlayer player, Entity target)
        {
            if (player == null || target == null) return;

            string egGuid = target.WatchedAttributes.GetString(AttrGuid, null);

            ClaimRecord existing = null;
            if (!string.IsNullOrEmpty(egGuid))
            {
                recordsByGuid.TryGetValue(egGuid, out existing);
            }

            if (existing != null)
            {
                if (!string.Equals(existing.OwnerUid, player.PlayerUID, StringComparison.Ordinal))
                {
                    Notify(player, "That entity is already claimed by another player.");
                    return;
                }

                // Unclaim
                recordsByGuid.Remove(egGuid);
                RemoveOwnerMapping(existing.OwnerUid, egGuid);
                snapshotOrder.Remove(egGuid);

                // Clear any pending despawn-grace tracking for this guid.
                recentDespawnMsByGuid.Remove(egGuid);
                extendedDespawnGraceUntilMsByGuid.Remove(egGuid);

                // Remove crash journal files for this claim.
                JournalRemove(existing);

                // Persist removal to claims index immediately.
                JournalPersistIfDue(force: true);
                // Also remove any stored ModData notes for this claim.
                RemovePlayerNotes(existing.OwnerUid, player?.PlayerName, egGuid);

                target.WatchedAttributes.RemoveAttribute(AttrOwnerUid);
                target.WatchedAttributes.RemoveAttribute(AttrGuid);

                // Re-enable normal despawn if possible.
                if (target is EntityAgent agent) agent.AllowDespawn = true;

                // Safety: ensure indexes are consistent after removal.
                RebuildIndexesFromRecords();

                PersistSoon();
                Notify(player, "Unbound: entity is no longer protected.");
                return;
            }

            // Claim

            // Whitelist (opt-in): if enabled, only allow claiming whitelisted entities.
            if (!IsEntityClaimWhitelisted(target, out _))
            {
                string code = GetEntityCodeForMatch(target) ?? "<unknown>";
                Notify(player, GetNotWhitelistedMessage(code));
                return;
            }

            // Prevent claiming blacklisted entity types.
            if (IsEntityClaimBlacklisted(target, out string matchedPattern))
            {
                Notify(player, $"That entity type cannot be claimed (blacklisted by pattern: \"{matchedPattern}\").");
                return;
            }

            // Server-wide cap
            int maxPerServer = GetMaxClaimsPerServer();
            if (maxPerServer > 0 && recordsByGuid.Count >= maxPerServer)
            {
                Notify(player, Lang.Get("entityguard:chat-entityguard-max-per-server", maxPerServer));
                return;
            }

            int maxPerUser = config?.ProtectedPerUserMax ?? 0;
            if (maxPerUser > 0)
            {
                int current = 0;
                if (guidsByOwner.TryGetValue(player.PlayerUID, out var owned)) current = owned.Count;
                if (current >= maxPerUser)
                {
                    Notify(player, Lang.Get("entityguard:chat-entityguard-max-per-user", maxPerUser));
                    return;
                }
            }

            // Ensure a guid exists for new claims (only after we know the claim will be accepted).
            if (string.IsNullOrEmpty(egGuid))
            {
                egGuid = Guid.NewGuid().ToString("N");
                target.WatchedAttributes.SetString(AttrGuid, egGuid);
            }

            var rec = new ClaimRecord
            {
                EgGuid = egGuid,
                OwnerUid = player.PlayerUID,
                EntityCode = GetEntityCodeForMatch(target),
                LastKnownName = SafeEntityName(target),
                LastKnownEntityId = target.EntityId,
                Dimension = GetEntityDimension(target),
                SavedX = target.ServerPos.X,
                SavedY = target.ServerPos.Y,
                SavedZ = target.ServerPos.Z,
                ClaimX = target.ServerPos.X,
                ClaimY = target.ServerPos.Y,
                ClaimZ = target.ServerPos.Z,
                ClaimDimension = GetEntityDimension(target),
                ClaimPosSet = true,
                LastSnapshotMs = 0,
                LastSeenMs = sapi.World.ElapsedMilliseconds,
                MarkedDead = false,
                LastModifiedUtcMs = UtcNowMs()
            };

            recordsByGuid[egGuid] = rec;
            AddOwnerMapping(rec.OwnerUid, egGuid);
            snapshotOrder.Add(egGuid);

            target.WatchedAttributes.SetString(AttrOwnerUid, rec.OwnerUid);

            // Strong "never despawn" flag for EntityAgent (creatures, mounts, etc.)
            if (target is EntityAgent agent2) agent2.AllowDespawn = false;

            // Immediate first snapshot.
            // IMPORTANT: some transient entities can throw during serialization. If that happens,
            // roll back the claim so the deed doesn't appear "stuck" due to max-claims limits.
            try
            {
                SnapshotEntity(target, rec);

                // Ensure both SaveGame and crash journal get the new claim + claim position immediately.
                JournalPersistIfDue(force: true);
                PersistSoon();
// Open the info panel for the player so they can label this claim.
                // If the client isn't running the mod (or packets fail), we still want the claim to succeed.
                try
                {
                    if (serverChannel != null)
                    {
                        var resolvedNotes = ResolveNotesForRecord(rec, player?.PlayerName);
                        serverChannel.SendPacket(new EgClaimInfoOpen
                        {
                            EgGuid = rec.EgGuid,
                            DisplayName = rec.LastKnownName,
                            NoteName = resolvedNotes?.Name ?? rec.NoteName,
                            NoteAppearance = resolvedNotes?.Appearance ?? rec.NoteAppearance,
                            NoteWearing = resolvedNotes?.Wearing ?? rec.NoteWearing
                        }, player);
                    }
                }
                catch { /* non-fatal */ }

                Notify(player, "Bound: entity is now protected and will not despawn.");
            }
            catch (Exception e)
            {
                // Roll back claim state
                recordsByGuid.Remove(egGuid);
                RemoveOwnerMapping(rec.OwnerUid, egGuid);
                snapshotOrder.Remove(egGuid);
                try { JournalRemove(rec); } catch { }

                try
                {
                    target.WatchedAttributes.RemoveAttribute(AttrOwnerUid);
                    target.WatchedAttributes.RemoveAttribute(AttrGuid);
                    if (target is EntityAgent agent3) agent3.AllowDespawn = true;
                }
                catch { }

                PersistSoon();
                sapi?.Logger?.Error("[EntityGuard] Claim failed during snapshot for entity {0} (code={1}).\n{2}", target.EntityId, GetEntityCodeForMatch(target), e);
                Notify(player, "Could not claim that entity (snapshot failed). It may need to be blacklisted/whitelisted. Check server log.");
            }
        }

        void AddOwnerMapping(string ownerUid, string egGuid)
        {
            if (string.IsNullOrEmpty(ownerUid) || string.IsNullOrEmpty(egGuid)) return;
            if (!guidsByOwner.TryGetValue(ownerUid, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                guidsByOwner[ownerUid] = set;
            }
            set.Add(egGuid);
        }

        /// <summary>
        /// Safety: rebuild owner and scan indexes from recordsByGuid.
        /// This prevents edge cases where unclaim/removal leaves stale GUIDs in the per-owner index,
        /// which can make claiming appear "stuck" (e.g. max-per-user still tripping).
        /// </summary>
        void RebuildIndexesFromRecords()
        {
            guidsByOwner.Clear();
            snapshotOrder.Clear();

            foreach (var rec in recordsByGuid.Values)
            {
                if (rec == null) continue;
                if (string.IsNullOrEmpty(rec.EgGuid) || string.IsNullOrEmpty(rec.OwnerUid)) continue;
                AddOwnerMapping(rec.OwnerUid, rec.EgGuid);
                snapshotOrder.Add(rec.EgGuid);
            }

            // Keep cursors in bounds.
            if (snapshotCursor >= snapshotOrder.Count) snapshotCursor = 0;
            if (missingCursor >= snapshotOrder.Count) missingCursor = 0;
        }

        void RemoveOwnerMapping(string ownerUid, string egGuid)
        {
            if (string.IsNullOrEmpty(ownerUid) || string.IsNullOrEmpty(egGuid)) return;
            if (guidsByOwner.TryGetValue(ownerUid, out var set))
            {
                set.Remove(egGuid);
                if (set.Count == 0) guidsByOwner.Remove(ownerUid);
            }
        }

        // -----------------------
        // Snapshot / Respawn logic
        // -----------------------

        void NormalizeClaimRecordPosition(ClaimRecord rec)
        {
            if (rec == null) return;

            // One-way migration for legacy saves: Claim* didn't exist; Saved* is the deed-set anchor.
            if (!rec.ClaimPosSet)
            {
                rec.ClaimX = rec.SavedX;
                rec.ClaimY = rec.SavedY;
                rec.ClaimZ = rec.SavedZ;
                rec.ClaimDimension = rec.Dimension;
                rec.ClaimPosSet = true;
                return;
            }

            // Enforce invariant: deed-set claim position never changes unless unclaimed + re-claimed.
            bool diff =
                Math.Abs(rec.SavedX - rec.ClaimX) > 1e-6 ||
                Math.Abs(rec.SavedY - rec.ClaimY) > 1e-6 ||
                Math.Abs(rec.SavedZ - rec.ClaimZ) > 1e-6 ||
                rec.Dimension != rec.ClaimDimension;

            if (diff)
            {
                rec.SavedX = rec.ClaimX;
                rec.SavedY = rec.ClaimY;
                rec.SavedZ = rec.ClaimZ;
                rec.Dimension = rec.ClaimDimension;

                long nowUtc = UtcNowMs();
                rec.LastModifiedUtcMs = Math.Max(rec.LastModifiedUtcMs, nowUtc);
            }
        }


        
Entity FindLoadedEntityByGuid(string guid)
{
    if (string.IsNullOrEmpty(guid) || sapi?.World?.LoadedEntities == null) return null;

    foreach (var kv in sapi.World.LoadedEntities)
    {
        var ent = kv.Value;
        if (ent?.WatchedAttributes == null) continue;

        string eg = null;
        try { eg = ent.WatchedAttributes.GetString(AttrGuid, null); } catch { }
        if (string.IsNullOrEmpty(eg)) continue;

        if (string.Equals(eg, guid, StringComparison.Ordinal))
        {
            return ent;
        }
    }

    return null;
}

void SnapshotScanTick()
        {
            if (recordsByGuid.Count == 0) return;
            long now = sapi.World.ElapsedMilliseconds;

            for (int i = 0; i < SnapshotPerScan; i++)
            {
                if (snapshotOrder.Count == 0) return;
                if (snapshotCursor >= snapshotOrder.Count) snapshotCursor = 0;

                string guid = snapshotOrder[snapshotCursor++];
                if (!recordsByGuid.TryGetValue(guid, out var rec) || rec == null) continue;

                // Keep the last healthy snapshot: once an entity is marked dead, do not overwrite the snapshot
                // with a post-death state (otherwise Spawn would resurrect a corpse...).
                if (rec.MarkedDead) continue;

                // Throttle snapshot per entity
                if (now - rec.LastSnapshotMs < GetSnapshotIntervalMs()) continue;

                var ent = sapi.World.GetEntityById(rec.LastKnownEntityId);
if (ent == null)
{
    // Entity id can go stale if another mod/admin command replaces the live instance.
    // Try to re-associate by guid before we treat it as missing.
    ent = FindLoadedEntityByGuid(guid);
    if (ent == null) continue;

    rec.LastKnownEntityId = ent.EntityId;
                    rec.LastSeenMs = sapi.World.ElapsedMilliseconds;
                    recentDespawnMsByGuid.Remove(guid);
                    extendedDespawnGraceUntilMsByGuid.Remove(guid);
}

                // Keep "no despawn" enforced.
                if (ent is EntityAgent agent) agent.AllowDespawn = false;

                SnapshotEntity(ent, rec);
            }
        }

        void MissingScanTick()
        {
            if (!missingScanEnabled) return;
            if (recordsByGuid.Count == 0) return;

            // Iterate deterministically without allocating every tick.
            var keys = snapshotOrder;
            if (keys.Count == 0) return;

            // Continuous mode: keep scanning forever.
            int per = Math.Max(1, GetMissingScanPerTick());
            for (int i = 0; i < per; i++)
            {
                if (missingCursor >= keys.Count) missingCursor = 0;

                string guid = keys[missingCursor++];
                if (!recordsByGuid.TryGetValue(guid, out var rec) || rec == null) continue;

                // Only auto-respawn if we have a snapshot and it's not marked dead.
                if (rec.MarkedDead || rec.Snapshot == null || rec.Snapshot.Length == 0) continue;

                // First try by cached entity id.
var ent = sapi.World.GetEntityById(rec.LastKnownEntityId);
if (ent == null)
{
    // If id is stale, try to locate by guid among loaded entities.
    ent = FindLoadedEntityByGuid(guid);
    if (ent != null)
    {
        rec.LastKnownEntityId = ent.EntityId;
                    rec.LastSeenMs = sapi.World.ElapsedMilliseconds;
                    recentDespawnMsByGuid.Remove(guid);
    }
}

if (ent != null)
                {
                    recentDespawnMsByGuid.Remove(guid);
                    extendedDespawnGraceUntilMsByGuid.Remove(guid);
                    continue; // still present
                }

// Grace window: if we just saw a despawn/removal for this guid, give the world time
// to spawn/reload a replacement instance (teleport/admin actions) before we respawn.
if (recentDespawnMsByGuid.TryGetValue(guid, out var dms))
{
    if (sapi.World.ElapsedMilliseconds - dms < GetDespawnGraceMs()) continue;
}

// Extended grace window for admin/mod relocation or replacement actions.
if (extendedDespawnGraceUntilMsByGuid.TryGetValue(guid, out var untilMs))
{
    if (sapi.World.ElapsedMilliseconds < untilMs) continue;
    extendedDespawnGraceUntilMsByGuid.Remove(guid);
}

// Missing: respawn from snapshot.
RespawnFromSnapshot(rec, silent: true);

// Once we act, clear any grace tracking for this guid so future despawns are handled normally.
recentDespawnMsByGuid.Remove(guid);
extendedDespawnGraceUntilMsByGuid.Remove(guid);

            }
        }

        void BeginStartupMissingScan()
        {
            if (sapi == null) return;
            if (startupMissingScanActive) return;

            // Freeze the key order for this scan so claims added/removed mid-scan don't
            // affect counting or indexing.
            startupMissingScanKeys.Clear();
            startupMissingScanKeys.AddRange(snapshotOrder);

            startupMissingScanStartedAt = DateTime.Now;
            startupMissingScanLogPath = outputScanResults ? MakeStartupScanLogPath(startupMissingScanStartedAt) : null;
            startupMissingScanProcessed = 0;
            startupMissingScanTotal = startupMissingScanKeys.Count;
            startupMissingScanMissing = 0;
            startupMissingScanRestored = 0;
            startupMissingScanMissingLines.Clear();
            startupMissingScanRestoredLines.Clear();
            startupMissingScanActive = true;

            // Freeze config-derived scan parameters for this run.
            startupMissingScanBatchSize = GetStartupMissingScanBatchSize();
            startupMissingScanTickMs = GetStartupMissingScanTickMs();

            if (!silenceStartupScan) Broadcast("Entity Guard is performing a spawn insurance scan, please wait.");
            sapi.Logger.Notification(
                "[EntityGuard] Startup spawn insurance scan beginning: checking {0} claimed entities (batch={1}, tick={2}ms). OnlyCheckMissingatStartup={3}. Log: {4}",
                startupMissingScanTotal,
                startupMissingScanBatchSize,
                startupMissingScanTickMs,
                onlyCheckMissingAtStartup,
                outputScanResults ? (startupMissingScanLogPath ?? "(none)") : "(disabled)"
            );

            // Ensure any prior listener is gone.
            if (startupMissingScanListenerId != 0)
            {
                try { sapi.Event.UnregisterGameTickListener(startupMissingScanListenerId); } catch { }
                startupMissingScanListenerId = 0;
            }

            // Kick off the accelerated scan loop.
            startupMissingScanListenerId = sapi.Event.RegisterGameTickListener(_ => StartupMissingScanTick(), startupMissingScanTickMs);

            if (startupMissingScanTotal <= 0)
            {
                FinishStartupMissingScan();
            }
        }

        void StartupMissingScanTick()
        {
            if (!startupMissingScanActive) return;
            if (startupMissingScanTotal <= 0)
            {
                FinishStartupMissingScan();
                return;
            }

            int remaining = startupMissingScanTotal - startupMissingScanProcessed;
            if (remaining <= 0)
            {
                FinishStartupMissingScan();
                return;
            }

            int batch = Math.Min(startupMissingScanBatchSize, remaining);
            for (int i = 0; i < batch; i++)
            {
                // One-time scan: no wrap.
                if (startupMissingScanProcessed >= startupMissingScanTotal) break;

                string guid = startupMissingScanKeys[startupMissingScanProcessed++];
                if (!recordsByGuid.TryGetValue(guid, out var rec) || rec == null) continue;

                // Only auto-respawn if we have a snapshot and it's not marked dead.
                if (rec.MarkedDead || rec.Snapshot == null || rec.Snapshot.Length == 0) continue;

                var ent = sapi.World.GetEntityById(rec.LastKnownEntityId);
                if (ent != null) continue; // still present

                startupMissingScanMissing++;
                if (outputScanResults) startupMissingScanMissingLines.Add(FormatMissingSummary(rec));

                bool ok = RespawnFromSnapshot(rec, silent: true);
                if (ok)
                {
                    startupMissingScanRestored++;
                    if (outputScanResults) startupMissingScanRestoredLines.Add(FormatRestoredSummary(rec));
                }
            }

            if (startupMissingScanProcessed >= startupMissingScanTotal)
            {
                FinishStartupMissingScan();
            }
        }

        void FinishStartupMissingScan()
        {
            if (!startupMissingScanActive) return;
            startupMissingScanActive = false;

            if (startupMissingScanListenerId != 0)
            {
                try { sapi.Event.UnregisterGameTickListener(startupMissingScanListenerId); } catch { }
                startupMissingScanListenerId = 0;
            }

            DateTime endedAt = DateTime.Now;

            try
            {
                if (outputScanResults && !string.IsNullOrEmpty(startupMissingScanLogPath))
                {
                    string dir = Path.GetDirectoryName(startupMissingScanLogPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine("Entity Guard - Spawn Insurance Scan");
                    sb.AppendLine("Started: " + startupMissingScanStartedAt.ToString("yyyy-MM-dd HH:mm:ss"));
                    sb.AppendLine("Ended:   " + endedAt.ToString("yyyy-MM-dd HH:mm:ss"));
                    sb.AppendLine("Total claims checked: " + startupMissingScanTotal);
                    sb.AppendLine("Despawned/missing found: " + startupMissingScanMissing);
                    sb.AppendLine("Restored: " + startupMissingScanRestored);
                    sb.AppendLine("OnlyCheckMissingatStartup: " + onlyCheckMissingAtStartup);
                    sb.AppendLine("SilenceStartupScan: " + silenceStartupScan);
                    sb.AppendLine("OutputScanResults: " + outputScanResults);
                    sb.AppendLine();

                    if (startupMissingScanMissingLines.Count > 0)
                    {
                        sb.AppendLine("Missing (despawned) entities:");
                        foreach (var line in startupMissingScanMissingLines) sb.AppendLine("- " + line);
                        sb.AppendLine();
                    }

                    if (startupMissingScanRestoredLines.Count > 0)
                    {
                        sb.AppendLine("Restored entities:");
                        foreach (var line in startupMissingScanRestoredLines) sb.AppendLine("- " + line);
                        sb.AppendLine();
                    }

                    if (startupMissingScanMissingLines.Count == 0 && startupMissingScanRestoredLines.Count == 0)
                    {
                        sb.AppendLine("No missing entities detected.");
                    }

                    File.WriteAllText(startupMissingScanLogPath, sb.ToString());
                }
            }
            catch (Exception e)
            {
                sapi?.Logger?.Warning("[EntityGuard] Failed writing startup scan log: {0}", e);
            }

            sapi?.Logger?.Notification(
                "[EntityGuard] Startup spawn insurance scan complete: checked {0} claims, missing {1}, restored {2}. Log: {3}",
                startupMissingScanTotal,
                startupMissingScanMissing,
                startupMissingScanRestored,
                outputScanResults ? (startupMissingScanLogPath ?? "(none)") : "(disabled)"
            );

            if (!silenceStartupScan)
            {
                if (outputScanResults)
                {
                    Broadcast(string.Format(
                        "Entity Guard saw {0} despawned entities and restored {1}. See admin log for details.",
                        startupMissingScanMissing,
                        startupMissingScanRestored
                    ));
                }
                else
                {
                    // Quiet mode: no log file and no mention of logs in chat.
                    if (startupMissingScanRestored > 0)
                    {
                        Broadcast(string.Format(
                            "Entity Guard restored {0} despawned entities.",
                            startupMissingScanRestored
                        ));
                    }
                }
            }

            // After the one-time scan, either re-enable the normal lazy missing scan,
            // or keep it disabled if startup-only mode is enabled.
            if (!onlyCheckMissingAtStartup)
            {
                missingCursor = 0;
                missingScanEnabled = true;
            }
            else
            {
                missingScanEnabled = false;
            }
        }

        string MakeStartupScanLogPath(DateTime startedAt)
        {
            try
            {
                string dir = GetScanLogDir();
                string file = "scan-" + startedAt.ToString("yyyy-MM-dd_HH-mm-ss") + ".log";
                return Path.Combine(dir, file);
            }
            catch
            {
                return null;
            }
        }

        string GetScanLogDir()
        {
            return GetWorldModDataDir(ScanLogSubfolder);
        }


        string FormatMissingSummary(ClaimRecord rec)
        {
            if (rec == null) return "(null)";
            string ownerName = GetOwnerNameForUid(rec.OwnerUid) ?? rec.OwnerUid ?? "?";
            string name = rec.LastKnownName ?? rec.EntityCode ?? rec.EgGuid;
            string code = rec.EntityCode ?? "?";

            return string.Format(
                "{0} [{1}] owner={2} claimPos=({3:0.0},{4:0.0},{5:0.0}) dim={6} lastId={7} guid={8}",
                name,
                code,
                ownerName,
                rec.SavedX,
                rec.SavedY,
                rec.SavedZ,
                rec.Dimension,
                rec.LastKnownEntityId,
                rec.EgGuid
            );
        }

        string FormatRestoredSummary(ClaimRecord rec)
        {
            if (rec == null) return "(null)";
            string ownerName = GetOwnerNameForUid(rec.OwnerUid) ?? rec.OwnerUid ?? "?";
            string name = rec.LastKnownName ?? rec.EntityCode ?? rec.EgGuid;
            string code = rec.EntityCode ?? "?";

            return string.Format(
                "{0} [{1}] owner={2} pos=({3:0.0},{4:0.0},{5:0.0}) dim={6} newId={7}",
                name,
                code,
                ownerName,
                rec.SavedX,
                rec.SavedY,
                rec.SavedZ,
                rec.Dimension,
                rec.LastKnownEntityId
            );
        }

        void AutosaveTick()
        {
            PersistIfDue();
        }

        void OrphanCleanupTick()
        {
            if (sapi == null) return;
            var world = sapi.World;
            var loaded = world?.LoadedEntities;
            if (loaded == null || loaded.Count == 0) return;

            int checkedCount = 0;
            int maxCheck = 200; // throttle

            foreach (var kv in loaded)
            {
                if (checkedCount++ >= maxCheck) break;

                var ent = kv.Value;
                if (ent?.WatchedAttributes == null) continue;

                string guid = null;
                try { guid = ent.WatchedAttributes.GetString(AttrGuid, null); } catch { }
                if (string.IsNullOrEmpty(guid)) continue;

                // If no claim record exists, clear attributes so the entity can be claimed/despawn normally.
                if (recordsByGuid.ContainsKey(guid)) continue;

                try
                {
                    ent.WatchedAttributes.RemoveAttribute(AttrOwnerUid);
                    ent.WatchedAttributes.RemoveAttribute(AttrGuid);
                    if (ent is EntityAgent agent) agent.AllowDespawn = true;
                }
                catch { }
            }
        }

        void SnapshotEntity(Entity ent, ClaimRecord rec)
        {
            if (ent == null || rec == null) return;

            // Don't overwrite snapshots after the entity has died.
            // This keeps Spawn using the last-known alive snapshot.
            if (rec.MarkedDead) return;
            if (!ent.Alive) return;

            try
            {
                // Capture exact entity state using engine serialization.
                using (var ms = new MemoryStream())
                using (var bw = new BinaryWriter(ms))
                {
                    ent.ToBytes(bw, forClient: false);
                    rec.Snapshot = ms.ToArray();
                }

                rec.EntityCode = GetEntityCodeForMatch(ent) ?? rec.EntityCode;
                rec.LastKnownName = SafeEntityName(ent) ?? rec.LastKnownName;
                rec.LastKnownEntityId = ent.EntityId;
                // NOTE: Claim location (SavedX/Y/Z/Dimension) is set only when the player uses the deed.
                // We intentionally do NOT update it during periodic snapshots, so teleports/spawns don't move the claim.
                rec.LastSnapshotMs = sapi.World.ElapsedMilliseconds;
                rec.LastSeenMs = rec.LastSnapshotMs;

                // Wall-clock timestamps are used to compare SaveGame vs crash journal.
                long nowUtc = UtcNowMs();
                rec.LastSnapshotUtcMs = Math.Max(rec.LastSnapshotUtcMs, nowUtc);
                rec.LastModifiedUtcMs = Math.Max(rec.LastModifiedUtcMs, nowUtc);

                // Crash-safe persistence: write snapshot bytes immediately and update claims index.
                JournalWriteSnapshot(rec);
                JournalPersistIfDue(force: false);

                PersistIfDue(); // lightweight throttle inside
            }
            catch (Exception e)
            {
                sapi.Logger.Warning("[EntityGuard] Snapshot failed for {0}: {1}", rec.EgGuid, e);
            }
        }

        void OnEntityDespawn(Entity entity, EntityDespawnData data)
        {
            if (entity == null) return;

            // Ignore intentional removals (e.g., EntityGuard admin Spawn replacing a live instance).
            if (ignoreDespawnEntityIds.Remove(entity.EntityId)) return;

            string guid = null;
            try { guid = entity.WatchedAttributes.GetString(AttrGuid, null); } catch { }
            if (string.IsNullOrEmpty(guid)) return;

            if (!recordsByGuid.TryGetValue(guid, out var rec) || rec == null) return;

            // If it died, don't auto-respawn. (Players/admins can manually spawn a clone via UI.)
            if (data != null && data.Reason == EnumDespawnReason.Death) return;
            if (rec.MarkedDead) return;

            long now = sapi.World.ElapsedMilliseconds;

            // Record the despawn/removal moment so missing scan can apply a grace window.
            // This prevents EntityGuard from fighting admin tools that briefly despawn and then re-create the same entity.
            recentDespawnMsByGuid[guid] = now;

            // Keep the grace window tight so natural despawns are restored quickly.
            // Some admin panels/mods report a replacement as "Removed" or provide null despawn data.
            // For those cases, give a slightly longer window to allow the replacement instance to appear.
            int baseGrace = GetDespawnGraceMs();
            int grace = baseGrace;
            try
            {
                if (data == null) grace = Math.Max(grace, 8_000);
                else if (data.Reason == EnumDespawnReason.Removed) grace = Math.Max(grace, 8_000);
            }
            catch { /* ignore */ }

            if (grace > baseGrace) extendedDespawnGraceUntilMsByGuid[guid] = now + grace;
            else extendedDespawnGraceUntilMsByGuid.Remove(guid);

            // Within the grace window, try multiple re-associations by guid. Some admin tools take a few seconds
            // to despawn + spawn a replacement instance (especially cross-dimension).
            int[] delays = new int[] { 250, 750, 1500, 3000, 6000, 8000 };
            foreach (int delay in delays)
            {
                if (delay > grace) continue;

                sapi.Event.RegisterCallback(_ =>
                {
                    var ent = FindLoadedEntityByGuid(guid);
                    if (ent != null)
                    {
                        rec.LastKnownEntityId = ent.EntityId;
                        rec.LastSeenMs = sapi.World.ElapsedMilliseconds;
                        recentDespawnMsByGuid.Remove(guid);
                        extendedDespawnGraceUntilMsByGuid.Remove(guid);
                    }
                }, delay);
            }
        }

        void OnEntityDeath(Entity entity, DamageSource source)
        {
            if (entity == null) return;

            string guid = entity.WatchedAttributes.GetString(AttrGuid, null);
            if (string.IsNullOrEmpty(guid)) return;

            if (!recordsByGuid.TryGetValue(guid, out var rec) || rec == null) return;

            // Mark dead so we do not auto-respawn on "missing".
            rec.MarkedDead = true;
            rec.LastModifiedUtcMs = Math.Max(rec.LastModifiedUtcMs, UtcNowMs());
            JournalPersistIfDue(force: true);
            PersistSoon();
        }

        bool RespawnFromSnapshot(ClaimRecord rec, bool silent)
        {
            if (rec == null || rec.Snapshot == null || rec.Snapshot.Length == 0) return false;

            NormalizeClaimRecordPosition(rec);

            try
            {
                var entExisting = sapi.World.GetEntityById(rec.LastKnownEntityId);
                if (entExisting != null)
                {
                    // Teleport it back to last saved position (teleporting != despawn).

                    entExisting.TeleportTo((int)rec.SavedX, (int)rec.SavedY, (int)rec.SavedZ);
                    if (entExisting is EntityAgent a) a.AllowDespawn = false;
                    if (!silent) NotifyOwner(rec.OwnerUid, "Entity found: teleported to its last saved position.");
                    return true;
                }

                return SpawnFromSnapshot(rec, silent);
            }
            catch (Exception e)
            {
                sapi.Logger.Warning("[EntityGuard] Respawn failed for {0}: {1}", rec.EgGuid, e);
                if (!silent) NotifyOwner(rec.OwnerUid, "Respawn failed (see server log).");
                return false;
            }
        }

        /// <summary>
        /// Spawns a brand-new entity from the stored snapshot bytes.
        /// This ignores any currently loaded entity state and should not be used for 'teleport'.
        /// </summary>
        bool SpawnFromSnapshot(ClaimRecord rec, bool silent, double? overrideX = null, double? overrideY = null, double? overrideZ = null, int? overrideDimension = null)
        {
            if (rec == null || rec.Snapshot == null || rec.Snapshot.Length == 0) return false;

            NormalizeClaimRecordPosition(rec);

            if (string.IsNullOrEmpty(rec.EntityCode))
            {
                if (!silent) NotifyOwner(rec.OwnerUid, "Cannot spawn: missing entity code.");
                return false;
            }

            var props = sapi.World.GetEntityType(new AssetLocation(rec.EntityCode));
            if (props == null)
            {
                if (!silent) NotifyOwner(rec.OwnerUid, "Cannot spawn: entity type not found: " + rec.EntityCode);
                return false;
            }

            try
            {
                var newEnt = sapi.World.ClassRegistry.CreateEntity(props);
                using (var ms = new MemoryStream(rec.Snapshot))
                using (var br = new BinaryReader(ms))
                {
                    // FromBytes(reader, isSync) loads the entity from savegame bytes.
                    newEnt.FromBytes(br, isSync: false);
                }

                // Enforce identity + ownership attributes (snapshot should already have them, but be safe).
                newEnt.WatchedAttributes.SetString(AttrGuid, rec.EgGuid);
                newEnt.WatchedAttributes.SetString(AttrOwnerUid, rec.OwnerUid);

                // Restore position explicitly (even if snapshot contains it). For admin "spawn here",
                // we spawn at the admin's current position without changing the stored claim position.
                double x = overrideX ?? rec.SavedX;
                double y = overrideY ?? rec.SavedY;
                double z = overrideZ ?? rec.SavedZ;
                int dim = overrideDimension ?? rec.Dimension;

                newEnt.ServerPos.SetPos(x, y, z);
                newEnt.Pos.SetPos(x, y, z);
                TrySetEntityDimension(newEnt, dim);

                sapi.World.SpawnEntity(newEnt);

                rec.LastKnownEntityId = newEnt.EntityId;
                rec.LastSeenMs = sapi.World.ElapsedMilliseconds;

                if (newEnt is EntityAgent agent) agent.AllowDespawn = false;

                PersistSoon();

                if (!silent) NotifyOwner(rec.OwnerUid, "Spawned the saved copy at its saved position.");
                return true;
            }
            catch (Exception e)
            {
                sapi.Logger.Warning("[EntityGuard] Spawn failed for {0}: {1}", rec?.EgGuid, e);
                if (!silent && rec != null) NotifyOwner(rec.OwnerUid, "Spawn failed (see server log).");
                return false;
            }
        }

        /// <summary>
        /// Manual Spawn: despawns any currently loaded instance and spawns the stored snapshot copy.
        /// This is the behavior players expect from the Spawn button.
        /// </summary>
        void ForceRespawnFromSnapshot(ClaimRecord rec, bool silent, double? overrideX = null, double? overrideY = null, double? overrideZ = null, int? overrideDimension = null)
        {
            if (rec == null || rec.Snapshot == null || rec.Snapshot.Length == 0) return;

            var entExisting = sapi.World.GetEntityById(rec.LastKnownEntityId);
            if (entExisting != null)
            {
                ignoreDespawnEntityIds.Add(entExisting.EntityId);
                entExisting.Die(EnumDespawnReason.Removed);

                // Spawn on a short delay so the world has finished removing the old instance.
                sapi.Event.RegisterCallback(_ => SpawnFromSnapshot(rec, silent, overrideX, overrideY, overrideZ, overrideDimension), 10);
                return;
            }

            SpawnFromSnapshot(rec, silent, overrideX, overrideY, overrideZ, overrideDimension);
        }

        // -----------------------
        // Network (server handlers)
        // -----------------------
        void OnListRequest(IServerPlayer fromPlayer, EgListRequest packet)
        {
            if (fromPlayer == null) return;

            if (!IsAllowedEgUser(fromPlayer))
            {
                serverChannel.SendPacket(new EgListResponse { Entries = new List<EgEntry>() }, fromPlayer);
                return;
            }

            var list = new List<EgEntry>();
            if (guidsByOwner.TryGetValue(fromPlayer.PlayerUID, out var set))
            {
                foreach (var guid in set)
                {
                    if (!recordsByGuid.TryGetValue(guid, out var rec) || rec == null) continue;
                    NormalizeClaimRecordPosition(rec);
                    var ent = sapi.World.GetEntityById(rec.LastKnownEntityId);

                    var notes = ResolveNotesForRecord(rec, fromPlayer.PlayerName);

                    list.Add(new EgEntry
                    {
                        EgGuid = rec.EgGuid,
                        EntityCode = rec.EntityCode,
                        DisplayName = ent != null ? SafeEntityName(ent) : rec.LastKnownName,
                        // For the "My entities" list, the owner is always the requesting player.
                        // Populate these so client UI can consistently show "name, species, owner".
                        OwnerUid = fromPlayer.PlayerUID,
                        OwnerName = fromPlayer.PlayerName,
                        NoteName = notes?.Name ?? rec.NoteName,
                        NoteAppearance = notes?.Appearance ?? rec.NoteAppearance,
                        NoteWearing = notes?.Wearing ?? rec.NoteWearing,
                        SavedX = rec.SavedX,
                        SavedY = rec.SavedY,
                        SavedZ = rec.SavedZ,
                        IsPresent = ent != null,
                        MarkedDead = rec.MarkedDead,
                        LastSnapshotAgeSeconds = Math.Max(0, (sapi.World.ElapsedMilliseconds - rec.LastSnapshotMs) / 1000.0)
                    });
                }
            }

            // Stable ordering for nicer dropdowns.
            list.Sort((a, b) =>
            {
                int c = string.Compare(a.NoteName ?? "", b.NoteName ?? "", StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
                return string.Compare(a.DisplayName ?? "", b.DisplayName ?? "", StringComparison.OrdinalIgnoreCase);
            });

            serverChannel.SendPacket(new EgListResponse { Entries = list }, fromPlayer);
        }

        void OnSpawnRequest(IServerPlayer fromPlayer, EgSpawnRequest packet)
        {
            if (fromPlayer == null || packet == null || string.IsNullOrEmpty(packet.EgGuid)) return;

            if (!IsAllowedEgUser(fromPlayer))
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Not permitted." }, fromPlayer);
                return;
            }

            if (!recordsByGuid.TryGetValue(packet.EgGuid, out var rec) || rec == null)
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Unknown entity (no record found)." }, fromPlayer);
                return;
            }

            if (!string.Equals(rec.OwnerUid, fromPlayer.PlayerUID, StringComparison.Ordinal))
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "You do not own this entity." }, fromPlayer);
                return;
            }

            // Manual spawn always allowed, even if marked dead.
            rec.MarkedDead = false;

            // Spawn button: always use the stored snapshot copy, even if a live instance exists.
            ForceRespawnFromSnapshot(rec, silent: false);
            serverChannel.SendPacket(new EgActionResponse { Success = true, Message = "Spawned the saved copy." }, fromPlayer);
        }

        void OnTeleportRequest(IServerPlayer fromPlayer, EgTeleportRequest packet)
        {
            if (fromPlayer == null || packet == null || string.IsNullOrEmpty(packet.EgGuid)) return;

            if (!IsAllowedEgUser(fromPlayer))
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Not permitted." }, fromPlayer);
                return;
            }

            if (!recordsByGuid.TryGetValue(packet.EgGuid, out var rec) || rec == null)
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Unknown entity (no record found)." }, fromPlayer);
                return;
            }

            if (!string.Equals(rec.OwnerUid, fromPlayer.PlayerUID, StringComparison.Ordinal))
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "You do not own this entity." }, fromPlayer);
                return;
            }

            var entExisting = sapi.World.GetEntityById(rec.LastKnownEntityId);
            if (entExisting == null)
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Entity is not currently loaded/present." }, fromPlayer);
                return;
            }

            NormalizeClaimRecordPosition(rec);

            entExisting.TeleportTo((int)rec.SavedX, (int)rec.SavedY, (int)rec.SavedZ);
            if (entExisting is EntityAgent a) a.AllowDespawn = false;
            serverChannel.SendPacket(new EgActionResponse { Success = true, Message = "Teleported live entity to its saved position." }, fromPlayer);
        }

        void OnUnclaimRequest(IServerPlayer fromPlayer, EgUnclaimRequest packet)
        {
            if (fromPlayer == null || packet == null || string.IsNullOrEmpty(packet.EgGuid)) return;

            if (!IsAllowedEgUser(fromPlayer))
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Not permitted." }, fromPlayer);
                return;
            }

            if (!recordsByGuid.TryGetValue(packet.EgGuid, out var rec) || rec == null)
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Unknown entity (no record found)." }, fromPlayer);
                return;
            }

            if (!string.Equals(rec.OwnerUid, fromPlayer.PlayerUID, StringComparison.Ordinal))
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "You do not own this entity." }, fromPlayer);
                return;
            }

            // If entity is still loaded, clear attributes + allow despawn.
            var ent = sapi.World.GetEntityById(rec.LastKnownEntityId);
            if (ent != null)
            {
                ent.WatchedAttributes.RemoveAttribute(AttrOwnerUid);
                ent.WatchedAttributes.RemoveAttribute(AttrGuid);
                if (ent is EntityAgent agent) agent.AllowDespawn = true;
            }

            recordsByGuid.Remove(packet.EgGuid);
            RemoveOwnerMapping(fromPlayer.PlayerUID, packet.EgGuid);
            snapshotOrder.Remove(packet.EgGuid);

            // Clear any pending despawn-grace tracking for this guid.
            recentDespawnMsByGuid.Remove(packet.EgGuid);
            extendedDespawnGraceUntilMsByGuid.Remove(packet.EgGuid);

            // Remove crash journal files for this claim.
            JournalRemove(rec);

            // Also remove any stored ModData notes for this claim.
            RemovePlayerNotes(fromPlayer.PlayerUID, fromPlayer.PlayerName, packet.EgGuid);

            // Safety: ensure indexes are consistent after removal.
            RebuildIndexesFromRecords();

            PersistSoon();
            serverChannel.SendPacket(new EgActionResponse { Success = true, Message = "Unclaimed." }, fromPlayer);
        }

        void OnClaimInfoSubmit(IServerPlayer fromPlayer, EgClaimInfoSubmit packet)
        {
            if (fromPlayer == null || packet == null || string.IsNullOrEmpty(packet.EgGuid)) return;

            if (!IsAllowedEgUser(fromPlayer))
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Not permitted." }, fromPlayer);
                return;
            }

            if (!recordsByGuid.TryGetValue(packet.EgGuid, out var rec) || rec == null)
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Not found." }, fromPlayer);
                return;
            }

            // Only the owner can edit notes for their claim.
            if (!string.Equals(rec.OwnerUid, fromPlayer.PlayerUID))
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Not permitted." }, fromPlayer);
                return;
            }

            string noteName = SanitizeNote(packet.NoteName);
            string noteAppearance = SanitizeNote(packet.NoteAppearance);
            string noteWearing = SanitizeNote(packet.NoteWearing);

            if (noteName.Length > 100 || noteAppearance.Length > 100 || noteWearing.Length > 100)
            {
                serverChannel.SendPacket(new EgActionResponse
                {
                    Success = false,
                    Message = Lang.Get("entityguard:chat-entityguard-info-too-long")
                }, fromPlayer);
                return;
            }

            rec.NoteName = noteName;
            rec.NoteAppearance = noteAppearance;
            rec.NoteWearing = noteWearing;

            rec.LastModifiedUtcMs = Math.Max(rec.LastModifiedUtcMs, UtcNowMs());
            JournalPersistIfDue(force: false);

            // Mirror player-entered notes into ModData/EntityGuard/<PlayerName>.json.
            // GUIDs remain the internal reference; the UI shows the player-entered label.
            SetOrRemovePlayerNotes(rec.OwnerUid, fromPlayer.PlayerName, rec.EgGuid, noteName, noteAppearance, noteWearing);

            PersistSoon();
            serverChannel.SendPacket(new EgActionResponse
            {
                Success = true,
                Message = Lang.Get("entityguard:chat-entityguard-info-saved")
            }, fromPlayer);
        }

        static string SanitizeNote(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
            return s.Trim();
        }

        void OnAdminIndexRequest(IServerPlayer fromPlayer, EgAdminIndexRequest packet)
        {
            if (fromPlayer == null) return;

            bool isAdmin = IsAllowedEgUser(fromPlayer);
            if (!isAdmin)
            {
                serverChannel.SendPacket(new EgAdminIndexResponse(), fromPlayer);
                return;
            }

            // Build a minimal index for the admin UI:
            // - distinct owners (uid + display name + count)
            // - distinct entity codes (species)
            var ownersByUid = new Dictionary<string, EgAdminOwnerInfo>();
            var speciesSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var rec in recordsByGuid.Values)
            {
                if (rec == null) continue;

                if (!string.IsNullOrEmpty(rec.EntityCode))
                {
                    speciesSet.Add(rec.EntityCode);
                }

                string uid = rec.OwnerUid ?? "";
                if (uid.Length == 0) uid = "(unknown)";

                if (!ownersByUid.TryGetValue(uid, out var info))
                {
                    string ownerName = uid;
                    try
                    {
                        var owner = sapi.World.PlayerByUid(uid) as IServerPlayer;
                        if (owner != null) ownerName = owner.PlayerName;
                    }
                    catch { }

                    info = new EgAdminOwnerInfo { OwnerUid = uid, OwnerName = ownerName, ClaimCount = 0 };
                    ownersByUid[uid] = info;
                }

                info.ClaimCount++;
            }

            var resp = new EgAdminIndexResponse();
            resp.Owners = ownersByUid.Values
                .OrderBy(o => o.OwnerName ?? "", StringComparer.OrdinalIgnoreCase)
                .ToList();

            resp.Species = speciesSet
                .OrderBy(code => code ?? "", StringComparer.OrdinalIgnoreCase)
                .ToList();

            serverChannel.SendPacket(resp, fromPlayer);
        }

        void OnAdminQueryRequest(IServerPlayer fromPlayer, EgAdminQueryRequest packet)
        {
            if (fromPlayer == null) return;

            bool isAdmin = IsAllowedEgUser(fromPlayer);
            if (!isAdmin)
            {
                serverChannel.SendPacket(new EgAdminListResponse { Entries = new List<EgEntry>() }, fromPlayer);
                return;
            }

            string ownerUidFilter = packet?.OwnerUid ?? "";
            string speciesFilter = packet?.EntityCode ?? "";

            bool filterOwner = !string.IsNullOrWhiteSpace(ownerUidFilter);
            bool filterSpecies = !string.IsNullOrWhiteSpace(speciesFilter);

            var list = new List<EgEntry>();

            foreach (var rec in recordsByGuid.Values)
            {
                if (rec == null) continue;

                if (filterOwner && !string.Equals(rec.OwnerUid ?? "", ownerUidFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (filterSpecies && !string.Equals(rec.EntityCode ?? "", speciesFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var ent = sapi.World.GetEntityById(rec.LastKnownEntityId);

                string ownerName = rec.OwnerUid;
                try
                {
                    var owner = sapi.World.PlayerByUid(rec.OwnerUid) as IServerPlayer;
                    if (owner != null) ownerName = owner.PlayerName;
                }
                catch { }

                var notes = ResolveNotesForRecord(rec, ownerName);

                list.Add(new EgEntry
                {
                    EgGuid = rec.EgGuid,
                    EntityCode = rec.EntityCode,
                    DisplayName = ent != null ? SafeEntityName(ent) : rec.LastKnownName,
                    NoteName = notes?.Name ?? rec.NoteName,
                    NoteAppearance = notes?.Appearance ?? rec.NoteAppearance,
                    NoteWearing = notes?.Wearing ?? rec.NoteWearing,
                    SavedX = rec.SavedX,
                    SavedY = rec.SavedY,
                    SavedZ = rec.SavedZ,
                    IsPresent = ent != null,
                    MarkedDead = rec.MarkedDead,
                    LastSnapshotAgeSeconds = Math.Max(0, (sapi.World.ElapsedMilliseconds - rec.LastSnapshotMs) / 1000.0),
                    OwnerUid = rec.OwnerUid,
                    OwnerName = ownerName
                });
            }

            list.Sort((a, b) =>
            {
                int c = string.Compare(a.OwnerName ?? "", b.OwnerName ?? "", StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
                c = string.Compare(a.EntityCode ?? "", b.EntityCode ?? "", StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
                return string.Compare(a.DisplayName ?? "", b.DisplayName ?? "", StringComparison.OrdinalIgnoreCase);
            });

            serverChannel.SendPacket(new EgAdminListResponse { Entries = list }, fromPlayer);
        }






        void OnAdminListRequest(IServerPlayer fromPlayer, EgAdminListRequest packet)
        {
            if (fromPlayer == null) return;

            bool isAdmin = IsAllowedEgUser(fromPlayer);
            if (!isAdmin)
            {
                serverChannel.SendPacket(new EgAdminListResponse { Entries = new List<EgEntry>() }, fromPlayer);
                return;
            }

            var list = new List<EgEntry>(recordsByGuid.Count);
            foreach (var rec in recordsByGuid.Values)
            {
                if (rec == null) continue;
                NormalizeClaimRecordPosition(rec);
                var ent = sapi.World.GetEntityById(rec.LastKnownEntityId);

                string ownerName = rec.OwnerUid;
                try
                {
                    var owner = sapi.World.PlayerByUid(rec.OwnerUid) as IServerPlayer;
                    if (owner != null) ownerName = owner.PlayerName;
                }
                catch { }

                var notes = ResolveNotesForRecord(rec, ownerName);

                list.Add(new EgEntry
                {
                    EgGuid = rec.EgGuid,
                    EntityCode = rec.EntityCode,
                    DisplayName = ent != null ? SafeEntityName(ent) : rec.LastKnownName,
                    NoteName = notes?.Name ?? rec.NoteName,
                    NoteAppearance = notes?.Appearance ?? rec.NoteAppearance,
                    NoteWearing = notes?.Wearing ?? rec.NoteWearing,
                    SavedX = rec.SavedX,
                    SavedY = rec.SavedY,
                    SavedZ = rec.SavedZ,
                    IsPresent = ent != null,
                    MarkedDead = rec.MarkedDead,
                    LastSnapshotAgeSeconds = Math.Max(0, (sapi.World.ElapsedMilliseconds - rec.LastSnapshotMs) / 1000.0),
                    OwnerUid = rec.OwnerUid,
                    OwnerName = ownerName
                });
            }

            list.Sort((a, b) =>
            {
                int c = string.Compare(a.OwnerName ?? "", b.OwnerName ?? "", StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
                return string.Compare(a.DisplayName ?? "", b.DisplayName ?? "", StringComparison.OrdinalIgnoreCase);
            });

            serverChannel.SendPacket(new EgAdminListResponse { Entries = list }, fromPlayer);
        }

        void OnAdminSpawnRequest(IServerPlayer fromPlayer, EgAdminSpawnRequest packet)
        {
            if (fromPlayer == null || packet == null || string.IsNullOrEmpty(packet.EgGuid)) return;

            bool isAdmin = IsAllowedEgUser(fromPlayer);
            if (!isAdmin)
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Admin privileges required." }, fromPlayer);
                return;
            }

            if (!recordsByGuid.TryGetValue(packet.EgGuid, out var rec) || rec == null)
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Unknown entity (no record found)." }, fromPlayer);
                return;
            }

            rec.MarkedDead = false;

            if (packet.ToAdmin)
            {
                var p = fromPlayer.Entity?.ServerPos;
                if (p == null)
                {
                    serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Cannot spawn here: admin entity position not available." }, fromPlayer);
                    return;
                }

                // Spawn at admin position WITHOUT changing the stored claim location.
                // Silent: admin receives a direct response; we don't want to spam/mislead the owner chat.
                ForceRespawnFromSnapshot(rec, silent: true, overrideX: p.X, overrideY: p.Y, overrideZ: p.Z, overrideDimension: GetEntityDimension(fromPlayer.Entity));
                serverChannel.SendPacket(new EgActionResponse { Success = true, Message = "Admin spawned the saved copy at your position." }, fromPlayer);
                return;
            }

            // Silent: admin receives a direct response; we don't want to spam/mislead the owner chat.
            ForceRespawnFromSnapshot(rec, silent: true);
            serverChannel.SendPacket(new EgActionResponse { Success = true, Message = "Admin spawned the saved copy at its saved position." }, fromPlayer);
        }

        void OnAdminTeleportRequest(IServerPlayer fromPlayer, EgAdminTeleportRequest packet)
        {
            if (fromPlayer == null || packet == null || string.IsNullOrEmpty(packet.EgGuid)) return;

            bool isAdmin = IsAllowedEgUser(fromPlayer);
            if (!isAdmin)
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Admin privileges required." }, fromPlayer);
                return;
            }

            if (!recordsByGuid.TryGetValue(packet.EgGuid, out var rec) || rec == null)
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Unknown entity (no record found)." }, fromPlayer);
                return;
            }

            var entExisting = sapi.World.GetEntityById(rec.LastKnownEntityId);
            if (entExisting == null)
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Entity is not currently loaded/present." }, fromPlayer);
                return;
            }

            if (packet.ToAdmin)
            {
                var p = fromPlayer.Entity?.ServerPos;
                if (p == null)
                {
                    serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Cannot teleport: admin entity position not available." }, fromPlayer);
                    return;
                }

                entExisting.TeleportTo((int)p.X, (int)p.Y, (int)p.Z);
                if (entExisting is EntityAgent aHere) aHere.AllowDespawn = false;

                // IMPORTANT: Do not modify the stored claim/respawn position for the entity.
                serverChannel.SendPacket(new EgActionResponse { Success = true, Message = "Teleported the live entity to your position." }, fromPlayer);
                return;
            }

            NormalizeClaimRecordPosition(rec);

            entExisting.TeleportTo((int)rec.SavedX, (int)rec.SavedY, (int)rec.SavedZ);
            if (entExisting is EntityAgent a) a.AllowDespawn = false;
            serverChannel.SendPacket(new EgActionResponse { Success = true, Message = "Admin teleported the live entity to its saved position." }, fromPlayer);
        }

        void OnAdminUnclaimRequest(IServerPlayer fromPlayer, EgAdminUnclaimRequest packet)
        {
            if (fromPlayer == null || packet == null || string.IsNullOrEmpty(packet.EgGuid)) return;

            bool isAdmin = IsAllowedEgUser(fromPlayer);
            if (!isAdmin)
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Admin privileges required." }, fromPlayer);
                return;
            }

            if (!recordsByGuid.TryGetValue(packet.EgGuid, out var rec) || rec == null)
            {
                serverChannel.SendPacket(new EgActionResponse { Success = false, Message = "Unknown entity (no record found)." }, fromPlayer);
                return;
            }

            // If entity is still loaded, clear attributes + allow despawn so it can be re-claimed by anyone.
            Entity ent = null;
            try
            {
                ent = sapi.World.GetEntityById(rec.LastKnownEntityId);
                if (ent != null)
                {
                    string guidOnEnt = ent.WatchedAttributes?.GetString(AttrGuid, null);
                    if (!string.Equals(guidOnEnt, rec.EgGuid, StringComparison.Ordinal))
                    {
                        ent = null;
                    }
                }

                // Fallback: scan loaded entities for matching guid (rare but can happen if entity id changed since last snapshot).
                if (ent == null)
                {
                    var loaded = sapi.World.LoadedEntities;
                    if (loaded != null)
                    {
                        foreach (var kv in loaded)
                        {
                            var e = kv.Value;
                            if (e?.WatchedAttributes == null) continue;
                            string g = e.WatchedAttributes.GetString(AttrGuid, null);
                            if (string.Equals(g, rec.EgGuid, StringComparison.Ordinal))
                            {
                                ent = e;
                                break;
                            }
                        }
                    }
                }
            }
            catch { /* ignore */ }

            if (ent != null)
            {
                try
                {
                    ent.WatchedAttributes.RemoveAttribute(AttrOwnerUid);
                    ent.WatchedAttributes.RemoveAttribute(AttrGuid);
                    if (ent is EntityAgent agent) agent.AllowDespawn = true;
                }
                catch { }
            }

            // Remove record and all mappings/notes.
            recordsByGuid.Remove(packet.EgGuid);
            RemoveOwnerMapping(rec.OwnerUid, packet.EgGuid);
            snapshotOrder.Remove(packet.EgGuid);
            RemovePlayerNotes(rec.OwnerUid, null, packet.EgGuid);

            // Clear any pending despawn-grace tracking for this guid.
            recentDespawnMsByGuid.Remove(packet.EgGuid);
            extendedDespawnGraceUntilMsByGuid.Remove(packet.EgGuid);

            // Remove crash journal files for this claim.
            JournalRemove(rec);

            // Safety: ensure indexes are consistent after removal.
            RebuildIndexesFromRecords();

            PersistSoon();

            serverChannel.SendPacket(new EgActionResponse { Success = true, Message = "Force unclaimed. This entity can be claimed again." }, fromPlayer);
        }



        void OnClientAdminListResponse(EgAdminListResponse packet)
        {
            if (dialog == null) return;
            dialog.SetAdminEntries(packet?.Entries ?? new List<EgEntry>());
        }


        void OnClientOpenGui(EgOpenGui packet)
        {
            var dlg = GetOrCreateDialog();
            if (!dlg.IsOpened()) dlg.TryOpen();
            dlg.RequestRefresh();
        }

        void OnClientClaimInfoOpen(EgClaimInfoOpen packet)
        {
            if (packet == null) return;

            var dlg = GetOrCreateClaimInfoDialog();
            dlg.SetData(packet);
            if (!dlg.IsOpened()) dlg.TryOpen();
        }



        // -----------------------
        // Network (client handlers)
        // -----------------------
        void OnClientListResponse(EgListResponse packet)
        {
            if (dialog == null) return;
            dialog.SetEntries(packet?.Entries ?? new List<EgEntry>());
        }

        void OnClientAdminIndexResponse(EgAdminIndexResponse packet)
        {
            if (packet == null) return;

            var dlg = GetOrCreateDialog();
            dlg.SetAdminIndex(packet);
        }

        void OnClientActionResponse(EgActionResponse packet)
        {
            if (dialog == null || packet == null) return;
            dialog.ShowServerMessage(packet.Message, packet.Success);
        }

        // -----------------------
        // Persistence
        // -----------------------
        void LoadFromSources()
        {
            // Merge from:
            //  - SaveGame (normal persistence)
            //  - ModData journal (crash-safe persistence)
            // Use whichever record is newer.
            var save = LoadSaveGameDataRaw();
            var journal = LoadJournalDataRaw();

            recordsByGuid.Clear();
            guidsByOwner.Clear();
            snapshotOrder.Clear();

            // Build merged set of GUIDs.
            var allGuids = new HashSet<string>(StringComparer.Ordinal);
            if (save?.Records != null)
            {
                foreach (var r in save.Records) if (r != null && !string.IsNullOrEmpty(r.EgGuid)) allGuids.Add(r.EgGuid);
            }
            if (journal?.Records != null)
            {
                foreach (var r in journal.Records) if (r != null && !string.IsNullOrEmpty(r.EgGuid)) allGuids.Add(r.EgGuid);
            }

            foreach (var guid in allGuids)
            {
                ClaimRecord a = save?.Records?.FirstOrDefault(r => r != null && string.Equals(r.EgGuid, guid, StringComparison.Ordinal));
                ClaimRecord b = journal?.Records?.FirstOrDefault(r => r != null && string.Equals(r.EgGuid, guid, StringComparison.Ordinal));

                var chosen = ChooseNewerRecord(
                    a, save?.SavedUtcMs ?? 0,
                    b, journal?.SavedUtcMs ?? 0
                );

                if (chosen != null) NormalizeClaimRecordPosition(chosen);

                if (chosen == null || string.IsNullOrEmpty(chosen.EgGuid) || string.IsNullOrEmpty(chosen.OwnerUid)) continue;
                recordsByGuid[chosen.EgGuid] = chosen;
                AddOwnerMapping(chosen.OwnerUid, chosen.EgGuid);
                snapshotOrder.Add(chosen.EgGuid);
            }

            // After merge, make sure the crash journal reflects the chosen state.
            // This also creates per-world folders on first run.
            foreach (var rec in recordsByGuid.Values)
            {
                JournalWriteSnapshot(rec);
            }
            JournalPersistIfDue(force: true);
        }

        void EnforceWhitelistAfterLoad()
        {
            try
            {
                if (config == null) return;
                if (!config.UseEntityClaimWhitelist) return; // opt-in

                var wl = config.EntityClaimWhitelist;
                // When whitelist is enabled, an empty list means "deny all".
                // "*" means "allow all".
                if (wl != null && wl.Any(p => !string.IsNullOrWhiteSpace(p) && p.Trim() == "*")) return; // allow all

                var toRemove = new List<ClaimRecord>();
                foreach (var rec in recordsByGuid.Values)
                {
                    if (rec == null) continue;

                    // Try to determine entity code. Prefer record, but fall back to loaded entity.
                    string code = rec.EntityCode;
                    if (string.IsNullOrEmpty(code))
                    {
                        var ent = TryFindLoadedEntityForRecord(rec);
                        code = GetEntityCodeForMatch(ent);
                    }

                    if (!IsCodeWhitelisted(code, out _))
                    {
                        toRemove.Add(rec);
                    }
                }

                if (toRemove.Count == 0) return;

                int removed = 0;
                foreach (var rec in toRemove)
                {
                    if (rec == null || string.IsNullOrEmpty(rec.EgGuid)) continue;

                    // Clear attributes on loaded entity (if present).
                    var ent = TryFindLoadedEntityForRecord(rec);
                    if (ent != null)
                    {
                        try
                        {
                            ent.WatchedAttributes.RemoveAttribute(AttrOwnerUid);
                            ent.WatchedAttributes.RemoveAttribute(AttrGuid);
                            if (ent is EntityAgent agent) agent.AllowDespawn = true;
                        }
                        catch { }
                    }

                    // Remove record + notes + journal
                    recordsByGuid.Remove(rec.EgGuid);
                    RemoveOwnerMapping(rec.OwnerUid, rec.EgGuid);
                    snapshotOrder.Remove(rec.EgGuid);
                    RemovePlayerNotes(rec.OwnerUid, null, rec.EgGuid);
                    JournalRemove(rec);
                    removed++;
                }

                if (removed > 0)
                {
                    // Safety: ensure indexes are consistent after bulk removals.
                    RebuildIndexesFromRecords();
                    PersistSoon();
                    sapi?.Logger?.Notification("[EntityGuard] Whitelist enforced: removed {0} claims not on whitelist.", removed);
                }
            }
            catch (Exception e)
            {
                sapi?.Logger?.Warning("[EntityGuard] Whitelist enforcement failed (non-fatal): {0}", e);
            }
        }

        bool IsCodeWhitelisted(string code, out string matchedPattern)
        {
            matchedPattern = null;
            if (config == null) return true;
            if (!config.UseEntityClaimWhitelist) return true;

            var list = config.EntityClaimWhitelist;
            if (list == null || list.Count == 0) return false; // when enabled, empty means deny all
            if (string.IsNullOrEmpty(code)) return false;

            string hay = code.ToLowerInvariant();
            // If list includes "*", PatternListMatches will return true.
            return PatternListMatches(hay, list, treatStarAsMatchAll: true, out matchedPattern);
        }

        Entity TryFindLoadedEntityForRecord(ClaimRecord rec)
        {
            if (rec == null || sapi?.World == null) return null;

            try
            {
                // First try the last known entity id
                if (rec.LastKnownEntityId != 0)
                {
                    var ent = sapi.World.GetEntityById(rec.LastKnownEntityId);
                    if (ent != null)
                    {
                        string guidOnEnt = ent.WatchedAttributes?.GetString(AttrGuid, null);
                        if (string.Equals(guidOnEnt, rec.EgGuid, StringComparison.Ordinal)) return ent;
                    }
                }

                // Fallback: scan loaded entities for matching guid
                var loaded = sapi.World.LoadedEntities;
                if (loaded != null)
                {
                    foreach (var kv in loaded)
                    {
                        var e = kv.Value;
                        if (e?.WatchedAttributes == null) continue;
                        string g = e.WatchedAttributes.GetString(AttrGuid, null);
                        if (string.Equals(g, rec.EgGuid, StringComparison.Ordinal)) return e;
                    }
                }
            }
            catch { }

            return null;
        }

        EntityGuardSaveData LoadSaveGameDataRaw()
        {
            try
            {
                byte[] data = sapi.WorldManager?.SaveGame?.GetData(SaveKey);
                if (data == null || data.Length == 0) return null;
                var saved = SerializerUtil.Deserialize<EntityGuardSaveData>(data);
                return saved;
            }
            catch (Exception e)
            {
                sapi.Logger.Warning("[EntityGuard] Failed loading SaveGame data: {0}", e);
                return null;
            }
        }

        EntityGuardSaveData LoadJournalDataRaw()
        {
            try
            {
                string claimsPath = GetClaimsBinPath();
                if (string.IsNullOrEmpty(claimsPath) || !File.Exists(claimsPath)) return null;

                byte[] bytes = File.ReadAllBytes(claimsPath);
                if (bytes == null || bytes.Length == 0) return null;

                var saved = SerializerUtil.Deserialize<EntityGuardSaveData>(bytes);
                if (saved?.Records == null) return saved;

                // Hydrate snapshots from per-entity files.
                foreach (var rec in saved.Records)
                {
                    if (rec == null || string.IsNullOrEmpty(rec.EgGuid)) continue;
                    string snapPath = GetSnapshotBinPath(rec.EgGuid);
                    if (string.IsNullOrEmpty(snapPath) || !File.Exists(snapPath)) continue;

                    try
                    {
                        rec.Snapshot = File.ReadAllBytes(snapPath);
                        long snapUtc = GetFileLastWriteUtcMs(snapPath);
                        if (snapUtc > 0) rec.LastSnapshotUtcMs = Math.Max(rec.LastSnapshotUtcMs, snapUtc);
                    }
                    catch { }
                }

                return saved;
            }
            catch (Exception e)
            {
                sapi.Logger.Warning("[EntityGuard] Failed loading crash journal: {0}", e);
                return null;
            }
        }

        static ClaimRecord ChooseNewerRecord(ClaimRecord a, long aContainerUtcMs, ClaimRecord b, long bContainerUtcMs)
        {
            if (a == null) return b;
            if (b == null) return a;

            long aUtc = a.LastModifiedUtcMs > 0 ? a.LastModifiedUtcMs : aContainerUtcMs;
            long bUtc = b.LastModifiedUtcMs > 0 ? b.LastModifiedUtcMs : bContainerUtcMs;

            if (aUtc != 0 || bUtc != 0)
            {
                if (aUtc > bUtc) return a;
                if (bUtc > aUtc) return b;
            }

            // Tie-breakers:
            // 1) Prefer the record that actually has a snapshot.
            bool aHasSnap = a.Snapshot != null && a.Snapshot.Length > 0;
            bool bHasSnap = b.Snapshot != null && b.Snapshot.Length > 0;
            if (aHasSnap && !bHasSnap) return a;
            if (bHasSnap && !aHasSnap) return b;

            // 2) Prefer the record whose snapshot file/save seems newer.
            long aSnapUtc = a.LastSnapshotUtcMs;
            long bSnapUtc = b.LastSnapshotUtcMs;
            if (aSnapUtc > bSnapUtc) return a;
            if (bSnapUtc > aSnapUtc) return b;

            // 3) Default to crash journal (b) to maximize crash resiliency.
            return b;
        }

        void PersistSoon()
        {
            // mark dirty; actual save is throttled
            lastPersistMs = 0;
            PersistIfDue(force: false);
        }

        void PersistIfDue(bool force = false)
        {
            if (sapi == null) return;
            long now = sapi.World.ElapsedMilliseconds;

            // Throttle to reduce disk churn
            if (!force && lastPersistMs != 0 && now - lastPersistMs < 10_000) return;

            try
            {
                foreach (var r in recordsByGuid.Values) NormalizeClaimRecordPosition(r);

                var saved = new EntityGuardSaveData
                {
                    Records = recordsByGuid.Values.ToList(),
                    SavedUtcMs = UtcNowMs()
                };

                byte[] data = SerializerUtil.Serialize(saved);
                sapi.WorldManager.SaveGame.StoreData(SaveKey, data);
                lastPersistMs = now;
            }
            catch (Exception e)
            {
                sapi.Logger.Warning("[EntityGuard] Failed saving SaveGame data: {0}", e);
            }
        }

        // -----------------------
        // Player notes persistence (ModData)
        // -----------------------
        string GetPlayerNotesDir()
        {
            // Per-world: ModData/EntityGuard/<WorldFolder>/PlayerNotes/
            // Includes one-way migration from legacy layouts.
            string dir = GetWorldModDataDir(PlayerNotesSubfolder);

            // Old legacy layout: ModData/EntityGuard/*.json (per-player)
            // New: ModData/EntityGuard/<WorldFolder>/PlayerNotes/*.json
            TryMigrateLegacyPlayerNotes(dir);

            return dir;
        }


        void TryMigrateLegacyPlayerNotes(string newDir)
        {
            try
            {
                if (string.IsNullOrEmpty(newDir)) return;
                string sentinel = Path.Combine(newDir, "_migrated-from-legacy.txt");
                if (File.Exists(sentinel)) return;

                string legacyDir = Path.Combine(GamePaths.DataPath, "ModData", ModDataRootFolder);
                if (!Directory.Exists(legacyDir))
                {
                    File.WriteAllText(sentinel, "No legacy notes folder found.");
                    return;
                }

                Directory.CreateDirectory(newDir);

                int copied = 0;
                foreach (var file in Directory.EnumerateFiles(legacyDir, "*.json"))
                {
                    try
                    {
                        string name = Path.GetFileName(file);
                        string dest = Path.Combine(newDir, name);
                        if (!File.Exists(dest))
                        {
                            File.Copy(file, dest);
                            copied++;
                        }
                    }
                    catch { }
                }

                File.WriteAllText(sentinel, $"Copied {copied} legacy note files into per-world folder. Legacy files were left in place.");
            }
            catch { }
        }

        static string SanitizeFilename(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "unknown";
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                s = s.Replace(c, '_');
            }
            s = s.Trim();
            if (s.Length == 0) return "unknown";
            return s;
        }

        string GetOwnerNameForUid(string ownerUid)
        {
            if (string.IsNullOrEmpty(ownerUid) || sapi == null) return null;
            try
            {
                var owner = sapi.World.PlayerByUid(ownerUid) as IServerPlayer;
                return owner?.PlayerName;
            }
            catch
            {
                return null;
            }
        }

        string FindOrChooseNotesFilePath(string ownerUid, string ownerName)
        {
            if (string.IsNullOrEmpty(ownerUid)) return null;

            if (notesFilePathByOwnerUid.TryGetValue(ownerUid, out var cached) && !string.IsNullOrEmpty(cached))
            {
                return cached;
            }

            string dir = GetPlayerNotesDir();

            string nameCandidate = !string.IsNullOrWhiteSpace(ownerName)
                ? Path.Combine(dir, SanitizeFilename(ownerName) + ".json")
                : null;

            string uidCandidate = Path.Combine(dir, SanitizeFilename(ownerUid) + ".json");

            // Prefer <PlayerName>.json when present.
            if (!string.IsNullOrEmpty(nameCandidate) && File.Exists(nameCandidate))
            {
                notesFilePathByOwnerUid[ownerUid] = nameCandidate;
                return nameCandidate;
            }

            // Fall back to <PlayerUid>.json
            if (File.Exists(uidCandidate))
            {
                notesFilePathByOwnerUid[ownerUid] = uidCandidate;
                return uidCandidate;
            }

            // Last resort: scan existing files for a matching PlayerUid.
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
                {
                    try
                    {
                        string json = File.ReadAllText(file);
                        if (string.IsNullOrWhiteSpace(json)) continue;

                        var data = JsonSerializer.Deserialize<PlayerClaimNotesData>(json, PlayerNotesJsonOptions);
                        if (data != null && string.Equals(data.PlayerUid, ownerUid, StringComparison.Ordinal))
                        {
                            notesFilePathByOwnerUid[ownerUid] = file;
                            return file;
                        }
                    }
                    catch { }
                }
            }
            catch { }

            // File doesn't exist yet; choose a target path.
            string chosen = !string.IsNullOrEmpty(nameCandidate) ? nameCandidate : uidCandidate;
            notesFilePathByOwnerUid[ownerUid] = chosen;
            return chosen;
        }

        PlayerClaimNotesData GetOrLoadPlayerNotes(string ownerUid, string ownerName = null)
        {
            if (string.IsNullOrEmpty(ownerUid)) return null;

            if (notesByOwnerUid.TryGetValue(ownerUid, out var cached) && cached != null)
            {
                // Keep name fresh for convenience.
                if (!string.IsNullOrWhiteSpace(ownerName)) cached.PlayerName = ownerName;
                return cached;
            }

            ownerName = ownerName ?? GetOwnerNameForUid(ownerUid);
            string path = FindOrChooseNotesFilePath(ownerUid, ownerName);

            PlayerClaimNotesData data = null;
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    string json = File.ReadAllText(path);
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        data = JsonSerializer.Deserialize<PlayerClaimNotesData>(json, PlayerNotesJsonOptions);
                    }
                }
            }
            catch { }

            if (data == null)
            {
                data = new PlayerClaimNotesData();
            }

            data.PlayerUid = ownerUid;
            if (!string.IsNullOrWhiteSpace(ownerName)) data.PlayerName = ownerName;
            if (data.NotesByGuid == null) data.NotesByGuid = new Dictionary<string, ClaimNotes>(StringComparer.Ordinal);

            notesByOwnerUid[ownerUid] = data;
            return data;
        }

        void SavePlayerNotes(string ownerUid)
        {
            if (string.IsNullOrEmpty(ownerUid)) return;
            if (!notesByOwnerUid.TryGetValue(ownerUid, out var data) || data == null) return;

            try
            {
                string ownerName = data.PlayerName ?? GetOwnerNameForUid(ownerUid);
                string path = FindOrChooseNotesFilePath(ownerUid, ownerName);
                if (string.IsNullOrEmpty(path)) return;

                // Ensure folder exists.
                Directory.CreateDirectory(Path.GetDirectoryName(path));

                string json = JsonSerializer.Serialize(data, PlayerNotesJsonOptions);
                File.WriteAllText(path, json);
            }
            catch (Exception e)
            {
                sapi?.Logger?.Warning("[EntityGuard] Failed saving player notes for {0}: {1}", ownerUid, e.Message);
            }
        }

        ClaimNotes ResolveNotesForRecord(ClaimRecord rec, string ownerName = null)
        {
            if (rec == null) return null;

            bool hasAny =
                !string.IsNullOrWhiteSpace(rec.NoteName) ||
                !string.IsNullOrWhiteSpace(rec.NoteAppearance) ||
                !string.IsNullOrWhiteSpace(rec.NoteWearing);

            if (hasAny)
            {
                return new ClaimNotes
                {
                    Name = rec.NoteName,
                    Appearance = rec.NoteAppearance,
                    Wearing = rec.NoteWearing
                };
            }

            var data = GetOrLoadPlayerNotes(rec.OwnerUid, ownerName);
            if (data?.NotesByGuid != null && data.NotesByGuid.TryGetValue(rec.EgGuid, out var notes))
            {
                return notes;
            }

            return null;
        }

        void SetOrRemovePlayerNotes(string ownerUid, string ownerName, string egGuid, string noteName, string noteAppearance, string noteWearing)
        {
            if (string.IsNullOrEmpty(ownerUid) || string.IsNullOrEmpty(egGuid)) return;

            bool empty =
                string.IsNullOrWhiteSpace(noteName) &&
                string.IsNullOrWhiteSpace(noteAppearance) &&
                string.IsNullOrWhiteSpace(noteWearing);

            var data = GetOrLoadPlayerNotes(ownerUid, ownerName);
            if (data == null) return;

            if (empty)
            {
                if (data.NotesByGuid.Remove(egGuid)) SavePlayerNotes(ownerUid);
                return;
            }

            data.NotesByGuid[egGuid] = new ClaimNotes
            {
                Name = noteName ?? "",
                Appearance = noteAppearance ?? "",
                Wearing = noteWearing ?? ""
            };

            SavePlayerNotes(ownerUid);
        }

        void RemovePlayerNotes(string ownerUid, string ownerName, string egGuid)
        {
            SetOrRemovePlayerNotes(ownerUid, ownerName, egGuid, "", "", "");
        }

        void MigrateNotesToModData()
        {
            try
            {
                if (recordsByGuid == null || recordsByGuid.Count == 0) return;

                // Group by owner to keep file IO minimal.
                var dirtyOwners = new HashSet<string>(StringComparer.Ordinal);
                foreach (var rec in recordsByGuid.Values)
                {
                    if (rec == null || string.IsNullOrEmpty(rec.OwnerUid) || string.IsNullOrEmpty(rec.EgGuid)) continue;

                    bool hasAny =
                        !string.IsNullOrWhiteSpace(rec.NoteName) ||
                        !string.IsNullOrWhiteSpace(rec.NoteAppearance) ||
                        !string.IsNullOrWhiteSpace(rec.NoteWearing);

                    if (!hasAny) continue;

                    string ownerName = GetOwnerNameForUid(rec.OwnerUid);
                    var data = GetOrLoadPlayerNotes(rec.OwnerUid, ownerName);
                    if (data == null) continue;

                    if (data.NotesByGuid == null) data.NotesByGuid = new Dictionary<string, ClaimNotes>(StringComparer.Ordinal);

                    if (!data.NotesByGuid.ContainsKey(rec.EgGuid))
                    {
                        data.NotesByGuid[rec.EgGuid] = new ClaimNotes
                        {
                            Name = rec.NoteName ?? "",
                            Appearance = rec.NoteAppearance ?? "",
                            Wearing = rec.NoteWearing ?? ""
                        };

                        dirtyOwners.Add(rec.OwnerUid);
                    }
                }

                foreach (var ownerUid in dirtyOwners)
                {
                    SavePlayerNotes(ownerUid);
                }
            }
            catch { }
        }

        string GetNotWhitelistedMessage(string code)
        {
            // Prefer localization, but fall back to a clear English sentence if the lang key isn't present.
            string msg = null;
            try
            {
                msg = Lang.Get("entityguard:chat-entityguard-not-whitelisted", code);
            }
            catch { }

            if (string.IsNullOrWhiteSpace(msg) || msg.Contains("chat-entityguard-not-whitelisted"))
            {
                msg = $"This entity type is not on this server's whitelist. ({code})";
            }

            return msg;
        }

        /// <summary>
        /// Send a notification to a player (used by the deed and internal claim logic).
        /// Public so the deed can always provide feedback even when the action is rejected early.
        /// </summary>
        public void NotifyPlayer(IServerPlayer player, string message)
        {
            Notify(player, message);
        }

        void Notify(IServerPlayer player, string message)
        {
            player?.SendMessage(MessageGroupId, message, EnumChatType.Notification);
        }

        void Broadcast(string message)
        {
            if (sapi == null) return;
            if (string.IsNullOrWhiteSpace(message)) return;

            try
            {
                var players = sapi.World?.AllOnlinePlayers;
                if (players == null) return;

                foreach (var plr in players)
                {
                    (plr as IServerPlayer)?.SendMessage(MessageGroupId, message, EnumChatType.Notification);
                }
            }
            catch { }
        }

        void NotifyOwner(string ownerUid, string message)
        {
            if (string.IsNullOrEmpty(ownerUid)) return;
            var plr = sapi.World.PlayerByUid(ownerUid) as IServerPlayer;
            if (plr != null) Notify(plr, message);
        }

        static string SafeEntityName(Entity ent)
        {
            try
            {
                return ent?.GetName() ?? ent?.Code?.ToShortString();
            }
            catch
            {
                return ent?.Code?.ToShortString();
            }
        }

        static int GetEntityDimension(Entity ent)
        {
            try
            {
                return ent?.Pos?.Dimension ?? 0;
            }
            catch { return 0; }
        }

        static void TrySetEntityDimension(Entity ent, int dimension)
        {
            if (ent == null) return;
            try
            {
                ent.Pos.Dimension = dimension;
                ent.ServerPos.Dimension = dimension;
            }
            catch
            {
                // If Dimension doesn't exist in this build, ignore.
            }
        }
    }

    [ProtoContract]
    public class EntityGuardSaveData
    {
        [ProtoMember(1)]
        public List<ClaimRecord> Records { get; set; } = new List<ClaimRecord>();

        // Wall-clock timestamp (UTC, milliseconds) of when this container was written.
        // Used to compare SaveGame vs crash journal when per-record timestamps are missing.
        [ProtoMember(2)]
        public long SavedUtcMs { get; set; }
    }

    [ProtoContract]
    public class ClaimRecord
    {
        [ProtoMember(1)] public string EgGuid { get; set; }
        [ProtoMember(2)] public string OwnerUid { get; set; }
        [ProtoMember(3)] public string EntityCode { get; set; }
        [ProtoMember(4)] public string LastKnownName { get; set; }
        [ProtoMember(5)] public long LastKnownEntityId { get; set; }

        [ProtoMember(6)] public double SavedX { get; set; }
        [ProtoMember(7)] public double SavedY { get; set; }
        [ProtoMember(8)] public double SavedZ { get; set; }
        [ProtoMember(9)] public int Dimension { get; set; }

        [ProtoMember(10)] public byte[] Snapshot { get; set; }

        [ProtoMember(11)] public long LastSnapshotMs { get; set; }
        [ProtoMember(12)] public long LastSeenMs { get; set; }
        [ProtoMember(13)] public bool MarkedDead { get; set; }

        // Optional user-provided notes (<= 100 chars each)
        [ProtoMember(14)] public string NoteName { get; set; }
        [ProtoMember(15)] public string NoteAppearance { get; set; }
        [ProtoMember(16)] public string NoteWearing { get; set; }

        // Wall-clock (UTC) timestamps so we can merge across different persistence sources.
        [ProtoMember(17)] public long LastSnapshotUtcMs { get; set; }
        [ProtoMember(18)] public long LastModifiedUtcMs { get; set; }

        // Immutable claim-anchor position (set by deed on first claim and never changed unless unclaimed + claimed again).
        // SavedX/Y/Z remain for backward compatibility and UI display, but are normalized from ClaimX/Y/Z on load and before use.
        [ProtoMember(19)] public double ClaimX { get; set; }
        [ProtoMember(20)] public double ClaimY { get; set; }
        [ProtoMember(21)] public double ClaimZ { get; set; }
        [ProtoMember(22)] public int ClaimDimension { get; set; }
        [ProtoMember(23)] public bool ClaimPosSet { get; set; }
    }
}
