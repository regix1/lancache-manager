// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

use anyhow::Result;
use clap::Parser;
use serde_json::json;
use sqlx::PgPool;
use std::collections::{HashMap, HashSet};
use std::path::PathBuf;

use lancache_processor::cache_repair;
use lancache_processor::cache_utils;
use lancache_processor::cancel;
use lancache_processor::db;
use lancache_processor::progress_events;
use lancache_processor::removal_core;
use progress_events::ProgressReporter;
use removal_core::{ProgressCadence, RemovalReport, RemovalStageKeys};

/// Epic game cache removal utility - removes all cache files
/// for a specific Epic game identified by its Epic app id, and reports the URLs whose
/// access.log lines the host removes in its own locked step.
///
/// Identity is `EpicAppId`: two Epic games can share a title. The shared delete/cleanup/
/// permission tail lives in `removal_core`; this bin owns only the Epic
/// HEAD: the `EpicAppId` URL query.
#[derive(clap::Parser, Debug)]
#[command(name = "cache_epic_remove")]
#[command(about = "Removes all cache files for a specific Epic game by its Epic app id")]
struct Args {
    /// Directory containing log files
    log_dir: String,

    /// Cache directory root (e.g., /cache or H:/cache)
    cache_dir: String,

    /// Epic game name, for the progress messages and the report (e.g., "Fortnite")
    game_name: String,

    /// Epic app id of the game; it alone selects the rows.
    #[arg(long = "epic-app-id")]
    epic_app_id: String,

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

    /// How cache slices behind an eviction hole are found: "thorough" (default) | "fast"
    #[arg(long = "removal-mode", value_enum, default_value = "thorough")]
    removal_mode: removal_core::RemovalMode,

    /// Per-datasource KEY-header index file shared across Thorough counts and removals.
    #[arg(long = "key-index")]
    key_index: Option<PathBuf>,
}

/// Epic removal stage keys (`signalr.epicRemove.*`). Only the per-file cache progress
/// key is consumed by `removal_core`; the remaining lifecycle keys are emitted directly
/// in `main` below with the same literal strings as before.
const EPIC_STAGE_KEYS: RemovalStageKeys = RemovalStageKeys {
    cache_file_progress: "signalr.epicRemove.cache.file.progress",
};

/// Preserve URL provenance when a bare-metal candidate's recipe-computed key
/// could not be verified. The cache helper leaves that file untouched, so the
/// access-log and database rows must remain available for a corrected retry.
/// A second "fallback" query used to run after this one and merge into the same map. It could only
/// ever return a subset: the same `DownloadId IN (SELECT ... )` scoping as the join below, plus
/// `LOWER(le."Service") = 'epicgames'` on top. Its comment said it caught rows with no DownloadId,
/// but requiring `DownloadId IN (...)` excludes exactly those. Every Epic removal read the table
/// twice for nothing.
const PRIMARY_URL_QUERY: &str = "SELECT DISTINCT le.\"Service\", le.\"Url\", le.\"BytesServed\", le.\"HttpRange\"
         FROM \"LogEntries\" le
         INNER JOIN \"Downloads\" d ON le.\"DownloadId\" = d.\"Id\"
         WHERE d.\"EpicAppId\" = $1 AND le.\"Url\" IS NOT NULL";

/// Query the database for all URLs associated with an Epic game.
/// Joins LogEntries with Downloads via DownloadId to find URLs for the specific game.
/// A request whose cache file another download in the swept datasource uses is left out, so the file stays.
/// Returns: (HashMap<(service_lowercase, URL), max_bytes_served>, HashMap<URL, distinct non-empty HttpRange>,
/// URLs another download also requested, whose access.log lines stay)
async fn get_epic_game_urls_from_db(
    pool: &PgPool,
    epic_app_id: &str,
    game_name: &str,
    datasource: &str,
) -> Result<(
    HashMap<(String, String), i64>,
    HashMap<String, Vec<String>>,
    HashSet<String>,
)> {
    eprintln!("Querying database for Epic game URLs...");

    // Query LogEntries joined with Downloads to find all URLs for this Epic game
    let rows = sqlx::query(PRIMARY_URL_QUERY)
        .bind(epic_app_id)
        .fetch_all(pool)
        .await?;
    let shared = removal_core::shared_with_other_downloads(
        pool,
        "LOWER(le2.\"Service\") = ANY($1) AND d2.\"EpicAppId\" IS DISTINCT FROM $2",
        None,
        epic_app_id,
        datasource,
        &rows,
    )
    .await?;

    let (url_data, logged_ranges) = removal_core::requests_to_remove(rows, &shared);

    eprintln!(
        "  Found {} unique URLs for Epic game '{}'",
        url_data.len(),
        game_name
    );
    Ok((url_data, logged_ranges, shared.urls))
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
    let game_name = &args.game_name;
    let output_json = PathBuf::from(&args.output_json);
    let progress_path = PathBuf::from(&args.progress_json);
    let reporter = ProgressReporter::new(args.progress);

    // Whole removal routed through the single failure funnel; the permission-error abort
    // below now just `bail!`s with context instead of also hand-emitting `failed`, so
    // finish_or_exit is the ONE place this bin's failures get emitted.
    // The block body predates rustfmt; formatting it would re-indent every line of it.
    #[rustfmt::skip]
    let result: Result<()> = async {
    eprintln!("Epic Game Cache Removal");
    eprintln!("  Log directory: {}", log_dir.display());
    eprintln!("  Cache directory: {}", cache_dir.display());
    eprintln!("  Game name: {}", game_name);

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

    // A count run must not announce itself as a removal: the whole point of the number is that
    // the user can trust what the confirmation says.
    let starting_stage_key = if args.count_only {
        "signalr.epicRemove.counting.starting"
    } else {
        "signalr.epicRemove.starting"
    };
    removal_core::write_progress(&progress_path, &reporter, "starting", starting_stage_key, json!({ "gameName": game_name }), 0.0, 0, 0)?;

    // Query database for URLs
    removal_core::write_progress(&progress_path, &reporter, "querying_database", "signalr.epicRemove.db.querying", json!({}), 5.0, 0, 0)?;
    let keep_set_boundary = if args.count_only {
        0
    } else {
        removal_core::keep_set_boundary(&pool, args.newest_log_entry_id).await?
    };
    let (url_data, logged_ranges, urls_of_others) = get_epic_game_urls_from_db(&pool, &args.epic_app_id, game_name, &args.datasource).await?;
    let key_index = args
        .key_index
        .as_deref()
        .map(|path| (path, args.datasource.as_str()));

    // A count run stops here. It walks the same list a removal would walk, reports how many of
    // those files exist on disk, and returns before the cache sweep below is reachable. A game
    // with no URLs reports zero rather than taking the no-URL exit, so the confirmation always
    // has a number.
    if args.count_only {
        let collection_progress = removal_core::CollectionProgress {
            progress_path: &progress_path,
            reporter: &reporter,
            stage_key: "signalr.epicRemove.counting.progress",
        };
        let cache_files_found = removal_core::count_cache_files(
            &cache_dir,
            &url_data,
            &output_json,
            game_name,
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
        removal_core::write_progress(&progress_path, &reporter, "completed", "signalr.epicRemove.counting.complete", json!({ "files": cache_files_found, "gameName": game_name }), 100.0, cache_files_found, cache_files_found)?;
        return Ok(());
    }

    if url_data.is_empty() {
        eprintln!("No URLs found for Epic game '{}'", game_name);

        RemovalReport::from_tail(game_name, &removal_core::RemovalTail::default())
            .write(&output_json)?;

        removal_core::write_progress(&progress_path, &reporter, "completed", "signalr.epicRemove.noUrls", json!({}), 100.0, 0, 0)?;
        return Ok(());
    }

    eprintln!("Found {} unique URLs for '{}'", url_data.len(), game_name);

    // Steps 1-3 (cache delete, dir cleanup, verification gate, permission gate) are the
    // URL-scoped sequence shared with the named bins.
    let lifecycle = removal_core::RemovalLifecycleKeys {
        cache_removing: "signalr.epicRemove.cache.removing",
        dirs_cleaning: "signalr.epicRemove.dirs.cleaning",
        db_deleting: "signalr.epicRemove.db.deleting",
    };
    let write_failure_report = |tail: &removal_core::RemovalTail| -> Result<()> {
        RemovalReport::from_tail(game_name, tail).write(&output_json)
    };
    cache_repair::prepare_receipt(&cache_dir, args.operation_id.as_deref())?;
    let late_holders = removal_core::late_holder_reader(&pool, &args.datasource, keep_set_boundary);
    let Some(mut tail) = removal_core::run_url_removal_steps(
        &cache_dir,
        &url_data,
        &progress_path,
        &reporter,
        &EPIC_STAGE_KEYS,
        &lifecycle,
        ProgressCadence::OnPercentAdvance,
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
        Some(&late_holders),
        &write_failure_report,
    )?
    else {
        // Cancellation confirmed during the cache sweep - partial dirs cleaned, exit 0.
        return Ok(());
    };
    // A line is matched by its URL alone. One the game requested under two service names, or whose
    // service has no cache layout, can be in the list although another download requested it too.
    tail.purge_urls.retain(|url| !urls_of_others.contains(url));

    // Write final report
    let report = RemovalReport::from_tail(game_name, &tail);
    report.write(&output_json)?;

    // The host's locked log step finishes the removal and owns the counted completion.
    removal_core::write_progress(&progress_path, &reporter, "completed", "signalr.gameRemove.finalizing", json!({}), 100.0, 0, 0)?;

    eprintln!("\n=== Removal Summary ===");
    eprintln!("Cache files deleted: {}", report.cache_files_deleted);
    eprintln!("Space freed: {:.2} MB", report.total_bytes_freed as f64 / 1_048_576.0);
    eprintln!("Empty directories removed: {}", report.empty_dirs_removed);
    eprintln!("Report saved to: {}", output_json.display());

    Ok(())
    }.await;
    progress_events::finish_or_exit(&reporter, "signalr.epicRemove.error.fatal", result);
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::{get_epic_game_urls_from_db, Args, PRIMARY_URL_QUERY};
    use clap::Parser;
    use lancache_processor::removal_core;
    use sqlx::PgPool;

    #[test]
    fn operation_id_argument_is_optional() {
        let base = [
            "cache_epic_remove",
            "/logs",
            "/cache",
            "Fortnite",
            "report.json",
            "progress.json",
            "--epic-app-id=A1",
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
            "--newest-log-entry-id=42",
        ]);
        let parsed_supplied = Args::try_parse_from(supplied).unwrap();
        assert_eq!(
            parsed_supplied.operation_id.as_deref(),
            Some("123e4567-e89b-12d3-a456-426614174000")
        );
        assert_eq!(parsed_supplied.newest_log_entry_id, Some(42));
    }

    #[test]
    fn primary_query_selects_by_epic_app_id_only() {
        assert!(PRIMARY_URL_QUERY.contains("d.\"EpicAppId\" = $1"));
        assert!(!PRIMARY_URL_QUERY.contains("\"GameName\""));
        assert!(PRIMARY_URL_QUERY.contains("le.\"Url\" IS NOT NULL"));
    }

    #[test]
    fn epic_app_id_argument_is_required() {
        assert!(Args::try_parse_from([
            "cache_epic_remove",
            "/logs",
            "/cache",
            "Fortnite",
            "report.json",
            "progress.json",
            "--datasource",
            "default",
        ])
        .is_err());
    }

    #[test]
    fn removal_mode_and_key_index_arguments_parse() {
        let base = [
            "cache_epic_remove",
            "/logs",
            "/cache",
            "Fortnite",
            "report.json",
            "progress.json",
            "--epic-app-id=A1",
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
    async fn primary_query_collects_distinct_logged_ranges(pool: PgPool) {
        sqlx::raw_sql(
            r#"
            CREATE TABLE "Downloads" (
                "Id" bigint PRIMARY KEY,
                "EpicAppId" text
            );
            CREATE TABLE "LogEntries" (
                "Id" bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                "DownloadId" bigint NOT NULL REFERENCES "Downloads"("Id"),
                "Service" text NOT NULL,
                "Url" text NOT NULL,
                "BytesServed" bigint NOT NULL,
                "HttpRange" text,
                "Datasource" text NOT NULL DEFAULT 'default'
            );
            INSERT INTO "Downloads" ("Id", "EpicAppId") VALUES (1, 'A1');
            INSERT INTO "LogEntries" ("DownloadId", "Service", "Url", "BytesServed", "HttpRange") VALUES
                (1, 'epicgames', '/Builds/Org/o-1/chunk.chunk', 1048576, 'bytes=12582912-13631487'),
                (1, 'epicgames', '/Builds/Org/o-1/chunk.chunk', 1048576, 'bytes=12582912-13631487'),
                (1, 'epicgames', '/Builds/Org/o-1/chunk.chunk', 200, NULL),
                (1, 'epicgames', '/Builds/Org/o-1/chunk.chunk', 200, '-');
            "#,
        )
        .execute(&pool)
        .await
        .expect("create fixture tables");

        let (urls, logged_ranges, _) = get_epic_game_urls_from_db(&pool, "A1", "Fortnite", "default")
            .await
            .expect("query epic game urls");
        assert!(urls.contains_key(&(
            "epicgames".to_string(),
            "/Builds/Org/o-1/chunk.chunk".to_string()
        )));
        assert_eq!(
            logged_ranges.get("/Builds/Org/o-1/chunk.chunk"),
            Some(&vec!["bytes=12582912-13631487".to_string()])
        );
    }
}
