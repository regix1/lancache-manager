// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! Shared cache-removal core for the per-service removal bins.
//!
//! All five removal bins (`cache_steam_remove`, `cache_epic_remove`,
//! `cache_blizzard_remove`, `cache_riot_remove`, `cache_xbox_remove`) share an
//! almost-identical TAIL: collect on-disk slices → parallel delete with progress →
//! clean up empty directories → permission-error gate → delete DB rows → write
//! report. Only the HEAD differs (how each service maps its identity to a
//! `HashMap<(service, url), bytes>`) plus one report wrinkle unique to Steam (its
//! access.log purge targets are depot-scoped, not url-only). This module owns the
//! shared tail; each bin owns its head and hands the tail a `RemovalPlan`. The bins
//! never rewrite access.log: the report names the purge targets and the host removes
//! those lines in its own locked step.
//!
//! Behavior is byte-identical to the pre-consolidation bins:
//!   * `remove_cache_files` walks every on-disk slice via the scheme-aware
//!     `cache_utils::existing_keyed_digests_for_url_with_scheme` dispatcher,
//!   * progress is emitted in the 10%-70% band using each service's own stage keys,
//!   * the `ProgressCadence` enum reproduces the two existing emit cadences verbatim
//!     (Steam = every integer-percent advance OR every 8th probe; Epic/named =
//!     every integer-percent advance only).

use anyhow::Result;
use futures_util::TryStreamExt;
use serde::Serialize;
use serde_json::json;
use sqlx::postgres::PgRow;
use sqlx::Row;
use std::collections::{HashMap, HashSet};
use std::fs;
use std::path::{Path, PathBuf};

use crate::cache_utils;
use crate::cancel;
use crate::models::{clamp_chars, LOG_ENTRY_DATASOURCE_MAX_CHARS};
use crate::progress_events::ProgressReporter;
use crate::progress_utils;

/// Progress JSON written to the progress file and tailed by the C# poller, and its
/// writer. Both live in `progress_utils` (the neutral home every removal, corruption
/// and log-purge binary already imports) so the 7-field camelCase wire contract
/// C#'s `RustProgressBase` parses exists once.
pub use progress_utils::{write_progress, ProgressData};

/// Per-service progress stage keys. These are a "LOCKED CONTRACT" with the frontend
/// i18n + SignalR layer, so the core never invents keys — each bin passes its own
/// (Steam = `signalr.gameRemove.*`, Epic = `signalr.epicRemove.*`, named services
/// reuse `signalr.gameRemove.*`). Only the keys the core itself emits live here; the
/// per-bin `main` keeps emitting the remaining lifecycle keys with the same strings.
pub struct RemovalStageKeys {
    /// Emitted from inside `remove_cache_files` on every progress tick.
    pub cache_file_progress: &'static str,
}

/// How often `remove_cache_files` emits a progress entry. Reproduces the two
/// distinct cadences that existed before consolidation so event volume is unchanged.
///
/// `#[allow(dead_code)]`: each variant / API item below is used by SOME removal bin
/// but not all, and every bin compiled `removal_core` independently before it moved
/// into the lib crate, so per-crate dead-code analysis flagged the items a given bin
/// does not touch (e.g. Epic/named never use the `OnPercentAdvanceOrEveryEighth`
/// cadence). This mirrors the per-bin `#[allow(dead_code)]` pattern already used in
/// `log_purge.rs`.
#[derive(Clone, Copy)]
#[allow(dead_code)]
pub enum ProgressCadence {
    /// Epic / named: write only when the integer percent advances.
    OnPercentAdvance,
    /// Steam: write on an integer-percent advance OR every 8th probed file, so small
    /// games still emit motion inside the brief poll window.
    OnPercentAdvanceOrEveryEighth,
}

/// nginx's `levels=2:2` layout has at most 256 top-level folders under a cache root. The KEY-header
/// sweep counts how many it has started reading; a cache that never filled every folder ends its count
/// below this total.
pub const TOP_LEVEL_CACHE_FOLDERS: usize = 256;

/// Progress snapshot reported by the KEY-header sweep: files visited so far (for the displayed
/// counter) and top-level cache folders started (for the folder-based percent bar).
#[derive(Clone, Copy, Debug)]
pub struct SweepProgress {
    pub files_checked: usize,
    pub folders_started: usize,
}

/// Minimum interval between file-count progress ticks within a single top-level folder.
/// Zero under `cfg!(test)` so unit tests observe every file without wall-clock waits.
const SWEEP_TICK: std::time::Duration = if cfg!(test) {
    std::time::Duration::ZERO
} else {
    std::time::Duration::from_millis(500)
};

const KEY_INDEX_VERSION: u32 = 1;
const KEY_INDEX_TTL_SECS: u64 = 3600;

/// How a cache removal finds slices sitting behind a partial-eviction hole.
#[derive(Debug, Clone, Copy, PartialEq, Eq, clap::ValueEnum)]
pub enum RemovalMode {
    /// Walk the cache root's KEY headers (or reuse a per-datasource key index) so
    /// every slice of every logged URL is found regardless of eviction holes or slice size.
    Thorough,
    /// Never walk the whole cache; probe direct slice keys using slice 0's `Content-Range` total
    /// or logged `HttpRange` values.
    Fast,
}

/// How [`collect_cache_digests`] reaches slices behind a partial-eviction hole.
///
/// Controlled by [`RemovalMode`] through [`slice_reach`]: Fast probes direct slice keys covered by
/// slice 0's `Content-Range` total or logged `HttpRange` values without walking the whole cache;
/// Thorough sweeps KEY headers across the cache root (or reads a valid per-datasource `key_index`)
/// so every slice of every logged URL is found.
#[derive(Clone, Copy)]
#[allow(dead_code)]
pub enum SliceReach<'a> {
    /// Fast mode: walk forward from slice 0, then probe direct slice keys covered by slice 0's
    /// `Content-Range` total or `logged_ranges`. Never runs a whole-cache KEY-header walk.
    ForwardWalkIsComplete {
        logged_ranges: &'a HashMap<String, Vec<String>>,
    },
    /// Thorough mode: sweep KEY headers for slices behind eviction holes (or read a valid
    /// `key_index`), reporting sweep progress under `stage_key`.
    SweepKeyHeaders {
        stage_key: &'static str,
        one_slice_size: bool,
        key_index: Option<(&'a Path, &'a str)>,
    },
}

/// Turn a CLI [`RemovalMode`] into the [`SliceReach`] passed to [`collect_cache_digests`],
/// [`count_cache_files`], and [`remove_cache_files`].
pub fn slice_reach<'a>(
    mode: RemovalMode,
    logged_ranges: &'a HashMap<String, Vec<String>>,
    stage_key: &'static str,
    one_slice_size: bool,
    key_index: Option<(&'a Path, &'a str)>,
) -> SliceReach<'a> {
    match mode {
        RemovalMode::Fast => SliceReach::ForwardWalkIsComplete { logged_ranges },
        RemovalMode::Thorough => SliceReach::SweepKeyHeaders {
            stage_key,
            one_slice_size,
            key_index,
        },
    }
}

/// Outcome of the cache-file deletion phase.
#[derive(Debug)]
pub struct CacheRemovalOutcome {
    pub deleted_files: usize,
    pub bytes_freed: u64,
    pub parent_dirs: HashSet<PathBuf>,
    pub permission_errors: usize,
    /// Bare-metal candidates whose embedded KEY header did not match (or could not be
    /// read): left untouched. Some bins consume this to stop before deleting provenance.
    #[allow(dead_code)]
    pub verification_skips: usize,
    /// Files that are still on disk because their delete failed for a reason other than permission
    /// (in use, an I/O error, a read-only mount) or their path was refused as unsafe.
    pub undeleted_files: usize,
    /// Unclaimed cache files whose embedded KEY header could not be read due to an open or read
    /// I/O error during the sweep; any of them may belong to this removal behind an eviction hole.
    pub unreadable_keys: usize,
}

/// Paths deleted between two reads of the late holders.
pub const LATE_HOLDER_BATCH_PATHS: usize = 1024;

/// What a game's own requests share with the downloads that stay.
#[derive(Default)]
pub struct SharedWithOthers {
    /// [`cache_utils::object_file_key`] of the cached objects both requested: their files stay.
    pub file_keys: HashSet<u128>,
    /// The URLs both requested, letter for letter: their access.log lines stay.
    pub urls: HashSet<String>,
}

impl SharedWithOthers {
    /// Whether another download uses the cache files of this request.
    pub fn holds(&self, service: &str, url: &str) -> bool {
        cache_utils::object_file_key(cache_utils::active_key_scheme(), service, url)
            .is_some_and(|key| self.file_keys.contains(&key))
    }
}

/// Compares the requests in `own_rows` ("Service", "Url") with those of every other download in the
/// swept `datasource`. `other_download` is the SQL condition for another download `d2` and its log row
/// `le2`; its $1 is the list of `service` alone, or of the services in `own_rows` when that is `None`,
/// and its $2 is `game`. A download without a game counts as another one, since it requested the file
/// too; a download of another datasource holds a file in that datasource's own cache root.
///
/// The cache key decides, not the SQL: two stored URLs can name one cached object. The other rows are
/// streamed, so memory grows with the game and not with the log table.
pub async fn shared_with_other_downloads(
    pool: &sqlx::PgPool,
    other_download: &str,
    service: Option<&str>,
    game: &str,
    datasource: &str,
    own_rows: &[PgRow],
) -> Result<SharedWithOthers> {
    let mut shared = SharedWithOthers::default();
    if own_rows.is_empty() {
        return Ok(shared);
    }

    let scheme = cache_utils::active_key_scheme();
    let mut own_services: HashSet<String> = HashSet::new();
    let mut own_urls: HashSet<&str> = HashSet::new();
    let mut own_keys: HashSet<u128> = HashSet::new();
    for row in own_rows {
        let (row_service, url): (&str, &str) = (row.get("Service"), row.get("Url"));
        own_services.insert(row_service.to_lowercase());
        own_urls.insert(url);
        own_keys.extend(cache_utils::object_file_key(scheme, row_service, url));
    }
    let services: Vec<String> = match service {
        Some(service) => vec![service.to_string()],
        None => own_services.into_iter().collect(),
    };

    let query = format!(
        "SELECT le2.\"Service\", le2.\"Url\"
         FROM \"LogEntries\" le2
         INNER JOIN \"Downloads\" d2 ON le2.\"DownloadId\" = d2.\"Id\"
         WHERE le2.\"Url\" IS NOT NULL
           AND LOWER(le2.\"Datasource\") = LOWER($3)
           AND {other_download}"
    );
    let mut rows = sqlx::query(&query)
        .bind(services)
        .bind(game)
        .bind(clamp_chars(datasource, LOG_ENTRY_DATASOURCE_MAX_CHARS))
        .fetch(pool);
    while let Some(row) = rows.try_next().await? {
        let (row_service, url): (&str, &str) = (row.get("Service"), row.get("Url"));
        if own_urls.contains(url) {
            shared.urls.insert(url.to_string());
        }
        shared.file_keys.extend(
            cache_utils::object_file_key(scheme, row_service, url)
                .filter(|key| own_keys.contains(key)),
        );
    }
    Ok(shared)
}

/// The distinct non-empty byte ranges logged for each URL.
pub type LoggedRanges = HashMap<String, Vec<String>>;

/// The requests of `rows` ("Service", "Url", "BytesServed", "HttpRange") whose files a removal takes: all but
/// those `shared` holds. Returns the most bytes served for each (lowercase service, URL), and the ranges.
pub fn requests_to_remove(
    rows: Vec<PgRow>,
    shared: &SharedWithOthers,
) -> (HashMap<(String, String), i64>, LoggedRanges) {
    let mut url_data: HashMap<(String, String), i64> = HashMap::new();
    let mut range_sets: HashMap<String, HashSet<String>> = HashMap::new();

    for row in rows {
        let row_service: String = row.get("Service");
        let url: String = row.get("Url");
        if shared.holds(&row_service, &url) {
            continue;
        }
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

        // Xbox content is cached as `wsus` and as `xboxlive`: one URL under both is two files.
        let entry = url_data.entry((service_lower, url)).or_insert(0);

        // Track max bytes for chunk calculation
        *entry = (*entry).max(bytes_served);
    }

    let logged_ranges: LoggedRanges = range_sets
        .into_iter()
        .map(|(url, ranges)| (url, ranges.into_iter().collect()))
        .collect();
    (url_data, logged_ranges)
}

/// The service and URL of each request a removal has to keep because it came after the keep set was read.
pub type LateRequests = HashSet<(String, String)>;

/// The service and URL of `datasource`'s log rows imported after `after_id` (any row with a URL,
/// whether or not linked to a download): each was requested after the remover read its keep set, so
/// its file must stay on disk. Reads only the rows past `after_id`, by the primary key.
pub async fn late_holder_urls(
    pool: &sqlx::PgPool,
    datasource: &str,
    after_id: i64,
) -> Result<LateRequests> {
    let requests: Vec<(String, String)> = sqlx::query_as(
        "SELECT DISTINCT \"Service\", \"Url\" FROM \"LogEntries\"
         WHERE \"Id\" > $1
           AND LOWER(\"Datasource\") = LOWER($2)
           AND \"Url\" IS NOT NULL",
    )
    .persistent(false)
    .bind(after_id)
    .bind(clamp_chars(datasource, LOG_ENTRY_DATASOURCE_MAX_CHARS))
    .fetch_all(pool)
    .await?;
    Ok(requests.into_iter().collect())
}

#[allow(clippy::too_many_arguments)]
fn saved_file_header_matches(
    kind: &str,
    path: &Path,
    version: u32,
    expected_version: u32,
    saved_datasource: &str,
    datasource: &str,
    saved_cache_dir: &str,
    cache_dir: &Path,
    saved_scheme: &str,
    scheme: cache_utils::CacheKeyScheme,
    saved_slice_sizes: &[u64],
    slice_sizes: &[u64],
) -> bool {
    if version != expected_version {
        eprintln!(
            "Ignoring {kind} {}: version {} does not match {}",
            path.display(),
            version,
            expected_version
        );
        return false;
    }
    if saved_datasource != datasource {
        eprintln!(
            "Ignoring {kind} {}: datasource '{}' does not match '{}'",
            path.display(),
            saved_datasource,
            datasource
        );
        return false;
    }
    let expected_cache_dir = cache_dir.to_string_lossy();
    if saved_cache_dir != expected_cache_dir.as_ref() {
        eprintln!(
            "Ignoring {kind} {}: cache_dir '{}' does not match '{}'",
            path.display(),
            saved_cache_dir,
            expected_cache_dir
        );
        return false;
    }
    let expected_scheme = scheme.as_str();
    if saved_scheme != expected_scheme {
        eprintln!(
            "Ignoring {kind} {}: key_scheme '{}' does not match '{}'",
            path.display(),
            saved_scheme,
            expected_scheme
        );
        return false;
    }
    if saved_slice_sizes != slice_sizes {
        eprintln!(
            "Ignoring {kind} {}: slice_sizes {:?} do not match {:?}",
            path.display(),
            saved_slice_sizes,
            slice_sizes
        );
        return false;
    }
    true
}

fn read_key_index(
    path: &Path,
    datasource: &str,
    cache_dir: &Path,
    scheme: cache_utils::CacheKeyScheme,
    slice_sizes: &[u64],
    bases: &HashSet<u128>,
    claimed: &HashSet<u128>,
) -> Option<(u64, Vec<u128>)> {
    use std::io::BufRead;

    let file = match fs::File::open(path) {
        Ok(file) => file,
        Err(error) => {
            if error.kind() != std::io::ErrorKind::NotFound {
                eprintln!("Ignoring key index {}: {}", path.display(), error);
            }
            return None;
        }
    };
    let mut lines = std::io::BufReader::new(file).lines();
    let version_line = match lines.next()? {
        Ok(line) => line,
        Err(error) => {
            eprintln!("Ignoring key index {}: {}", path.display(), error);
            return None;
        }
    };
    let version = match version_line.strip_prefix('v').and_then(|v| v.parse::<u32>().ok()) {
        Some(v) => v,
        None => {
            eprintln!(
                "Ignoring key index {}: invalid version line '{}'",
                path.display(),
                version_line
            );
            return None;
        }
    };

    let mut saved_datasource: Option<String> = None;
    let mut saved_cache_dir: Option<String> = None;
    let mut saved_scheme: Option<String> = None;
    let mut saved_slice_sizes: Option<Vec<u64>> = None;
    let mut sweep_started_secs: Option<u64> = None;
    let mut expires_at_secs: Option<u64> = None;

    for _ in 0..6 {
        let line = match lines.next() {
            Some(Ok(line)) => line,
            Some(Err(error)) => {
                eprintln!("Ignoring key index {}: {}", path.display(), error);
                return None;
            }
            None => {
                eprintln!("Ignoring key index {}: truncated header", path.display());
                return None;
            }
        };
        let Some((key, value)) = line.split_once('=') else {
            eprintln!(
                "Ignoring key index {}: malformed header line '{}'",
                path.display(),
                line
            );
            return None;
        };
        match key {
            "datasource" => saved_datasource = Some(value.to_string()),
            "cache_dir" => saved_cache_dir = Some(value.to_string()),
            "key_scheme" => saved_scheme = Some(value.to_string()),
            "slice_sizes" => {
                let parsed: Result<Vec<u64>, _> = if value.is_empty() {
                    Ok(Vec::new())
                } else {
                    value.split(',').map(|s| s.parse::<u64>()).collect()
                };
                match parsed {
                    Ok(sizes) => saved_slice_sizes = Some(sizes),
                    Err(_) => {
                        eprintln!(
                            "Ignoring key index {}: invalid slice_sizes '{}'",
                            path.display(),
                            value
                        );
                        return None;
                    }
                }
            }
            "sweep_started_secs" => match value.parse::<u64>() {
                Ok(secs) => sweep_started_secs = Some(secs),
                Err(_) => {
                    eprintln!(
                        "Ignoring key index {}: invalid sweep_started_secs '{}'",
                        path.display(),
                        value
                    );
                    return None;
                }
            },
            "expires_at_secs" => match value.parse::<u64>() {
                Ok(secs) => expires_at_secs = Some(secs),
                Err(_) => {
                    eprintln!(
                        "Ignoring key index {}: invalid expires_at_secs '{}'",
                        path.display(),
                        value
                    );
                    return None;
                }
            },
            _ => {
                eprintln!(
                    "Ignoring key index {}: unknown header field '{}'",
                    path.display(),
                    key
                );
                return None;
            }
        }
    }

    let (
        Some(saved_datasource),
        Some(saved_cache_dir),
        Some(saved_scheme),
        Some(saved_slice_sizes),
        Some(sweep_started_secs),
        Some(expires_at_secs),
    ) = (
        saved_datasource,
        saved_cache_dir,
        saved_scheme,
        saved_slice_sizes,
        sweep_started_secs,
        expires_at_secs,
    )
    else {
        eprintln!("Ignoring key index {}: missing header fields", path.display());
        return None;
    };

    if !saved_file_header_matches(
        "key index",
        path,
        version,
        KEY_INDEX_VERSION,
        &saved_datasource,
        datasource,
        &saved_cache_dir,
        cache_dir,
        &saved_scheme,
        scheme,
        &saved_slice_sizes,
        slice_sizes,
    ) {
        return None;
    }

    let now_secs = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs();
    if now_secs >= expires_at_secs {
        eprintln!(
            "Ignoring key index {}: expired at {} (now {})",
            path.display(),
            expires_at_secs,
            now_secs
        );
        return None;
    }

    let mut matched_digests = Vec::new();
    let mut saw_end = false;
    for line in lines {
        let line = match line {
            Ok(line) => line,
            Err(error) => {
                eprintln!("Ignoring key index {}: {}", path.display(), error);
                return None;
            }
        };
        if saw_end {
            eprintln!(
                "Ignoring key index {}: trailing content after end marker",
                path.display()
            );
            return None;
        }
        if line == "end" {
            saw_end = true;
            continue;
        }
        let mut parts = line.splitn(3, ' ');
        let (Some(file_hex), Some(base_hex), Some(_prefix)) =
            (parts.next(), parts.next(), parts.next())
        else {
            eprintln!(
                "Ignoring key index {}: malformed entry line",
                path.display()
            );
            return None;
        };
        let (Some(digest), Some(base)) = (
            cache_utils::parse_cache_file_digest(file_hex),
            cache_utils::parse_cache_file_digest(base_hex),
        ) else {
            eprintln!(
                "Ignoring key index {}: invalid digest in entry line",
                path.display()
            );
            return None;
        };
        if !claimed.contains(&digest) && bases.contains(&base) {
            matched_digests.push(digest);
        }
    }

    if !saw_end {
        eprintln!(
            "Ignoring key index {}: missing end marker",
            path.display()
        );
        return None;
    }

    Some((sweep_started_secs, matched_digests))
}

#[allow(clippy::too_many_arguments)]
fn write_key_index(
    path: &Path,
    datasource: &str,
    cache_dir: &Path,
    scheme: cache_utils::CacheKeyScheme,
    slice_sizes: &[u64],
    sweep_started_secs: u64,
    expires_at_secs: u64,
    entries: &[(u128, u128, String)],
) -> Result<()> {
    use std::fmt::Write;

    let sizes = slice_sizes
        .iter()
        .map(u64::to_string)
        .collect::<Vec<_>>()
        .join(",");
    let mut buf = String::with_capacity(entries.len() * 80 + 256);
    writeln!(buf, "v{KEY_INDEX_VERSION}")?;
    writeln!(buf, "datasource={datasource}")?;
    writeln!(buf, "cache_dir={}", cache_dir.to_string_lossy())?;
    writeln!(buf, "key_scheme={}", scheme.as_str())?;
    writeln!(buf, "slice_sizes={sizes}")?;
    writeln!(buf, "sweep_started_secs={sweep_started_secs}")?;
    writeln!(buf, "expires_at_secs={expires_at_secs}")?;
    for (digest, base, prefix) in entries {
        writeln!(buf, "{digest:032x} {base:032x} {prefix}")?;
    }
    writeln!(buf, "end")?;
    progress_utils::write_file_atomic(path, buf.as_bytes())
}

/// The log row id the keep set is read against: the host's cut when it passed one, so the remover
/// and the host's log step keep the same late downloads, else the newest row now.
pub async fn keep_set_boundary(pool: &sqlx::PgPool, newest_log_entry_id: Option<i64>) -> Result<i64> {
    match newest_log_entry_id {
        Some(id) => Ok(id),
        None => Ok(sqlx::query_scalar::<_, Option<i64>>("SELECT MAX(\"Id\") FROM \"LogEntries\"")
            .fetch_one(pool)
            .await?
            .unwrap_or(0)),
    }
}

/// [`late_holder_urls`] for the synchronous sweep, which runs on a worker of the bin's multi-thread
/// runtime (`#[tokio::main]`).
pub fn late_holder_reader<'a>(
    pool: &'a sqlx::PgPool,
    datasource: &'a str,
    after_id: i64,
) -> impl Fn() -> Result<LateRequests> + 'a {
    move || {
        tokio::task::block_in_place(|| {
            tokio::runtime::Handle::current().block_on(late_holder_urls(pool, datasource, after_id))
        })
    }
}

/// Where the collection walk reports its own progress, and under which stage key. A removal
/// passes None, so its event volume is unchanged; a count run passes Some, because the walk
/// IS the whole run and takes minutes on an entity with many logged URLs.
///
/// `#[allow(dead_code)]`: see the `ProgressCadence` note above. Each removal bin compiles this module
/// independently, and only the bins that offer a count construct this.
#[allow(dead_code)]
pub struct CollectionProgress<'a> {
    pub progress_path: &'a Path,
    pub reporter: &'a ProgressReporter,
    pub stage_key: &'a str,
}

/// Emit one collection-phase tick. Shared by every collection walk so the count's progress
/// shape is identical wherever it runs. The band starts at 5% and ends at `percent_to`: the whole bar when no KEY-header sweep can follow, 30% when one can.
#[allow(dead_code)]
pub fn report_collection_progress(
    progress: &CollectionProgress<'_>,
    urls_walked: usize,
    total_urls: usize,
    percent_to: f64,
) {
    let _ = write_progress(
        progress.progress_path,
        progress.reporter,
        "counting_files",
        progress.stage_key,
        json!({ "n": urls_walked, "total": total_urls }),
        5.0 + (urls_walked as f64 / total_urls as f64) * (percent_to - 5.0),
        urls_walked,
        total_urls,
    );
}

/// Emit one KEY-header sweep tick for a count: the sweep has the bar from 30% to 95%, after the URL walk.
#[allow(dead_code)]
pub fn report_sweep_progress(
    progress: &CollectionProgress<'_>,
    stage_key: &str,
    sweep: SweepProgress,
) {
    let _ = write_progress(
        progress.progress_path,
        progress.reporter,
        "counting_files",
        stage_key,
        json!({ "count": sweep.files_checked }),
        30.0 + (sweep.folders_started as f64 / TOP_LEVEL_CACHE_FOLDERS as f64) * 65.0,
        sweep.folders_started,
        TOP_LEVEL_CACHE_FOLDERS,
    );
}

/// One on-disk digest, its bare-metal expected key when needed, and a service and URL it belongs to.
pub type CollectedFile<'a> = (u128, Option<String>, &'a (String, String));

/// Result of [`collect_cache_digests`]: every on-disk file, listed once, and the count of unclaimed
/// cache files whose KEY header could not be read during the sweep.
pub struct CollectedFiles<'a> {
    pub files: Vec<CollectedFile<'a>>,
    pub unreadable_keys: usize,
}

/// Every on-disk cache slice the removal set covers, existence-filtered through the
/// `cache_utils` chokepoint.
///
/// All-slice existence walk (matches detection coverage) instead of the size-derived
/// candidate list, so range-served objects that log each ~1 MiB range as a separate row
/// are fully enumerated rather than truncated to slice 0. The walk stat-probes every
/// on-disk slice for the URL, so `total_bytes` is not needed here. Under the bare-metal
/// scheme each candidate carries the literal key it must prove before deletion.
///
/// Collected as 16-byte file-name digests rather than `PathBuf`s so a service-wide removal
/// with millions of slices avoids holding a full path buffer per slice. The canonical path is
/// rebuilt per digest at deletion or sizing time.
///
/// `remove_cache_files` deletes exactly this list, so `collect_cache_digests(..).files.len()` is
/// the count of files a removal will delete and it reaches no delete loop. Deriving that
/// number any other way would compute a cache key nginx never wrote.
///
/// The forward walk above is joined by [`key_header_residue`], which recovers the slices it
/// cannot reach, unless [`every_slice_claimed`] proves there are none; the count and the delete loop
/// run this same collection, so both see the whole object and agree.
///
/// Each digest carries a service and URL it belongs to, so a removal can keep the files of an object
/// that gained a holder while it ran. When the game requested one object at several URLs, any of them
/// stands for it, since they all give the same key.
pub fn collect_cache_digests<'a>(
    cache_dir: &Path,
    url_data: &'a HashMap<(String, String), i64>,
    scheme: cache_utils::CacheKeyScheme,
    slice_sizes: &[u64],
    reach: SliceReach<'_>,
    progress: Option<&CollectionProgress<'_>>,
    on_sweep: &(dyn Fn(&str, SweepProgress) + Sync),
) -> Result<CollectedFiles<'a>> {
    collect_cache_digests_with_clock(
        cache_dir,
        url_data,
        scheme,
        slice_sizes,
        reach,
        progress,
        on_sweep,
        None,
    )
}

#[allow(clippy::too_many_arguments)]
pub fn collect_cache_digests_with_clock<'a>(
    cache_dir: &Path,
    url_data: &'a HashMap<(String, String), i64>,
    scheme: cache_utils::CacheKeyScheme,
    slice_sizes: &[u64],
    reach: SliceReach<'_>,
    progress: Option<&CollectionProgress<'_>>,
    on_sweep: &(dyn Fn(&str, SweepProgress) + Sync),
    fs_now: Option<std::time::SystemTime>,
) -> Result<CollectedFiles<'a>> {
    use rayon::prelude::*;
    use std::sync::atomic::{AtomicUsize, Ordering};

    let walk_percent_to = if matches!(reach, SliceReach::ForwardWalkIsComplete { .. }) {
        95.0
    } else {
        30.0
    };
    let total_urls = url_data.len();
    let urls_walked = AtomicUsize::new(0);
    let last_reported_percent = AtomicUsize::new(0);

    let mut walked: Vec<CollectedFile<'a>> = url_data
        .par_iter()
        .map(|(object, _total_bytes)| {
            let (service, url) = object;
            let digests = cache_utils::existing_keyed_digests_for_url_with_scheme(
                scheme,
                cache_dir,
                service,
                url,
                slice_sizes,
            )
            .map(|digests| {
                digests
                    .into_iter()
                    .map(|(digest, key)| (digest, key, object))
                    .collect::<Vec<_>>()
            });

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
                    report_collection_progress(progress, walked, total_urls, walk_percent_to);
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
    // Two URLs of one object find the same files.
    let mut claimed: HashSet<u128> = HashSet::new();
    walked.retain(|(digest, _, _)| claimed.insert(*digest));

    let SliceReach::SweepKeyHeaders {
        stage_key,
        one_slice_size,
        key_index,
    } = reach
    else {
        let SliceReach::ForwardWalkIsComplete { logged_ranges } = reach else {
            unreachable!()
        };
        let mut seen = claimed;
        for object in url_data.keys() {
            let (service, url) = object;
            if scheme == cache_utils::CacheKeyScheme::BareMetal
                && !cache_utils::bare_metal_service_slices(service)
            {
                continue;
            }
            let Some(base) = cache_utils::object_key_base_for(scheme, service, url) else {
                continue;
            };
            let probe_slice =
                |start: u64,
                 end: u64,
                 seen: &mut HashSet<u128>,
                 walked: &mut Vec<CollectedFile<'a>>|
                 -> Result<()> {
                    let key = format!("{base}bytes={start}-{end}");
                    let digest = cache_utils::calculate_md5_digest(&key);
                    if seen.contains(&digest) {
                        return Ok(());
                    }
                    let path = cache_utils::cache_path_for_digest(cache_dir, digest);
                    let present = cache_utils::cache_file_presence(cache_dir, &path).map_err(|error| {
                        anyhow::anyhow!(
                            "a cache file under {} could not be checked, so this removal cannot tell which slices exist: {}",
                            cache_dir.display(),
                            error
                        )
                    })?;
                    if present {
                        seen.insert(digest);
                        let expected_key =
                            (scheme == cache_utils::CacheKeyScheme::BareMetal).then_some(key);
                        walked.push((digest, expected_key, object));
                    }
                    Ok(())
                };
            for &slice_size in slice_sizes {
                let slice_zero = cache_utils::calculate_md5_digest(&format!(
                    "{base}bytes=0-{}",
                    slice_size - 1
                ));
                if seen.contains(&slice_zero) {
                    if let Some(total) = content_range_total(cache_dir, slice_zero) {
                        for index in 1..total.div_ceil(slice_size) {
                            let start = index * slice_size;
                            probe_slice(start, start + slice_size - 1, &mut seen, &mut walked)?;
                        }
                        continue;
                    }
                }
                if let Some(ranges) = logged_ranges.get(url) {
                    for raw_range in ranges {
                        let Some(parsed) = cache_utils::parse_http_byte_range(raw_range) else {
                            continue;
                        };
                        let Some(slices) = cache_utils::aligned_slice_ranges(&parsed, slice_size)
                        else {
                            continue;
                        };
                        for (start, end) in slices {
                            probe_slice(start, end, &mut seen, &mut walked)?;
                        }
                    }
                }
            }
        }
        walked.sort_unstable_by(|a, b| a.2.cmp(b.2));
        return Ok(CollectedFiles {
            files: walked,
            unreadable_keys: 0,
        });
    };

    // Each object key back to a URL of the object, so a slice the sweep finds keeps what it belongs to.
    let base_urls: HashMap<u128, &(String, String)> = url_data
        .keys()
        .filter_map(|object| {
            cache_utils::object_file_key(scheme, &object.0, &object.1).map(|key| (key, object))
        })
        .collect();
    let bases: HashSet<u128> = base_urls.keys().copied().collect();

    if bases.is_empty()
        || every_slice_claimed(
            cache_dir,
            url_data.keys().map(|(service, url)| (service, url)),
            &claimed,
            slice_sizes,
            one_slice_size,
        )
    {
        return Ok(CollectedFiles {
            files: walked,
            unreadable_keys: 0,
        });
    }

    if let Some((index_path, datasource)) = key_index {
        if let Some((index_started_secs, matched_digests)) = read_key_index(
            index_path,
            datasource,
            cache_dir,
            scheme,
            slice_sizes,
            &bases,
            &claimed,
        ) {
            let mut files = walked;
            let mut seen = claimed.clone();
            let mut unreadable_keys = 0usize;
            for digest in matched_digests {
                if seen.contains(&digest) {
                    continue;
                }
                let path = cache_utils::cache_path_for_digest(cache_dir, digest);
                let key = match cache_utils::try_read_cache_file_key(&path) {
                    Ok(Some(key)) => key,
                    Ok(None) => continue,
                    Err(error) if error.kind() == std::io::ErrorKind::NotFound => continue,
                    Err(error) => {
                        unreadable_keys += 1;
                        if unreadable_keys <= 5 {
                            eprintln!(
                                "  cannot read KEY header from {}: {}",
                                path.display(),
                                error
                            );
                        }
                        continue;
                    }
                };
                let base =
                    cache_utils::calculate_md5_digest(cache_utils::cache_key_base_of(&key));
                let Some(&object) = base_urls.get(&base) else {
                    continue;
                };
                seen.insert(digest);
                files.push((digest, Some(key), object));
            }
            let cutoff = std::time::UNIX_EPOCH.checked_add(std::time::Duration::from_secs(
                index_started_secs.saturating_sub(2),
            ));
            let recent_sweep =
                key_header_residue(cache_dir, &bases, &seen, cutoff, &|sweep| {
                    on_sweep(stage_key, sweep)
                })?;
            unreadable_keys += recent_sweep.unreadable_keys;
            for (digest, key) in recent_sweep.residue {
                if !seen.insert(digest) {
                    continue;
                }
                let base =
                    cache_utils::calculate_md5_digest(cache_utils::cache_key_base_of(&key));
                if let Some(&object) = base_urls.get(&base) {
                    files.push((digest, Some(key), object));
                }
            }
            files.sort_unstable_by(|a, b| a.2.cmp(b.2));
            return Ok(CollectedFiles {
                files,
                unreadable_keys,
            });
        }

        let walk_started_secs = match fs_now {
            Some(now) => Some(
                now.duration_since(std::time::UNIX_EPOCH)
                    .unwrap_or_default()
                    .as_secs(),
            ),
            None => match cache_utils::FilesystemClock::probe(cache_dir) {
                Ok(clock) => Some(
                    clock
                        .now()
                        .duration_since(std::time::UNIX_EPOCH)
                        .unwrap_or_default()
                        .as_secs(),
                ),
                Err(error) => {
                    eprintln!(
                        "Warning: could not probe cache filesystem clock in {}; skipping key index write: {}",
                        cache_dir.display(),
                        error
                    );
                    None
                }
            },
        };
        // TTL stays on the host clock because read_key_index compares expires_at_secs against SystemTime::now().
        let expires_at_secs = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap_or_default()
            .as_secs()
            .saturating_add(KEY_INDEX_TTL_SECS);
        let (index_entries, residue, unreadable_keys) =
            walk_key_index(cache_dir, &bases, &claimed, &|sweep| {
                on_sweep(stage_key, sweep)
            })?;
        if !cancel::is_canceled() && unreadable_keys == 0 {
            if let Some(walk_started_secs) = walk_started_secs {
                if let Err(error) = write_key_index(
                    index_path,
                    datasource,
                    cache_dir,
                    scheme,
                    slice_sizes,
                    walk_started_secs,
                    expires_at_secs,
                    &index_entries,
                ) {
                    eprintln!(
                        "Warning: could not save key index to {}: {}",
                        index_path.display(),
                        error
                    );
                }
            }
        }
        let mut files = walked;
        files.extend(residue.iter().filter_map(|(digest, key)| {
            let base = cache_utils::calculate_md5_digest(cache_utils::cache_key_base_of(key));
            base_urls
                .get(&base)
                .map(|&object| (*digest, Some(key.clone()), object))
        }));
        files.sort_unstable_by(|a, b| a.2.cmp(b.2));
        return Ok(CollectedFiles {
            files,
            unreadable_keys,
        });
    }

    let sweep = key_header_residue(cache_dir, &bases, &claimed, None, &|sweep| {
        on_sweep(stage_key, sweep)
    })?;
    let mut files = walked;
    files.extend(sweep.residue.iter().filter_map(|(digest, key)| {
        let base = cache_utils::calculate_md5_digest(cache_utils::cache_key_base_of(key));
        base_urls
            .get(&base)
            .map(|&object| (*digest, Some(key.clone()), object))
    }));
    files.sort_unstable_by(|a, b| a.2.cmp(b.2));
    Ok(CollectedFiles {
        files,
        unreadable_keys: sweep.unreadable_keys,
    })
}

fn content_range_total(cache_dir: &Path, slice_zero_digest: u128) -> Option<u64> {
    use std::io::Read;

    // The cached response's headers follow the KEY line inside the same first 8 KiB the KEY read covers.
    let mut head = Vec::new();
    let file =
        fs::File::open(cache_utils::cache_path_for_digest(cache_dir, slice_zero_digest)).ok()?;
    file.take(8192).read_to_end(&mut head).ok()?;
    head.split(|byte| *byte == b'\n').find_map(|line| {
        let colon = line.iter().position(|byte| *byte == b':')?;
        if !line[..colon].eq_ignore_ascii_case(b"content-range") {
            return None;
        }
        let (_, text) = crate::cache_structural_scanner::parse_content_range(&line[colon + 1..])?;
        text.rsplit_once('/')?.1.parse::<u64>().ok()
    })
}

/// Whether the forward walk already claimed every slice of every object, so no slice can sit behind an
/// eviction hole and the KEY-header sweep has nothing to find. Returns false unless `one_slice_size`
/// holds (a mixed-size cache can hold another size's slice behind a hole even when one size is complete).
/// Otherwise an object counts when at least one entry of `slice_sizes` has its slice 0 claimed and
/// every entry of `slice_sizes` whose slice 0 is claimed is complete up to its `Content-Range` size.
pub fn every_slice_claimed<'a>(
    cache_dir: &Path,
    mut objects: impl Iterator<Item = (&'a String, &'a String)>,
    claimed: &HashSet<u128>,
    slice_sizes: &[u64],
    one_slice_size: bool,
) -> bool {
    if !one_slice_size {
        return false;
    }

    objects.all(|(service, url)| {
        let Some(base) = cache_utils::object_key_base(service, url) else {
            return false;
        };
        let slice = |index: u64, slice_size: u64| {
            let start = index * slice_size;
            cache_utils::calculate_md5_digest(&format!(
                "{base}bytes={start}-{}",
                start + slice_size - 1
            ))
        };
        let mut claimed_any = false;
        for &slice_size in slice_sizes {
            let first = slice(0, slice_size);
            if !claimed.contains(&first) {
                continue;
            }
            claimed_any = true;
            let Some(size) = content_range_total(cache_dir, first) else {
                return false;
            };
            if !(1..size.div_ceil(slice_size))
                .all(|index| claimed.contains(&slice(index, slice_size)))
            {
                return false;
            }
        }
        claimed_any
    })
}

/// Result of [`key_header_residue`]: matched unclaimed slices and the count of unclaimed cache
/// files whose `KEY:` header could not be read due to an open or read I/O error.
#[derive(Debug)]
pub struct KeyHeaderSweep {
    pub residue: Vec<(u128, String)>,
    pub unreadable_keys: usize,
}

/// The cache files whose own `KEY:` header names one of `bases`' objects but which the
/// forward slice walk never reached.
///
/// That walk stops after `CONSECUTIVE_MISS_LIMIT` absent slices, so a slice sitting behind a
/// wider partial-eviction hole is invisible to it. Detection has recovered exactly those files
/// since Aug 2026 by reading each unclaimed file's embedded key (`cache_game_detect` Phase 5);
/// without the same reach a removal deletes what it can walk, leaves the rest on disk, and then
/// purges the log rows that were the only way to identify them afterwards. A real removal left
/// 369 of 398 files behind that way.
///
/// Costs one directory walk plus a header read per file the walk did not already claim, so the
/// deleting pass pays it once rather than per URL. Files already claimed are skipped without
/// being opened. A 2-hex folder linked to another disk is read like the eviction index reads it; a
/// folder of the layout it cannot read is an error.
/// Reports folder and file progress through `on_progress`.
fn walk_cache_key_headers<T, F>(
    cache_dir: &Path,
    modified_since: Option<std::time::SystemTime>,
    on_progress: &(dyn Fn(SweepProgress) + Sync),
    visit: F,
) -> Result<(Vec<T>, usize)>
where
    T: Send,
    F: Fn(u128, &Path, &(dyn Fn(&Path) -> Option<String> + Sync)) -> Option<T> + Sync,
{
    use rayon::prelude::*;

    let hidden = std::sync::atomic::AtomicBool::new(false);
    let folders_started = std::sync::atomic::AtomicUsize::new(0);
    let files_checked = std::sync::atomic::AtomicUsize::new(0);
    let unreadable_keys = std::sync::atomic::AtomicUsize::new(0);
    let last_tick = std::sync::Mutex::new(std::time::Instant::now());
    let track_reads_only = modified_since.is_some();

    let read_key = |path: &Path| -> Option<String> {
        if track_reads_only {
            let mut last = last_tick.lock().unwrap_or_else(|e| e.into_inner());
            let checked = files_checked.fetch_add(1, std::sync::atomic::Ordering::Relaxed) + 1;
            if last.elapsed() >= SWEEP_TICK {
                *last = std::time::Instant::now();
                on_progress(SweepProgress {
                    files_checked: checked,
                    folders_started: folders_started
                        .load(std::sync::atomic::Ordering::Relaxed)
                        .min(TOP_LEVEL_CACHE_FOLDERS),
                });
            }
        }
        match cache_utils::try_read_cache_file_key(path) {
            Ok(Some(key)) => Some(key),
            Ok(None) => None,
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => None,
            Err(error) => {
                let count =
                    unreadable_keys.fetch_add(1, std::sync::atomic::Ordering::Relaxed) + 1;
                if count <= 5 {
                    eprintln!(
                        "  cannot read KEY header from {}: {}",
                        path.display(),
                        error
                    );
                }
                None
            }
        }
    };

    let items: Vec<T> = cache_utils::cache_root_walk(cache_dir, |_| {})
        .parallelism(jwalk::Parallelism::RayonNewPool(num_cpus::get()))
        .into_iter()
        .inspect(|item| {
            if cache_utils::hides_cache_files(cache_dir, item) {
                hidden.store(true, std::sync::atomic::Ordering::Relaxed);
            }
            let Ok(entry) = item else {
                return;
            };
            let new_folder = entry.depth == 1;
            if new_folder {
                folders_started.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
            } else if !track_reads_only && entry.file_type().is_file() {
                files_checked.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
            } else {
                return;
            }
            // A slow disk reads about a hundred headers a second, so a tick per folder left the line still for minutes.
            let mut last = last_tick.lock().unwrap_or_else(|e| e.into_inner());
            if new_folder || last.elapsed() >= SWEEP_TICK {
                *last = std::time::Instant::now();
                drop(last);
                on_progress(SweepProgress {
                    files_checked: files_checked.load(std::sync::atomic::Ordering::Relaxed),
                    folders_started: folders_started
                        .load(std::sync::atomic::Ordering::Relaxed)
                        .min(TOP_LEVEL_CACHE_FOLDERS),
                });
            }
        })
        .filter_map(|entry| entry.ok())
        .filter(|entry| entry.file_type().is_file())
        .par_bridge()
        .filter_map(|entry| {
            if cancel::is_canceled() {
                return None;
            }

            // A name that is not a 32-hex md5 was never written by nginx as a cache key, so no
            // key can hash to it; skipped before the file is opened, like the detection index.
            let digest = entry
                .file_name()
                .to_str()
                .and_then(cache_utils::parse_cache_file_digest)?;
            if let Some(cutoff) = modified_since {
                if let Ok(meta) = entry.metadata() {
                    if let Ok(mtime) = meta.modified() {
                        if mtime < cutoff {
                            return None;
                        }
                    }
                }
            }
            visit(digest, &entry.path(), &read_key)
        })
        .collect();
    // A folder the walk could not read may hold slices behind an eviction hole, so the removal cannot
    // prove it covers the whole object and stops before it deletes anything.
    if hidden.load(std::sync::atomic::Ordering::Relaxed) {
        anyhow::bail!(
            "a cache folder under {} could not be read, so this removal cannot reach every cached slice",
            cache_dir.display()
        );
    }
    let final_unreadable_keys = unreadable_keys.load(std::sync::atomic::Ordering::Relaxed);
    if final_unreadable_keys > 5 {
        eprintln!(
            "  ... and {} more cache file(s) with unreadable KEY headers",
            final_unreadable_keys - 5
        );
    }
    Ok((items, final_unreadable_keys))
}

fn walk_key_index(
    cache_dir: &Path,
    bases: &HashSet<u128>,
    claimed: &HashSet<u128>,
    on_progress: &(dyn Fn(SweepProgress) + Sync),
) -> Result<(Vec<(u128, u128, String)>, Vec<(u128, String)>, usize)> {
    let (rows, unreadable_keys) =
        walk_cache_key_headers(cache_dir, None, on_progress, |digest, path, read_key| {
            let key = read_key(path)?;
            let base = cache_utils::calculate_md5_digest(cache_utils::cache_key_base_of(&key));
            let prefix = key
                .split('/')
                .next()
                .unwrap_or_default()
                .trim_end_matches('\r')
                .to_string();
            let matched = (!claimed.contains(&digest) && bases.contains(&base)).then_some(key);
            Some((digest, base, prefix, matched))
        })?;
    let mut index_entries = Vec::with_capacity(rows.len());
    let mut residue = Vec::new();
    for (digest, base, prefix, matched) in rows {
        index_entries.push((digest, base, prefix));
        if let Some(key) = matched {
            residue.push((digest, key));
        }
    }
    Ok((index_entries, residue, unreadable_keys))
}

pub fn key_header_residue(
    cache_dir: &Path,
    bases: &HashSet<u128>,
    claimed: &HashSet<u128>,
    modified_since: Option<std::time::SystemTime>,
    on_progress: &(dyn Fn(SweepProgress) + Sync),
) -> Result<KeyHeaderSweep> {
    if bases.is_empty() {
        return Ok(KeyHeaderSweep {
            residue: Vec::new(),
            unreadable_keys: 0,
        });
    }

    let (residue, unreadable_keys) = walk_cache_key_headers(
        cache_dir,
        modified_since,
        on_progress,
        |digest, path, read_key| {
            if claimed.contains(&digest) {
                return None;
            }
            let key = read_key(path)?;
            let base = cache_utils::calculate_md5_digest(cache_utils::cache_key_base_of(&key));
            bases.contains(&base).then_some((digest, key))
        },
    )?;
    Ok(KeyHeaderSweep {
        residue,
        unreadable_keys,
    })
}

/// What a count run writes for the C# side to read. Deliberately not shaped like a removal
/// report: nothing was deleted, so no field claims anything was.
#[derive(Debug, Serialize)]
pub struct CacheFileCount {
    pub entity: String,
    pub cache_files_found: usize,
    pub bytes_found: u64,
}

/// A count-only pass: walk exactly the list `remove_cache_files` would delete, report how many
/// of those files exist on disk, and write the count report. The delete loop lives in a
/// different function, so it is unreachable from here, and no path is derived a second way.
///
/// `#[allow(dead_code)]`: see the `ProgressCadence` note above. Only the bins that offer a count call this.
#[allow(dead_code, clippy::too_many_arguments)]
pub fn count_cache_files(
    cache_dir: &Path,
    url_data: &HashMap<(String, String), i64>,
    output_json: &Path,
    entity: &str,
    scheme: cache_utils::CacheKeyScheme,
    slice_sizes: &[u64],
    reach: SliceReach<'_>,
    progress: &CollectionProgress<'_>,
) -> Result<usize> {
    let collected = collect_cache_digests(
        cache_dir,
        url_data,
        scheme,
        slice_sizes,
        reach,
        Some(progress),
        &|stage_key, sweep| report_sweep_progress(progress, stage_key, sweep),
    )?;
    if collected.unreadable_keys > 0 {
        anyhow::bail!(
            "{} cache file(s) had unreadable KEY headers during the cache sweep; count aborted so incomplete results are not published",
            collected.unreadable_keys
        );
    }
    let cache_files_found = collected.files.len();
    let bytes_found = cache_utils::total_size_from_filesystem(
        collected
            .files
            .iter()
            .map(|(digest, _, _)| cache_utils::cache_path_for_digest(cache_dir, *digest)),
    );

    fs::write(
        output_json,
        serde_json::to_string_pretty(&CacheFileCount {
            entity: entity.to_string(),
            cache_files_found,
            bytes_found,
        })?,
    )?;

    eprintln!("Cache files found: {}", cache_files_found);
    Ok(cache_files_found)
}

/// Parallel cache-file deletion with progress reporting (the 10%-70% band).
///
/// Identical to the prior per-bin `remove_cache_files_for_*` bodies: collect every
/// on-disk slice for each (service, url) via `existing_cache_paths_for_url`, then
/// rayon-delete with a symlink/escape guard, atomic counters, cooperative cancel,
/// and a permission-error tally. The only parameterized difference is `cadence`,
/// which selects between the two pre-existing emit frequencies.
///
/// A remover that keeps the files other downloads hold passes `late_holders`: before each batch of
/// paths it returns the services and URLs a download logged since the remover read its keep set
/// requested, and the files of those cached objects are kept, at whichever URL the game requested them.
#[allow(clippy::too_many_arguments)]
pub fn remove_cache_files(
    cache_dir: &Path,
    url_data: &HashMap<(String, String), i64>,
    progress_path: &Path,
    reporter: &ProgressReporter,
    keys: &RemovalStageKeys,
    cadence: ProgressCadence,
    scheme: cache_utils::CacheKeyScheme,
    slice_sizes: &[u64],
    reach: SliceReach<'_>,
    late_holders: Option<&dyn Fn() -> Result<LateRequests>>,
) -> Result<CacheRemovalOutcome> {
    use rayon::prelude::*;
    use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};
    use std::sync::Mutex;

    let deleted_files = AtomicUsize::new(0);
    let bytes_freed = AtomicU64::new(0);
    let permission_errors = AtomicUsize::new(0);
    let verification_skips = AtomicUsize::new(0);
    let undeleted_files = AtomicUsize::new(0);
    let parent_dirs = Mutex::new(HashSet::new());

    eprintln!("Collecting cache file paths for deletion...");

    // Re-walked from disk here, inside the deleting process, so the set deleted is the set
    // that exists now rather than one an earlier pass recorded.
    let collected = collect_cache_digests(
        cache_dir,
        url_data,
        scheme,
        slice_sizes,
        reach,
        None,
        &|stage_key, sweep| {
            // The card stays at the removal's starting 10% while the sweep reads the rest of the cache.
            let _ = write_progress(
                progress_path,
                reporter,
                "removing_cache",
                stage_key,
                json!({ "count": sweep.files_checked }),
                10.0,
                sweep.folders_started,
                TOP_LEVEL_CACHE_FOLDERS,
            );
        },
    )?;
    let final_unreadable_keys = collected.unreadable_keys;
    let paths_to_check = collected.files;

    let total_paths = paths_to_check.len();
    eprintln!("Checking {} potential cache file locations...", total_paths);

    let paths_checked = AtomicUsize::new(0);
    let last_reported_percent = AtomicUsize::new(0);

    // Parallel deletion with progress reporting
    let delete_one = |(digest, expected_key, (service, url)): &CollectedFile<'_>,
                      kept_keys: &HashSet<u128>| {
        // Cooperative cancellation: skip remaining files if cancel was requested.
        // Already-deleted files stay deleted — consistent partial state that C# reconciles.
        if cancel::is_canceled() {
            return;
        }

        let checked = paths_checked.fetch_add(1, Ordering::Relaxed) + 1;
        let path = cache_utils::cache_path_for_digest(cache_dir, *digest);

        // An object a download logged since the keep set was read requested keeps its files.
        let kept = !kept_keys.is_empty()
            && cache_utils::object_file_key(scheme, service, url)
                .is_some_and(|key| kept_keys.contains(&key));
        let present = !kept && match cache_utils::cache_file_presence(cache_dir, &path) {
            Ok(present) => present,
            Err(e) => {
                // Behind a folder the app cannot search, or under a linked cache folder whose disk is
                // gone, the file may still be there, so the removal keeps the history.
                eprintln!("  cannot check {}: {}", path.display(), e);
                undeleted_files.fetch_add(1, Ordering::Relaxed);
                false
            }
        };
        if present {
            // Refuse a file that is a link, or anything outside the cache root other than under a
            // linked 2-hex cache folder. Such a file stays on disk, so the removal must not delete
            // its history; one that vanished first is gone.
            if let Err(e) = cache_utils::safe_cache_path_under_root(cache_dir, &path) {
                eprintln!("  skipping unsafe path {}: {}", path.display(), e);
                if e.kind() != std::io::ErrorKind::NotFound {
                    undeleted_files.fetch_add(1, Ordering::Relaxed);
                }
                return;
            }

            // Bare-metal deletion gate: the file itself must prove it holds the
            // recipe-computed key. A mismatch, unreadable header, or unexpectedly
            // absent expected key means the recipe and disk disagree (customized
            // vhost, Vary variant, foreign file) — never delete on doubt. Keep going
            // to the progress block after a skip so a fully skipped batch can still
            // report that every candidate was processed.
            let verified_for_deletion = match scheme {
                cache_utils::CacheKeyScheme::Monolithic => true,
                cache_utils::CacheKeyScheme::BareMetal => expected_key
                    .as_deref()
                    .and_then(|expected| cache_utils::cache_file_key_matches(&path, expected))
                    == Some(true),
            };

            if !verified_for_deletion {
                let skips = verification_skips.fetch_add(1, Ordering::Relaxed) + 1;
                if skips <= 5 {
                    eprintln!(
                        "  skipping {}: embedded KEY did not verify against the computed key",
                        path.display()
                    );
                }
            } else {
                // Read before the delete and counted only after it, so a file that stays is never
                // reported freed.
                let size = match fs::metadata(&path) {
                    Ok(metadata) => cache_utils::allocated_size(&metadata),
                    // The file is still deleted below; only the freed-bytes total is
                    // short by its size, so say which file it was short by.
                    Err(e) => {
                        eprintln!(
                            "  Warning: could not read the size of {}, it is missing from the freed total: {}",
                            path.display(),
                            e
                        );
                        0
                    }
                };

                match fs::remove_file(&path) {
                    Ok(_) => {
                        bytes_freed.fetch_add(size, Ordering::Relaxed);
                        let count = deleted_files.fetch_add(1, Ordering::Relaxed) + 1;

                        if let Some(parent) = path.parent() {
                            match parent_dirs.lock() {
                                Ok(mut dirs) => {
                                    dirs.insert(parent.to_path_buf());
                                }
                                Err(err) => {
                                    eprintln!("  Warning: failed to track parent directory after delete: {}", err);
                                }
                            }
                        }

                        if count.is_multiple_of(100) {
                            let bytes = bytes_freed.load(Ordering::Relaxed);
                            eprintln!(
                                "  Deleted {} cache files... ({:.2} MB freed)",
                                count,
                                bytes as f64 / 1_048_576.0
                            );
                        }
                    }
                    Err(e) => {
                        if e.kind() == std::io::ErrorKind::PermissionDenied {
                            let err_count = permission_errors.fetch_add(1, Ordering::Relaxed) + 1;
                            if err_count <= 5 {
                                eprintln!("  ERROR: Permission denied deleting {}: {}", path.display(), e);
                            }
                        } else if e.kind() != std::io::ErrorKind::NotFound {
                            // A busy file, an I/O error or a read-only mount leaves the file on disk.
                            let failures = undeleted_files.fetch_add(1, Ordering::Relaxed) + 1;
                            if failures <= 5 {
                                eprintln!("  ERROR: Failed to delete {}: {}", path.display(), e);
                            }
                        }
                    }
                }
            }
        }

        // Report progress (10% - 70% range during cache removal).
        if total_paths > 0 {
            let current_pct = (checked * 100) / total_paths;
            let prev_pct = last_reported_percent.load(Ordering::Relaxed);
            let advanced_percent = current_pct > prev_pct;
            let should_write = match cadence {
                ProgressCadence::OnPercentAdvance => {
                    advanced_percent
                        && last_reported_percent
                            .compare_exchange(prev_pct, current_pct, Ordering::SeqCst, Ordering::Relaxed)
                            .is_ok()
                }
                ProgressCadence::OnPercentAdvanceOrEveryEighth => {
                    // Write on EITHER an integer-percent advance OR every 8th file
                    // probed, so small games still emit motion during the short
                    // window where the C# poller (500ms) can observe updates.
                    let every_n_files = checked & 0x7 == 0; // every 8 files
                    if advanced_percent || every_n_files {
                        if advanced_percent {
                            last_reported_percent
                                .compare_exchange(prev_pct, current_pct, Ordering::SeqCst, Ordering::Relaxed)
                                .is_ok()
                        } else {
                            true
                        }
                    } else {
                        false
                    }
                }
            };
            if should_write {
                let overall_percent = 10.0 + (checked as f64 / total_paths as f64) * 60.0;
                let del_count = deleted_files.load(Ordering::Relaxed);
                let _ = bytes_freed.load(Ordering::Relaxed);
                let _ = write_progress(
                    progress_path,
                    reporter,
                    "removing_cache",
                    keys.cache_file_progress,
                    json!({ "n": del_count, "total": total_paths }),
                    overall_percent,
                    del_count,
                    total_paths,
                );
            }
        }
    };

    // The keep set was read before this sweep, which can run for minutes, so it is read again before
    // each batch: a download logged meanwhile that requested an object keeps that object's files. A
    // holder whose lines the import has not read yet is still missed.
    let mut kept_keys: HashSet<u128> = HashSet::new();
    for batch in paths_to_check.chunks(LATE_HOLDER_BATCH_PATHS) {
        if cancel::is_canceled() {
            break;
        }
        if let Some(late_holders) = late_holders {
            kept_keys = late_holders()?
                .iter()
                .filter_map(|(service, url)| cache_utils::object_file_key(scheme, service, url))
                .collect();
        }
        batch.par_iter().for_each(|entry| delete_one(entry, &kept_keys));
    }

    let final_deleted = deleted_files.load(Ordering::Relaxed);
    let final_bytes = bytes_freed.load(Ordering::Relaxed);
    let final_dirs = match parent_dirs.into_inner() {
        Ok(dirs) => dirs,
        Err(err) => {
            eprintln!(
                "  Warning: parent directory tracker was poisoned; continuing with recovered set"
            );
            err.into_inner()
        }
    };
    let final_permission_errors = permission_errors.load(Ordering::Relaxed);

    if final_permission_errors > 5 {
        eprintln!(
            "  ... and {} more permission errors",
            final_permission_errors - 5
        );
    }
    if final_permission_errors > 0 {
        eprintln!("  Total permission errors: {}", final_permission_errors);
    }
    let final_verification_skips = verification_skips.load(Ordering::Relaxed);
    if final_verification_skips > 0 {
        eprintln!(
            "  Left {} file(s) untouched because their embedded KEY did not verify against the computed key",
            final_verification_skips
        );
    }
    let final_undeleted_files = undeleted_files.load(Ordering::Relaxed);
    if final_undeleted_files > 0 {
        eprintln!(
            "  Left {} file(s) on disk that could not be deleted",
            final_undeleted_files
        );
    }
    if final_unreadable_keys > 0 {
        eprintln!(
            "  Could not read embedded KEY headers from {} unclaimed cache file(s) during the sweep",
            final_unreadable_keys
        );
    }

    // After the parallel deletion phase: flush partial progress on cancel.
    if cancel::is_canceled() {
        eprintln!("Cancellation requested — flushing partial progress and stopping.");
        let _ = write_progress(
            progress_path,
            reporter,
            "removing_cache",
            keys.cache_file_progress,
            json!({ "n": final_deleted, "total": total_paths }),
            10.0 + (paths_checked.load(Ordering::Relaxed) as f64 / total_paths.max(1) as f64)
                * 60.0,
            final_deleted,
            total_paths,
        );
    }

    Ok(CacheRemovalOutcome {
        deleted_files: final_deleted,
        bytes_freed: final_bytes,
        parent_dirs: final_dirs,
        permission_errors: final_permission_errors,
        verification_skips: final_verification_skips,
        undeleted_files: final_undeleted_files,
        unreadable_keys: final_unreadable_keys,
    })
}

/// Bare-metal KEY verification left one or more cache files untouched, a file could not be
/// deleted or was refused as unsafe, or unclaimed cache files had unreadable KEY headers during
/// the sweep. Either way a file may still be cached, so abort the log/DB tail and keep its
/// provenance for a corrected retry.
pub fn ensure_cache_deletions_verified(
    verification_skips: usize,
    undeleted_files: usize,
    unreadable_keys: usize,
) -> Result<()> {
    if verification_skips > 0 {
        anyhow::bail!(
            "Cache deletion safety verification failed for {} file(s); skipped files, access logs, and database records were left intact",
            verification_skips
        );
    }
    if undeleted_files > 0 {
        anyhow::bail!(
            "{} cache file(s) could not be deleted (in use, an I/O error, a read-only mount or an unsafe path); access logs and database records were left intact",
            undeleted_files
        );
    }
    if unreadable_keys > 0 {
        anyhow::bail!(
            "{} cache file(s) had unreadable KEY headers during the cache sweep; access logs and database records were left intact",
            unreadable_keys
        );
    }
    Ok(())
}

/// Build the PUID/PGID permission-error abort message shared by every removal bin.
/// Returned so the caller can `eprintln!` it, write the report with `failed` status,
/// and `bail!` with the same text (identical to the prior per-bin logic).
pub fn permission_error_message(permission_errors: usize) -> String {
    let puid = std::env::var("PUID").unwrap_or_else(|_| "1000".to_string());
    let pgid = std::env::var("PGID").unwrap_or_else(|_| "1000".to_string());
    format!(
        "ABORTED: Cannot delete database records because {} file(s) could not be modified due to permission errors. \
        This is likely caused by incorrect PUID/PGID settings. The lancache container is configured to run as UID/GID {}:{}. \
        Please check your docker-compose.yml and ensure PUID and PGID match the cache file ownership.",
        permission_errors, puid, pgid
    )
}

/// Lifecycle stage keys for [`run_url_removal_steps`]: one per shared step, differing per bin
/// only in the `signalr.*` family they belong to (`epicRemove` vs `gameRemove`).
pub struct RemovalLifecycleKeys {
    pub cache_removing: &'static str,
    pub dirs_cleaning: &'static str,
    pub db_deleting: &'static str,
}

/// What [`run_url_removal_steps`] produced, for the caller's DB delete and final report.
/// Defaultable so the no-URLs early exit (which never runs the tail) can still build a
/// [`RemovalReport`] through the same [`RemovalReport::from_tail`] path as the other two
/// exit paths.
#[derive(Default)]
pub struct RemovalTail {
    pub deleted_files: usize,
    pub bytes_freed: u64,
    pub empty_dirs_removed: usize,
    pub purge_urls: Vec<String>,
}

/// Final report the Epic and named removal bins write to their output JSON.
/// (Steam's own report additionally carries depot ids, so it keeps its own type.)
#[derive(Debug, Serialize)]
pub struct RemovalReport {
    pub game_name: String,
    pub cache_files_deleted: usize,
    pub total_bytes_freed: u64,
    pub empty_dirs_removed: usize,
    /// URLs whose access.log lines the host removes in its own locked step. Empty on the
    /// no-URL and failure exits, so a failed run leaves the lines in place.
    pub purge_urls: Vec<String>,
}

impl RemovalReport {
    /// Build the report from a removal tail. Called on all three exit paths: the
    /// no-URLs early return passes a default (zeroed) tail, the verification/permission
    /// failure closure passes the partial tail, and the final success path passes the
    /// completed tail.
    pub fn from_tail(game_name: &str, tail: &RemovalTail) -> Self {
        Self {
            game_name: game_name.to_string(),
            cache_files_deleted: tail.deleted_files,
            total_bytes_freed: tail.bytes_freed,
            empty_dirs_removed: tail.empty_dirs_removed,
            purge_urls: tail.purge_urls.clone(),
        }
    }

    /// Persist the report to the bin's output JSON.
    pub fn write(&self, output_json: &Path) -> Result<()> {
        let json = serde_json::to_string_pretty(self)?;
        fs::write(output_json, json)?;
        Ok(())
    }
}

/// The URL-scoped removal step sequence shared by the Epic and named bins: cache-file
/// delete, empty-dir cleanup, bare-metal verification gate and the permission gate, ending
/// on the `removing_database` emit. The caller then writes the final report from the returned
/// tail, whose `purge_urls` the host purges from access.log; the host also deletes the game's
/// database rows once the bin exits.
/// Returns `Ok(None)` when a cancellation arrived during the cache sweep (partial dirs are
/// cleaned; DB work is skipped and the bin exits 0). `write_failure_report` runs on the two
/// abort paths so the bin's own report shape still lands on disk before the error propagates.
///
/// Steam does NOT use this: its purge targets are depot-scoped, and its report carries
/// depot ids - the one tail divergence that bin keeps.
#[allow(clippy::too_many_arguments)]
pub fn run_url_removal_steps(
    cache_dir: &Path,
    url_data: &HashMap<(String, String), i64>,
    progress_path: &Path,
    reporter: &ProgressReporter,
    per_file_keys: &RemovalStageKeys,
    lifecycle: &RemovalLifecycleKeys,
    cadence: ProgressCadence,
    slice_sizes: &[u64],
    reach: SliceReach<'_>,
    late_holders: Option<&dyn Fn() -> Result<LateRequests>>,
    write_failure_report: &dyn Fn(&RemovalTail) -> Result<()>,
) -> Result<Option<RemovalTail>> {
    // Step 1: Remove cache files
    let url_count = url_data.len();
    write_progress(
        progress_path,
        reporter,
        "removing_cache",
        lifecycle.cache_removing,
        json!({ "count": url_count }),
        10.0,
        0,
        0,
    )?;
    eprintln!("\nRemoving cache files...");
    let outcome = remove_cache_files(
        cache_dir,
        url_data,
        progress_path,
        reporter,
        per_file_keys,
        cadence,
        cache_utils::active_key_scheme(),
        slice_sizes,
        reach,
        late_holders,
    )?;

    // If cancellation arrived during cache removal, do directory cleanup and exit 0.
    if cancel::is_canceled() {
        eprintln!("Cancellation confirmed — cleaning up partial directories and exiting.");
        cache_utils::cleanup_empty_directories(cache_dir, outcome.parent_dirs);
        return Ok(None);
    }

    // Step 2: Clean up empty directories
    write_progress(
        progress_path,
        reporter,
        "cleaning_directories",
        lifecycle.dirs_cleaning,
        json!({}),
        70.0,
        0,
        0,
    )?;
    eprintln!("\nCleaning up empty directories...");
    let empty_dirs_removed = cache_utils::cleanup_empty_directories(cache_dir, outcome.parent_dirs);

    let mut tail = RemovalTail {
        deleted_files: outcome.deleted_files,
        bytes_freed: outcome.bytes_freed,
        empty_dirs_removed,
        purge_urls: Vec::new(),
    };

    // A failed bare-metal KEY check is not a successful removal. The cache helper
    // correctly left the candidate untouched; preserve its URL provenance as well
    // so a corrected retry can still find it instead of turning it into an orphan.
    // A file that could not be deleted is still cached the same way.
    if let Err(error) = ensure_cache_deletions_verified(
        outcome.verification_skips,
        outcome.undeleted_files,
        outcome.unreadable_keys,
    ) {
        write_failure_report(&tail)?;
        return Err(error);
    }

    // Step 3: Check for permission errors before touching database
    if outcome.permission_errors > 0 {
        let error_msg = permission_error_message(outcome.permission_errors);
        eprintln!("\n{}", error_msg);
        write_failure_report(&tail)?;
        anyhow::bail!("{}", error_msg);
    }

    // Named only once both gates pass, so a failed run's report leaves the log lines in place. A URL a
    // download logged during the sweep requested keeps its lines for that download. A line is matched
    // by its whole URL, so another URL of the same cached object does not keep it.
    let kept_urls: HashSet<String> = match late_holders {
        Some(late_holders) => late_holders()?.into_iter().map(|(_, url)| url).collect(),
        None => HashSet::new(),
    };
    tail.purge_urls = url_data
        .keys()
        .map(|(_, url)| url)
        .filter(|url| !kept_urls.contains(*url))
        .cloned()
        .collect();

    // Step 4 hand-off: the host deletes the database records after the bin exits.
    write_progress(
        progress_path,
        reporter,
        "removing_database",
        lifecycle.db_deleting,
        json!({}),
        90.0,
        0,
        0,
    )?;
    eprintln!("\nCache files removed; the host removes the database records next.");
    Ok(Some(tail))
}

#[cfg(test)]
mod tests {
    use super::*;

    static TEST_STAGE_KEYS: RemovalStageKeys = RemovalStageKeys {
        cache_file_progress: "test.cache.remove",
    };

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

    fn remove_one(
        cache_dir: &Path,
        service: &str,
        url: &str,
        scheme: cache_utils::CacheKeyScheme,
        progress_path: &Path,
    ) -> CacheRemovalOutcome {
        let url_data = HashMap::from([((service.to_string(), url.to_string()), 0_i64)]);
        remove_cache_files(
            cache_dir,
            &url_data,
            progress_path,
            &ProgressReporter::new(false),
            &TEST_STAGE_KEYS,
            ProgressCadence::OnPercentAdvance,
            scheme,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            SliceReach::SweepKeyHeaders {
                stage_key: "test.cache.sweeping",
                one_slice_size: true,
                key_index: None,
            },
            None,
        )
        .unwrap()
    }

    #[test]
    fn counting_leaves_every_file_in_place_and_matches_what_the_removal_deletes() {
        let temp = tempfile::tempdir().unwrap();
        let service = "steam";
        // A query string is the case that made earlier probes disagree with nginx: the access
        // log keeps it, the cache key does not. Both the count and the delete go through
        // cache_utils, so they must agree on it.
        let url = "/depot/1/chunk/abcdef?token=xyz";
        let cache_path = cache_utils::calculate_cache_path_no_range(temp.path(), service, url);
        write_cache_file(&cache_path, None);

        let url_data = HashMap::from([((service.to_string(), url.to_string()), 0_i64)]);
        let output_json = temp.path().join("count.json");
        let progress_path = temp.path().join("progress.json");
        let reporter = ProgressReporter::new(false);
        let counted = count_cache_files(
            temp.path(),
            &url_data,
            &output_json,
            "Some Game",
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            SliceReach::SweepKeyHeaders {
                stage_key: "test.cache.sweeping",
                one_slice_size: true,
                key_index: None,
            },
            &CollectionProgress {
                progress_path: &progress_path,
                reporter: &reporter,
                stage_key: "test.cache.counting",
            },
        )
        .unwrap();

        assert_eq!(counted, 1);
        assert!(cache_path.exists(), "counting must not delete anything");

        let report: serde_json::Value =
            serde_json::from_slice(&fs::read(&output_json).unwrap()).unwrap();
        assert_eq!(report["entity"], "Some Game");
        assert_eq!(report["cache_files_found"], 1);

        let outcome = remove_one(
            temp.path(),
            service,
            url,
            cache_utils::CacheKeyScheme::Monolithic,
            &progress_path,
        );

        assert_eq!(outcome.deleted_files, counted);
        assert!(!cache_path.exists());
    }

    #[test]
    fn games_cached_at_eight_mib_and_one_mib_are_both_counted_and_removed() {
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
        let urls = HashMap::from([
            ((service.to_string(), "/depot/1/chunk/eight".to_string()), 0_i64),
            ((service.to_string(), "/depot/2/chunk/one".to_string()), 0_i64),
        ]);
        let progress_path = temp.path().join("progress.json");
        let reporter = ProgressReporter::new(false);

        let counted = count_cache_files(
            temp.path(),
            &urls,
            &temp.path().join("count.json"),
            "Two Games",
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            SliceReach::SweepKeyHeaders {
                stage_key: "test.cache.sweeping",
                one_slice_size: true,
                key_index: None,
            },
            &CollectionProgress {
                progress_path: &progress_path,
                reporter: &reporter,
                stage_key: "test.cache.counting",
            },
        )
        .unwrap();
        assert_eq!(counted, 5);

        let eight = remove_one(
            temp.path(),
            service,
            "/depot/1/chunk/eight",
            cache_utils::CacheKeyScheme::Monolithic,
            &progress_path,
        );
        let one = remove_one(
            temp.path(),
            service,
            "/depot/2/chunk/one",
            cache_utils::CacheKeyScheme::Monolithic,
            &progress_path,
        );
        assert_eq!((eight.deleted_files, one.deleted_files), (3, 2));
        assert!(slice_paths.iter().all(|path| !path.exists()));
    }

    #[test]
    fn count_report_includes_bytes_found() {
        let temp = tempfile::tempdir().unwrap();
        let service = "steam";
        let mut url_data = HashMap::new();
        let mut on_disk = 0;
        for (url, body) in [("/depot/1/chunk/a", "abc"), ("/depot/1/chunk/b", "abcde")] {
            let cache_path = cache_utils::calculate_cache_path_no_range(temp.path(), service, url);
            fs::create_dir_all(cache_path.parent().unwrap()).unwrap();
            fs::write(&cache_path, body).unwrap();
            on_disk += cache_utils::allocated_size(&fs::metadata(&cache_path).unwrap());
            url_data.insert((service.to_string(), url.to_string()), 0_i64);
        }
        let output_json = temp.path().join("count.json");
        let progress_path = temp.path().join("progress.json");
        let reporter = ProgressReporter::new(false);

        let counted = count_cache_files(
            temp.path(),
            &url_data,
            &output_json,
            "Some Game",
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            SliceReach::SweepKeyHeaders {
                stage_key: "test.cache.sweeping",
                one_slice_size: true,
                key_index: None,
            },
            &CollectionProgress {
                progress_path: &progress_path,
                reporter: &reporter,
                stage_key: "test.cache.counting",
            },
        )
        .unwrap();

        assert_eq!(counted, 2);
        let report: serde_json::Value =
            serde_json::from_slice(&fs::read(&output_json).unwrap()).unwrap();
        assert_eq!(report["bytes_found"], on_disk);
    }

    #[test]
    fn counting_an_entity_with_no_urls_reports_zero() {
        let temp = tempfile::tempdir().unwrap();
        let progress_path = temp.path().join("progress.json");
        let reporter = ProgressReporter::new(false);
        let counted = count_cache_files(
            temp.path(),
            &HashMap::new(),
            &temp.path().join("count.json"),
            "Some Game",
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            SliceReach::SweepKeyHeaders {
                stage_key: "test.cache.sweeping",
                one_slice_size: true,
                key_index: None,
            },
            &CollectionProgress {
                progress_path: &progress_path,
                reporter: &reporter,
                stage_key: "test.cache.counting",
            },
        )
        .unwrap();

        assert_eq!(counted, 0);
    }

    #[test]
    fn verification_skips_block_log_and_database_removal() {
        assert!(ensure_cache_deletions_verified(0, 0, 0).is_ok());

        let error = ensure_cache_deletions_verified(2, 0, 0)
            .unwrap_err()
            .to_string();
        assert!(error.contains("2 file(s)"));
        assert!(error.contains("access logs, and database records were left intact"));

        let error = ensure_cache_deletions_verified(0, 1, 0)
            .unwrap_err()
            .to_string();
        assert!(error.contains("1 cache file(s) could not be deleted"));
        assert!(error.contains("access logs and database records were left intact"));

        let error = ensure_cache_deletions_verified(0, 0, 3)
            .unwrap_err()
            .to_string();
        assert!(error.contains("3 cache file(s) had unreadable KEY headers"));
        assert!(error.contains("access logs and database records were left intact"));
    }

    #[test]
    fn url_removal_leaves_access_logs_untouched_and_reports_the_purge_urls() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        let service = "epicgames";
        let url = "/Builds/Org/o-abc/chunk.chunk";
        let cache_path = cache_utils::calculate_cache_path_no_range(&cache_dir, service, url);
        write_cache_file(&cache_path, None);
        fs::create_dir_all(&log_dir).unwrap();
        let log_path = log_dir.join("access.log");
        fs::write(
            &log_path,
            format!(
                "[{service}] 192.0.2.10 / - - - [01/Oct/2026:10:00:00 +0000] \"GET {url} HTTP/1.1\" 200 1024 \"-\" \"Test\" \"HIT\" \"cdn.test\" \"-\"\n"
            ),
        )
        .unwrap();
        let log_bytes = fs::read(&log_path).unwrap();

        let urls = HashMap::from([((service.to_string(), url.to_string()), 0_i64)]);
        let tail = run_url_removal_steps(
            &cache_dir,
            &urls,
            &temp.path().join("progress.json"),
            &ProgressReporter::new(false),
            &TEST_STAGE_KEYS,
            &RemovalLifecycleKeys {
                cache_removing: "test.cache.removing",
                dirs_cleaning: "test.dirs.cleaning",
                db_deleting: "test.db.deleting",
            },
            ProgressCadence::OnPercentAdvance,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            SliceReach::ForwardWalkIsComplete {
                logged_ranges: &HashMap::new(),
            },
            None,
            &|_| panic!("a clean removal writes no failure report"),
        )
        .unwrap()
        .expect("no cancellation was requested");

        assert!(!cache_path.exists());
        assert_eq!(tail.deleted_files, 1);
        assert_eq!(tail.purge_urls, vec![url.to_string()]);
        assert_eq!(fs::read(&log_path).unwrap(), log_bytes);
    }

    /// What every case below expects: the file stays, nothing is reported freed, the failure report
    /// is written once, and the log step is not named a single URL.
    #[cfg(unix)]
    fn remove_and_expect_the_tail_stopped(cache_dir: &Path, url: &str, service: &str) -> String {
        let urls = HashMap::from([((service.to_string(), url.to_string()), 0_i64)]);
        let failure_reports = std::cell::Cell::new(0);
        let error = run_url_removal_steps(
            cache_dir,
            &urls,
            &cache_dir.join("progress.json"),
            &ProgressReporter::new(false),
            &TEST_STAGE_KEYS,
            &RemovalLifecycleKeys {
                cache_removing: "test.cache.removing",
                dirs_cleaning: "test.dirs.cleaning",
                db_deleting: "test.db.deleting",
            },
            ProgressCadence::OnPercentAdvance,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            SliceReach::ForwardWalkIsComplete {
                logged_ranges: &HashMap::new(),
            },
            None,
            &|tail| {
                assert_eq!(tail.bytes_freed, 0);
                assert!(tail.purge_urls.is_empty());
                failure_reports.set(failure_reports.get() + 1);
                Ok(())
            },
        )
        .err()
        .expect("a cache file left on disk stops the removal");
        assert_eq!(failure_reports.get(), 1);
        error.to_string()
    }

    #[cfg(unix)]
    #[test]
    fn a_cache_file_that_cannot_be_deleted_stops_the_log_and_database_steps() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let url = "/Builds/Org/o-abc/chunk.chunk";
        // A folder where the cache file should be: the unlink fails with "is a directory", which is
        // neither permission denied nor not found, as a busy file or an I/O error is.
        let cache_path = cache_utils::calculate_cache_path_no_range(&cache_dir, "epicgames", url);
        fs::create_dir_all(&cache_path).unwrap();

        let error = remove_and_expect_the_tail_stopped(&cache_dir, url, "epicgames");

        assert!(cache_path.exists());
        assert!(error.contains("1 cache file(s) could not be deleted"));
    }

    #[cfg(unix)]
    #[test]
    fn a_cache_path_refused_as_unsafe_stops_the_log_and_database_steps() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let url = "/Builds/Org/o-abc/chunk.chunk";
        let elsewhere = temp.path().join("elsewhere");
        fs::write(&elsewhere, b"cache").unwrap();
        let cache_path = cache_utils::calculate_cache_path_no_range(&cache_dir, "epicgames", url);
        fs::create_dir_all(cache_path.parent().unwrap()).unwrap();
        std::os::unix::fs::symlink(&elsewhere, &cache_path).unwrap();

        let error = remove_and_expect_the_tail_stopped(&cache_dir, url, "epicgames");

        assert!(elsewhere.exists());
        assert!(error.contains("1 cache file(s) could not be deleted"));
    }

    #[cfg(unix)]
    #[test]
    fn a_cache_file_under_a_linked_cache_folder_is_deleted_and_its_history_removed() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let other_disk = temp.path().join("other-disk");
        let url = "/Builds/Org/o-abc/chunk.chunk";
        let cache_path = cache_utils::calculate_cache_path_no_range(&cache_dir, "epicgames", url);
        // The cache file's 2-hex folder is a link to another disk, as cache clear supports.
        let hex_folder = cache_path.parent().unwrap().parent().unwrap().to_path_buf();
        fs::create_dir_all(&cache_dir).unwrap();
        fs::create_dir_all(&other_disk).unwrap();
        std::os::unix::fs::symlink(&other_disk, &hex_folder).unwrap();
        write_cache_file(&cache_path, None);

        let urls = HashMap::from([(("epicgames".to_string(), url.to_string()), 0_i64)]);
        let tail = run_url_removal_steps(
            &cache_dir,
            &urls,
            &temp.path().join("progress.json"),
            &ProgressReporter::new(false),
            &TEST_STAGE_KEYS,
            &RemovalLifecycleKeys {
                cache_removing: "test.cache.removing",
                dirs_cleaning: "test.dirs.cleaning",
                db_deleting: "test.db.deleting",
            },
            ProgressCadence::OnPercentAdvance,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            SliceReach::ForwardWalkIsComplete {
                logged_ranges: &HashMap::new(),
            },
            None,
            &|_| panic!("a removal through a linked cache folder writes no failure report"),
        )
        .unwrap()
        .expect("no cancellation was requested");

        assert!(!cache_path.exists());
        assert_eq!(tail.deleted_files, 1);
        assert_eq!(tail.purge_urls, vec![url.to_string()]);
        assert!(fs::symlink_metadata(&hex_folder)
            .unwrap()
            .file_type()
            .is_symlink());
        assert!(other_disk.is_dir());
    }

    #[cfg(unix)]
    #[test]
    fn a_cache_file_under_a_linked_cache_folder_whose_disk_is_gone_stops_the_removal() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let other_disk = temp.path().join("other-disk");
        let url = "/Builds/Org/o-abc/chunk.chunk";
        let cache_path = cache_utils::calculate_cache_path_no_range(&cache_dir, "epicgames", url);
        let hex_folder = cache_path.parent().unwrap().parent().unwrap().to_path_buf();
        fs::create_dir_all(&cache_dir).unwrap();
        fs::create_dir_all(&other_disk).unwrap();
        std::os::unix::fs::symlink(&other_disk, &hex_folder).unwrap();
        write_cache_file(&cache_path, None);
        // The disk behind the link is no longer mounted: the file may still be on it, so the slice
        // walk stops the removal before anything is deleted and there is nothing to report.
        fs::remove_dir_all(&other_disk).unwrap();
        let urls = HashMap::from([(("epicgames".to_string(), url.to_string()), 0_i64)]);

        let error = run_url_removal_steps(
            &cache_dir,
            &urls,
            &cache_dir.join("progress.json"),
            &ProgressReporter::new(false),
            &TEST_STAGE_KEYS,
            &RemovalLifecycleKeys {
                cache_removing: "test.cache.removing",
                dirs_cleaning: "test.dirs.cleaning",
                db_deleting: "test.db.deleting",
            },
            ProgressCadence::OnPercentAdvance,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            SliceReach::ForwardWalkIsComplete {
                logged_ranges: &HashMap::new(),
            },
            None,
            &|_| panic!("a removal that deleted nothing writes no failure report"),
        )
        .err()
        .expect("a cache file that cannot be checked stops the removal");

        assert!(error.to_string().contains("could not be checked"), "{error}");
    }

    #[test]
    fn bare_metal_mismatch_or_unreadable_key_is_skipped_and_progress_completes() {
        for embedded_key in [Some("wrong-key"), None] {
            let temp = tempfile::tempdir().unwrap();
            let url = "/depot/1/chunk/abcdef";
            let expected_key = cache_utils::bare_metal_object_key_base("steam", url).unwrap();
            let cache_path = cache_utils::cache_path_for_digest(
                temp.path(),
                cache_utils::calculate_md5_digest(&expected_key),
            );
            write_cache_file(&cache_path, embedded_key);

            let progress_path = temp.path().join("progress.json");
            let outcome = remove_one(
                temp.path(),
                "steam",
                url,
                cache_utils::CacheKeyScheme::BareMetal,
                &progress_path,
            );

            assert!(cache_path.exists(), "unverified file must remain untouched");
            assert_eq!(outcome.deleted_files, 0);
            assert_eq!(outcome.bytes_freed, 0);
            assert_eq!(outcome.verification_skips, 1);

            let progress: serde_json::Value =
                serde_json::from_slice(&fs::read(&progress_path).unwrap()).unwrap();
            assert_eq!(progress["percentComplete"].as_f64(), Some(70.0));
            assert_eq!(progress["totalFiles"].as_u64(), Some(1));
        }
    }

    #[test]
    fn bare_metal_exact_key_match_allows_deletion() {
        let temp = tempfile::tempdir().unwrap();
        let url = "/depot/1/chunk/abcdef";
        let expected_key = cache_utils::bare_metal_object_key_base("steam", url).unwrap();
        let cache_path = cache_utils::cache_path_for_digest(
            temp.path(),
            cache_utils::calculate_md5_digest(&expected_key),
        );
        write_cache_file(&cache_path, Some(&expected_key));

        let outcome = remove_one(
            temp.path(),
            "steam",
            url,
            cache_utils::CacheKeyScheme::BareMetal,
            &temp.path().join("progress.json"),
        );

        assert!(!cache_path.exists());
        assert_eq!(outcome.deleted_files, 1);
        assert_eq!(outcome.verification_skips, 0);
    }

    #[test]
    fn monolithic_deletion_does_not_require_key_header() {
        let temp = tempfile::tempdir().unwrap();
        let url = "/depot/1/chunk/abcdef";
        let cache_path = cache_utils::calculate_cache_path_no_range(temp.path(), "steam", url);
        write_cache_file(&cache_path, None);

        let outcome = remove_one(
            temp.path(),
            "steam",
            url,
            cache_utils::CacheKeyScheme::Monolithic,
            &temp.path().join("progress.json"),
        );

        assert!(!cache_path.exists());
        assert_eq!(outcome.deleted_files, 1);
        assert_eq!(outcome.verification_skips, 0);
    }

    /// A download logged while the sweep runs holds the files of the URL it requested, so the sweep
    /// keeps them, counts them as neither deleted nor undeletable, and still deletes the rest.
    #[test]
    fn a_url_a_late_download_requested_keeps_its_file() {
        let temp = tempfile::tempdir().unwrap();
        let held = "/depot/1/chunk/held";
        let removed = "/depot/1/chunk/removed";
        let held_path = cache_utils::calculate_cache_path_no_range(temp.path(), "steam", held);
        let removed_path = cache_utils::calculate_cache_path_no_range(temp.path(), "steam", removed);
        write_cache_file(&held_path, None);
        write_cache_file(&removed_path, None);
        let urls = HashMap::from([
            (("steam".to_string(), held.to_string()), 0_i64),
            (("steam".to_string(), removed.to_string()), 0_i64),
        ]);
        let late_holders = || Ok(HashSet::from([("steam".to_string(), held.to_string())]));

        let outcome = remove_cache_files(
            temp.path(),
            &urls,
            &temp.path().join("progress.json"),
            &ProgressReporter::new(false),
            &TEST_STAGE_KEYS,
            ProgressCadence::OnPercentAdvance,
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            SliceReach::ForwardWalkIsComplete {
                logged_ranges: &HashMap::new(),
            },
            Some(&late_holders),
        )
        .unwrap();

        assert!(held_path.exists(), "the file a late download holds was deleted");
        assert!(!removed_path.exists());
        assert_eq!(outcome.deleted_files, 1);
        assert_eq!(outcome.undeleted_files, 0);
    }

    // -------------------------------------------------------------------------------------
    // The KEY-header pass. lancache slices a range-served object into 1 MiB pieces and nginx
    // evicts them unevenly; the forward walk gives up after CONSECUTIVE_MISS_LIMIT absences,
    // so a piece behind a wider hole is only findable by reading the piece's own key.
    // -------------------------------------------------------------------------------------

    fn write_keyed_cache_file(root: &Path, key: &str) -> u128 {
        let digest = cache_utils::calculate_md5_digest(key);
        let path = cache_utils::cache_path_for_digest(root, digest);
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(&path, format!("KEY: {key}\nbody")).unwrap();
        digest
    }

    // The cache file nginx writes for slice 0 of a range-served object: its KEY line, then the
    // upstream 206 response headers, then the body.
    fn write_slice_zero(root: &Path, key: &str, object_size: u64) -> u128 {
        let digest = cache_utils::calculate_md5_digest(key);
        let path = cache_utils::cache_path_for_digest(root, digest);
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(
            &path,
            format!(
                "KEY: {key}\nHTTP/1.1 206 Partial Content\r\nContent-Range: bytes 0-1048575/{object_size}\r\n\r\nbody"
            ),
        )
        .unwrap();
        digest
    }

    fn slice_key(base: &str, index: u64) -> String {
        let start = index * cache_utils::DEFAULT_SLICE_SIZE;
        format!(
            "{base}bytes={start}-{}",
            start + cache_utils::DEFAULT_SLICE_SIZE - 1
        )
    }

    fn count_riot_object(root: &Path, scratch: &Path, progress_path: &Path) -> usize {
        let urls = HashMap::from([(("riot".to_string(), "/bundle/one".to_string()), 0_i64)]);
        let reporter = ProgressReporter::new(false);
        count_cache_files(
            root,
            &urls,
            &scratch.join("count.json"),
            "Some Game",
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            SliceReach::SweepKeyHeaders {
                stage_key: "test.cache.sweeping",
                one_slice_size: true,
                key_index: None,
            },
            &CollectionProgress {
                progress_path,
                reporter: &reporter,
                stage_key: "test.cache.counting",
            },
        )
        .unwrap()
    }

    fn read_progress(progress_path: &Path) -> serde_json::Value {
        serde_json::from_slice(&fs::read(progress_path).unwrap()).unwrap()
    }

    #[test]
    fn the_key_header_pass_finds_a_slice_the_forward_walk_cannot_reach() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");

        let base = "wsus/filestreamingservice/files/object";
        // Chunk 0 is what a forward walk reaches; chunk 400 sits behind a hole far wider than
        // the walk's tolerance, which is exactly the file a removal used to leave behind.
        let reachable = write_keyed_cache_file(&root, &format!("{base}bytes=0-1048575"));
        let stranded = write_keyed_cache_file(
            &root,
            &format!("{base}bytes={}-{}", 400 * 1_048_576, 401 * 1_048_576 - 1),
        );
        // A file belonging to something else must survive the sweep untouched.
        write_keyed_cache_file(&root, "steam/depot/1234/chunk/abcdef");

        let bases: HashSet<u128> = [cache_utils::calculate_md5_digest(base)]
            .into_iter()
            .collect();
        let claimed: HashSet<u128> = [reachable].into_iter().collect();

        let sweep = key_header_residue(&root, &bases, &claimed, None, &|_| {}).unwrap();

        assert_eq!(sweep.unreadable_keys, 0);
        let (digest, key) = assert_single(sweep.residue);
        assert_eq!(digest, stranded);
        assert!(key.starts_with(base));
    }

    #[cfg(unix)]
    #[test]
    fn the_key_header_pass_reads_a_linked_cache_folder() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let other_disk = temp.path().join("other-disk");

        let base = "wsus/filestreamingservice/files/object";
        let key = format!("{base}bytes={}-{}", 400 * 1_048_576, 401 * 1_048_576 - 1);
        // The stranded slice's 2-hex folder is a link to another disk, as cache clear supports.
        let slice_path =
            cache_utils::cache_path_for_digest(&root, cache_utils::calculate_md5_digest(&key));
        let hex_folder = slice_path.parent().unwrap().parent().unwrap().to_path_buf();
        fs::create_dir_all(&root).unwrap();
        fs::create_dir_all(&other_disk).unwrap();
        std::os::unix::fs::symlink(&other_disk, &hex_folder).unwrap();
        let stranded = write_keyed_cache_file(&root, &key);

        let bases: HashSet<u128> = [cache_utils::calculate_md5_digest(base)]
            .into_iter()
            .collect();

        let sweep = key_header_residue(&root, &bases, &HashSet::new(), None, &|_| {}).unwrap();

        assert_eq!(sweep.unreadable_keys, 0);
        let (digest, _) = assert_single(sweep.residue);
        assert_eq!(digest, stranded);
    }

    #[cfg(unix)]
    #[test]
    fn the_key_header_pass_stops_when_a_linked_cache_folder_has_no_target() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");

        let base = "wsus/filestreamingservice/files/object";
        let key = format!("{base}bytes=0-1048575");
        let slice_folder =
            cache_utils::cache_path_for_digest(&root, cache_utils::calculate_md5_digest(&key))
                .parent()
                .unwrap()
                .parent()
                .unwrap()
                .file_name()
                .unwrap()
                .to_owned();
        write_keyed_cache_file(&root, &key);
        // A 2-hex folder linked to a disk that is not mounted may hold more slices of the object.
        let dangling = if slice_folder == "ab" { "cd" } else { "ab" };
        std::os::unix::fs::symlink(temp.path().join("unmounted"), root.join(dangling)).unwrap();

        let bases: HashSet<u128> = [cache_utils::calculate_md5_digest(base)]
            .into_iter()
            .collect();

        assert!(key_header_residue(&root, &bases, &HashSet::new(), None, &|_| {}).is_err());
    }

    #[test]
    fn the_key_header_pass_reports_nothing_when_the_walk_already_claimed_everything() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");

        let base = "riot/bundle/one";
        let only_slice = write_keyed_cache_file(&root, &format!("{base}bytes=0-1048575"));

        let bases: HashSet<u128> = [cache_utils::calculate_md5_digest(base)]
            .into_iter()
            .collect();
        let claimed: HashSet<u128> = [only_slice].into_iter().collect();

        let sweep = key_header_residue(&root, &bases, &claimed, None, &|_| {}).unwrap();
        assert!(sweep.residue.is_empty());
        assert_eq!(sweep.unreadable_keys, 0);
    }

    #[test]
    fn the_key_header_pass_skips_files_older_than_modified_since() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");

        let base = "wsus/filestreamingservice/files/object";
        let old_slice = write_keyed_cache_file(
            &root,
            &format!("{base}bytes={}-{}", 400 * 1_048_576, 401 * 1_048_576 - 1),
        );
        let recent_slice = write_keyed_cache_file(
            &root,
            &format!("{base}bytes={}-{}", 410 * 1_048_576, 411 * 1_048_576 - 1),
        );
        let old_path = cache_utils::cache_path_for_digest(&root, old_slice);
        let old_time = std::time::SystemTime::now() - std::time::Duration::from_secs(60);
        set_file_modified(&old_path, old_time);

        let bases: HashSet<u128> = [cache_utils::calculate_md5_digest(base)]
            .into_iter()
            .collect();
        let cutoff = std::time::SystemTime::now() - std::time::Duration::from_secs(10);

        let sweep =
            key_header_residue(&root, &bases, &HashSet::new(), Some(cutoff), &|_| {}).unwrap();

        assert_eq!(sweep.unreadable_keys, 0);
        let (digest, _) = assert_single(sweep.residue);
        assert_eq!(digest, recent_slice);
    }

    #[test]
    fn the_sweep_reports_climbing_file_counts_within_a_single_folder() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let leaf = root.join("ab").join("cd");
        fs::create_dir_all(&leaf).unwrap();
        for i in 0..50usize {
            let name = format!("ab{:030x}", i);
            fs::write(leaf.join(name), "KEY: other/object\nbody").unwrap();
        }
        let bases = HashSet::from([cache_utils::calculate_md5_digest("riot/bundle/missing")]);
        let ticks = std::sync::Mutex::new(Vec::<SweepProgress>::new());

        key_header_residue(&root, &bases, &HashSet::new(), None, &|sweep| {
            ticks.lock().unwrap().push(sweep);
        })
        .unwrap();

        let ticks = ticks.into_inner().unwrap();
        assert!(
            ticks
                .iter()
                .any(|t| t.folders_started == 1 && t.files_checked > 0 && t.files_checked < 50),
            "expected a mid-folder tick with folders_started == 1 and 0 < files_checked < 50, got {ticks:?}"
        );
        assert!(
            ticks
                .windows(2)
                .all(|pair| pair[0].files_checked <= pair[1].files_checked),
            "files_checked must never decrease: {ticks:?}"
        );
        assert_eq!(ticks.last().unwrap().files_checked, 50);
    }

    #[test]
    fn the_count_reports_the_sweep_as_its_own_stage() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let base = cache_utils::object_key_base("riot", "/bundle/one").unwrap();
        // Slice 400 sits behind a hole far wider than the forward walk's tolerance.
        write_slice_zero(
            &root,
            &slice_key(&base, 0),
            401 * cache_utils::DEFAULT_SLICE_SIZE,
        );
        write_keyed_cache_file(&root, &slice_key(&base, 400));
        let progress_path = temp.path().join("progress.json");

        let counted = count_riot_object(&root, temp.path(), &progress_path);

        assert_eq!(counted, 2);
        let progress = read_progress(&progress_path);
        assert_eq!(progress["stageKey"], "test.cache.sweeping");
        assert!(
            progress["context"]["count"].as_u64().unwrap() >= 2,
            "sweep count context was {}",
            progress["context"]
        );
        assert_eq!(progress["totalFiles"], 256);
        let percent = progress["percentComplete"].as_f64().unwrap();
        assert!(
            percent > 30.0 && percent <= 95.0,
            "sweep percent was {percent}"
        );

        let outcome = remove_one(
            &root,
            "riot",
            "/bundle/one",
            cache_utils::CacheKeyScheme::Monolithic,
            &progress_path,
        );
        assert_eq!(outcome.deleted_files, counted);
    }

    #[test]
    fn the_sweep_is_skipped_when_the_walk_reached_every_slice() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let base = cache_utils::object_key_base("riot", "/bundle/one").unwrap();
        write_slice_zero(
            &root,
            &slice_key(&base, 0),
            2 * cache_utils::DEFAULT_SLICE_SIZE + 10,
        );
        write_keyed_cache_file(&root, &slice_key(&base, 1));
        write_keyed_cache_file(&root, &slice_key(&base, 2));
        let progress_path = temp.path().join("progress.json");

        let counted = count_riot_object(&root, temp.path(), &progress_path);

        assert_eq!(counted, 3);
        assert_eq!(
            read_progress(&progress_path)["stageKey"],
            "test.cache.counting"
        );

        let outcome = remove_one(
            &root,
            "riot",
            "/bundle/one",
            cache_utils::CacheKeyScheme::Monolithic,
            &progress_path,
        );
        assert_eq!(outcome.deleted_files, counted);
    }

    #[test]
    fn the_sweep_runs_when_the_walk_stopped_short_of_the_size() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let base = cache_utils::object_key_base("riot", "/bundle/one").unwrap();
        write_slice_zero(
            &root,
            &slice_key(&base, 0),
            21 * cache_utils::DEFAULT_SLICE_SIZE,
        );
        // Slices 3 through 19 are gone: a hole wider than the walk's tolerance hides slice 20.
        for index in [1, 2, 20] {
            write_keyed_cache_file(&root, &slice_key(&base, index));
        }
        let progress_path = temp.path().join("progress.json");

        let counted = count_riot_object(&root, temp.path(), &progress_path);

        assert_eq!(counted, 4);
        assert_eq!(
            read_progress(&progress_path)["stageKey"],
            "test.cache.sweeping"
        );

        let outcome = remove_one(
            &root,
            "riot",
            "/bundle/one",
            cache_utils::CacheKeyScheme::Monolithic,
            &progress_path,
        );
        assert_eq!(outcome.deleted_files, counted);
    }

    #[test]
    fn the_sweep_runs_when_slice_zero_is_gone() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let base = cache_utils::object_key_base("riot", "/bundle/one").unwrap();
        write_keyed_cache_file(&root, &slice_key(&base, 400));
        let progress_path = temp.path().join("progress.json");

        assert_eq!(count_riot_object(&root, temp.path(), &progress_path), 1);
    }

    #[test]
    fn mixed_slice_size_object_complete_at_eight_mib_still_counts_and_deletes_one_mib_slice() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let url = "/bundle/mixed";
        let base = cache_utils::object_key_base("riot", url).unwrap();
        let eight_mib = 8 * cache_utils::DEFAULT_SLICE_SIZE;
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let slice_sizes = [eight_mib, one_mib];

        // Complete 2-slice object at 8 MiB (16 MiB total) so the 8 MiB forward walk claims all of it.
        let eight_zero_key = format!("{base}bytes=0-{}", eight_mib - 1);
        let eight_zero_path = cache_utils::cache_path_for_digest(
            &root,
            cache_utils::calculate_md5_digest(&eight_zero_key),
        );
        fs::create_dir_all(eight_zero_path.parent().unwrap()).unwrap();
        fs::write(
            &eight_zero_path,
            format!(
                "KEY: {eight_zero_key}\nHTTP/1.1 206 Partial Content\r\nContent-Range: bytes 0-{}/{}\r\n\r\nbody",
                eight_mib - 1,
                2 * eight_mib
            ),
        )
        .unwrap();
        let eight_one_key = format!("{base}bytes={eight_mib}-{}", 2 * eight_mib - 1);
        write_keyed_cache_file(&root, &eight_one_key);

        // A 1 MiB slice at index 20 of the same object sits behind an eviction hole at 1 MiB.
        let one_twenty_key = slice_key(&base, 20);
        write_keyed_cache_file(&root, &one_twenty_key);
        let one_twenty_path = cache_utils::cache_path_for_digest(
            &root,
            cache_utils::calculate_md5_digest(&one_twenty_key),
        );

        let urls = HashMap::from([(("riot".to_string(), url.to_string()), 0_i64)]);
        let progress_path = temp.path().join("progress.json");
        let reporter = ProgressReporter::new(false);
        let counted = count_cache_files(
            &root,
            &urls,
            &temp.path().join("count.json"),
            "Mixed Game",
            cache_utils::CacheKeyScheme::Monolithic,
            &slice_sizes,
            SliceReach::SweepKeyHeaders {
                stage_key: "test.cache.sweeping",
                one_slice_size: false,
                key_index: None,
            },
            &CollectionProgress {
                progress_path: &progress_path,
                reporter: &reporter,
                stage_key: "test.cache.counting",
            },
        )
        .unwrap();
        assert_eq!(counted, 3);

        let outcome = remove_cache_files(
            &root,
            &urls,
            &progress_path,
            &reporter,
            &TEST_STAGE_KEYS,
            ProgressCadence::OnPercentAdvance,
            cache_utils::CacheKeyScheme::Monolithic,
            &slice_sizes,
            SliceReach::SweepKeyHeaders {
                stage_key: "test.cache.sweeping",
                one_slice_size: false,
                key_index: None,
            },
            None,
        )
        .unwrap();
        assert_eq!(outcome.deleted_files, 3);
        assert!(!one_twenty_path.exists());
    }

    #[test]
    fn forward_walk_chunk_cached_at_both_one_mib_and_eight_mib_counts_and_deletes_both() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let url = "/depot/1/chunk/both";
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let eight_mib = 8 * one_mib;
        let slice_sizes = [eight_mib, one_mib];

        let p8 = cache_utils::calculate_cache_path(&root, "steam", url, 0, eight_mib - 1);
        let p1 = cache_utils::calculate_cache_path(&root, "steam", url, 0, one_mib - 1);
        write_cache_file(&p8, Some(&format!("steam{url}bytes=0-{}", eight_mib - 1)));
        write_cache_file(&p1, Some(&format!("steam{url}bytes=0-{}", one_mib - 1)));

        let urls = HashMap::from([(("steam".to_string(), url.to_string()), 0_i64)]);
        let progress_path = temp.path().join("progress.json");
        let reporter = ProgressReporter::new(false);
        let counted = count_cache_files(
            &root,
            &urls,
            &temp.path().join("count.json"),
            "Steam Mixed",
            cache_utils::CacheKeyScheme::Monolithic,
            &slice_sizes,
            SliceReach::ForwardWalkIsComplete {
                logged_ranges: &HashMap::new(),
            },
            &CollectionProgress {
                progress_path: &progress_path,
                reporter: &reporter,
                stage_key: "test.cache.counting",
            },
        )
        .unwrap();
        assert_eq!(counted, 2);

        let outcome = remove_cache_files(
            &root,
            &urls,
            &progress_path,
            &reporter,
            &TEST_STAGE_KEYS,
            ProgressCadence::OnPercentAdvance,
            cache_utils::CacheKeyScheme::Monolithic,
            &slice_sizes,
            SliceReach::ForwardWalkIsComplete {
                logged_ranges: &HashMap::new(),
            },
            None,
        )
        .unwrap();
        assert_eq!(outcome.deleted_files, 2);
        assert!(!p8.exists());
        assert!(!p1.exists());
    }

    #[cfg(unix)]
    #[test]
    fn unreadable_key_header_blocks_count_and_removal() {
        use std::os::unix::fs::PermissionsExt;
        use std::os::unix::process::CommandExt;

        // Root ignores chmod 000 (CAP_DAC_OVERRIDE / CAP_DAC_READ_SEARCH), so re-exec this single
        // test as nobody (65534:65534) when invoked as UID 0 so File::open genuinely fails with
        // PermissionDenied rather than running vacuously.
        if unsafe { libc::geteuid() } == 0 {
            let exe = std::env::current_exe().unwrap();
            let output = std::process::Command::new(exe)
                .args([
                    "--exact",
                    "removal_core::tests::unreadable_key_header_blocks_count_and_removal",
                    "--nocapture",
                ])
                .uid(65534)
                .gid(65534)
                .output()
                .expect("failed to re-exec chmod 000 test as uid 65534");
            assert!(
                output.status.success(),
                "non-root child test failed:\nstdout:\n{}\nstderr:\n{}",
                String::from_utf8_lossy(&output.stdout),
                String::from_utf8_lossy(&output.stderr)
            );
            return;
        }

        struct RestorePermissions(PathBuf);
        impl Drop for RestorePermissions {
            fn drop(&mut self) {
                let _ = fs::set_permissions(&self.0, fs::Permissions::from_mode(0o644));
            }
        }

        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let base = cache_utils::object_key_base("riot", "/bundle/unreadable").unwrap();
        write_slice_zero(
            &root,
            &slice_key(&base, 0),
            401 * cache_utils::DEFAULT_SLICE_SIZE,
        );
        let stranded_digest = write_keyed_cache_file(&root, &slice_key(&base, 400));
        let stranded_path = cache_utils::cache_path_for_digest(&root, stranded_digest);

        fs::set_permissions(&stranded_path, fs::Permissions::from_mode(0o000)).unwrap();
        let _guard = RestorePermissions(stranded_path.clone());

        let open_err = fs::File::open(&stranded_path)
            .expect_err("chmod 000 file must not be readable in this test environment");
        assert_eq!(open_err.kind(), std::io::ErrorKind::PermissionDenied);

        let urls = HashMap::from([(
            ("riot".to_string(), "/bundle/unreadable".to_string()),
            0_i64,
        )]);
        let output_json = temp.path().join("count.json");
        let progress_path = temp.path().join("progress.json");
        let reporter = ProgressReporter::new(false);

        let count_result = count_cache_files(
            &root,
            &urls,
            &output_json,
            "Unreadable Game",
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            SliceReach::SweepKeyHeaders {
                stage_key: "test.cache.sweeping",
                one_slice_size: true,
                key_index: None,
            },
            &CollectionProgress {
                progress_path: &progress_path,
                reporter: &reporter,
                stage_key: "test.cache.counting",
            },
        );
        assert!(
            count_result.is_err(),
            "count_cache_files must fail when an unclaimed cache file has an unreadable KEY header"
        );
        assert!(
            !output_json.exists(),
            "count_cache_files must not publish a partial count JSON when KEY headers were unreadable"
        );

        let bases = HashSet::from([cache_utils::calculate_md5_digest(&base)]);
        let slice_zero_digest = cache_utils::calculate_md5_digest(&slice_key(&base, 0));
        let claimed = HashSet::from([slice_zero_digest]);
        let sweep = key_header_residue(&root, &bases, &claimed, None, &|_| {}).unwrap();
        assert!(sweep.residue.is_empty());
        assert_eq!(sweep.unreadable_keys, 1);

        let outcome = remove_cache_files(
            &root,
            &urls,
            &progress_path,
            &reporter,
            &TEST_STAGE_KEYS,
            ProgressCadence::OnPercentAdvance,
            cache_utils::CacheKeyScheme::Monolithic,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            SliceReach::SweepKeyHeaders {
                stage_key: "test.cache.sweeping",
                one_slice_size: true,
                key_index: None,
            },
            None,
        )
        .unwrap();
        assert_eq!(outcome.unreadable_keys, 1);
        let verify_err = ensure_cache_deletions_verified(
            outcome.verification_skips,
            outcome.undeleted_files,
            outcome.unreadable_keys,
        )
        .unwrap_err()
        .to_string();
        assert!(verify_err.contains("1 cache file(s) had unreadable KEY headers"));
        assert!(verify_err.contains("access logs and database records were left intact"));

        let failure_reports = std::cell::Cell::new(0);
        let step_err = run_url_removal_steps(
            &root,
            &urls,
            &progress_path,
            &reporter,
            &TEST_STAGE_KEYS,
            &RemovalLifecycleKeys {
                cache_removing: "test.cache.removing",
                dirs_cleaning: "test.dirs.cleaning",
                db_deleting: "test.db.deleting",
            },
            ProgressCadence::OnPercentAdvance,
            &[cache_utils::DEFAULT_SLICE_SIZE],
            SliceReach::SweepKeyHeaders {
                stage_key: "test.cache.sweeping",
                one_slice_size: true,
                key_index: None,
            },
            None,
            &|tail| {
                assert!(tail.purge_urls.is_empty());
                failure_reports.set(failure_reports.get() + 1);
                Ok(())
            },
        )
        .err()
        .expect("unreadable KEY headers must stop run_url_removal_steps before log/DB removal")
        .to_string();
        assert_eq!(failure_reports.get(), 1);
        assert!(step_err.contains("1 cache file(s) had unreadable KEY headers"));
    }

    #[tokio::test]
    async fn late_holder_urls_includes_post_cut_unlinked_entries() {
        use sqlx::postgres::{PgConnectOptions, PgPoolOptions};
        use std::str::FromStr;

        let db_url = std::env::var("LANCACHE_TEST_DATABASE_URL")
            .or_else(|_| std::env::var("DATABASE_URL"))
            .expect("set LANCACHE_TEST_DATABASE_URL or DATABASE_URL");
        let base_options = PgConnectOptions::from_str(&db_url).unwrap();
        let schema = format!("late_unlinked_{}", uuid::Uuid::new_v4().simple());

        let admin = PgPoolOptions::new()
            .max_connections(1)
            .connect_with(base_options.clone())
            .await
            .expect("connect to test database");
        sqlx::query(&format!(r#"CREATE SCHEMA "{schema}""#))
            .execute(&admin)
            .await
            .unwrap();

        let pool = PgPoolOptions::new()
            .max_connections(2)
            .connect_with(
                base_options
                    .clone()
                    .options([("search_path", schema.as_str())]),
            )
            .await
            .unwrap();
        sqlx::raw_sql(
            r#"
            CREATE TABLE "LogEntries" (
                "Id" BIGINT PRIMARY KEY,
                "Service" TEXT NOT NULL DEFAULT 'steam',
                "Url" TEXT,
                "DownloadId" BIGINT,
                "Datasource" TEXT NOT NULL
            );
            "#,
        )
        .execute(&pool)
        .await
        .unwrap();

        for (id, url, download_id, datasource) in [
            (1_i64, "/pre-cut/linked", Some(10_i64), "alpha"),
            (2_i64, "/pre-cut/unlinked", None, "alpha"),
            (3_i64, "/post-cut/linked", Some(20_i64), "alpha"),
            (4_i64, "/post-cut/unlinked", None, "alpha"),
            (5_i64, "/post-cut/other-ds", None, "beta"),
        ] {
            sqlx::query(
                r#"INSERT INTO "LogEntries" ("Id", "Url", "DownloadId", "Datasource")
                   VALUES ($1, $2, $3, $4)"#,
            )
            .bind(id)
            .bind(url)
            .bind(download_id)
            .bind(datasource)
            .execute(&pool)
            .await
            .unwrap();
        }

        let result = late_holder_urls(&pool, "alpha", 2).await;

        pool.close().await;
        let _ = sqlx::query(&format!(r#"DROP SCHEMA IF EXISTS "{schema}" CASCADE"#))
            .execute(&admin)
            .await;
        admin.close().await;

        let urls: HashSet<String> = result.unwrap().into_iter().map(|(_, url)| url).collect();
        assert!(urls.contains("/post-cut/linked"));
        assert!(
            urls.contains("/post-cut/unlinked"),
            "post-cut row with DownloadId IS NULL must stay in late_holder_urls; got {urls:?}"
        );
        assert!(!urls.contains("/pre-cut/linked"));
        assert!(!urls.contains("/pre-cut/unlinked"));
        assert!(!urls.contains("/post-cut/other-ds"));
    }

    fn assert_single<T>(mut items: Vec<T>) -> T {
        assert_eq!(items.len(), 1);
        items.pop().unwrap()
    }

    fn set_file_modified(path: &Path, modified: std::time::SystemTime) {
        fs::OpenOptions::new()
            .write(true)
            .open(path)
            .unwrap()
            .set_modified(modified)
            .unwrap();
    }

    fn write_key_index_fixture(
        index_path: &Path,
        datasource: &str,
        cache_dir: &Path,
        scheme: cache_utils::CacheKeyScheme,
        slice_sizes: &[u64],
        sweep_started_secs: u64,
        expires_at_secs: u64,
        entries: &[(u128, u128, &str)],
        include_end: bool,
    ) {
        let sizes = slice_sizes
            .iter()
            .map(u64::to_string)
            .collect::<Vec<_>>()
            .join(",");
        let mut text = format!(
            "v1\ndatasource={datasource}\ncache_dir={}\nkey_scheme={}\nslice_sizes={sizes}\nsweep_started_secs={sweep_started_secs}\nexpires_at_secs={expires_at_secs}\n",
            cache_dir.to_string_lossy(),
            scheme.as_str(),
        );
        for (digest, base, prefix) in entries {
            text.push_str(&format!("{digest:032x} {base:032x} {prefix}\n"));
        }
        if include_end {
            text.push_str("end\n");
        }
        fs::write(index_path, text).unwrap();
    }

    #[test]
    fn fast_steam_and_epic_probe_slices_behind_gap_via_content_range() {
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let empty_ranges = HashMap::new();
        for (service, url) in [
            ("steam", "/depot/100/chunk/fastgap"),
            ("epicgames", "/Builds/Org/o-fast/chunk.chunk"),
        ] {
            let temp = tempfile::tempdir().unwrap();
            let root = temp.path().join("cache");
            let base = cache_utils::object_key_base(service, url).unwrap();
            write_slice_zero(&root, &slice_key(&base, 0), 12 * one_mib);
            // Slices 1..=8 are evicted (an 8+ gap beyond forward walk miss limit); 9..=11 exist.
            for idx in 9..12 {
                write_keyed_cache_file(&root, &slice_key(&base, idx));
            }
            let urls = HashMap::from([((service.to_string(), url.to_string()), 0_i64)]);
            let sweep_calls = std::sync::atomic::AtomicUsize::new(0);
            let collected = collect_cache_digests(
                &root,
                &urls,
                cache_utils::CacheKeyScheme::Monolithic,
                &[one_mib],
                slice_reach(
                    RemovalMode::Fast,
                    &empty_ranges,
                    "test.cache.sweeping",
                    true,
                    None,
                ),
                None,
                &|_, _| {
                    sweep_calls.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
                },
            )
            .unwrap();
            assert_eq!(collected.files.len(), 4, "service={service}");
            assert_eq!(
                sweep_calls.load(std::sync::atomic::Ordering::Relaxed),
                0,
                "Fast must never trigger the whole-cache sweep"
            );
        }
    }

    #[test]
    fn fast_misses_slices_when_slice_zero_evicted_with_no_logged_range() {
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let empty_ranges = HashMap::new();
        for (service, url) in [
            ("steam", "/depot/100/chunk/noslicezero"),
            ("epicgames", "/Builds/Org/o-fast/noslicezero.chunk"),
        ] {
            let temp = tempfile::tempdir().unwrap();
            let root = temp.path().join("cache");
            let base = cache_utils::object_key_base(service, url).unwrap();
            for idx in 9..12 {
                write_keyed_cache_file(&root, &slice_key(&base, idx));
            }
            let urls = HashMap::from([((service.to_string(), url.to_string()), 0_i64)]);
            let fast = collect_cache_digests(
                &root,
                &urls,
                cache_utils::CacheKeyScheme::Monolithic,
                &[one_mib],
                slice_reach(
                    RemovalMode::Fast,
                    &empty_ranges,
                    "test.cache.sweeping",
                    true,
                    None,
                ),
                None,
                &|_, _| {},
            )
            .unwrap();
            assert_eq!(fast.files.len(), 0, "Fast misses when slice 0 is gone and no range is logged ({service})");

            let thorough = collect_cache_digests(
                &root,
                &urls,
                cache_utils::CacheKeyScheme::Monolithic,
                &[one_mib],
                slice_reach(
                    RemovalMode::Thorough,
                    &empty_ranges,
                    "test.cache.sweeping",
                    true,
                    None,
                ),
                None,
                &|_, _| {},
            )
            .unwrap();
            assert_eq!(thorough.files.len(), 3, "Thorough finds all 3 slices ({service})");
        }
    }

    #[test]
    fn fast_riot_probes_slices_behind_gap_via_logged_range_without_walking_cache() {
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let url = "/channels/public/bundles/A1B2C3.bundle";
        let base = cache_utils::object_key_base("riot", url).unwrap();
        // Slice 0 without Content-Range + slices 12 and 13 behind an 11-slice gap.
        write_keyed_cache_file(&root, &slice_key(&base, 0));
        write_keyed_cache_file(&root, &slice_key(&base, 12));
        write_keyed_cache_file(&root, &slice_key(&base, 13));

        let urls = HashMap::from([(("riot".to_string(), url.to_string()), 0_i64)]);
        let logged_ranges = HashMap::from([(
            url.to_string(),
            vec![format!("bytes={}-{}", 12 * one_mib + 10, 13 * one_mib + 500)],
        )]);
        let sweep_calls = std::sync::atomic::AtomicUsize::new(0);
        let collected = collect_cache_digests(
            &root,
            &urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            slice_reach(
                RemovalMode::Fast,
                &logged_ranges,
                "test.cache.sweeping",
                true,
                None,
            ),
            None,
            &|_, _| {
                sweep_calls.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
            },
        )
        .unwrap();
        assert_eq!(collected.files.len(), 3);
        assert_eq!(sweep_calls.load(std::sync::atomic::Ordering::Relaxed), 0);
    }

    #[test]
    fn fast_finds_last_partial_slice_from_content_range_div_ceil() {
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let url = "/depot/200/chunk/partial";
        let base = cache_utils::object_key_base("steam", url).unwrap();
        // 10.5 slices => div_ceil(10.5) = 11 slices (indices 0..=10); integer division gives 10 and drops index 10.
        write_slice_zero(&root, &slice_key(&base, 0), 10 * one_mib + one_mib / 2);
        write_keyed_cache_file(&root, &slice_key(&base, 10));

        let urls = HashMap::from([(("steam".to_string(), url.to_string()), 0_i64)]);
        let empty_ranges = HashMap::new();
        let collected = collect_cache_digests(
            &root,
            &urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            slice_reach(
                RemovalMode::Fast,
                &empty_ranges,
                "test.cache.sweeping",
                true,
                None,
            ),
            None,
            &|_, _| {},
        )
        .unwrap();
        assert_eq!(collected.files.len(), 2);
    }

    #[test]
    fn fast_bare_metal_probes_sliced_blizzard_and_skips_unsliced_vhost() {
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");

        // Sliced bare-metal vhost (blizzard): slice 0 evicted, slice 12 present, logged range covers slice 12.
        let blizz_url = "/tpr/wow/data/aa/bb/archive";
        let blizz_base = cache_utils::bare_metal_object_key_base("blizzard", blizz_url).unwrap();
        let blizz_slice_12_key = slice_key(&blizz_base, 12);
        let blizz_slice_12_digest = write_keyed_cache_file(&root, &blizz_slice_12_key);
        let blizz_slice_12_path = cache_utils::cache_path_for_digest(&root, blizz_slice_12_digest);

        let blizz_urls = HashMap::from([(("blizzard".to_string(), blizz_url.to_string()), 0_i64)]);
        let blizz_ranges = HashMap::from([(
            blizz_url.to_string(),
            vec![format!("bytes={}-{}", 12 * one_mib, 13 * one_mib - 1)],
        )]);
        let outcome = remove_cache_files(
            &root,
            &blizz_urls,
            &temp.path().join("progress-blizz.json"),
            &ProgressReporter::new(false),
            &TEST_STAGE_KEYS,
            ProgressCadence::OnPercentAdvance,
            cache_utils::CacheKeyScheme::BareMetal,
            &[one_mib],
            slice_reach(
                RemovalMode::Fast,
                &blizz_ranges,
                "test.cache.sweeping",
                true,
                None,
            ),
            None,
        )
        .unwrap();
        assert_eq!(outcome.deleted_files, 1);
        assert_eq!(outcome.verification_skips, 0);
        assert!(!blizz_slice_12_path.exists());

        // Unsliced bare-metal vhost (riot): unsliced file + stray ranged file; Fast must probe nothing extra.
        let riot_url = "/channels/public/bundles/UNSLICED.bundle";
        let riot_base = cache_utils::bare_metal_object_key_base("riot", riot_url).unwrap();
        let unsliced_digest = write_keyed_cache_file(&root, &riot_base);
        let stray_ranged_digest = write_keyed_cache_file(&root, &slice_key(&riot_base, 12));
        let riot_urls = HashMap::from([(("riot".to_string(), riot_url.to_string()), 0_i64)]);
        let riot_ranges = HashMap::from([(
            riot_url.to_string(),
            vec![format!("bytes={}-{}", 12 * one_mib, 13 * one_mib - 1)],
        )]);
        let collected = collect_cache_digests(
            &root,
            &riot_urls,
            cache_utils::CacheKeyScheme::BareMetal,
            &[one_mib],
            slice_reach(
                RemovalMode::Fast,
                &riot_ranges,
                "test.cache.sweeping",
                true,
                None,
            ),
            None,
            &|_, _| {},
        )
        .unwrap();
        let found: Vec<u128> = collected.files.iter().map(|(d, _, _)| *d).collect();
        assert_eq!(found, vec![unsliced_digest]);
        assert!(!found.contains(&stray_ranged_digest));
    }

    #[test]
    fn thorough_finds_slices_behind_gap_for_all_five_game_kinds() {
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let empty_ranges = HashMap::new();
        for (service, url) in [
            ("steam", "/depot/1/chunk/gap"),
            ("epicgames", "/Builds/Org/o-1/gap.chunk"),
            ("blizzard", "/tpr/osi/data/11/22/gap"),
            ("riot", "/channels/public/bundles/GAP.bundle"),
            ("wsus", "/filestreamingservice/files/xbox-gap"),
        ] {
            let temp = tempfile::tempdir().unwrap();
            let root = temp.path().join("cache");
            let base = cache_utils::object_key_base(service, url).unwrap();
            write_keyed_cache_file(&root, &slice_key(&base, 0));
            write_keyed_cache_file(&root, &slice_key(&base, 12));
            let urls = HashMap::from([((service.to_string(), url.to_string()), 0_i64)]);

            let thorough = collect_cache_digests(
                &root,
                &urls,
                cache_utils::CacheKeyScheme::Monolithic,
                &[one_mib],
                slice_reach(
                    RemovalMode::Thorough,
                    &empty_ranges,
                    "test.cache.sweeping",
                    true,
                    None,
                ),
                None,
                &|_, _| {},
            )
            .unwrap();
            assert_eq!(thorough.files.len(), 2, "Thorough must find both slices for {service}");

            let fast = collect_cache_digests(
                &root,
                &urls,
                cache_utils::CacheKeyScheme::Monolithic,
                &[one_mib],
                slice_reach(
                    RemovalMode::Fast,
                    &empty_ranges,
                    "test.cache.sweeping",
                    true,
                    None,
                ),
                None,
                &|_, _| {},
            )
            .unwrap();
            assert_eq!(fast.files.len(), 1, "Fast without Content-Range or logged range finds only slice 0 for {service}");
        }
    }

    #[test]
    fn fast_misses_non_standard_slice_size_when_slice_zero_evicted() {
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let three_mib = 3 * one_mib;
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let url = "/channels/public/bundles/NONSTD.bundle";
        let base = cache_utils::object_key_base("riot", url).unwrap();
        // Slice 10 cached under a 3 MiB slice size (not in standard slice_sizes), slice 0 evicted.
        let start = 10 * three_mib;
        let end = start + three_mib - 1;
        write_keyed_cache_file(&root, &format!("{base}bytes={start}-{end}"));

        let urls = HashMap::from([(("riot".to_string(), url.to_string()), 0_i64)]);
        let logged_ranges = HashMap::from([(url.to_string(), vec![format!("bytes={start}-{end}")])]);

        let fast = collect_cache_digests(
            &root,
            &urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            slice_reach(
                RemovalMode::Fast,
                &logged_ranges,
                "test.cache.sweeping",
                true,
                None,
            ),
            None,
            &|_, _| {},
        )
        .unwrap();
        assert_eq!(fast.files.len(), 0);

        let thorough = collect_cache_digests(
            &root,
            &urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            slice_reach(
                RemovalMode::Thorough,
                &logged_ranges,
                "test.cache.sweeping",
                false,
                None,
            ),
            None,
            &|_, _| {},
        )
        .unwrap();
        assert_eq!(thorough.files.len(), 1);
    }

    #[test]
    fn fast_and_thorough_miss_file_when_stored_key_host_differs_from_logged_service() {
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let url = "/depot/300/chunk/mismatched";
        // Stored on disk under a different host/service prefix than the logged service ("steam").
        write_keyed_cache_file(&root, &format!("otherhost{url}bytes=0-{}", one_mib - 1));

        let urls = HashMap::from([(("steam".to_string(), url.to_string()), 0_i64)]);
        let logged_ranges = HashMap::from([(url.to_string(), vec![format!("bytes=0-{}", one_mib - 1)])]);

        let fast = collect_cache_digests(
            &root,
            &urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            slice_reach(
                RemovalMode::Fast,
                &logged_ranges,
                "test.cache.sweeping",
                true,
                None,
            ),
            None,
            &|_, _| {},
        )
        .unwrap();
        assert_eq!(fast.files.len(), 0);

        let thorough = collect_cache_digests(
            &root,
            &urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            slice_reach(
                RemovalMode::Thorough,
                &logged_ranges,
                "test.cache.sweeping",
                true,
                None,
            ),
            None,
            &|_, _| {},
        )
        .unwrap();
        assert_eq!(thorough.files.len(), 0);
    }

    #[test]
    fn key_index_reused_across_three_targets_and_mixed_selection() {
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let index_path = temp.path().join("cache-key-index-abc.txt");
        let old_time = std::time::SystemTime::now() - std::time::Duration::from_secs(60);

        // Mixed selection on one datasource: Target 1 = Steam, Target 2 = Blizzard, Target 3 = Riot.
        let targets = [
            ("steam", "/depot/1/chunk/target1"),
            ("blizzard", "/tpr/osi/data/aa/bb/target2"),
            ("riot", "/channels/public/bundles/TARGET3.bundle"),
        ];
        let mut all_digests = Vec::new();
        for (service, url) in targets {
            let base = cache_utils::object_key_base(service, url).unwrap();
            let d0 = write_keyed_cache_file(&root, &slice_key(&base, 0));
            let d12 = write_keyed_cache_file(&root, &slice_key(&base, 12));
            all_digests.push(d0);
            all_digests.push(d12);
        }
        for d in &all_digests {
            set_file_modified(&cache_utils::cache_path_for_digest(&root, *d), old_time);
        }

        let empty_ranges = HashMap::new();
        let key_index = Some((index_path.as_path(), "default"));

        // Target 1 (Steam): walks the whole cache (6 files) and writes the key index.
        let t1_max = std::sync::atomic::AtomicUsize::new(0);
        let t1_urls = HashMap::from([((targets[0].0.to_string(), targets[0].1.to_string()), 0_i64)]);
        let t1 = collect_cache_digests(
            &root,
            &t1_urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            slice_reach(RemovalMode::Thorough, &empty_ranges, "test.sweep", true, key_index),
            None,
            &|_, sweep| {
                t1_max.fetch_max(sweep.files_checked, std::sync::atomic::Ordering::Relaxed);
            },
        )
        .unwrap();
        assert_eq!(t1.files.len(), 2);
        assert_eq!(t1_max.load(std::sync::atomic::Ordering::Relaxed), 6);
        assert!(index_path.exists());

        // Target 2 (Blizzard): reuses the index written by Steam; zero header reads in follow-up sweep.
        let t2_max = std::sync::atomic::AtomicUsize::new(0);
        let t2_urls = HashMap::from([((targets[1].0.to_string(), targets[1].1.to_string()), 0_i64)]);
        let t2 = collect_cache_digests(
            &root,
            &t2_urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            slice_reach(RemovalMode::Thorough, &empty_ranges, "test.sweep", true, key_index),
            None,
            &|_, sweep| {
                t2_max.fetch_max(sweep.files_checked, std::sync::atomic::Ordering::Relaxed);
            },
        )
        .unwrap();
        assert_eq!(t2.files.len(), 2);
        assert_eq!(t2_max.load(std::sync::atomic::Ordering::Relaxed), 0);

        // Write one fresh slice for Target 3 after the first walk.
        let riot_base = cache_utils::object_key_base(targets[2].0, targets[2].1).unwrap();
        write_keyed_cache_file(&root, &slice_key(&riot_base, 20));

        // Target 3 (Riot): reuses the index and reads only the 1 file newer than the walk.
        let t3_max = std::sync::atomic::AtomicUsize::new(0);
        let t3_urls = HashMap::from([((targets[2].0.to_string(), targets[2].1.to_string()), 0_i64)]);
        let t3 = collect_cache_digests(
            &root,
            &t3_urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            slice_reach(RemovalMode::Thorough, &empty_ranges, "test.sweep", true, key_index),
            None,
            &|_, sweep| {
                t3_max.fetch_max(sweep.files_checked, std::sync::atomic::Ordering::Relaxed);
            },
        )
        .unwrap();
        assert_eq!(t3.files.len(), 3);
        assert_eq!(t3_max.load(std::sync::atomic::Ordering::Relaxed), 1);
    }

    #[test]
    fn key_index_skips_rewritten_foreign_key_and_finds_late_nginx_file() {
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let index_path = temp.path().join("cache-key-index.txt");
        let old_time = std::time::SystemTime::now() - std::time::Duration::from_secs(60);

        let t1_url = "/depot/1/chunk/first";
        let t2_url = "/channels/public/bundles/SECOND.bundle";
        let t1_base = cache_utils::object_key_base("steam", t1_url).unwrap();
        let t2_base = cache_utils::object_key_base("riot", t2_url).unwrap();

        let t1_d12 = write_keyed_cache_file(&root, &slice_key(&t1_base, 12));
        let t2_d12 = write_keyed_cache_file(&root, &slice_key(&t2_base, 12));
        set_file_modified(&cache_utils::cache_path_for_digest(&root, t1_d12), old_time);
        set_file_modified(&cache_utils::cache_path_for_digest(&root, t2_d12), old_time);

        let empty_ranges = HashMap::new();
        let key_index = Some((index_path.as_path(), "default"));
        let t1_urls = HashMap::from([(("steam".to_string(), t1_url.to_string()), 0_i64)]);
        collect_cache_digests(
            &root,
            &t1_urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            slice_reach(RemovalMode::Thorough, &empty_ranges, "test.sweep", true, key_index),
            None,
            &|_, _| {},
        )
        .unwrap();
        assert!(index_path.exists());

        // Overwrite t2_d12 on disk so it now holds another object's KEY header.
        let rewritten_path = cache_utils::cache_path_for_digest(&root, t2_d12);
        fs::write(&rewritten_path, "KEY: other/object/differentbytes=0-1048575\nbody").unwrap();

        // Also write a brand-new slice for target 2 after the index walk.
        let late_d20 = write_keyed_cache_file(&root, &slice_key(&t2_base, 20));
        let late_path = cache_utils::cache_path_for_digest(&root, late_d20);

        let t2_urls = HashMap::from([(("riot".to_string(), t2_url.to_string()), 0_i64)]);
        let outcome = remove_cache_files(
            &root,
            &t2_urls,
            &temp.path().join("progress.json"),
            &ProgressReporter::new(false),
            &TEST_STAGE_KEYS,
            ProgressCadence::OnPercentAdvance,
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            slice_reach(RemovalMode::Thorough, &empty_ranges, "test.sweep", true, key_index),
            None,
        )
        .unwrap();

        assert!(rewritten_path.exists(), "file rewritten with another object's key must never be deleted");
        assert!(!late_path.exists(), "file written by nginx after the walk must be found and deleted");
        assert_eq!(outcome.deleted_files, 1);
    }

    #[test]
    fn key_index_followup_sweep_finds_file_written_in_walk_first_second() {
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let index_path = temp.path().join("cache-key-index.txt");
        let url = "/channels/public/bundles/MARGIN.bundle";
        let base = cache_utils::object_key_base("riot", url).unwrap();

        let now_secs = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_secs();
        let walk_started = now_secs - 5;

        // Omitted from the index: one file written in the walk's first second (within the 2 s margin),
        // and one older file outside the 2 s margin.
        let in_margin = write_keyed_cache_file(&root, &slice_key(&base, 12));
        let outside_margin = write_keyed_cache_file(&root, &slice_key(&base, 15));
        set_file_modified(
            &cache_utils::cache_path_for_digest(&root, in_margin),
            std::time::UNIX_EPOCH + std::time::Duration::from_secs(walk_started - 1),
        );
        set_file_modified(
            &cache_utils::cache_path_for_digest(&root, outside_margin),
            std::time::UNIX_EPOCH + std::time::Duration::from_secs(walk_started - 30),
        );

        write_key_index_fixture(
            &index_path,
            "default",
            &root,
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            walk_started,
            now_secs + 3600,
            &[],
            true,
        );

        let urls = HashMap::from([(("riot".to_string(), url.to_string()), 0_i64)]);
        let empty_ranges = HashMap::new();
        let collected = collect_cache_digests(
            &root,
            &urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            slice_reach(
                RemovalMode::Thorough,
                &empty_ranges,
                "test.sweep",
                true,
                Some((index_path.as_path(), "default")),
            ),
            None,
            &|_, _| {},
        )
        .unwrap();

        let found: HashSet<u128> = collected.files.iter().map(|(d, _, _)| *d).collect();
        assert!(found.contains(&in_margin), "file within the 2 s margin must be found");
        assert!(!found.contains(&outside_margin), "older omitted file stays skipped when index is valid");
    }

    #[test]
    fn key_index_expired_is_ignored_and_rewritten() {
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let index_path = temp.path().join("cache-key-index.txt");
        let url = "/channels/public/bundles/EXPIRED.bundle";
        let base = cache_utils::object_key_base("riot", url).unwrap();
        let stranded = write_keyed_cache_file(&root, &slice_key(&base, 12));
        set_file_modified(
            &cache_utils::cache_path_for_digest(&root, stranded),
            std::time::SystemTime::now() - std::time::Duration::from_secs(60),
        );

        // Expired index missing the stranded file.
        write_key_index_fixture(
            &index_path,
            "default",
            &root,
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            100,
            1000,
            &[],
            true,
        );

        let urls = HashMap::from([(("riot".to_string(), url.to_string()), 0_i64)]);
        let empty_ranges = HashMap::new();
        let collected = collect_cache_digests(
            &root,
            &urls,
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            slice_reach(
                RemovalMode::Thorough,
                &empty_ranges,
                "test.sweep",
                true,
                Some((index_path.as_path(), "default")),
            ),
            None,
            &|_, _| {},
        )
        .unwrap();

        assert_eq!(collected.files.len(), 1);
        let rewritten = fs::read_to_string(&index_path).unwrap();
        assert_eq!(rewritten.lines().last(), Some("end"));
        let expires_line = rewritten
            .lines()
            .find_map(|l| l.strip_prefix("expires_at_secs="))
            .unwrap()
            .parse::<u64>()
            .unwrap();
        let now_secs = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_secs();
        assert!(expires_line > now_secs);
        assert!(rewritten.contains(&format!("{stranded:032x}")));
    }

    #[test]
    fn key_index_truncated_without_end_marker_is_ignored_and_rewritten() {
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let index_path = temp.path().join("cache-key-index.txt");
        let url = "/channels/public/bundles/TRUNCATED.bundle";
        let base = cache_utils::object_key_base("riot", url).unwrap();
        let d12 = write_keyed_cache_file(&root, &slice_key(&base, 12));
        let d15 = write_keyed_cache_file(&root, &slice_key(&base, 15));
        let old_time = std::time::SystemTime::now() - std::time::Duration::from_secs(60);
        set_file_modified(&cache_utils::cache_path_for_digest(&root, d12), old_time);
        set_file_modified(&cache_utils::cache_path_for_digest(&root, d15), old_time);

        let now_secs = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_secs();
        // Cut off after the first entry with no `end` line (missing d15).
        write_key_index_fixture(
            &index_path,
            "default",
            &root,
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            now_secs,
            now_secs + 3600,
            &[(d12, cache_utils::calculate_md5_digest(&base), "riot")],
            false,
        );

        let urls = HashMap::from([(("riot".to_string(), url.to_string()), 0_i64)]);
        let empty_ranges = HashMap::new();
        let reporter = ProgressReporter::new(false);
        let progress_path = temp.path().join("progress.json");
        let counted = count_cache_files(
            &root,
            &urls,
            &temp.path().join("count.json"),
            "Truncated",
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            slice_reach(
                RemovalMode::Thorough,
                &empty_ranges,
                "test.sweep",
                true,
                Some((index_path.as_path(), "default")),
            ),
            &CollectionProgress {
                progress_path: &progress_path,
                reporter: &reporter,
                stage_key: "test.count",
            },
        )
        .unwrap();

        assert_eq!(counted, 2);
        let rewritten = fs::read_to_string(&index_path).unwrap();
        assert_eq!(rewritten.lines().last(), Some("end"));
        assert!(rewritten.contains(&format!("{d12:032x}")));
        assert!(rewritten.contains(&format!("{d15:032x}")));
    }

    #[test]
    fn key_index_count_dedupes_new_and_touched_files_matching_fresh_walk() {
        let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let index_path = temp.path().join("cache-key-index.txt");
        let url = "/channels/public/bundles/DEDUPE.bundle";
        let base = cache_utils::object_key_base("riot", url).unwrap();
        let base_digest = cache_utils::calculate_md5_digest(&base);

        let now_secs = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_secs();
        let walk_started = now_secs - 2;

        // d12: present in index with mtime == walk_started (written during walk).
        // d13: present in index and touched after walk (mtime == now).
        // d14: written after walk (not in index, mtime == now).
        let d12 = write_keyed_cache_file(&root, &slice_key(&base, 12));
        let d13 = write_keyed_cache_file(&root, &slice_key(&base, 13));
        let d14 = write_keyed_cache_file(&root, &slice_key(&base, 14));
        set_file_modified(
            &cache_utils::cache_path_for_digest(&root, d12),
            std::time::UNIX_EPOCH + std::time::Duration::from_secs(walk_started),
        );
        set_file_modified(
            &cache_utils::cache_path_for_digest(&root, d13),
            std::time::SystemTime::now(),
        );
        set_file_modified(
            &cache_utils::cache_path_for_digest(&root, d14),
            std::time::SystemTime::now(),
        );

        write_key_index_fixture(
            &index_path,
            "default",
            &root,
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            walk_started,
            now_secs + 3600,
            &[(d12, base_digest, "riot"), (d13, base_digest, "riot")],
            true,
        );

        let urls = HashMap::from([(("riot".to_string(), url.to_string()), 0_i64)]);
        let empty_ranges = HashMap::new();
        let reporter = ProgressReporter::new(false);
        let progress_path = temp.path().join("progress.json");
        let indexed_json = temp.path().join("count-indexed.json");
        let fresh_json = temp.path().join("count-fresh.json");

        let indexed_count = count_cache_files(
            &root,
            &urls,
            &indexed_json,
            "Dedupe",
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            slice_reach(
                RemovalMode::Thorough,
                &empty_ranges,
                "test.sweep",
                true,
                Some((index_path.as_path(), "default")),
            ),
            &CollectionProgress {
                progress_path: &progress_path,
                reporter: &reporter,
                stage_key: "test.count",
            },
        )
        .unwrap();

        let fresh_count = count_cache_files(
            &root,
            &urls,
            &fresh_json,
            "Dedupe",
            cache_utils::CacheKeyScheme::Monolithic,
            &[one_mib],
            slice_reach(
                RemovalMode::Thorough,
                &empty_ranges,
                "test.sweep",
                true,
                None,
            ),
            &CollectionProgress {
                progress_path: &progress_path,
                reporter: &reporter,
                stage_key: "test.count",
            },
        )
        .unwrap();

        let indexed_report: serde_json::Value =
            serde_json::from_slice(&fs::read(&indexed_json).unwrap()).unwrap();
        let fresh_report: serde_json::Value =
            serde_json::from_slice(&fs::read(&fresh_json).unwrap()).unwrap();
        assert_eq!(indexed_count, 3);
        assert_eq!(indexed_count, fresh_count);
        assert_eq!(indexed_report["bytes_found"], fresh_report["bytes_found"]);
    }

    #[test]
    fn key_index_canceled_walk_writes_no_index_file() {
        use std::io::Write;
        use std::process::{Command, Stdio};

        if std::env::var_os("LANCACHE_TEST_CANCELED_INDEX_CHILD").is_some() {
            cancel::install();
            for _ in 0..200 {
                if cancel::is_canceled() {
                    break;
                }
                std::thread::sleep(std::time::Duration::from_millis(5));
            }
            assert!(cancel::is_canceled(), "child did not observe CANCEL on stdin");

            let one_mib = cache_utils::DEFAULT_SLICE_SIZE;
            let temp = tempfile::tempdir().unwrap();
            let root = temp.path().join("cache");
            let index_path = temp.path().join("cache-key-index.txt");
            let url = "/channels/public/bundles/CANCELED.bundle";
            let base = cache_utils::object_key_base("riot", url).unwrap();
            write_keyed_cache_file(&root, &slice_key(&base, 12));

            let urls = HashMap::from([(("riot".to_string(), url.to_string()), 0_i64)]);
            let empty_ranges = HashMap::new();
            collect_cache_digests(
                &root,
                &urls,
                cache_utils::CacheKeyScheme::Monolithic,
                &[one_mib],
                slice_reach(
                    RemovalMode::Thorough,
                    &empty_ranges,
                    "test.sweep",
                    true,
                    Some((index_path.as_path(), "default")),
                ),
                None,
                &|_, _| {},
            )
            .unwrap();
            assert!(!index_path.exists(), "canceled walk must not write a key index file");
            return;
        }

        let exe = std::env::current_exe().unwrap();
        let mut child = Command::new(exe)
            .args([
                "--exact",
                "removal_core::tests::key_index_canceled_walk_writes_no_index_file",
                "--nocapture",
            ])
            .env("LANCACHE_TEST_CANCELED_INDEX_CHILD", "1")
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .spawn()
            .unwrap();
        child.stdin.as_mut().unwrap().write_all(b"CANCEL\n").unwrap();
        drop(child.stdin.take());
        let output = child.wait_with_output().unwrap();
        assert!(
            output.status.success(),
            "canceled walk child test failed:\nstdout:\n{}\nstderr:\n{}",
            String::from_utf8_lossy(&output.stdout),
            String::from_utf8_lossy(&output.stderr)
        );
    }
}
