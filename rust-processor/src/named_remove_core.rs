//! Shared logic for the named removal bins (`cache_blizzard_remove`,
//! `cache_riot_remove`, `cache_xbox_remove`).
//!
//! A named game is a Download with NEITHER a Steam AppId NOR an Epic AppId,
//! identified by `(Service, GameKey)`. The three bins differ ONLY in which service
//! string they pin, so the entire body lives here and each bin is a three-line
//! wrapper that calls [`run`] with its service.
//!
//! Cache-file deletion, the permission gate, and the final report (which names the
//! URLs whose access.log lines the host removes) are all delegated to
//! [`crate::removal_core`] (the tail shared with the Steam and Epic bins). This module
//! owns only the named HEAD: the DB queries that map `(service, game_key)` to
//! URLs and the DB-row delete.

use anyhow::Result;
use clap::Parser;
use serde_json::json;
use sqlx::PgPool;
use sqlx::Row;
use std::collections::{HashMap, HashSet};
use std::path::PathBuf;

use crate::cache_repair;
use crate::cache_utils;
use crate::db;
use crate::progress_events::ProgressReporter;
use crate::removal_core::{self, ProgressCadence, RemovalReport, RemovalStageKeys};
use crate::service_utils;

/// Positional args for a named removal bin. The owning service is pinned by the
/// wrapper (it is NOT a positional arg), so the contract matches the Epic bin:
/// `log_dir cache_dir game_name output_json progress_json`.
#[derive(clap::Parser, Debug)]
struct Args {
    /// Directory containing log files
    log_dir: String,

    /// Cache directory root (e.g., /cache or H:/cache)
    cache_dir: String,

    /// Game name to remove (e.g., "Diablo IV")
    game_name: String,

    /// Typed key of the game (product code, patchline or product id); it alone selects the rows.
    #[arg(long)]
    game_key: String,

    /// The service the game's downloads are stored under, as the host's rows name it. One bin
    /// covers a family (a cache-domains setup can name Blizzard's `blizzard-eu` or `battlenet`), and
    /// the removal touches only this service's files, as the host deletes only its rows.
    #[arg(long)]
    service: String,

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

/// Named services reuse the Steam removal stage keys (`signalr.gameRemove.*`)
/// for every stage EXCEPT starting, matching the pre-consolidation
/// `cache_named_game_remove` bin. Steam still owns `signalr.gameRemove.*` for
/// starting (it has a real steamAppId); named services (blizzard/riot/xbox)
/// have neither a Steam nor an Epic AppId, so they get the existing AppID-free
/// `signalr.namedRemove.*` starting key. This family already exists in
/// en.json/zh.json (mirrors `signalr.epicRemove.*` text) and is already computed by
/// `GamesController.StartRemovalAsync`'s `isNamed` branch for the Started/Complete
/// SignalR events — reused here (not a new `namedGameRemove.*` family) so the
/// mid-operation progress ticks Rust emits agree with the REST-side keys instead of
/// introducing a second, parallel AppID-free key family for the same purpose.
const NAMED_STAGE_KEYS: RemovalStageKeys = RemovalStageKeys {
    cache_file_progress: "signalr.gameRemove.cache.file.progress",
};

/// Stage key for the starting progress event. AppID-free — named games have no
/// Steam/Epic AppId, so the template must not reference `{{steamAppId}}`.
const NAMED_GAME_REMOVE_STARTING_KEY: &str = "signalr.namedRemove.starting";

const NAMED_SWEEP_STAGE_KEY: &str = "signalr.gameRemove.cache.sweeping";

/// Context for the starting progress event. Carries `gameName` and `service`, and
/// deliberately never a `steamAppId` key — named games (blizzard/riot/xbox) don't have
/// one. Extracted as a pure fn so the shape is unit-testable without a live removal run.
fn starting_context(game_name: &str, service: &str) -> serde_json::Value {
    json!({ "gameName": game_name, "service": service })
}

/// Normalize the wrapper-pinned service to the form the DB gate expects. The DB
/// predicate uses `LOWER(d.Service) = $2`, so the bound service must be lowercase;
/// extracted as a pure fn so the wrapper → core service contract is unit-testable
/// without a live database.
fn normalize_service(service: &str) -> String {
    service.to_lowercase()
}

/// True when the bin pinned to `pinned` may remove a game of `service`: each bin removes its own
/// family only, the Blizzard bin any name `is_blizzard_service` accepts, the Riot bin any name
/// `is_riot_service` accepts, the Xbox bin its one name.
/// Extracted as a pure fn so the family rule is unit-testable without a live removal run.
fn in_family(pinned: &str, service: &str) -> bool {
    if service_utils::is_blizzard_service(pinned) {
        service_utils::is_blizzard_service(service)
    } else if service_utils::is_riot_service(pinned) {
        service_utils::is_riot_service(service)
    } else {
        service == pinned
    }
}

/// The URL query for a game the daemon keys: $1 = lowercased owning service, $2 = the key.
/// A download matches when its key is the game's, so a renamed game is removed under every
/// name and a second edition sharing the title keeps its rows. The key test sits inside the id
/// and service gates.
///
/// Gates identity on `LOWER(d."Service") = $1` (the Download side) and returns each row's own
/// `le."Service"` (the cache-hash service) without constraining it. That last part is what lets
/// an `xbox` identity return its `wsus`-tagged URLs.
///
/// A URL another download of the same service in the swept datasource ($3) also requested is left
/// out, so its cache file stays: World of Warcraft products share one CDN path and request the same
/// archive files. A same-service download with no key counts as another download, since it requested
/// the file too. A download of another datasource holds a file in that datasource's own cache root.
const KEYED_URL_QUERY: &str = "SELECT DISTINCT le.\"Service\", le.\"Url\", le.\"BytesServed\", le.\"HttpRange\"
         FROM \"LogEntries\" le
         INNER JOIN \"Downloads\" d ON le.\"DownloadId\" = d.\"Id\"
         WHERE COALESCE(d.\"BattleNetAppId\", d.\"RiotAppId\", d.\"XboxAppId\") = $2
           AND d.\"SteamAppId\" IS NULL
           AND d.\"EpicAppId\" IS NULL
           AND LOWER(d.\"Service\") = $1
           AND le.\"Url\" IS NOT NULL
           AND NOT EXISTS (SELECT 1 FROM \"LogEntries\" le2
                 INNER JOIN \"Downloads\" d2 ON le2.\"DownloadId\" = d2.\"Id\"
                 WHERE le2.\"Url\" = le.\"Url\"
                   AND LOWER(le2.\"Datasource\") = LOWER($3)
                   AND LOWER(d2.\"Service\") = $1
                   AND COALESCE(d2.\"BattleNetAppId\", d2.\"RiotAppId\", d2.\"XboxAppId\") IS DISTINCT FROM $2)";

/// Query the database for all URLs associated with a named game.
/// Joins LogEntries with Downloads via DownloadId, scoped to the game's key, where the Download
/// has neither a Steam AppId nor an Epic AppId.
/// Returns: (HashMap<URL, (service_lowercase, max_bytes_served)>, HashMap<URL, distinct non-empty HttpRange>)
async fn get_named_game_urls_from_db(
    pool: &PgPool,
    service: &str,
    game_name: &str,
    game_key: &str,
    datasource: &str,
) -> Result<(HashMap<String, (String, i64)>, HashMap<String, Vec<String>>)> {
    eprintln!("Querying database for named game URLs...");

    let rows = sqlx::query(KEYED_URL_QUERY)
        .bind(service)
        .bind(game_key)
        .bind(datasource)
        .fetch_all(pool)
        .await?;

    let mut url_data: HashMap<String, (String, i64)> = HashMap::new();
    let mut range_sets: HashMap<String, HashSet<String>> = HashMap::new();

    for row in rows {
        let row_service: String = row.get("Service");
        let url: String = row.get("Url");
        let bytes_served: i64 = row.get("BytesServed");
        let http_range: Option<String> = row.get("HttpRange");
        let service_lower = row_service.to_lowercase();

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

        let entry = url_data
            .entry(url)
            .or_insert_with(|| (service_lower.clone(), 0));

        // Track max bytes for chunk calculation
        entry.1 = entry.1.max(bytes_served);
    }

    let logged_ranges: HashMap<String, Vec<String>> = range_sets
        .into_iter()
        .map(|(url, ranges)| (url, ranges.into_iter().collect()))
        .collect();

    eprintln!(
        "  Found {} unique URLs for named game '{}/{}'",
        url_data.len(),
        service,
        game_name
    );
    Ok((url_data, logged_ranges))
}

/// Entry point for the named removal bins. `service` is the lowercased owning
/// service ("blizzard", "riot", "xbox") pinned by the wrapper bin.
///
/// The orchestration skeleton (arg parse → starting → empty-url early return →
/// cache delete → cancel cleanup → dir cleanup → permission gate → final report)
/// follows the prior `cache_named_game_remove` `main`, with the
/// cache delete / permission message delegated to `removal_core`. The host removes
/// the report's `purge_urls` from access.log in its own locked step.
pub async fn run(service: &str) -> Result<()> {
    let args = Args::parse();
    cache_utils::set_active_key_scheme(cache_utils::CacheKeyScheme::from_config_str(
        &args.key_scheme,
    ));

    let log_dir = PathBuf::from(&args.log_dir);
    let cache_dir = PathBuf::from(&args.cache_dir);
    let manual_slice_size =
        cache_utils::parse_slice_size_arg(&args.slice_size).map_err(anyhow::Error::msg)?;
    // The wrapper pins the family and the host names the service; normalize to lowercase so the
    // DB gate (LOWER(Service) = $1) matches.
    let pinned = normalize_service(service);
    let service = normalize_service(&args.service);
    let game_name = &args.game_name;
    let output_json = PathBuf::from(&args.output_json);
    let progress_path = PathBuf::from(&args.progress_json);
    let reporter = ProgressReporter::new(args.progress);

    // Whole removal routed through the single failure funnel: the wrapper bins
    // (cache_blizzard_remove / cache_riot_remove / cache_xbox_remove) just `await` this
    // function as their whole `main` body, so finish_or_exit here is what turns a
    // `?`-propagated failure into the structured stdout `failed` event for all three -
    // not only the one hand-checked permission-error abort below.
    let result: Result<()> = async {
        eprintln!("Named Game Cache Removal");
        eprintln!("  Log directory: {}", log_dir.display());
        eprintln!("  Cache directory: {}", cache_dir.display());
        eprintln!("  Service: {}", service);
        eprintln!("  Game name: {}", game_name);
        if !in_family(&pinned, &service) {
            anyhow::bail!("The {} remover cannot remove a game of service '{}'", pinned, service);
        }
        // A sample read error stops the removal here, before it touches anything.
        let slice_sample = cache_utils::sample_slice_sizes(&cache_dir)?;
        let slice_sizes = cache_utils::cache_slice_sizes(manual_slice_size, &slice_sample.sizes);
        let one_slice_size =
            cache_utils::cache_holds_one_slice_size(manual_slice_size, &slice_sample.sizes);

        // Per-game Riot removal works the same on bare-metal as on monolithic: the game -> URL
        // mapping is materialized in the database at ingest (the CDN host names the game, the
        // rows record its URLs), so removal targets that game's URLs by joining GameKey -> URLs
        // and computing the per-URL cache key. The cache key need not encode the host. Bundles
        // shared byte-for-byte across Riot titles are a rare content-dedup case that affects
        // monolithic identically; the bare-metal KEY-header verification only ever prevents a
        // wrong delete, never causes one.
        if !log_dir.exists() {
            let msg = format!("Log directory not found: {}", log_dir.display());
            anyhow::bail!("{}", msg);
        }

        if !cache_dir.exists() {
            let msg = format!("Cache directory not found: {}", cache_dir.display());
            anyhow::bail!("{}", msg);
        }

        let pool = db::create_pool().await?;

        // A count run must not announce itself as a removal: the whole point of the number is that
        // the user can trust what the confirmation says.
        let starting_stage_key = if args.count_only {
            "signalr.gameRemove.counting.starting"
        } else {
            NAMED_GAME_REMOVE_STARTING_KEY
        };
        removal_core::write_progress(
            &progress_path,
            &reporter,
            "starting",
            starting_stage_key,
            starting_context(game_name, &service),
            0.0,
            0,
            0,
        )?;

        // Query database for URLs
        removal_core::write_progress(
            &progress_path,
            &reporter,
            "querying_database",
            "signalr.gameRemove.db.querying",
            json!({}),
            5.0,
            0,
            0,
        )?;
        // Read before the keep set, so a download logged after this id is reread during the sweep.
        let keep_set_boundary =
            removal_core::keep_set_boundary(&pool, args.newest_log_entry_id).await?;
        let (url_data, logged_ranges) = get_named_game_urls_from_db(
            &pool,
            &service,
            game_name,
            &args.game_key,
            &args.datasource,
        )
        .await?;
        let key_index = args
            .key_index
            .as_deref()
            .map(|path| (path, args.datasource.as_str()));

        // A count run stops here. It walks the same list a removal would walk, reports how many of
        // those files exist on disk, and returns before the cache sweep below is reachable. A
        // game with no URLs reports zero rather than taking the no-URL
        // exit, so the confirmation always has a number.
        if args.count_only {
            let collection_progress = removal_core::CollectionProgress {
                progress_path: &progress_path,
                reporter: &reporter,
                stage_key: "signalr.gameRemove.counting.progress",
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
                    NAMED_SWEEP_STAGE_KEY,
                    one_slice_size,
                    key_index,
                ),
                &collection_progress,
            )?;
            removal_core::write_progress(
                &progress_path,
                &reporter,
                "completed",
                "signalr.gameRemove.counting.complete",
                json!({ "files": cache_files_found, "gameName": game_name }),
                100.0,
                cache_files_found,
                cache_files_found,
            )?;
            return Ok(());
        }

        if url_data.is_empty() {
            eprintln!("No URLs found for named game '{}/{}'", service, game_name);

            RemovalReport::from_tail(game_name, &removal_core::RemovalTail::default())
                .write(&output_json)?;

            removal_core::write_progress(
                &progress_path,
                &reporter,
                "completed",
                "signalr.gameRemove.noUrls",
                json!({}),
                100.0,
                0,
                0,
            )?;
            return Ok(());
        }

        eprintln!(
            "Found {} unique URLs for '{}/{}'",
            url_data.len(),
            service,
            game_name
        );

        // Steps 1-3 (cache delete, dir cleanup, verification gate, permission gate) are the
        // URL-scoped sequence shared with the Epic bin.
        let lifecycle = removal_core::RemovalLifecycleKeys {
            cache_removing: "signalr.gameRemove.cache.removing",
            dirs_cleaning: "signalr.gameRemove.dirs.cleaning",
            db_deleting: "signalr.gameRemove.db.deleting",
        };
        let write_failure_report = |tail: &removal_core::RemovalTail| -> Result<()> {
            RemovalReport::from_tail(game_name, tail).write(&output_json)
        };
        cache_repair::prepare_receipt(&cache_dir, args.operation_id.as_deref())?;
        let Some(tail) = removal_core::run_url_removal_steps(
            &cache_dir,
            &url_data,
            &progress_path,
            &reporter,
            &NAMED_STAGE_KEYS,
            &lifecycle,
            ProgressCadence::OnPercentAdvance,
            &slice_sizes,
            // Reach behind eviction holes is governed by --removal-mode (Fast probes logged ranges
            // and Content-Range totals; Thorough sweeps KEY headers or reuses a datasource key index).
            removal_core::slice_reach(
                args.removal_mode,
                &logged_ranges,
                NAMED_SWEEP_STAGE_KEY,
                one_slice_size,
                key_index,
            ),
            Some(&removal_core::late_holder_reader(
                &pool,
                &args.datasource,
                keep_set_boundary,
            )),
            &write_failure_report,
        )?
        else {
            // Cancellation confirmed during the cache sweep - partial dirs cleaned, exit 0.
            return Ok(());
        };

        // Write final report
        let report = RemovalReport::from_tail(game_name, &tail);
        report.write(&output_json)?;

        // The host's locked log step finishes the removal and owns the counted completion.
        removal_core::write_progress(
            &progress_path,
            &reporter,
            "completed",
            "signalr.gameRemove.finalizing",
            json!({}),
            100.0,
            0,
            0,
        )?;

        eprintln!("\n=== Removal Summary ===");
        eprintln!("Cache files deleted: {}", report.cache_files_deleted);
        eprintln!(
            "Space freed: {:.2} MB",
            report.total_bytes_freed as f64 / 1_048_576.0
        );
        eprintln!("Empty directories removed: {}", report.empty_dirs_removed);
        eprintln!("Report saved to: {}", output_json.display());

        Ok(())
    }
    .await;
    crate::progress_events::finish_or_exit(&reporter, "signalr.gameRemove.error.fatal", result);
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn operation_id_argument_is_optional() {
        let base = [
            "cache_named_remove",
            "/logs",
            "/cache",
            "Diablo IV",
            "report.json",
            "progress.json",
            "--game-key",
            "fore",
            "--datasource",
            "default",
            "--service",
            "blizzard",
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

    /// The three wrapper bins pin their service as an already-lowercase literal; the core
    /// lowercases again defensively. Both the wrapper literals and the normalizer must agree
    /// so the DB gate `LOWER(d.Service) = $2` matches the stored identity.
    #[test]
    fn normalize_service_lowercases_and_is_idempotent_for_pinned_services() {
        assert_eq!(normalize_service("blizzard"), "blizzard");
        assert_eq!(normalize_service("riot"), "riot");
        assert_eq!(normalize_service("xbox"), "xbox");
        // Defensive: any casing collapses to the gate form.
        assert_eq!(normalize_service("Blizzard"), "blizzard");
        assert_eq!(normalize_service("XBOX"), "xbox");
    }

    #[test]
    fn the_riot_bin_removes_a_riotgames_game_and_no_other_family() {
        assert!(in_family("riot", "riot"));
        assert!(in_family("riot", "riotgames"));
        assert!(!in_family("riot", "blizzard"));
        assert!(!in_family("riot", "xbox"));
        assert!(in_family("blizzard", "battlenet"));
        assert!(!in_family("blizzard", "riotgames"));
        assert!(in_family("xbox", "xbox"));
        assert!(!in_family("xbox", "riot"));
    }

    /// Load-bearing, and it outlived the second query it was written for: constraining
    /// `le.Service` anywhere in this path makes Xbox removal (le.Service='wsus', identity 'xbox')
    /// return zero rows and leave cache and log behind. The query scopes on the Download side and
    /// must keep doing so.
    #[test]
    fn url_query_does_not_constrain_log_entry_service() {
        // No predicate of the shape `LOWER(le."Service") = ...` anywhere in it.
        assert!(
            !KEYED_URL_QUERY.contains("LOWER(le.\"Service\")"),
            "the URL query must not constrain le.Service (breaks the Xbox wsus cache-service split)"
        );
        // Identity is gated on the Download side instead.
        assert!(KEYED_URL_QUERY.contains("LOWER(d.\"Service\") = $1"));
    }

    /// The keyed query matches a download by its key alone and keeps that test inside the id and
    /// service gates so a game in another service (Steam included) never matches. No title takes
    /// part, so a second edition sharing the title keeps its rows.
    #[test]
    fn keyed_query_matches_the_key_inside_the_gates() {
        let key = "COALESCE(d.\"BattleNetAppId\", d.\"RiotAppId\", d.\"XboxAppId\")";
        let key_clause = format!(
            "WHERE {key} = $2\n           AND d.\"SteamAppId\" IS NULL\n           AND d.\"EpicAppId\" IS NULL\n           AND LOWER(d.\"Service\") = $1\n           AND le.\"Url\" IS NOT NULL"
        );
        assert!(KEYED_URL_QUERY.contains(&key_clause), "{KEYED_URL_QUERY}");
        assert!(!KEYED_URL_QUERY.contains("\"GameName\""));
        assert!(!KEYED_URL_QUERY.contains("ANY("));
        assert!(KEYED_URL_QUERY.contains("NOT EXISTS"));
        assert!(!KEYED_URL_QUERY.contains("LOWER(le.\"Service\")"));
        assert!(KEYED_URL_QUERY.starts_with(
            "SELECT DISTINCT le.\"Service\", le.\"Url\", le.\"BytesServed\", le.\"HttpRange\"\n         FROM \"LogEntries\" le\n         INNER JOIN \"Downloads\" d ON le.\"DownloadId\" = d.\"Id\""
        ));
    }

    /// World of Warcraft products share the `tpr/wow` CDN path, so two games of one service can
    /// hold the same cache file. Removing one keeps that file for the other and still returns the
    /// files only it requested, along with their distinct non-empty logged byte ranges.
    #[sqlx::test(migrations = false)]
    async fn removing_one_game_keeps_a_file_another_game_of_the_service_holds(pool: PgPool) {
        sqlx::raw_sql(
            r#"
            CREATE TABLE "Downloads" (
                "Id" bigint PRIMARY KEY,
                "Service" text NOT NULL,
                "SteamAppId" bigint,
                "EpicAppId" text,
                "BattleNetAppId" text,
                "RiotAppId" text,
                "XboxAppId" text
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
            INSERT INTO "Downloads" ("Id", "Service", "BattleNetAppId")
                VALUES (1, 'blizzard', 'wow'), (2, 'blizzard', 'wow_classic');
            INSERT INTO "LogEntries" ("DownloadId", "Service", "Url", "BytesServed", "HttpRange") VALUES
                (1, 'blizzard', '/tpr/wow/data/ab/cd/abcd0011.index', 100, 'bytes=0-99'),
                (2, 'blizzard', '/tpr/wow/data/ab/cd/abcd0011.index', 100, 'bytes=0-99'),
                (2, 'blizzard', '/tpr/wow/data/ef/01/ef012233', 200, 'bytes=12582912-13631487'),
                (2, 'blizzard', '/tpr/wow/data/ef/01/ef012233', 200, 'bytes=12582912-13631487'),
                (2, 'blizzard', '/tpr/wow/data/ef/01/ef012233', 150, NULL),
                (2, 'blizzard', '/tpr/wow/data/ef/01/ef012233', 150, '-');
            "#,
        )
        .execute(&pool)
        .await
        .expect("create fixture rows");

        let (urls, logged_ranges) = get_named_game_urls_from_db(
            &pool,
            "blizzard",
            "WoW Mists of Pandaria Classic",
            "wow_classic",
            "default",
        )
        .await
        .expect("query named game urls");

        assert_eq!(
            urls.into_iter().collect::<Vec<_>>(),
            vec![(
                "/tpr/wow/data/ef/01/ef012233".to_string(),
                ("blizzard".to_string(), 200)
            )],
            "removing wow_classic must keep the index file wow still holds"
        );
        assert_eq!(
            logged_ranges.get("/tpr/wow/data/ef/01/ef012233"),
            Some(&vec!["bytes=12582912-13631487".to_string()])
        );
    }

    /// The key is the only selector the removal has, so a launch without one must fail to parse
    /// instead of running against an empty selection.
    #[test]
    fn game_key_parses_from_the_launch() {
        let base = [
            "cache_named_remove",
            "/logs",
            "/cache",
            "Overwatch 2",
            "report.json",
            "progress.json",
            "--datasource",
            "default",
            "--service",
            "blizzard",
        ];
        assert!(
            Args::try_parse_from(base).is_err(),
            "a launch without --game-key must be refused"
        );
        let mut keyed = base.to_vec();
        keyed.extend(["--game-key", "pro"]);
        let keyed = Args::try_parse_from(keyed).unwrap();
        assert_eq!(keyed.game_key, "pro");
    }

    /// The named-removal starting stage key must be the existing AppID-free
    /// `namedRemove.*` family (already used by GamesController's REST-side Started/Complete
    /// events and already present in en.json/zh.json), not the Steam
    /// `signalr.gameRemove.starting` key (which the i18n template hardcodes
    /// `(AppID {{steamAppId}})` into — the placeholder bug this fix removes).
    #[test]
    fn named_stage_keys_are_the_appid_free_family() {
        assert_eq!(
            NAMED_GAME_REMOVE_STARTING_KEY,
            "signalr.namedRemove.starting"
        );
    }

    /// `starting_context` must carry `gameName` and must NEVER carry `steamAppId` — named
    /// games (blizzard/riot/xbox) have neither a Steam nor an Epic AppId.
    #[test]
    fn starting_context_has_game_name_and_no_game_app_id() {
        let ctx = starting_context("Diablo IV", "blizzard");
        assert_eq!(
            ctx.get("gameName").and_then(|v| v.as_str()),
            Some("Diablo IV")
        );
        assert_eq!(
            ctx.get("service").and_then(|v| v.as_str()),
            Some("blizzard")
        );
        assert!(
            ctx.get("steamAppId").is_none(),
            "named context must not carry steamAppId"
        );
    }
}
