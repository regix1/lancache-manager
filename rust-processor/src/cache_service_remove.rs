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

    /// How to reach slices behind partial-eviction holes: "thorough" (default) | "fast"
    #[arg(long = "removal-mode", value_enum, default_value = "thorough")]
    removal_mode: removal_core::RemovalMode,

    /// Path to the per-datasource KEY-header index shared across Thorough removals.
    #[arg(long = "key-index")]
    key_index: Option<PathBuf>,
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
        urls: HashMap<(String, String), i64>,
        kept_urls: &HashSet<String>,
    ) -> Self {
        Self {
            service_name: service.to_string(),
            cache_files_deleted,
            total_bytes_freed,
            database_entries_deleted: 0,
            purge_urls: urls
                .into_keys()
                .map(|(_, url)| url)
                .filter(|url| !kept_urls.contains(url))
                .collect(),
        }
    }
}

fn write_removal_report(path: &Path, report: &RemovalReport) -> Result<()> {
    fs::write(path, serde_json::to_string_pretty(report)?)?;
    Ok(())
}

/// Returns each unique URL for the service along with the max BytesServed observed for it
/// and the distinct non-empty HttpRange values logged for Fast-mode probing, mirroring
/// cache_steam_remove's (url, total_bytes) shape so the cache probe can derive a
/// chunk count instead of always probing DEFAULT_MAX_CHUNKS candidates per URL.
async fn get_service_urls_from_db(
    pool: &PgPool,
    service: &str,
) -> Result<(HashMap<String, i64>, HashMap<String, Vec<String>>)> {
    eprintln!("Querying database for {} URLs...", service);

    let service_lower = service.to_lowercase();

    let rows = sqlx::query(
        "SELECT \"Url\", MAX(\"BytesServed\") as max_bytes,
            array_agg(DISTINCT \"HttpRange\") FILTER (WHERE \"HttpRange\" IS NOT NULL AND \"HttpRange\" <> '') as logged_ranges
        FROM \"LogEntries\"
        WHERE LOWER(\"Service\") = $1
        AND \"Url\" IS NOT NULL
        GROUP BY \"Url\"",
    )
    .bind(&service_lower)
    .fetch_all(pool)
    .await?;

    let mut urls = HashMap::new();
    let mut logged_ranges = HashMap::new();
    for row in rows {
        let url: String = row.get("Url");
        // MAX() is typed nullable; a NULL aggregate means no usable size for this URL,
        // which the probe phase handles explicitly by falling back to the full probe list.
        let max_bytes: Option<i64> = row.get("max_bytes");
        let ranges: Option<Vec<String>> = row.get("logged_ranges");
        if let Some(ranges) = ranges {
            logged_ranges.insert(url.clone(), ranges);
        }
        urls.insert(url, max_bytes.unwrap_or(0));
    }

    eprintln!("Found {} unique URLs for service '{}'", urls.len(), service);

    Ok((urls, logged_ranges))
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
    let slice_sample = cache_utils::sample_slice_sizes(&cache_dir)?;
    let slice_sizes = cache_utils::cache_slice_sizes(manual_slice_size, &slice_sample.sizes);
    let one_slice_size =
        cache_utils::cache_holds_one_slice_size(manual_slice_size, &slice_sample.sizes);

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
        removal_core::keep_set_boundary(&pool, None).await?
    } else {
        removal_core::keep_set_boundary(&pool, args.newest_log_entry_id).await?
    };
    let (urls, logged_ranges) = get_service_urls_from_db(&pool, service).await?;
    let service_urls: HashMap<(String, String), i64> = urls
        .into_iter()
        .map(|(url, bytes)| ((service.to_string(), url), bytes))
        .collect();
    let key_index = args
        .key_index
        .as_deref()
        .map(|path| (path, args.datasource.as_str()));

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
        let cache_files_found = removal_core::count_cache_files(
            &cache_dir,
            &service_urls,
            &output_json,
            service,
            key_scheme,
            &slice_sizes,
            removal_core::slice_reach(
                args.removal_mode,
                &logged_ranges,
                SERVICE_SWEEP_STAGE_KEY,
                one_slice_size,
                key_index,
            ),
            &collection_progress,
        )?;
        removal_core::write_progress(&progress_path, &reporter, "completed", "signalr.serviceRemove.counting.complete", json!({ "files": cache_files_found, "service": service }), 100.0, cache_files_found, cache_files_found)?;
        return Ok(());
    }

    if service_urls.is_empty() {
        eprintln!("No URLs found for service '{}'", service);
        removal_core::write_progress(&progress_path, &reporter, "completed", "signalr.serviceRemove.noUrls", json!({}), 100.0, 0, 0)?;
        return Ok(());
    }

    // Step 2: Remove cache files
    let url_count = service_urls.len();
    removal_core::write_progress(&progress_path, &reporter, "removing_cache", "signalr.serviceRemove.cache.removing", json!({ "count": url_count }), 10.0, 0, url_count)?;
    cache_repair::prepare_receipt(&cache_dir, args.operation_id.as_deref())?;
    let late_holders = removal_core::late_holder_reader(&pool, &args.datasource, keep_set_boundary);
    eprintln!("Removing cache files for service '{}'...", service);
    let outcome = removal_core::remove_cache_files(
        &cache_dir,
        &service_urls,
        &progress_path,
        &reporter,
        &removal_core::RemovalStageKeys {
            cache_file_progress: "signalr.serviceRemove.cache.file.progress",
        },
        removal_core::ProgressCadence::OnPercentAdvanceOrEveryEighth,
        key_scheme,
        &slice_sizes,
        removal_core::slice_reach(
            args.removal_mode,
            &logged_ranges,
            SERVICE_SWEEP_STAGE_KEY,
            one_slice_size,
            key_index,
        ),
        Some(&late_holders),
    )?;
    let (
        cache_files_deleted,
        total_bytes_freed,
        cache_permission_errors,
        verification_skips,
        cache_undeleted_files,
        unreadable_keys,
    ) = (
        outcome.deleted_files,
        outcome.bytes_freed,
        outcome.permission_errors,
        outcome.verification_skips,
        outcome.undeleted_files,
        outcome.unreadable_keys,
    );
    eprintln!(
        "Deleted {} cache files ({:.2} GB freed), {} permission errors",
        cache_files_deleted,
        total_bytes_freed as f64 / 1_073_741_824.0,
        cache_permission_errors
    );

    // After cache removal: if cancellation arrived, the removal step flushed partial progress;
    // exit 0. C# re-runs reconciliation/detection after a canceled remove.
    if cancel::is_canceled() {
        eprintln!("Cancellation confirmed — flushing partial progress and exiting.");
        return Ok(());
    }

    // A failed bare-metal KEY check leaves the cache candidate untouched. Preserve its
    // access-log and database provenance, write the successfully completed cache portion,
    // and fail the logical removal so the caller can surface and retry it.
    if let Err(error) = removal_core::ensure_cache_deletions_verified(
        verification_skips,
        cache_undeleted_files,
        unreadable_keys,
    ) {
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
    let kept_urls: HashSet<String> = late_holders()?.into_iter().map(|(_, url)| url).collect();
    let report = RemovalReport::completed(
        service,
        cache_files_deleted,
        total_bytes_freed,
        service_urls,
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

    fn service_urls_map(service: &str, urls: &[&str]) -> HashMap<(String, String), i64> {
        urls.iter()
            .map(|url| ((service.to_string(), (*url).to_string()), 0_i64))
            .collect()
    }

    fn remove_service_urls(
        cache_dir: &Path,
        service_urls: &HashMap<(String, String), i64>,
        progress_path: &Path,
        scheme: cache_utils::CacheKeyScheme,
        slice_sizes: &[u64],
        one_slice_size: bool,
    ) -> Result<removal_core::CacheRemovalOutcome> {
        removal_core::remove_cache_files(
            cache_dir,
            service_urls,
            progress_path,
            &ProgressReporter::new(false),
            &removal_core::RemovalStageKeys {
                cache_file_progress: "signalr.serviceRemove.cache.file.progress",
            },
            removal_core::ProgressCadence::OnPercentAdvanceOrEveryEighth,
            scheme,
            slice_sizes,
            removal_core::SliceReach::SweepKeyHeaders {
                stage_key: SERVICE_SWEEP_STAGE_KEY,
                one_slice_size,
                key_index: None,
            },
            None,
        )
    }

    #[test]
    fn bare_metal_requires_an_expected_key_while_monolithic_keeps_legacy_behavior() {
        let service = "steam";
        let url = "/depot/1/chunk/abcdef";
        let service_urls = service_urls_map(service, &[url]);

        let monolithic_temp = tempfile::tempdir().unwrap();
        let monolithic_path =
            cache_utils::calculate_cache_path_no_range(monolithic_temp.path(), service, url);
        write_cache_file(&monolithic_path, None);
        let monolithic = remove_service_urls(
            monolithic_temp.path(),
            &service_urls,
            &monolithic_temp.path().join("progress.json"),
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            true,
        )
        .unwrap();
        assert_eq!((monolithic.deleted_files, monolithic.verification_skips), (1, 0));

        let expected_key = cache_utils::bare_metal_object_key_base(service, url).unwrap();
        let bare_missing_temp = tempfile::tempdir().unwrap();
        let bare_missing_path = cache_utils::cache_path_for_digest(
            bare_missing_temp.path(),
            cache_utils::calculate_md5_digest(&expected_key),
        );
        write_cache_file(&bare_missing_path, None);
        let bare_missing = remove_service_urls(
            bare_missing_temp.path(),
            &service_urls,
            &bare_missing_temp.path().join("progress.json"),
            cache_utils::CacheKeyScheme::BareMetal,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            true,
        )
        .unwrap();
        assert_eq!((bare_missing.deleted_files, bare_missing.verification_skips), (0, 1));

        let bare_match_temp = tempfile::tempdir().unwrap();
        let bare_match_path = cache_utils::cache_path_for_digest(
            bare_match_temp.path(),
            cache_utils::calculate_md5_digest(&expected_key),
        );
        write_cache_file(&bare_match_path, Some(&expected_key));
        let bare_match = remove_service_urls(
            bare_match_temp.path(),
            &service_urls,
            &bare_match_temp.path().join("progress.json"),
            cache_utils::CacheKeyScheme::BareMetal,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            true,
        )
        .unwrap();
        assert_eq!((bare_match.deleted_files, bare_match.verification_skips), (1, 0));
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
        let urls = service_urls_map(service, &[url]);
        let outcome = remove_service_urls(
            temp.path(),
            &urls,
            &progress_path,
            cache_utils::CacheKeyScheme::BareMetal,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            true,
        )
        .unwrap();

        assert!(cache_path.exists(), "unverified file must remain untouched");
        assert_eq!(
            (
                outcome.deleted_files,
                outcome.bytes_freed,
                outcome.permission_errors,
                outcome.verification_skips,
                outcome.undeleted_files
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
        assert!(removal_core::ensure_cache_deletions_verified(0, 0, 0).is_ok());
        let error = removal_core::ensure_cache_deletions_verified(2, 0, 0)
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

        let urls = service_urls_map(service, &[url]);
        let counted = removal_core::collect_cache_digests(
            temp.path(),
            &urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            removal_core::SliceReach::SweepKeyHeaders {
                stage_key: SERVICE_SWEEP_STAGE_KEY,
                one_slice_size: true,
                key_index: None,
            },
            None,
            &|_, _| {},
        )
        .unwrap()
        .files
        .len();

        assert_eq!(counted, 2);
        assert!(no_range.exists(), "counting must not delete anything");
        assert!(noslice.exists(), "counting must not delete anything");

        let outcome = remove_service_urls(
            temp.path(),
            &urls,
            &temp.path().join("progress.json"),
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            true,
        )
        .unwrap();

        assert_eq!(
            (
                outcome.deleted_files,
                outcome.permission_errors,
                outcome.verification_skips,
                outcome.undeleted_files
            ),
            (counted, 0, 0, 0)
        );
        assert!(!no_range.exists());
        assert!(!noslice.exists());
    }

    #[test]
    fn service_urls_cached_at_eight_mib_and_one_mib_are_both_counted_and_removed() {
        let temp = tempfile::tempdir().unwrap();
        let service = "steam";
        let eight_mib = 8 * cache_utils::DEFAULT_SLICE_SIZE;
        let mut slice_paths = Vec::new();
        for (url, slice_size, count) in [
            ("/depot/1/chunk/eight", eight_mib, 3u64),
            ("/depot/2/chunk/one", cache_utils::DEFAULT_SLICE_SIZE, 2),
        ] {
            for chunk in 0..count {
                let start = chunk * slice_size;
                let end = start + slice_size - 1;
                let path = cache_utils::calculate_cache_path(temp.path(), service, url, start, end);
                write_cache_file(&path, Some(&format!("{service}{url}bytes={start}-{end}")));
                slice_paths.push(path);
            }
        }
        let urls = service_urls_map(service, &["/depot/1/chunk/eight", "/depot/2/chunk/one"]);

        let counted = removal_core::collect_cache_digests(
            temp.path(),
            &urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            removal_core::SliceReach::SweepKeyHeaders {
                stage_key: SERVICE_SWEEP_STAGE_KEY,
                one_slice_size: true,
                key_index: None,
            },
            None,
            &|_, _| {},
        )
        .unwrap()
        .files
        .len();
        assert_eq!(counted, 5);

        let outcome = remove_service_urls(
            temp.path(),
            &urls,
            &temp.path().join("progress.json"),
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            true,
        )
        .unwrap();
        assert_eq!(
            (
                outcome.deleted_files,
                outcome.permission_errors,
                outcome.verification_skips,
                outcome.undeleted_files
            ),
            (5, 0, 0, 0)
        );
        assert!(slice_paths.iter().all(|path| !path.exists()));
    }

    #[test]
    fn service_mixed_slice_size_object_complete_at_eight_mib_still_counts_and_deletes_one_mib_slice() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let url = "/bundle/mixed";
        let base = cache_utils::object_key_base("riot", url).unwrap();
        let eight_mib = 8 * cache_utils::DEFAULT_SLICE_SIZE;
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let slice_sizes = [eight_mib, one_mib];

        let write_slice = |key: &str, body: &str| {
            let path =
                cache_utils::cache_path_for_digest(&root, cache_utils::calculate_md5_digest(key));
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(&path, body).unwrap();
            path
        };
        let eight_zero = format!("{base}bytes=0-{}", eight_mib - 1);
        write_slice(
            &eight_zero,
            &format!(
                "KEY: {eight_zero}\nHTTP/1.1 206 Partial Content\r\nContent-Range: bytes 0-{}/{}\r\n\r\nbody",
                eight_mib - 1,
                2 * eight_mib
            ),
        );
        let eight_one = format!("{base}bytes={eight_mib}-{}", 2 * eight_mib - 1);
        write_slice(&eight_one, &format!("KEY: {eight_one}\nbody"));
        let one_twenty = format!("{base}bytes={}-{}", 20 * one_mib, 21 * one_mib - 1);
        let one_twenty_path = write_slice(&one_twenty, &format!("KEY: {one_twenty}\nbody"));

        let urls = service_urls_map("riot", &[url]);
        let counted = removal_core::collect_cache_digests(
            &root,
            &urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &slice_sizes,
            removal_core::SliceReach::SweepKeyHeaders {
                stage_key: SERVICE_SWEEP_STAGE_KEY,
                one_slice_size: false,
                key_index: None,
            },
            None,
            &|_, _| {},
        )
        .unwrap()
        .files
        .len();
        assert_eq!(counted, 3);

        let outcome = remove_service_urls(
            &root,
            &urls,
            &temp.path().join("progress.json"),
            cache_utils::CacheKeyScheme::Monolithic,
            &slice_sizes,
            false,
        )
        .unwrap();
        assert_eq!(outcome.deleted_files, 3);
        assert!(!one_twenty_path.exists());
    }

    #[cfg(unix)]
    #[test]
    fn a_cache_file_that_cannot_be_deleted_is_counted_and_not_freed() {
        let temp = tempfile::tempdir().unwrap();
        let url = "/depot/1/chunk/abcdef";
        // A folder where the cache file should be: the unlink fails with "is a directory".
        let cache_path = cache_utils::calculate_cache_path_no_range(temp.path(), "steam", url);
        fs::create_dir_all(&cache_path).unwrap();
        let urls = service_urls_map("steam", &[url]);

        let outcome = remove_service_urls(
            temp.path(),
            &urls,
            &temp.path().join("progress.json"),
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            true,
        )
        .unwrap();

        assert!(cache_path.exists());
        assert_eq!(
            (
                outcome.deleted_files,
                outcome.bytes_freed,
                outcome.permission_errors,
                outcome.verification_skips,
                outcome.undeleted_files
            ),
            (0, 0, 0, 0, 1)
        );
        assert!(removal_core::ensure_cache_deletions_verified(
            outcome.verification_skips,
            outcome.undeleted_files,
            outcome.unreadable_keys,
        )
        .is_err());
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
        let urls = service_urls_map("steam", &[url]);

        let error = remove_service_urls(
            temp.path(),
            &urls,
            &temp.path().join("progress.json"),
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            true,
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
        let urls = service_urls_map("steam", &[url]);

        let outcome = remove_service_urls(
            temp.path(),
            &urls,
            &temp.path().join("progress.json"),
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            true,
        )
        .unwrap();

        assert!(!cache_path.exists());
        assert_eq!(
            (
                outcome.deleted_files,
                outcome.permission_errors,
                outcome.verification_skips,
                outcome.undeleted_files
            ),
            (1, 0, 0, 0)
        );
        assert!(removal_core::ensure_cache_deletions_verified(
            outcome.verification_skips,
            outcome.undeleted_files,
            outcome.unreadable_keys,
        )
        .is_ok());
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
        let urls = service_urls_map("steam", &[url]);

        let error = remove_service_urls(
            temp.path(),
            &urls,
            &temp.path().join("progress.json"),
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            true,
        )
        .unwrap_err();

        assert!(error.to_string().contains("could not be checked"), "{error}");
    }

    #[test]
    fn counting_a_service_with_no_urls_reports_zero() {
        let temp = tempfile::tempdir().unwrap();
        let counted = removal_core::collect_cache_digests(
            temp.path(),
            &HashMap::new(),
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            removal_core::SliceReach::SweepKeyHeaders {
                stage_key: SERVICE_SWEEP_STAGE_KEY,
                one_slice_size: true,
                key_index: None,
            },
            None,
            &|_, _| {},
        )
        .unwrap()
        .files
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
        let urls = service_urls_map("riot", &[url]);

        let counted = removal_core::collect_cache_digests(
            &root,
            &urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            removal_core::SliceReach::SweepKeyHeaders {
                stage_key: SERVICE_SWEEP_STAGE_KEY,
                one_slice_size: true,
                key_index: None,
            },
            Some(&progress),
            &|stage_key, sweep| {
                removal_core::report_sweep_progress(&progress, stage_key, sweep)
            },
        )
        .unwrap()
        .files
        .len();

        assert_eq!(counted, 2);
        let written: serde_json::Value =
            serde_json::from_slice(&fs::read(progress_path).unwrap()).unwrap();
        assert_eq!(written["stageKey"], "signalr.serviceRemove.cache.sweeping");
        assert!(
            written["context"]["count"].as_u64().is_some(),
            "sweep count context was {}",
            written["context"]
        );
        assert!(written["context"].get("total").is_none());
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
            (
                ("steam".to_string(), "/depot/1/chunk/old".to_string()),
                100_i64,
            ),
            (
                ("steam".to_string(), "/depot/1/chunk/late".to_string()),
                200_i64,
            ),
        ]);
        let kept_urls = HashSet::from(["/depot/1/chunk/late".to_string()]);
        let report = RemovalReport::completed("steam", 1, 4096, urls, &kept_urls);
        assert_eq!(report.purge_urls, vec!["/depot/1/chunk/old".to_string()]);
    }

    #[test]
    fn removal_mode_and_key_index_arguments_parse_with_thorough_default() {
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
        let defaults = Args::try_parse_from(base).unwrap();
        assert_eq!(defaults.removal_mode, removal_core::RemovalMode::Thorough);
        assert!(defaults.key_index.is_none());

        let mut fast_args = base.to_vec();
        fast_args.extend([
            "--removal-mode",
            "fast",
            "--key-index",
            "/tmp/default.key-index",
        ]);
        let fast = Args::try_parse_from(fast_args).unwrap();
        assert_eq!(fast.removal_mode, removal_core::RemovalMode::Fast);
        assert_eq!(
            fast.key_index.as_deref(),
            Some(Path::new("/tmp/default.key-index"))
        );

        let mut thorough_args = base.to_vec();
        thorough_args.extend(["--removal-mode", "thorough"]);
        let thorough = Args::try_parse_from(thorough_args).unwrap();
        assert_eq!(thorough.removal_mode, removal_core::RemovalMode::Thorough);

        let mut invalid_args = base.to_vec();
        invalid_args.extend(["--removal-mode", "invalid"]);
        let error = Args::try_parse_from(invalid_args).unwrap_err();
        assert_eq!(error.kind(), clap::error::ErrorKind::InvalidValue);
    }

    #[test]
    fn fast_and_thorough_service_removals_reach_the_remover_through_slice_reach() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let service = "riot";
        let url = "/bundle/mode-test";
        let base = cache_utils::object_key_base(service, url).unwrap();
        let slice_size = cache_utils::DEFAULT_SLICE_SIZE;

        let slice_bounds = |index: u64| {
            let start = index * slice_size;
            (start, start + slice_size - 1)
        };
        let write_slice = |index: u64| {
            let (start, end) = slice_bounds(index);
            let key = format!("{base}bytes={start}-{end}");
            let path = cache_utils::cache_path_for_digest(
                &root,
                cache_utils::calculate_md5_digest(&key),
            );
            write_cache_file(&path, Some(&key));
            path
        };

        // Both slices sit far past the forward walk's miss tolerance with slice 0 evicted.
        let logged_path = write_slice(400);
        let unlogged_path = write_slice(450);
        let (logged_start, logged_end) = slice_bounds(400);
        let logged_ranges = HashMap::from([(
            url.to_string(),
            vec![format!("bytes={logged_start}-{logged_end}")],
        )]);
        let urls = service_urls_map(service, &[url]);
        let progress_path = temp.path().join("progress.json");

        // Fast mode probes only the logged range through slice_reach without sweeping the cache.
        let fast_reach = removal_core::slice_reach(
            removal_core::RemovalMode::Fast,
            &logged_ranges,
            SERVICE_SWEEP_STAGE_KEY,
            true,
            None,
        );
        let fast_count = removal_core::collect_cache_digests(
            &root,
            &urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[slice_size],
            fast_reach,
            None,
            &|_, _| {},
        )
        .unwrap()
        .files
        .len();
        assert_eq!(fast_count, 1);

        let fast_outcome = removal_core::remove_cache_files(
            &root,
            &urls,
            &progress_path,
            &ProgressReporter::new(false),
            &removal_core::RemovalStageKeys {
                cache_file_progress: "signalr.serviceRemove.cache.file.progress",
            },
            removal_core::ProgressCadence::OnPercentAdvanceOrEveryEighth,
            cache_utils::CacheKeyScheme::Monolithic,
            &[slice_size],
            fast_reach,
            None,
        )
        .unwrap();
        assert_eq!(fast_outcome.deleted_files, 1);
        assert!(!logged_path.exists());
        assert!(unlogged_path.exists());

        // Thorough mode sweeps KEY headers through slice_reach and removes the unlogged slice.
        let empty_ranges = HashMap::new();
        let thorough_reach = removal_core::slice_reach(
            removal_core::RemovalMode::Thorough,
            &empty_ranges,
            SERVICE_SWEEP_STAGE_KEY,
            true,
            None,
        );
        let thorough_count = removal_core::collect_cache_digests(
            &root,
            &urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[slice_size],
            thorough_reach,
            None,
            &|_, _| {},
        )
        .unwrap()
        .files
        .len();
        assert_eq!(thorough_count, 1);

        let thorough_outcome = removal_core::remove_cache_files(
            &root,
            &urls,
            &progress_path,
            &ProgressReporter::new(false),
            &removal_core::RemovalStageKeys {
                cache_file_progress: "signalr.serviceRemove.cache.file.progress",
            },
            removal_core::ProgressCadence::OnPercentAdvanceOrEveryEighth,
            cache_utils::CacheKeyScheme::Monolithic,
            &[slice_size],
            thorough_reach,
            None,
        )
        .unwrap();
        assert_eq!(thorough_outcome.deleted_files, 1);
        assert!(!unlogged_path.exists());
    }

    #[test]
    fn counting_a_service_with_no_urls_reports_zero_in_both_removal_modes() {
        let temp = tempfile::tempdir().unwrap();
        let empty_urls = HashMap::new();
        let empty_ranges = HashMap::new();
        for mode in [
            removal_core::RemovalMode::Thorough,
            removal_core::RemovalMode::Fast,
        ] {
            let reach = removal_core::slice_reach(
                mode,
                &empty_ranges,
                SERVICE_SWEEP_STAGE_KEY,
                true,
                None,
            );
            let counted = removal_core::collect_cache_digests(
                temp.path(),
                &empty_urls,
                cache_utils::CacheKeyScheme::Monolithic,
                &[cache_utils::DEFAULT_SLICE_SIZE],
                reach,
                None,
                &|_, _| {},
            )
            .unwrap()
            .files
            .len();
            assert_eq!(counted, 0, "mode {mode:?} should count zero files");
        }
    }
}
