// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

use anyhow::{Context, Result};
use clap::{Parser, ValueEnum};
use rayon::prelude::*;
use serde::Serialize;
use serde_json::json;
use std::collections::{BTreeMap, HashMap, HashSet};
use std::fs;
use std::io::{BufWriter, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering};
use std::sync::Arc;
use std::thread;
use std::time::{Duration, SystemTime};

use lancache_processor::cache_utils;
use lancache_processor::cache_structural_scanner::stable_age;
use lancache_processor::cancel;
use lancache_processor::removal_core::CacheRemovalOutcome;
use lancache_processor::service_utils;
mod cache_detect_matching;
mod cache_detect_queries;
use cache_detect_matching::{
    detect_epic_game_cache_info, detect_epic_game_cache_info_incremental,
    detect_named_game_cache_info, detect_named_game_cache_info_incremental,
    detect_service_cache_info, detect_service_cache_info_incremental, detect_steam_game_cache_info,
    detect_steam_game_cache_info_incremental, games_in_claim_order, group_epic_records,
    group_named_records, unevict_candidates_incremental, unevict_candidates_with_index,
};
use cache_detect_queries::{
    begin_claim_snapshot, query_epic_game_downloads, query_evicted_game_download_urls, query_game_downloads,
    query_named_game_downloads, query_service_downloads, unevict_downloads,
};
use lancache_processor::db;
use lancache_processor::progress_events;
use lancache_processor::progress_utils;
use progress_events::ProgressReporter;

/// What an unmapped-files run does with the cache files no game or service claims.
#[derive(Debug, Clone, Copy, PartialEq, Eq, ValueEnum)]
enum UnmappedFilesAction {
    Count,
    Remove,
}

/// Game cache detection utility - detects which games have files in the cache
#[derive(Parser, Debug)]
#[command(name = "cache_game_detect")]
#[command(about = "Detects which games have files in the cache directory")]
struct Args {
    /// Cache directory root (e.g., /cache or H:/cache)
    cache_dir: String,

    /// Path to output JSON report
    output_json: String,

    /// JSON file with array of game IDs to exclude for incremental scanning
    excluded_game_ids_json: Option<String>,

    /// Skip cache directory scan for faster incremental updates
    #[arg(long)]
    incremental: bool,

    /// Skip non-game service detection and preserve existing service rows from the caller
    #[arg(long = "skip-service-scan")]
    skip_service_scan: bool,

    /// Path to write progress JSON updates
    #[arg(long = "progress-file")]
    progress_file: Option<String>,

    /// Cache-key recipe of the target datasource: "monolithic" (default) | "bare_metal"
    #[arg(long = "key-scheme", default_value = "monolithic")]
    key_scheme: String,

    /// Cache slice size in bytes, or `auto` to read it from the cache files
    #[arg(long = "slice-size", default_value = "auto")]
    slice_size: String,

    /// Count or remove the cache files no game or service claims. Runs the full claim, so it
    /// cannot be combined with a partial scan.
    #[arg(
        long = "unmapped-files",
        value_enum,
        conflicts_with_all = ["incremental", "skip_service_scan", "excluded_game_ids_json"]
    )]
    unmapped_files: Option<UnmappedFilesAction>,

    /// Most files an unmapped-files remove run may delete
    #[arg(long = "max-files", requires = "unmapped_files")]
    max_files: Option<u64>,

    /// Most bytes an unmapped-files remove run may delete
    #[arg(long = "max-bytes", requires = "unmapped_files")]
    max_bytes: Option<u64>,

    /// Narrow an unmapped-files count or remove run to one lowercase service label
    #[arg(long = "unmapped-service", requires = "unmapped_files")]
    unmapped_service: Option<String>,

    /// Emit JSON progress events to stdout
    #[arg(short, long)]
    progress: bool,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
struct ProgressData {
    status: String,
    stage_key: String,
    context: serde_json::Value,
    #[serde(rename = "percentComplete")]
    percent_complete: f64,
    #[serde(rename = "gamesProcessed")]
    games_processed: usize,
    #[serde(rename = "totalGames")]
    total_games: usize,
    timestamp: String,
}

fn write_progress(
    progress_path: Option<&Path>,
    status: &str,
    stage_key: &str,
    context: serde_json::Value,
    percent_complete: f64,
    games_processed: usize,
    total_games: usize,
) -> Result<()> {
    if let Some(path) = progress_path {
        let progress = ProgressData {
            status: status.to_string(),
            stage_key: stage_key.to_string(),
            context,
            percent_complete,
            games_processed,
            total_games,
            timestamp: progress_utils::current_timestamp(),
        };
        progress_utils::write_progress_json(path, &progress)?;
    }
    Ok(())
}

/// How often a detection monitor writes its progress tick. Tests tick fast, so a walk over a
/// few thousand files spans several ticks.
const MONITOR_TICK: Duration = Duration::from_millis(if cfg!(test) { 2 } else { 500 });

/// A monitor thread from `spawn_progress_monitor`. Dropping it stops the thread and waits for
/// it, so an early `?` return joins too and no tick lands after the drop.
struct ProgressMonitor {
    stop: Arc<AtomicBool>,
    handle: Option<thread::JoinHandle<()>>,
}

impl Drop for ProgressMonitor {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Relaxed);
        if let Some(handle) = self.handle.take() {
            let _ = handle.join();
        }
    }
}

/// Runs `tick` every `MONITOR_TICK` on its own thread, so a long rayon stage keeps its card
/// live, until the returned monitor is dropped or the run is canceled.
fn spawn_progress_monitor(tick: impl Fn() + Send + 'static) -> ProgressMonitor {
    let stop = Arc::new(AtomicBool::new(false));
    let handle = {
        let stop = Arc::clone(&stop);
        thread::spawn(move || {
            while !stop.load(Ordering::Relaxed) && !cancel::is_canceled() {
                thread::sleep(MONITOR_TICK);
                if stop.load(Ordering::Relaxed) || cancel::is_canceled() {
                    break;
                }
                tick();
            }
        })
    };
    ProgressMonitor {
        stop,
        handle: Some(handle),
    }
}

/// Writes and emits the cache walk's running count: files seen and GB indexed so far, with the
/// exact bytes beside the rounded GB so a host that adds earlier walks rounds the sum only once.
fn write_walk_progress(
    progress_path: Option<&Path>,
    reporter: &ProgressReporter,
    files: usize,
    bytes: u64,
) {
    let context = json!({
        "filesScanned": files,
        "gbScanned": (bytes as f64 / 1_073_741_824.0 * 10.0).round() / 10.0,
        "bytesScanned": bytes,
    });
    let _ = write_progress(
        progress_path,
        "scanning",
        "signalr.gameDetect.scan.counting",
        context.clone(),
        5.0,
        0,
        0,
    );
    reporter.emit_progress(5.0, "signalr.gameDetect.scan.counting", context);
}

#[derive(Debug, Serialize)]
struct GameCacheInfo {
    steam_app_id: u32,
    game_name: String,
    /// True for a Steam depot no owning app is mapped to; `game_name` is then a placeholder.
    is_unresolved_depot: bool,
    cache_files_found: usize,
    total_size_bytes: u64,
    depot_ids: Vec<u32>,
    sample_urls: Vec<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    service: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    epic_app_id: Option<String>,
    /// The Battle.net product code of a Blizzard game; None for other stores.
    #[serde(skip_serializing_if = "Option::is_none")]
    battle_net_app_id: Option<String>,
    /// The Riot patchline of a Riot game; None for other stores.
    #[serde(skip_serializing_if = "Option::is_none")]
    riot_app_id: Option<String>,
    /// The Xbox Store product id of an Xbox game; None for other stores.
    #[serde(skip_serializing_if = "Option::is_none")]
    xbox_app_id: Option<String>,
    /// Slice sizes of the game's ranged cache files in bytes, ascending and comma separated
    /// ("1048576" or "1048576,8388608"); None when none of its files was resolved.
    #[serde(skip_serializing_if = "Option::is_none")]
    slice_sizes: Option<String>,
}

/// Stores a named game's key in the column of the store its lowercase identity service names.
fn set_store_app_id(info: &mut GameCacheInfo, service: &str, game_key: &str) {
    match service {
        s if service_utils::is_riot_service(s) => info.riot_app_id = Some(game_key.to_string()),
        "xbox" => info.xbox_app_id = Some(game_key.to_string()),
        s if service_utils::is_blizzard_service(s) => {
            info.battle_net_app_id = Some(game_key.to_string())
        }
        _ => {}
    }
}

#[derive(Debug, Serialize)]
struct ServiceCacheInfo {
    service_name: String,
    cache_files_found: usize,
    total_size_bytes: u64,
    sample_urls: Vec<String>,
}

#[derive(Debug, Serialize)]
struct UnmappedService {
    service: String,
    file_count: u64,
    total_bytes: u64,
    sample_urls: Vec<String>,
}

/// A cache file `detect_unmapped_services` judged safe to remove: its name matches the md5 of
/// its own key and it has not changed for `MIN_STABLE_AGE_SECONDS`. `service` is the position of
/// the file's group in the unmapped bucket, so a file costs 32 bytes and holds no path.
struct EligibleFile {
    digest: u128,
    size: u64,
    service: u32,
}

/// What a remove run may delete: the files and bytes the person confirmed for this datasource.
struct RemoveLimits {
    max_files: u64,
    max_bytes: u64,
}

struct UnmappedFilesOutcome {
    eligible_groups: Vec<UnmappedService>,
    over_limit: bool,
    removal: CacheRemovalOutcome,
}

#[derive(Debug, Serialize)]
struct DetectionReport {
    total_games_detected: usize,
    total_services_detected: usize,
    /// Full-scan only: how many cache files the directory walk indexed. Zero from an
    /// existing directory is indistinguishable from a wrong mount or path, so the host
    /// must not replace a non-empty snapshot with this report's (empty) results.
    #[serde(skip_serializing_if = "Option::is_none")]
    indexed_cache_files: Option<usize>,
    /// Full-scan only: every file entry the walk counted, before the md5-name filter that
    /// `indexed_cache_files` applies, so the host can carry the walk's live count across datasources.
    #[serde(skip_serializing_if = "Option::is_none")]
    scanned_files: Option<usize>,
    /// Full-scan only: the allocated bytes of the files the walk indexed.
    #[serde(skip_serializing_if = "Option::is_none")]
    scanned_bytes: Option<u64>,
    /// Full-scan only: cache folders or files the walk could not read, so games stored there may read as not cached.
    #[serde(skip_serializing_if = "Option::is_none")]
    unreadable_cache_items: Option<usize>,
    games: Vec<GameCacheInfo>,
    services: Vec<ServiceCacheInfo>,
    /// Full-scan only: the cache files no game and no service claimed, grouped by the
    /// service named in each file's `KEY:` header.
    #[serde(skip_serializing_if = "Option::is_none")]
    unmapped_services: Option<Vec<UnmappedService>>,
    /// Count run only: the files a removal would delete now.
    #[serde(skip_serializing_if = "Option::is_none")]
    unmapped_eligible: Option<Vec<UnmappedService>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    unmapped_removed_files: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    unmapped_removed_bytes: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    unmapped_remove_failures: Option<u64>,
    /// Remove run only: the eligible files exceeded the confirmed limits, so nothing was deleted.
    #[serde(skip_serializing_if = "Option::is_none")]
    unmapped_over_limit: Option<bool>,
}

/// Scan cache directory and build in-memory index of all cache files
/// This is much faster than checking 2.3M individual file.exists() calls
///
/// Index = file-name digest -> size. A lancache file's name IS the md5 of its cache key, so
/// the parsed u128 fully identifies the file; storing no path keeps the multi-million-file
/// index to ~24 bytes per entry instead of ~200. The digest stays the currency for the rest of
/// the scan: rows are sized straight from this map and Phase 5 rebuilds a path only for the
/// handful of files it has to read a `KEY:` header from.
///
/// Returns the index, the unreadable items, and the walk's end totals: every file entry it
/// counted and the bytes of the files it indexed.
fn scan_cache_directory(
    cache_dir: &Path,
    progress_path: Option<&Path>,
    reporter: &Arc<ProgressReporter>,
) -> (HashMap<u128, u64>, usize, usize, u64) {
    eprintln!("\n=== Phase 1: Scanning Cache Directory ===");
    eprintln!("Building in-memory index of cache files...");

    let counter = Arc::new(AtomicUsize::new(0));
    let bytes = Arc::new(AtomicU64::new(0));
    let non_hash_names = AtomicUsize::new(0);
    let unreadable = AtomicUsize::new(0);
    let monitor = {
        let counter = Arc::clone(&counter);
        let bytes = Arc::clone(&bytes);
        let reporter = Arc::clone(reporter);
        let progress_path = progress_path.map(Path::to_path_buf);
        spawn_progress_monitor(move || {
            write_walk_progress(
                progress_path.as_deref(),
                &reporter,
                counter.load(Ordering::Relaxed),
                bytes.load(Ordering::Relaxed),
            );
        })
    };

    // The shared cache walk: a 2-hex folder linked to another disk is read through its link, as removals and the eviction index read it.
    let cache_files: HashMap<u128, u64> = cache_utils::cache_root_walk(cache_dir, |_| {})
        .parallelism(jwalk::Parallelism::RayonNewPool(num_cpus::get()))
        .into_iter()
        .inspect(|item| {
            if cache_utils::hides_cache_files(cache_dir, item) {
                unreadable.fetch_add(1, Ordering::Relaxed);
            }
        })
        .filter_map(|entry| entry.ok())
        .filter(|entry| entry.file_type().is_file())
        .par_bridge()
        .filter_map(|entry| {
            // Progress counter
            let count = counter.fetch_add(1, Ordering::Relaxed) + 1;
            if count.is_multiple_of(10000) {
                eprint!("\r  Scanned {} files...", count);
            }

            let digest = entry
                .file_name()
                .to_str()
                .and_then(cache_utils::parse_cache_file_digest);
            let Some(digest) = digest else {
                // Not a 32-hex md5 name -> can never match a probe candidate; keep it out of
                // the index but count it so a foreign cache layout stays visible.
                non_hash_names.fetch_add(1, Ordering::Relaxed);
                return None;
            };

            let Ok(metadata) = entry.metadata() else {
                unreadable.fetch_add(1, Ordering::Relaxed);
                return None;
            };
            let size = cache_utils::allocated_size(&metadata);
            bytes.fetch_add(size, Ordering::Relaxed);
            Some((digest, size))
        })
        .collect();

    // The monitor's last tick can be up to one interval old, so it stops first and the walk
    // ends on one tick with its end totals.
    drop(monitor);
    let scanned_files = counter.load(Ordering::Relaxed);
    let scanned_bytes = bytes.load(Ordering::Relaxed);
    write_walk_progress(progress_path, reporter, scanned_files, scanned_bytes);

    let total = cache_files.len();
    let total_size_gb = scanned_bytes as f64 / 1_073_741_824.0;

    eprintln!(
        "\r  Found {} cache files ({:.2} GB total)",
        total, total_size_gb
    );
    let skipped = non_hash_names.load(Ordering::Relaxed);
    if skipped > 0 {
        eprintln!(
            "  Skipped {} file(s) whose names are not 32-hex md5 cache keys (nginx temp or foreign files)",
            skipped
        );
    }

    (
        cache_files,
        unreadable.load(Ordering::Relaxed),
        scanned_files,
        scanned_bytes,
    )
}

/// Identity of the detection row a late-attributed cache file belongs to. Values in
/// `LateAttribution::bases` index into its `owners` list.
enum LateOwner {
    Service { service_name: String },
    NamedGame {
        service: String,
        game_name: String,
        game_key: String,
    },
}

/// Phase 5's late-attribution inputs: md5 digest of each registered URL's unsliced key
/// base -> index into `owners`.
#[derive(Default)]
struct LateAttribution {
    bases: HashMap<u128, u32>,
    owners: Vec<LateOwner>,
}

/// Register one owner's URLs in the late-attribution map: the md5 digest of each URL's
/// unsliced key base -> owner index. Phase 5 recovers the same base from an unclaimed
/// file's `KEY:` header, so a slice the walk never reached still finds its owner here.
///
/// Only the named-game and service buckets register. Their content is range-served
/// (Blizzard TACT archives, Riot bundles, wsus GUID objects): one URL spans many 1 MiB
/// slices, and a partial-eviction hole wider than CONSECUTIVE_MISS_LIMIT stops the
/// matcher's walk short of every slice behind it. Steam and Epic URLs name ~1 MiB chunk
/// objects of at most two slices, which a walk from slice 0 cannot miss - registering
/// their millions of URLs would grow this map for no reachable hit.
fn register_late_owner(
    late: &mut LateAttribution,
    owner: LateOwner,
    service_urls: &[(String, String, i64)],
) {
    let owner_idx = late.owners.len() as u32;
    let mut registered = false;
    for (service, url, _bytes_served) in service_urls {
        if let Some(key) =
            cache_utils::object_file_key(cache_utils::active_key_scheme(), service, url)
        {
            // First owner wins a shared base, matching the claimed-set union where a file
            // shared across owners counts once under whichever matcher reached it first.
            late.bases.entry(key).or_insert(owner_idx);
            registered = true;
        }
    }
    if registered {
        late.owners.push(owner);
    }
}

/// The cache files no detected game and no detected service claimed, grouped by the service
/// named in each file's `KEY:` header.
///
/// `None` on an incremental run: that mode never builds an index (`cache_files_index` is
/// `None`), and carrying the last full scan's bucket forward would age it against the games
/// and services reported beside it.
///
/// Must run before the index is dropped. `claimed` is the scan-wide set every row above
/// inserted its matched digests into, so "unclaimed" here is exact without re-deriving a
/// digest from anything.
///
/// With `eligible`, also lists the unclaimed files a removal may delete: the key header names
/// the file (its md5 is the file name) and the file has not changed for
/// `MIN_STABLE_AGE_SECONDS`. Each entry's `service` is the position of its group in the
/// returned bucket.
#[allow(clippy::too_many_arguments)]
fn detect_unmapped_services(
    cache_dir: &Path,
    cache_files_index: Option<&HashMap<u128, u64>>,
    detected_games: &mut Vec<GameCacheInfo>,
    detected_services: &mut Vec<ServiceCacheInfo>,
    late: &LateAttribution,
    claimed: &HashSet<u128>,
    progress_path: Option<&Path>,
    reporter: &ProgressReporter,
    mut eligible: Option<&mut Vec<EligibleFile>>,
) -> Result<Option<Vec<UnmappedService>>> {
    let Some(index) = cache_files_index else {
        return Ok(None);
    };

    let unmapped: Vec<(u128, u64)> = index
        .iter()
        .filter(|(digest, _)| !claimed.contains(digest))
        .map(|(digest, size_bytes)| (*digest, *size_bytes))
        .collect();

    let total = unmapped.len();
    eprintln!(
        "\n=== Phase 5: Grouping {} Unclaimed Cache Files ===",
        total
    );

    let mut processed = 0usize;
    let mut by_service: BTreeMap<String, UnmappedService> = BTreeMap::new();
    // (file count, total bytes) per late owner, applied to the detection rows after the loop.
    // The owner row only counts and sums, so the totals are accumulated here rather than kept
    // per file: this map is O(owners) however many files land in it.
    let mut late_hits: HashMap<u32, (usize, u64)> = HashMap::new();
    // Eligible files carry the position of their service in this list until the bucket is
    // sorted, when the positions are remapped to the bucket's.
    let mut eligible_services: Vec<String> = Vec::new();
    let fs_clock = cache_utils::FilesystemClock::probe(cache_dir).ok();
    let now = fs_clock.map_or_else(SystemTime::now, |clock| clock.now());
    for (digest, size_bytes) in unmapped {
        // Cooperative cancel: check between key reads, one disk read each
        if cancel::is_canceled() {
            eprintln!(
                "\nCancel requested — stopping unclaimed file grouping after {}/{} files",
                processed, total
            );
            write_progress(
                progress_path,
                "canceled",
                "signalr.gameDetect.unmapped.progress",
                json!({ "processed": processed, "total": total }),
                90.0 + (processed as f64 / total.max(1) as f64) * 2.0,
                processed,
                total,
            )?;
            std::process::exit(0);
        }

        processed += 1;

        if processed.is_multiple_of(500) || processed == total {
            let percent = 90.0 + (processed as f64 / total.max(1) as f64) * 2.0;
            let context = json!({ "processed": processed, "total": total });
            write_progress(
                progress_path,
                "unmapped",
                "signalr.gameDetect.unmapped.progress",
                context.clone(),
                percent,
                processed,
                total,
            )?;
            reporter.emit_progress(percent, "signalr.gameDetect.unmapped.progress", context);
        }

        let path = cache_utils::cache_path_for_digest(cache_dir, digest);
        let url = cache_utils::read_cache_file_key(&path);
        // nginx's cache manager can delete a file after the index scan listed it, and a file
        // that is gone belongs in no group.
        if url.is_none()
            && fs::symlink_metadata(&path)
                .is_err_and(|error| error.kind() == std::io::ErrorKind::NotFound)
        {
            continue;
        }

        // Late attribution: the key header carries the exact literal nginx hashed, so
        // stripping its slice suffix and hashing the base finds the owner whose walk
        // stopped short of this slice (a partial-eviction hole wider than the
        // consecutive-miss bound). Claimed this way, the file joins the owner's row
        // instead of the unmapped bucket.
        if let Some(key) = url.as_deref() {
            let base_digest =
                cache_utils::calculate_md5_digest(cache_utils::cache_key_base_of(key));
            if let Some(&owner_idx) = late.bases.get(&base_digest) {
                let owner_total = late_hits.entry(owner_idx).or_insert((0, 0));
                owner_total.0 += 1;
                owner_total.1 = owner_total.1.saturating_add(size_bytes);
                continue;
            }
        }

        let service = cache_utils::service_from_key(url.as_deref());
        if let Some(eligible) = eligible.as_mut() {
            let named_by_key = url
                .as_deref()
                .is_some_and(|key| cache_utils::calculate_md5_digest(key) == digest);
            if named_by_key
                && std::fs::metadata(&path).is_ok_and(|metadata| stable_age(&metadata, now))
            {
                let position = match eligible_services.iter().position(|name| *name == service) {
                    Some(position) => position,
                    None => {
                        eligible_services.push(service.clone());
                        eligible_services.len() - 1
                    }
                };
                eligible.push(EligibleFile {
                    digest,
                    size: size_bytes,
                    service: position as u32,
                });
            }
        }
        let group = by_service
            .entry(service.clone())
            .or_insert_with(|| UnmappedService {
                service,
                file_count: 0,
                total_bytes: 0,
                sample_urls: Vec::new(),
            });
        group.file_count += 1;
        group.total_bytes = group.total_bytes.saturating_add(size_bytes);
        if let Some(url) = url {
            // Re-cap on every hit so the sample is the same lowest-5 the matched services
            // report, and does not depend on the index's iteration order.
            let mut sample_urls = std::mem::take(&mut group.sample_urls);
            sample_urls.push(url);
            group.sample_urls = cache_utils::sorted_sample_urls(sample_urls, 5);
        }
    }

    // Fold the late-attributed files into their owners' rows. A row absent from the
    // detection results (its walk claimed nothing) is created here, so an object whose
    // every present slice sits behind an eviction hole still surfaces as its owner.
    if !late_hits.is_empty() {
        let mut attributed_files = 0usize;
        let mut attributed_bytes = 0u64;
        for (owner_idx, (file_count, size_bytes)) in late_hits {
            match &late.owners[owner_idx as usize] {
                LateOwner::Service { service_name } => {
                    let row = match detected_services
                        .iter_mut()
                        .find(|s| s.service_name.eq_ignore_ascii_case(service_name))
                    {
                        Some(row) => row,
                        None => {
                            detected_services.push(ServiceCacheInfo {
                                service_name: service_name.clone(),
                                cache_files_found: 0,
                                total_size_bytes: 0,
                                sample_urls: Vec::new(),
                            });
                            detected_services.last_mut().unwrap()
                        }
                    };
                    row.cache_files_found += file_count;
                    row.total_size_bytes = row.total_size_bytes.saturating_add(size_bytes);
                    attributed_files += file_count;
                    attributed_bytes = attributed_bytes.saturating_add(size_bytes);
                }
                LateOwner::NamedGame {
                    service,
                    game_name,
                    game_key,
                } => {
                    let row = match detected_games.iter_mut().find(|g| {
                        g.epic_app_id.is_none()
                            && g.steam_app_id == 0
                            && g.battle_net_app_id
                                .as_deref()
                                .or(g.riot_app_id.as_deref())
                                .or(g.xbox_app_id.as_deref())
                                == Some(game_key.as_str())
                            && g.service
                                .as_deref()
                                .is_some_and(|s| s.eq_ignore_ascii_case(service))
                    }) {
                        Some(row) => row,
                        None => {
                            detected_games.push(GameCacheInfo {
                                steam_app_id: 0,
                                game_name: game_name.clone(),
                                is_unresolved_depot: false,
                                cache_files_found: 0,
                                total_size_bytes: 0,
                                depot_ids: Vec::new(),
                                sample_urls: Vec::new(),
                                service: Some(service.to_lowercase()),
                                epic_app_id: None,
                                battle_net_app_id: None,
                                riot_app_id: None,
                                xbox_app_id: None,
                                slice_sizes: None,
                            });
                            let row = detected_games.last_mut().unwrap();
                            set_store_app_id(row, service, game_key);
                            row
                        }
                    };
                    row.cache_files_found += file_count;
                    row.total_size_bytes = row.total_size_bytes.saturating_add(size_bytes);
                    attributed_files += file_count;
                    attributed_bytes = attributed_bytes.saturating_add(size_bytes);
                }
            }
        }
        eprintln!(
            "Attributed {} unclaimed file(s) ({:.2} MB) to their owners via KEY headers",
            attributed_files,
            attributed_bytes as f64 / 1_048_576.0
        );
    }

    let bucket: Vec<UnmappedService> = by_service.into_values().collect();
    if let Some(eligible) = eligible {
        // The bucket is sorted by service name and holds every name in `eligible_services`, so
        // the count of smaller names is a name's position.
        let bucket_positions: Vec<u32> = eligible_services
            .iter()
            .map(|name| bucket.partition_point(|group| group.service < *name) as u32)
            .collect();
        for file in eligible.iter_mut() {
            file.service = bucket_positions[file.service as usize];
        }
    }
    Ok(Some(bucket))
}

fn retain_unmapped_service(
    eligible: &mut Vec<EligibleFile>,
    bucket: &[UnmappedService],
    service: &str,
) {
    eligible.retain(|file| bucket[file.service as usize].service == service);
}

/// Counts the eligible files per service and, when `remove_limits` is set, deletes them.
///
/// Never runs detection: `eligible` and `bucket` come from `detect_unmapped_services`. A
/// removal whose eligible files exceed either limit deletes nothing and reports `over_limit`.
/// Each deleted file leaves the bucket, and a group that reaches 0 files is dropped.
fn run_unmapped_files(
    cache_dir: &Path,
    eligible: &[EligibleFile],
    bucket: &mut Vec<UnmappedService>,
    remove_limits: Option<RemoveLimits>,
    progress_path: Option<&Path>,
    reporter: &ProgressReporter,
) -> Result<UnmappedFilesOutcome> {
    let mut per_service = vec![(0u64, 0u64); bucket.len()];
    for file in eligible {
        let counts = &mut per_service[file.service as usize];
        counts.0 += 1;
        counts.1 = counts.1.saturating_add(file.size);
    }
    let eligible_files = eligible.len() as u64;
    let eligible_bytes = per_service
        .iter()
        .fold(0u64, |total, (_, bytes)| total.saturating_add(*bytes));
    let eligible_groups: Vec<UnmappedService> = bucket
        .iter()
        .zip(&per_service)
        .filter(|(_, (files, _))| *files > 0)
        .map(|(group, (files, bytes))| UnmappedService {
            service: group.service.clone(),
            file_count: *files,
            total_bytes: *bytes,
            sample_urls: Vec::new(),
        })
        .collect();
    let mut outcome = UnmappedFilesOutcome {
        eligible_groups,
        over_limit: false,
        removal: CacheRemovalOutcome {
            deleted_files: 0,
            bytes_freed: 0,
            parent_dirs: HashSet::new(),
            permission_errors: 0,
            verification_skips: 0,
            undeleted_files: 0,
            unreadable_keys: 0,
        },
    };

    let Some(limits) = remove_limits else {
        return Ok(outcome);
    };
    if eligible_files > limits.max_files || eligible_bytes > limits.max_bytes {
        outcome.over_limit = true;
        return Ok(outcome);
    }

    let total = eligible.len();
    let context = json!({ "processed": 0, "total": total });
    write_progress(
        progress_path,
        "unmapped",
        "signalr.unmappedRemove.running",
        context.clone(),
        92.0,
        0,
        total,
    )?;
    reporter.emit_progress(92.0, "signalr.unmappedRemove.running", context);

    // A file deleted here or already gone no longer belongs in the saved list.
    let mut leave_bucket = |file: &EligibleFile| {
        let group = &mut bucket[file.service as usize];
        group.file_count = group.file_count.saturating_sub(1);
        group.total_bytes = group.total_bytes.saturating_sub(file.size);
        // A sample may name the file that just left.
        group.sample_urls.clear();
    };
    let fs_clock = cache_utils::FilesystemClock::probe(cache_dir).ok();
    let mut processed = 0usize;
    for file in eligible {
        if cancel::is_canceled() {
            eprintln!(
                "
Cancel requested - stopping unmapped file removal after {}/{} files",
                processed, total
            );
            write_progress(
                progress_path,
                "canceled",
                "signalr.unmappedRemove.running",
                json!({ "processed": processed, "total": total }),
                92.0 + (processed as f64 / total.max(1) as f64) * 3.5,
                processed,
                total,
            )?;
            std::process::exit(0);
        }

        processed += 1;

        if processed.is_multiple_of(500) || processed == total {
            let percent = 92.0 + (processed as f64 / total.max(1) as f64) * 3.5;
            let context = json!({ "processed": processed, "total": total });
            write_progress(
                progress_path,
                "unmapped",
                "signalr.unmappedRemove.running",
                context.clone(),
                percent,
                processed,
                total,
            )?;
            reporter.emit_progress(percent, "signalr.unmappedRemove.running", context);
        }

        let path = cache_utils::cache_path_for_digest(cache_dir, file.digest);
        // Presence first: nginx's cache manager can delete a file after the pass listed it, and
        // that is a file already gone, not a failure.
        match cache_utils::cache_file_presence(cache_dir, &path) {
            Ok(true) => {}
            Ok(false) => {
                leave_bucket(file);
                continue;
            }
            Err(error) => {
                eprintln!("  cannot check {}: {}", path.display(), error);
                outcome.removal.undeleted_files += 1;
                continue;
            }
        }
        if let Err(error) = cache_utils::safe_cache_path_under_root(cache_dir, &path) {
            eprintln!("  refusing unsafe path {}: {}", path.display(), error);
            outcome.removal.undeleted_files += 1;
            continue;
        }
        let stat = match fs::metadata(&path) {
            Ok(stat) => stat,
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
                leave_bucket(file);
                continue;
            }
            Err(error) => {
                eprintln!("  cannot read {}: {}", path.display(), error);
                outcome.removal.undeleted_files += 1;
                continue;
            }
        };
        // A file rewritten since the pass listed it is being fetched again.
        let now = fs_clock.map_or_else(SystemTime::now, |clock| clock.now());
        if !stable_age(&stat, now) {
            continue;
        }
        match fs::remove_file(&path) {
            Ok(()) => {
                outcome.removal.deleted_files += 1;
                outcome.removal.bytes_freed += cache_utils::allocated_size(&stat);
                if let Some(parent) = path.parent() {
                    outcome.removal.parent_dirs.insert(parent.to_path_buf());
                }
                leave_bucket(file);
            }
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => leave_bucket(file),
            Err(error) if error.kind() == std::io::ErrorKind::PermissionDenied => {
                eprintln!("  permission denied deleting {}: {}", path.display(), error);
                outcome.removal.permission_errors += 1;
            }
            Err(error) => {
                eprintln!("  cannot delete {}: {}", path.display(), error);
                outcome.removal.undeleted_files += 1;
            }
        }
    }

    // The emptied folders stay in `outcome.removal.parent_dirs` for
    // `write_report_and_remove_folders`, which removes them after the report is written.
    bucket.retain(|group| group.file_count > 0);
    Ok(outcome)
}

/// Writes the report, then removes the folders a remove run emptied.
///
/// The report goes first: removing an empty folder cannot cost a client file, so the host stops
/// watching for downloads at the `writing` stage, and a host that stops the child during the
/// folder removal still finds every delete in the report. Removing the folders takes about as long
/// as the deletes (40,000 files: 20.6 s of deletes, then 19.9 s of folders), so it reports its own
/// share of the bar. It stops at 99%: the host still saves the remaining list after this child
/// exits.
fn write_report_and_remove_folders(
    cache_dir: &Path,
    output_json: &Path,
    report: &impl Serialize,
    emptied_folders: HashSet<PathBuf>,
    progress_path: Option<&Path>,
    reporter: &ProgressReporter,
) -> Result<()> {
    write_progress(
        progress_path,
        "writing",
        "signalr.gameDetect.writing",
        json!({}),
        92.0,
        0,
        0,
    )?;
    reporter.emit_progress(92.0, "signalr.gameDetect.writing", json!({}));

    // Stream the report straight to the file: to_string_pretty would materialize the whole
    // JSON (every row's sample URLs and depot ids again) as one giant String before writing.
    let output_file = fs::File::create(output_json)
        .with_context(|| format!("Failed to create output file: {}", output_json.display()))?;
    let mut output_writer = BufWriter::new(output_file);
    serde_json::to_writer_pretty(&mut output_writer, report)?;
    output_writer.flush()?;

    let folders: Vec<PathBuf> = emptied_folders.into_iter().collect();
    let mut cleaned = 0usize;
    for chunk in folders.chunks(500) {
        cache_utils::cleanup_empty_directories(cache_dir, chunk.iter().cloned().collect());
        cleaned += chunk.len();
        let percent = 95.5 + (cleaned as f64 / folders.len() as f64) * 3.5;
        let context = json!({ "processed": cleaned, "total": folders.len() });
        write_progress(
            progress_path,
            "unmapped",
            "signalr.unmappedRemove.running",
            context.clone(),
            percent,
            cleaned,
            folders.len(),
        )?;
        reporter.emit_progress(percent, "signalr.unmappedRemove.running", context);
    }
    Ok(())
}

#[tokio::main]
async fn main() -> Result<()> {
    cancel::install();

    let args = Args::parse();
    cache_utils::set_active_key_scheme(cache_utils::CacheKeyScheme::from_config_str(
        &args.key_scheme,
    ));
    let reporter = Arc::new(ProgressReporter::new(args.progress));

    let cache_dir = PathBuf::from(&args.cache_dir);
    let output_json = PathBuf::from(&args.output_json);
    let incremental_mode = args.incremental;
    let progress_path = args.progress_file.map(PathBuf::from);

    // Whole scan routed through the single failure funnel: this bin previously had ZERO
    // structured `failed` events (every `?` reached the host as stderr + bare exit 1).
    // finish_or_exit is now the ONE place a scan failure gets emitted.
    let result: Result<()> = async {

    // A remove run stays inside what the person confirmed, so it never starts without both limits.
    let remove_limits = match (args.unmapped_files, args.max_files, args.max_bytes) {
        (Some(UnmappedFilesAction::Remove), Some(max_files), Some(max_bytes)) => {
            Some(RemoveLimits { max_files, max_bytes })
        }
        (Some(UnmappedFilesAction::Remove), _, _) => {
            anyhow::bail!("--unmapped-files remove needs both --max-files and --max-bytes")
        }
        _ => None,
    };

    // Read excluded game IDs if provided (for incremental scanning)
    let excluded_game_ids: Vec<u32> = if let Some(ref excluded_path_str) = args.excluded_game_ids_json {
        let excluded_path = PathBuf::from(excluded_path_str);
        if excluded_path.exists() {
            let json = fs::read_to_string(&excluded_path)
                .context("Failed to read excluded game IDs file")?;
            serde_json::from_str(&json)
                .context("Failed to parse excluded game IDs JSON")?
        } else {
            eprintln!("Warning: Excluded game IDs file not found, proceeding with full scan");
            Vec::new()
        }
    } else {
        Vec::new()
    };

    eprintln!("Game Cache Detection");
    eprintln!("  Cache directory: {}", cache_dir.display());
    eprintln!("  Mode: {}", if incremental_mode { "Incremental (Quick Scan)" } else { "Full Scan" });
    if let Some(ref path) = progress_path {
        eprintln!("  Progress file: {}", path.display());
    }

    // Write initial progress BEFORE the started event (file-write-before-stdout-emit
    // invariant): C#'s event callback reads the progress file the moment "started" arrives,
    // and the C#-created temp file is empty until this first write.
    write_progress(progress_path.as_deref(), "starting", "signalr.gameDetect.starting.default", json!({}), 0.0, 0, 0)?;

    // Emit started event
    reporter.emit_started("signalr.gameDetect.starting.default", json!({}));
    reporter.emit_progress(0.0, "signalr.gameDetect.starting.default", json!({}));

    if !cache_dir.exists() {
        anyhow::bail!("Cache directory not found: {}", cache_dir.display());
    }
    let manual_slice_size =
        cache_utils::parse_slice_size_arg(&args.slice_size).map_err(anyhow::Error::msg)?;
    let slice_sizes = cache_utils::slice_sizes_for_scan(&cache_dir, manual_slice_size);

    let pool = db::create_pool().await?;

    // Variables that may or may not be used depending on mode
    let cache_files_index: Option<HashMap<u128, u64>>;
    let indexed_cache_files: Option<usize>;
    let scanned_files: Option<usize>;
    let scanned_bytes: Option<u64>;
    let unreadable_cache_items: Option<usize>;

    if incremental_mode {
        // INCREMENTAL MODE: Skip expensive cache directory scan
        eprintln!("\n=== Incremental Mode: Skipping Cache Directory Scan ===");
        eprintln!("Will check file existence directly for new games only...");
        write_progress(progress_path.as_deref(), "scanning", "signalr.gameDetect.scan.skippedIncremental", json!({}), 20.0, 0, 0)?;
        reporter.emit_progress(20.0, "signalr.gameDetect.scan.skippedIncremental", json!({}));
        cache_files_index = None;
        indexed_cache_files = None;
        scanned_files = None;
        scanned_bytes = None;
        unreadable_cache_items = None;
    } else {
        // FULL SCAN: Build in-memory index of all cache files
        write_progress(progress_path.as_deref(), "scanning", "signalr.gameDetect.scan.inProgress", json!({}), 5.0, 0, 0)?;
        reporter.emit_progress(5.0, "signalr.gameDetect.scan.inProgress", json!({}));
        let (index, unreadable, walked_files, walked_bytes) =
            scan_cache_directory(&cache_dir, progress_path.as_deref(), &reporter);
        if index.is_empty() {
            eprintln!(
                "WARNING: cache directory {} exists but contains no cache files - this scan carries no detection evidence (wrong mount or path?)",
                cache_dir.display()
            );
        }
        indexed_cache_files = Some(index.len());
        scanned_files = Some(walked_files);
        scanned_bytes = Some(walked_bytes);
        unreadable_cache_items = Some(unreadable);
        write_progress(progress_path.as_deref(), "scanning", "signalr.gameDetect.scan.complete", json!({}), 20.0, 0, 0)?;
        reporter.emit_progress(20.0, "signalr.gameDetect.scan.complete", json!({}));
        cache_files_index = Some(index);
    }

    // PHASE 2: Query database for game URLs
    eprintln!("\n=== Phase 2: Querying Database ===");
    write_progress(progress_path.as_deref(), "querying", "signalr.gameDetect.db.querying", json!({}), 20.0, 0, 0)?;
    reporter.emit_progress(20.0, "signalr.gameDetect.db.querying", json!({}));

    // Query ALL URLs to get accurate cache sizes (no sampling); rows stream straight into
    // the per-game map inside the query helper.
    // An unmapped-files run reads every claim from one snapshot, so a download that moves
    // between buckets mid-run stays claimed where it was when the run began. A full scan keeps
    // one read-committed transaction, which reads each statement as it always has.
    let mut claims = if args.unmapped_files.is_some() {
        begin_claim_snapshot(&pool).await?
    } else {
        pool.begin().await?
    };
    let games_map = query_game_downloads(&mut *claims, None, &excluded_game_ids).await?;
    write_progress(progress_path.as_deref(), "querying", "signalr.gameDetect.db.complete", json!({}), 30.0, 0, 0)?;
    reporter.emit_progress(30.0, "signalr.gameDetect.db.complete", json!({}));

    let total_games = games_map.len();
    eprintln!("Found {} unique games in database", total_games);

    let total_urls: usize = games_map.values().map(|v| v.len()).sum();
    eprintln!("Total URLs to match: {} across all games", total_urls);

    // PHASE 3: Match database URLs to cache files
    eprintln!("\n=== Phase 3: Matching Games to Cache Files ===");
    if incremental_mode {
        eprintln!("Using direct file existence checks (optimized for few new games)...\n");
    } else {
        eprintln!("Using in-memory index for instant lookups...\n");
    }
    write_progress(progress_path.as_deref(), "matching", "signalr.gameDetect.matching.starting", json!({ "totalGames": total_games }), 30.0, 0, total_games)?;
    reporter.emit_progress(30.0, "signalr.gameDetect.matching.starting", json!({ "totalGames": total_games }));

    let mut detected_games = Vec::new();
    let mut processed_count = 0;
    let mut total_files_found = 0;
    let mut total_bytes_found: u64 = 0;
    let mut last_progress_update = 0;

    // Every digest any row above has already been sized under. One physical file's bytes belong
    // to exactly one row, so the phase order below IS the claim precedence: Steam games, then
    // Epic, then named games, then services, then Phase 5's late attribution of what is left.
    // A row whose files were all claimed earlier still reports its own file count and 0 bytes.
    let mut claimed: HashSet<u128> = HashSet::new();

    for (game_id, records) in games_in_claim_order(games_map) {
        // Cooperative cancel: check between Steam game iterations (read-only, safe to stop here)
        if cancel::is_canceled() {
            eprintln!("\nCancel requested — stopping Steam game scan after {}/{} games", processed_count, total_games);
            let partial_percent = 30.0 + (processed_count as f64 / total_games.max(1) as f64) * 40.0;
            write_progress(
                progress_path.as_deref(),
                "canceled",
                "signalr.gameDetect.matching.progress",
                json!({ "processed": processed_count, "totalGames": total_games }),
                partial_percent,
                processed_count,
                total_games,
            )?;
            reporter.emit_progress(partial_percent, "signalr.gameDetect.matching.progress", json!({ "processed": processed_count, "totalGames": total_games }));
            std::process::exit(0);
        }

        processed_count += 1;
        let url_count = records.len();
        eprint!("  [{}/{}] Matching game {} ({}) - {} URLs... ",
                processed_count, total_games, game_id, records[0].game_name, url_count);

        // Update progress every 5 games or every 10%
        let current_percent = if total_games > 0 {
            (processed_count as f64 / total_games as f64 * 100.0) as usize
        } else {
            0
        };
        if processed_count % 5 == 0 || current_percent >= last_progress_update + 10 || processed_count == total_games {
            let progress_percent = 30.0 + (processed_count as f64 / total_games.max(1) as f64) * 40.0;
            write_progress(
                progress_path.as_deref(),
                "matching",
                "signalr.gameDetect.matching.progress",
                json!({ "processed": processed_count, "totalGames": total_games }),
                progress_percent,
                processed_count,
                total_games,
            )?;
            reporter.emit_progress(progress_percent, "signalr.gameDetect.matching.progress", json!({ "processed": processed_count, "totalGames": total_games }));
            last_progress_update = current_percent;
        }

        let result = if incremental_mode {
            detect_steam_game_cache_info_incremental(&records, &cache_dir, &slice_sizes, &mut claimed)
        } else {
            let cache_index = cache_files_index
                .as_ref()
                .context("Cache file index missing during full game scan")?;
            detect_steam_game_cache_info(&records, cache_index, &slice_sizes, &mut claimed)
        };

        match result {
            Ok(info) => {
                if info.cache_files_found > 0 {
                    let size_gb = info.total_size_bytes as f64 / 1_073_741_824.0;
                    let size_mb = info.total_size_bytes as f64 / 1_048_576.0;

                    if size_gb >= 1.0 {
                        eprintln!("FOUND {} files ({:.2} GB)", info.cache_files_found, size_gb);
                    } else {
                        eprintln!("FOUND {} files ({:.2} MB)", info.cache_files_found, size_mb);
                    }

                    total_files_found += info.cache_files_found;
                    total_bytes_found += info.total_size_bytes;
                    detected_games.push(info);
                } else {
                    eprintln!("no cache files found");
                }
            }
            Err(e) => return Err(e),
        }
    }

    eprintln!("\n=== Steam Game Scan Complete ===");
    eprintln!("Total Steam game cache files found: {}", total_files_found);
    eprintln!("Total Steam game cache size: {:.2} GB", total_bytes_found as f64 / 1_073_741_824.0);

    // PHASE 3b: Detect Epic games using cache file scanning (same approach as Steam)
    // Band 70.0 -> 75.0 so the phase advances perceptibly with per-game ticks
    // (matching Steam's `processed`/`totalGames` context shape) instead of a
    // single flash at one percent.
    eprintln!("\n=== Phase 3b: Detecting Epic Games ===");
    write_progress(progress_path.as_deref(), "matching", "signalr.gameDetect.epic.detecting", json!({}), 70.0, 0, 0)?;
    reporter.emit_progress(70.0, "signalr.gameDetect.epic.detecting", json!({}));

    let epic_records = query_epic_game_downloads(&mut *claims).await?;

    if !epic_records.is_empty() {
        let epic_map = group_epic_records(&epic_records);

        let total_epic = epic_map.len();
        eprintln!("Found {} unique Epic games to check", total_epic);

        // Sorted so two Epic games sharing a cache file always claim it in the same order.
        let mut epic_ids: Vec<&String> = epic_map.keys().collect();
        epic_ids.sort_unstable();

        let mut epic_processed = 0;
        for epic_id in epic_ids {
            let (game_name, service_urls) = &epic_map[epic_id];
            // Cooperative cancel: check between Epic game iterations
            if cancel::is_canceled() {
                eprintln!("\nCancel requested — stopping Epic game scan after {}/{} games", epic_processed, total_epic);
                write_progress(
                    progress_path.as_deref(),
                    "canceled",
                    "signalr.gameDetect.epic.progress",
                    json!({ "processed": epic_processed, "totalGames": total_epic, "name": game_name }),
                    70.0 + (epic_processed as f64 / total_epic.max(1) as f64) * 5.0,
                    processed_count + epic_processed,
                    total_games + total_epic,
                )?;
                std::process::exit(0);
            }

            epic_processed += 1;
            eprint!("  [{}/{}] Matching Epic game {} ({}) - {} URLs... ",
                    epic_processed, total_epic, epic_id, game_name, service_urls.len());

            // Per-game progress so the Epic phase visibly advances across its band.
            let epic_percent = 70.0 + (epic_processed as f64 / total_epic.max(1) as f64) * 5.0;
            let epic_context = json!({
                "processed": epic_processed,
                "totalGames": total_epic,
                "name": game_name,
            });
            write_progress(
                progress_path.as_deref(),
                "matching",
                "signalr.gameDetect.epic.progress",
                epic_context.clone(),
                epic_percent,
                processed_count + epic_processed,
                total_games + total_epic,
            )?;
            reporter.emit_progress(epic_percent, "signalr.gameDetect.epic.progress", epic_context);

            let info = if incremental_mode {
                detect_epic_game_cache_info_incremental(
                    epic_id,
                    game_name,
                    service_urls,
                    &cache_dir,
                    &slice_sizes,
                    &mut claimed,
                )?
            } else {
                let cache_index = cache_files_index
                    .as_ref()
                    .context("Cache file index missing during full Epic scan")?;
                detect_epic_game_cache_info(
                    epic_id,
                    game_name,
                    service_urls,
                    cache_index,
                    &slice_sizes,
                    &mut claimed,
                )
            };

            if info.cache_files_found > 0 {
                let size_gb = info.total_size_bytes as f64 / 1_073_741_824.0;
                let size_mb = info.total_size_bytes as f64 / 1_048_576.0;

                if size_gb >= 1.0 {
                    eprintln!("FOUND {} files ({:.2} GB)", info.cache_files_found, size_gb);
                } else {
                    eprintln!("FOUND {} files ({:.2} MB)", info.cache_files_found, size_mb);
                }

                total_files_found += info.cache_files_found;
                total_bytes_found += info.total_size_bytes;
                detected_games.push(info);
            } else {
                eprintln!("no cache files found");
            }
        }

        eprintln!("\n=== Epic Game Scan Complete ===");
    } else {
        eprintln!("No Epic games found in database");
    }

    // PHASE 3c: Detect named games (Blizzard/Riot) - same approach as Epic, but
    // identity = (Service, GameName) and SteamAppId stays 0 (no AppId, no EpicAppId).
    // Band 75.0 -> 80.0 with per-game ticks so the Blizzard/Riot phase is as
    // visible as Steam/Epic (was a single flash inside a 1% band, 79->80).
    eprintln!("\n=== Phase 3c: Detecting Named (Blizzard/Riot) Games ===");
    write_progress(progress_path.as_deref(), "matching", "signalr.gameDetect.named.detecting", json!({}), 75.0, 0, 0)?;
    reporter.emit_progress(75.0, "signalr.gameDetect.named.detecting", json!({}));

    // Late-attribution map for Phase 5, fed by the named-game and service buckets below.
    // Built on full scans only: incremental runs skip Phase 5 entirely.
    let mut late = LateAttribution::default();

    let named_records = query_named_game_downloads(&mut *claims).await?;

    if !named_records.is_empty() {
        let named_map = group_named_records(&named_records);

        let total_named = named_map.len();
        eprintln!("Found {} unique named games to check", total_named);

        // Sorted so two named games sharing a cache file always claim it in the same order.
        let mut named_keys: Vec<&String> = named_map.keys().collect();
        named_keys.sort_unstable();

        let mut named_processed = 0;
        for named_key in named_keys {
            let (service, game_name, service_urls, game_key) = &named_map[named_key];
            // Cooperative cancel: check between named game iterations
            if cancel::is_canceled() {
                eprintln!("\nCancel requested — stopping named game scan after {}/{} games", named_processed, total_named);
                write_progress(
                    progress_path.as_deref(),
                    "canceled",
                    "signalr.gameDetect.named.progress",
                    json!({ "processed": named_processed, "totalGames": total_named, "name": game_name }),
                    75.0 + (named_processed as f64 / total_named.max(1) as f64) * 5.0,
                    processed_count + named_processed,
                    total_games + total_named,
                )?;
                std::process::exit(0);
            }

            named_processed += 1;
            eprint!("  [{}/{}] Matching named game {}/{} - {} URLs... ",
                    named_processed, total_named, service, game_name, service_urls.len());

            // Per-game progress so the named phase visibly advances across its band.
            let named_percent = 75.0 + (named_processed as f64 / total_named.max(1) as f64) * 5.0;
            let named_context = json!({
                "processed": named_processed,
                "totalGames": total_named,
                "name": game_name,
            });
            write_progress(
                progress_path.as_deref(),
                "matching",
                "signalr.gameDetect.named.progress",
                named_context.clone(),
                named_percent,
                processed_count + named_processed,
                total_games + total_named,
            )?;
            reporter.emit_progress(named_percent, "signalr.gameDetect.named.progress", named_context);

            let mut info = if incremental_mode {
                detect_named_game_cache_info_incremental(
                    service,
                    game_name,
                    service_urls,
                    &cache_dir,
                    &slice_sizes,
                    &mut claimed,
                )?
            } else {
                register_late_owner(
                    &mut late,
                    LateOwner::NamedGame {
                        service: service.clone(),
                        game_name: game_name.clone(),
                        game_key: game_key.clone(),
                    },
                    service_urls,
                );
                let cache_index = cache_files_index
                    .as_ref()
                    .context("Cache file index missing during full named game scan")?;
                detect_named_game_cache_info(
                    service,
                    game_name,
                    service_urls,
                    cache_index,
                    &slice_sizes,
                    &mut claimed,
                )
            };
            set_store_app_id(&mut info, service, game_key);

            if info.cache_files_found > 0 {
                let size_gb = info.total_size_bytes as f64 / 1_073_741_824.0;
                let size_mb = info.total_size_bytes as f64 / 1_048_576.0;

                if size_gb >= 1.0 {
                    eprintln!("FOUND {} files ({:.2} GB)", info.cache_files_found, size_gb);
                } else {
                    eprintln!("FOUND {} files ({:.2} MB)", info.cache_files_found, size_mb);
                }

                total_files_found += info.cache_files_found;
                total_bytes_found += info.total_size_bytes;
                detected_games.push(info);
            } else {
                eprintln!("no cache files found");
            }
        }

        eprintln!("\n=== Named Game Scan Complete ===");
    } else {
        eprintln!("No named (Blizzard/Riot) games found in database");
    }

    eprintln!("\nTotal game cache files found: {}", total_files_found);
    eprintln!("Total game cache size: {:.2} GB", total_bytes_found as f64 / 1_073_741_824.0);

    // PHASE 3d: Un-evict Epic/named downloads whose files are back on disk. Their URLs already
    // feed the detection buckets above (the queries no longer filter on IsEvicted), but listing
    // alone would leave the Downloads rows stuck evicted — and a stuck-evicted row is what made
    // these games invisible to every scan in the first place. One-directional on purpose: a probe
    // miss against this one datasource root is not eviction evidence (the files may live in
    // another datasource's cache), so evicting stays owned by cache_eviction_scan.
    eprintln!("\n=== Phase 3d: Re-probing Evicted Epic/Named Downloads ===");
    // An unmapped-files run writes nothing but the files it removes.
    let evicted_records = if args.unmapped_files.is_some() {
        Vec::new()
    } else {
        query_evicted_game_download_urls(&pool).await?
    };
    if !evicted_records.is_empty() {
        let unevict_ids = if incremental_mode {
            unevict_candidates_incremental(&evicted_records, &cache_dir, &slice_sizes)?
        } else {
            let cache_index = cache_files_index
                .as_ref()
                .context("Cache file index missing during un-evict probe")?;
            unevict_candidates_with_index(&evicted_records, cache_index, &slice_sizes)
        };
        if unevict_ids.is_empty() {
            eprintln!("No evicted Epic/named downloads have files back on disk");
        } else {
            let updated = unevict_downloads(&pool, &unevict_ids).await?;
            eprintln!(
                "Un-evicted {} download(s) whose cache files are present on disk",
                updated
            );
        }
    }

    // PHASE 4: Detect non-game services
    let mut detected_services = Vec::new();
    let mut service_files_found = 0;
    let mut service_bytes_found: u64 = 0;

    if args.skip_service_scan {
        eprintln!("\n=== Phase 4: Skipping Non-Game Service Detection ===");
        eprintln!("Preserving existing service detections from the caller");
        claims.rollback().await?;
    } else {
        eprintln!(
            "\n=== Phase 4: Detecting Non-Game Services{} ===",
            if incremental_mode {
                " (Incremental Mode)"
            } else {
                ""
            }
        );
        write_progress(progress_path.as_deref(), "services", "signalr.gameDetect.services.detecting", json!({}), 80.0, 0, 0)?;
        reporter.emit_progress(80.0, "signalr.gameDetect.services.detecting", json!({}));

        let services_map = query_service_downloads(&mut *claims).await?;
        claims.rollback().await?;
        let total_services = services_map.len();
        let mut services_processed = 0;

        // Sorted so a file two services both match is always claimed by the same one.
        #[allow(clippy::type_complexity)]
        let mut sorted_services: Vec<(String, Vec<(String, String, i64)>)> =
            services_map.into_iter().collect();
        sorted_services.sort_unstable_by(|(a, _), (b, _)| a.cmp(b));

        for (service_name, service_urls) in sorted_services {
            // Cooperative cancel: check between service iterations
            if cancel::is_canceled() {
                eprintln!("\nCancel requested — stopping service scan after {}/{} services", services_processed, total_services);
                let partial_percent = 80.0 + (services_processed as f64 / total_services.max(1) as f64) * 10.0;
                write_progress(
                    progress_path.as_deref(),
                    "canceled",
                    "signalr.gameDetect.services.progress",
                    json!({ "processed": services_processed, "total": total_services }),
                    partial_percent,
                    services_processed,
                    total_services,
                )?;
                std::process::exit(0);
            }

            services_processed += 1;
            let total_urls = service_urls.len();
            eprint!("  Matching service '{}' - {} URLs... ", service_name, total_urls);

            // Allocate the 80-90% band evenly across services so per-URL
            // progress can slide smoothly from base → base+span while this
            // service runs. Without this sub-progress, the final service
            // bucket (often "steam" with millions of URLs) would look frozen
            // for hours - see services_map iteration below.
            let service_span = 10.0 / total_services.max(1) as f64;
            let service_base_percent =
                80.0 + (services_processed as f64 - 1.0) * service_span;
            let service_end_percent = service_base_percent + service_span;

            write_progress(
                progress_path.as_deref(),
                "services",
                "signalr.gameDetect.services.progress",
                json!({
                    "processed": services_processed,
                    "total": total_services,
                    "service": service_name,
                    "urlsProcessed": 0usize,
                    "urlsTotal": total_urls,
                }),
                service_base_percent,
                services_processed,
                total_services,
            )?;
            reporter.emit_progress(
                service_base_percent,
                "signalr.gameDetect.services.progress",
                json!({
                    "processed": services_processed,
                    "total": total_services,
                    "service": service_name,
                    "urlsProcessed": 0usize,
                    "urlsTotal": total_urls,
                }),
            );

            // Shared counter incremented by rayon workers in match_files_*_tracked.
            // The monitor thread below reads it every 500ms and publishes progress
            // so the UI stays live even on million-URL buckets.
            let url_counter = Arc::new(AtomicUsize::new(0));
            let monitor = {
                let url_counter = Arc::clone(&url_counter);
                let reporter = Arc::clone(&reporter);
                let progress_path_for_monitor = progress_path.clone();
                let service_name_for_monitor = service_name.clone();
                spawn_progress_monitor(move || {
                    let done = url_counter.load(Ordering::Relaxed);
                    let fraction = if total_urls == 0 {
                        1.0
                    } else {
                        (done as f64 / total_urls as f64).min(1.0)
                    };
                    let percent = service_base_percent + service_span * fraction;
                    let context = json!({
                        "processed": services_processed,
                        "total": total_services,
                        "service": service_name_for_monitor,
                        "urlsProcessed": done,
                        "urlsTotal": total_urls,
                    });
                    let _ = write_progress(
                        progress_path_for_monitor.as_deref(),
                        "services",
                        "signalr.gameDetect.services.progress",
                        context.clone(),
                        percent,
                        services_processed,
                        total_services,
                    );
                    reporter.emit_progress(
                        percent,
                        "signalr.gameDetect.services.progress",
                        context,
                    );
                })
            };

            let info = if incremental_mode {
                detect_service_cache_info_incremental(
                    &service_name,
                    &service_urls,
                    &cache_dir,
                    &slice_sizes,
                    &mut claimed,
                    &url_counter,
                )?
            } else {
                register_late_owner(
                    &mut late,
                    LateOwner::Service {
                        service_name: service_name.clone(),
                    },
                    &service_urls,
                );
                let cache_index = cache_files_index
                    .as_ref()
                    .context("Cache file index missing during service scan")?;

                detect_service_cache_info(
                    &service_name,
                    &service_urls,
                    cache_index,
                    &slice_sizes,
                    &mut claimed,
                    &url_counter,
                )
            };

            drop(monitor);

            // Emit a final completion tick for this service so the UI hits the
            // band's top edge before the next service starts.
            let final_context = json!({
                "processed": services_processed,
                "total": total_services,
                "service": service_name,
                "urlsProcessed": total_urls,
                "urlsTotal": total_urls,
            });
            write_progress(
                progress_path.as_deref(),
                "services",
                "signalr.gameDetect.services.progress",
                final_context.clone(),
                service_end_percent,
                services_processed,
                total_services,
            )?;
            reporter.emit_progress(
                service_end_percent,
                "signalr.gameDetect.services.progress",
                final_context,
            );

            if info.cache_files_found > 0 {
                let size_gb = info.total_size_bytes as f64 / 1_073_741_824.0;
                let size_mb = info.total_size_bytes as f64 / 1_048_576.0;

                if size_gb >= 1.0 {
                    eprintln!("FOUND {} files ({:.2} GB)", info.cache_files_found, size_gb);
                } else {
                    eprintln!("FOUND {} files ({:.2} MB)", info.cache_files_found, size_mb);
                }

                service_files_found += info.cache_files_found;
                service_bytes_found += info.total_size_bytes;
                detected_services.push(info);
            } else {
                eprintln!("no cache files found");
            }
        }

        eprintln!("\n=== Service Scan Complete ===");
        eprintln!("Total service cache files found: {}", service_files_found);
        eprintln!("Total service cache size: {:.2} GB", service_bytes_found as f64 / 1_073_741_824.0);
    }

    // PHASE 5: Group the cache files nothing above claimed, attributing the ones whose
    // KEY header names an owner the slice walk stopped short of.
    let mut eligible: Vec<EligibleFile> = Vec::new();
    let mut unmapped_services = detect_unmapped_services(
        &cache_dir,
        cache_files_index.as_ref(),
        &mut detected_games,
        &mut detected_services,
        &late,
        &claimed,
        progress_path.as_deref(),
        &reporter,
        args.unmapped_files.is_some().then_some(&mut eligible),
    )?;

    // Phase 5 was the last consumer of the on-disk index and of the claimed set; between them
    // they hold ~40 bytes per cache file, hundreds of MB on a multi-million-file cache, so both
    // must be gone before the report is serialized on top of them.
    drop(cache_files_index);
    drop(claimed);

    let mut unmapped_eligible = None;
    let mut unmapped_removed_files = None;
    let mut unmapped_removed_bytes = None;
    let mut unmapped_remove_failures = None;
    let mut unmapped_over_limit = None;
    let mut emptied_folders = HashSet::new();
    if args.unmapped_files.is_some() {
        let bucket = unmapped_services
            .as_mut()
            .context("Cache file index missing during unmapped files run")?;
        if let Some(service) = args.unmapped_service.as_deref() {
            retain_unmapped_service(&mut eligible, bucket, service);
        }
        let is_remove = remove_limits.is_some();
        let mut outcome = run_unmapped_files(
            &cache_dir,
            &eligible,
            bucket,
            remove_limits,
            progress_path.as_deref(),
            &reporter,
        )?;
        if is_remove {
            unmapped_removed_files = Some(outcome.removal.deleted_files as u64);
            unmapped_removed_bytes = Some(outcome.removal.bytes_freed);
            unmapped_remove_failures = Some(
                (outcome.removal.permission_errors + outcome.removal.undeleted_files) as u64,
            );
            unmapped_over_limit = Some(outcome.over_limit);
            emptied_folders = std::mem::take(&mut outcome.removal.parent_dirs);
        } else {
            unmapped_eligible = Some(outcome.eligible_groups);
        }
    }

    let report = DetectionReport {
        total_games_detected: detected_games.len(),
        total_services_detected: detected_services.len(),
        indexed_cache_files,
        scanned_files,
        scanned_bytes,
        unreadable_cache_items,
        games: detected_games,
        services: detected_services,
        unmapped_services,
        unmapped_eligible,
        unmapped_removed_files,
        unmapped_removed_bytes,
        unmapped_remove_failures,
        unmapped_over_limit,
    };

    // Writing output (92-100%)
    write_report_and_remove_folders(
        &cache_dir,
        &output_json,
        &report,
        emptied_folders,
        progress_path.as_deref(),
        &reporter,
    )?;

    let epic_game_count = report.games.iter().filter(|g| g.epic_app_id.is_some()).count();
    // Named (Blizzard/Riot) games: SteamAppId 0, no EpicAppId, but carry a non-steam service.
    let named_game_count = report
        .games
        .iter()
        .filter(|g| {
            g.epic_app_id.is_none()
                && g.steam_app_id == 0
                && g.service.as_deref().map(|s| s != "steam").unwrap_or(false)
        })
        .count();
    let steam_game_count = report.total_games_detected - epic_game_count - named_game_count;

    eprintln!("\n=== Detection Summary ===");
    eprintln!("Steam games with cache files: {}", steam_game_count);
    eprintln!("Epic games with cache files: {}", epic_game_count);
    eprintln!("Named (Blizzard/Riot) games with cache files: {}", named_game_count);
    eprintln!("Total games with cache files: {}", report.total_games_detected);
    eprintln!("Services with cache files: {}", report.total_services_detected);
    eprintln!("Total cache files: {}", total_files_found + service_files_found);
    eprintln!("Total cache size: {:.2} GB", (total_bytes_found + service_bytes_found) as f64 / 1_073_741_824.0);
    eprintln!("Report saved to: {}", output_json.display());

    // Final completion progress
    write_progress(
        progress_path.as_deref(),
        "completed",
        "signalr.gameDetect.complete.default",
        json!({ "totalGames": report.total_games_detected, "totalServices": report.total_services_detected }),
        100.0,
        report.total_games_detected,
        report.total_games_detected,
    )?;
    reporter.emit_complete("signalr.gameDetect.complete.default", json!({ "totalGames": report.total_games_detected, "totalServices": report.total_services_detected }));

    Ok(())
    }.await;
    progress_events::finish_or_exit(&reporter, "signalr.gameDetect.error.fatal", result);
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use clap::CommandFactory;
    use lancache_processor::cache_structural_scanner::MIN_STABLE_AGE_SECONDS;

    #[test]
    fn a_riotgames_game_stores_its_key_in_the_riot_column() {
        for service in ["riot", "riotgames"] {
            let mut info = GameCacheInfo {
                steam_app_id: 0,
                game_name: "League of Legends".to_string(),
                is_unresolved_depot: false,
                cache_files_found: 1,
                total_size_bytes: 1,
                depot_ids: Vec::new(),
                sample_urls: Vec::new(),
                service: Some(service.to_string()),
                epic_app_id: None,
                battle_net_app_id: None,
                riot_app_id: None,
                xbox_app_id: None,
                slice_sizes: None,
            };
            set_store_app_id(&mut info, service, "league_of_legends");
            assert_eq!(info.riot_app_id.as_deref(), Some("league_of_legends"), "{service}");
        }
    }

    fn write_cache_file(root: &Path, digest: u128, key: &str, body: &str) {
        let path = cache_utils::cache_path_for_digest(root, digest);
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        let mut file = fs::File::create(&path).unwrap();
        write!(file, "KEY: {key}\n{body}").unwrap();
    }

    #[test]
    fn unmapped_bucket_holds_the_cache_files_no_detection_row_claimed() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        fs::create_dir_all(&root).unwrap();
        write_cache_file(&root, 1, "steam/depot/1/chunk/a", "body-a");
        write_cache_file(&root, 2, "epicgames/Builds/b", "body-bb");
        let index = HashMap::from([(1u128, 6u64), (2u128, 7u64)]);
        // Digest 1 is what the rows above already claimed and sized; only digest 2 is left.
        let claimed = HashSet::from([1u128]);

        let mut games = Vec::new();
        let mut services = Vec::new();
        let bucket = detect_unmapped_services(
            &root,
            Some(&index),
            &mut games,
            &mut services,
            &LateAttribution::default(),
            &claimed,
            None,
            &ProgressReporter::new(false),
            None,
        )
        .unwrap()
        .unwrap();

        assert_eq!(bucket.len(), 1);
        assert_eq!(bucket[0].service, "epicgames");
        assert_eq!(bucket[0].file_count, 1);
        assert_eq!(bucket[0].total_bytes, 7);
        assert_eq!(bucket[0].sample_urls, vec!["epicgames/Builds/b"]);
    }

    #[test]
    fn unmapped_bucket_groups_an_unreadable_key_under_unknown() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let path = cache_utils::cache_path_for_digest(&root, 1);
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(&path, "no key header here").unwrap();
        let index = HashMap::from([(1u128, 18u64)]);

        let bucket = detect_unmapped_services(
            &root,
            Some(&index),
            &mut Vec::new(),
            &mut Vec::new(),
            &LateAttribution::default(),
            &HashSet::new(),
            None,
            &ProgressReporter::new(false),
            None,
        )
        .unwrap()
        .unwrap();

        assert_eq!(bucket.len(), 1);
        assert_eq!(bucket[0].service, "unknown");
        assert!(bucket[0].sample_urls.is_empty());
    }

    #[test]
    fn unmapped_bucket_keeps_at_most_five_sample_urls_per_service() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        fs::create_dir_all(&root).unwrap();
        let mut index = HashMap::new();
        for digest in 1u128..=6 {
            write_cache_file(&root, digest, &format!("steam/depot/{digest}"), "body");
            index.insert(digest, 10u64);
        }

        let bucket = detect_unmapped_services(
            &root,
            Some(&index),
            &mut Vec::new(),
            &mut Vec::new(),
            &LateAttribution::default(),
            &HashSet::new(),
            None,
            &ProgressReporter::new(false),
            None,
        )
        .unwrap()
        .unwrap();

        assert_eq!(bucket.len(), 1);
        assert_eq!(bucket[0].file_count, 6);
        assert_eq!(bucket[0].sample_urls.len(), 5);
    }

    #[test]
    fn an_unclaimed_slice_behind_a_wide_hole_joins_its_owner_row() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        fs::create_dir_all(&root).unwrap();
        // A mid-object slice (chunk 493) the consecutive-miss walk can never reach.
        let base =
            cache_utils::object_key_base("wsus", "/filestreamingservice/files/guid").unwrap();
        let key = format!("{base}bytes=517996544-519045119");
        write_cache_file(&root, 7, &key, "slice-body");
        let index = HashMap::from([(7u128, 41u64)]);

        let mut late = LateAttribution::default();
        register_late_owner(
            &mut late,
            LateOwner::Service {
                service_name: "wsus".to_string(),
            },
            &[(
                "wsus".to_string(),
                "/filestreamingservice/files/guid".to_string(),
                0,
            )],
        );

        let mut games = Vec::new();
        let mut services = Vec::new();
        let bucket = detect_unmapped_services(
            &root,
            Some(&index),
            &mut games,
            &mut services,
            &late,
            &HashSet::new(),
            None,
            &ProgressReporter::new(false),
            None,
        )
        .unwrap()
        .unwrap();

        assert!(bucket.is_empty(), "{bucket:?}");
        assert!(games.is_empty());
        assert_eq!(services.len(), 1);
        assert_eq!(services[0].service_name, "wsus");
        assert_eq!(services[0].cache_files_found, 1);
        assert_eq!(services[0].total_size_bytes, 41);
    }

    #[test]
    fn a_late_attributed_named_game_gets_a_row_created_when_its_walk_claimed_nothing() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        fs::create_dir_all(&root).unwrap();
        let base = cache_utils::object_key_base("blizzard", "/tpr/osi/data/aa/bb/archive").unwrap();
        write_cache_file(&root, 9, &format!("{base}bytes=52428800-53477375"), "slice");
        let index = HashMap::from([(9u128, 12u64)]);

        // A regional or `battlenet`-named Blizzard service keeps its product code in the
        // Battle.net column too.
        for service in ["blizzard", "blizzard-eu", "battlenet"] {
            let mut late = LateAttribution::default();
            register_late_owner(
                &mut late,
                LateOwner::NamedGame {
                    service: service.to_string(),
                    game_name: "Overwatch".to_string(),
                    game_key: "pro".to_string(),
                },
                &[(
                    "blizzard".to_string(),
                    "/tpr/osi/data/aa/bb/archive".to_string(),
                    0,
                )],
            );

            let mut games = Vec::new();
            let mut services = Vec::new();
            let bucket = detect_unmapped_services(
                &root,
                Some(&index),
                &mut games,
                &mut services,
                &late,
                &HashSet::new(),
                None,
                &ProgressReporter::new(false),
                None,
            )
            .unwrap()
            .unwrap();

            assert!(bucket.is_empty(), "{bucket:?}");
            assert_eq!(games.len(), 1);
            assert_eq!(games[0].steam_app_id, 0);
            assert_eq!(games[0].game_name, "Overwatch");
            assert_eq!(games[0].service.as_deref(), Some(service));
            assert!(games[0].epic_app_id.is_none());
            assert_eq!(games[0].battle_net_app_id.as_deref(), Some("pro"));
            assert!(games[0].riot_app_id.is_none());
            assert!(games[0].xbox_app_id.is_none());
            assert_eq!(games[0].cache_files_found, 1);
            assert_eq!(games[0].total_size_bytes, 12);
        }
    }

    #[test]
    fn cache_key_base_recovery_strips_only_real_slice_suffixes() {
        assert_eq!(
            cache_utils::cache_key_base_of("wsus/files/abytes=0-1048575"),
            "wsus/files/a"
        );
        assert_eq!(
            cache_utils::cache_key_base_of("steam/depot/1::noslice"),
            "steam/depot/1"
        );
        assert_eq!(
            cache_utils::cache_key_base_of("steam/depot/1"),
            "steam/depot/1"
        );
        // A URL genuinely ending in a bytes= lookalike without a digits-dash-digits tail
        // must NOT be truncated.
        assert_eq!(
            cache_utils::cache_key_base_of("steam/depot/bytes=broken"),
            "steam/depot/bytes=broken"
        );
    }

    #[test]
    fn an_incremental_run_reports_no_unmapped_bucket() {
        let temp = tempfile::tempdir().unwrap();

        let bucket = detect_unmapped_services(
            temp.path(),
            None,
            &mut Vec::new(),
            &mut Vec::new(),
            &LateAttribution::default(),
            &HashSet::new(),
            None,
            &ProgressReporter::new(false),
            None,
        )
        .unwrap();

        assert!(bucket.is_none());
    }

    #[test]
    fn an_unmapped_bucket_is_omitted_from_an_incremental_report() {
        let report = DetectionReport {
            total_games_detected: 0,
            total_services_detected: 0,
            indexed_cache_files: None,
            scanned_files: None,
            scanned_bytes: None,
            unreadable_cache_items: None,
            games: Vec::new(),
            services: Vec::new(),
            unmapped_services: None,
            unmapped_eligible: None,
            unmapped_removed_files: None,
            unmapped_removed_bytes: None,
            unmapped_remove_failures: None,
            unmapped_over_limit: None,
        };

        let json = serde_json::to_string(&report).unwrap();

        assert!(!json.contains("unmapped_services"), "{json}");
        assert!(!json.contains("scanned_files"), "{json}");
        assert!(!json.contains("scanned_bytes"), "{json}");
    }

    /// The report the host reads carries per-row counts and sizes and nothing per-file. A path
    /// list per row is what made a large scan's JSON hundreds of MB, read back into the host as
    /// one more copy of every path.
    #[test]
    fn a_report_row_carries_counts_and_sizes_but_no_file_paths() {
        let report = DetectionReport {
            total_games_detected: 1,
            total_services_detected: 1,
            indexed_cache_files: Some(2),
            scanned_files: Some(3),
            scanned_bytes: Some(8192),
            unreadable_cache_items: None,
            games: vec![GameCacheInfo {
                steam_app_id: 440,
                game_name: "Team Fortress 2".to_string(),
                is_unresolved_depot: false,
                cache_files_found: 2,
                total_size_bytes: 84,
                depot_ids: vec![441],
                sample_urls: vec!["steam/depot/441/chunk/a".to_string()],
                service: None,
                epic_app_id: None,
                battle_net_app_id: None,
                riot_app_id: None,
                xbox_app_id: None,
                slice_sizes: Some("1048576,8388608".to_string()),
            }],
            services: vec![ServiceCacheInfo {
                service_name: "wsus".to_string(),
                cache_files_found: 3,
                total_size_bytes: 96,
                sample_urls: vec!["wsus/files/a".to_string()],
            }],
            unmapped_services: None,
            unmapped_eligible: None,
            unmapped_removed_files: None,
            unmapped_removed_bytes: None,
            unmapped_remove_failures: None,
            unmapped_over_limit: None,
        };

        let json = serde_json::to_string(&report).unwrap();

        assert!(json.contains("\"steam_app_id\":440"), "{json}");
        assert!(json.contains("\"slice_sizes\":\"1048576,8388608\""), "{json}");
        assert!(json.contains("\"depot_ids\":[441]"), "{json}");
        assert!(json.contains("\"service_name\":\"wsus\""), "{json}");
        assert!(json.contains("\"cache_files_found\":3"), "{json}");
        assert!(json.contains("\"total_size_bytes\":96"), "{json}");
        assert!(json.contains("\"indexed_cache_files\":2"), "{json}");
        assert!(json.contains("\"scanned_files\":3"), "{json}");
        assert!(json.contains("\"scanned_bytes\":8192"), "{json}");
        assert!(!json.contains("cache_file_paths"), "{json}");
    }

    #[cfg(unix)]
    #[test]
    fn a_game_under_a_linked_cache_folder_is_counted() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let other_disk = temp.path().join("other-disk");
        fs::create_dir_all(&root).unwrap();
        fs::create_dir_all(&other_disk).unwrap();
        // Digest 0xab lands in the 2-hex folder "ab"; that folder is a link to another disk.
        let digest = 0xabu128;
        write_cache_file(&other_disk, digest, "steam/depot/1/chunk/a", "0123456789");
        std::os::unix::fs::symlink(other_disk.join("ab"), root.join("ab")).unwrap();

        let on_disk = cache_utils::allocated_size(
            &fs::metadata(cache_utils::cache_path_for_digest(&other_disk, digest)).unwrap(),
        );

        let (index, _, _, _) =
            scan_cache_directory(&root, None, &Arc::new(ProgressReporter::new(false)));

        assert_eq!(index.get(&digest), Some(&on_disk));
    }

    #[cfg(unix)]
    #[test]
    fn a_linked_cache_folder_with_no_target_is_counted_as_unreadable() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        fs::create_dir_all(&root).unwrap();
        write_cache_file(&root, 0xabu128, "steam/depot/1/chunk/a", "0123456789");
        // A 2-hex folder linked to a disk that is not mounted may hold cache files the walk cannot read.
        std::os::unix::fs::symlink(temp.path().join("unmounted"), root.join("cd")).unwrap();

        let (index, unreadable, _, _) =
            scan_cache_directory(&root, None, &Arc::new(ProgressReporter::new(false)));

        assert_eq!(index.len(), 1);
        assert_eq!(unreadable, 1);
    }

    /// The walk's card counts files and GB while the walk runs, at the walk's own 5%, and the
    /// walk returns only after its last tick is written, so nothing rewrites the file afterward.
    #[test]
    fn the_cache_walk_writes_a_growing_count_and_returns_after_its_last_tick() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let progress = temp.path().join("progress.json");
        // The test tick is 2 ms; a walk over this many files spans several of them.
        let file_count = 20_000;
        for digest in 1..=file_count as u128 {
            write_cache_file(&root, digest, "steam/depot/1/chunk/a", "body");
        }
        fs::write(
            cache_utils::cache_path_for_digest(&root, 1).with_file_name("not-an-md5-name"),
            "body",
        )
        .unwrap();

        let walking = Arc::new(AtomicBool::new(true));
        let watcher = {
            let walking = Arc::clone(&walking);
            let progress = progress.clone();
            thread::spawn(move || {
                let mut counts: Vec<u64> = Vec::new();
                while walking.load(Ordering::Relaxed) {
                    let Ok(text) = fs::read_to_string(&progress) else {
                        continue;
                    };
                    let Ok(written) = serde_json::from_str::<serde_json::Value>(&text) else {
                        // On Windows this read's own open handle makes the writer's rename fail,
                        // and `write_file_atomic` then copies over the file, which truncates it
                        // before writing, so a read can land on a cut file. A rename on Unix
                        // replaces the file whole, so a cut read there is a fault.
                        assert!(cfg!(windows), "a progress read saw a cut file: {text:?}");
                        continue;
                    };
                    assert_eq!(written["stageKey"], "signalr.gameDetect.scan.counting");
                    assert_eq!(written["percentComplete"], 5.0);
                    assert!(written["context"]["gbScanned"].is_f64(), "{written}");
                    let files = written["context"]["filesScanned"].as_u64().unwrap();
                    if counts.last() != Some(&files) {
                        counts.push(files);
                    }
                }
                counts
            })
        };

        let (index, _, scanned_files, scanned_bytes) = scan_cache_directory(
            &root,
            Some(&progress),
            &Arc::new(ProgressReporter::new(false)),
        );
        walking.store(false, Ordering::Relaxed);
        let counts = watcher.join().unwrap();

        // Every file entry counts, the foreign name included; bytes are the indexed files' sizes.
        assert_eq!(index.len(), file_count);
        assert_eq!(scanned_files, file_count + 1);
        assert_eq!(scanned_bytes, index.values().sum::<u64>());
        let during_walk: Vec<&u64> = counts.iter().filter(|&&files| files < scanned_files as u64).collect();
        assert!(during_walk.len() >= 2, "counts seen while walking: {counts:?}");
        assert!(counts.windows(2).all(|pair| pair[0] < pair[1]), "{counts:?}");

        let last_tick = fs::read_to_string(&progress).unwrap();
        let written: serde_json::Value = serde_json::from_str(&last_tick).unwrap();
        assert_eq!(written["stageKey"], "signalr.gameDetect.scan.counting");
        assert_eq!(written["context"]["filesScanned"], scanned_files);
        assert_eq!(
            written["context"]["gbScanned"],
            (scanned_bytes as f64 / 1_073_741_824.0 * 10.0).round() / 10.0
        );
        assert_eq!(written_percent(&progress), 5.0);
        // Many test ticks long: a monitor still running would rewrite the file's timestamp.
        thread::sleep(Duration::from_millis(100));
        assert_eq!(fs::read_to_string(&progress).unwrap(), last_tick);
    }

    fn set_age(path: &Path, modified: SystemTime) {
        fs::File::options()
            .write(true)
            .open(path)
            .unwrap()
            .set_modified(modified)
            .unwrap();
    }

    /// A file named by the md5 of its own key, last changed long enough ago to be removable.
    fn write_aged_file(root: &Path, key: &str, body: &str) -> u128 {
        let digest = cache_utils::calculate_md5_digest(key);
        write_cache_file(root, digest, key, body);
        set_age(
            &cache_utils::cache_path_for_digest(root, digest),
            SystemTime::now() - Duration::from_secs(MIN_STABLE_AGE_SECONDS + 1),
        );
        digest
    }

    /// The eligible list and bucket `detect_unmapped_services` builds for these files.
    fn detect_eligible(
        root: &Path,
        digests: &[u128],
        claimed: &HashSet<u128>,
    ) -> (Vec<EligibleFile>, Vec<UnmappedService>) {
        let index: HashMap<u128, u64> = digests
            .iter()
            .map(|digest| {
                let path = cache_utils::cache_path_for_digest(root, *digest);
                (*digest, fs::metadata(path).unwrap().len())
            })
            .collect();
        let mut eligible = Vec::new();
        let bucket = detect_unmapped_services(
            root,
            Some(&index),
            &mut Vec::new(),
            &mut Vec::new(),
            &LateAttribution::default(),
            claimed,
            None,
            &ProgressReporter::new(false),
            Some(&mut eligible),
        )
        .unwrap()
        .unwrap();
        (eligible, bucket)
    }

    fn remove_everything(
        root: &Path,
        eligible: &[EligibleFile],
        bucket: &mut Vec<UnmappedService>,
    ) -> UnmappedFilesOutcome {
        run_unmapped_files(
            root,
            eligible,
            bucket,
            Some(RemoveLimits {
                max_files: 100,
                max_bytes: 1_000_000,
            }),
            None,
            &ProgressReporter::new(false),
        )
        .unwrap()
    }

    #[test]
    fn unmapped_flags_refuse_incremental_and_partial_runs() {
        Args::command().debug_assert();
        let remove = [
            "cache_game_detect",
            "/cache",
            "out.json",
            "--unmapped-files",
            "remove",
            "--max-files",
            "1",
            "--max-bytes",
            "1",
        ];
        assert!(Args::try_parse_from(remove).is_ok());

        for extra in ["--incremental", "--skip-service-scan"] {
            let mut arguments = remove.to_vec();
            arguments.push(extra);
            assert!(Args::try_parse_from(arguments).is_err(), "{extra}");
        }
        let mut with_excluded_ids = remove.to_vec();
        with_excluded_ids.insert(3, "excluded.json");
        assert!(Args::try_parse_from(with_excluded_ids).is_err());

        let limit_without_run = ["cache_game_detect", "/cache", "out.json", "--max-files", "1"];
        assert!(Args::try_parse_from(limit_without_run).is_err());
    }

    #[test]
    fn remove_mode_keeps_claimed_files() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let claimed_digest = write_aged_file(&root, "steam/depot/1/chunk/claimed", "claimed");
        let unclaimed_digest = write_aged_file(&root, "steam/depot/1/chunk/unclaimed", "unclaimed");
        let claimed = HashSet::from([claimed_digest]);

        let (eligible, mut bucket) =
            detect_eligible(&root, &[claimed_digest, unclaimed_digest], &claimed);
        let outcome = remove_everything(&root, &eligible, &mut bucket);

        assert_eq!(outcome.removal.deleted_files, 1);
        assert!(cache_utils::cache_path_for_digest(&root, claimed_digest).exists());
        assert!(!cache_utils::cache_path_for_digest(&root, unclaimed_digest).exists());
    }

    #[test]
    fn remove_mode_skips_recent_files() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let key = "steam/depot/1/chunk/recent";
        let digest = cache_utils::calculate_md5_digest(key);
        write_cache_file(&root, digest, key, "body");
        let path = cache_utils::cache_path_for_digest(&root, digest);
        let long_ago = SystemTime::now() - Duration::from_secs(MIN_STABLE_AGE_SECONDS + 1);

        // Written now: not eligible, so it stays.
        let (eligible, mut bucket) = detect_eligible(&root, &[digest], &HashSet::new());
        assert!(eligible.is_empty());
        remove_everything(&root, &eligible, &mut bucket);
        assert!(path.exists());

        // Listed while old, then written again before its turn: the delete re-checks the age.
        set_age(&path, long_ago);
        let (eligible, mut bucket) = detect_eligible(&root, &[digest], &HashSet::new());
        assert_eq!(eligible.len(), 1);
        set_age(&path, SystemTime::now());
        let outcome = remove_everything(&root, &eligible, &mut bucket);
        assert_eq!(outcome.removal.deleted_files, 0);
        assert!(path.exists());

        // Old enough: removed.
        set_age(&path, long_ago);
        let outcome = remove_everything(&root, &eligible, &mut bucket);
        assert_eq!(outcome.removal.deleted_files, 1);
        assert!(!path.exists());
    }

    #[test]
    fn count_mode_deletes_nothing_and_reports_eligible() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let first = write_aged_file(&root, "steam/depot/1/chunk/a", "aaa");
        let second = write_aged_file(&root, "steam/depot/1/chunk/b", "bbbbb");
        let (eligible, mut bucket) = detect_eligible(&root, &[first, second], &HashSet::new());

        let outcome = run_unmapped_files(
            &root,
            &eligible,
            &mut bucket,
            None,
            None,
            &ProgressReporter::new(false),
        )
        .unwrap();

        let first_path = cache_utils::cache_path_for_digest(&root, first);
        let second_path = cache_utils::cache_path_for_digest(&root, second);
        assert!(first_path.exists());
        assert!(second_path.exists());
        assert_eq!(outcome.removal.deleted_files, 0);
        assert!(!outcome.over_limit);
        assert_eq!(outcome.eligible_groups.len(), 1);
        assert_eq!(outcome.eligible_groups[0].service, "steam");
        assert_eq!(outcome.eligible_groups[0].file_count, 2);
        let expected_bytes =
            fs::metadata(&first_path).unwrap().len() + fs::metadata(&second_path).unwrap().len();
        assert_eq!(outcome.eligible_groups[0].total_bytes, expected_bytes);
        assert_eq!(bucket[0].file_count, 2);
    }

    #[test]
    fn eligible_files_count_under_their_own_service_group() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let steam = write_aged_file(&root, "steam/depot/1/chunk/a", "aaa");
        let epic = write_aged_file(&root, "epicgames/Builds/b", "bbbbbbb");
        let (eligible, mut bucket) = detect_eligible(&root, &[steam, epic], &HashSet::new());

        let outcome = run_unmapped_files(
            &root,
            &eligible,
            &mut bucket,
            None,
            None,
            &ProgressReporter::new(false),
        )
        .unwrap();

        let groups: Vec<(&str, u64, u64)> = outcome
            .eligible_groups
            .iter()
            .map(|group| (group.service.as_str(), group.file_count, group.total_bytes))
            .collect();
        let size = |digest: u128| {
            fs::metadata(cache_utils::cache_path_for_digest(&root, digest))
                .unwrap()
                .len()
        };
        assert_eq!(
            groups,
            vec![("epicgames", 1, size(epic)), ("steam", 1, size(steam))]
        );
    }

    #[test]
    fn remove_mode_over_limit_deletes_nothing() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let digests: Vec<u128> = (0..3)
            .map(|number| write_aged_file(&root, &format!("steam/depot/1/chunk/{number}"), "body"))
            .collect();
        let (eligible, mut bucket) = detect_eligible(&root, &digests, &HashSet::new());

        for (max_files, max_bytes) in [(2, 1_000_000), (100, 1)] {
            let outcome = run_unmapped_files(
                &root,
                &eligible,
                &mut bucket,
                Some(RemoveLimits {
                    max_files,
                    max_bytes,
                }),
                None,
                &ProgressReporter::new(false),
            )
            .unwrap();

            assert!(outcome.over_limit);
            assert_eq!(outcome.removal.deleted_files, 0);
            for digest in &digests {
                assert!(cache_utils::cache_path_for_digest(&root, *digest).exists());
            }
            assert_eq!(bucket[0].file_count, 3);
        }
    }

    fn written_percent(progress: &Path) -> f64 {
        let written: serde_json::Value =
            serde_json::from_str(&fs::read_to_string(progress).unwrap()).unwrap();
        written["percentComplete"].as_f64().unwrap()
    }

    #[test]
    fn remove_mode_stops_short_of_100_after_removing_every_emptied_folder() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let progress = temp.path().join("progress.json");
        // Enough files to spread over more than one 500-folder batch.
        let digests: Vec<u128> = (0..1200)
            .map(|number| write_aged_file(&root, &format!("steam/depot/1/chunk/{number}"), "body"))
            .collect();
        let (eligible, mut bucket) = detect_eligible(&root, &digests, &HashSet::new());

        let mut outcome = run_unmapped_files(
            &root,
            &eligible,
            &mut bucket,
            Some(RemoveLimits {
                max_files: 1200,
                max_bytes: u64::MAX,
            }),
            Some(&progress),
            &ProgressReporter::new(false),
        )
        .unwrap();
        assert_eq!(outcome.removal.deleted_files, 1200);
        assert_eq!(written_percent(&progress), 95.5);

        let report = temp.path().join("report.json");
        write_report_and_remove_folders(
            &root,
            &report,
            &json!({ "deleted": 1200 }),
            std::mem::take(&mut outcome.removal.parent_dirs),
            Some(&progress),
            &ProgressReporter::new(false),
        )
        .unwrap();

        assert!(report.exists());
        assert_eq!(fs::read_dir(&root).unwrap().count(), 0);
        // The last write comes after the folders are gone, and the host owns 100%.
        assert_eq!(written_percent(&progress), 99.0);

        // Nothing eligible: no delete and no folder to remove, and still no 100%.
        let outcome = run_unmapped_files(
            &root,
            &[],
            &mut Vec::new(),
            Some(RemoveLimits {
                max_files: 1200,
                max_bytes: u64::MAX,
            }),
            Some(&progress),
            &ProgressReporter::new(false),
        )
        .unwrap();
        assert_eq!(outcome.removal.deleted_files, 0);
        write_report_and_remove_folders(
            &root,
            &report,
            &json!({ "deleted": 0 }),
            outcome.removal.parent_dirs,
            Some(&progress),
            &ProgressReporter::new(false),
        )
        .unwrap();
        assert_eq!(written_percent(&progress), 92.0);
    }

    #[test]
    fn the_report_is_written_before_any_emptied_folder_is_removed() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let digests: Vec<u128> = (0..20)
            .map(|number| write_aged_file(&root, &format!("steam/depot/1/chunk/{number}"), "body"))
            .collect();
        let (eligible, mut bucket) = detect_eligible(&root, &digests, &HashSet::new());
        let outcome = remove_everything(&root, &eligible, &mut bucket);
        let folders_left = fs::read_dir(&root).unwrap().count();
        assert!(folders_left > 0);

        // A report that cannot be written stops the run before any folder goes.
        let unwritable = temp.path().join("missing").join("report.json");
        let written = write_report_and_remove_folders(
            &root,
            &unwritable,
            &json!({ "deleted": 20 }),
            outcome.removal.parent_dirs,
            None,
            &ProgressReporter::new(false),
        );

        assert!(written.is_err());
        assert_eq!(fs::read_dir(&root).unwrap().count(), folders_left);
    }

    #[test]
    fn remove_mode_requires_a_matching_key() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let long_ago = SystemTime::now() - Duration::from_secs(MIN_STABLE_AGE_SECONDS + 1);

        let no_key = 5u128;
        let no_key_path = cache_utils::cache_path_for_digest(&root, no_key);
        fs::create_dir_all(no_key_path.parent().unwrap()).unwrap();
        fs::write(&no_key_path, "no key header here").unwrap();
        set_age(&no_key_path, long_ago);

        let other_name = 6u128;
        write_cache_file(&root, other_name, "steam/depot/1/chunk/other", "body");
        let other_name_path = cache_utils::cache_path_for_digest(&root, other_name);
        set_age(&other_name_path, long_ago);

        let named = write_aged_file(&root, "steam/depot/1/chunk/named", "body");

        let (eligible, mut bucket) =
            detect_eligible(&root, &[no_key, other_name, named], &HashSet::new());
        let outcome = remove_everything(&root, &eligible, &mut bucket);

        assert_eq!(outcome.removal.deleted_files, 1);
        assert!(no_key_path.exists());
        assert!(other_name_path.exists());
        assert!(!cache_utils::cache_path_for_digest(&root, named).exists());
    }

    #[cfg(unix)]
    #[test]
    fn remove_mode_refuses_a_linked_cache_file() {
        let long_ago = SystemTime::now() - Duration::from_secs(MIN_STABLE_AGE_SECONDS + 1);

        // A link one folder below the top level leads out of the cache root: refused.
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let outside = temp.path().join("outside");
        fs::create_dir_all(&outside).unwrap();
        let key = "steam/depot/1/chunk/linked-inner";
        let digest = cache_utils::calculate_md5_digest(key);
        let path = cache_utils::cache_path_for_digest(&root, digest);
        let second_level = path.parent().unwrap();
        fs::create_dir_all(second_level.parent().unwrap()).unwrap();
        std::os::unix::fs::symlink(&outside, second_level).unwrap();
        let outside_file = outside.join(path.file_name().unwrap());
        fs::write(&outside_file, format!("KEY: {key}\nbody")).unwrap();
        set_age(&outside_file, long_ago);

        let (eligible, mut bucket) = detect_eligible(&root, &[digest], &HashSet::new());
        assert_eq!(eligible.len(), 1);
        let outcome = remove_everything(&root, &eligible, &mut bucket);

        assert!(outside_file.exists());
        assert_eq!(outcome.removal.deleted_files, 0);
        assert_eq!(outcome.removal.undeleted_files, 1);

        // A top-level 2-hex folder linked to another disk is followed on purpose.
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let other_disk = temp.path().join("other-disk");
        fs::create_dir_all(&root).unwrap();
        fs::create_dir_all(&other_disk).unwrap();
        let key = "steam/depot/1/chunk/linked-top";
        let digest = cache_utils::calculate_md5_digest(key);
        write_cache_file(&other_disk, digest, key, "body");
        let on_other_disk = cache_utils::cache_path_for_digest(&other_disk, digest);
        set_age(&on_other_disk, long_ago);
        let top_level = format!("{:032x}", digest)[30..].to_string();
        std::os::unix::fs::symlink(other_disk.join(&top_level), root.join(&top_level)).unwrap();

        let (eligible, mut bucket) = detect_eligible(&root, &[digest], &HashSet::new());
        let outcome = remove_everything(&root, &eligible, &mut bucket);

        assert_eq!(outcome.removal.deleted_files, 1);
        assert_eq!(outcome.removal.undeleted_files, 0);
        assert!(!on_other_disk.exists());
    }

    #[test]
    fn remove_mode_counts_a_file_gone_before_its_turn_as_gone() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let first = write_aged_file(&root, "steam/depot/1/chunk/first", "body");
        let second = write_aged_file(&root, "steam/depot/1/chunk/second", "body");
        let (eligible, mut bucket) = detect_eligible(&root, &[first, second], &HashSet::new());

        // nginx's cache manager removes a file after the pass listed it.
        fs::remove_file(cache_utils::cache_path_for_digest(&root, first)).unwrap();
        let outcome = remove_everything(&root, &eligible, &mut bucket);

        assert_eq!(
            outcome.removal.undeleted_files + outcome.removal.permission_errors,
            0
        );
        assert_eq!(outcome.removal.deleted_files, 1);
        assert!(!cache_utils::cache_path_for_digest(&root, second).exists());
        // Both files left the cache, so neither stays in the saved list.
        assert!(bucket.is_empty());
    }

    #[test]
    fn grouping_skips_a_file_gone_after_the_index_scan() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let kept = write_aged_file(&root, "steam/depot/1/chunk/kept", "body");
        let gone = write_aged_file(&root, "steam/depot/1/chunk/gone", "body");
        let index: HashMap<u128, u64> = [kept, gone]
            .iter()
            .map(|digest| {
                let path = cache_utils::cache_path_for_digest(&root, *digest);
                (*digest, fs::metadata(path).unwrap().len())
            })
            .collect();

        // nginx's cache manager removes a file between the index scan and its key read.
        fs::remove_file(cache_utils::cache_path_for_digest(&root, gone)).unwrap();
        let bucket = detect_unmapped_services(
            &root,
            Some(&index),
            &mut Vec::new(),
            &mut Vec::new(),
            &LateAttribution::default(),
            &HashSet::new(),
            None,
            &ProgressReporter::new(false),
            None,
        )
        .unwrap()
        .unwrap();

        let total_files: u64 = bucket.iter().map(|group| group.file_count).sum();
        assert_eq!(total_files, 1);
        assert!(bucket.iter().all(|group| group.service != "unknown"));
    }

    #[test]
    fn unmapped_service_flag_requires_unmapped_files_and_accepts_zero_limits() {
        let missing_action = [
            "cache_game_detect",
            "/cache",
            "out.json",
            "--unmapped-service",
            "steam",
        ];
        assert!(Args::try_parse_from(missing_action).is_err());

        let zero_limits = [
            "cache_game_detect",
            "/cache",
            "out.json",
            "--unmapped-files",
            "remove",
            "--unmapped-service",
            "steam",
            "--max-files",
            "0",
            "--max-bytes",
            "0",
        ];
        let parsed = Args::try_parse_from(zero_limits).unwrap();
        assert_eq!(parsed.unmapped_service.as_deref(), Some("steam"));
        assert_eq!(parsed.max_files, Some(0));
        assert_eq!(parsed.max_bytes, Some(0));
    }

    #[test]
    fn unmapped_service_removes_only_target_label_and_preserves_other_labels_in_bucket() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let steam_a = write_aged_file(&root, "steam/depot/1/chunk/a", "aaa");
        let steam_b = write_aged_file(&root, "steam/depot/1/chunk/b", "bbbbb");
        let epic_a = write_aged_file(&root, "epicgames/Builds/e", "ccccccc");
        let (mut eligible, mut bucket) =
            detect_eligible(&root, &[steam_a, steam_b, epic_a], &HashSet::new());

        let (epic_files, epic_bytes, epic_samples) = {
            let group = bucket.iter().find(|g| g.service == "epicgames").unwrap();
            (group.file_count, group.total_bytes, group.sample_urls.clone())
        };
        let (steam_files, steam_bytes) = {
            let group = bucket.iter().find(|g| g.service == "steam").unwrap();
            (group.file_count, group.total_bytes)
        };

        retain_unmapped_service(&mut eligible, &bucket, "steam");

        // Count mode reports only the filtered label's group.
        let count_outcome = run_unmapped_files(
            &root,
            &eligible,
            &mut bucket,
            None,
            None,
            &ProgressReporter::new(false),
        )
        .unwrap();
        assert_eq!(count_outcome.eligible_groups.len(), 1);
        assert_eq!(count_outcome.eligible_groups[0].service, "steam");
        assert_eq!(count_outcome.eligible_groups[0].file_count, 2);

        // Limits one file below the label's count report over_limit and delete nothing.
        let over_limit_outcome = run_unmapped_files(
            &root,
            &eligible,
            &mut bucket,
            Some(RemoveLimits {
                max_files: 1,
                max_bytes: steam_bytes,
            }),
            None,
            &ProgressReporter::new(false),
        )
        .unwrap();
        assert!(over_limit_outcome.over_limit);
        assert_eq!(over_limit_outcome.removal.deleted_files, 0);
        assert!(cache_utils::cache_path_for_digest(&root, steam_a).exists());
        assert!(cache_utils::cache_path_for_digest(&root, steam_b).exists());
        assert!(cache_utils::cache_path_for_digest(&root, epic_a).exists());

        // Remove with limits equal to the label's count and bytes deletes only that label's files.
        let remove_outcome = run_unmapped_files(
            &root,
            &eligible,
            &mut bucket,
            Some(RemoveLimits {
                max_files: steam_files,
                max_bytes: steam_bytes,
            }),
            None,
            &ProgressReporter::new(false),
        )
        .unwrap();
        assert!(!remove_outcome.over_limit);
        assert_eq!(
            remove_outcome.removal.deleted_files as u64,
            count_outcome.eligible_groups[0].file_count
        );
        assert!(!cache_utils::cache_path_for_digest(&root, steam_a).exists());
        assert!(!cache_utils::cache_path_for_digest(&root, steam_b).exists());
        assert!(cache_utils::cache_path_for_digest(&root, epic_a).exists());

        // The remaining bucket keeps the other label with its exact count, bytes, and samples.
        assert_eq!(bucket.len(), 1);
        assert_eq!(bucket[0].service, "epicgames");
        assert_eq!(bucket[0].file_count, epic_files);
        assert_eq!(bucket[0].total_bytes, epic_bytes);
        assert_eq!(bucket[0].sample_urls, epic_samples);
    }

    #[test]
    fn unscoped_unmapped_count_group_matches_filtered_count_and_limits_single_service_remove() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let steam_a = write_aged_file(&root, "steam/depot/1/chunk/a", "aaa");
        let steam_b = write_aged_file(&root, "steam/depot/1/chunk/b", "bbbbb");
        let epic_a = write_aged_file(&root, "epicgames/Builds/e", "ccccccc");

        let (unscoped_eligible, mut unscoped_bucket) =
            detect_eligible(&root, &[steam_a, steam_b, epic_a], &HashSet::new());
        let unscoped_count = run_unmapped_files(
            &root,
            &unscoped_eligible,
            &mut unscoped_bucket,
            None,
            None,
            &ProgressReporter::new(false),
        )
        .unwrap();
        let unscoped_steam = unscoped_count
            .eligible_groups
            .iter()
            .find(|group| group.service == "steam")
            .unwrap();

        let (mut filtered_eligible, mut filtered_bucket) =
            detect_eligible(&root, &[steam_a, steam_b, epic_a], &HashSet::new());
        retain_unmapped_service(&mut filtered_eligible, &filtered_bucket, "steam");
        let filtered_count = run_unmapped_files(
            &root,
            &filtered_eligible,
            &mut filtered_bucket,
            None,
            None,
            &ProgressReporter::new(false),
        )
        .unwrap();
        assert_eq!(filtered_count.eligible_groups.len(), 1);
        assert_eq!(
            (
                unscoped_steam.file_count,
                unscoped_steam.total_bytes,
            ),
            (
                filtered_count.eligible_groups[0].file_count,
                filtered_count.eligible_groups[0].total_bytes,
            )
        );

        let remove_outcome = run_unmapped_files(
            &root,
            &filtered_eligible,
            &mut filtered_bucket,
            Some(RemoveLimits {
                max_files: unscoped_steam.file_count,
                max_bytes: unscoped_steam.total_bytes,
            }),
            None,
            &ProgressReporter::new(false),
        )
        .unwrap();
        assert!(!remove_outcome.over_limit);
        assert_eq!(
            remove_outcome.removal.deleted_files as u64,
            unscoped_steam.file_count
        );
        assert!(!cache_utils::cache_path_for_digest(&root, steam_a).exists());
        assert!(!cache_utils::cache_path_for_digest(&root, steam_b).exists());
        assert!(cache_utils::cache_path_for_digest(&root, epic_a).exists());
    }

    #[test]
    fn unmapped_service_zero_limits_and_missing_label_behavior() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let steam = write_aged_file(&root, "steam/depot/1/chunk/only", "body");
        let (mut eligible, mut bucket) = detect_eligible(&root, &[steam], &HashSet::new());
        let bucket_before: Vec<(String, u64, u64)> = bucket
            .iter()
            .map(|g| (g.service.clone(), g.file_count, g.total_bytes))
            .collect();

        // Zero limits on a label with one eligible file: reports over_limit and deletes nothing.
        let (mut steam_eligible, mut steam_bucket) =
            detect_eligible(&root, &[steam], &HashSet::new());
        retain_unmapped_service(&mut steam_eligible, &steam_bucket, "steam");
        let one_file_zero_limit = run_unmapped_files(
            &root,
            &steam_eligible,
            &mut steam_bucket,
            Some(RemoveLimits {
                max_files: 0,
                max_bytes: 0,
            }),
            None,
            &ProgressReporter::new(false),
        )
        .unwrap();
        assert!(one_file_zero_limit.over_limit);
        assert_eq!(one_file_zero_limit.removal.deleted_files, 0);
        assert!(cache_utils::cache_path_for_digest(&root, steam).exists());

        // Zero limits on a label with no files: finishes clean and leaves every other group unchanged.
        retain_unmapped_service(&mut eligible, &bucket, "origin");
        let empty_label_outcome = run_unmapped_files(
            &root,
            &eligible,
            &mut bucket,
            Some(RemoveLimits {
                max_files: 0,
                max_bytes: 0,
            }),
            None,
            &ProgressReporter::new(false),
        )
        .unwrap();
        assert!(!empty_label_outcome.over_limit);
        assert_eq!(empty_label_outcome.removal.deleted_files, 0);
        assert!(cache_utils::cache_path_for_digest(&root, steam).exists());
        let bucket_after: Vec<(String, u64, u64)> = bucket
            .iter()
            .map(|g| (g.service.clone(), g.file_count, g.total_bytes))
            .collect();
        assert_eq!(bucket_after, bucket_before);
    }

    #[test]
    fn unmapped_service_leaves_young_and_misnamed_files_under_target_label() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let long_ago = SystemTime::now() - Duration::from_secs(MIN_STABLE_AGE_SECONDS + 1);

        let aged_ok = write_aged_file(&root, "steam/depot/1/chunk/aged", "body");

        // Young file (written now) under the target label: excluded by eligibility guard.
        let young_key = "steam/depot/1/chunk/young";
        let young_digest = cache_utils::calculate_md5_digest(young_key);
        write_cache_file(&root, young_digest, young_key, "body");
        let young_path = cache_utils::cache_path_for_digest(&root, young_digest);

        // Misnamed file (digest != md5(key)) under the target label: excluded by eligibility guard.
        let misnamed_digest = 42u128;
        write_cache_file(&root, misnamed_digest, "steam/depot/1/chunk/misnamed", "body");
        let misnamed_path = cache_utils::cache_path_for_digest(&root, misnamed_digest);
        set_age(&misnamed_path, long_ago);

        let (mut eligible, mut bucket) = detect_eligible(
            &root,
            &[aged_ok, young_digest, misnamed_digest],
            &HashSet::new(),
        );
        retain_unmapped_service(&mut eligible, &bucket, "steam");
        let outcome = remove_everything(&root, &eligible, &mut bucket);

        assert_eq!(outcome.removal.deleted_files, 1);
        assert!(!cache_utils::cache_path_for_digest(&root, aged_ok).exists());
        assert!(young_path.exists(), "young file under label must not be deleted");
        assert!(misnamed_path.exists(), "misnamed file under label must not be deleted");
    }
}
