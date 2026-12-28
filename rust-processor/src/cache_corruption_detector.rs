// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

use crate::cache_utils::{self, CacheSliceKind, ObservedByteRange};
use crate::log_layout::{kind_for_stem, logical_stem, open_log_sources, SourceKind};
use crate::log_reader::{is_permission_error, LogFileReader};
use crate::parser::{parse_log_line, LogParser};
use crate::parser_http_detailed::HttpDetailedParser;
use crate::progress_utils;
use crate::service_utils;
use anyhow::{bail, Context, Result};
use chrono::{DateTime, Duration, NaiveDateTime, SecondsFormat, Utc};
use serde::{Deserialize, Serialize};
use std::cmp::Ordering;
use std::collections::{BTreeMap, HashMap, VecDeque};
use std::path::{Component, Path, PathBuf};
use std::sync::Arc;

pub const CORRUPTION_CONTRACT_VERSION: u32 = 4;
pub const DEFAULT_LOOKBACK_DAYS: u32 = 30;
pub const MIN_LOOKBACK_DAYS: u32 = 1;
pub const MAX_LOOKBACK_DAYS: u32 = 365;
const EVIDENCE_WINDOW_SECONDS: i64 = 60;

#[derive(Default)]
struct StringInterner {
    ids: HashMap<Arc<str>, u32>,
    values: Vec<Arc<str>>,
}

impl StringInterner {
    fn intern(&mut self, value: &str) -> Result<u32> {
        if let Some(&id) = self.ids.get(value) {
            return Ok(id);
        }
        let id = u32::try_from(self.values.len())
            .context("too many unique strings while scanning corruption evidence")?;
        let value: Arc<str> = Arc::from(value);
        self.values.push(value.clone());
        self.ids.insert(value, id);
        Ok(id)
    }

    fn get(&self, id: u32) -> Result<&str> {
        self.values
            .get(id as usize)
            .map(AsRef::as_ref)
            .context("corruption evidence referenced an unknown interned string")
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct CandidateObservation {
    pub timestamp: String,
    pub client_ip: String,
    pub raw_url: String,
    pub method: String,
    pub http_status: i32,
    pub bytes_served: i64,
    pub cache_status: String,
    pub raw_range: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct CorruptionCandidate {
    pub candidate_id: String,
    pub service: String,
    pub exact_paths: Vec<String>,
    pub evidence: CorruptionEvidence,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum DetectionMethod {
    RepeatedMiss,
    Structural,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct CorruptionSettings {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub threshold: Option<usize>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub lookback_days: Option<u32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub min_stable_age_seconds: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub max_prefix_bytes: Option<u64>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum StructuralIssue {
    EmptyCacheFile,
    TruncatedCacheHeader,
    MalformedCacheHeader,
    InvalidPayloadOffset,
    TruncatedBeforePayload,
    CacheKeyPathMismatch,
    PayloadLengthMismatch,
    ContentRangeLengthMismatch,
    ContentLengthRangeConflict,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct FileFingerprint {
    pub dev: u64,
    pub ino: u64,
    pub len: u64,
    pub mtime_ns: i64,
    pub ctime_ns: i64,
}

impl FileFingerprint {
    /// Whether both fingerprints describe the same file on disk.
    ///
    /// `dev` is deliberately left out. NFS and SMB clients are handed a fresh anonymous
    /// device number at every mount, so comparing it would call the same unchanged file
    /// different after any remount or host reboot. The remaining fields already answer the
    /// question: a stale match would need the same inode number, the same length, and the
    /// same mtime and ctime down to the nanosecond.
    pub fn same_file(&self, other: &Self) -> bool {
        self.ino == other.ino
            && self.len == other.len
            && self.mtime_ns == other.mtime_ns
            && self.ctime_ns == other.ctime_ns
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct StructuralEvidence {
    pub issues: Vec<StructuralIssue>,
    pub cache_key_encoding: String,
    pub cache_key: String,
    pub cache_key_md5: String,
    pub cache_version: u32,
    pub http_status: Option<u16>,
    pub header_start: Option<u16>,
    pub body_start: Option<u16>,
    pub file_length: u64,
    pub actual_payload_length: Option<u64>,
    pub expected_payload_length: Option<u64>,
    pub content_length: Option<u64>,
    pub content_range: Option<String>,
    pub fingerprint: FileFingerprint,
    pub detected_at_utc: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "snake_case", deny_unknown_fields)]
pub enum CorruptionEvidence {
    RepeatedMiss {
        raw_url: String,
        normalized_uri: String,
        observed_range: ObservedByteRange,
        cache_slice: CacheSliceKind,
        evidence_count: usize,
        first_seen: String,
        last_seen: String,
        observations: Vec<CandidateObservation>,
    },
    Structural {
        #[serde(flatten)]
        structural: StructuralEvidence,
    },
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct StructuralCoverage {
    pub files_seen: usize,
    pub files_checked: usize,
    pub consistent: usize,
    pub bytes_read: u64,
    pub sparse_files: usize,
    pub skipped_by_reason: BTreeMap<String, usize>,
    pub io_errors: usize,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct CorruptionReport {
    pub contract_version: u32,
    pub canceled: bool,
    pub detection_method: DetectionMethod,
    pub scan_started_utc: String,
    pub settings: CorruptionSettings,
    pub service_counts: BTreeMap<String, usize>,
    pub detection_counts: BTreeMap<String, usize>,
    pub total: usize,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub coverage: Option<StructuralCoverage>,
    pub candidates: Vec<CorruptionCandidate>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CorruptionDetectionProgress {
    pub status: String,
    pub message: String,
    pub files_processed: usize,
    pub total_files: usize,
    pub percent_complete: f64,
    pub current_file: Option<String>,
    pub timestamp: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Hash)]
struct EvidenceKey {
    service_id: u32,
    cache_identity_id: u32,
    cache_slice: CacheSliceKind,
}

#[derive(Debug, Clone)]
struct InternalObservation {
    timestamp: NaiveDateTime,
    client_id: u32,
    raw_url_id: u32,
    http_status: i32,
    bytes_served: i64,
    raw_range_id: Option<u32>,
    observed_range: ObservedByteRange,
}

#[derive(Debug, Default)]
struct EvidenceAccumulator {
    window: VecDeque<InternalObservation>,
    winning: Option<Vec<InternalObservation>>,
}

#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
struct RepeatedMissCoverage {
    malformed_lines: usize,
    unsupported_ranges: usize,
    unreadable_log_files: usize,
    qualified_without_safe_file: usize,
}

impl RepeatedMissCoverage {
    fn has_gaps(self) -> bool {
        self.malformed_lines > 0
            || self.unsupported_ranges > 0
            || self.unreadable_log_files > 0
            || self.qualified_without_safe_file > 0
    }

    fn warning_line(self) -> String {
        format!(
            "WARNING: repeated-MISS scan coverage gaps: malformed_lines={} unsupported_ranges={} unreadable_log_files={} qualified_without_safe_file={}",
            self.malformed_lines,
            self.unsupported_ranges,
            self.unreadable_log_files,
            self.qualified_without_safe_file,
        )
    }
}

impl EvidenceAccumulator {
    fn record(&mut self, observation: InternalObservation, threshold: usize) {
        if self.winning.is_some() {
            return;
        }
        if self
            .window
            .back()
            .is_some_and(|last| observation.timestamp < last.timestamp)
        {
            return;
        }
        while self.window.front().is_some_and(|first| {
            observation
                .timestamp
                .signed_duration_since(first.timestamp)
                .num_seconds()
                > EVIDENCE_WINDOW_SECONDS
        }) {
            self.window.pop_front();
        }
        self.window.push_back(observation);
        if self.window.len() >= threshold {
            self.winning = Some(self.window.iter().take(threshold).cloned().collect());
            self.window.clear();
        }
    }
}

pub struct CorruptionDetector {
    miss_threshold: usize,
    cache_dir: PathBuf,
    lookback_days: u32,
    scan_started_utc: DateTime<Utc>,
    key_scheme: cache_utils::CacheKeyScheme,
    slice_sizes: Vec<u64>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RepeatedMissCachePath {
    pub cache_slice: CacheSliceKind,
    pub path: PathBuf,
    /// Present only for bare-metal paths, whose literal key must be verified before unlinking.
    pub expected_key: Option<String>,
}

/// Slack when comparing a repeated-MISS window against a cache file's mtime, covering
/// one-second log resolution and filesystem timestamp rounding.
const FILL_WINDOW_TOLERANCE_SECONDS: i64 = 5;

/// Whether a qualified repeated-MISS window is corruption evidence for the file it maps to.
/// Misses logged while nginx is still filling the file prove nothing about the finished
/// object: a bare-metal whole-object key sees one ranged download log several MISSes for
/// the same key, and a per-slice key sees the same client retry a slow slice once
/// `proxy_cache_lock_age` expires and each retry is proxied upstream uncached. Only a window
/// that STARTS after the file was written is evidence nginx cannot serve what it stored.
pub(crate) fn repeated_miss_window_is_corruption_evidence(
    first_observation: NaiveDateTime,
    file_mtime: NaiveDateTime,
) -> bool {
    first_observation > file_mtime + Duration::seconds(FILL_WINDOW_TOLERANCE_SECONDS)
}

fn cache_path_for_key(cache_dir: &Path, key: &str) -> PathBuf {
    let hash = cache_utils::calculate_md5(key);
    let len = hash.len();
    if len < 4 {
        return cache_dir.join(hash);
    }
    cache_dir
        .join(&hash[len - 2..])
        .join(&hash[len - 4..len - 2])
        .join(hash)
}

/// Maps one repeated-MISS physical-slice identity to the configured cache recipe.
/// The raw log URL is normalized exactly as ingestion normalizes it before it is passed
/// to the bare-metal helper; this preserves query strings for `$request_uri` vhosts.
/// The slice size of one repeated-MISS URL's cache files: [`cache_utils::resolve_slice_size`]
/// over `slice_sizes`, probing the first slice's path under `key_scheme`. A file whose presence
/// cannot be checked is an error.
pub fn url_slice_size(
    cache_dir: &Path,
    service: &str,
    raw_url: &str,
    key_scheme: cache_utils::CacheKeyScheme,
    slice_sizes: &[u64],
) -> std::io::Result<u64> {
    let (size, _) = cache_utils::resolve_slice_size(slice_sizes, |size| {
        let first_slice = CacheSliceKind::Ranged {
            start: 0,
            end: size - 1,
        };
        for candidate in
            repeated_miss_cache_paths(cache_dir, service, raw_url, &first_slice, key_scheme)
        {
            if cache_utils::cache_file_presence(cache_dir, &candidate.path)? {
                return Ok(true);
            }
        }
        Ok::<bool, std::io::Error>(false)
    })?;
    Ok(size)
}

pub fn repeated_miss_cache_paths(
    cache_dir: &Path,
    service: &str,
    raw_url: &str,
    cache_slice: &CacheSliceKind,
    key_scheme: cache_utils::CacheKeyScheme,
) -> Vec<RepeatedMissCachePath> {
    if key_scheme == cache_utils::CacheKeyScheme::BareMetal {
        let persisted_url = LogParser::normalize_url(service, raw_url);
        let Some(base_key) = cache_utils::bare_metal_object_key_base(service, &persisted_url)
        else {
            return Vec::new();
        };
        let cache_slice = if cache_utils::bare_metal_service_slices(service) {
            cache_slice.clone()
        } else {
            CacheSliceKind::Noslice
        };
        let expected_key = match &cache_slice {
            CacheSliceKind::Ranged { start, end }
                if cache_utils::bare_metal_service_slices(service) =>
            {
                format!("{base_key}bytes={start}-{end}")
            }
            // Bare-metal has no `::noslice` key. Unsliced requests, and every request
            // for a non-sliced vhost, resolve to the one whole-object cache key.
            _ => base_key,
        };
        return vec![RepeatedMissCachePath {
            cache_slice,
            path: cache_path_for_key(cache_dir, &expected_key),
            expected_key: Some(expected_key),
        }];
    }

    match cache_slice {
        CacheSliceKind::NoRange => vec![
            RepeatedMissCachePath {
                cache_slice: CacheSliceKind::NoRange,
                path: cache_utils::calculate_cache_path_no_range(cache_dir, service, raw_url),
                expected_key: None,
            },
            RepeatedMissCachePath {
                cache_slice: CacheSliceKind::Noslice,
                path: cache_utils::calculate_cache_path_noslice(cache_dir, service, raw_url),
                expected_key: None,
            },
        ],
        CacheSliceKind::Noslice => vec![RepeatedMissCachePath {
            cache_slice: CacheSliceKind::Noslice,
            path: cache_utils::calculate_cache_path_noslice(cache_dir, service, raw_url),
            expected_key: None,
        }],
        CacheSliceKind::Ranged { start, end } => vec![RepeatedMissCachePath {
            cache_slice: cache_slice.clone(),
            path: cache_utils::calculate_cache_path(cache_dir, service, raw_url, *start, *end),
            expected_key: None,
        }],
    }
}

impl CorruptionDetector {
    pub fn new<P: AsRef<Path>>(
        cache_dir: P,
        miss_threshold: usize,
        lookback_days: u32,
        scan_started_utc: DateTime<Utc>,
        slice_sizes: Vec<u64>,
    ) -> Self {
        Self {
            miss_threshold,
            cache_dir: cache_dir.as_ref().to_path_buf(),
            lookback_days,
            scan_started_utc,
            key_scheme: cache_utils::active_key_scheme(),
            slice_sizes,
        }
    }

    #[cfg(test)]
    fn with_key_scheme(mut self, key_scheme: cache_utils::CacheKeyScheme) -> Self {
        self.key_scheme = key_scheme;
        self
    }

    pub fn generate_report<P: AsRef<Path>>(
        &self,
        log_dir: P,
        timezone: chrono_tz::Tz,
        progress_path: Option<&Path>,
    ) -> Result<CorruptionReport> {
        let cache_dir = self.cache_dir.clone();
        let canonical_root = canonical_cache_root(&cache_dir);
        self.generate_report_with_path_inspector(log_dir, timezone, progress_path, move |path| {
            mapped_path_is_safe_regular(&cache_dir, canonical_root.as_deref(), path)
        })
    }

    fn generate_report_with_path_inspector<P, F>(
        &self,
        log_dir: P,
        timezone: chrono_tz::Tz,
        progress_path: Option<&Path>,
        mut path_is_safe_regular: F,
    ) -> Result<CorruptionReport>
    where
        P: AsRef<Path>,
        F: FnMut(&Path) -> bool,
    {
        if !matches!(self.miss_threshold, 3 | 5 | 10) {
            bail!(
                "corruption threshold must be one of 3, 5, or 10 (received {})",
                self.miss_threshold
            );
        }
        if !(MIN_LOOKBACK_DAYS..=MAX_LOOKBACK_DAYS).contains(&self.lookback_days) {
            bail!(
                "corruption lookback days must be between {} and {} (received {})",
                MIN_LOOKBACK_DAYS,
                MAX_LOOKBACK_DAYS,
                self.lookback_days
            );
        }
        let scan_started_naive = self.scan_started_utc.naive_utc();
        let cutoff = scan_started_naive
            .checked_sub_signed(Duration::days(i64::from(self.lookback_days)))
            .context("corruption lookback cutoff is outside the supported timestamp range")?;

        let log_dir = log_dir.as_ref();
        let (source_set, listed_files) = open_log_sources(log_dir)?;
        let mut status_refused_files = 0usize;
        for (path, error) in &source_set.unreadable {
            if path
                .file_name()
                .and_then(|name| name.to_str())
                .and_then(logical_stem)
                .is_none_or(|stem| kind_for_stem(&stem) != SourceKind::Fallback)
            {
                eprintln!(
                    "WARNING: Skipping unreadable log file {}: {}",
                    path.display(),
                    error
                );
                status_refused_files = status_refused_files.saturating_add(1);
            }
        }
        let log_files: Vec<_> = source_set
            .sources
            .into_iter()
            .zip(listed_files)
            .filter(|(source, _)| source.kind != SourceKind::Fallback)
            .flat_map(|(source, listed)| {
                let source_kind = source.kind;
                source
                    .files
                    .into_iter()
                    .zip(listed)
                    .map(move |(file, listed)| (file, listed.opened, source_kind.clone()))
            })
            .collect();
        let total_files = log_files.len();
        if log_files.is_empty() {
            bail!(
                "repeated-MISS scan incomplete: no access log files were found in {}",
                log_dir.display()
            );
        }

        eprintln!("Scanning {total_files} log files for repeated MISS evidence...");
        if let Some(progress_file) = progress_path {
            self.write_detection_progress(
                progress_file,
                "scanning",
                &format!("Scanning {total_files} log files for corruption evidence..."),
                0,
                total_files,
                0.0,
                None,
            )?;
        }

        let cachelog = LogParser::new(timezone);
        let detailed = HttpDetailedParser::new(timezone);
        let mut interner = StringInterner::default();
        let mut trackers: HashMap<EvidenceKey, EvidenceAccumulator> = HashMap::new();
        // One URL has many MISS lines, so its slice size is read from disk once per scan.
        let mut url_slice_sizes: HashMap<(String, String), u64> = HashMap::new();
        let mut eligible_entries = 0usize;
        let mut coverage = RepeatedMissCoverage {
            unreadable_log_files: status_refused_files,
            ..RepeatedMissCoverage::default()
        };
        let mut refused_open_files = 0usize;

        for (file_index, (log_file, opened, source_kind)) in log_files.into_iter().enumerate() {
            let file_name = log_file
                .path
                .file_name()
                .map(|name| name.to_string_lossy().to_string())
                .unwrap_or_else(|| "unknown".to_string());
            let file_size = std::fs::metadata(&log_file.path)
                .map(|metadata| metadata.len())
                .unwrap_or(0);
            if let Some(progress_file) = progress_path {
                self.write_detection_progress(
                    progress_file,
                    "scanning",
                    &format!("Scanning file {}/{}...", file_index + 1, total_files),
                    file_index,
                    total_files,
                    (file_index as f64 / total_files as f64) * 90.0,
                    Some(file_name.clone()),
                )?;
            }

            let mut reader = match opened
                .and_then(|file| LogFileReader::build(&log_file.path, Box::new(file)))
            {
                Ok(reader) => reader,
                Err(error) => {
                    eprintln!(
                        "WARNING: Skipping unreadable log file {}: {}",
                        log_file.path.display(),
                        error
                    );
                    if is_permission_error(&error) {
                        refused_open_files = refused_open_files.saturating_add(1);
                    }
                    coverage.unreadable_log_files = coverage.unreadable_log_files.saturating_add(1);
                    continue;
                }
            };
            let mut line = String::new();
            let mut bytes_read_total = 0u64;
            let mut last_file_percent = 0.0f64;
            loop {
                line.clear();
                let bytes_read = match reader.read_line(&mut line) {
                    Ok(bytes_read) => bytes_read,
                    Err(error) => {
                        eprintln!(
                            "WARNING: Stopping at unreadable data in {}: {}",
                            log_file.path.display(),
                            error
                        );
                        coverage.unreadable_log_files =
                            coverage.unreadable_log_files.saturating_add(1);
                        break;
                    }
                };
                if bytes_read == 0 {
                    break;
                }
                bytes_read_total += bytes_read as u64;
                if file_size > 0 {
                    let file_percent = bytes_read_total as f64 / file_size as f64 * 100.0;
                    if file_percent - last_file_percent >= 5.0 {
                        last_file_percent = file_percent;
                        if let Some(progress_file) = progress_path {
                            let overall = ((file_index as f64 + file_percent / 100.0)
                                / total_files as f64)
                                * 90.0;
                            let _ = self.write_detection_progress(
                                progress_file,
                                "scanning",
                                &format!("Scanning file {}/{}...", file_index + 1, total_files),
                                file_index,
                                total_files,
                                overall,
                                Some(file_name.clone()),
                            );
                        }
                    }
                }

                let trimmed = line.trim();
                if trimmed.is_empty() || service_utils::is_manager_probe(trimmed) {
                    continue;
                }
                let Some(entry) = parse_log_line(&cachelog, &detailed, trimmed, &source_kind)
                else {
                    // A structurally valid http-detailed line in a hint-less source cannot
                    // produce an attributed entry, but it is not malformed.
                    if !detailed.recognizes(trimmed) {
                        coverage.malformed_lines = coverage.malformed_lines.saturating_add(1);
                    }
                    continue;
                };
                if service_utils::should_skip_url(&entry.url)
                    || entry.method != "GET"
                    || !matches!(entry.status_code, 200 | 206)
                    || entry.cache_status != "MISS"
                    || entry.timestamp < cutoff
                    || entry.timestamp > scan_started_naive
                {
                    continue;
                }
                let service = cache_utils::service_name_lowercase(&entry.service);
                // A range-less or unsupported range maps without a slice size.
                let slice_size = if matches!(
                    cache_utils::parse_http_byte_range(&entry.http_range),
                    Some(ObservedByteRange::Inclusive { .. })
                ) {
                    let normalized_uri = cache_utils::nginx_cache_uri(&entry.raw_url).into_owned();
                    match url_slice_sizes.entry((service.clone(), normalized_uri)) {
                        std::collections::hash_map::Entry::Occupied(known) => *known.get(),
                        std::collections::hash_map::Entry::Vacant(unknown) => {
                            match url_slice_size(
                                &self.cache_dir,
                                &service,
                                &entry.raw_url,
                                self.key_scheme,
                                &self.slice_sizes,
                            ) {
                                Ok(size) => *unknown.insert(size),
                                Err(error) => bail!(
                                    "repeated-MISS scan incomplete: the slice size of the cache files for {} could not be read; no report was produced: {}",
                                    entry.raw_url,
                                    error
                                ),
                            }
                        }
                    }
                } else {
                    cache_utils::DEFAULT_SLICE_SIZE
                };
                let Some(mapping) = cache_utils::physical_slices_for_request(
                    &self.cache_dir,
                    &entry.service,
                    &entry.raw_url,
                    &entry.http_range,
                    slice_size,
                ) else {
                    coverage.unsupported_ranges = coverage.unsupported_ranges.saturating_add(1);
                    continue;
                };

                let service_id = interner.intern(&service)?;
                // Bare-metal Epic/Riot vhosts key on `$request_uri`, so their evidence must
                // also be grouped by the ingestion-normalized URL (query and escaping kept),
                // not nginx's query-free `$uri` form.
                let cache_identity = if self.key_scheme == cache_utils::CacheKeyScheme::BareMetal
                    && cache_utils::bare_metal_service_uses_request_uri(&service)
                {
                    entry.url.as_str()
                } else {
                    mapping.normalized_uri.as_str()
                };
                let cache_identity_id = interner.intern(cache_identity)?;
                let client_id = interner.intern(&entry.client_ip)?;
                let raw_url_id = interner.intern(&entry.raw_url)?;
                let raw_range_id = if entry.http_range.is_empty() {
                    None
                } else {
                    Some(interner.intern(&entry.http_range)?)
                };
                let observation = InternalObservation {
                    timestamp: entry.timestamp,
                    client_id,
                    raw_url_id,
                    http_status: entry.status_code,
                    bytes_served: entry.bytes_served,
                    raw_range_id,
                    observed_range: mapping.observed_range.clone(),
                };
                let slice_kinds: Vec<CacheSliceKind> = if self.key_scheme
                    == cache_utils::CacheKeyScheme::BareMetal
                    && !cache_utils::bare_metal_service_slices(&service)
                {
                    // These vhosts always key one whole object. Record each request exactly
                    // once under that identity even when its Range header spans slices.
                    vec![CacheSliceKind::Noslice]
                } else {
                    match observation.observed_range {
                        ObservedByteRange::NoRange => vec![CacheSliceKind::NoRange],
                        ObservedByteRange::Inclusive { .. } => mapping
                            .slices
                            .iter()
                            .map(|slice| slice.kind.clone())
                            .collect(),
                    }
                };
                for cache_slice in slice_kinds {
                    trackers
                        .entry(EvidenceKey {
                            service_id,
                            cache_identity_id,
                            cache_slice,
                        })
                        .or_default()
                        .record(observation.clone(), self.miss_threshold);
                }
                eligible_entries += 1;
                if eligible_entries.is_multiple_of(500_000) {
                    eprintln!(
                        "  Processed {eligible_entries} eligible entries across {} physical evidence keys",
                        trackers.len()
                    );
                }
            }
        }

        if let Some(progress_file) = progress_path {
            let _ = self.write_detection_progress(
                progress_file,
                "analyzing",
                "Resolving exact corruption candidates...",
                total_files,
                total_files,
                95.0,
                None,
            );
        }

        let mut candidates = Vec::new();
        for (key, accumulator) in trackers {
            let Some(winning) = accumulator.winning else {
                continue;
            };
            let resolved =
                self.build_candidates(&interner, key, winning, &mut path_is_safe_regular)?;
            if resolved.is_empty() {
                coverage.qualified_without_safe_file =
                    coverage.qualified_without_safe_file.saturating_add(1);
            }
            candidates.extend(resolved);
        }
        candidates.sort_by(|left, right| {
            let (left_uri, left_slice) = match &left.evidence {
                CorruptionEvidence::RepeatedMiss {
                    normalized_uri,
                    cache_slice,
                    ..
                } => (normalized_uri, cache_slice),
                CorruptionEvidence::Structural { .. } => unreachable!(),
            };
            let (right_uri, right_slice) = match &right.evidence {
                CorruptionEvidence::RepeatedMiss {
                    normalized_uri,
                    cache_slice,
                    ..
                } => (normalized_uri, cache_slice),
                CorruptionEvidence::Structural { .. } => unreachable!(),
            };
            (&left.service, left_uri, left_slice, &left.candidate_id).cmp(&(
                &right.service,
                right_uri,
                right_slice,
                &right.candidate_id,
            ))
        });

        if coverage.has_gaps() {
            eprintln!("{}", coverage.warning_line());
        }
        let broken_log_files = coverage
            .unreadable_log_files
            .saturating_sub(status_refused_files.saturating_add(refused_open_files));
        if broken_log_files > 0 || refused_open_files == total_files {
            bail!(
                "repeated-MISS scan incomplete: {} log file(s) could not be read; no report was produced",
                coverage.unreadable_log_files
            );
        }

        let report = self.build_report(candidates);
        if let Some(progress_file) = progress_path {
            self.write_detection_progress(
                progress_file,
                "completed",
                &format!("Scan complete. Found {} candidate slices.", report.total),
                total_files,
                total_files,
                100.0,
                None,
            )?;
        }
        Ok(report)
    }

    fn build_candidates<F>(
        &self,
        interner: &StringInterner,
        key: EvidenceKey,
        winning: Vec<InternalObservation>,
        path_is_safe_regular: &mut F,
    ) -> Result<Vec<CorruptionCandidate>>
    where
        F: FnMut(&Path) -> bool,
    {
        let service = interner.get(key.service_id)?.to_string();
        let first_internal = winning
            .first()
            .context("qualified corruption evidence had no observations")?;
        debug_assert_eq!(
            compare_observation_sequences(interner, &winning, &winning)?,
            Ordering::Equal
        );
        let raw_url = interner.get(first_internal.raw_url_id)?.to_string();
        let normalized_uri = cache_utils::nginx_cache_uri(&raw_url).into_owned();
        let observed_range = first_internal.observed_range.clone();

        let present = self
            .paths_for_slice(&service, &raw_url, &key.cache_slice)
            .into_iter()
            .filter(|candidate| path_is_safe_regular(&candidate.path))
            .filter(|candidate| {
                // A metadata error keeps the candidate: the safe-regular check just stat'ed
                // this path, so suppression must come only from a readable mtime.
                let Ok(mtime) = std::fs::metadata(&candidate.path).and_then(|m| m.modified())
                else {
                    return true;
                };
                let file_mtime = DateTime::<Utc>::from(mtime).naive_utc();
                let is_evidence = repeated_miss_window_is_corruption_evidence(
                    first_internal.timestamp,
                    file_mtime,
                );
                if !is_evidence {
                    eprintln!(
                        "Repeated-MISS window for {} {} starts before the cached file finished writing (window start {}, file mtime {}) - normal fill, not corruption evidence",
                        service,
                        normalized_uri,
                        format_timestamp(first_internal.timestamp),
                        format_timestamp(file_mtime),
                    );
                }
                is_evidence
            })
            .collect::<Vec<_>>();
        if present.is_empty() {
            return Ok(Vec::new());
        }

        let observations = winning
            .iter()
            .map(|observation| {
                Ok(CandidateObservation {
                    timestamp: format_timestamp(observation.timestamp),
                    client_ip: interner.get(observation.client_id)?.to_string(),
                    raw_url: interner.get(observation.raw_url_id)?.to_string(),
                    method: "GET".to_string(),
                    http_status: observation.http_status,
                    bytes_served: observation.bytes_served,
                    cache_status: "MISS".to_string(),
                    raw_range: observation
                        .raw_range_id
                        .map(|id| interner.get(id).map(str::to_string))
                        .transpose()?,
                })
            })
            .collect::<Result<Vec<_>>>()?;
        let first_seen = observations
            .first()
            .context("qualified corruption evidence had no first observation")?
            .timestamp
            .clone();
        let last_seen = observations
            .last()
            .context("qualified corruption evidence had no last observation")?
            .timestamp
            .clone();
        Ok(present
            .into_iter()
            .map(|candidate| CorruptionCandidate {
                candidate_id: stable_candidate_id(
                    self.miss_threshold,
                    &service,
                    &normalized_uri,
                    &candidate.cache_slice,
                    &observations,
                ),
                service: service.clone(),
                exact_paths: vec![candidate.path.display().to_string()],
                evidence: CorruptionEvidence::RepeatedMiss {
                    raw_url: raw_url.clone(),
                    normalized_uri: normalized_uri.clone(),
                    observed_range: observed_range.clone(),
                    cache_slice: candidate.cache_slice,
                    evidence_count: observations.len(),
                    first_seen: first_seen.clone(),
                    last_seen: last_seen.clone(),
                    observations: observations.clone(),
                },
            })
            .collect())
    }

    fn paths_for_slice(
        &self,
        service: &str,
        raw_url: &str,
        cache_slice: &CacheSliceKind,
    ) -> Vec<RepeatedMissCachePath> {
        repeated_miss_cache_paths(
            &self.cache_dir,
            service,
            raw_url,
            cache_slice,
            self.key_scheme,
        )
    }

    fn build_report(&self, candidates: Vec<CorruptionCandidate>) -> CorruptionReport {
        let mut service_counts = BTreeMap::new();
        for candidate in &candidates {
            *service_counts.entry(candidate.service.clone()).or_insert(0) += 1;
        }
        CorruptionReport {
            contract_version: CORRUPTION_CONTRACT_VERSION,
            canceled: false,
            detection_method: DetectionMethod::RepeatedMiss,
            scan_started_utc: self
                .scan_started_utc
                .to_rfc3339_opts(SecondsFormat::AutoSi, true),
            settings: CorruptionSettings {
                threshold: Some(self.miss_threshold),
                lookback_days: Some(self.lookback_days),
                min_stable_age_seconds: None,
                max_prefix_bytes: None,
            },
            service_counts,
            detection_counts: BTreeMap::from([("repeated_miss".to_string(), candidates.len())]),
            total: candidates.len(),
            coverage: None,
            candidates,
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn write_detection_progress(
        &self,
        progress_path: &Path,
        status: &str,
        message: &str,
        files_processed: usize,
        total_files: usize,
        percent_complete: f64,
        current_file: Option<String>,
    ) -> Result<()> {
        progress_utils::write_progress_json(
            progress_path,
            &CorruptionDetectionProgress {
                status: status.to_string(),
                message: message.to_string(),
                files_processed,
                total_files,
                percent_complete,
                current_file,
                timestamp: progress_utils::current_timestamp(),
            },
        )
    }
}

fn canonical_cache_root(cache_dir: &Path) -> Option<PathBuf> {
    let metadata = std::fs::metadata(cache_dir).ok()?;
    if !metadata.is_dir() {
        return None;
    }
    std::fs::canonicalize(cache_dir).ok()
}

fn mapped_path_is_safe_regular(
    cache_dir: &Path,
    canonical_root: Option<&Path>,
    mapped_path: &Path,
) -> bool {
    let Some(canonical_root) = canonical_root else {
        return false;
    };
    match (
        std::fs::metadata(cache_dir),
        std::fs::canonicalize(cache_dir),
    ) {
        (Ok(metadata), Ok(current_root)) if metadata.is_dir() && current_root == canonical_root => {
        }
        _ => return false,
    }
    let Ok(relative) = mapped_path.strip_prefix(cache_dir) else {
        return false;
    };
    let mut components = relative.components().peekable();
    if components.peek().is_none() {
        return false;
    }
    let mut current = cache_dir.to_path_buf();
    while let Some(component) = components.next() {
        let Component::Normal(part) = component else {
            return false;
        };
        current.push(part);
        let is_leaf = components.peek().is_none();
        let Ok(metadata) = std::fs::symlink_metadata(&current) else {
            return false;
        };
        if metadata.file_type().is_symlink() {
            return false;
        }
        if is_leaf {
            if !metadata.is_file() {
                return false;
            }
            return matches!(
                cache_utils::safe_path_under_root(cache_dir, &current),
                Ok(canonical) if canonical.starts_with(canonical_root)
            );
        }
        if !metadata.is_dir() {
            return false;
        }
    }
    false
}

fn format_timestamp(timestamp: NaiveDateTime) -> String {
    timestamp.format("%Y-%m-%dT%H:%M:%SZ").to_string()
}

fn compare_observation_sequences(
    interner: &StringInterner,
    left: &[InternalObservation],
    right: &[InternalObservation],
) -> Result<Ordering> {
    for (left, right) in left.iter().zip(right) {
        let mut order = left.timestamp.cmp(&right.timestamp);
        if order != Ordering::Equal {
            return Ok(order);
        }
        order = interner
            .get(left.client_id)?
            .cmp(interner.get(right.client_id)?);
        if order != Ordering::Equal {
            return Ok(order);
        }
        order = interner
            .get(left.raw_url_id)?
            .cmp(interner.get(right.raw_url_id)?);
        if order != Ordering::Equal {
            return Ok(order);
        }
        order = left.http_status.cmp(&right.http_status);
        if order != Ordering::Equal {
            return Ok(order);
        }
        order = left.bytes_served.cmp(&right.bytes_served);
        if order != Ordering::Equal {
            return Ok(order);
        }
        let left_raw_range = left.raw_range_id.map(|id| interner.get(id)).transpose()?;
        let right_raw_range = right.raw_range_id.map(|id| interner.get(id)).transpose()?;
        order = left_raw_range.cmp(&right_raw_range);
        if order != Ordering::Equal {
            return Ok(order);
        }
        order = observed_range_order_key(&left.observed_range)
            .cmp(&observed_range_order_key(&right.observed_range));
        if order != Ordering::Equal {
            return Ok(order);
        }
    }
    Ok(left.len().cmp(&right.len()))
}

fn observed_range_order_key(range: &ObservedByteRange) -> (u8, u64, u64) {
    match range {
        ObservedByteRange::NoRange => (0, 0, 0),
        ObservedByteRange::Inclusive { start, end } => (1, *start, *end),
    }
}

fn stable_candidate_id(
    threshold: usize,
    service: &str,
    normalized_uri: &str,
    cache_slice: &CacheSliceKind,
    observations: &[CandidateObservation],
) -> String {
    fn append_field(buffer: &mut String, value: &str) {
        use std::fmt::Write;
        let _ = write!(buffer, "{}:{}|", value.len(), value);
    }

    let mut identity = String::new();
    append_field(&mut identity, &threshold.to_string());
    append_field(&mut identity, service);
    append_field(&mut identity, normalized_uri);
    match cache_slice {
        CacheSliceKind::NoRange => append_field(&mut identity, "no_range"),
        CacheSliceKind::Noslice => append_field(&mut identity, "noslice"),
        CacheSliceKind::Ranged { start, end } => {
            append_field(&mut identity, &format!("ranged:{start}-{end}"))
        }
    }
    for observation in observations {
        append_field(&mut identity, &observation.timestamp);
        append_field(&mut identity, &observation.client_ip);
        append_field(&mut identity, &observation.raw_url);
        append_field(&mut identity, &observation.http_status.to_string());
        append_field(&mut identity, &observation.bytes_served.to_string());
        append_field(&mut identity, &observation.cache_status);
        append_field(
            &mut identity,
            observation.raw_range.as_deref().unwrap_or(""),
        );
    }
    cache_utils::calculate_md5(&identity)
}

#[cfg(test)]
mod tests {
    use super::*;
    use chrono::Duration;
    use std::collections::HashSet;
    use std::fs;

    const BASE: &str = "2024-01-31T00:00:00Z";

    fn naive(ts: &str) -> NaiveDateTime {
        DateTime::parse_from_rfc3339(ts).unwrap().naive_utc()
    }

    // --- repeated_miss_window_is_corruption_evidence: fill-window gate ---

    #[test]
    fn fill_window_is_not_corruption_evidence() {
        // Misses logged during (or just after) the file's fill are one normal download
        // retrying a slow fill, not proof the stored file is broken.
        assert!(!repeated_miss_window_is_corruption_evidence(
            naive("2024-01-31T00:00:03Z"),
            naive("2024-01-31T00:00:10Z"),
        ));
        // Within the mtime tolerance still counts as the fill.
        assert!(!repeated_miss_window_is_corruption_evidence(
            naive("2024-01-31T00:00:14Z"),
            naive("2024-01-31T00:00:10Z"),
        ));
    }

    #[test]
    fn post_write_window_is_corruption_evidence() {
        assert!(repeated_miss_window_is_corruption_evidence(
            naive("2024-01-31T00:00:16Z"),
            naive("2024-01-31T00:00:10Z"),
        ));
    }

    #[test]
    fn monolithic_slice_fill_window_misses_are_suppressed_end_to_end() {
        // The same client retrying one slice while nginx is still filling it logs several
        // MISSes for that slice key; the finished file is NEWER than the window, so the
        // report must carry no candidate for it.
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        let url = "/depot/1/chunk/abcdef";
        write_slice_filled_now(&ranged_path(&cache_dir, url));
        write_log(
            &log_dir,
            &(0..3)
                .map(|second| {
                    service_log_line(
                        "steam",
                        scan_start() - Duration::seconds(2 - second),
                        "GET",
                        206,
                        "MISS",
                        url,
                        Some("bytes=0-1048575"),
                    )
                })
                .collect::<Vec<_>>(),
        );

        let result = CorruptionDetector::new(&cache_dir, 3, 1, scan_start(), vec![cache_utils::DEFAULT_SLICE_SIZE])
            .generate_report(&log_dir, chrono_tz::UTC, None)
            .unwrap();

        assert_eq!(result.total, 0);
    }

    fn scan_start() -> DateTime<Utc> {
        DateTime::parse_from_rfc3339(BASE)
            .unwrap()
            .with_timezone(&Utc)
    }

    fn log_line(
        at: DateTime<Utc>,
        method: &str,
        status: i32,
        cache: &str,
        url: &str,
        range: Option<&str>,
    ) -> String {
        service_log_line("steam", at, method, status, cache, url, range)
    }

    fn service_log_line(
        service: &str,
        at: DateTime<Utc>,
        method: &str,
        status: i32,
        cache: &str,
        url: &str,
        range: Option<&str>,
    ) -> String {
        format!(
            "[{service}] 192.0.2.10 / - - - [{} +0000] \"{method} {url} HTTP/1.1\" {status} 1024 \"-\" \"Test\" \"{cache}\" \"cdn.test\" \"{}\"",
            at.format("%d/%b/%Y:%H:%M:%S"),
            range.unwrap_or("-")
        )
    }

    fn detailed_log_line(
        at: DateTime<Utc>,
        status: i32,
        cache: &str,
        url: &str,
        range: Option<&str>,
    ) -> String {
        format!(
            "[{} +0000] 192.0.2.10 GET \"{url}\" {} HTTP/1.1 {status} \"-\" 512 1040 1024 0.005 1024 {cache} cdn.test {status} 0.004 \"Test\"",
            at.format("%d/%b/%Y:%H:%M:%S"),
            range.unwrap_or("-")
        )
    }

    fn write_log(log_dir: &Path, lines: &[String]) {
        fs::create_dir_all(log_dir).unwrap();
        fs::write(log_dir.join("access.log"), lines.join("\n") + "\n").unwrap();
    }

    fn write_slice(path: &Path) {
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(path, b"slice").unwrap();
        // Backdate the mtime so the fixture models a long-cached object: every observation
        // window in these tests postdates the file, which is the shape the whole-object
        // fill-window gate requires before a bare-metal candidate counts as evidence.
        fs::File::options()
            .write(true)
            .open(path)
            .unwrap()
            .set_modified(std::time::SystemTime::UNIX_EPOCH)
            .unwrap();
    }

    /// Writes a cache file whose mtime stays "now", i.e. newer than every BASE-dated
    /// observation window - the freshly-filled-object shape the fill-window gate suppresses.
    fn write_slice_filled_now(path: &Path) {
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(path, b"slice").unwrap();
    }

    #[test]
    fn bare_metal_whole_object_fill_window_misses_are_suppressed_end_to_end() {
        // A ranged client filling a bare-metal whole-object key logs several MISSes for
        // that one key while nginx writes the object; the finished file is NEWER than the
        // window, so the report must carry no candidate for it.
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        let url = "/depot/1/chunk/abcdef";
        let expected_key = format!("lancache-steam{url}");
        write_slice_filled_now(&path_for_literal_key(&cache_dir, &expected_key));
        write_log(
            &log_dir,
            &(0..3)
                .map(|second| {
                    service_log_line(
                        "steam",
                        scan_start() - Duration::seconds(2 - second),
                        "GET",
                        206,
                        "MISS",
                        url,
                        Some("bytes=0-1048575"),
                    )
                })
                .collect::<Vec<_>>(),
        );

        let result = CorruptionDetector::new(&cache_dir, 3, 1, scan_start(), vec![cache_utils::DEFAULT_SLICE_SIZE])
            .with_key_scheme(cache_utils::CacheKeyScheme::BareMetal)
            .generate_report(&log_dir, chrono_tz::UTC, None)
            .unwrap();

        assert_eq!(result.total, 0);
    }

    fn ranged_path(cache_dir: &Path, url: &str) -> PathBuf {
        cache_utils::calculate_cache_path(cache_dir, "steam", url, 0, 1_048_575)
    }

    fn path_for_literal_key(cache_dir: &Path, key: &str) -> PathBuf {
        let hash = cache_utils::calculate_md5(key);
        cache_dir
            .join(&hash[hash.len() - 2..])
            .join(&hash[hash.len() - 4..hash.len() - 2])
            .join(hash)
    }

    fn report(
        cache_dir: &Path,
        log_dir: &Path,
        threshold: usize,
        lookback: u32,
    ) -> CorruptionReport {
        CorruptionDetector::new(cache_dir, threshold, lookback, scan_start(), vec![cache_utils::DEFAULT_SLICE_SIZE])
            .generate_report(log_dir, chrono_tz::UTC, None)
            .unwrap()
    }

    fn repeated(
        candidate: &CorruptionCandidate,
    ) -> (
        &str,
        &str,
        &ObservedByteRange,
        &CacheSliceKind,
        usize,
        &[CandidateObservation],
    ) {
        let CorruptionEvidence::RepeatedMiss {
            raw_url,
            normalized_uri,
            observed_range,
            cache_slice,
            evidence_count,
            observations,
            ..
        } = &candidate.evidence
        else {
            panic!("expected repeated-MISS evidence");
        };
        (
            raw_url,
            normalized_uri,
            observed_range,
            cache_slice,
            *evidence_count,
            observations,
        )
    }

    #[test]
    fn coverage_warning_is_one_sanitized_count_only_line() {
        let warning = RepeatedMissCoverage {
            malformed_lines: 2,
            unsupported_ranges: 3,
            unreadable_log_files: 4,
            qualified_without_safe_file: 5,
        }
        .warning_line();

        assert_eq!(
            warning,
            "WARNING: repeated-MISS scan coverage gaps: malformed_lines=2 unsupported_ranges=3 unreadable_log_files=4 qualified_without_safe_file=5"
        );
        assert!(!warning.contains('/'));
        assert!(!warning.contains("http"));
    }

    #[test]
    fn missing_logs_fail_instead_of_producing_a_clean_report() {
        let temp = tempfile::tempdir().unwrap();
        let log_dir = temp.path().join("logs");
        fs::create_dir_all(&log_dir).unwrap();

        let error = CorruptionDetector::new(temp.path(), 3, 1, scan_start(), vec![cache_utils::DEFAULT_SLICE_SIZE])
            .generate_report(&log_dir, chrono_tz::UTC, None)
            .unwrap_err();

        assert!(error.to_string().contains("no access log files"));
    }

    #[test]
    fn per_service_http_detailed_source_produces_repeated_miss_report() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        let http_dir = log_dir.join("http");
        let url = "/depot/424242/chunk/corrupt";
        write_slice(&ranged_path(&cache_dir, url));
        fs::create_dir_all(&http_dir).unwrap();

        let lines: Vec<String> = (0..3)
            .map(|second| {
                detailed_log_line(
                    scan_start() - Duration::seconds(2 - second),
                    206,
                    "MISS",
                    url,
                    Some("bytes=0-1048575"),
                )
            })
            .collect();
        fs::write(http_dir.join("steam-access.log"), lines.join("\n") + "\n").unwrap();

        let result = report(&cache_dir, &log_dir, 3, 1);

        assert_eq!(result.total, 1);
        assert_eq!(result.service_counts.get("steam"), Some(&1));
        assert_eq!(repeated(&result.candidates[0]).0, url);
    }

    #[test]
    fn repeated_miss_on_an_eight_mib_cache_names_the_slice_file_that_exists() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        let url = "/depot/424242/chunk/eight";
        let eight_mib = 8 * cache_utils::DEFAULT_SLICE_SIZE;
        let slice_path = cache_utils::calculate_cache_path(&cache_dir, "steam", url, 0, eight_mib - 1);
        write_slice(&slice_path);
        write_log(
            &log_dir,
            &(0..3)
                .map(|second| {
                    log_line(
                        scan_start() - Duration::seconds(2 - second),
                        "GET",
                        206,
                        "MISS",
                        url,
                        Some("bytes=0-1048575"),
                    )
                })
                .collect::<Vec<_>>(),
        );

        let result = report(&cache_dir, &log_dir, 3, 1);

        assert_eq!(result.total, 1);
        assert_eq!(
            result.candidates[0].exact_paths,
            vec![slice_path.display().to_string()]
        );
        assert_eq!(
            repeated(&result.candidates[0]).3,
            &CacheSliceKind::Ranged {
                start: 0,
                end: eight_mib - 1
            }
        );
    }

    #[test]
    fn unreadable_compressed_log_fails_instead_of_producing_a_partial_report() {
        let temp = tempfile::tempdir().unwrap();
        let log_dir = temp.path().join("logs");
        fs::create_dir_all(&log_dir).unwrap();
        fs::write(log_dir.join("access.log.1.gz"), b"not a gzip stream").unwrap();

        let error = CorruptionDetector::new(temp.path(), 3, 1, scan_start(), vec![cache_utils::DEFAULT_SLICE_SIZE])
            .generate_report(&log_dir, chrono_tz::UTC, None)
            .unwrap_err();

        assert!(error
            .to_string()
            .contains("1 log file(s) could not be read"));
        assert!(error.to_string().contains("no report was produced"));
    }

    #[test]
    fn nonfatal_coverage_gaps_do_not_hide_valid_candidates() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        let valid_url = "/valid.bin";
        let absent_url = "/absent.bin";
        write_slice(&ranged_path(&cache_dir, valid_url));

        let mut lines = vec![
            "not a valid access-log line".to_string(),
            log_line(
                scan_start(),
                "GET",
                206,
                "MISS",
                "/unsupported-range.bin",
                Some("bytes=0-"),
            ),
        ];
        for second in 0..3 {
            for url in [valid_url, absent_url] {
                lines.push(log_line(
                    scan_start() - Duration::seconds(2 - second),
                    "GET",
                    206,
                    "MISS",
                    url,
                    Some("bytes=0-1048575"),
                ));
            }
        }
        write_log(&log_dir, &lines);

        let result = report(&cache_dir, &log_dir, 3, 1);

        assert_eq!(result.total, 1);
        assert_eq!(repeated(&result.candidates[0]).0, valid_url);
    }

    #[test]
    fn same_slice_qualifies_at_each_threshold_and_retains_bounded_evidence() {
        for threshold in [3, 5, 10] {
            let temp = tempfile::tempdir().unwrap();
            let cache_dir = temp.path().join("cache");
            let log_dir = temp.path().join("logs");
            let url = "/depot/file.bin";
            write_slice(&ranged_path(&cache_dir, url));
            let lines = (0..threshold + 2)
                .map(|i| {
                    log_line(
                        scan_start() - Duration::seconds(30 - i as i64),
                        "GET",
                        206,
                        "MISS",
                        url,
                        Some("bytes=0-1048575"),
                    )
                })
                .collect::<Vec<_>>();
            write_log(&log_dir, &lines);
            let result = report(&cache_dir, &log_dir, threshold, 1);
            assert_eq!(result.total, 1);
            assert_eq!(repeated(&result.candidates[0]).4, threshold);
            assert_eq!(repeated(&result.candidates[0]).5.len(), threshold);
        }
    }

    #[test]
    fn repeated_miss_respects_closed_caller_supplied_lookback_window() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        for url in ["/old.bin", "/cutoff.bin", "/start.bin", "/future.bin"] {
            write_slice(&ranged_path(&cache_dir, url));
        }
        let cutoff = scan_start() - Duration::days(1);
        let mut lines = Vec::new();
        for i in 0..3 {
            lines.push(log_line(
                cutoff - Duration::seconds(61 - i),
                "GET",
                206,
                "MISS",
                "/old.bin",
                Some("bytes=0-1048575"),
            ));
            lines.push(log_line(
                cutoff + Duration::seconds(i),
                "GET",
                206,
                "MISS",
                "/cutoff.bin",
                Some("bytes=0-1048575"),
            ));
            lines.push(log_line(
                scan_start() - Duration::seconds(2 - i),
                "GET",
                206,
                "MISS",
                "/start.bin",
                Some("bytes=0-1048575"),
            ));
            lines.push(log_line(
                scan_start() + Duration::seconds(i + 1),
                "GET",
                206,
                "MISS",
                "/future.bin",
                Some("bytes=0-1048575"),
            ));
        }
        write_log(&log_dir, &lines);
        let result = report(&cache_dir, &log_dir, 3, 1);
        assert_eq!(result.total, 2);
        assert_eq!(
            result
                .candidates
                .iter()
                .map(|candidate| repeated(candidate).0)
                .collect::<Vec<_>>(),
            ["/cutoff.bin", "/start.bin"]
        );
    }

    #[test]
    fn normalization_equivalent_spellings_retain_each_observation_raw_url() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        write_slice(&ranged_path(&cache_dir, "/depot/file.bin"));
        write_log(
            &log_dir,
            &[
                log_line(
                    scan_start() - Duration::seconds(2),
                    "GET",
                    206,
                    "MISS",
                    "/depot/file.bin",
                    Some("bytes=0-1048575"),
                ),
                log_line(
                    scan_start() - Duration::seconds(1),
                    "GET",
                    206,
                    "MISS",
                    "//depot//file.bin",
                    Some("bytes=0-1048575"),
                ),
                log_line(
                    scan_start(),
                    "GET",
                    206,
                    "MISS",
                    "/depot/file.bin",
                    Some("bytes=0-1048575"),
                ),
            ],
        );
        let result = report(&cache_dir, &log_dir, 3, 1);
        assert_eq!(result.total, 1);
        assert_eq!(repeated(&result.candidates[0]).1, "/depot/file.bin");
        assert_eq!(
            repeated(&result.candidates[0])
                .5
                .iter()
                .map(|observation| observation.raw_url.as_str())
                .collect::<Vec<_>>(),
            ["/depot/file.bin", "//depot//file.bin", "/depot/file.bin"]
        );
    }

    #[test]
    fn bare_metal_blizzard_ranged_evidence_maps_to_vhost_slice_key() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        let url = "/tpr/wow/data/ab/cd/ef";
        let expected_key = format!("lancache-blizzard{url}bytes=0-1048575");
        let expected_path = path_for_literal_key(&cache_dir, &expected_key);
        write_slice(&expected_path);
        write_log(
            &log_dir,
            &(0..3)
                .map(|second| {
                    service_log_line(
                        "blizzard",
                        scan_start() - Duration::seconds(2 - second),
                        "GET",
                        206,
                        "MISS",
                        url,
                        Some("bytes=0-1048575"),
                    )
                })
                .collect::<Vec<_>>(),
        );

        let result = CorruptionDetector::new(&cache_dir, 3, 1, scan_start(), vec![cache_utils::DEFAULT_SLICE_SIZE])
            .with_key_scheme(cache_utils::CacheKeyScheme::BareMetal)
            .generate_report(&log_dir, chrono_tz::UTC, None)
            .unwrap();

        assert_eq!(result.total, 1);
        assert_eq!(
            result.candidates[0].exact_paths,
            [expected_path.display().to_string()]
        );
        assert_eq!(
            repeated(&result.candidates[0]).3,
            &CacheSliceKind::Ranged {
                start: 0,
                end: 1_048_575
            }
        );
    }

    #[test]
    fn bare_metal_steam_ranged_evidence_maps_to_single_unsliced_key() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        let url = "/depot/1/chunk/abcdef";
        let expected_key = format!("lancache-steam{url}");
        let expected_path = path_for_literal_key(&cache_dir, &expected_key);
        write_slice(&expected_path);
        write_log(
            &log_dir,
            &(0..3)
                .map(|second| {
                    service_log_line(
                        "steam",
                        scan_start() - Duration::seconds(2 - second),
                        "GET",
                        206,
                        "MISS",
                        url,
                        Some("bytes=0-1048575"),
                    )
                })
                .collect::<Vec<_>>(),
        );

        let result = CorruptionDetector::new(&cache_dir, 3, 1, scan_start(), vec![cache_utils::DEFAULT_SLICE_SIZE])
            .with_key_scheme(cache_utils::CacheKeyScheme::BareMetal)
            .generate_report(&log_dir, chrono_tz::UTC, None)
            .unwrap();

        assert_eq!(result.total, 1);
        assert_eq!(
            result.candidates[0].exact_paths,
            [expected_path.display().to_string()]
        );
        assert_eq!(repeated(&result.candidates[0]).3, &CacheSliceKind::Noslice);
    }

    #[test]
    fn bare_metal_unsliced_services_combine_distinct_range_headers() {
        let ranges = [
            "bytes=0-1048575",
            "bytes=1048576-2097151",
            "bytes=2097152-3145727",
        ];

        for (service, url) in [
            ("steam", "/depot/1/chunk/abcdef"),
            ("epicgames", "/Builds/o-1/chunk"),
            ("riot", "/releases/live/package"),
        ] {
            let temp = tempfile::tempdir().unwrap();
            let cache_dir = temp.path().join("cache");
            let log_dir = temp.path().join("logs");
            let expected_key = format!("lancache-{service}{url}");
            let expected_path = path_for_literal_key(&cache_dir, &expected_key);
            write_slice(&expected_path);
            write_log(
                &log_dir,
                &ranges
                    .iter()
                    .enumerate()
                    .map(|(index, range)| {
                        service_log_line(
                            service,
                            scan_start() - Duration::seconds(2 - index as i64),
                            "GET",
                            206,
                            "MISS",
                            url,
                            Some(range),
                        )
                    })
                    .collect::<Vec<_>>(),
            );

            let result = CorruptionDetector::new(&cache_dir, 3, 1, scan_start(), vec![cache_utils::DEFAULT_SLICE_SIZE])
                .with_key_scheme(cache_utils::CacheKeyScheme::BareMetal)
                .generate_report(&log_dir, chrono_tz::UTC, None)
                .unwrap();

            assert_eq!(result.total, 1, "{service}");
            assert_eq!(
                result.candidates[0].exact_paths,
                [expected_path.display().to_string()],
                "{service}"
            );
            assert_eq!(
                repeated(&result.candidates[0]).3,
                &CacheSliceKind::Noslice,
                "{service}"
            );
            assert_eq!(
                repeated(&result.candidates[0])
                    .5
                    .iter()
                    .map(|observation| observation.raw_range.as_deref().unwrap())
                    .collect::<Vec<_>>(),
                ranges,
                "{service}"
            );
        }
    }

    #[test]
    fn bare_metal_request_uri_service_keeps_query_and_ingestion_normalization() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        let raw_url = "/Builds//o-1/chunk?token=a%2Fb";
        let expected_key = "lancache-epicgames/Builds/o-1/chunk?token=a%2Fb";
        let expected_path = path_for_literal_key(&cache_dir, expected_key);
        write_slice(&expected_path);
        write_log(
            &log_dir,
            &(0..3)
                .map(|second| {
                    service_log_line(
                        "epicgames",
                        scan_start() - Duration::seconds(2 - second),
                        "GET",
                        206,
                        "MISS",
                        raw_url,
                        Some("bytes=0-1048575"),
                    )
                })
                .collect::<Vec<_>>(),
        );

        let result = CorruptionDetector::new(&cache_dir, 3, 1, scan_start(), vec![cache_utils::DEFAULT_SLICE_SIZE])
            .with_key_scheme(cache_utils::CacheKeyScheme::BareMetal)
            .generate_report(&log_dir, chrono_tz::UTC, None)
            .unwrap();

        assert_eq!(result.total, 1);
        assert_eq!(
            result.candidates[0].exact_paths,
            [expected_path.display().to_string()]
        );
        assert_eq!(repeated(&result.candidates[0]).0, raw_url);
        assert_eq!(repeated(&result.candidates[0]).1, "/Builds/o-1/chunk");
    }

    /// nginx decodes an address once for its `$uri` keys and not at all for its `$request_uri` keys, so an
    /// encoded `?` or `%` names one file in each layout.
    #[test]
    fn an_encoded_address_names_the_file_nginx_stored_in_every_layout() {
        let cache_dir = Path::new("/cache");
        let first_slice = CacheSliceKind::Ranged {
            start: 0,
            end: 1_048_575,
        };
        for (raw_url, decoded) in [
            ("/files/a%3Fb.chunk", "/files/a?b.chunk"),
            ("/files/a%2541.chunk", "/files/a%41.chunk"),
        ] {
            for (key_scheme, service, slice, key) in [
                (
                    cache_utils::CacheKeyScheme::Monolithic,
                    "steam",
                    &first_slice,
                    format!("steam{decoded}bytes=0-1048575"),
                ),
                (
                    cache_utils::CacheKeyScheme::Monolithic,
                    "steam",
                    &CacheSliceKind::Noslice,
                    format!("steam{decoded}::noslice"),
                ),
                (
                    cache_utils::CacheKeyScheme::BareMetal,
                    "blizzard",
                    &first_slice,
                    format!("lancache-blizzard{decoded}bytes=0-1048575"),
                ),
                (
                    cache_utils::CacheKeyScheme::BareMetal,
                    "epicgames",
                    &first_slice,
                    format!("lancache-epicgames{raw_url}"),
                ),
            ] {
                let paths =
                    repeated_miss_cache_paths(cache_dir, service, raw_url, slice, key_scheme);
                assert_eq!(
                    paths.iter().map(|path| &path.path).collect::<Vec<_>>(),
                    [&cache_path_for_key(cache_dir, &key)],
                    "{service} {raw_url} in {key_scheme:?}"
                );
            }
        }
    }

    #[test]
    fn no_range_evidence_resolves_only_present_exact_alternative() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        let url = "/no-range.bin";
        let noslice = cache_utils::calculate_cache_path_noslice(&cache_dir, "steam", url);
        write_slice(&noslice);
        write_log(
            &log_dir,
            &(0..3)
                .map(|second| {
                    log_line(
                        scan_start() - Duration::seconds(2 - second),
                        "GET",
                        200,
                        "MISS",
                        url,
                        None,
                    )
                })
                .collect::<Vec<_>>(),
        );
        let result = report(&cache_dir, &log_dir, 3, 1);
        assert_eq!(result.total, 1);
        assert_eq!(repeated(&result.candidates[0]).3, &CacheSliceKind::Noslice);
        assert_eq!(
            result.candidates[0].exact_paths,
            [noslice.display().to_string()]
        );
        assert_eq!(
            repeated(&result.candidates[0]).2,
            &ObservedByteRange::NoRange
        );
    }

    #[test]
    fn no_range_alternatives_are_emitted_as_singular_physical_candidates() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        let url = "/no-range.bin";
        let no_range = cache_utils::calculate_cache_path_no_range(&cache_dir, "steam", url);
        let noslice = cache_utils::calculate_cache_path_noslice(&cache_dir, "steam", url);
        write_slice(&no_range);
        write_slice(&noslice);
        write_log(
            &log_dir,
            &(0..3)
                .map(|second| {
                    log_line(
                        scan_start() - Duration::seconds(2 - second),
                        "GET",
                        200,
                        "MISS",
                        url,
                        None,
                    )
                })
                .collect::<Vec<_>>(),
        );
        let result = report(&cache_dir, &log_dir, 3, 1);
        assert_eq!(result.total, 2);
        assert!(result
            .candidates
            .iter()
            .all(|candidate| candidate.exact_paths.len() == 1));
        assert_eq!(
            result
                .candidates
                .iter()
                .map(|candidate| PathBuf::from(&candidate.exact_paths[0]))
                .collect::<HashSet<_>>(),
            HashSet::from([no_range, noslice])
        );
    }

    #[test]
    fn sixty_second_boundary_is_inclusive_but_sixty_one_is_not() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        for url in ["/inclusive.bin", "/outside.bin"] {
            write_slice(&ranged_path(&cache_dir, url));
        }
        let base = scan_start() - Duration::hours(1);
        let mut lines = Vec::new();
        for (url, offsets) in [
            ("/inclusive.bin", [0, 30, 60]),
            ("/outside.bin", [0, 30, 61]),
        ] {
            for offset in offsets {
                lines.push(log_line(
                    base + Duration::seconds(offset),
                    "GET",
                    206,
                    "MISS",
                    url,
                    Some("bytes=0-1048575"),
                ));
            }
        }
        write_log(&log_dir, &lines);
        let result = report(&cache_dir, &log_dir, 3, 1);
        assert_eq!(result.total, 1);
        assert_eq!(repeated(&result.candidates[0]).0, "/inclusive.bin");
    }

    #[test]
    fn ineligible_method_http_and_cache_statuses_never_count() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        let url = "/ineligible.bin";
        write_slice(&ranged_path(&cache_dir, url));
        write_log(
            &log_dir,
            &[
                log_line(
                    scan_start(),
                    "POST",
                    206,
                    "MISS",
                    url,
                    Some("bytes=0-1048575"),
                ),
                log_line(
                    scan_start(),
                    "GET",
                    404,
                    "MISS",
                    url,
                    Some("bytes=0-1048575"),
                ),
                log_line(
                    scan_start(),
                    "GET",
                    206,
                    "HIT",
                    url,
                    Some("bytes=0-1048575"),
                ),
            ],
        );
        assert_eq!(report(&cache_dir, &log_dir, 3, 1).total, 0);
    }

    #[test]
    fn distinct_physical_ranges_do_not_aggregate() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        let url = "/range.bin";
        write_slice(&cache_utils::calculate_cache_path(
            &cache_dir, "steam", url, 0, 1_048_575,
        ));
        write_slice(&cache_utils::calculate_cache_path(
            &cache_dir, "steam", url, 1_048_576, 2_097_151,
        ));
        write_log(
            &log_dir,
            &[
                log_line(
                    scan_start() - Duration::seconds(2),
                    "GET",
                    206,
                    "MISS",
                    url,
                    Some("bytes=0-1048575"),
                ),
                log_line(
                    scan_start() - Duration::seconds(1),
                    "GET",
                    206,
                    "MISS",
                    url,
                    Some("bytes=1048576-2097151"),
                ),
                log_line(
                    scan_start(),
                    "GET",
                    206,
                    "MISS",
                    url,
                    Some("bytes=0-1048575"),
                ),
            ],
        );
        assert_eq!(report(&cache_dir, &log_dir, 3, 1).total, 0);
    }

    #[test]
    fn absent_and_non_regular_exact_paths_are_not_emitted() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        let absent = "/absent.bin";
        let directory = "/directory.bin";
        fs::create_dir_all(ranged_path(&cache_dir, directory)).unwrap();
        let mut lines = Vec::new();
        for i in 0..3 {
            for url in [absent, directory] {
                lines.push(log_line(
                    scan_start() - Duration::seconds(i),
                    "GET",
                    206,
                    "MISS",
                    url,
                    Some("bytes=0-1048575"),
                ));
            }
        }
        write_log(&log_dir, &lines);
        assert_eq!(report(&cache_dir, &log_dir, 3, 1).total, 0);
    }

    #[cfg(unix)]
    #[test]
    fn symlink_exact_path_is_not_emitted() {
        use std::os::unix::fs::symlink;
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        let path = ranged_path(&cache_dir, "/link.bin");
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        let target = temp.path().join("target");
        fs::write(&target, b"target").unwrap();
        symlink(&target, &path).unwrap();
        write_log(
            &log_dir,
            &(0..3)
                .map(|i| {
                    log_line(
                        scan_start() - Duration::seconds(i),
                        "GET",
                        206,
                        "MISS",
                        "/link.bin",
                        Some("bytes=0-1048575"),
                    )
                })
                .collect::<Vec<_>>(),
        );
        assert_eq!(report(&cache_dir, &log_dir, 3, 1).total, 0);
    }

    #[cfg(unix)]
    #[test]
    fn unmounted_linked_cache_folder_fails_instead_of_producing_a_partial_report() {
        use std::os::unix::fs::symlink;
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        let path = ranged_path(&cache_dir, "/unmounted.bin");
        let folder = cache_dir.join(path.strip_prefix(&cache_dir).unwrap().components().next().unwrap());
        fs::create_dir_all(&cache_dir).unwrap();
        symlink(temp.path().join("unmounted-disk"), &folder).unwrap();
        write_log(
            &log_dir,
            &(0..3)
                .map(|i| {
                    log_line(
                        scan_start() - Duration::seconds(i),
                        "GET",
                        206,
                        "MISS",
                        "/unmounted.bin",
                        Some("bytes=0-1048575"),
                    )
                })
                .collect::<Vec<_>>(),
        );

        let error = CorruptionDetector::new(&cache_dir, 3, 1, scan_start(), vec![cache_utils::DEFAULT_SLICE_SIZE])
            .generate_report(&log_dir, chrono_tz::UTC, None)
            .unwrap_err();

        assert!(error.to_string().contains("/unmounted.bin"));
        assert!(error.to_string().contains("no report was produced"));
    }

    #[test]
    fn report_ids_order_and_wire_shape_are_deterministic_v4() {
        let temp = tempfile::tempdir().unwrap();
        let cache_dir = temp.path().join("cache");
        let log_dir = temp.path().join("logs");
        for url in ["/b.bin", "/a.bin"] {
            write_slice(&ranged_path(&cache_dir, url));
        }
        let mut lines = Vec::new();
        for i in 0..3 {
            for url in ["/b.bin", "/a.bin"] {
                lines.push(log_line(
                    scan_start() - Duration::seconds(2 - i),
                    "GET",
                    206,
                    "MISS",
                    url,
                    Some("bytes=0-1048575"),
                ));
            }
        }
        write_log(&log_dir, &lines);
        let first = report(&cache_dir, &log_dir, 3, 1);
        let second = report(&cache_dir, &log_dir, 3, 1);
        assert_eq!(first, second);
        assert_eq!(first.contract_version, 4);
        assert!(!first.canceled);
        assert_eq!(repeated(&first.candidates[0]).0, "/a.bin");
        let value = serde_json::to_value(first).unwrap();
        assert_eq!(
            value
                .as_object()
                .unwrap()
                .keys()
                .cloned()
                .collect::<Vec<_>>(),
            [
                "canceled",
                "candidates",
                "contract_version",
                "detection_counts",
                "detection_method",
                "scan_started_utc",
                "service_counts",
                "settings",
                "total"
            ]
        );
        let candidate = value["candidates"][0].as_object().unwrap();
        for removed in [
            "mode",
            "reason",
            "retry_client",
            "validation_state",
            "removal_allowed",
            "supporting_sibling",
        ] {
            assert!(!candidate.contains_key(removed));
        }
    }

    #[test]
    fn detector_rejects_invalid_threshold_and_lookback() {
        let temp = tempfile::tempdir().unwrap();
        let log_dir = temp.path().join("logs");
        fs::create_dir_all(&log_dir).unwrap();
        for (threshold, lookback) in [(4, 1), (3, 0), (3, 366)] {
            assert!(
                CorruptionDetector::new(temp.path(), threshold, lookback, scan_start(), vec![cache_utils::DEFAULT_SLICE_SIZE])
                    .generate_report(&log_dir, chrono_tz::UTC, None)
                    .is_err()
            );
        }
    }

    #[test]
    fn observation_sequence_comparison_is_stable() {
        let mut interner = StringInterner::default();
        let client_id = interner.intern("client").unwrap();
        let raw_url_id = interner.intern("/a").unwrap();
        let observation = InternalObservation {
            timestamp: scan_start().naive_utc(),
            client_id,
            raw_url_id,
            http_status: 206,
            bytes_served: 1,
            raw_range_id: None,
            observed_range: ObservedByteRange::NoRange,
        };
        assert_eq!(
            compare_observation_sequences(
                &interner,
                std::slice::from_ref(&observation),
                std::slice::from_ref(&observation),
            )
            .unwrap(),
            Ordering::Equal
        );
    }
}
