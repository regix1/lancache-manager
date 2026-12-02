use anyhow::Result;
use clap::Parser;
use serde::Serialize;
use serde_json::json;
use sqlx::PgPool;
use sqlx::Row;
use std::collections::{HashMap, HashSet};
use std::fs;
use std::path::{Path, PathBuf};

use lancache_processor::cache_repair;
use lancache_processor::cache_utils;
use lancache_processor::cancel;
use lancache_processor::db;
use lancache_processor::progress_events;
use lancache_processor::removal_core;
use progress_events::ProgressReporter;

const SERVICE_SWEEP_STAGE_KEY: &str = "signalr.serviceRemove.cache.sweeping";

/// Service cache removal utility - removes all cache files for a specific service
#[derive(clap::Parser, Debug)]
#[command(name = "cache_service_remove")]
#[command(about = "Removes all cache files for a specific service")]
struct Args {
    /// Directory containing log files
    log_dir: String,

    /// Cache directory root (e.g., /cache or H:/cache)
    cache_dir: String,

    /// Service name to remove (e.g., steam, epic, battlenet)
    service: String,

    /// Path to output JSON report
    output_json: String,

    /// Path to progress JSON file
    progress_json: String,

    /// Cache-key recipe of the target datasource: "monolithic" (default) | "bare_metal"
    #[arg(
        long = "key-scheme",
        default_value = "monolithic",
        value_parser = ["monolithic", "bare_metal"]
    )]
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

    /// The datasource whose cache this run sweeps: only a download of that datasource holds a file
    /// there, since no two datasources share a cache root.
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
}

#[derive(Debug, Serialize)]
struct RemovalReport {
    service_name: String,
    cache_files_deleted: usize,
    total_bytes_freed: u64,
    database_entries_deleted: u64,
    /// URLs whose access.log lines of this service the host removes in its own locked step.
    /// Empty on a failed run, so its log lines stay in place.
    purge_urls: Vec<String>,
}

impl RemovalReport {
    fn partial(service: &str, cache_files_deleted: usize, total_bytes_freed: u64) -> Self {
        Self {
            service_name: service.to_string(),
            cache_files_deleted,
            total_bytes_freed,
            database_entries_deleted: 0,
            purge_urls: Vec::new(),
        }
    }

    fn completed(
        service: &str,
        cache_files_deleted: usize,
        total_bytes_freed: u64,
        urls: HashMap<String, i64>,
        kept_urls: &HashSet<String>,
    ) -> Self {
        Self {
            service_name: service.to_string(),
            cache_files_deleted,
            total_bytes_freed,
            database_entries_deleted: 0,
            purge_urls: urls
                .into_keys()
                .filter(|url| !kept_urls.contains(url))
                .collect(),
        }
    }
}

fn write_removal_report(path: &Path, report: &RemovalReport) -> Result<()> {
    fs::write(path, serde_json::to_string_pretty(report)?)?;
    Ok(())
}

/// Keep access-log and database provenance when any bare-metal candidate could not prove
/// its recipe-computed key. Otherwise a skipped cache file would become undiscoverable.
fn cache_candidate_verified_for_deletion(
    scheme: cache_utils::CacheKeyScheme,
    cache_path: &Path,
    expected_key: Option<&str>,
) -> bool {
    match scheme {
        cache_utils::CacheKeyScheme::Monolithic => true,
        cache_utils::CacheKeyScheme::BareMetal => {
            expected_key
                .and_then(|expected| cache_utils::cache_file_key_matches(cache_path, expected))
                == Some(true)
        }
    }
}

/// Returns each unique URL for the service along with the max BytesServed observed for it,
/// mirroring cache_steam_remove's (url, total_bytes) shape so the cache probe can derive a
/// real chunk count instead of always probing DEFAULT_MAX_CHUNKS candidates per URL.
async fn get_service_urls_from_db(pool: &PgPool, service: &str) -> Result<HashMap<String, i64>> {
    eprintln!("Querying database for {} URLs...", service);

    let service_lower = service.to_lowercase();

    let rows = sqlx::query(
        "SELECT \"Url\", MAX(\"BytesServed\") as max_bytes
        FROM \"LogEntries\"
        WHERE LOWER(\"Service\") = $1
        AND \"Url\" IS NOT NULL
        GROUP BY \"Url\"",
    )
    .bind(&service_lower)
    .fetch_all(pool)
    .await?;

    let mut urls = HashMap::new();
    for row in rows {
        let url: String = row.get("Url");
        // MAX() is typed nullable; a NULL aggregate means no usable size for this URL,
        // which the probe phase handles explicitly by falling back to the full probe list.
        let max_bytes: Option<i64> = row.get("max_bytes");
        urls.insert(url, max_bytes.unwrap_or(0));
    }

    eprintln!("Found {} unique URLs for service '{}'", urls.len(), service);

    Ok(urls)
}

/// Every on-disk cache slice the service's URLs cover, existence-filtered through the
/// `cache_utils` chokepoint.
///
/// All-slice existence walk (matches detection coverage) instead of the size-derived
/// candidate list, so range-served objects that log each ~1 MiB range as a separate row are
/// fully enumerated rather than truncated to slice 0. Collected as 16-byte file-name digests -
/// a steam-sized service is millions of slices, and holding a full PathBuf per slice peaked at
/// hundreds of MB. The canonical path is rebuilt per digest at deletion time (the same layout
/// the existence probe here uses).
///
/// `remove_cache_files_for_service` deletes exactly this list, so `.len()` is the count of
/// files a removal will delete and it reaches no delete loop. Deriving that number any other
/// way would compute a cache key nginx never wrote.
fn collect_cache_digests<'a>(
    cache_dir: &Path,
    service: &str,
    urls: &'a HashMap<String, i64>,
    scheme: cache_utils::CacheKeyScheme,
    slice_sizes: &[u64],
    progress: Option<&removal_core::CollectionProgress<'_>>,
    on_sweep_folder: &(dyn Fn(usize) + Sync),
) -> Result<Vec<(u128, Option<String>, &'a str)>> {
    use rayon::prelude::*;
    use std::sync::atomic::{AtomicUsize, Ordering};

    let total_urls = urls.len();
    let urls_walked = AtomicUsize::new(0);
    let last_reported_percent = AtomicUsize::new(0);
    let service_owned = service.to_string();

    let mut walked: Vec<(u128, Option<String>, &str)> = urls
        .par_iter()
        .map(|(url, _total_bytes)| {
            // A file that cannot be proven present or gone stops the removal: the walk could not
            // tell which slice size the URL uses.
            let presence = |digest: u128| {
                cache_utils::cache_file_presence(
                    cache_dir,
                    &cache_utils::cache_path_for_digest(cache_dir, digest),
                )
            };
            let digests = match scheme {
                cache_utils::CacheKeyScheme::Monolithic => {
                    cache_utils::existing_cache_digests_for_url(service, url, slice_sizes, presence)
                        .map(|found| {
                            found
                                .files
                                .into_iter()
                                .map(|digest| (digest, None, url.as_str()))
                                .collect::<Vec<_>>()
                        })
                }
                cache_utils::CacheKeyScheme::BareMetal => {
                    cache_utils::existing_bare_metal_keyed_digests_for_url(
                        service,
                        url,
                        slice_sizes,
                        presence,
                    )
                    .map(|found| {
                        found
                            .files
                            .into_iter()
                            .map(|(digest, key)| (digest, Some(key), url.as_str()))
                            .collect::<Vec<_>>()
                    })
                }
            };

            if let Some(progress) = progress {
                let walked = urls_walked.fetch_add(1, Ordering::Relaxed) + 1;
                let current_pct = (walked * 100) / total_urls;
                let prev_pct = last_reported_percent.load(Ordering::Relaxed);
                if current_pct > prev_pct
                    && last_reported_percent
                        .compare_exchange(
                            prev_pct,
                            current_pct,
                            Ordering::SeqCst,
                            Ordering::Relaxed,
                        )
                        .is_ok()
                {
                    removal_core::report_collection_progress(progress, walked, total_urls, 30.0);
                }
            }

            digests
        })
        .collect::<std::io::Result<Vec<_>>>()
        .map_err(|error| {
            anyhow::anyhow!(
                "a cache file under {} could not be checked, so this removal cannot tell which slices exist: {}",
                cache_dir.display(),
                error
            )
        })?
        .into_iter()
        .flatten()
        .collect();
    walked.sort_unstable_by(|a, b| a.2.cmp(b.2));

    // Slices behind a partial-eviction hole wider than the walk's miss tolerance are invisible
    // above; recover them from their own KEY headers so the removal covers the whole object
    // (see removal_core::key_header_residue).
    let claimed: HashSet<u128> = walked.iter().map(|(digest, _, _)| *digest).collect();
    let base_urls: HashMap<u128, &str> = urls
        .keys()
        .filter_map(|url| {
            cache_utils::object_key_base(&service_owned, url)
                .map(|base| (cache_utils::calculate_md5_digest(&base), url.as_str()))
        })
        .collect();
    let bases: HashSet<u128> = base_urls.keys().copied().collect();

    if removal_core::every_slice_claimed(
        cache_dir,
        urls.keys().map(|url| (&service_owned, url)),
        &claimed,
        slice_sizes,
    ) {
        return Ok(walked);
    }

    let mut digests = walked;
    digests.extend(
        removal_core::key_header_residue(cache_dir, &bases, &claimed, on_sweep_folder)?
            .into_iter()
            .map(|(digest, key)| {
                let url = base_urls[&cache_utils::calculate_md5_digest(cache_utils::cache_key_base_of(&key))];
                (digest, Some(key), url)
            }),
    );
    digests.sort_unstable_by(|a, b| a.2.cmp(b.2));
    Ok(digests)
}

#[allow(clippy::too_many_arguments)]
fn remove_cache_files_for_service(
    cache_dir: &Path,
    service: &str,
    urls: &HashMap<String, i64>,
    progress_path: &Path,
    reporter: &ProgressReporter,
    scheme: cache_utils::CacheKeyScheme,
    slice_sizes: &[u64],
    late_holders: Option<&dyn Fn() -> Result<HashSet<String>>>,
) -> Result<(usize, u64, usize, usize, usize)> {
    // Returns (deleted_count, bytes_freed, permission_errors, verification_skips, undeleted_files).
    use rayon::prelude::*;
    use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};

    eprintln!("Removing cache files for service '{}'...", service);
    eprintln!("Collecting cache file paths for deletion...");

    // Re-walked from disk here, inside the deleting process, so the set deleted is the set
    // that exists now rather than one an earlier pass recorded.
    let digests_to_delete =
        collect_cache_digests(cache_dir, service, urls, scheme, slice_sizes, None, &|folders| {
            // The card stays at the removal's starting 10% while the sweep reads the rest of the cache.
            let _ = removal_core::write_progress(
                progress_path,
                reporter,
                "removing_cache",
                SERVICE_SWEEP_STAGE_KEY,
                json!({ "n": folders, "total": removal_core::TOP_LEVEL_CACHE_FOLDERS }),
                10.0,
                folders,
                removal_core::TOP_LEVEL_CACHE_FOLDERS,
            );
        })?;

    let total_paths = digests_to_delete.len();
    eprintln!("Checking {} potential cache file locations...", total_paths);

    let deleted_files = AtomicUsize::new(0);
    let bytes_freed = AtomicU64::new(0);
    let permission_errors = AtomicUsize::new(0);
    let verification_skips = AtomicUsize::new(0);
    let undeleted_files = AtomicUsize::new(0);
    // Track how many paths have been checked for progress (not just deleted)
    let paths_checked = AtomicUsize::new(0);
    // Track last reported percent to avoid writing progress too frequently
    let last_reported_percent = AtomicUsize::new(0);

    let mut kept_urls: HashSet<String> = HashSet::new();
    for batch in digests_to_delete.chunks(removal_core::LATE_HOLDER_BATCH_PATHS) {
        if cancel::is_canceled() {
            break;
        }
        if let Some(late_holders) = late_holders {
            kept_urls = late_holders()?;
        }
        batch.par_iter().for_each(|(digest, expected_key, url)| {
            // Cooperative cancellation: skip remaining files if cancel was requested.
            // Already-deleted files stay deleted — consistent partial state that C# reconciles.
            if cancel::is_canceled() {
                return;
            }

            let checked = paths_checked.fetch_add(1, Ordering::Relaxed) + 1;

            if !kept_urls.contains(*url) {
                let cache_path = cache_utils::cache_path_for_digest(cache_dir, *digest);
                let present = match cache_utils::cache_file_presence(cache_dir, &cache_path) {
                    Ok(present) => present,
                    Err(e) => {
                        // Behind a folder the app cannot search, or under a linked cache folder whose disk is
                        // gone, the file may still be there, so the removal keeps the history.
                        eprintln!("  cannot check {}: {}", cache_path.display(), e);
                        undeleted_files.fetch_add(1, Ordering::Relaxed);
                        false
                    }
                };
                if present {
                    match cache_utils::safe_cache_path_under_root(cache_dir, &cache_path) {
                        Ok(_) => {
                            // Bare-metal deletion gate: the file must prove it holds the
                            // recipe-computed key. A missing expected key, unreadable header,
                            // or mismatch all fail closed. Monolithic keeps its legacy no-header path.
                            if !cache_candidate_verified_for_deletion(
                                scheme,
                                &cache_path,
                                expected_key.as_deref(),
                            ) {
                                let skips = verification_skips.fetch_add(1, Ordering::Relaxed) + 1;
                                if skips <= 5 {
                                    eprintln!(
                                        "  skipping {}: embedded KEY did not verify against the computed key",
                                        cache_path.display()
                                    );
                                }
                            } else {
                                let size = match fs::metadata(&cache_path) {
                                    Ok(metadata) => cache_utils::allocated_size(&metadata),
                                    // The file is still deleted below; only the freed-bytes total
                                    // is short by its size, so say which file it was short by.
                                    Err(e) => {
                                        eprintln!(
                                            "  Warning: could not read the size of {}, it is missing from the freed total: {}",
                                            cache_path.display(),
                                            e
                                        );
                                        0
                                    }
                                };

                                match fs::remove_file(&cache_path) {
                                    Ok(_) => {
                                        bytes_freed.fetch_add(size, Ordering::Relaxed);
                                        let count = deleted_files.fetch_add(1, Ordering::Relaxed) + 1;
                                        if count.is_multiple_of(100) {
                                            eprintln!("  Deleted {} cache files ({:.2} MB freed)...",
                                                count, bytes_freed.load(Ordering::Relaxed) as f64 / 1_048_576.0);
                                        }
                                    }
                                    Err(e) => {
                                        if e.kind() == std::io::ErrorKind::PermissionDenied {
                                            let err_count = permission_errors.fetch_add(1, Ordering::Relaxed) + 1;
                                            if err_count <= 5 {
                                                eprintln!("  ERROR: Permission denied deleting {}: {}", cache_path.display(), e);
                                            }
                                        } else if e.kind() != std::io::ErrorKind::NotFound {
                                            // A busy file, an I/O error or a read-only mount leaves the file on disk.
                                            undeleted_files.fetch_add(1, Ordering::Relaxed);
                                            eprintln!("  ERROR: Failed to delete {}: {}", cache_path.display(), e);
                                        }
                                    }
                                }
                            }
                        }
                        Err(e) => {
                            eprintln!("  skipping unsafe path {}: {}", cache_path.display(), e);
                            // The file stays on disk, so the removal must not delete its history; one that
                            // vanished first is gone.
                            if e.kind() != std::io::ErrorKind::NotFound {
                                undeleted_files.fetch_add(1, Ordering::Relaxed);
                            }
                        }
                    }
                }
            }

            // Report granular progress during the removal phase (10% - 70%).
            // Write on EITHER an integer-percent advance OR every 8th path probed, so small
            // removals still emit motion while the C# poller / SignalR can observe updates.
            if total_paths > 0 {
                let current_pct = (checked * 100) / total_paths;
                let prev_pct = last_reported_percent.load(Ordering::Relaxed);
                let advanced_percent = current_pct > prev_pct;
                let every_n_files = checked & 0x7 == 0; // every 8 paths
                if advanced_percent || every_n_files {
                    let should_write = if advanced_percent {
                        last_reported_percent
                            .compare_exchange(prev_pct, current_pct, Ordering::SeqCst, Ordering::Relaxed)
                            .is_ok()
                    } else {
                        true
                    };
                    if should_write {
                        let overall_percent = 10.0 + (checked as f64 / total_paths as f64) * 60.0;
                        let del_count = deleted_files.load(Ordering::Relaxed);
                        let _ = removal_core::write_progress(progress_path, reporter, "removing_cache", "signalr.serviceRemove.cache.file.progress", json!({ "n": del_count, "total": total_paths }), overall_percent, del_count, total_paths);
                    }
                }
            }
        });
    }

    let final_deleted = deleted_files.load(Ordering::Relaxed);
    let final_bytes = bytes_freed.load(Ordering::Relaxed);
    let final_permission_errors = permission_errors.load(Ordering::Relaxed);
    let final_verification_skips = verification_skips.load(Ordering::Relaxed);
    let final_undeleted_files = undeleted_files.load(Ordering::Relaxed);

    if final_permission_errors > 5 {
        eprintln!(
            "  ... and {} more permission errors",
            final_permission_errors - 5
        );
    }
    eprintln!(
        "Deleted {} cache files ({:.2} GB freed), {} permission errors",
        final_deleted,
        final_bytes as f64 / 1_073_741_824.0,
        final_permission_errors
    );
    if final_verification_skips > 0 {
        eprintln!(
            "Left {} file(s) untouched because their embedded KEY did not verify against the computed key",
            final_verification_skips
        );
    }

    // After the parallel deletion phase: flush partial progress on cancel, as the same pair
    // (deleted out of the paths walked) every tick above reports.
    if cancel::is_canceled() {
        let _ = removal_core::write_progress(
            progress_path,
            reporter,
            "removing_cache",
            "signalr.serviceRemove.cache.file.progress",
            json!({ "n": final_deleted, "total": total_paths }),
            10.0 + (paths_checked.load(Ordering::Relaxed) as f64 / total_paths.max(1) as f64)
                * 60.0,
            final_deleted,
            total_paths,
        );
    }

    Ok((
        final_deleted,
        final_bytes,
        final_permission_errors,
        final_verification_skips,
        final_undeleted_files,
    ))
}

#[tokio::main]
async fn main() -> Result<()> {
    cancel::install();
    let args = Args::parse();
    let key_scheme = cache_utils::CacheKeyScheme::from_config_str(&args.key_scheme);
    cache_utils::set_active_key_scheme(key_scheme);

    let log_dir = PathBuf::from(&args.log_dir);
    let cache_dir = PathBuf::from(&args.cache_dir);
    let manual_slice_size =
        cache_utils::parse_slice_size_arg(&args.slice_size).map_err(anyhow::Error::msg)?;
    let output_json = PathBuf::from(&args.output_json);
    let service = &args.service;
    let progress_path = PathBuf::from(&args.progress_json);
    let reporter = ProgressReporter::new(args.progress);

    // Whole removal routed through the single failure funnel; the permission-error abort
    // below now just `bail!`s with context instead of hand-emitting `failed` +
    // `process::exit(1)`, so finish_or_exit is the ONE place this bin's failures get emitted.
    // The block body predates rustfmt; formatting it would re-indent every line of it.
    #[rustfmt::skip]
    let result: Result<()> = async {
    eprintln!("Service Cache Removal");
    eprintln!("  Log directory: {}", log_dir.display());
    eprintln!("  Cache directory: {}", cache_dir.display());
    eprintln!("  Service: {}", service);

    // A sample read error stops the removal here, before it touches anything.
    let slice_sizes = cache_utils::slice_sizes_for_run(&cache_dir, manual_slice_size)?;

    let pool = db::create_pool().await?;

    // A count run must not announce itself as a removal: the whole point of the number is
    // that the user can trust what the confirmation says.
    let starting_stage_key = if args.count_only {
        "signalr.serviceRemove.counting.starting"
    } else {
        "signalr.serviceRemove.starting.default"
    };
    removal_core::write_progress(&progress_path, &reporter, "starting", starting_stage_key, json!({ "service": service }), 0.0, 0, 0)?;

    // Step 1: Get all URLs for this service from database
    removal_core::write_progress(&progress_path, &reporter, "querying_database", "signalr.serviceRemove.db.querying", json!({}), 5.0, 0, 0)?;
    let keep_set_boundary = if args.count_only {
        0
    } else {
        removal_core::keep_set_boundary(&pool, args.newest_log_entry_id).await?
    };
    let urls = get_service_urls_from_db(&pool, service).await?;

    // A count run stops here. It walks the same list a removal would walk, reports how many of
    // those files exist on disk, and returns before the delete loop below is reachable. A
    // service with no URLs reports zero rather than taking the no-URL exit, so the
    // confirmation always has a number to show.
    if args.count_only {
        let collection_progress = removal_core::CollectionProgress {
            progress_path: &progress_path,
            reporter: &reporter,
            stage_key: "signalr.serviceRemove.counting.progress",
        };
        let digests = collect_cache_digests(
            &cache_dir,
            service,
            &urls,
            key_scheme,
            &slice_sizes,
            Some(&collection_progress),
            &|folders| {
                removal_core::report_sweep_progress(&collection_progress, SERVICE_SWEEP_STAGE_KEY, folders)
            },
        )?;
        let cache_files_found = digests.len();
        let bytes_found = cache_utils::total_size_from_filesystem(
            digests
                .iter()
                .map(|(digest, _, _)| cache_utils::cache_path_for_digest(&cache_dir, *digest)),
        );

        fs::write(
            &output_json,
            serde_json::to_string_pretty(&removal_core::CacheFileCount {
                entity: service.to_string(),
                cache_files_found,
                bytes_found,
            })?,
        )?;
        removal_core::write_progress(&progress_path, &reporter, "completed", "signalr.serviceRemove.counting.complete", json!({ "files": cache_files_found, "service": service }), 100.0, cache_files_found, cache_files_found)?;

        eprintln!("Cache files found: {}", cache_files_found);
        return Ok(());
    }

    if urls.is_empty() {
        eprintln!("No URLs found for service '{}'", service);
        removal_core::write_progress(&progress_path, &reporter, "completed", "signalr.serviceRemove.noUrls", json!({}), 100.0, 0, 0)?;
        return Ok(());
    }

    // Step 2: Remove cache files
    let url_count = urls.len();
    removal_core::write_progress(&progress_path, &reporter, "removing_cache", "signalr.serviceRemove.cache.removing", json!({ "count": url_count }), 10.0, 0, url_count)?;
    cache_repair::prepare_receipt(&cache_dir, args.operation_id.as_deref())?;
    let late_holders = removal_core::late_holder_reader(&pool, &args.datasource, keep_set_boundary);
    let (
        cache_files_deleted,
        total_bytes_freed,
        cache_permission_errors,
        verification_skips,
        cache_undeleted_files,
    ) = remove_cache_files_for_service(
        &cache_dir,
        service,
        &urls,
        &progress_path,
        &reporter,
        key_scheme,
        &slice_sizes,
        Some(&late_holders),
    )?;

    // After cache removal: if cancellation arrived, the removal step flushed partial progress;
    // exit 0. C# re-runs reconciliation/detection after a canceled remove.
    if cancel::is_canceled() {
        eprintln!("Cancellation confirmed — flushing partial progress and exiting.");
        return Ok(());
    }

    // A failed bare-metal KEY check leaves the cache candidate untouched. Preserve its
    // access-log and database provenance, write the successfully completed cache portion,
    // and fail the logical removal so the caller can surface and retry it.
    if let Err(error) = removal_core::ensure_cache_deletions_verified(verification_skips, cache_undeleted_files) {
        let report = RemovalReport::partial(service, cache_files_deleted, total_bytes_freed);
        write_removal_report(&output_json, &report)?;
        return Err(error);
    }

    // CRITICAL: Check for permission errors before writing the success report
    if cache_permission_errors > 0 {
        let error_msg = removal_core::permission_error_message(cache_permission_errors);
        eprintln!("\n{}", error_msg);
        let report = RemovalReport::partial(service, cache_files_deleted, total_bytes_freed);
        write_removal_report(&output_json, &report)?;
        anyhow::bail!("{}", error_msg);
    }

    // Success report for the C# host. The stderr summary below stays as its fallback parse,
    // but only this JSON carries the purge targets the host's log step needs. The host deletes
    // the database rows itself, so this remover reports none. A URL a download logged during
    // the sweep requested keeps its lines for that download.
    let kept_urls = late_holders()?;
    let report = RemovalReport::completed(
        service,
        cache_files_deleted,
        total_bytes_freed,
        urls,
        &kept_urls,
    );
    write_removal_report(&output_json, &report)?;

    // The host's locked log step finishes the removal and owns the counted completion.
    removal_core::write_progress(&progress_path, &reporter, "completed", "signalr.serviceRemove.finalizing", json!({}), 100.0, cache_files_deleted, url_count)?;

    eprintln!("\n=== Removal Summary ===");
    eprintln!("Service: {}", service);
    eprintln!("Cache files deleted: {}", cache_files_deleted);
    eprintln!("Bytes freed: {:.2} GB", total_bytes_freed as f64 / 1_073_741_824.0);
    eprintln!("Database entries deleted: 0");
    eprintln!("Removal completed successfully");

    Ok(())
    }.await;
    progress_events::finish_or_exit(&reporter, "signalr.serviceRemove.error.fatal", result);
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn operation_id_argument_is_optional() {
        let base = [
            "cache_service_remove",
            "/logs",
            "/cache",
            "steam",
            "report.json",
            "progress.json",
            "--datasource",
            "default",
        ];
        let parsed = Args::try_parse_from(base).unwrap();
        assert!(parsed.operation_id.is_none());
        assert!(parsed.newest_log_entry_id.is_none());
        let mut supplied = base.to_vec();
        supplied.extend([
            "--operation-id",
            "123e4567-e89b-12d3-a456-426614174000",
            "--newest-log-entry-id=99",
        ]);
        let parsed_supplied = Args::try_parse_from(supplied).unwrap();
        assert_eq!(
            parsed_supplied.operation_id.as_deref(),
            Some("123e4567-e89b-12d3-a456-426614174000")
        );
        assert_eq!(parsed_supplied.newest_log_entry_id, Some(99));
    }

    fn write_cache_file(path: &Path, embedded_key: Option<&str>) {
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        let mut contents = b"\0\n".to_vec();
        if let Some(key) = embedded_key {
            contents.extend_from_slice(format!("KEY: {key}\n").as_bytes());
        } else {
            contents.extend_from_slice(b"cache header without a key\n");
        }
        contents.extend_from_slice(b"body");
        fs::write(path, contents).unwrap();
    }

    #[test]
    fn bare_metal_requires_an_expected_key_while_monolithic_keeps_legacy_behavior() {
        let temp = tempfile::tempdir().unwrap();
        let path = temp.path().join("cache-file");
        write_cache_file(&path, Some("expected"));

        assert!(cache_candidate_verified_for_deletion(
            cache_utils::CacheKeyScheme::Monolithic,
            &path,
            None,
        ));
        assert!(!cache_candidate_verified_for_deletion(
            cache_utils::CacheKeyScheme::BareMetal,
            &path,
            None,
        ));
        assert!(cache_candidate_verified_for_deletion(
            cache_utils::CacheKeyScheme::BareMetal,
            &path,
            Some("expected"),
        ));
    }

    #[test]
    fn verification_skip_is_counted_and_still_completes_progress_accounting() {
        let temp = tempfile::tempdir().unwrap();
        let service = "steam";
        let url = "/depot/1/chunk/abcdef";
        let expected_key = cache_utils::bare_metal_object_key_base(service, url).unwrap();
        let cache_path = cache_utils::cache_path_for_digest(
            temp.path(),
            cache_utils::calculate_md5_digest(&expected_key),
        );
        write_cache_file(&cache_path, Some("wrong-key"));

        let progress_path = temp.path().join("progress.json");
        let urls = HashMap::from([(url.to_string(), 0_i64)]);
        let (deleted, bytes, permission_errors, verification_skips, undeleted_files) =
            remove_cache_files_for_service(
                temp.path(),
                service,
                &urls,
                &progress_path,
                &ProgressReporter::new(false),
                cache_utils::CacheKeyScheme::BareMetal,
                &[cache_utils::DEFAULT_SLICE_SIZE],
                None,
            )
            .unwrap();

        assert!(cache_path.exists(), "unverified file must remain untouched");
        assert_eq!(
            (
                deleted,
                bytes,
                permission_errors,
                verification_skips,
                undeleted_files
            ),
            (0, 0, 0, 1, 0)
        );
        let progress: serde_json::Value =
            serde_json::from_slice(&fs::read(progress_path).unwrap()).unwrap();
        assert_eq!(progress["percentComplete"].as_f64(), Some(70.0));
        assert_eq!(progress["totalFiles"].as_u64(), Some(1));
    }

    #[test]
    fn verification_skips_write_a_partial_report_and_block_log_and_database_removal() {
        assert!(removal_core::ensure_cache_deletions_verified(0, 0).is_ok());
        let error = removal_core::ensure_cache_deletions_verified(2, 0)
            .unwrap_err()
            .to_string();
        assert!(error.contains("2 file(s)"));
        assert!(error.contains("access logs, and database records were left intact"));

        let temp = tempfile::tempdir().unwrap();
        let report_path = temp.path().join("report.json");
        write_removal_report(&report_path, &RemovalReport::partial("steam", 3, 4096)).unwrap();
        let report: serde_json::Value =
            serde_json::from_slice(&fs::read(report_path).unwrap()).unwrap();
        assert_eq!(report["service_name"], "steam");
        assert_eq!(report["cache_files_deleted"], 3);
        assert_eq!(report["total_bytes_freed"], 4096);
        assert_eq!(report["purge_urls"], serde_json::json!([]));
        assert_eq!(report["database_entries_deleted"], 0);
    }

    #[test]
    fn counting_leaves_every_file_in_place_and_matches_what_the_removal_deletes() {
        let temp = tempfile::tempdir().unwrap();
        let service = "steam";
        // A query string is the case that made earlier probes disagree with nginx: the access
        // log keeps it, the cache key does not. Both the count and the delete go through
        // cache_utils, so they must agree on it.
        let url = "/depot/1/chunk/abcdef?token=xyz";
        let no_range = cache_utils::calculate_cache_path_no_range(temp.path(), service, url);
        let noslice = cache_utils::calculate_cache_path_noslice(temp.path(), service, url);
        write_cache_file(&no_range, None);
        write_cache_file(&noslice, None);

        let urls = HashMap::from([(url.to_string(), 0_i64)]);
        let counted = collect_cache_digests(
            temp.path(),
            service,
            &urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            None,
            &|_| {},
        )
        .unwrap()
        .len();

        assert_eq!(counted, 2);
        assert!(no_range.exists(), "counting must not delete anything");
        assert!(noslice.exists(), "counting must not delete anything");

        let (deleted, _bytes, permission_errors, verification_skips, undeleted_files) =
            remove_cache_files_for_service(
                temp.path(),
                service,
                &urls,
                &temp.path().join("progress.json"),
                &ProgressReporter::new(false),
                cache_utils::CacheKeyScheme::Monolithic,
                &[cache_utils::DEFAULT_SLICE_SIZE],
                None,
            )
            .unwrap();

        assert_eq!(
            (
                deleted,
                permission_errors,
                verification_skips,
                undeleted_files
            ),
            (counted, 0, 0, 0)
        );
        assert!(!no_range.exists());
        assert!(!noslice.exists());
    }

    #[cfg(unix)]
    #[test]
    fn a_cache_file_that_cannot_be_deleted_is_counted_and_not_freed() {
        let temp = tempfile::tempdir().unwrap();
        let url = "/depot/1/chunk/abcdef";
        // A folder where the cache file should be: the unlink fails with "is a directory".
        let cache_path = cache_utils::calculate_cache_path_no_range(temp.path(), "steam", url);
        fs::create_dir_all(&cache_path).unwrap();
        let urls = HashMap::from([(url.to_string(), 0_i64)]);

        let outcome = remove_cache_files_for_service(
            temp.path(),
            "steam",
            &urls,
            &temp.path().join("progress.json"),
            &ProgressReporter::new(false),
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            None,
        )
        .unwrap();

        assert!(cache_path.exists());
        assert_eq!(outcome, (0, 0, 0, 0, 1));
        assert!(removal_core::ensure_cache_deletions_verified(outcome.3, outcome.4).is_err());
    }

    #[cfg(unix)]
    #[test]
    fn a_cache_file_whose_folder_is_a_file_stops_the_service_removal() {
        let temp = tempfile::tempdir().unwrap();
        let url = "/depot/1/chunk/abcdef";
        let cache_path = cache_utils::calculate_cache_path_no_range(temp.path(), "steam", url);
        // A regular file where the cache file's second-level folder should be: the presence check
        // fails with "not a directory" instead of reporting the file missing, so the walk stops
        // the removal before anything is deleted.
        let folder = cache_path.parent().unwrap();
        fs::create_dir_all(folder.parent().unwrap()).unwrap();
        fs::write(folder, b"not a folder").unwrap();
        let urls = HashMap::from([(url.to_string(), 0_i64)]);

        let error = remove_cache_files_for_service(
            temp.path(),
            "steam",
            &urls,
            &temp.path().join("progress.json"),
            &ProgressReporter::new(false),
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            None,
        )
        .unwrap_err();

        assert!(error.to_string().contains("could not be checked"), "{error}");
        assert_eq!(fs::read(folder).unwrap(), b"not a folder");
    }

    #[cfg(unix)]
    #[test]
    fn a_cache_file_under_a_linked_cache_folder_is_deleted() {
        let temp = tempfile::tempdir().unwrap();
        let other_disk = tempfile::tempdir().unwrap();
        let url = "/depot/1/chunk/abcdef";
        let cache_path = cache_utils::calculate_cache_path_no_range(temp.path(), "steam", url);
        // The cache file's 2-hex folder is a link to another disk, as cache clear supports.
        let hex_folder = cache_path.parent().unwrap().parent().unwrap().to_path_buf();
        std::os::unix::fs::symlink(other_disk.path(), &hex_folder).unwrap();
        write_cache_file(&cache_path, None);
        let urls = HashMap::from([(url.to_string(), 0_i64)]);

        let outcome = remove_cache_files_for_service(
            temp.path(),
            "steam",
            &urls,
            &temp.path().join("progress.json"),
            &ProgressReporter::new(false),
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            None,
        )
        .unwrap();

        assert!(!cache_path.exists());
        assert_eq!((outcome.0, outcome.2, outcome.3, outcome.4), (1, 0, 0, 0));
        assert!(removal_core::ensure_cache_deletions_verified(outcome.3, outcome.4).is_ok());
    }

    #[cfg(unix)]
    #[test]
    fn a_cache_file_under_a_linked_cache_folder_whose_disk_is_gone_stops_the_service_removal() {
        let temp = tempfile::tempdir().unwrap();
        let other_disk = tempfile::tempdir().unwrap();
        let url = "/depot/1/chunk/abcdef";
        let cache_path = cache_utils::calculate_cache_path_no_range(temp.path(), "steam", url);
        let hex_folder = cache_path.parent().unwrap().parent().unwrap().to_path_buf();
        std::os::unix::fs::symlink(other_disk.path(), &hex_folder).unwrap();
        write_cache_file(&cache_path, None);
        // The disk behind the link is no longer mounted: the file may still be on it, and so may
        // other slices of the object, so the slice walk stops the removal before any delete.
        fs::remove_dir_all(other_disk.path()).unwrap();
        let urls = HashMap::from([(url.to_string(), 0_i64)]);

        let error = remove_cache_files_for_service(
            temp.path(),
            "steam",
            &urls,
            &temp.path().join("progress.json"),
            &ProgressReporter::new(false),
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            None,
        )
        .unwrap_err();

        assert!(error.to_string().contains("could not be checked"), "{error}");
    }

    #[test]
    fn counting_a_service_with_no_urls_reports_zero() {
        let temp = tempfile::tempdir().unwrap();
        let counted = collect_cache_digests(
            temp.path(),
            "steam",
            &HashMap::new(),
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            None,
            &|_| {},
        )
        .unwrap()
        .len();

        assert_eq!(counted, 0);
    }

    #[test]
    fn counting_a_service_reports_the_sweep_as_its_own_stage() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let url = "/bundle/one";
        let base = cache_utils::object_key_base("riot", url).unwrap();
        let slice_key = |index: u64| {
            let start = index * cache_utils::DEFAULT_SLICE_SIZE;
            format!(
                "{base}bytes={start}-{}",
                start + cache_utils::DEFAULT_SLICE_SIZE - 1
            )
        };
        // Slice 400 sits behind a hole far wider than the forward walk's tolerance.
        let write_slice = |index: u64, contents: String| {
            let path = cache_utils::cache_path_for_digest(
                &root,
                cache_utils::calculate_md5_digest(&slice_key(index)),
            );
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, contents).unwrap();
        };
        write_slice(
            0,
            format!(
                "KEY: {}\nHTTP/1.1 206 Partial Content\r\nContent-Range: bytes 0-1048575/{}\r\n\r\nbody",
                slice_key(0),
                401 * cache_utils::DEFAULT_SLICE_SIZE
            ),
        );
        write_slice(400, format!("KEY: {}\nbody", slice_key(400)));

        let progress_path = temp.path().join("progress.json");
        let reporter = ProgressReporter::new(false);
        let progress = removal_core::CollectionProgress {
            progress_path: &progress_path,
            reporter: &reporter,
            stage_key: "signalr.serviceRemove.counting.progress",
        };
        let urls = HashMap::from([(url.to_string(), 0_i64)]);

        let counted = collect_cache_digests(
            &root,
            "riot",
            &urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            Some(&progress),
            &|folders| {
                removal_core::report_sweep_progress(&progress, SERVICE_SWEEP_STAGE_KEY, folders)
            },
        )
        .unwrap()
        .len();

        assert_eq!(counted, 2);
        let written: serde_json::Value =
            serde_json::from_slice(&fs::read(progress_path).unwrap()).unwrap();
        assert_eq!(written["stageKey"], "signalr.serviceRemove.cache.sweeping");
    }

    #[test]
    fn count_only_argument_parses_and_defaults_off() {
        let base = [
            "cache_service_remove",
            "logs",
            "cache",
            "steam",
            "report.json",
            "progress.json",
            "--datasource",
            "default",
        ];
        assert!(!Args::try_parse_from(base).unwrap().count_only);

        let with_flag = [
            "cache_service_remove",
            "logs",
            "cache",
            "steam",
            "report.json",
            "progress.json",
            "--datasource",
            "default",
            "--count-only",
        ];
        assert!(Args::try_parse_from(with_flag).unwrap().count_only);
    }

    #[test]
    fn key_scheme_argument_rejects_unknown_values() {
        let args = [
            "cache_service_remove",
            "logs",
            "cache",
            "steam",
            "report.json",
            "progress.json",
            "--datasource",
            "default",
            "--key-scheme",
            "unknown",
        ];
        let error = Args::try_parse_from(args).unwrap_err();
        assert_eq!(error.kind(), clap::error::ErrorKind::InvalidValue);
    }

    #[test]
    fn completed_report_drops_urls_held_by_late_downloads_from_purge_urls() {
        let urls = HashMap::from([
            ("/depot/1/chunk/old".to_string(), 100_i64),
            ("/depot/1/chunk/late".to_string(), 200_i64),
        ]);
        let kept_urls = HashSet::from(["/depot/1/chunk/late".to_string()]);
        let report = RemovalReport::completed("steam", 1, 4096, urls, &kept_urls);
        assert_eq!(report.purge_urls, vec!["/depot/1/chunk/old".to_string()]);
    }
}
