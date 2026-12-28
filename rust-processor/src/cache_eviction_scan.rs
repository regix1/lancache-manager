// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

use anyhow::{Context, Result};
use clap::Parser;
use futures_util::TryStreamExt;
use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use serde_json::json;
use sqlx::{PgPool, Postgres, Row, Transaction};
use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};

mod cache_eviction_paths;
use lancache_processor::cache_repair;
use lancache_processor::cancel;
use lancache_processor::db;
use lancache_processor::models::{clamp_chars, LOG_ENTRY_DATASOURCE_MAX_CHARS};
use lancache_processor::progress_events;
use lancache_processor::progress_utils;
use progress_events::ProgressReporter;

/// Eviction scanner - checks which downloads have been evicted from the nginx cache
#[derive(Parser, Debug)]
#[command(name = "cache_eviction_scan")]
#[command(about = "Scans cache files and marks evicted downloads in the database")]
struct Args {
    /// Path to JSON file containing datasource configuration
    datasource_config: String,

    /// Path to progress JSON file (use "none" to skip)
    #[arg(default_value = "none")]
    progress_json: Option<String>,

    /// Emit JSON progress events to stdout
    #[arg(short, long)]
    progress: bool,

    /// Durable checkpoint row that receives committed page counters.
    #[arg(long = "operation-id")]
    operation_id: Option<String>,

    /// Immutable repair scope for interruption recovery.
    #[arg(long, requires = "operation_id")]
    repair: Option<String>,
}

#[derive(Deserialize, Debug)]
#[serde(rename_all = "camelCase")]
struct DatasourceConfig {
    name: String,
    cache_path: String,
    is_default: bool,
    /// Cache-key recipe for this datasource: "monolithic" (default) | "bare_metal".
    #[serde(default)]
    key_scheme: String,
    /// The cache's slice size in bytes; absent means Auto (read from the cache files).
    #[serde(default)]
    slice_size: Option<u64>,
    /// Whether the host deletes the rows this scan marks evicted; absent means report mode.
    #[serde(default)]
    remove_mode: bool,
    /// The slice sizes this run tries for the datasource, built by `run_scan` before any probe.
    #[serde(skip)]
    slice_sizes: Vec<u64>,
}

#[derive(Deserialize, Debug)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct RepairDocument {
    version: u32,
    operation_id: String,
    sources: Vec<RepairSource>,
    #[serde(default)]
    target: Option<RepairTarget>,
}

#[derive(Deserialize, Debug)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct RepairSource {
    name: String,
    cache_path: String,
    key_scheme: String,
}

#[derive(Deserialize, Debug)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct RepairTarget {
    #[serde(default)]
    steam_app_id: Option<u32>,
    #[serde(default)]
    steam_depot_ids: Vec<u32>,
    #[serde(default)]
    epic_game: Option<String>,
    #[serde(default)]
    game_name: Option<String>,
    #[serde(default)]
    service: Option<String>,
    /// The named game's key (product code, patchline or product id), or the Epic game's app id.
    #[serde(default)]
    game_key: Option<String>,
}

#[derive(Debug, PartialEq, Eq)]
enum TargetSelector {
    Bulk,
    Steam { app_id: u32, depot_ids: Vec<u32> },
    Epic { app_id: String },
    Named { key: String, service: String },
    Service { service: String },
}

impl TargetSelector {
    fn from_target(target: Option<RepairTarget>) -> Result<Self> {
        let Some(target) = target else {
            return Ok(Self::Bulk);
        };
        let epic = nonempty(target.epic_game);
        let game = nonempty(target.game_name);
        let service = nonempty(target.service);
        let key = nonempty(target.game_key);

        // The title only names the target's kind: the server's half of the repair selects Epic
        // and named games by key, so a renamed game and a second edition sharing its title
        // resolve the same way on both sides.
        match (target.steam_app_id, epic, game, service, key) {
            (Some(app_id), None, None, None, None) => Ok(Self::Steam {
                app_id,
                depot_ids: target.steam_depot_ids,
            }),
            (None, Some(_), None, None, Some(app_id)) if target.steam_depot_ids.is_empty() => {
                Ok(Self::Epic { app_id })
            }
            (None, None, Some(_), Some(service), Some(key))
                if target.steam_depot_ids.is_empty() =>
            {
                Ok(Self::Named { key, service })
            }
            (None, None, None, Some(service), None) if target.steam_depot_ids.is_empty() => {
                Ok(Self::Service { service })
            }
            _ => {
                anyhow::bail!("repair target has an empty, mixed, keyless, or depot-only selector")
            }
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn matches(
        &self,
        steam_app_id: Option<i64>,
        depot_id: Option<i64>,
        epic_app_id: Option<&str>,
        named_key: Option<&str>,
        service: Option<&str>,
    ) -> bool {
        match self {
            Self::Bulk => true,
            Self::Steam { app_id, depot_ids } => {
                steam_app_id == Some(i64::from(*app_id))
                    || depot_id.is_some_and(|value| {
                        u32::try_from(value)
                            .ok()
                            .is_some_and(|value| depot_ids.contains(&value))
                    })
            }
            Self::Epic { app_id } => {
                epic_app_id == Some(app_id.as_str())
                    && service.is_some_and(|value| value.eq_ignore_ascii_case("epicgames"))
            }
            Self::Named {
                key,
                service: target_service,
            } => {
                steam_app_id.is_none()
                    && epic_app_id.is_none()
                    && named_key == Some(key.as_str())
                    && service.is_some_and(|value| value.eq_ignore_ascii_case(target_service))
            }
            Self::Service {
                service: target_service,
            } => service.is_some_and(|value| value.eq_ignore_ascii_case(target_service)),
        }
    }
}

fn nonempty(value: Option<String>) -> Option<String> {
    value.filter(|value| !value.trim().is_empty())
}

fn read_repair(path: &Path) -> Result<(uuid::Uuid, Vec<RepairSource>, TargetSelector)> {
    let bytes = std::fs::read(path)
        .with_context(|| format!("Failed to read repair document: {}", path.display()))?;
    let repair: RepairDocument = serde_json::from_slice(&bytes)?;
    if repair.version != 1 {
        anyhow::bail!("unsupported repair document version {}", repair.version);
    }
    let original_id = cache_repair::operation_uuid(&repair.operation_id)?;
    if repair.sources.is_empty() {
        anyhow::bail!("repair document has no launched sources");
    }
    let mut source_names = std::collections::HashSet::new();
    for source in &repair.sources {
        if source.name.trim().is_empty()
            || source.cache_path.trim().is_empty()
            || source.key_scheme.trim().is_empty()
        {
            anyhow::bail!("repair document contains an incomplete source");
        }
        if !source_names.insert(source.name.to_lowercase()) {
            anyhow::bail!("repair document repeats datasource '{}'", source.name);
        }
    }
    let target = TargetSelector::from_target(repair.target)?;
    Ok((original_id, repair.sources, target))
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
struct ProgressData {
    status: String,
    stage_key: String,
    context: serde_json::Value,
    percent_complete: f64,
    processed: usize,
    total_estimate: usize,
    evicted: usize,
    un_evicted: usize,
    timestamp: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ScanResult {
    success: bool,
    processed: usize,
    evicted: usize,
    un_evicted: usize,
    files_on_disk: usize,
    #[serde(skip_serializing_if = "Option::is_none")]
    error: Option<String>,
    /// Cache folders the scan did not check (missing, empty, or with a folder of the cache layout
    /// that could not be read); none of their downloads was marked evicted.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    unchecked_folders: Vec<String>,
    /// Subset of `unchecked_folders` that existed, had no unreadable subfolder, and held no cache files.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    empty_folders: Vec<String>,
}

/// What to do after every probe missed but the key set cannot safely prove absence.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum UnverifiableAction {
    /// The download produced no probe keys, or a bare-metal key has no supported recipe. A
    /// pre-existing `IsEvicted` flag cannot be substantiated for either shape, so clear it.
    ClearStaleFlag,
    /// The download has probe keys, but an indexed root or unambiguous datasource resolution is
    /// unavailable. We have no evidence either way, so leave its flag untouched. Also the no-op
    /// outcome for a not-currently-evicted download.
    Abstain,
}

/// Pure classification for the unverifiable branch of the eviction scan. Offline mounts and
/// unresolved datasources abstain to avoid badge-flap. Orphans and unsupported bare-metal recipes
/// clear stale flags because they have no future absence recipe that could self-heal the flag.
///
/// `has_probe_keys` is true when the download produced at least one (service, url) probe key
/// this scan; `has_unknown_recipe` means at least one resolved bare-metal key has no stock recipe;
/// `is_evicted` is its current DB flag. This is only consulted after every on-disk probe missed.
fn classify_unverifiable(
    has_probe_keys: bool,
    has_unknown_recipe: bool,
    is_evicted: bool,
) -> UnverifiableAction {
    if is_evicted && (!has_probe_keys || has_unknown_recipe) {
        UnverifiableAction::ClearStaleFlag
    } else {
        UnverifiableAction::Abstain
    }
}

/// What to do with a download whose files COULD be positively verified this scan (at least one
/// probe key resolved to an on-disk indexed datasource root).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum VerifiableAction {
    /// Genuine eviction: content was cached (positive evidence) but is now confirmed absent.
    Evict,
    /// Clear the flag: either the content is back on disk (re-cached), OR it is absent AND there
    /// is no evidence it was ever cached (zero bytes served - aborted / metadata-only) — in which
    /// case a pre-existing `IsEvicted` flag is a false positive that we heal.
    Unevict,
    /// Nothing to change.
    NoOp,
}

/// Pure classification for the verifiable branch of the eviction scan. Gating evict on
/// `was_cached` stops content that was never written to disk (zero bytes served - aborted or
/// metadata-only rows) from being mislabeled "evicted", and heals rows already wrongly flagged.
///
/// `has_cache_file` is the ANY-probe-key on-disk result; `is_evicted` is the current DB flag;
/// `was_cached` is true when nginx provably wrote the download's content to cache (see
/// `DownloadProbe::was_cached` for the per-scheme evidence rule).
fn classify_verifiable(
    has_cache_file: bool,
    is_evicted: bool,
    was_cached: bool,
) -> VerifiableAction {
    if has_cache_file {
        // Content present on disk → never evicted; clear any stale flag (re-cached).
        if is_evicted {
            VerifiableAction::Unevict
        } else {
            VerifiableAction::NoOp
        }
    } else if was_cached {
        // Absent AND was once cached → genuine nginx eviction.
        if !is_evicted {
            VerifiableAction::Evict
        } else {
            VerifiableAction::NoOp
        }
    } else {
        // Absent AND never cached (zero bytes served - aborted / metadata-only) → NOT an
        // eviction. Heal a pre-existing false-positive flag.
        if is_evicted {
            VerifiableAction::Unevict
        } else {
            VerifiableAction::NoOp
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum DownloadAction {
    Evict,
    Unevict,
    ClearUnverifiable,
    NoOp,
}

struct DownloadIdentity {
    datasource: Option<String>,
    service: Option<String>,
    named_key: Option<String>,
    steam_app_id: Option<i64>,
    depot_id: Option<i64>,
    epic_app_id: Option<String>,
}

struct PendingProbe {
    key: cache_eviction_paths::ProbeKey,
    downloads: HashSet<i64>,
}

/// glibc keeps a freed map's pages in the process. The container limit still counts
/// them, so a long scan stays at its high point after every batch has been saved.
#[cfg(all(target_os = "linux", target_env = "gnu"))]
fn release_freed_heap() {
    unsafe {
        libc::malloc_trim(0);
    }
}

#[cfg(not(all(target_os = "linux", target_env = "gnu")))]
fn release_freed_heap() {}

fn flush_pending(
    pending: &mut HashMap<u128, PendingProbe>,
    probe_memo: &mut HashMap<u128, bool>,
    summaries: &mut HashMap<i64, cache_eviction_paths::DownloadProbe>,
    tuples_probed: &mut usize,
    files_on_disk: &cache_eviction_paths::FilesOnDisk,
) {
    if pending.is_empty() {
        return;
    }
    let chunk: Vec<PendingProbe> = pending.drain().map(|(_, entry)| entry).collect();
    let probed: Vec<(u128, bool, Vec<i64>)> = chunk
        .into_par_iter()
        .map(|entry| {
            (
                entry.key.memo_key,
                entry.key.has_cache_file(files_on_disk),
                entry.downloads.into_iter().collect(),
            )
        })
        .collect();
    *tuples_probed += probed.len();
    probe_memo.clear();
    for (memo_key, cached, downloads) in probed {
        probe_memo.insert(memo_key, cached);
        for download_id in downloads {
            summaries.entry(download_id).or_default().note_hit(cached);
        }
    }
    release_freed_heap();
}

/// Classifies the complete probe result. Presence is intentionally evaluated before absence
/// verifiability: a positive digest hit is conclusive even when another key has an offline root,
/// unresolved datasource, or unsupported bare-metal recipe. The strict all-keys policy is only
/// allowed to gate an absent/Evict decision.
fn classify_download(
    has_cache_file: bool,
    can_verify_absence: bool,
    has_probe_keys: bool,
    has_unknown_recipe: bool,
    is_evicted: bool,
    was_cached: bool,
) -> DownloadAction {
    if has_cache_file {
        return match classify_verifiable(true, is_evicted, was_cached) {
            VerifiableAction::Unevict => DownloadAction::Unevict,
            VerifiableAction::NoOp => DownloadAction::NoOp,
            VerifiableAction::Evict => unreachable!("present content cannot be evicted"),
        };
    }

    if !can_verify_absence {
        return match classify_unverifiable(has_probe_keys, has_unknown_recipe, is_evicted) {
            UnverifiableAction::ClearStaleFlag => DownloadAction::ClearUnverifiable,
            UnverifiableAction::Abstain => DownloadAction::NoOp,
        };
    }

    match classify_verifiable(false, is_evicted, was_cached) {
        VerifiableAction::Evict => DownloadAction::Evict,
        VerifiableAction::Unevict => DownloadAction::Unevict,
        VerifiableAction::NoOp => DownloadAction::NoOp,
    }
}

#[tokio::main]
async fn main() -> Result<()> {
    cancel::install();
    let args = Args::parse();
    let reporter = ProgressReporter::new(args.progress);

    let progress_path = match args.progress_json.as_deref() {
        Some("none") | None => None,
        Some(p) => Some(PathBuf::from(p)),
    };

    // File-write-before-stdout-emit invariant: the C# event callback reads the progress file
    // the moment "started" arrives, and the C#-created temp file is empty until our first
    // write - seed it before emitting so that read never sees empty (unparseable) JSON.
    // A seed failure is only logged: the scan itself must still run, and the later
    // write_progress calls surface a persistent file problem anyway.
    if let Err(e) = write_progress_file(
        progress_path.as_deref(),
        "running",
        "signalr.evictionScan.scanning",
        &json!({}),
        0.0,
        0,
        0,
        0,
        0,
    ) {
        eprintln!(
            "[EvictionScan] Warning: failed to seed progress file: {:#}",
            e
        );
    }
    reporter.emit_started("signalr.evictionScan.scanning", json!({}));

    // Single failure funnel: run_scan_and_report prints the ScanResult JSON contract on every
    // path (success, business failure, and transport error) and only calls emit_complete on
    // genuine success; any Err it returns (business `success:false` or a propagated transport
    // error) is handed to finish_or_exit, the ONE place that emits the structured `failed`
    // event + errorDetail, so a business failure and a `?`-propagated one are no longer two
    // different failure shapes.
    let result = run_scan_and_report(
        &args.datasource_config,
        progress_path.as_deref(),
        args.operation_id.as_deref(),
        args.repair.as_deref(),
        &reporter,
    )
    .await;
    progress_events::finish_or_exit(&reporter, "signalr.evictionScan.error.fatal", result);
    Ok(())
}

/// Runs the scan, prints the `ScanResult` JSON contract as the last stdout line in every case
/// (the C# caller reads only the last stdout line), and returns `Err` on any failure (business
/// `success:false` or a propagated error) so the caller's single `finish_or_exit` funnel emits
/// the structured failed event exactly once.
async fn run_scan_and_report(
    datasource_config: &str,
    progress_path: Option<&Path>,
    operation_id: Option<&str>,
    repair_path: Option<&str>,
    reporter: &ProgressReporter,
) -> Result<()> {
    match run_scan(
        datasource_config,
        progress_path,
        operation_id,
        repair_path,
        reporter,
    )
    .await
    {
        Ok(result) => {
            // Real final counts (never hardcoded zeros) - the exact bug fixed in cache_clear.
            if result.success {
                reporter.emit_complete(
                    "signalr.evictionScan.complete",
                    json!({
                        "processed": result.processed,
                        "evicted": result.evicted,
                        "unEvicted": result.un_evicted,
                        "filesOnDisk": result.files_on_disk,
                    }),
                );
            }
            let json = serde_json::to_string(&result)?;
            println!("{}", json);
            if result.success {
                Ok(())
            } else {
                anyhow::bail!("{}", result.error.clone().unwrap_or_default());
            }
        }
        Err(e) => {
            let error_detail = format!("{:#}", e);
            let result = ScanResult {
                success: false,
                processed: 0,
                evicted: 0,
                un_evicted: 0,
                files_on_disk: 0,
                error: Some(error_detail),
                unchecked_folders: Vec::new(),
                empty_folders: Vec::new(),
            };
            let json = serde_json::to_string(&result)?;
            println!("{}", json);
            Err(e)
        }
    }
}

/// The slice-size list for one datasource: the manual size when set, then an Auto sample of its
/// cache path, then 1 MiB. A manual size never replaces the sample, because files written before
/// the setting changed keep their own size and a download whose file is missed is read as gone.
/// In remove mode a sample that could not be read is an error, and so is a sample that opened
/// cache files but found no slice range in any of them when no manual size names the size, so no
/// row is marked evicted on a size guess; report mode logs a Warning and goes on with the manual
/// and standard sizes.
///
/// Limit: a cache holding a second slice size that is not a power of two, and that no sampled
/// file carries, is still matched only through the manual size.
///
/// This reads the sample itself, not `slice_sizes_for_run`, because refusing remove mode needs the
/// sample's opened-file count.
fn datasource_slice_sizes(source: &DatasourceConfig, remove_mode: bool) -> Result<Vec<u64>> {
    let refusal = match lancache_processor::cache_utils::sample_slice_sizes(Path::new(&source.cache_path)) {
        Ok(sample) if source.slice_size.is_none() && sample.sizes.is_empty() && sample.files_opened > 0 => format!(
            "no sampled cache file under {} names a slice range, so the slice size is unknown",
            source.cache_path
        ),
        Ok(sample) => {
            return Ok(lancache_processor::cache_utils::cache_slice_sizes(source.slice_size, &sample.sizes))
        }
        Err(error) => error.to_string(),
    };
    if remove_mode {
        anyhow::bail!("datasource '{}': {}", source.name, refusal);
    }
    eprintln!(
        "[EvictionScan] Warning: datasource '{}': {}; trying the manual and standard slice sizes only",
        source.name, refusal
    );
    Ok(lancache_processor::cache_utils::cache_slice_sizes(source.slice_size, &[]))
}

async fn run_scan(
    datasource_config_path: &str,
    progress_path: Option<&Path>,
    operation_id: Option<&str>,
    repair_path: Option<&str>,
    reporter: &ProgressReporter,
) -> Result<ScanResult> {
    let operation_id = operation_id.map(cache_repair::operation_uuid).transpose()?;
    if repair_path.is_some() && operation_id.is_none() {
        anyhow::bail!("--repair requires --operation-id");
    }
    // Step 1: Read datasource configuration
    let config_content = std::fs::read_to_string(datasource_config_path).with_context(|| {
        format!(
            "Failed to read datasource config: {}",
            datasource_config_path
        )
    })?;
    let mut datasources: Vec<DatasourceConfig> = serde_json::from_str(&config_content)
        .with_context(|| "Failed to parse datasource config JSON")?;
    let remove_mode = datasources.iter().any(|source| source.remove_mode);
    for source in &mut datasources {
        source.slice_sizes = datasource_slice_sizes(source, remove_mode)?;
    }

    if datasources.is_empty() {
        if let Some(operation_id) = operation_id {
            let pool = db::create_pool().await?;
            ensure_checkpoint(&pool, operation_id).await?;
        }
        return Ok(ScanResult {
            success: true,
            processed: 0,
            evicted: 0,
            un_evicted: 0,
            files_on_disk: 0,
            error: None,
            unchecked_folders: Vec::new(),
            empty_folders: Vec::new(),
        });
    }

    // Progress budget: file scan 0–50%, DB reconcile 50–99%. Reserve 100% for the
    // C# EvictionScanComplete event so the UI never shows "done" while post-processing runs.
    const FILE_SCAN_PROGRESS_START: f64 = 0.0;
    const FILE_SCAN_PROGRESS_END: f64 = 50.0;
    const DB_PROGRESS_START: f64 = 50.0;
    const DB_PROGRESS_END: f64 = 99.0;

    write_progress(
        progress_path,
        reporter,
        "running",
        "signalr.evictionScan.scanning",
        json!({}),
        FILE_SCAN_PROGRESS_START,
        0,
        0,
        0,
        0,
    )?;

    let repair = match repair_path {
        Some(repair_path) => {
            let operation_id = operation_id.context("--repair requires --operation-id")?;
            let (original_id, sources, selected_target) = read_repair(Path::new(repair_path))?;
            if original_id == operation_id {
                anyhow::bail!(
                    "repair document operation ID must differ from the scan checkpoint operation ID"
                );
            }
            Some((original_id, sources, selected_target))
        }
        None => None,
    };

    // The scan's evidence is the file list built next. A row written after this point is judged
    // by the next scan, and an eviction is dated when the list was taken, never later (the child
    // runs on the API host, so the eviction time and CachedAtUtc come from one clock even with a
    // remote database).
    let pool = db::create_pool().await?;
    let index_built_at = chrono::Utc::now();
    let newest_download_id: i64 =
        sqlx::query_scalar(r#"SELECT COALESCE(MAX("Id"), 0) FROM "Downloads""#)
            .fetch_one(&pool)
            .await
            .context("Failed to read the newest download id")?;

    // Step 2: Build HashSet of all files on disk across all cache directories
    let file_scan_span = FILE_SCAN_PROGRESS_END - FILE_SCAN_PROGRESS_START;
    let mut report_file_count = |files_found| {
        // Asymptotic curve toward FILE_SCAN_PROGRESS_END — we don't know the total upfront.
        let fraction = 1.0 - 1.0 / (1.0 + files_found as f64 / 1_000_000.0);
        let percent = FILE_SCAN_PROGRESS_START + fraction * file_scan_span;
        let _ = write_progress(
            progress_path,
            reporter,
            "running",
            "signalr.evictionScan.scanningFiles",
            json!({ "filesFound": files_found }),
            percent,
            0,
            0,
            0,
            0,
        );
    };
    let normal_roots;
    let repair_index;
    let target;
    if let Some((original_id, sources, selected_target)) = repair {
        repair_index = Some(cache_eviction_paths::collect_files_for_repair(
            &datasources,
            &sources,
            original_id,
            &mut report_file_count,
        )?);
        normal_roots = None;
        target = selected_target;
    } else {
        repair_index = None;
        normal_roots = Some(cache_eviction_paths::DatasourceRoots::from_configs(
            &datasources,
        ));
        target = TargetSelector::Bulk;
    }
    let datasource_roots = repair_index
        .as_ref()
        .map(|repair| &repair.roots)
        .or(normal_roots.as_ref())
        .context("eviction scan datasource roots are unavailable")?;
    let normal_files;
    let unchecked_folders;
    let empty_folders;
    let files_on_disk = if let Some(repair) = repair_index.as_ref() {
        unchecked_folders = Vec::new();
        empty_folders = Vec::new();
        &repair.files
    } else {
        let collected =
            cache_eviction_paths::collect_files_on_disk(&datasources, &mut report_file_count);
        normal_files = collected.files;
        unchecked_folders = collected.unchecked_folders;
        empty_folders = collected.empty_folders;
        &normal_files
    };

    if repair_index.is_none() && files_on_disk.is_empty() && operation_id.is_none() {
        eprintln!("[EvictionScan] No cache files found on disk - skipping to prevent false eviction flags");
        return Ok(ScanResult {
            success: true,
            processed: 0,
            evicted: 0,
            un_evicted: 0,
            files_on_disk: 0,
            error: None,
            unchecked_folders,
            empty_folders,
        });
    }

    let total_files = files_on_disk.len();
    eprintln!(
        "[EvictionScan] Found {} cache files on disk across {} datasource(s)",
        total_files,
        datasources.len()
    );

    // Step 3: Record the checkpoint
    if let Some(operation_id) = operation_id {
        ensure_checkpoint(&pool, operation_id).await?;
    }
    if repair_index.is_none() && files_on_disk.is_empty() {
        eprintln!("[EvictionScan] No cache files found on disk - skipping to prevent false eviction flags");
        return Ok(ScanResult {
            success: true,
            processed: 0,
            evicted: 0,
            un_evicted: 0,
            files_on_disk: 0,
            error: None,
            unchecked_folders,
            empty_folders,
        });
    }

    // Count total inactive downloads for progress estimation
    let total_estimate: i64 =
        sqlx::query_scalar(r#"SELECT COUNT(*) FROM "Downloads" WHERE "IsActive" = false"#)
            .fetch_one(&pool)
            .await
            .unwrap_or_else(|e| {
                eprintln!(
                    "[EvictionScan] Warning: failed to estimate total downloads: {}",
                    e
                );
                0
            });

    let total_estimate = total_estimate as usize;

    // Step 4: Process downloads in batches
    let batch_size: i64 = 2000;
    let mut total_evicted: usize = 0;
    let mut total_un_evicted: usize = 0;
    let mut total_processed: usize = 0;
    let mut last_processed_id: i64 = 0;

    // Probe memo: many downloads share a probe tuple, and the file-name index does not change during the scan.
    // Each flush replaces the memo after folding its results, so a tuple seen again later is probed again with
    // the same answer. Keyed by ProbeKey::memo_key.
    let mut probe_memo: HashMap<u128, bool> = HashMap::new();
    let mut tuples_probed: usize = 0;

    loop {
        // Step A: Fetch a batch of distinct inactive download IDs
        let download_rows = sqlx::query(
            r#"
            SELECT "Id" as download_id, "IsEvicted" as is_evicted,
                   "CacheHitBytes" as cache_hit_bytes, "CacheMissBytes" as cache_miss_bytes,
                   "Datasource" as datasource, "Service" as service,
                   COALESCE("BattleNetAppId", "RiotAppId", "XboxAppId") as named_key,
                   "SteamAppId" as steam_app_id, "DepotId" as depot_id,
                   "EpicAppId" as epic_app_id
            FROM "Downloads"
            WHERE "IsActive" = false AND "Id" > $1 AND "Id" <= $3
            ORDER BY "Id"
            LIMIT $2
            "#,
        )
        .bind(last_processed_id)
        .bind(batch_size)
        .bind(newest_download_id)
        .fetch_all(&pool)
        .await
        .with_context(|| "Failed to fetch downloads")?;

        if download_rows.is_empty() {
            break;
        }

        let download_ids: Vec<i64> = download_rows.iter().map(|r| r.get("download_id")).collect();
        let download_evicted: HashMap<i64, bool> = download_rows
            .iter()
            .map(|r| (r.get("download_id"), r.get("is_evicted")))
            .collect();
        // Cache-evidence inputs per download, kept as separate (hit, miss) byte counts
        // because MISS bytes only count as evidence under the monolithic key scheme - the
        // rule lives in DownloadProbe::was_cached, which reads the folded probe facts.
        let download_cache_bytes: HashMap<i64, (i64, i64)> = download_rows
            .iter()
            .map(|r| {
                let hit: i64 = r.get("cache_hit_bytes");
                let miss: i64 = r.get("cache_miss_bytes");
                (r.get("download_id"), (hit, miss))
            })
            .collect();
        let download_identity: HashMap<i64, DownloadIdentity> = download_rows
            .iter()
            .map(|row| {
                (
                    row.get("download_id"),
                    DownloadIdentity {
                        datasource: row.get("datasource"),
                        service: row.get("service"),
                        named_key: row.get("named_key"),
                        steam_app_id: row.get("steam_app_id"),
                        depot_id: row.get("depot_id"),
                        epic_app_id: row.get("epic_app_id"),
                    },
                )
            })
            .collect();

        let Some(last_download_id) = download_ids.last().copied() else {
            break;
        };
        last_processed_id = last_download_id;
        let batch_count = download_ids.len();

        // Step B: stream log entries for these downloads (single int8[] array bind).
        // GROUP BY (download_id, service, url, datasource) + MAX("BytesServed") + distinct
        // non-empty HttpRange values collapses duplicate rows to one per probe tuple and carries
        // both the URL's largest observed byte size and its logged byte ranges for
        // ProbeKey::has_cache_file.
        // Rows arrive ordered by download, so each row folds into its download summary at once and no row set
        // is held beside the probe structures.
        let mut summaries: HashMap<i64, cache_eviction_paths::DownloadProbe> = HashMap::new();
        let mut pending: HashMap<u128, PendingProbe> = HashMap::new();
        {
            let mut log_rows = sqlx::query(
                r#"
                SELECT "DownloadId" as download_id, "Service" as service, "Url" as url, "Datasource" as datasource,
                       MAX("BytesServed") as bytes_served,
                       array_agg(DISTINCT "HttpRange") FILTER (WHERE "HttpRange" IS NOT NULL AND "HttpRange" <> '') as logged_ranges
                FROM "LogEntries"
                WHERE "DownloadId" = ANY($1)
                GROUP BY "DownloadId", "Service", "Url", "Datasource"
                ORDER BY "DownloadId"
                "#
            )
            .bind(&download_ids)
            .fetch(&pool);
            while let Some(row) = log_rows
                .try_next()
                .await
                .context("Failed to fetch log entries")?
            {
                let download_id: i64 = row.get("download_id");
                let service: Option<String> = row.get("service");
                let url: Option<String> = row.get("url");
                // A log row holds the first characters of a long name and the download all of it, so the
                // cache root is looked up by the download's name when the two are the same datasource.
                let logged_datasource: Option<String> = row.get("datasource");
                let datasource = download_identity
                    .get(&download_id)
                    .and_then(|identity| identity.datasource.as_deref())
                    .filter(|name| {
                        logged_datasource.as_deref().is_some_and(|logged| {
                            clamp_chars(name, LOG_ENTRY_DATASOURCE_MAX_CHARS)
                                .eq_ignore_ascii_case(logged)
                        })
                    })
                    .map(str::to_string)
                    .or(logged_datasource);
                summaries
                    .entry(download_id)
                    .or_default()
                    .note_origin(datasource.clone());
                // MAX() is typed nullable; NULL means no usable size, which becomes 0.
                let bytes_served: Option<i64> = row.get("bytes_served");
                // array_agg() with FILTER returns NULL when a group has no non-empty HttpRange.
                let logged_ranges: Option<Vec<String>> = row.get("logged_ranges");
                if let (Some(service), Some(url)) = (service, url) {
                    let key = cache_eviction_paths::ProbeKey::new(
                        &service,
                        url,
                        datasource.as_deref(),
                        bytes_served.unwrap_or(0),
                        logged_ranges.unwrap_or_default(),
                        datasource_roots,
                    );
                    summaries.entry(download_id).or_default().note_key(
                        &key,
                        files_on_disk,
                        repair_index.as_ref(),
                    );
                    if let Some(cached) = probe_memo.get(&key.memo_key) {
                        summaries.entry(download_id).or_default().note_hit(*cached);
                    } else if let Some(entry) = pending.get_mut(&key.memo_key) {
                        entry.downloads.insert(download_id);
                    } else {
                        pending.insert(
                            key.memo_key,
                            PendingProbe {
                                key,
                                downloads: HashSet::from([download_id]),
                            },
                        );
                        if pending.len() >= 50_000 {
                            flush_pending(
                                &mut pending,
                                &mut probe_memo,
                                &mut summaries,
                                &mut tuples_probed,
                                files_on_disk,
                            );
                        }
                    }
                }
            }
        }
        flush_pending(
            &mut pending,
            &mut probe_memo,
            &mut summaries,
            &mut tuples_probed,
            files_on_disk,
        );

        // Decide each download's eviction state from POSITIVE disk evidence only.
        //
        // A positive hit from any probe key proves presence regardless of whether the remaining
        // keys can prove absence. Only an all-miss result consults the absence policy: resolved
        // Monolithic keys retain the shipped any-indexed-root rule, while BareMetal requires
        // every key's root and recipe to be checkable. We assert IsEvicted=true ONLY for a
        // download whose files are confirmed absent. Unverifiable absence never creates a new
        // eviction; it either abstains or conservatively clears a stale flag as described below.
        //
        // Unverifiable shapes that must not stamp false "Evicted" badges on games
        // whose files are still on disk:
        //   1. No usable log entries (no rows, or every row had a NULL Service/Url and
        //      was filtered out by the Step B query) → no (service, url) to hash. The
        //      old code evicted these BLIND. This is exactly how a freshly-added game
        //      gets wrongly evicted — e.g. a shared/mis-mapped depot removal rewrote its
        //      lines out of access.log and a later reprocess left the Downloads row
        //      without LogEntries, or the Download↔LogEntry association simply lagged.
        //   2. Every key resolves to a datasource cache root that isn't on disk right
        //      now (relocated/offline/removed mount). `has_cache_file` returns false for
        //      an unindexed root, but that means "we didn't look here", not "it's gone".
        //   3. A bare-metal key has no supported per-vhost recipe, or any of its roots is
        //      offline. An empty candidate iterator is not proof that the file is gone.
        //
        // The verified branch below still evicts downloads whose files are genuinely
        // missing, so legitimate nginx evictions are unaffected. Clearing stale flags
        // here counts toward `un_evicted`, which drives the C# reverse-reconcile that
        // self-heals the dependent CachedGameDetections badge.
        let mut ids_to_evict: Vec<i64> = Vec::new();
        let mut ids_to_unevict: Vec<i64> = Vec::new();
        let mut unverifiable_cleared = 0usize;
        let mut page_processed = 0usize;

        for download_id in &download_ids {
            let identity = download_identity
                .get(download_id)
                .context("download identity is missing from its scan page")?;
            let summary = summaries.get(download_id);
            let origins: &[Option<String>] = summary.map(|s| s.origins.as_slice()).unwrap_or(&[]);
            if let Some(repair) = repair_index.as_ref() {
                if !target.matches(
                    identity.steam_app_id,
                    identity.depot_id,
                    identity.epic_app_id.as_deref(),
                    identity.named_key.as_deref(),
                    identity.service.as_deref(),
                ) || !repair.intersects(identity.datasource.as_deref(), origins)
                {
                    continue;
                }
            }
            page_processed += 1;
            let is_evicted = download_evicted.get(download_id).copied().unwrap_or(false);
            let has_cache_file = summary.is_some_and(|summary| summary.has_hit);

            // A positive hit is conclusive presence and is classified first. Absence is
            // verifiable only when the complete key set satisfies its scheme policy; unsupported
            // bare-metal recipes clear stale flags, while offline/unresolved keys abstain.
            let has_probe_keys = summary.is_some_and(|summary| summary.has_keys);
            let mut can_verify_absence = if let Some(repair) = repair_index.as_ref() {
                let origins_checked =
                    repair.origins_can_verify_absence(identity.datasource.as_deref(), origins);
                let keyless_empty = !has_probe_keys
                    && repair.origins_are_trusted_empty(identity.datasource.as_deref(), origins);
                let repair_can_verify =
                    summary.is_some_and(|summary| summary.can_verify_repair_absence());
                origins_checked && (repair_can_verify || keyless_empty)
            } else {
                summary.is_some_and(|summary| summary.can_verify_absence())
            };
            let has_unknown_recipe = summary.is_some_and(|summary| summary.any_unknown_recipe);
            let (hit_bytes, miss_bytes) = download_cache_bytes
                .get(download_id)
                .copied()
                .unwrap_or((0, 0));
            let was_cached = if !has_probe_keys {
                // A keyless download has no key to read the bare-metal fact from, so a
                // repair scan supplies it from the download's origins instead.
                let mut keyless = cache_eviction_paths::DownloadProbe::default();
                if let Some(repair) = repair_index.as_ref() {
                    keyless.any_bare_metal =
                        repair.origins_include_bare_metal(identity.datasource.as_deref(), origins);
                }
                keyless.was_cached(hit_bytes, miss_bytes)
            } else {
                summary.is_some_and(|summary| summary.was_cached(hit_bytes, miss_bytes))
            };
            if repair_index.is_some() && !has_probe_keys && !was_cached {
                can_verify_absence = false;
            }
            let action = if repair_index.is_some() && !has_cache_file && !can_verify_absence {
                DownloadAction::NoOp
            } else {
                classify_download(
                    has_cache_file,
                    can_verify_absence,
                    has_probe_keys,
                    has_unknown_recipe,
                    is_evicted,
                    was_cached,
                )
            };
            match action {
                DownloadAction::Evict => ids_to_evict.push(*download_id),
                DownloadAction::Unevict => ids_to_unevict.push(*download_id),
                DownloadAction::ClearUnverifiable => {
                    ids_to_unevict.push(*download_id);
                    unverifiable_cleared += 1;
                }
                DownloadAction::NoOp => {}
            }
        }

        if unverifiable_cleared > 0 {
            eprintln!(
                "[EvictionScan] Cleared stale IsEvicted on {} unverifiable download(s) with no probe keys or no supported bare-metal recipe. Offline-mount and unresolved-datasource downloads are left untouched to avoid badge-flap.",
                unverifiable_cleared
            );
        }

        // Apply every page and its durable counters in one transaction. A page that changes
        // no flags still advances Processed, so a stopped child cannot lose committed work
        // between PostgreSQL and the optional progress file.
        let mut page_evicted = 0usize;
        let mut page_un_evicted = 0usize;
        if (operation_id.is_some() && page_processed > 0)
            || !ids_to_evict.is_empty()
            || !ids_to_unevict.is_empty()
        {
            let mut tx = pool
                .begin()
                .await
                .with_context(|| "Failed to begin eviction batch transaction")?;
            if !ids_to_evict.is_empty() {
                let mut rows = Vec::with_capacity(ids_to_evict.len());
                for download_id in &ids_to_evict {
                    let (hit_bytes, miss_bytes) = download_cache_bytes
                        .get(download_id)
                        .copied()
                        .with_context(|| {
                            format!(
                                "Download {download_id} is missing byte totals from its scan page"
                            )
                        })?;
                    rows.push((*download_id, hit_bytes, miss_bytes));
                }
                let changed =
                    evict_unchanged_downloads_tx(&mut tx, &rows, index_built_at).await? as usize;
                page_evicted = changed;
                if changed < rows.len() {
                    eprintln!(
                        "[EvictionScan] Left {} changed download(s) for the next scan.",
                        rows.len() - changed
                    );
                }
            }
            if !ids_to_unevict.is_empty() {
                let mut rows = Vec::with_capacity(ids_to_unevict.len());
                for download_id in &ids_to_unevict {
                    let (hit_bytes, miss_bytes) = download_cache_bytes
                        .get(download_id)
                        .copied()
                        .with_context(|| {
                            format!(
                                "Download {download_id} is missing byte totals from its scan page"
                            )
                        })?;
                    rows.push((*download_id, hit_bytes, miss_bytes));
                }
                page_un_evicted =
                    update_download_eviction_state_tx(&mut tx, &rows, false).await? as usize;
                if page_un_evicted < rows.len() {
                    eprintln!(
                        "[EvictionScan] Left {} changed download(s) for the next scan.",
                        rows.len() - page_un_evicted
                    );
                }
            }
            if let Some(operation_id) = operation_id {
                update_checkpoint_tx(
                    &mut tx,
                    operation_id,
                    page_processed,
                    page_evicted,
                    page_un_evicted,
                )
                .await?;
            }
            tx.commit()
                .await
                .with_context(|| "Failed to commit eviction batch transaction")?;
        }

        total_evicted += page_evicted;
        total_un_evicted += page_un_evicted;
        total_processed += page_processed;

        // Write progress (50–99% band; never 100% — C# owns completion)
        let db_span = DB_PROGRESS_END - DB_PROGRESS_START;
        let percent = if total_estimate > 0 {
            DB_PROGRESS_START
                + (total_processed as f64 / total_estimate as f64 * db_span).min(db_span)
        } else {
            DB_PROGRESS_START
        };

        write_progress(
            progress_path,
            reporter,
            "running",
            "signalr.evictionScan.progress",
            json!({ "totalProcessed": total_processed, "totalEstimate": total_estimate }),
            percent,
            total_processed,
            total_estimate,
            total_evicted,
            total_un_evicted,
        )?;

        // These maps are the page. Drop them before asking glibc to return their pages,
        // or the trim runs while the page is still live and the next page stacks on top.
        drop(summaries);
        drop(pending);
        release_freed_heap();

        // Cooperative cancellation: between-batch check (after a full batch has committed).
        // Never leaves a half-written batch: the transaction above either committed or rolled back.
        if cancel::is_canceled() {
            eprintln!(
                "[EvictionScan] Cancellation requested after batch — processed {} downloads so far, exiting.",
                total_processed
            );
            break;
        }

        // If we got fewer downloads than batch_size, we've reached the end
        if (batch_count as i64) < batch_size {
            break;
        }
    }

    eprintln!(
        "[EvictionScan] Scan complete: processed {} downloads, {} newly evicted, {} un-evicted (re-cached), {} files on disk, {} tuples probed, {} entries in probe memo",
        total_processed,
        total_evicted,
        total_un_evicted,
        total_files,
        tuples_probed,
        probe_memo.len()
    );

    // Final Rust progress tick — still "running" at 99% so the frontend waits for
    // EvictionScanComplete from C# after post-processing (detection recovery, etc.).
    write_progress(
        progress_path,
        reporter,
        "running",
        "signalr.evictionScan.finalizing",
        json!({ "totalProcessed": total_processed, "totalEvicted": total_evicted, "totalUnEvicted": total_un_evicted }),
        DB_PROGRESS_END,
        total_processed,
        total_estimate,
        total_evicted,
        total_un_evicted,
    )?;

    Ok(ScanResult {
        success: true,
        processed: total_processed,
        evicted: total_evicted,
        un_evicted: total_un_evicted,
        files_on_disk: total_files,
        error: None,
        unchecked_folders,
        empty_folders,
    })
}

/// Marks rows evicted only when they are still the rows the scan judged: inactive, with the
/// byte totals it read with the page. An ingest pass that continued one of them since the page
/// read changed its totals or made it active, so it waits for the next scan instead of being
/// hidden (or, in remove mode, deleted with its log entries) on old evidence. `evicted_at` is
/// when the scan took its file list: an eviction counts only against records made before it.
async fn evict_unchanged_downloads_tx(
    tx: &mut Transaction<'_, Postgres>,
    rows: &[(i64, i64, i64)],
    evicted_at: chrono::DateTime<chrono::Utc>,
) -> Result<u64> {
    let ids: Vec<i64> = rows.iter().map(|(id, _, _)| *id).collect();
    let hits: Vec<i64> = rows.iter().map(|(_, hit, _)| *hit).collect();
    let misses: Vec<i64> = rows.iter().map(|(_, _, miss)| *miss).collect();
    let result = sqlx::query(
        r#"
        UPDATE "Downloads" d
        SET "IsEvicted" = true, "EvictedAtUtc" = $4::timestamptz
        FROM UNNEST($1::bigint[], $2::bigint[], $3::bigint[]) AS u(id, hit, miss)
        WHERE d."Id" = u.id
          AND d."CacheHitBytes" = u.hit
          AND d."CacheMissBytes" = u.miss
          AND d."IsActive" = false
          AND d."IsEvicted" = false
        "#,
    )
    .bind(ids)
    .bind(hits)
    .bind(misses)
    .bind(evicted_at)
    .execute(&mut **tx)
    .await
    .context("Failed to mark unchanged downloads evicted")?;

    Ok(result.rows_affected())
}

/// Transaction-scoped variant used by the per-batch transaction in run_scan.
/// Executes within a caller-owned transaction so that evict + unevict UPDATEs for the
/// same batch are atomic.
async fn update_download_eviction_state_tx(
    tx: &mut Transaction<'_, Postgres>,
    rows: &[(i64, i64, i64)],
    is_evicted: bool,
) -> Result<u64> {
    let error_context = if is_evicted {
        "Failed to update evicted downloads (tx)"
    } else {
        "Failed to update un-evicted downloads (tx)"
    };

    let ids: Vec<i64> = rows.iter().map(|(id, _, _)| *id).collect();
    let hits: Vec<i64> = rows.iter().map(|(_, hit, _)| *hit).collect();
    let misses: Vec<i64> = rows.iter().map(|(_, _, miss)| *miss).collect();
    let result = sqlx::query(
        r#"
        UPDATE "Downloads" d
        SET "IsEvicted" = $1
        FROM UNNEST($2::bigint[], $3::bigint[], $4::bigint[]) AS u(id, hit, miss)
        WHERE d."Id" = u.id
          AND d."CacheHitBytes" = u.hit
          AND d."CacheMissBytes" = u.miss
          AND d."IsActive" = false
          AND d."IsEvicted" <> $1
        "#,
    )
    .bind(is_evicted)
    .bind(ids)
    .bind(hits)
    .bind(misses)
    .execute(&mut **tx)
    .await
    .with_context(|| error_context)?;

    Ok(result.rows_affected())
}

async fn update_checkpoint_tx(
    tx: &mut Transaction<'_, Postgres>,
    operation_id: uuid::Uuid,
    processed: usize,
    evicted: usize,
    un_evicted: usize,
) -> Result<()> {
    let processed =
        i32::try_from(processed).context("eviction processed counter exceeds integer")?;
    let evicted = i32::try_from(evicted).context("eviction counter exceeds integer")?;
    let un_evicted = i32::try_from(un_evicted).context("un-eviction counter exceeds integer")?;
    let result = sqlx::query(
        r#"
        UPDATE "EvictionScanCheckpoints"
        SET "Processed" = "Processed" + $2,
            "Evicted" = "Evicted" + $3,
            "UnEvicted" = "UnEvicted" + $4
        WHERE "OperationId" = $1::uuid
          AND "FinalizedAtUtc" IS NULL
        "#,
    )
    .bind(operation_id.hyphenated().to_string())
    .bind(processed)
    .bind(evicted)
    .bind(un_evicted)
    .execute(&mut **tx)
    .await
    .context("Failed to update eviction scan checkpoint")?;

    if result.rows_affected() != 1 {
        anyhow::bail!(
            "eviction scan checkpoint is missing or finalized for operation {}",
            operation_id
        );
    }

    Ok(())
}

async fn ensure_checkpoint(pool: &PgPool, operation_id: uuid::Uuid) -> Result<()> {
    let checkpoint_ready: bool = sqlx::query_scalar(
        r#"
        SELECT EXISTS (
            SELECT 1
            FROM "EvictionScanCheckpoints"
            WHERE "OperationId" = $1::uuid
              AND "FinalizedAtUtc" IS NULL
        )
        "#,
    )
    .bind(operation_id.hyphenated().to_string())
    .fetch_one(pool)
    .await
    .context("Failed to verify eviction scan checkpoint")?;
    if !checkpoint_ready {
        anyhow::bail!(
            "eviction scan checkpoint is missing or finalized for operation {}",
            operation_id
        );
    }
    Ok(())
}

/// Writes the (optional) progress file exactly as before, then emits a stdout progress event via
/// `reporter` (file write first). Every checkpoint in this file uses status "running" - the
/// terminal started/complete/failed events are emitted separately in `main()` from the real
/// `ScanResult`, so this always maps to `emit_progress`.
#[allow(clippy::too_many_arguments)]
fn write_progress(
    progress_path: Option<&Path>,
    reporter: &ProgressReporter,
    status: &str,
    stage_key: &str,
    context: serde_json::Value,
    percent_complete: f64,
    processed: usize,
    total_estimate: usize,
    evicted: usize,
    un_evicted: usize,
) -> Result<()> {
    write_progress_file(
        progress_path,
        status,
        stage_key,
        &context,
        percent_complete,
        processed,
        total_estimate,
        evicted,
        un_evicted,
    )?;

    reporter.emit_progress(percent_complete, stage_key, context);

    Ok(())
}

/// File-only half of `write_progress`: writes the checkpoint without emitting any stdout
/// event, so `main()` can seed the file before `emit_started` (a "started" event has its own
/// emit and must not be preceded by a stray progress event on the stdout channel).
#[allow(clippy::too_many_arguments)]
fn write_progress_file(
    progress_path: Option<&Path>,
    status: &str,
    stage_key: &str,
    context: &serde_json::Value,
    percent_complete: f64,
    processed: usize,
    total_estimate: usize,
    evicted: usize,
    un_evicted: usize,
) -> Result<()> {
    if let Some(path) = progress_path {
        let progress = ProgressData {
            status: status.to_string(),
            stage_key: stage_key.to_string(),
            context: context.clone(),
            percent_complete,
            processed,
            total_estimate,
            evicted,
            un_evicted,
            timestamp: progress_utils::current_timestamp(),
        };

        progress_utils::write_progress_json(path, &progress)?;
    }

    Ok(())
}

#[cfg(test)]
mod tests {
    use super::{
        cache_eviction_paths, classify_download, classify_unverifiable, classify_verifiable,
        datasource_slice_sizes, evict_unchanged_downloads_tx, flush_pending, read_repair,
        run_scan, update_checkpoint_tx, update_download_eviction_state_tx, Args,
        DatasourceConfig, DownloadAction, PendingProbe, RepairTarget, ScanResult, TargetSelector,
        UnverifiableAction, VerifiableAction,
    };
    use std::collections::{HashMap, HashSet};
    use chrono::TimeZone;
    use clap::Parser;
    use lancache_processor::cache_repair;
    use lancache_processor::cache_utils;
    use lancache_processor::progress_events::ProgressReporter;
    use sqlx::postgres::PgPoolOptions;
    use sqlx::{PgPool, Row};
    use uuid::Uuid;

    // The scan-level tests point DATABASE_URL at their own schema, and that variable is
    // process-wide. run_scan_in_schema owns this lock around the run, or one test would
    // connect to another test's schema.
    // An async lock, because the guard is held across the awaited run.
    static DATABASE_URL_LOCK: tokio::sync::Mutex<()> = tokio::sync::Mutex::const_new(());

    async fn isolated_pool(test_name: &str) -> Option<(PgPool, String)> {
        let Ok(connection) = std::env::var("LANCACHE_TEST_DATABASE_URL") else {
            println!("SKIP (LANCACHE_TEST_DATABASE_URL unset): {test_name}");
            return None;
        };
        let pool = PgPoolOptions::new()
            .max_connections(1)
            .connect(&connection)
            .await
            .expect("connect to isolated test PostgreSQL");
        let schema = format!("eviction_{}", Uuid::new_v4().simple());
        sqlx::query(&format!(r#"CREATE SCHEMA "{schema}""#))
            .execute(&pool)
            .await
            .expect("create isolated test schema");
        Some((pool, schema))
    }

    async fn run_scan_in_schema(
        schema: &str,
        datasource_path: &std::path::Path,
        operation_id: Option<&str>,
        repair_path: Option<&std::path::Path>,
    ) -> anyhow::Result<ScanResult> {
        let connection = std::env::var("LANCACHE_TEST_DATABASE_URL")
            .expect("isolated pool requires the test database connection");
        let separator = if connection.contains('?') { '&' } else { '?' };
        let _database_url_guard = DATABASE_URL_LOCK.lock().await;
        let previous_database_url = std::env::var("DATABASE_URL").ok();
        std::env::set_var(
            "DATABASE_URL",
            format!("{connection}{separator}options=-csearch_path%3D{schema}"),
        );
        let datasource_text = datasource_path.to_string_lossy().into_owned();
        let repair_text = repair_path.map(|path| path.to_string_lossy().into_owned());
        let result = run_scan(
            &datasource_text,
            None,
            operation_id,
            repair_text.as_deref(),
            &ProgressReporter::new(false),
        )
        .await;
        match previous_database_url {
            Some(value) => std::env::set_var("DATABASE_URL", value),
            None => std::env::remove_var("DATABASE_URL"),
        }
        result
    }

    fn write_datasource_config(
        directory: &std::path::Path,
        cache_root: &std::path::Path,
        scheme: &str,
    ) -> std::path::PathBuf {
        let path = directory.join("datasources.json");
        std::fs::write(
            &path,
            serde_json::to_vec(&serde_json::json!([{
                "name": "default",
                "cachePath": cache_root,
                "isDefault": true,
                "keyScheme": scheme
            }]))
            .unwrap(),
        )
        .unwrap();
        path
    }

    /// Builds a resolved ProbeKey under the given key scheme for the was_cached tests.
    fn scheme_key(key_scheme: &str) -> cache_eviction_paths::ProbeKey {
        let datasources = [DatasourceConfig {
            name: "ds".to_string(),
            cache_path: "cache".to_string(),
            is_default: true,
            key_scheme: key_scheme.to_string(),
            slice_size: None,
            remove_mode: false,
            slice_sizes: Vec::new(),
        }];
        let roots = cache_eviction_paths::DatasourceRoots::from_configs(&datasources);
        cache_eviction_paths::ProbeKey::new(
            "steam",
            "/depot/1/chunk/abcdef".to_string(),
            Some("ds"),
            0,
            Vec::new(),
            &roots,
        )
    }

    fn write_repair(
        directory: &std::path::Path,
        original_id: Uuid,
        cache_path: &std::path::Path,
        key_scheme: &str,
    ) -> std::path::PathBuf {
        let path = directory.join("repair.json");
        std::fs::write(
            &path,
            serde_json::to_vec(&serde_json::json!({
                "version": 1,
                "operationId": original_id.to_string(),
                "sources": [{
                    "name": "default",
                    "cachePath": cache_path,
                    "keyScheme": key_scheme
                }],
                "target": null
            }))
            .unwrap(),
        )
        .unwrap();
        path
    }

    #[test]
    fn repair_document_keeps_original_receipt_owner_separate_from_scan_attempt() {
        let fixture = tempfile::tempdir().unwrap();
        let cache_path = fixture.path().join("cache");
        let cache_file = cache_eviction_paths::create_cache_file(&cache_path);
        let original_id = Uuid::new_v4();
        let attempt_id = Uuid::new_v4();
        let original_text = original_id.to_string();
        let receipt = cache_repair::prepare_receipt(&cache_path, Some(&original_text))
            .unwrap()
            .unwrap();
        let receipt_bytes = std::fs::read(&receipt).unwrap();
        std::fs::remove_file(cache_file).unwrap();
        let repair_path = write_repair(fixture.path(), original_id, &cache_path, "monolithic");

        let (receipt_owner, sources, target) = read_repair(&repair_path).unwrap();
        let datasources = [DatasourceConfig {
            name: "default".to_string(),
            cache_path: cache_path.to_string_lossy().into_owned(),
            is_default: true,
            key_scheme: "monolithic".to_string(),
            slice_size: None,
            remove_mode: false,
            slice_sizes: Vec::new(),
        }];
        let repair = cache_eviction_paths::collect_files_for_repair(
            &datasources,
            &sources,
            receipt_owner,
            |_| {},
        )
        .unwrap();

        assert_eq!(receipt_owner, original_id);
        assert_ne!(receipt_owner, attempt_id);
        assert_eq!(target, TargetSelector::Bulk);
        assert!(repair.files.is_empty());
        assert_eq!(std::fs::read(&receipt).unwrap(), receipt_bytes);
        assert!(
            !cache_repair::receipt_path(&cache_path.canonicalize().unwrap(), attempt_id).exists()
        );
    }

    #[tokio::test]
    async fn repair_rejects_equal_receipt_and_checkpoint_ids_before_scan() {
        let fixture = tempfile::tempdir().unwrap();
        let cache_path = fixture.path().join("cache");
        std::fs::create_dir_all(&cache_path).unwrap();
        let operation_id = Uuid::new_v4();
        let repair_path = write_repair(fixture.path(), operation_id, &cache_path, "monolithic");
        let datasource_path = write_datasource_config(fixture.path(), &cache_path, "monolithic");

        let operation_text = operation_id.to_string();
        let repair_text = repair_path.to_string_lossy().into_owned();
        let datasource_text = datasource_path.to_string_lossy().into_owned();
        let error = run_scan(
            &datasource_text,
            None,
            Some(&operation_text),
            Some(&repair_text),
            &ProgressReporter::new(false),
        )
        .await
        .err()
        .expect("equal receipt and checkpoint IDs must fail");

        assert!(error
            .to_string()
            .contains("must differ from the scan checkpoint operation ID"));
    }

    #[test]
    fn repair_target_accepts_only_supported_selector_forms() {
        assert_eq!(
            TargetSelector::from_target(None).unwrap(),
            TargetSelector::Bulk
        );
        assert_eq!(
            TargetSelector::from_target(Some(RepairTarget {
                steam_app_id: Some(440),
                steam_depot_ids: vec![441, 442],
                epic_game: None,
                game_name: None,
                service: None,
                game_key: None,
            }))
            .unwrap(),
            TargetSelector::Steam {
                app_id: 440,
                depot_ids: vec![441, 442]
            }
        );
        assert_eq!(
            TargetSelector::from_target(Some(RepairTarget {
                steam_app_id: None,
                steam_depot_ids: vec![],
                epic_game: Some("Fortnite".to_string()),
                game_name: None,
                service: None,
                game_key: Some("catalog-id".to_string()),
            }))
            .unwrap(),
            TargetSelector::Epic {
                app_id: "catalog-id".to_string()
            }
        );
        assert_eq!(
            TargetSelector::from_target(Some(RepairTarget {
                steam_app_id: None,
                steam_depot_ids: vec![],
                epic_game: None,
                game_name: Some("Diablo IV".to_string()),
                service: Some("blizzard".to_string()),
                game_key: Some("fen".to_string()),
            }))
            .unwrap(),
            TargetSelector::Named {
                key: "fen".to_string(),
                service: "blizzard".to_string()
            }
        );
        assert_eq!(
            TargetSelector::from_target(Some(RepairTarget {
                steam_app_id: None,
                steam_depot_ids: vec![],
                epic_game: None,
                game_name: None,
                service: Some("steam".to_string()),
                game_key: None,
            }))
            .unwrap(),
            TargetSelector::Service {
                service: "steam".to_string()
            }
        );

        for invalid in [
            RepairTarget {
                steam_app_id: None,
                steam_depot_ids: vec![],
                epic_game: None,
                game_name: None,
                service: None,
                game_key: None,
            },
            RepairTarget {
                steam_app_id: None,
                steam_depot_ids: vec![441],
                epic_game: None,
                game_name: None,
                service: None,
                game_key: None,
            },
            RepairTarget {
                steam_app_id: Some(440),
                steam_depot_ids: vec![],
                epic_game: Some("Fortnite".to_string()),
                game_name: None,
                service: None,
                game_key: None,
            },
            RepairTarget {
                steam_app_id: None,
                steam_depot_ids: vec![],
                epic_game: None,
                game_name: Some("Diablo IV".to_string()),
                service: None,
                game_key: Some("fen".to_string()),
            },
            RepairTarget {
                steam_app_id: None,
                steam_depot_ids: vec![],
                epic_game: Some("Fortnite".to_string()),
                game_name: None,
                service: None,
                game_key: None,
            },
            RepairTarget {
                steam_app_id: None,
                steam_depot_ids: vec![],
                epic_game: None,
                game_name: Some("Diablo IV".to_string()),
                service: Some("blizzard".to_string()),
                game_key: Some(" ".to_string()),
            },
        ] {
            assert!(TargetSelector::from_target(Some(invalid)).is_err());
        }
    }

    #[test]
    fn repair_documents_the_server_writes_parse_for_every_target_kind() {
        let fixtures = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("tests/fixtures/repair-documents");
        let (_, _, steam) = read_repair(&fixtures.join("steam.json")).unwrap();
        let (_, _, epic) = read_repair(&fixtures.join("epic.json")).unwrap();
        let (_, _, named) = read_repair(&fixtures.join("named.json")).unwrap();
        let (_, _, service) = read_repair(&fixtures.join("service.json")).unwrap();

        assert!(matches!(steam, TargetSelector::Steam { .. }));
        assert!(matches!(epic, TargetSelector::Epic { .. }));
        assert!(matches!(named, TargetSelector::Named { .. }));
        assert!(matches!(service, TargetSelector::Service { .. }));
    }

    #[test]
    fn epic_target_uses_its_app_id_on_epic_rows() {
        let target = TargetSelector::Epic {
            app_id: "catalog-id".to_string(),
        };

        assert!(target.matches(None, None, Some("catalog-id"), None, Some("epicgames")));
        assert!(!target.matches(None, None, Some("other-id"), None, Some("epicgames")));
        assert!(!target.matches(None, None, None, None, Some("epicgames")));
        assert!(!target.matches(None, None, Some("catalog-id"), None, Some("steam")));
    }

    #[test]
    fn named_target_uses_its_key_and_service() {
        let target = TargetSelector::Named {
            key: "9N1".to_string(),
            service: "xbox".to_string(),
        };

        assert!(target.matches(None, None, None, Some("9N1"), Some("Xbox")));
        assert!(!target.matches(None, None, None, Some("9N2"), Some("xbox")));
        assert!(!target.matches(None, None, None, Some("9N1"), Some("blizzard")));
        assert!(!target.matches(Some(1), None, None, Some("9N1"), Some("xbox")));
    }

    #[test]
    fn steam_target_uses_checked_app_or_captured_depot_identity() {
        let target = TargetSelector::Steam {
            app_id: u32::MAX,
            depot_ids: vec![42],
        };

        assert!(target.matches(Some(i64::from(u32::MAX)), None, None, None, Some("steam")));
        assert!(target.matches(None, Some(42), None, None, Some("steam")));
        assert!(!target.matches(
            Some(i64::from(u32::MAX) + 1),
            Some(-1),
            None,
            None,
            Some("steam")
        ));
    }

    #[test]
    fn operation_id_only_is_valid_and_repair_requires_it() {
        let operation_id = Uuid::new_v4().to_string();
        assert!(Args::try_parse_from([
            "cache_eviction_scan",
            "datasources.json",
            "none",
            "--operation-id",
            operation_id.as_str(),
        ])
        .is_ok());
        assert!(Args::try_parse_from([
            "cache_eviction_scan",
            "datasources.json",
            "none",
            "--repair",
            "repair.json",
        ])
        .is_err());
        assert!(Args::try_parse_from([
            "cache_eviction_scan",
            "datasources.json",
            "none",
            "--operation-id",
            operation_id.as_str(),
            "--repair",
            "repair.json",
        ])
        .is_ok());
    }

    #[tokio::test]
    async fn conditional_eviction_marks_only_unchanged_inactive_rows() {
        const TEST_NAME: &str = "conditional_eviction_marks_only_unchanged_inactive_rows";
        let Some((pool, schema)) = isolated_pool(TEST_NAME).await else {
            return;
        };
        sqlx::query(&format!(
            r#"
            CREATE TABLE "{schema}"."Downloads" (
                "Id" bigint PRIMARY KEY,
                "CacheHitBytes" bigint NOT NULL,
                "CacheMissBytes" bigint NOT NULL,
                "IsActive" boolean NOT NULL,
                "IsEvicted" boolean NOT NULL,
                "EvictedAtUtc" timestamptz NULL
            )
            "#
        ))
        .execute(&pool)
        .await
        .expect("create Downloads fixture");
        sqlx::query(&format!(
            r#"
            INSERT INTO "{schema}"."Downloads"
                ("Id", "CacheHitBytes", "CacheMissBytes", "IsActive", "IsEvicted")
            VALUES
                (1, 10, 20, false, false),
                (2, 30, 40, false, false),
                (3, 50, 60, false, false)
            "#
        ))
        .execute(&pool)
        .await
        .expect("insert Downloads fixture");

        let judged = vec![(1, 10, 20), (2, 30, 40), (3, 50, 60)];
        sqlx::query(&format!(
            r#"UPDATE "{schema}"."Downloads" SET "CacheHitBytes" = 31 WHERE "Id" = 2"#
        ))
        .execute(&pool)
        .await
        .expect("continue one download");
        sqlx::query(&format!(
            r#"UPDATE "{schema}"."Downloads" SET "IsActive" = true WHERE "Id" = 3"#
        ))
        .execute(&pool)
        .await
        .expect("activate one download");

        let mut control = pool.begin().await.expect("begin control transaction");
        sqlx::query(&format!(r#"SET LOCAL search_path TO "{schema}""#))
            .execute(&mut *control)
            .await
            .expect("select isolated control schema");
        let control_changed =
            sqlx::query(r#"UPDATE "Downloads" SET "IsEvicted" = true WHERE "Id" = ANY($1)"#)
                .bind(vec![1_i64, 2, 3])
                .execute(&mut *control)
                .await
                .expect("run unconditional control update")
                .rows_affected();
        control.rollback().await.expect("roll back control update");
        assert_eq!(control_changed, 3);

        let mut tx = pool
            .begin()
            .await
            .expect("begin eviction fixture transaction");
        sqlx::query(&format!(r#"SET LOCAL search_path TO "{schema}""#))
            .execute(&mut *tx)
            .await
            .expect("select isolated test schema");
        let changed = evict_unchanged_downloads_tx(&mut tx, &judged, eviction_time())
            .await
            .expect("mark unchanged downloads");
        tx.commit()
            .await
            .expect("commit eviction fixture transaction");

        let rows = sqlx::query(&format!(
            r#"SELECT "Id", "IsEvicted" FROM "{schema}"."Downloads" ORDER BY "Id""#
        ))
        .fetch_all(&pool)
        .await
        .expect("read eviction results")
        .into_iter()
        .map(|row| (row.get::<i64, _>("Id"), row.get::<bool, _>("IsEvicted")))
        .collect::<Vec<_>>();
        sqlx::query(&format!(r#"DROP SCHEMA "{schema}" CASCADE"#))
            .execute(&pool)
            .await
            .expect("drop isolated test schema");

        assert_eq!(changed, 1);
        assert_eq!(rows, vec![(1, true), (2, false), (3, false)]);
    }

    /// Fixed eviction time the transaction-level tests pass in.
    fn eviction_time() -> chrono::DateTime<chrono::Utc> {
        chrono::Utc.with_ymd_and_hms(2026, 1, 1, 0, 0, 0).unwrap()
    }

    async fn create_eviction_time_fixture(pool: &PgPool, schema: &str) {
        sqlx::query(&format!(
            r#"
            CREATE TABLE "{schema}"."Downloads" (
                "Id" bigint PRIMARY KEY,
                "CacheHitBytes" bigint NOT NULL,
                "CacheMissBytes" bigint NOT NULL,
                "IsActive" boolean NOT NULL,
                "IsEvicted" boolean NOT NULL,
                "EvictedAtUtc" timestamptz NULL
            )
            "#
        ))
        .execute(pool)
        .await
        .expect("create Downloads fixture");
    }

    async fn read_eviction_times(
        pool: &PgPool,
        schema: &str,
    ) -> Vec<(i64, bool, Option<chrono::DateTime<chrono::Utc>>)> {
        sqlx::query(&format!(
            r#"SELECT "Id", "IsEvicted", "EvictedAtUtc" FROM "{schema}"."Downloads" ORDER BY "Id""#
        ))
        .fetch_all(pool)
        .await
        .expect("read eviction times")
        .into_iter()
        .map(|row| (row.get("Id"), row.get("IsEvicted"), row.get("EvictedAtUtc")))
        .collect()
    }

    #[tokio::test]
    async fn an_evicted_row_is_dated_with_the_time_passed_in() {
        const TEST_NAME: &str = "an_evicted_row_is_dated_with_the_time_passed_in";
        let Some((pool, schema)) = isolated_pool(TEST_NAME).await else {
            return;
        };
        create_eviction_time_fixture(&pool, &schema).await;
        sqlx::query(&format!(
            r#"
            INSERT INTO "{schema}"."Downloads"
                ("Id", "CacheHitBytes", "CacheMissBytes", "IsActive", "IsEvicted")
            VALUES (1, 10, 20, false, false), (2, 30, 40, false, false)
            "#
        ))
        .execute(&pool)
        .await
        .expect("insert Downloads fixture");

        let mut tx = pool.begin().await.expect("begin eviction transaction");
        sqlx::query(&format!(r#"SET LOCAL search_path TO "{schema}""#))
            .execute(&mut *tx)
            .await
            .expect("select isolated test schema");
        let changed = evict_unchanged_downloads_tx(&mut tx, &[(1, 10, 20)], eviction_time())
            .await
            .expect("mark download evicted");
        tx.commit().await.expect("commit eviction transaction");
        let rows = read_eviction_times(&pool, &schema).await;
        sqlx::query(&format!(r#"DROP SCHEMA "{schema}" CASCADE"#))
            .execute(&pool)
            .await
            .expect("drop isolated test schema");

        assert_eq!(changed, 1);
        assert_eq!(
            rows,
            vec![(1, true, Some(eviction_time())), (2, false, None)]
        );
    }

    #[tokio::test]
    async fn an_un_evicted_row_keeps_its_eviction_time() {
        const TEST_NAME: &str = "an_un_evicted_row_keeps_its_eviction_time";
        let Some((pool, schema)) = isolated_pool(TEST_NAME).await else {
            return;
        };
        create_eviction_time_fixture(&pool, &schema).await;
        sqlx::query(&format!(
            r#"
            INSERT INTO "{schema}"."Downloads"
                ("Id", "CacheHitBytes", "CacheMissBytes", "IsActive", "IsEvicted", "EvictedAtUtc")
            VALUES (1, 10, 20, false, true, $1)
            "#
        ))
        .bind(eviction_time())
        .execute(&pool)
        .await
        .expect("insert Downloads fixture");

        let mut tx = pool.begin().await.expect("begin un-evict transaction");
        sqlx::query(&format!(r#"SET LOCAL search_path TO "{schema}""#))
            .execute(&mut *tx)
            .await
            .expect("select isolated test schema");
        let changed = update_download_eviction_state_tx(&mut tx, &[(1, 10, 20)], false)
            .await
            .expect("un-evict download");
        tx.commit().await.expect("commit un-evict transaction");
        let rows = read_eviction_times(&pool, &schema).await;
        sqlx::query(&format!(r#"DROP SCHEMA "{schema}" CASCADE"#))
            .execute(&pool)
            .await
            .expect("drop isolated test schema");

        assert_eq!(changed, 1);
        assert_eq!(rows, vec![(1, false, Some(eviction_time()))]);
    }

    #[tokio::test]
    async fn a_download_written_after_the_file_list_waits_for_the_next_scan() {
        const TEST_NAME: &str = "a_download_written_after_the_file_list_waits_for_the_next_scan";
        let Some((pool, schema)) = isolated_pool(TEST_NAME).await else {
            return;
        };
        sqlx::raw_sql(&format!(
            r#"
            CREATE TABLE "{schema}"."Downloads" (
                "Id" bigint PRIMARY KEY,
                "IsEvicted" boolean NOT NULL,
                "CacheHitBytes" bigint NOT NULL,
                "CacheMissBytes" bigint NOT NULL,
                "Datasource" text,
                "Service" text,
                "GameName" text,
                "SteamAppId" bigint,
                "DepotId" bigint,
                "EpicAppId" text,
                "BattleNetAppId" text,
                "RiotAppId" text,
                "XboxAppId" text,
                "IsActive" boolean NOT NULL,
                "EvictedAtUtc" timestamptz NULL
            );
            CREATE TABLE "{schema}"."LogEntries" (
                "DownloadId" bigint NOT NULL,
                "Service" text,
                "Url" text,
                "Datasource" text,
                "BytesServed" bigint,
                "HttpRange" text
            );
            CREATE TABLE "{schema}"."CheckpointRows" (
                "OperationId" uuid PRIMARY KEY,
                "Processed" integer NOT NULL,
                "Evicted" integer NOT NULL,
                "UnEvicted" integer NOT NULL,
                "StartedAtUtc" timestamptz NOT NULL,
                "FinalizedAtUtc" timestamptz NULL
            );
            "#
        ))
        .execute(&pool)
        .await
        .expect("create scan fixture tables");
        // The scan reads its checkpoint after it has taken the file list and its id bound, and
        // before it reads its first page. Reading the checkpoint through this view writes a new
        // download, the way an ingest pass running beside the scan would.
        sqlx::query(&format!(
            r#"
            CREATE FUNCTION "{schema}".write_concurrent_download() RETURNS boolean
            LANGUAGE sql VOLATILE AS $$
                INSERT INTO "{schema}"."Downloads"
                    ("Id", "IsEvicted", "CacheHitBytes", "CacheMissBytes", "Datasource", "Service", "IsActive")
                VALUES (2, false, 100, 0, 'default', 'steam', false)
                ON CONFLICT ("Id") DO NOTHING;
                SELECT true;
            $$
            "#
        ))
        .execute(&pool)
        .await
        .expect("create concurrent writer");
        sqlx::query(&format!(
            r#"CREATE VIEW "{schema}"."EvictionScanCheckpoints" AS
               SELECT * FROM "{schema}"."CheckpointRows" WHERE "{schema}".write_concurrent_download()"#
        ))
        .execute(&pool)
        .await
        .expect("create checkpoint view");
        sqlx::raw_sql(&format!(
            r#"
            INSERT INTO "{schema}"."Downloads"
                ("Id", "IsEvicted", "CacheHitBytes", "CacheMissBytes", "Datasource", "Service", "IsActive")
            VALUES (1, false, 100, 0, 'default', 'steam', false);
            INSERT INTO "{schema}"."LogEntries" ("DownloadId", "Service", "Url", "Datasource", "BytesServed")
            VALUES (1, 'steam', '/chunk/one', 'default', 10), (2, 'steam', '/chunk/two', 'default', 10);
            "#
        ))
        .execute(&pool)
        .await
        .expect("seed scan fixture");
        let operation_id = Uuid::new_v4();
        sqlx::query(&format!(
            r#"
            INSERT INTO "{schema}"."CheckpointRows"
                ("OperationId", "Processed", "Evicted", "UnEvicted", "StartedAtUtc")
            VALUES ($1::uuid, 0, 0, 0, NOW())
            "#
        ))
        .bind(operation_id.hyphenated().to_string())
        .execute(&pool)
        .await
        .expect("seed checkpoint fixture");

        let fixture = tempfile::tempdir().expect("create cache fixture");
        let cache_root = fixture.path().join("cache");
        cache_eviction_paths::create_cache_file(&cache_root);
        let datasource_path = write_datasource_config(fixture.path(), &cache_root, "monolithic");
        let operation_text = operation_id.to_string();
        let result = run_scan_in_schema(&schema, &datasource_path, Some(&operation_text), None)
            .await
            .expect("run eviction scan beside a concurrent writer");
        let rows: Vec<(i64, bool)> = sqlx::query(&format!(
            r#"SELECT "Id", "IsEvicted" FROM "{schema}"."Downloads" ORDER BY "Id""#
        ))
        .fetch_all(&pool)
        .await
        .expect("read eviction results")
        .into_iter()
        .map(|row| (row.get("Id"), row.get("IsEvicted")))
        .collect();
        sqlx::query(&format!(r#"DROP SCHEMA "{schema}" CASCADE"#))
            .execute(&pool)
            .await
            .expect("drop isolated test schema");

        assert_eq!(result.processed, 1);
        assert_eq!(rows, vec![(1, true), (2, false)]);
    }

    #[tokio::test]
    async fn one_download_with_many_tuples_is_split_by_the_flush_cap() {
        const TEST_NAME: &str = "one_download_with_many_tuples_is_split_by_the_flush_cap";
        let Some((pool, schema)) = isolated_pool(TEST_NAME).await else {
            return;
        };
        let peak_kib = || -> Option<u64> {
            let status = std::fs::read_to_string("/proc/self/status").ok()?;
            status.lines().find_map(|line| {
                line.strip_prefix("VmHWM:")?
                    .trim()
                    .trim_end_matches(" kB")
                    .parse()
                    .ok()
            })
        };
        let peak_before = peak_kib();
        sqlx::query(&format!(
            r#"
            CREATE TABLE "{schema}"."Downloads" (
                "Id" bigint PRIMARY KEY,
                "IsEvicted" boolean NOT NULL,
                "CacheHitBytes" bigint NOT NULL,
                "CacheMissBytes" bigint NOT NULL,
                "Datasource" text,
                "Service" text,
                "GameName" text,
                "SteamAppId" bigint,
                "DepotId" bigint,
                "EpicAppId" text,
                "BattleNetAppId" text,
                "RiotAppId" text,
                "XboxAppId" text,
                "IsActive" boolean NOT NULL,
                "EvictedAtUtc" timestamptz NULL
            )
            "#
        ))
        .execute(&pool)
        .await
        .expect("create Downloads fixture");
        sqlx::query(&format!(
            r#"
            CREATE TABLE "{schema}"."LogEntries" (
                "DownloadId" bigint NOT NULL,
                "Service" text,
                "Url" text,
                "Datasource" text,
                "BytesServed" bigint,
                "HttpRange" text
            )
            "#
        ))
        .execute(&pool)
        .await
        .expect("create LogEntries fixture");
        sqlx::query(&format!(
            r#"
            INSERT INTO "{schema}"."Downloads"
                ("Id", "IsEvicted", "CacheHitBytes", "CacheMissBytes", "Datasource", "Service", "IsActive")
            VALUES (1, false, 100, 0, 'default', 'steam', false)
            "#
        ))
        .execute(&pool)
        .await
        .expect("seed download fixture");
        sqlx::query(&format!(
            r#"
            INSERT INTO "{schema}"."LogEntries"
                ("DownloadId", "Service", "Url", "Datasource", "BytesServed")
            SELECT 1, 'steam', '/chunk/' || g, 'default', 10
            FROM generate_series(1, 200000) AS g
            "#
        ))
        .execute(&pool)
        .await
        .expect("seed log entry fixtures");

        let fixture = tempfile::tempdir().expect("create cache fixture");
        let cache_root = fixture.path().join("cache");
        cache_eviction_paths::create_cache_file(&cache_root);
        let datasource_path = write_datasource_config(fixture.path(), &cache_root, "monolithic");

        let result = run_scan_in_schema(&schema, &datasource_path, None, None).await;
        let result = result.expect("run eviction scan over the seeded download");
        let peak_after = peak_kib();
        let evicted: bool = sqlx::query_scalar(&format!(
            r#"SELECT "IsEvicted" FROM "{schema}"."Downloads" WHERE "Id" = 1"#
        ))
        .fetch_one(&pool)
        .await
        .expect("read eviction result");
        sqlx::query(&format!(r#"DROP SCHEMA "{schema}" CASCADE"#))
            .execute(&pool)
            .await
            .expect("drop isolated test schema");

        assert_eq!(result.processed, 1);
        assert!(evicted);
        if let (Some(before), Some(after)) = (peak_before, peak_after) {
            assert!(
                after.saturating_sub(before) < 48 * 1024,
                "peak growth {} kB",
                after.saturating_sub(before)
            );
        }
    }

    #[tokio::test]
    async fn keyless_repair_download_uses_origin_scheme_for_cached_evidence() {
        const TEST_NAME: &str = "keyless_repair_download_uses_origin_scheme_for_cached_evidence";
        let Some((pool, schema)) = isolated_pool(TEST_NAME).await else {
            return;
        };
        sqlx::query(&format!(
            r#"
            CREATE TABLE "{schema}"."Downloads" (
                "Id" bigint PRIMARY KEY,
                "IsEvicted" boolean NOT NULL,
                "CacheHitBytes" bigint NOT NULL,
                "CacheMissBytes" bigint NOT NULL,
                "Datasource" text,
                "Service" text,
                "GameName" text,
                "SteamAppId" bigint,
                "DepotId" bigint,
                "EpicAppId" text,
                "BattleNetAppId" text,
                "RiotAppId" text,
                "XboxAppId" text,
                "IsActive" boolean NOT NULL,
                "EvictedAtUtc" timestamptz NULL
            )
            "#
        ))
        .execute(&pool)
        .await
        .expect("create Downloads fixture");
        sqlx::query(&format!(
            r#"
            CREATE TABLE "{schema}"."LogEntries" (
                "DownloadId" bigint NOT NULL,
                "Service" text,
                "Url" text,
                "Datasource" text,
                "BytesServed" bigint,
                "HttpRange" text
            )
            "#
        ))
        .execute(&pool)
        .await
        .expect("create LogEntries fixture");
        sqlx::query(&format!(
            r#"
            CREATE TABLE "{schema}"."EvictionScanCheckpoints" (
                "OperationId" uuid PRIMARY KEY,
                "Processed" integer NOT NULL,
                "Evicted" integer NOT NULL,
                "UnEvicted" integer NOT NULL,
                "StartedAtUtc" timestamptz NOT NULL,
                "FinalizedAtUtc" timestamptz NULL
            )
            "#
        ))
        .execute(&pool)
        .await
        .expect("create checkpoint fixture");
        sqlx::query(&format!(
            r#"
            INSERT INTO "{schema}"."Downloads"
                ("Id", "IsEvicted", "CacheHitBytes", "CacheMissBytes", "Datasource", "Service", "IsActive")
            VALUES (1, false, 0, 500, 'default', 'steam', false)
            "#
        ))
        .execute(&pool)
        .await
        .expect("seed download fixture");

        for (scheme, expected_evicted) in [("bare_metal", false), ("monolithic", true)] {
            sqlx::query(&format!(
                r#"UPDATE "{schema}"."Downloads" SET "IsEvicted" = false WHERE "Id" = 1"#
            ))
            .execute(&pool)
            .await
            .expect("reset download fixture");
            let fixture = tempfile::tempdir().expect("create cache fixture");
            let cache_root = fixture.path().join("cache");
            let cache_file = cache_eviction_paths::create_cache_file(&cache_root);
            let original_id = Uuid::new_v4();
            let original_text = original_id.to_string();
            cache_repair::prepare_receipt(&cache_root, Some(&original_text))
                .expect("prepare empty-root receipt")
                .expect("receipt for a formerly populated root");
            std::fs::remove_file(&cache_file).expect("empty the cache root");
            let repair_path = write_repair(fixture.path(), original_id, &cache_root, scheme);
            let datasource_path = write_datasource_config(fixture.path(), &cache_root, scheme);
            let attempt_id = Uuid::new_v4();
            sqlx::query(&format!(
                r#"
                INSERT INTO "{schema}"."EvictionScanCheckpoints"
                    ("OperationId", "Processed", "Evicted", "UnEvicted", "StartedAtUtc")
                VALUES ($1::uuid, 0, 0, 0, NOW())
                "#
            ))
            .bind(attempt_id.hyphenated().to_string())
            .execute(&pool)
            .await
            .expect("seed checkpoint fixture");

            let attempt_text = attempt_id.to_string();
            let result = run_scan_in_schema(
                &schema,
                &datasource_path,
                Some(&attempt_text),
                Some(&repair_path),
            )
            .await;
            result.expect("run repair scan over the keyless download");
            let evicted: bool = sqlx::query_scalar(&format!(
                r#"SELECT "IsEvicted" FROM "{schema}"."Downloads" WHERE "Id" = 1"#
            ))
            .fetch_one(&pool)
            .await
            .expect("read eviction result");
            assert_eq!(evicted, expected_evicted, "scheme {scheme}");
        }
        sqlx::query(&format!(r#"DROP SCHEMA "{schema}" CASCADE"#))
            .execute(&pool)
            .await
            .expect("drop isolated test schema");
    }

    #[tokio::test]
    async fn a_missing_log_entries_table_reports_the_fetch_context() {
        const TEST_NAME: &str = "a_missing_log_entries_table_reports_the_fetch_context";
        let Some((pool, schema)) = isolated_pool(TEST_NAME).await else {
            return;
        };
        sqlx::query(&format!(
            r#"
            CREATE TABLE "{schema}"."Downloads" (
                "Id" bigint PRIMARY KEY,
                "IsEvicted" boolean NOT NULL,
                "CacheHitBytes" bigint NOT NULL,
                "CacheMissBytes" bigint NOT NULL,
                "Datasource" text,
                "Service" text,
                "GameName" text,
                "SteamAppId" bigint,
                "DepotId" bigint,
                "EpicAppId" text,
                "BattleNetAppId" text,
                "RiotAppId" text,
                "XboxAppId" text,
                "IsActive" boolean NOT NULL,
                "EvictedAtUtc" timestamptz NULL
            )
            "#
        ))
        .execute(&pool)
        .await
        .expect("create Downloads fixture");
        sqlx::query(&format!(
            r#"
            INSERT INTO "{schema}"."Downloads"
                ("Id", "IsEvicted", "CacheHitBytes", "CacheMissBytes", "Datasource", "Service", "IsActive")
            VALUES (1, false, 100, 0, 'default', 'steam', false)
            "#
        ))
        .execute(&pool)
        .await
        .expect("seed download fixture");

        let fixture = tempfile::tempdir().expect("create cache fixture");
        let cache_root = fixture.path().join("cache");
        cache_eviction_paths::create_cache_file(&cache_root);
        let datasource_path = write_datasource_config(fixture.path(), &cache_root, "monolithic");

        let result = run_scan_in_schema(&schema, &datasource_path, None, None).await;
        sqlx::query(&format!(r#"DROP SCHEMA "{schema}" CASCADE"#))
            .execute(&pool)
            .await
            .expect("drop isolated test schema");

        let error = match result {
            Ok(_) => panic!("a missing LogEntries table must fail the scan"),
            Err(error) => error,
        };
        assert!(
            format!("{error:#}").contains("Failed to fetch log entries"),
            "{error:#}"
        );
    }

    #[tokio::test]
    async fn download_transition_and_checkpoint_commit_or_roll_back_together() {
        const TEST_NAME: &str = "download_transition_and_checkpoint_commit_or_roll_back_together";
        let Some((pool, schema)) = isolated_pool(TEST_NAME).await else {
            return;
        };
        let operation_id = Uuid::new_v4();
        sqlx::query(&format!(
            r#"
            CREATE TABLE "{schema}"."Downloads" (
                "Id" bigint PRIMARY KEY,
                "CacheHitBytes" bigint NOT NULL,
                "CacheMissBytes" bigint NOT NULL,
                "IsActive" boolean NOT NULL,
                "IsEvicted" boolean NOT NULL,
                "EvictedAtUtc" timestamptz NULL
            )
            "#
        ))
        .execute(&pool)
        .await
        .expect("create atomic download fixture");
        sqlx::query(&format!(
            r#"
            CREATE TABLE "{schema}"."EvictionScanCheckpoints" (
                "OperationId" uuid PRIMARY KEY,
                "Processed" integer NOT NULL,
                "Evicted" integer NOT NULL,
                "UnEvicted" integer NOT NULL,
                "StartedAtUtc" timestamptz NOT NULL,
                "FinalizedAtUtc" timestamptz NULL
            )
            "#
        ))
        .execute(&pool)
        .await
        .expect("create atomic checkpoint fixture");
        sqlx::query(&format!(
            r#"
            INSERT INTO "{schema}"."Downloads"
                ("Id", "CacheHitBytes", "CacheMissBytes", "IsActive", "IsEvicted")
            VALUES (1, 10, 20, false, false)
            "#
        ))
        .execute(&pool)
        .await
        .expect("seed atomic download fixture");
        sqlx::query(&format!(
            r#"
            INSERT INTO "{schema}"."EvictionScanCheckpoints"
                ("OperationId", "Processed", "Evicted", "UnEvicted", "StartedAtUtc")
            VALUES ($1::uuid, 0, 0, 0, NOW())
            "#
        ))
        .bind(operation_id.hyphenated().to_string())
        .execute(&pool)
        .await
        .expect("seed atomic checkpoint fixture");

        let judged = [(1_i64, 10_i64, 20_i64)];
        let mut rollback = pool.begin().await.expect("begin rollback transaction");
        sqlx::query(&format!(r#"SET LOCAL search_path TO "{schema}""#))
            .execute(&mut *rollback)
            .await
            .expect("select rollback schema");
        assert_eq!(
            evict_unchanged_downloads_tx(&mut rollback, &judged, eviction_time())
                .await
                .unwrap(),
            1
        );
        update_checkpoint_tx(&mut rollback, operation_id, 1, 1, 0)
            .await
            .unwrap();
        rollback.rollback().await.unwrap();

        let rolled_back: (bool, i32, i32) = sqlx::query_as(&format!(
            r#"
            SELECT d."IsEvicted", c."Processed", c."Evicted"
            FROM "{schema}"."Downloads" d
            CROSS JOIN "{schema}"."EvictionScanCheckpoints" c
            WHERE d."Id" = 1
            "#
        ))
        .fetch_one(&pool)
        .await
        .unwrap();
        assert_eq!(rolled_back, (false, 0, 0));

        let mut committed = pool.begin().await.expect("begin commit transaction");
        sqlx::query(&format!(r#"SET LOCAL search_path TO "{schema}""#))
            .execute(&mut *committed)
            .await
            .expect("select commit schema");
        assert_eq!(
            evict_unchanged_downloads_tx(&mut committed, &judged, eviction_time())
                .await
                .unwrap(),
            1
        );
        update_checkpoint_tx(&mut committed, operation_id, 1, 1, 0)
            .await
            .unwrap();
        committed.commit().await.unwrap();

        let committed_row: (bool, i32, i32) = sqlx::query_as(&format!(
            r#"
            SELECT d."IsEvicted", c."Processed", c."Evicted"
            FROM "{schema}"."Downloads" d
            CROSS JOIN "{schema}"."EvictionScanCheckpoints" c
            WHERE d."Id" = 1
            "#
        ))
        .fetch_one(&pool)
        .await
        .unwrap();

        let retry_id = Uuid::new_v4();
        sqlx::query(&format!(
            r#"
            INSERT INTO "{schema}"."EvictionScanCheckpoints"
                ("OperationId", "Processed", "Evicted", "UnEvicted", "StartedAtUtc")
            VALUES ($1::uuid, 0, 0, 0, NOW())
            "#
        ))
        .bind(retry_id.hyphenated().to_string())
        .execute(&pool)
        .await
        .unwrap();
        let mut retry = pool.begin().await.unwrap();
        sqlx::query(&format!(r#"SET LOCAL search_path TO "{schema}""#))
            .execute(&mut *retry)
            .await
            .unwrap();
        let repeated_transition = evict_unchanged_downloads_tx(&mut retry, &judged, eviction_time())
            .await
            .unwrap();
        update_checkpoint_tx(&mut retry, retry_id, 1, repeated_transition as usize, 0)
            .await
            .unwrap();
        retry.commit().await.unwrap();
        let attempt_rows: Vec<(String, i32, i32)> = sqlx::query_as(&format!(
            r#"
            SELECT "OperationId"::text, "Processed", "Evicted"
            FROM "{schema}"."EvictionScanCheckpoints"
            ORDER BY "StartedAtUtc", "OperationId"
            "#
        ))
        .fetch_all(&pool)
        .await
        .unwrap();
        assert_eq!(repeated_transition, 0);
        assert!(attempt_rows.contains(&(operation_id.to_string(), 1, 1)));
        assert!(attempt_rows.contains(&(retry_id.to_string(), 1, 0)));

        sqlx::query(&format!(
            r#"UPDATE "{schema}"."Downloads" SET "IsEvicted" = false WHERE "Id" = 1"#
        ))
        .execute(&pool)
        .await
        .unwrap();
        let missing_id = Uuid::new_v4();
        let mut missing = pool.begin().await.unwrap();
        sqlx::query(&format!(r#"SET LOCAL search_path TO "{schema}""#))
            .execute(&mut *missing)
            .await
            .unwrap();
        assert_eq!(
            evict_unchanged_downloads_tx(&mut missing, &judged, eviction_time())
                .await
                .unwrap(),
            1
        );
        assert!(update_checkpoint_tx(&mut missing, missing_id, 1, 1, 0)
            .await
            .is_err());
        missing.rollback().await.unwrap();
        let after_missing: bool = sqlx::query_scalar(&format!(
            r#"SELECT "IsEvicted" FROM "{schema}"."Downloads" WHERE "Id" = 1"#
        ))
        .fetch_one(&pool)
        .await
        .unwrap();
        assert!(!after_missing);

        let finalized_id = Uuid::new_v4();
        sqlx::query(&format!(
            r#"
            INSERT INTO "{schema}"."EvictionScanCheckpoints"
                ("OperationId", "Processed", "Evicted", "UnEvicted", "StartedAtUtc", "FinalizedAtUtc")
            VALUES ($1::uuid, 0, 0, 0, NOW(), NOW())
            "#
        ))
        .bind(finalized_id.hyphenated().to_string())
        .execute(&pool)
        .await
        .unwrap();
        let mut finalized = pool.begin().await.unwrap();
        sqlx::query(&format!(r#"SET LOCAL search_path TO "{schema}""#))
            .execute(&mut *finalized)
            .await
            .unwrap();
        assert_eq!(
            evict_unchanged_downloads_tx(&mut finalized, &judged, eviction_time())
                .await
                .unwrap(),
            1
        );
        assert!(update_checkpoint_tx(&mut finalized, finalized_id, 1, 1, 0)
            .await
            .is_err());
        finalized.rollback().await.unwrap();
        let after_finalized: bool = sqlx::query_scalar(&format!(
            r#"SELECT "IsEvicted" FROM "{schema}"."Downloads" WHERE "Id" = 1"#
        ))
        .fetch_one(&pool)
        .await
        .unwrap();
        assert!(!after_finalized);

        sqlx::query(&format!(r#"DROP SCHEMA "{schema}" CASCADE"#))
            .execute(&pool)
            .await
            .unwrap();

        assert_eq!(committed_row, (true, 1, 1));
    }

    #[test]
    fn omitted_key_scheme_keeps_monolithic_default() {
        let config: DatasourceConfig =
            serde_json::from_str(r#"{"name":"default","cachePath":"cache","isDefault":true}"#)
                .unwrap();

        assert_eq!(
            cache_utils::CacheKeyScheme::from_config_str(&config.key_scheme),
            cache_utils::CacheKeyScheme::Monolithic
        );
    }

    #[test]
    fn orphaned_evicted_download_clears_stale_flag() {
        // Shape (a): no probe keys at all + currently evicted → self-heal by clearing.
        assert_eq!(
            classify_unverifiable(false, false, true),
            UnverifiableAction::ClearStaleFlag
        );
    }

    #[test]
    fn orphaned_not_evicted_download_abstains() {
        // No keys but not evicted: nothing to clear.
        assert_eq!(
            classify_unverifiable(false, false, false),
            UnverifiableAction::Abstain
        );
    }

    #[test]
    fn offline_mount_evicted_download_abstains() {
        // Shape (b): has probe keys but no indexed root this scan. A genuine eviction must
        // NOT be flapped off during a transient mount outage — abstain and let the
        // positive-evidence path resolve it when the root returns.
        assert_eq!(
            classify_unverifiable(true, false, true),
            UnverifiableAction::Abstain
        );
    }

    #[test]
    fn offline_mount_not_evicted_download_abstains() {
        assert_eq!(
            classify_unverifiable(true, false, false),
            UnverifiableAction::Abstain
        );
    }

    #[test]
    fn unsupported_bare_metal_recipe_clears_preexisting_evicted_flag() {
        assert_eq!(
            classify_unverifiable(true, true, true),
            UnverifiableAction::ClearStaleFlag
        );
        assert_eq!(
            classify_unverifiable(true, true, false),
            UnverifiableAction::Abstain
        );
    }

    #[test]
    fn positive_hit_overrides_strict_mixed_key_absence_policy() {
        // One key hit is conclusive presence even though another bare-metal key makes an
        // all-keys absence decision unverifiable.
        assert_eq!(
            classify_download(true, false, true, true, true, true),
            DownloadAction::Unevict
        );
        assert_eq!(
            classify_download(true, false, true, true, false, true),
            DownloadAction::NoOp
        );
    }

    // --- classify_verifiable: full truth table (has_cache_file × is_evicted × was_cached) ---

    #[test]
    fn absent_was_cached_not_evicted_evicts() {
        // Cached then gone → genuine nginx eviction.
        assert_eq!(
            classify_verifiable(false, false, true),
            VerifiableAction::Evict
        );
    }

    #[test]
    fn absent_was_cached_already_evicted_noops() {
        // Already flagged correctly; nothing to change.
        assert_eq!(
            classify_verifiable(false, true, true),
            VerifiableAction::NoOp
        );
    }

    #[test]
    fn absent_never_cached_evicted_heals() {
        // THE BUG FIX: absent + never cached (pure MISS) but flagged → heal the false positive.
        assert_eq!(
            classify_verifiable(false, true, false),
            VerifiableAction::Unevict
        );
    }

    #[test]
    fn absent_never_cached_not_evicted_noops() {
        // Never cached and not flagged → never stamp "Evicted" on never-cached content.
        assert_eq!(
            classify_verifiable(false, false, false),
            VerifiableAction::NoOp
        );
    }

    #[test]
    fn present_evicted_unevicts() {
        // Content back on disk (re-cached) → clear the stale flag. was_cached is irrelevant.
        assert_eq!(
            classify_verifiable(true, true, true),
            VerifiableAction::Unevict
        );
        assert_eq!(
            classify_verifiable(true, true, false),
            VerifiableAction::Unevict
        );
    }

    #[test]
    fn present_not_evicted_noops() {
        // Content present and not flagged → no change. was_cached is irrelevant.
        assert_eq!(
            classify_verifiable(true, false, true),
            VerifiableAction::NoOp
        );
        assert_eq!(
            classify_verifiable(true, false, false),
            VerifiableAction::NoOp
        );
    }

    // --- DownloadProbe::was_cached: per-scheme MISS-byte evidence ---

    #[test]
    fn bare_metal_miss_only_bytes_are_not_cached_evidence() {
        // Bare-metal nginx logs MISS for responses it never writes to cache, so miss-only
        // bytes must not make the download evictable.
        let keys = [scheme_key("bare_metal")];
        let datasources = [DatasourceConfig {
            name: "ds".to_string(),
            cache_path: "cache".to_string(),
            is_default: true,
            key_scheme: "monolithic".to_string(),
            slice_size: None,
            remove_mode: false,
            slice_sizes: Vec::new(),
        }];
        let files = cache_eviction_paths::collect_files_on_disk(&datasources, |_| {}).files;
        let was_cached = cache_eviction_paths::probe_for(&keys, &files).was_cached(0, 500);
        assert!(!was_cached);
        assert_eq!(
            classify_download(false, true, true, false, false, was_cached),
            DownloadAction::NoOp
        );
    }

    #[test]
    fn bare_metal_hit_bytes_keep_download_evictable() {
        // A HIT can only be served from a file that existed on disk, on every scheme.
        let keys = [scheme_key("bare_metal")];
        let datasources = [DatasourceConfig {
            name: "ds".to_string(),
            cache_path: "cache".to_string(),
            is_default: true,
            key_scheme: "monolithic".to_string(),
            slice_size: None,
            remove_mode: false,
            slice_sizes: Vec::new(),
        }];
        let files = cache_eviction_paths::collect_files_on_disk(&datasources, |_| {}).files;
        assert!(cache_eviction_paths::probe_for(&keys, &files).was_cached(1, 0));
        assert!(cache_eviction_paths::probe_for(&keys, &files).was_cached(1, 500));
        assert_eq!(
            classify_download(false, true, true, false, false, true),
            DownloadAction::Evict
        );
    }

    #[test]
    fn monolithic_miss_only_bytes_remain_cached_evidence() {
        // Monolithic lancache writes the content to cache on MISS, so pure-MISS downloads
        // (the common downloaded-exactly-once case) stay detectable as evicted.
        let keys = [scheme_key("monolithic")];
        let datasources = [DatasourceConfig {
            name: "ds".to_string(),
            cache_path: "cache".to_string(),
            is_default: true,
            key_scheme: "monolithic".to_string(),
            slice_size: None,
            remove_mode: false,
            slice_sizes: Vec::new(),
        }];
        let files = cache_eviction_paths::collect_files_on_disk(&datasources, |_| {}).files;
        let was_cached = cache_eviction_paths::probe_for(&keys, &files).was_cached(0, 500);
        assert!(was_cached);
        assert!(!cache_eviction_paths::probe_for(&keys, &files).was_cached(0, 0));
        assert_eq!(
            classify_download(false, true, true, false, false, was_cached),
            DownloadAction::Evict
        );
    }

    #[test]
    fn mixed_scheme_miss_only_bytes_are_not_cached_evidence() {
        // Any bare-metal key disqualifies MISS bytes for the whole download (fail-closed);
        // HIT bytes still count.
        let keys = [scheme_key("monolithic"), scheme_key("bare_metal")];
        let datasources = [DatasourceConfig {
            name: "ds".to_string(),
            cache_path: "cache".to_string(),
            is_default: true,
            key_scheme: "monolithic".to_string(),
            slice_size: None,
            remove_mode: false,
            slice_sizes: Vec::new(),
        }];
        let files = cache_eviction_paths::collect_files_on_disk(&datasources, |_| {}).files;
        assert!(!cache_eviction_paths::probe_for(&keys, &files).was_cached(0, 500));
        assert!(cache_eviction_paths::probe_for(&keys, &files).was_cached(3, 500));
    }

    fn auto_datasource(name: &str, cache_path: &std::path::Path) -> DatasourceConfig {
        DatasourceConfig {
            name: name.to_string(),
            cache_path: cache_path.to_string_lossy().into_owned(),
            is_default: name == "ten",
            key_scheme: "monolithic".to_string(),
            slice_size: None,
            remove_mode: false,
            slice_sizes: Vec::new(),
        }
    }

    fn write_keyed_file(path: &std::path::Path, key: Option<&str>) {
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        let header = match key {
            Some(key) => format!("\0\nKEY: {key}\n"),
            None => "\0\nno key line\n".to_string(),
        };
        std::fs::write(path, header).unwrap();
    }

    #[test]
    fn a_ten_mib_cache_is_sampled_and_its_downloads_read_as_cached() {
        let parent = tempfile::tempdir().unwrap();
        let ten_root = parent.path().join("ten");
        let one_root = parent.path().join("one");
        let url = "/depot/1/chunk/ten";
        let ten_mib = 10 * cache_utils::DEFAULT_SLICE_SIZE;
        let key = format!("steam{url}bytes=0-{}", ten_mib - 1);
        for root in [&ten_root, &one_root] {
            write_keyed_file(&cache_utils::calculate_cache_path(root, "steam", url, 0, ten_mib - 1), Some(&key));
        }
        let mut datasources = [auto_datasource("ten", &ten_root), auto_datasource("one", &one_root)];
        datasources[0].slice_sizes = datasource_slice_sizes(&datasources[0], true).unwrap();
        // The second datasource is given the standard list, as a cache whose sample found 1 MiB.
        datasources[1].slice_sizes = vec![cache_utils::DEFAULT_SLICE_SIZE];
        assert_eq!(datasources[0].slice_sizes, vec![ten_mib, cache_utils::DEFAULT_SLICE_SIZE]);

        let roots = cache_eviction_paths::DatasourceRoots::from_configs(&datasources);
        let files = cache_eviction_paths::collect_files_on_disk(&datasources, |_| {}).files;
        let probe = |datasource: &str| {
            cache_eviction_paths::ProbeKey::new(
                "steam",
                url.to_string(),
                Some(datasource),
                0,
                Vec::new(),
                &roots,
            )
            .has_cache_file(&files)
        };

        assert!(probe("ten"));
        assert!(!probe("one"));
    }

    #[test]
    fn a_manual_size_datasource_is_sampled_so_a_third_size_still_reads_as_cached() {
        let parent = tempfile::tempdir().unwrap();
        let root = parent.path().join("cache");
        let url = "/depot/1/chunk/eight";
        let eight_mib = 8 * cache_utils::DEFAULT_SLICE_SIZE;
        let ten_mib = 10 * cache_utils::DEFAULT_SLICE_SIZE;
        let key = format!("steam{url}bytes=0-{}", eight_mib - 1);
        write_keyed_file(&cache_utils::calculate_cache_path(&root, "steam", url, 0, eight_mib - 1), Some(&key));
        let mut source = auto_datasource("manual", &root);
        source.slice_size = Some(ten_mib);

        assert_eq!(
            datasource_slice_sizes(&source, true).unwrap(),
            vec![ten_mib, eight_mib, cache_utils::DEFAULT_SLICE_SIZE]
        );
    }

    #[test]
    fn a_sample_with_no_slice_range_refuses_remove_mode_and_warns_in_report_mode() {
        let parent = tempfile::tempdir().unwrap();
        let root = parent.path().join("cache");
        write_keyed_file(
            &cache_utils::calculate_cache_path(&root, "steam", "/depot/1/chunk/a", 0, 1_048_575),
            None,
        );
        let source = auto_datasource("ten", &root);

        let error = datasource_slice_sizes(&source, true).unwrap_err();
        assert!(error.to_string().contains("slice size is unknown"));
        assert_eq!(
            datasource_slice_sizes(&source, false).unwrap(),
            vec![cache_utils::DEFAULT_SLICE_SIZE]
        );
    }

    #[test]
    fn ranged_downloads_of_one_url_do_not_share_memo_in_one_batch_or_across_batches() {
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let slice_start = 500 * one_mib;
        let slice_end = slice_start + one_mib - 1;
        let slice_0_range = format!("bytes=0-{}", one_mib - 1);
        let slice_500_range = format!("bytes={slice_start}-{slice_end}");

        for (scheme, service, url, key_prefix) in [
            ("monolithic", "wsus", "/content/ranged.bin", "wsus"),
            (
                "bare_metal",
                "blizzard",
                "/tpr/wow/data/ab/cd/ranged.bin",
                "lancache-blizzard",
            ),
        ] {
            let parent = tempfile::tempdir().unwrap();
            let cache_root = parent.path().join("cache");
            let slice_500_key = format!("{key_prefix}{url}bytes={slice_start}-{slice_end}");
            let slice_500_digest = cache_utils::calculate_md5_digest(&slice_500_key);
            write_keyed_file(
                &cache_utils::cache_path_for_digest(&cache_root, slice_500_digest),
                Some(&slice_500_key),
            );

            let datasources = [DatasourceConfig {
                name: "default".to_string(),
                cache_path: cache_root.to_string_lossy().into_owned(),
                is_default: true,
                key_scheme: scheme.to_string(),
                slice_size: None,
                remove_mode: false,
                slice_sizes: vec![one_mib],
            }];
            let roots = cache_eviction_paths::DatasourceRoots::from_configs(&datasources);
            let collected =
                cache_eviction_paths::collect_files_on_disk(&datasources, |_| {});
            let files = collected.files;
            assert!(collected.unchecked_folders.is_empty(), "scheme {scheme}");

            // Same batch: download 1 (slice 0, evicted) and download 2 (slice 500, cached)
            // share one URL and must land in separate pending entries.
            let mut pending: HashMap<u128, PendingProbe> = HashMap::new();
            let mut probe_memo: HashMap<u128, bool> = HashMap::new();
            let mut summaries: HashMap<i64, cache_eviction_paths::DownloadProbe> = HashMap::new();
            let mut tuples_probed = 0usize;

            for (download_id, range) in [(1_i64, &slice_0_range), (2_i64, &slice_500_range)] {
                let key = cache_eviction_paths::ProbeKey::new(
                    service,
                    url.to_string(),
                    Some("default"),
                    one_mib as i64,
                    vec![range.clone()],
                    &roots,
                );
                summaries
                    .entry(download_id)
                    .or_default()
                    .note_key(&key, &files, None);
                if let Some(cached) = probe_memo.get(&key.memo_key) {
                    summaries.entry(download_id).or_default().note_hit(*cached);
                } else if let Some(entry) = pending.get_mut(&key.memo_key) {
                    entry.downloads.insert(download_id);
                } else {
                    pending.insert(
                        key.memo_key,
                        PendingProbe {
                            key,
                            downloads: HashSet::from([download_id]),
                        },
                    );
                }
            }
            flush_pending(
                &mut pending,
                &mut probe_memo,
                &mut summaries,
                &mut tuples_probed,
                &files,
            );

            assert_eq!(tuples_probed, 2, "scheme {scheme}");
            assert!(!summaries[&1].has_hit, "scheme {scheme}: slice 0 is evicted");
            assert!(summaries[&2].has_hit, "scheme {scheme}: slice 500 is cached");

            // Across batches: batch 1 flushes only download 1 (slice 0 -> false into probe_memo);
            // batch 2 looks up download 2 (slice 500) and must miss probe_memo, then probe true.
            let mut probe_memo: HashMap<u128, bool> = HashMap::new();
            let mut batch1_summaries: HashMap<i64, cache_eviction_paths::DownloadProbe> =
                HashMap::new();
            let key_batch1 = cache_eviction_paths::ProbeKey::new(
                service,
                url.to_string(),
                Some("default"),
                one_mib as i64,
                vec![slice_0_range.clone()],
                &roots,
            );
            batch1_summaries
                .entry(1)
                .or_default()
                .note_key(&key_batch1, &files, None);
            pending.insert(
                key_batch1.memo_key,
                PendingProbe {
                    key: key_batch1,
                    downloads: HashSet::from([1]),
                },
            );
            flush_pending(
                &mut pending,
                &mut probe_memo,
                &mut batch1_summaries,
                &mut tuples_probed,
                &files,
            );
            assert!(!batch1_summaries[&1].has_hit, "scheme {scheme}");

            let mut batch2_summaries: HashMap<i64, cache_eviction_paths::DownloadProbe> =
                HashMap::new();
            let key_batch2 = cache_eviction_paths::ProbeKey::new(
                service,
                url.to_string(),
                Some("default"),
                one_mib as i64,
                vec![slice_500_range.clone()],
                &roots,
            );
            assert!(
                !probe_memo.contains_key(&key_batch2.memo_key),
                "scheme {scheme}: batch 2 must not reuse batch 1's slice-0 memo entry"
            );
            batch2_summaries
                .entry(2)
                .or_default()
                .note_key(&key_batch2, &files, None);
            pending.insert(
                key_batch2.memo_key,
                PendingProbe {
                    key: key_batch2,
                    downloads: HashSet::from([2]),
                },
            );
            flush_pending(
                &mut pending,
                &mut probe_memo,
                &mut batch2_summaries,
                &mut tuples_probed,
                &files,
            );
            assert!(
                batch2_summaries[&2].has_hit,
                "scheme {scheme}: batch 2 slice 500 must be cached"
            );
        }
    }

    #[tokio::test]
    async fn eviction_scan_probes_logged_ranges_per_download_in_one_batch_and_across_batches() {
        const TEST_NAME: &str =
            "eviction_scan_probes_logged_ranges_per_download_in_one_batch_and_across_batches";
        let Some((pool, schema)) = isolated_pool(TEST_NAME).await else {
            return;
        };
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let slice_start = 500 * one_mib;
        let slice_end = slice_start + one_mib - 1;
        let slice_0_range = format!("bytes=0-{}", one_mib - 1);
        let slice_500_range = format!("bytes={slice_start}-{slice_end}");
        let same_batch_url = "/content/same-batch.bin";
        let across_batches_url = "/content/across-batches.bin";

        sqlx::raw_sql(&format!(
            r#"
            CREATE TABLE "{schema}"."Downloads" (
                "Id" bigint PRIMARY KEY,
                "IsEvicted" boolean NOT NULL,
                "CacheHitBytes" bigint NOT NULL,
                "CacheMissBytes" bigint NOT NULL,
                "Datasource" text,
                "Service" text,
                "GameName" text,
                "SteamAppId" bigint,
                "DepotId" bigint,
                "EpicAppId" text,
                "BattleNetAppId" text,
                "RiotAppId" text,
                "XboxAppId" text,
                "IsActive" boolean NOT NULL,
                "EvictedAtUtc" timestamptz NULL
            );
            CREATE TABLE "{schema}"."LogEntries" (
                "DownloadId" bigint NOT NULL,
                "Service" text,
                "Url" text,
                "Datasource" text,
                "BytesServed" bigint,
                "HttpRange" text
            );
            "#
        ))
        .execute(&pool)
        .await
        .expect("create ranged eviction scan fixture tables");

        for (scheme, service, key_prefix) in [
            ("monolithic", "wsus", "wsus"),
            ("bare_metal", "blizzard", "lancache-blizzard"),
        ] {
            sqlx::raw_sql(&format!(
                r#"
                TRUNCATE TABLE "{schema}"."LogEntries", "{schema}"."Downloads";
                INSERT INTO "{schema}"."Downloads"
                    ("Id", "IsEvicted", "CacheHitBytes", "CacheMissBytes", "Datasource", "Service", "IsActive")
                SELECT g, false, 1048576, 0, 'default', '{service}', false
                FROM generate_series(1, 2001) AS g;
                INSERT INTO "{schema}"."LogEntries"
                    ("DownloadId", "Service", "Url", "Datasource", "BytesServed", "HttpRange")
                VALUES
                    (1, '{service}', '{same_batch_url}', 'default', {one_mib}, '{slice_0_range}'),
                    (2, '{service}', '{same_batch_url}', 'default', {one_mib}, '{slice_500_range}'),
                    (3, '{service}', '{across_batches_url}', 'default', {one_mib}, '{slice_0_range}'),
                    (2001, '{service}', '{across_batches_url}', 'default', {one_mib}, '{slice_500_range}');
                "#
            ))
            .execute(&pool)
            .await
            .expect("seed ranged scan fixture rows");

            let fixture = tempfile::tempdir().expect("create cache fixture");
            let cache_root = fixture.path().join("cache");
            for url in [same_batch_url, across_batches_url] {
                let key = format!("{key_prefix}{url}bytes={slice_start}-{slice_end}");
                let digest = cache_utils::calculate_md5_digest(&key);
                write_keyed_file(
                    &cache_utils::cache_path_for_digest(&cache_root, digest),
                    Some(&key),
                );
            }
            let datasource_path = write_datasource_config(fixture.path(), &cache_root, scheme);

            run_scan_in_schema(&schema, &datasource_path, None, None)
                .await
                .expect("run eviction scan over ranged downloads");

            let rows: Vec<(i64, bool)> = sqlx::query(&format!(
                r#"SELECT "Id", "IsEvicted" FROM "{schema}"."Downloads" WHERE "Id" IN (1, 2, 3, 2001) ORDER BY "Id""#
            ))
            .fetch_all(&pool)
            .await
            .expect("read ranged eviction results")
            .into_iter()
            .map(|row| (row.get("Id"), row.get("IsEvicted")))
            .collect();

            assert_eq!(
                rows,
                vec![(1, true), (2, false), (3, true), (2001, false)],
                "scheme {scheme}"
            );
        }

        sqlx::query(&format!(r#"DROP SCHEMA "{schema}" CASCADE"#))
            .execute(&pool)
            .await
            .expect("drop isolated test schema");
    }
}
