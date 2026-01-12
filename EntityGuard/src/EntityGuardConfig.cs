using System.Collections.Generic;

namespace EntityGuard.src
{
    /// <summary>
    /// Server-side configuration for EntityGuard.
    /// Saved to VintagestoryData/ModConfig/entityguard.json
    /// </summary>
    public class EntityGuardConfig
    {
        /// <summary>
        /// Usernames (or player UIDs) that may use /eg and EntityGuard's admin features.
        /// Comparison is case-insensitive.
        /// </summary>
        public List<string> AllowedUsers = new List<string>();


/// <summary>
/// A list of heuristic patterns that prevent specific entity types from being claimed.
/// Patterns are compared case-insensitively against the entity code (e.g. "game:drifter", "draconis:wyrm").
///
/// Matching rules:
/// - If the pattern contains '*' or '?', it is treated as a glob (wildcards).
///   Examples: "draconis:*", "*:projectile*", "game:drifter*"
/// - Otherwise, it is treated as a simple substring match.
///   Example: "draconis" will match any code containing "draconis" (e.g. "draconis:...").
/// </summary>
public List<string> EntityClaimBlacklist = new List<string>
{
    "shiver",
    "locust",
    "bell",
    "bowtorn",
    "drifter",
    "eidolon",
    "boss",
    "butterfly",
    "smoke",
    "arrow",
    "projectile",
    "bottle",
    "fire"
};


        /// <summary>
        /// If true, EntityGuard will enforce <see cref="EntityClaimWhitelist"/> and only allow claiming
        /// entity types that match one of its patterns.
        ///
        /// If false (default), the whitelist is ignored and claims are controlled only by the blacklist
        /// and the per-user/per-server limits.
        /// </summary>
        public bool UseEntityClaimWhitelist = false;


        /// <summary>
        /// Optional allow-list for claimable entity types.
        ///
        /// Matching rules are the same as <see cref="EntityClaimBlacklist"/>:
        /// - If the pattern contains '*' or '?', it is treated as a glob (wildcards).
        /// - Otherwise it is treated as a simple substring match.
        ///
        /// Rules (when <see cref="UseEntityClaimWhitelist"/> is true):
        /// - If this list contains "*", all entities are allowed (subject to blacklist).
        /// - If this list is empty or null, nothing is allowed (deny all).
        /// - Otherwise, only entities matching at least one whitelist pattern can be claimed.
        /// </summary>
        public List<string> EntityClaimWhitelist = new List<string>();


        /// <summary>
        /// Maximum number of entities each player may have protected at once.
        /// Set to 0 or less for unlimited.
        /// </summary>

        // NOTE: Defaults below intentionally match the "user-facing" example config.

        public int ProtectedPerUserMax = 50;

        /// <summary>
        /// Maximum number of claimed entities across the whole server.
        /// Set to 0 or less for unlimited.
        /// </summary>
        public int MaxClaimsPerServer = 5000;

        /// <summary>
        /// Minimum time (per entity) between snapshot backups, in milliseconds.
        /// Larger values reduce disk/CPU churn.
        /// </summary>
        public int SnapshotIntervalMs = 180_000; // 3 minutes

        /// <summary>
        /// If true, the "missing/despawn" scan runs only once after server startup.
        /// If false, the scan runs continuously.
        /// </summary>
        public bool OnlyCheckMissingatStartup = false;


        /// <summary>
        /// If true, do not broadcast startup scan messages to chat (scan still runs).
        /// </summary>
        public bool SilenceStartupScan = false;

        /// <summary>
        /// If true, write a detailed spawn insurance scan log to ModData/EntityGuard/Scan log (dated).
        /// If false, no scan log file is written; chat will only report how many entities were restored (if any).
        /// </summary>
        public bool OutputScanResults = true;

        /// <summary>
        /// Startup scan: how long to wait after the server is alive before beginning the one-time scan.
        /// Defaults to 60 seconds.
        /// </summary>
        public int StartupMissingScanDelayMs = 60_000;

        /// <summary>
        /// Startup scan: tick interval while performing the accelerated one-time scan.
        /// Defaults to 100ms.
        /// </summary>
        public int StartupMissingScanTickMs = 100;

        /// <summary>
        /// Startup scan: how many claims to verify per accelerated tick.
        /// Defaults to 5.
        /// </summary>
        public int StartupMissingScanBatchSize = 5;

        /// <summary>
        /// How often to run a missing/despawn scan tick, in milliseconds.
        /// </summary>
        public int MissingScanTickMs = 5_000; // 5 seconds

        /// <summary>
        /// How many claims to scan per missing/despawn scan tick.
        /// </summary>
        public int MissingScanPerTick = 1;


/// <summary>
/// Grace window (milliseconds) after an entity despawns/removes before EntityGuard treats it as missing.
/// Helps avoid fighting admin teleports/spawns or mods that briefly replace the live entity instance.
/// Default: 5000ms.
/// </summary>
public int DespawnGraceMs = 5000;

    }
}
