// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

use anyhow::Result;
use clap::Parser;
use serde::Serialize;
use serde_json::json;
use sqlx::PgPool;
use sqlx::Row;
use std::collections::{HashMap, HashSet};
use std::fs;
use std::path::PathBuf;

use lancache_processor::cache_repair;
use lancache_processor::cache_utils;
use lancache_processor::cancel;
use lancache_processor::db;
use lancache_processor::progress_events;
use lancache_processor::removal_core;
use progress_events::ProgressReporter;
use removal_core::{ProgressCadence, RemovalStageKeys};

/// Steam game cache removal utility - removes all cache files for a specific game.
///
/// Unlike the other removal bins, Steam removal carries a depot-safety HEAD: cache-file
/// URL selection and the access.log purge targets it reports are both narrowed to depots
/// EXCLUSIVELY owned by the target game, so removing one game never strips another game's
/// cache slices or HIT/MISS log lines (depots are many-to-one with AppId). The host removes
/// those lines in its own locked step. The shared delete/cleanup/permission tail lives in
/// `removal_core`; this bin owns the depot head and the depot-bearing report.
#[derive(clap::Parser, Debug)]
#[command(name = "cache_steam_remove")]
#[command(about = "Removes all cache files for a specific Steam game by scanning logs")]
struct Args {
    /// Directory containing log files
    log_dir: String,

    /// Cache directory root (e.g., /cache or H:/cache)
    cache_dir: String,

    /// Game AppID to remove
    steam_app_id: u32,

    /// Path to output JSON report
    output_json: String,

    /// Path to progress JSON file
    progress_json: String,

    /// Cache-key recipe of the target datasource: "monolithic" (default) | "bare_metal"
    #[arg(long = "key-scheme", default_value = "monolithic")]
    key_scheme: String,

    /// Cache slice size in bytes, or `auto` to read it from the cache files
    #[arg(long = "slice-size", default_value = "auto")]
    slice_size: String,

    /// Emit JSON progress events to stdout
    #[arg(short, long)]
    progress: bool,

    /// Report how many cache files a removal would delete, then exit without deleting
    /// anything. The confirmation the user answers needs the number the removal will
    /// actually reach, not a detection scan's older snapshot.
    #[arg(long = "count-only")]
    count_only: bool,

    /// The datasource whose cache this run sweeps; a download of that datasource logged during the
    /// sweep keeps the files it requested.
    #[arg(long)]
    datasource: String,

    /// The host's newest log row id before this removal began; a download logged after it keeps
    /// the files it requested. A launch without it reads the newest row when the run starts.
    #[arg(long = "newest-log-entry-id")]
    newest_log_entry_id: Option<i64>,

    /// Accepted from the shared launch; this remover never deletes rows.
    #[allow(dead_code)] // clap rejects an unknown flag, and every launch passes it
    #[arg(long = "skip-db-delete")]
    skip_db_delete: bool,

    /// Operation that owns the durable cache-root receipt.
    #[arg(long = "operation-id")]
    operation_id: Option<String>,

    /// How cache slices behind an eviction hole are found: "thorough" (default) | "fast"
    #[arg(long = "removal-mode", value_enum, default_value = "thorough")]
    removal_mode: removal_core::RemovalMode,

    /// Per-datasource KEY-header index file shared across Thorough counts and removals.
    #[arg(long = "key-index")]
    key_index: Option<PathBuf>,
}

/// Steam removal stage keys (`signalr.gameRemove.*`). Only the per-file cache progress
/// key is consumed by `removal_core`; the remaining lifecycle keys are emitted directly
/// in `main` below with the same literal strings as before.
const STEAM_STAGE_KEYS: RemovalStageKeys = RemovalStageKeys {
    cache_file_progress: "signalr.gameRemove.cache.file.progress",
};

#[derive(Debug, Serialize)]
struct RemovalReport {
    steam_app_id: u32,
    game_name: String,
    cache_files_deleted: usize,
    total_bytes_freed: u64,
    empty_dirs_removed: usize,
    depot_ids: Vec<u32>,
    /// The host removes every access.log line whose URL is listed here or whose depot is in
    /// `purge_depot_ids`. A URL whose depot is already in that set is left out, because the
    /// depot match covers its lines and a big game's URL list is millions long.
    purge_urls: Vec<String>,
    purge_depot_ids: Vec<u32>,
}

/// Preserve URL provenance when a bare-metal candidate's recipe-computed key
/// could not be verified. The cache helper leaves that file untouched, so the
/// access-log and database rows must remain available for a corrected retry.
async fn get_game_name_from_db(pool: &PgPool, steam_app_id: u32) -> Result<String> {
    let row = sqlx::query(
        "SELECT DISTINCT \"GameName\" FROM \"Downloads\" WHERE \"SteamAppId\" = $1 LIMIT 1",
    )
    .bind(steam_app_id as i64)
    .fetch_optional(pool)
    .await?;

    let game_name = row
        .map(|r| r.get::<Option<String>, _>("GameName").unwrap_or_default())
        .filter(|n| !n.is_empty())
        .unwrap_or_else(|| format!("Game {}", steam_app_id));

    Ok(game_name)
}

/// Query the database for all URLs (and their depot ids) owned by this Steam game.
/// Returns: (HashMap<URL, (service_lowercase, max_bytes_served, depot_ids)>, HashMap<URL, distinct non-empty HttpRange>).
/// The depot set rides along for the final report; cache-file deletion uses only (service, url) and logged ranges in Fast mode.
async fn get_game_urls_from_db(
    pool: &PgPool,
    steam_app_id: u32,
    safe_depot_ids: &HashSet<u32>,
    datasource: &str,
) -> Result<(
    HashMap<String, (String, i64, HashSet<u32>)>,
    HashMap<String, Vec<String>>,
)> {
    eprintln!("Querying database for game URLs and depot IDs...");

    // Query 1: Mapped games - join LogEntries to SteamDepotMappings via DepotId.
    // Works for games where PicsDataService has populated SteamDepotMappings.
    //
    // DepotId is many-to-one with AppId (shared / mis-mapped depots; SteamDepotMappings has no
    // unique index on DepotId, and orphan-resolution `depotId-1/-2` can attach a depot to the
    // wrong app). A bare DepotId join therefore pulls in URLs that ANOTHER game downloaded from a
    // depot that also maps to this AppId, and `remove_cache_files` would then delete that
    // other game's cache files. Mirror the C# `safeDepotIds` idea here at the source: exclude any
    // DepotId that ALSO belongs to a different AppId so cache-file URL selection stays anchored to
    // depots EXCLUSIVELY owned by this game.
    //
    // CRITICAL: this exclusion must cover the SAME full "shared" set that `get_shared_depot_ids`
    // subtracts for the log purge — i.e. depots shared via SteamDepotMappings (AppId<>$1) AND
    // depots another game's Downloads carry (SteamAppId<>$1). Excluding only the SteamDepotMappings
    // half would let cache-file selection delete a Downloads-shared depot's files that the log
    // purge protects, so the two halves of the cross-game guard would disagree. Both NOT IN clauses
    // below keep cache-file scope == log-purge scope. (Query 3 below, the Downloads-FK path, remains
    // fully AppId-scoped and is the correct delisted-app/Aion route — it returns this game's OWN
    // urls and is intentionally NOT narrowed by the shared-depot filter. It leaves out the single
    // URLs another download still holds.)
    //
    // That exclusion is applied as the caller's already-computed safe set rather than as two NOT IN
    // subqueries. The subqueries read every mapping and every download belonging to any other app,
    // for each candidate row and on a column no index could serve, which on a full depot table left
    // the removal sitting here with nothing to report. The set is the same one the log purge uses,
    // so cache-file scope and log-purge scope still cannot drift: they are now literally one value.
    let safe_depots: Vec<i64> = safe_depot_ids.iter().map(|id| *id as i64).collect();
    let rows = sqlx::query(
        "SELECT DISTINCT le.\"Service\", le.\"Url\", le.\"DepotId\", le.\"BytesServed\", le.\"HttpRange\"
         FROM \"LogEntries\" le
         INNER JOIN \"SteamDepotMappings\" sdm ON le.\"DepotId\" = sdm.\"DepotId\"
         WHERE sdm.\"AppId\" = $1 AND le.\"Url\" IS NOT NULL
           AND le.\"DepotId\" = ANY($2)",
    )
    .bind(steam_app_id as i64)
    .bind(&safe_depots)
    .fetch_all(pool)
    .await?;

    // Build service_urls map just like the detector does
    let mut service_urls: HashMap<String, HashMap<String, (i64, HashSet<u32>)>> = HashMap::new();
    let mut range_sets: HashMap<String, HashSet<String>> = HashMap::new();

    for row in rows {
        let service: String = row.get("Service");
        let url: String = row.get("Url");
        let depot_id_opt: Option<i64> = row.get("DepotId");
        let bytes_served: i64 = row.get("BytesServed");
        let http_range: Option<String> = row.get("HttpRange");

        if let Some(range) = http_range
            .as_deref()
            .map(str::trim)
            .filter(|value| !value.is_empty() && *value != "-")
        {
            range_sets
                .entry(url.clone())
                .or_default()
                .insert(range.to_string());
        }

        // Lowercase service name to match cache file format (same as detector)
        let service_lower = service.to_lowercase();

        let url_map = service_urls.entry(service_lower.clone()).or_default();

        let entry = url_map
            .entry(url.clone())
            .or_insert_with(|| (0, HashSet::new()));

        // Track max bytes
        entry.0 = entry.0.max(bytes_served);

        // Track depot ID if present
        if let Some(depot_id) = depot_id_opt {
            entry.1.insert(depot_id as u32);
        }
    }

    // Query 3: Downloads-FK join - catches delisted apps (e.g., Aion AppID 373680 / depot 373681)
    // where SteamDepotMappings has no row but Downloads.SteamAppId is set correctly.
    // Mirrors GameCacheDetectionService.ResolveUnknownGamesInCacheAsync (C# line 1033/1086).
    // Uses Option A (DownloadId FK) - no .sqlx offline cache present, DownloadId FK is populated
    // by the log processor for all ingest paths; runtime sqlx::query() used throughout this crate.
    //
    // Steam can give a depot to another game after this one downloaded it. A request whose cache file
    // another download in the swept datasource uses is left out, so the file stays; in a depot only
    // this game has, Query 1 has already returned its URLs.
    let downloads_fk_rows = sqlx::query(
        "SELECT DISTINCT le.\"Service\", le.\"Url\", le.\"DepotId\", le.\"BytesServed\", le.\"HttpRange\"
         FROM \"LogEntries\" le
         INNER JOIN \"Downloads\" d ON le.\"DownloadId\" = d.\"Id\"
         WHERE d.\"SteamAppId\" = $1 AND le.\"Url\" IS NOT NULL",
    )
    .bind(steam_app_id as i64)
    .fetch_all(pool)
    .await?;
    let shared = removal_core::shared_with_other_downloads(
        pool,
        "LOWER(le2.\"Service\") = ANY($1) AND d2.\"SteamAppId\"::text IS DISTINCT FROM $2",
        None,
        &steam_app_id.to_string(),
        datasource,
        &downloads_fk_rows,
    )
    .await?;

    for row in downloads_fk_rows {
        let service: String = row.get("Service");
        let url: String = row.get("Url");
        if shared.holds(&service, &url) {
            continue;
        }
        let depot_id_opt: Option<i64> = row.get("DepotId");
        let bytes_served: i64 = row.get("BytesServed");
        let http_range: Option<String> = row.get("HttpRange");
        let service_lower = service.to_lowercase();

        if let Some(range) = http_range
            .as_deref()
            .map(str::trim)
            .filter(|value| !value.is_empty() && *value != "-")
        {
            range_sets
                .entry(url.clone())
                .or_default()
                .insert(range.to_string());
        }

        let url_map = service_urls.entry(service_lower.clone()).or_default();

        let entry = url_map
            .entry(url.clone())
            .or_insert_with(|| (0, HashSet::new()));

        entry.0 = entry.0.max(bytes_served);

        if let Some(depot_id) = depot_id_opt {
            entry.1.insert(depot_id as u32);
        }
    }

    // Flatten to URL -> (service, bytes, depot_ids) format
    let mut url_data: HashMap<String, (String, i64, HashSet<u32>)> = HashMap::new();

    for (service, urls) in service_urls {
        for (url, (bytes, depot_ids)) in urls {
            url_data.insert(url, (service.clone(), bytes, depot_ids));
        }
    }

    let logged_ranges: HashMap<String, Vec<String>> = range_sets
        .into_iter()
        .map(|(url, ranges)| (url, ranges.into_iter().collect()))
        .collect();

    eprintln!(
        "  Found {} unique URLs for game AppID {}",
        url_data.len(),
        steam_app_id
    );
    Ok((url_data, logged_ranges))
}

async fn get_game_depot_ids(pool: &PgPool, steam_app_id: u32) -> Result<HashSet<u32>> {
    // Get depot IDs from SteamDepotMappings for mapped games
    let mapped_rows =
        sqlx::query("SELECT DISTINCT \"DepotId\" FROM \"SteamDepotMappings\" WHERE \"AppId\" = $1")
            .bind(steam_app_id as i64)
            .fetch_all(pool)
            .await?;

    let mut depot_ids: HashSet<u32> = mapped_rows
        .iter()
        .map(|r| r.get::<i64, _>("DepotId") as u32)
        .collect();

    // Also check Downloads table for any additional depot IDs
    let download_rows = sqlx::query(
        "SELECT DISTINCT \"DepotId\" FROM \"Downloads\" WHERE \"SteamAppId\" = $1 AND \"DepotId\" IS NOT NULL"
    )
    .bind(steam_app_id as i64)
    .fetch_all(pool)
    .await?;

    for row in download_rows {
        let depot_id: i64 = row.get("DepotId");
        depot_ids.insert(depot_id as u32);
    }

    Ok(depot_ids)
}

/// Depot IDs that are NOT exclusively owned by this game — i.e. they also belong to a DIFFERENT
/// AppId, either via `SteamDepotMappings` (AppId <> $1) or via another game's `Downloads`
/// (SteamAppId <> $1). These are shared / mis-mapped depots: the access.log purge predicate matches
/// lines on `depot_id ∈ valid_depot_ids`, so feeding a shared depot id would strip the OTHER game's
/// HIT/MISS lines (cross-game data loss). Subtracting this set from `valid_depot_ids` yields the
/// "safe" depot set, mirroring the C# `safeDepotIds` partial-eviction guard but at cross-game scope.
///
/// Asked only about the depots this game claims. The caller subtracts the answer from that same set
/// (`compute_safe_depot_ids` is a difference), so a depot belonging to neither game can never change
/// the outcome, and reading every other depot in the database to discard it is pure cost. Unbounded,
/// these were two sequential scans of tables holding hundreds of thousands of rows, with `<>` on the
/// filtered column so no index applied - the removal sat at 5% for minutes with nothing to report.
async fn get_shared_depot_ids(
    pool: &PgPool,
    steam_app_id: u32,
    claimed_depot_ids: &HashSet<u32>,
) -> Result<HashSet<u32>> {
    let mut shared: HashSet<u32> = HashSet::new();

    let claimed: Vec<i64> = claimed_depot_ids.iter().map(|id| *id as i64).collect();
    if claimed.is_empty() {
        return Ok(shared);
    }

    // Depots mapped to a DIFFERENT AppId in SteamDepotMappings.
    let mapping_rows = sqlx::query(
        "SELECT DISTINCT \"DepotId\" FROM \"SteamDepotMappings\"
         WHERE \"DepotId\" = ANY($2) AND \"AppId\" <> $1",
    )
    .bind(steam_app_id as i64)
    .bind(&claimed)
    .fetch_all(pool)
    .await?;

    for row in mapping_rows {
        let depot_id: i64 = row.get("DepotId");
        shared.insert(depot_id as u32);
    }

    // Depots that another game's Downloads rows carry (SteamAppId set and != this game).
    let download_rows = sqlx::query(
        "SELECT DISTINCT \"DepotId\" FROM \"Downloads\"
         WHERE \"DepotId\" = ANY($2) AND \"SteamAppId\" IS NOT NULL AND \"SteamAppId\" <> $1",
    )
    .bind(steam_app_id as i64)
    .bind(&claimed)
    .fetch_all(pool)
    .await?;

    for row in download_rows {
        let depot_id: i64 = row.get("DepotId");
        shared.insert(depot_id as u32);
    }

    Ok(shared)
}

/// Pure set-narrowing used for the access.log purge: keep only depots EXCLUSIVELY owned by the
/// target game (present in `valid` but NOT in `shared`). Extracted so the cross-game safety logic
/// is unit-testable without a live database.
fn compute_safe_depot_ids(valid: &HashSet<u32>, shared: &HashSet<u32>) -> HashSet<u32> {
    valid.difference(shared).copied().collect()
}

#[tokio::main]
async fn main() -> Result<()> {
    cancel::install();
    let args = Args::parse();
    cache_utils::set_active_key_scheme(cache_utils::CacheKeyScheme::from_config_str(
        &args.key_scheme,
    ));

    let log_dir = PathBuf::from(&args.log_dir);
    let cache_dir = PathBuf::from(&args.cache_dir);
    let manual_slice_size =
        cache_utils::parse_slice_size_arg(&args.slice_size).map_err(anyhow::Error::msg)?;
    let steam_app_id = args.steam_app_id;
    let output_json = PathBuf::from(&args.output_json);
    let progress_path = PathBuf::from(&args.progress_json);
    let reporter = ProgressReporter::new(args.progress);

    // Whole removal routed through the single failure funnel; the permission-error abort
    // below now just `bail!`s with context instead of also hand-emitting `failed`, so
    // finish_or_exit is the ONE place this bin's failures get emitted.
    let result: Result<()> = async {
    eprintln!("Game Cache Removal");
    eprintln!("  Log directory: {}", log_dir.display());
    eprintln!("  Cache directory: {}", cache_dir.display());
    eprintln!("  Game AppID: {}", steam_app_id);

    if !log_dir.exists() {
        let msg = format!("Log directory not found: {}", log_dir.display());
        anyhow::bail!("{}", msg);
    }

    if !cache_dir.exists() {
        let msg = format!("Cache directory not found: {}", cache_dir.display());
        anyhow::bail!("{}", msg);
    }
    // A sample read error stops the removal here, before it touches anything.
    let slice_sample = cache_utils::sample_slice_sizes(&cache_dir)?;
    let slice_sizes = cache_utils::cache_slice_sizes(manual_slice_size, &slice_sample.sizes);
    let one_slice_size =
        cache_utils::cache_holds_one_slice_size(manual_slice_size, &slice_sample.sizes);

    let pool = db::create_pool().await?;

    // Get game name from database
    let game_name = get_game_name_from_db(&pool, steam_app_id).await?;
    eprintln!("Game: {}", game_name);

    // A count run must not announce itself as a removal: the whole point of the number is that
    // the user can trust what the confirmation says.
    let starting_stage_key = if args.count_only {
        "signalr.gameRemove.counting.starting"
    } else {
        "signalr.gameRemove.starting"
    };
    removal_core::write_progress(&progress_path, &reporter, "starting", starting_stage_key, json!({ "gameName": game_name, "steamAppId": steam_app_id }), 0.0, 0, 0)?;

    // Get valid depot IDs for this game from database
    removal_core::write_progress(&progress_path, &reporter, "querying_database", "signalr.gameRemove.db.querying", json!({}), 5.0, 0, 0)?;
    // Read before the shared depots, so a download logged after this id is reread during the sweep.
    let keep_set_boundary = removal_core::keep_set_boundary(&pool, args.newest_log_entry_id).await?;
    let late_holders = removal_core::late_holder_reader(&pool, &args.datasource, keep_set_boundary);
    let valid_depot_ids = get_game_depot_ids(&pool, steam_app_id).await?;
    eprintln!("Valid depot IDs for this game: {:?}", valid_depot_ids);

    // Three separate database round trips run between here and the cache sweep, and each is a
    // whole-table read on a busy install. Reported one by one because a single figure held from
    // the first to the last reads as a hang, which is exactly how this looked from the outside.
    removal_core::write_progress(&progress_path, &reporter, "querying_database", "signalr.gameRemove.db.narrowingDepots", json!({ "depots": valid_depot_ids.len() }), 6.0, 0, 0)?;

    // Narrow to depots EXCLUSIVELY owned by this game before they reach the access.log purge.
    // The log predicate (log_purge.rs) removes any line whose `depot_id ∈ valid_depot_ids`, so a
    // depot shared with another AppId (SteamDepotMappings AppId<>$1) or another game's Downloads
    // (SteamAppId<>$1) would strip THAT game's HIT/MISS lines. Subtract the shared set; the result
    // (`safe_depot_ids`) is what the report hands to the host's log purge. This mirrors the C#
    // `safeDepotIds` guard. Cache-file URL selection is narrowed separately inside
    // get_game_urls_from_db (Query 1), so deletion and the log rewrite stay in the same scope.
    //
    // Short-circuit when this game owns no depots (e.g. the delisted-app/Aion path where URL/DB
    // removal goes through Query 3): `compute_safe_depot_ids(empty, _)` is always empty, so skip
    // the two wide SteamDepotMappings/Downloads scans entirely. Mirrors the C#
    // `evictedDepotIds.Count == 0` guard.
    let safe_depot_ids: HashSet<u32> = if valid_depot_ids.is_empty() {
        HashSet::new()
    } else {
        let shared_depot_ids = get_shared_depot_ids(&pool, steam_app_id, &valid_depot_ids).await?;
        compute_safe_depot_ids(&valid_depot_ids, &shared_depot_ids)
    };
    let excluded_depot_count = valid_depot_ids.len() - safe_depot_ids.len();
    if excluded_depot_count > 0 {
        eprintln!(
            "Excluded {} depot ID(s) from log purge for game AppID {} because they also appear in other apps' mappings/downloads (cross-game safety)",
            excluded_depot_count, steam_app_id
        );
    }
    eprintln!("Safe (exclusively-owned) depot IDs for log purge: {:?}", safe_depot_ids);

    // Query database directly for URLs - much faster than scanning logs!
    removal_core::write_progress(&progress_path, &reporter, "querying_database", "signalr.gameRemove.db.collectingUrls", json!({}), 8.0, 0, 0)?;
    let (url_data, logged_ranges) = get_game_urls_from_db(&pool, steam_app_id, &safe_depot_ids, &args.datasource).await?;
    let key_index = args
        .key_index
        .as_deref()
        .map(|path| (path, args.datasource.as_str()));

    // A count run stops here. It walks the same list a removal would walk, reports how many of
    // those files exist on disk, and returns before the cache sweep and the directory cleanup
    // below are reachable. A game with no URLs reports zero rather than taking the no-URL exit,
    // so the confirmation always has a number.
    if args.count_only {
        // The same (service, bytes) projection the delete phase feeds to the shared tail; cache
        // paths are purely (service, url), and the depot set plays no part in either.
        let url_data_for_count: HashMap<(String, String), i64> = url_data
            .iter()
            .map(|(url, (service, bytes, _depots))| ((service.clone(), url.clone()), *bytes))
            .collect();
        let collection_progress = removal_core::CollectionProgress {
            progress_path: &progress_path,
            reporter: &reporter,
            stage_key: "signalr.gameRemove.counting.progress",
        };
        let cache_files_found = removal_core::count_cache_files(
            &cache_dir,
            &url_data_for_count,
            &output_json,
            &game_name,
            cache_utils::active_key_scheme(),
            &slice_sizes,
            removal_core::slice_reach(
                args.removal_mode,
                &logged_ranges,
                "signalr.gameRemove.cache.sweeping",
                one_slice_size,
                key_index,
            ),
            &collection_progress,
        )?;
        removal_core::write_progress(&progress_path, &reporter, "completed", "signalr.gameRemove.counting.complete", json!({ "files": cache_files_found, "gameName": game_name }), 100.0, cache_files_found, cache_files_found)?;
        return Ok(());
    }

    if url_data.is_empty() {
        eprintln!("No URLs found in logs for game AppID {}", steam_app_id);

        let report = RemovalReport {
            steam_app_id,
            game_name,
            cache_files_deleted: 0,
            total_bytes_freed: 0,
            empty_dirs_removed: 0,
            depot_ids: vec![],
            purge_urls: vec![],
            purge_depot_ids: vec![],
        };

        let json = serde_json::to_string_pretty(&report)?;
        fs::write(&output_json, json)?;
        eprintln!("Report saved to: {}", output_json.display());

        removal_core::write_progress(&progress_path, &reporter, "completed", "signalr.gameRemove.noUrls", json!({}), 100.0, 0, 0)?;
        return Ok(());
    }

    eprintln!("Found {} unique URLs for '{}'", url_data.len(), game_name);

    // File-probe + directory cleanup phase. The disk is the only authority on what is
    // still cached: a Downloads row flagged IsEvicted records what a past scan saw, and
    // clients re-download into the cache without clearing it, so the sweep always runs.
    let (
        deleted_files,
        bytes_freed,
        empty_dirs_removed,
        cache_permission_errors,
        verification_skips,
        undeleted_files,
        unreadable_keys,
    ) = {
        let count = url_data.len();
        removal_core::write_progress(&progress_path, &reporter, "removing_cache", "signalr.gameRemove.cache.removing", json!({ "count": count }), 10.0, 0, 0)?;
        eprintln!("\nRemoving cache files...");

        // Steam shares the parallel-delete tail with every other bin; it just feeds a
        // (service, bytes) view of its (service, bytes, depots) map and uses the Steam
        // cadence (percent-advance OR every 8th probe). The depot set rides along in the
        // report below; cache-file deletion is purely (service, url) based.
        let url_data_for_delete: HashMap<(String, String), i64> = url_data
            .iter()
            .map(|(url, (service, bytes, _depots))| ((service.clone(), url.clone()), *bytes))
            .collect();
        cache_repair::prepare_receipt(&cache_dir, args.operation_id.as_deref())?;
        let outcome = removal_core::remove_cache_files(
            &cache_dir,
            &url_data_for_delete,
            &progress_path,
            &reporter,
            &STEAM_STAGE_KEYS,
            ProgressCadence::OnPercentAdvanceOrEveryEighth,
            cache_utils::active_key_scheme(),
            &slice_sizes,
            // Reach behind eviction holes is governed by --removal-mode (Fast probes logged ranges
            // and Content-Range totals; Thorough sweeps KEY headers or reuses a datasource key index).
            removal_core::slice_reach(
                args.removal_mode,
                &logged_ranges,
                "signalr.gameRemove.cache.sweeping",
                one_slice_size,
                key_index,
            ),
            // Another app's download of a shared depot, or this game's downloaded again, can start
            // using a chunk while the sweep runs; its files stay.
            Some(&late_holders),
        )?;

        // If cancellation arrived during cache removal, finish directory cleanup of dirs
        // already collected, then exit 0.  Report/DB work is skipped — C# re-runs detection.
        if cancel::is_canceled() {
            eprintln!("Cancellation confirmed — cleaning up partial directories and exiting.");
            cache_utils::cleanup_empty_directories(&cache_dir, outcome.parent_dirs);
            return Ok(());
        }

        removal_core::write_progress(&progress_path, &reporter, "cleaning_directories", "signalr.gameRemove.dirs.cleaning", json!({}), 70.0, 0, 0)?;
        eprintln!("\nCleaning up empty directories...");
        let empty_dirs = cache_utils::cleanup_empty_directories(&cache_dir, outcome.parent_dirs);
        (
            outcome.deleted_files,
            outcome.bytes_freed,
            empty_dirs,
            outcome.permission_errors,
            outcome.verification_skips,
            outcome.undeleted_files,
            outcome.unreadable_keys,
        )
    };

    if let Err(error) = removal_core::ensure_cache_deletions_verified(
        verification_skips,
        undeleted_files,
        unreadable_keys,
    ) {
        let report = RemovalReport {
            steam_app_id,
            game_name: game_name.to_string(),
            cache_files_deleted: deleted_files,
            total_bytes_freed: bytes_freed,
            empty_dirs_removed,
            depot_ids: vec![],
            purge_urls: vec![],
            purge_depot_ids: vec![],
        };
        let json = serde_json::to_string_pretty(&report)?;
        fs::write(&output_json, json)?;
        return Err(error);
    }

    // CRITICAL: Check for permission errors before writing the success report
    if cache_permission_errors > 0 {
        let error_msg = removal_core::permission_error_message(cache_permission_errors);
        eprintln!("\n{}", error_msg);

        // Still write report but with error status
        let report = RemovalReport {
            steam_app_id,
            game_name,
            cache_files_deleted: deleted_files,
            total_bytes_freed: bytes_freed,
            empty_dirs_removed,
            depot_ids: vec![],
            purge_urls: vec![],
            purge_depot_ids: vec![],
        };
        let json = serde_json::to_string_pretty(&report)?;
        fs::write(&output_json, json)?;

        anyhow::bail!("{}", error_msg);
    }

    // Collect all depot IDs
    let mut all_depot_ids: HashSet<u32> = HashSet::new();
    for (_service, _bytes, depot_ids) in url_data.values() {
        all_depot_ids.extend(depot_ids.iter());
    }

    // A URL a download logged during the sweep requested keeps its lines for that download.
    let kept_urls: HashSet<String> = late_holders()?.into_iter().map(|(_, url)| url).collect();
    let report = RemovalReport {
        steam_app_id,
        game_name: game_name.clone(),
        cache_files_deleted: deleted_files,
        total_bytes_freed: bytes_freed,
        empty_dirs_removed,
        depot_ids: all_depot_ids.into_iter().collect(),
        purge_urls: url_data
            .iter()
            .filter(|(url, (_service, _bytes, depot_ids))| {
                depot_ids.is_disjoint(&safe_depot_ids) && !kept_urls.contains(*url)
            })
            .map(|(url, _)| url.clone())
            .collect(),
        purge_depot_ids: safe_depot_ids.into_iter().collect(),
    };

    let json = serde_json::to_string_pretty(&report)?;
    fs::write(&output_json, json)?;

    // The host's locked log step finishes the removal and owns the counted completion.
    removal_core::write_progress(&progress_path, &reporter, "completed", "signalr.gameRemove.finalizing", json!({}), 100.0, 0, 0)?;

    eprintln!("\n=== Removal Summary ===");
    eprintln!("Cache files deleted: {}", report.cache_files_deleted);
    eprintln!("Space freed: {:.2} MB", report.total_bytes_freed as f64 / 1_048_576.0);
    eprintln!("Empty directories removed: {}", report.empty_dirs_removed);
    eprintln!("Report saved to: {}", output_json.display());

    Ok(())
    }.await;
    progress_events::finish_or_exit(&reporter, "signalr.gameRemove.error.fatal", result);
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn operation_id_argument_is_optional() {
        let base = [
            "cache_steam_remove",
            "/logs",
            "/cache",
            "440",
            "report.json",
            "progress.json",
            "--datasource",
            "default",
        ];
        assert!(Args::try_parse_from(base).unwrap().operation_id.is_none());
        let mut supplied = base.to_vec();
        supplied.extend(["--operation-id", "123e4567-e89b-12d3-a456-426614174000"]);
        assert_eq!(
            Args::try_parse_from(supplied)
                .unwrap()
                .operation_id
                .as_deref(),
            Some("123e4567-e89b-12d3-a456-426614174000")
        );
    }

    fn set(items: &[u32]) -> HashSet<u32> {
        items.iter().copied().collect()
    }

    #[test]
    fn keeps_depot_owned_only_by_target_excludes_shared() {
        // Game A owns D1 (exclusive) and shares D2 with game B.
        let valid = set(&[1, 2]); // A's depots: D1, D2
        let shared = set(&[2]); // D2 also belongs to another app/game
        let safe = compute_safe_depot_ids(&valid, &shared);
        assert!(
            safe.contains(&1),
            "exclusively-owned depot D1 must be purged"
        );
        assert!(
            !safe.contains(&2),
            "shared depot D2 must be excluded from the log purge"
        );
        assert_eq!(safe.len(), 1);
    }

    #[test]
    fn no_shared_depots_keeps_all() {
        let valid = set(&[10, 11, 12]);
        let shared = HashSet::new();
        let safe = compute_safe_depot_ids(&valid, &shared);
        assert_eq!(
            safe, valid,
            "with no shared depots, all owned depots are safe"
        );
    }

    #[test]
    fn all_shared_excludes_everything() {
        let valid = set(&[5, 6]);
        let shared = set(&[5, 6, 99]); // superset is fine
        let safe = compute_safe_depot_ids(&valid, &shared);
        assert!(
            safe.is_empty(),
            "every owned depot also shared → nothing safe to purge"
        );
    }

    /// Licenses the narrowed `get_shared_depot_ids` query. It used to read every depot belonging to
    /// any other app; it now asks only about the depots this game claims. That is only sound because
    /// the caller subtracts the answer from those same depots, so a shared depot the game does not
    /// claim can never change the result. Restoring the whole-table read would pass this test too -
    /// it is here to show the narrow one is not a shortcut.
    #[test]
    fn asking_only_about_claimed_depots_gives_the_same_safe_set() {
        let valid = set(&[1, 2, 3]);
        // What the old query returned: this game's shared depot 2, plus depots of unrelated apps.
        let whole_table = set(&[2, 50, 51, 52]);
        let claimed_only: HashSet<u32> = whole_table.intersection(&valid).copied().collect();

        assert_eq!(
            compute_safe_depot_ids(&valid, &whole_table),
            compute_safe_depot_ids(&valid, &claimed_only),
            "narrowing the shared lookup to the claimed depots must not change the safe set"
        );
    }

    /// Licenses replacing the two NOT IN subqueries in `get_game_urls_from_db` with a single
    /// `DepotId = ANY(safe_depot_ids)`. A row only reaches that predicate if it passed the
    /// AppId join, so its depot is one this game claims; for those, being in the safe set is the
    /// same statement as passing both exclusions.
    #[test]
    fn the_safe_set_filter_matches_both_exclusion_subqueries() {
        let claimed = set(&[1, 2, 3, 4]);
        let shared_via_mappings = set(&[2]);
        let shared_via_downloads = set(&[3]);
        let shared: HashSet<u32> = shared_via_mappings
            .union(&shared_via_downloads)
            .copied()
            .collect();
        let safe = compute_safe_depot_ids(&claimed, &shared);

        for depot in &claimed {
            let both_subqueries_passed =
                !shared_via_mappings.contains(depot) && !shared_via_downloads.contains(depot);
            assert_eq!(
                both_subqueries_passed,
                safe.contains(depot),
                "depot {depot} must be selected by exactly one of the two forms"
            );
        }
    }

    #[test]
    fn empty_valid_is_empty_safe() {
        // Delisted-app shape: no SteamDepotMappings depots; URL/DB removal goes via Query 3.
        let valid: HashSet<u32> = HashSet::new();
        let shared = set(&[1, 2, 3]);
        let safe = compute_safe_depot_ids(&valid, &shared);
        assert!(safe.is_empty());
    }

    #[test]
    fn removal_mode_and_key_index_arguments_parse() {
        let base = [
            "cache_steam_remove",
            "/logs",
            "/cache",
            "440",
            "report.json",
            "progress.json",
            "--datasource",
            "default",
        ];
        let defaults = Args::try_parse_from(base).unwrap();
        assert_eq!(defaults.removal_mode, removal_core::RemovalMode::Thorough);
        assert!(defaults.key_index.is_none());

        let mut fast = base.to_vec();
        fast.extend(["--removal-mode", "fast", "--key-index", "/ops/index.txt"]);
        let parsed = Args::try_parse_from(fast).unwrap();
        assert_eq!(parsed.removal_mode, removal_core::RemovalMode::Fast);
        assert_eq!(
            parsed.key_index.as_deref(),
            Some(std::path::Path::new("/ops/index.txt"))
        );
    }

    #[sqlx::test(migrations = false)]
    async fn mapped_and_delisted_queries_collect_logged_ranges_for_fast_probing(pool: PgPool) {
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        sqlx::raw_sql(
            r#"
            CREATE TABLE "SteamDepotMappings" (
                "AppId" bigint NOT NULL,
                "DepotId" bigint NOT NULL
            );
            CREATE TABLE "Downloads" (
                "Id" bigint PRIMARY KEY,
                "SteamAppId" bigint
            );
            CREATE TABLE "LogEntries" (
                "Id" bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                "DownloadId" bigint REFERENCES "Downloads"("Id"),
                "Service" text NOT NULL,
                "Url" text NOT NULL,
                "DepotId" bigint,
                "BytesServed" bigint NOT NULL,
                "HttpRange" text,
                "Datasource" text NOT NULL DEFAULT 'default'
            );
            INSERT INTO "SteamDepotMappings" ("AppId", "DepotId") VALUES (440, 441);
            INSERT INTO "Downloads" ("Id", "SteamAppId") VALUES (1, 440), (2, 373680);
            INSERT INTO "LogEntries" ("DownloadId", "Service", "Url", "DepotId", "BytesServed", "HttpRange") VALUES
                (1, 'steam', '/depot/441/chunk/mapped', 441, 1048576, 'bytes=12582912-13631487'),
                (1, 'steam', '/depot/441/chunk/mapped', 441, 1048576, 'bytes=12582912-13631487'),
                (1, 'steam', '/depot/441/chunk/mapped', 441, 512, NULL),
                (2, 'steam', '/depot/373681/chunk/delisted', NULL, 1048576, 'bytes=12582912-13631487'),
                (2, 'steam', '/depot/373681/chunk/delisted', NULL, 1024, '-');
            "#,
        )
        .execute(&pool)
        .await
        .expect("create fixture tables");

        // Mapped-depot query collects HttpRange.
        let safe_depots = set(&[441]);
        let (mapped_urls, mapped_ranges) =
            get_game_urls_from_db(&pool, 440, &safe_depots, "default")
                .await
                .expect("query mapped steam urls");
        assert!(mapped_urls.contains_key("/depot/441/chunk/mapped"));
        assert_eq!(
            mapped_ranges.get("/depot/441/chunk/mapped"),
            Some(&vec!["bytes=12582912-13631487".to_string()])
        );

        // Delisted app (no SteamDepotMappings row, reached only via Downloads-FK query) gets its
        // logged range collected and probed by Fast mode behind a 9+ slice gap.
        let (delisted_urls, delisted_ranges) =
            get_game_urls_from_db(&pool, 373680, &HashSet::new(), "default")
                .await
                .expect("query delisted steam urls");
        assert!(delisted_urls.contains_key("/depot/373681/chunk/delisted"));
        assert_eq!(
            delisted_ranges.get("/depot/373681/chunk/delisted"),
            Some(&vec!["bytes=12582912-13631487".to_string()])
        );

        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let base = cache_utils::object_key_base("steam", "/depot/373681/chunk/delisted").unwrap();
        let slice_12_key = format!("{base}bytes={}-{}", 12 * one_mib, 13 * one_mib - 1);
        let slice_12_digest = cache_utils::calculate_md5_digest(&slice_12_key);
        let slice_12_path = cache_utils::cache_path_for_digest(&root, slice_12_digest);
        fs::create_dir_all(slice_12_path.parent().unwrap()).unwrap();
        fs::write(&slice_12_path, format!("KEY: {slice_12_key}\nbody")).unwrap();

        let urls_for_collect: HashMap<(String, String), i64> = delisted_urls
            .iter()
            .map(|(url, (service, bytes, _))| ((service.clone(), url.clone()), *bytes))
            .collect();
        let collected = removal_core::collect_cache_digests(
            &root,
            &urls_for_collect,
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            removal_core::slice_reach(
                removal_core::RemovalMode::Fast,
                &delisted_ranges,
                "signalr.gameRemove.cache.sweeping",
                true,
                None,
            ),
            None,
            &|_, _| {},
        )
        .unwrap();
        assert_eq!(collected.files.len(), 1);
        assert_eq!(collected.files[0].0, slice_12_digest);
    }
}
