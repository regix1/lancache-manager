// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

use anyhow::{bail, Result};
use rayon::prelude::*;
use std::collections::{BTreeSet, HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicUsize, Ordering};

use crate::cache_detect_queries::{
    DownloadRecord, EpicDownloadRecord, EvictedDownloadUrl, NamedDownloadRecord,
};
use crate::{GameCacheInfo, ServiceCacheInfo};
use lancache_processor::cache_utils;

/// (service, url, bytes_served) — `bytes_served` is the URL's `MAX(LogEntries.BytesServed)`.
/// Detection IGNORES this value: for range-served objects (Blizzard /tpr/ TACT archives, Riot
/// bundles) each log row is a single ~1 MiB range, so MAX can be one slice and sizing the probe
/// from it would undercount a multi-slice object. Matching instead walks slice indices and collects
/// every slice that actually EXISTS (see `cache_utils::existing_cache_hashes_for_url`). The field is
/// kept in the tuple because the grouping/query layer populates it uniformly across services.
type ServiceUrl = (String, String, i64);

struct SteamGameInputs {
    steam_app_id: u32,
    game_name: String,
    is_unresolved_depot: bool,
    depot_ids: HashSet<u32>,
    service_urls: Vec<ServiceUrl>,
}

pub(crate) fn group_epic_records(
    records: &[EpicDownloadRecord],
) -> HashMap<String, (String, Vec<ServiceUrl>)> {
    let mut epic_map: HashMap<String, (String, Vec<ServiceUrl>)> = HashMap::new();

    for record in records {
        let entry = epic_map
            .entry(record.epic_app_id.clone())
            .or_insert_with(|| (record.game_name.clone(), Vec::new()));
        entry.1.push((
            record.service.to_lowercase(),
            record.url.clone(),
            record.bytes_served,
        ));
    }

    epic_map
}

/// Separator used to build the composite `(service, game_key)` key for named games.
/// `\u{1}` (Start-of-Heading) cannot appear in a service or game key, so it is a safe
/// delimiter that keeps the two parts unambiguously recoverable.
const NAMED_KEY_SEP: char = '\u{1}';

/// Build the composite key for a named game. Service is lowercased so
/// "Blizzard" and "blizzard" collapse to one game.
pub(crate) fn named_game_key(service: &str, game_key: &str) -> String {
    format!("{}{}{}", service.to_lowercase(), NAMED_KEY_SEP, game_key)
}

/// Group named (Blizzard/Riot/Xbox) download records by `(service, game_key)`.
/// Mirrors `group_epic_records` but uses a composite string key instead of EpicAppId.
/// Returns: key -> (identity_service_lowercase, game_name, service_urls, game_key).
///
/// IDENTITY vs CACHE-HASH split: the map key and the returned identity service use
/// `record.service` (Downloads.Service) — the detection/removal identity — while each
/// `ServiceUrl` tuple carries `record.cache_service` (LogEntries.Service), which is what
/// `existing_cache_*_for_url` hashes to find the on-disk slices. For Blizzard/Riot the two are
/// equal; for Xbox identity=`xbox` but cache-hash=`wsus`, so the cache lookup must use the latter.
///
/// Blizzard, Riot and Xbox group by the daemon's key, so a renamed game stays one game and two
/// editions sharing a title stay two. A group is named after its record with the highest
/// `newest_id`.
pub(crate) fn group_named_records(
    records: &[NamedDownloadRecord],
) -> HashMap<String, (String, String, Vec<ServiceUrl>, String)> {
    let mut named_map: HashMap<String, (String, String, Vec<ServiceUrl>, String)> =
        HashMap::new();
    let mut newest_by_group: HashMap<String, i64> = HashMap::new();
    for record in records {
        let identity_service_lc = record.service.to_lowercase();
        let cache_service_lc = record.cache_service.to_lowercase();
        let group = named_game_key(&record.service, &record.game_key);
        let entry = named_map.entry(group.clone()).or_insert_with(|| {
            (
                identity_service_lc.clone(),
                record.game_name.clone(),
                Vec::new(),
                record.game_key.clone(),
            )
        });
        let newest = newest_by_group.entry(group).or_insert(record.newest_id);
        if record.newest_id > *newest {
            *newest = record.newest_id;
            entry.1 = record.game_name.clone();
        }
        entry
            .2
            .push((cache_service_lc, record.url.clone(), record.bytes_served));
    }

    named_map
}

fn collect_steam_game_inputs(records: &[DownloadRecord]) -> Result<SteamGameInputs> {
    if records.is_empty() {
        bail!("No records provided");
    }

    let steam_app_id = records[0].steam_app_id;
    let game_name = records[0].game_name.clone();
    let is_unresolved_depot = records[0].is_unresolved_depot;
    let mut depot_ids: HashSet<u32> = HashSet::new();
    let mut service_urls: Vec<ServiceUrl> = Vec::with_capacity(records.len());

    for record in records {
        service_urls.push((
            cache_utils::service_name_lowercase(&record.service),
            record.url.clone(),
            record.bytes_served,
        ));

        if let Some(depot_id) = record.depot_id {
            depot_ids.insert(depot_id);
        }
    }

    Ok(SteamGameInputs {
        steam_app_id,
        game_name,
        is_unresolved_depot,
        depot_ids,
        service_urls,
    })
}

/// Steam games in the order they claim cache files: ascending app id. The scan sizes a file
/// under the first row that matches it, so the bucket's iteration order decides which of two
/// games sharing a depot chunk reports its bytes. A `HashMap`'s order is seeded per instance
/// and would move those bytes between runs; sorting pins the winner.
pub(crate) fn games_in_claim_order(
    games_map: HashMap<u32, Vec<DownloadRecord>>,
) -> Vec<(u32, Vec<DownloadRecord>)> {
    let mut games: Vec<(u32, Vec<DownloadRecord>)> = games_map.into_iter().collect();
    games.sort_unstable_by_key(|(steam_app_id, _)| *steam_app_id);
    games
}

/// The cache files a set of URLs matched, and the slice sizes their ranged files use.
struct MatchedFiles<T> {
    files: HashSet<T>,
    slice_sizes: BTreeSet<u64>,
}

/// Folds per-URL walks into one set. The set dedups physical files shared across URLs.
fn merge_url_files<T: std::hash::Hash + Eq>(
    walks: Vec<cache_utils::UrlCacheFiles<T>>,
) -> MatchedFiles<T> {
    let mut matched = MatchedFiles {
        files: HashSet::new(),
        slice_sizes: BTreeSet::new(),
    };
    for walk in walks {
        matched.files.extend(walk.files);
        matched.slice_sizes.extend(walk.slice_sizes);
    }
    matched
}

fn match_files_with_index(
    service_urls: &[ServiceUrl],
    cache_files_index: &HashMap<u128, u64>,
    slice_sizes: &[u64],
) -> MatchedFiles<u128> {
    let counter = AtomicUsize::new(0);
    match_files_with_index_tracked(service_urls, cache_files_index, slice_sizes, &counter)
}

fn match_files_with_index_tracked(
    service_urls: &[ServiceUrl],
    cache_files_index: &HashMap<u128, u64>,
    slice_sizes: &[u64],
    counter: &AtomicUsize,
) -> MatchedFiles<u128> {
    merge_url_files(
        service_urls
            .par_iter()
            .map(|(service, url, _bytes_served)| {
                let walk = url_digests_in_index(service, url, cache_files_index, slice_sizes);
                counter.fetch_add(1, Ordering::Relaxed);
                walk
            })
            .collect(),
    )
}

/// Every existing slice digest for one URL in the in-memory index. The single choke point for
/// the key-scheme branch on index-backed probes — every caller must hash identically or real
/// files get reported missing.
///
/// Collects EVERY existing slice for the URL, not just the first. Range-served objects
/// (Blizzard /tpr/ TACT archives, Riot bundles) span many slices; the old single-slice
/// `.find_map` early-exit undercounted them ~250x. `bytes_served` is ignored (it is
/// MAX(BytesServed) per URL and can be a single range for range-served objects) — the walk
/// visits slice indices at the URL's own slice size, collecting all that exist in the index,
/// safe because non-existent candidates are simply not returned. The all-miss cost is bounded
/// by CONSECUTIVE_MISS_LIMIT, not MAX_OBJECT_CHUNKS (see existing_cache_digests_for_url).
fn url_digests_in_index(
    service: &str,
    url: &str,
    cache_files_index: &HashMap<u128, u64>,
    slice_sizes: &[u64],
) -> cache_utils::UrlCacheFiles<u128> {
    let in_index =
        |digest: u128| Ok::<_, std::convert::Infallible>(cache_files_index.contains_key(&digest));
    if cache_utils::active_key_scheme() == cache_utils::CacheKeyScheme::BareMetal {
        let Ok(found) = cache_utils::existing_bare_metal_keyed_digests_for_url(
            service,
            url,
            slice_sizes,
            in_index,
        );
        cache_utils::UrlCacheFiles {
            files: found.files.into_iter().map(|(digest, _key)| digest).collect(),
            slice_sizes: found.slice_sizes,
        }
    } else {
        let Ok(found) =
            cache_utils::existing_cache_digests_for_url(service, url, slice_sizes, in_index);
        found
    }
}

fn match_files_in_cache(
    service_urls: &[ServiceUrl],
    cache_dir: &Path,
    slice_sizes: &[u64],
) -> Result<MatchedFiles<PathBuf>> {
    let counter = AtomicUsize::new(0);
    match_files_in_cache_tracked(service_urls, cache_dir, slice_sizes, &counter)
}

fn match_files_in_cache_tracked(
    service_urls: &[ServiceUrl],
    cache_dir: &Path,
    slice_sizes: &[u64],
    counter: &AtomicUsize,
) -> Result<MatchedFiles<PathBuf>> {
    Ok(merge_url_files(
        service_urls
            .par_iter()
            .map(|(service, url, _bytes_served)| {
                let walk = url_paths_on_disk(cache_dir, service, url, slice_sizes);
                counter.fetch_add(1, Ordering::Relaxed);
                walk
            })
            .collect::<Result<Vec<_>>>()?,
    ))
}

/// Filesystem twin of `url_digests_in_index`: every existing slice path on disk for one URL,
/// walking slices with the same collect-all semantics and CONSECUTIVE_MISS_LIMIT bound.
/// A file that cannot be checked fails the walk, so a game is never sized from part of its files.
fn url_paths_on_disk(
    cache_dir: &Path,
    service: &str,
    url: &str,
    slice_sizes: &[u64],
) -> Result<cache_utils::UrlCacheFiles<PathBuf>> {
    let walk = match cache_utils::active_key_scheme() {
        cache_utils::CacheKeyScheme::Monolithic => {
            cache_utils::existing_cache_paths_for_url(cache_dir, service, url, slice_sizes)
        }
        cache_utils::CacheKeyScheme::BareMetal => cache_utils::existing_bare_metal_keyed_paths_for_url(
            cache_dir,
            service,
            url,
            slice_sizes,
        )
        .map(|found| cache_utils::UrlCacheFiles {
            files: found.files.into_iter().map(|candidate| candidate.path).collect(),
            slice_sizes: found.slice_sizes,
        }),
    };
    walk.map_err(|error| {
        anyhow::anyhow!(
            "a cache file under {} could not be checked, so detection cannot tell which slices exist: {}",
            cache_dir.display(),
            error
        )
    })
}

/// The detection report's `slice_sizes`: the byte sizes in ascending order, comma separated;
/// None when no ranged file was found.
fn slice_sizes_label(slice_sizes: &BTreeSet<u64>) -> Option<String> {
    (!slice_sizes.is_empty()).then(|| {
        slice_sizes
            .iter()
            .map(u64::to_string)
            .collect::<Vec<_>>()
            .join(",")
    })
}

/// Group evicted-download URL records by download id, lowercasing the cache-hash service once
/// so probes hash with the same normalization as every other matcher.
fn group_evicted_records(records: &[EvictedDownloadUrl]) -> HashMap<i64, Vec<(String, String)>> {
    let mut grouped: HashMap<i64, Vec<(String, String)>> = HashMap::new();
    for record in records {
        grouped.entry(record.download_id).or_default().push((
            cache_utils::service_name_lowercase(&record.cache_service),
            record.url.clone(),
        ));
    }
    grouped
}

/// Ids of evicted downloads with at least one of their own slices present in the cache index —
/// affirmative disk evidence that the row re-cached (or was never really gone). Any-hit is
/// enough: one present slice proves bytes are on disk, so `any` short-circuits instead of
/// collecting every slice. Ids are sorted for deterministic updates and logs.
pub(crate) fn unevict_candidates_with_index(
    records: &[EvictedDownloadUrl],
    cache_files_index: &HashMap<u128, u64>,
    slice_sizes: &[u64],
) -> Vec<i64> {
    let mut ids: Vec<i64> = group_evicted_records(records)
        .into_iter()
        .filter(|(_, urls)| {
            urls.par_iter().any(|(service, url)| {
                !url_digests_in_index(service, url, cache_files_index, slice_sizes)
                    .files
                    .is_empty()
            })
        })
        .map(|(download_id, _)| download_id)
        .collect();
    ids.sort_unstable();
    ids
}

/// Filesystem twin of `unevict_candidates_with_index` for incremental scans (no index built).
/// The probe of one download stops at its first present file or its first failed check.
pub(crate) fn unevict_candidates_incremental(
    records: &[EvictedDownloadUrl],
    cache_dir: &Path,
    slice_sizes: &[u64],
) -> Result<Vec<i64>> {
    let mut ids: Vec<i64> = Vec::new();
    for (download_id, urls) in group_evicted_records(records) {
        let probe = urls
            .par_iter()
            .map(|(service, url)| {
                url_paths_on_disk(cache_dir, service, url, slice_sizes)
                    .map(|found| !found.files.is_empty())
            })
            .find_first(|present| !matches!(present, Ok(false)));
        match probe {
            Some(Err(error)) => return Err(error),
            Some(Ok(_)) => ids.push(download_id),
            None => {}
        }
    }
    ids.sort_unstable();
    Ok(ids)
}

fn total_size_from_index(
    found_files: &HashSet<u128>,
    cache_files_index: &HashMap<u128, u64>,
) -> u64 {
    found_files
        .iter()
        .filter_map(|digest| cache_files_index.get(digest).copied())
        .sum()
}

/// The digests this row is the first in the scan to claim, recorded in `claimed` so a later row
/// matching the same physical file does not size it a second time. One file's bytes therefore
/// land on exactly one row, while every row that matched the file still reports it in
/// `cache_files_found` - the count stays "slices this row's own URLs matched".
fn claim_first(found_files: &HashSet<u128>, claimed: &mut HashSet<u128>) -> HashSet<u128> {
    found_files
        .iter()
        .filter(|digest| claimed.insert(**digest))
        .copied()
        .collect()
}

/// Filesystem twin of `claim_first` for incremental runs, which build no index and so have only
/// the probed paths. A probe candidate is always written at `{last_2}/{middle_2}/{md5}` under
/// the cache root by `calculate_cache_path*` / `hash_to_path`, in both key schemes, so its own
/// place in that layout yields the digest. Same first-claimant rule: nothing downstream
/// deduplicates a slice two rows share, so it has to happen here.
fn claim_first_on_disk(
    found_files: &HashSet<PathBuf>,
    cache_dir: &Path,
    claimed: &mut HashSet<u128>,
) -> HashSet<PathBuf> {
    found_files
        .iter()
        .filter(|path| {
            cache_utils::strict_cache_file_digest(cache_dir, path.as_path())
                .is_some_and(|digest| claimed.insert(digest))
        })
        .cloned()
        .collect()
}

pub(crate) fn detect_service_cache_info(
    service_name: &str,
    service_urls: &[ServiceUrl],
    cache_files_index: &HashMap<u128, u64>,
    slice_sizes: &[u64],
    claimed: &mut HashSet<u128>,
    counter: &AtomicUsize,
) -> ServiceCacheInfo {
    let found_files =
        match_files_with_index_tracked(service_urls, cache_files_index, slice_sizes, counter)
            .files;
    let owned_files = claim_first(&found_files, claimed);
    let total_size = total_size_from_index(&owned_files, cache_files_index);
    let sample_urls =
        cache_utils::sorted_sample_urls(service_urls.iter().map(|(_, url, _)| url.as_str()), 5);

    ServiceCacheInfo {
        service_name: service_name.to_string(),
        cache_files_found: found_files.len(),
        total_size_bytes: total_size,
        sample_urls,
    }
}

pub(crate) fn detect_service_cache_info_incremental(
    service_name: &str,
    service_urls: &[ServiceUrl],
    cache_dir: &Path,
    slice_sizes: &[u64],
    claimed: &mut HashSet<u128>,
    counter: &AtomicUsize,
) -> Result<ServiceCacheInfo> {
    let found_files =
        match_files_in_cache_tracked(service_urls, cache_dir, slice_sizes, counter)?.files;
    let owned_files = claim_first_on_disk(&found_files, cache_dir, claimed);
    let total_size = cache_utils::total_size_from_filesystem(&owned_files);
    let sample_urls =
        cache_utils::sorted_sample_urls(service_urls.iter().map(|(_, url, _)| url.as_str()), 5);

    Ok(ServiceCacheInfo {
        service_name: service_name.to_string(),
        cache_files_found: found_files.len(),
        total_size_bytes: total_size,
        sample_urls,
    })
}

fn build_steam_game_cache_info(
    inputs: SteamGameInputs,
    cache_files_found: usize,
    total_size_bytes: u64,
    slice_sizes: &BTreeSet<u64>,
) -> GameCacheInfo {
    let sample_urls = cache_utils::sorted_sample_urls(
        inputs.service_urls.iter().map(|(_, url, _)| url.as_str()),
        5,
    );

    GameCacheInfo {
        steam_app_id: inputs.steam_app_id,
        game_name: inputs.game_name,
        is_unresolved_depot: inputs.is_unresolved_depot,
        cache_files_found,
        total_size_bytes,
        depot_ids: inputs.depot_ids.into_iter().collect(),
        sample_urls,
        service: None,
        epic_app_id: None,
        battle_net_app_id: None,
        riot_app_id: None,
        xbox_app_id: None,
        slice_sizes: slice_sizes_label(slice_sizes),
    }
}

pub(crate) fn detect_steam_game_cache_info(
    records: &[DownloadRecord],
    cache_files_index: &HashMap<u128, u64>,
    slice_sizes: &[u64],
    claimed: &mut HashSet<u128>,
) -> Result<GameCacheInfo> {
    let inputs = collect_steam_game_inputs(records)?;
    let matched = match_files_with_index(&inputs.service_urls, cache_files_index, slice_sizes);
    let owned_files = claim_first(&matched.files, claimed);
    let total_size = total_size_from_index(&owned_files, cache_files_index);

    Ok(build_steam_game_cache_info(
        inputs,
        matched.files.len(),
        total_size,
        &matched.slice_sizes,
    ))
}

pub(crate) fn detect_steam_game_cache_info_incremental(
    records: &[DownloadRecord],
    cache_dir: &Path,
    slice_sizes: &[u64],
    claimed: &mut HashSet<u128>,
) -> Result<GameCacheInfo> {
    let inputs = collect_steam_game_inputs(records)?;
    let matched = match_files_in_cache(&inputs.service_urls, cache_dir, slice_sizes)?;
    let owned_files = claim_first_on_disk(&matched.files, cache_dir, claimed);
    let total_size = cache_utils::total_size_from_filesystem(&owned_files);

    Ok(build_steam_game_cache_info(
        inputs,
        matched.files.len(),
        total_size,
        &matched.slice_sizes,
    ))
}

fn build_epic_game_cache_info(
    epic_app_id: &str,
    game_name: &str,
    service_urls: &[ServiceUrl],
    cache_files_found: usize,
    total_size_bytes: u64,
    slice_sizes: &BTreeSet<u64>,
) -> GameCacheInfo {
    let sample_urls =
        cache_utils::sorted_sample_urls(service_urls.iter().map(|(_, url, _)| url.as_str()), 5);

    GameCacheInfo {
        steam_app_id: 0,
        game_name: game_name.to_string(),
        is_unresolved_depot: false,
        cache_files_found,
        total_size_bytes,
        depot_ids: Vec::new(),
        sample_urls,
        service: Some("epicgames".to_string()),
        epic_app_id: Some(epic_app_id.to_string()),
        battle_net_app_id: None,
        riot_app_id: None,
        xbox_app_id: None,
        slice_sizes: slice_sizes_label(slice_sizes),
    }
}

pub(crate) fn detect_epic_game_cache_info(
    epic_app_id: &str,
    game_name: &str,
    service_urls: &[ServiceUrl],
    cache_files_index: &HashMap<u128, u64>,
    slice_sizes: &[u64],
    claimed: &mut HashSet<u128>,
) -> GameCacheInfo {
    let matched = match_files_with_index(service_urls, cache_files_index, slice_sizes);
    let owned_files = claim_first(&matched.files, claimed);
    let total_size = total_size_from_index(&owned_files, cache_files_index);

    build_epic_game_cache_info(
        epic_app_id,
        game_name,
        service_urls,
        matched.files.len(),
        total_size,
        &matched.slice_sizes,
    )
}

pub(crate) fn detect_epic_game_cache_info_incremental(
    epic_app_id: &str,
    game_name: &str,
    service_urls: &[ServiceUrl],
    cache_dir: &Path,
    slice_sizes: &[u64],
    claimed: &mut HashSet<u128>,
) -> Result<GameCacheInfo> {
    let matched = match_files_in_cache(service_urls, cache_dir, slice_sizes)?;
    let owned_files = claim_first_on_disk(&matched.files, cache_dir, claimed);
    let total_size = cache_utils::total_size_from_filesystem(&owned_files);

    Ok(build_epic_game_cache_info(
        epic_app_id,
        game_name,
        service_urls,
        matched.files.len(),
        total_size,
        &matched.slice_sizes,
    ))
}

/// Build a `GameCacheInfo` for a named game (Blizzard/Riot). As for Epic, the
/// SteamAppId stays 0 (no synthetic id — banners are found by game key); `epic_app_id` is None.
/// `service` carries the owning service ("blizzard"/"riot") so removal can scope by it.
fn build_named_game_cache_info(
    service: &str,
    game_name: &str,
    service_urls: &[ServiceUrl],
    cache_files_found: usize,
    total_size_bytes: u64,
    slice_sizes: &BTreeSet<u64>,
) -> GameCacheInfo {
    let sample_urls =
        cache_utils::sorted_sample_urls(service_urls.iter().map(|(_, url, _)| url.as_str()), 5);

    GameCacheInfo {
        steam_app_id: 0,
        game_name: game_name.to_string(),
        is_unresolved_depot: false,
        cache_files_found,
        total_size_bytes,
        depot_ids: Vec::new(),
        sample_urls,
        service: Some(service.to_lowercase()),
        epic_app_id: None,
        battle_net_app_id: None,
        riot_app_id: None,
        xbox_app_id: None,
        slice_sizes: slice_sizes_label(slice_sizes),
    }
}

pub(crate) fn detect_named_game_cache_info(
    service: &str,
    game_name: &str,
    service_urls: &[ServiceUrl],
    cache_files_index: &HashMap<u128, u64>,
    slice_sizes: &[u64],
    claimed: &mut HashSet<u128>,
) -> GameCacheInfo {
    let matched = match_files_with_index(service_urls, cache_files_index, slice_sizes);
    let owned_files = claim_first(&matched.files, claimed);
    let total_size = total_size_from_index(&owned_files, cache_files_index);

    build_named_game_cache_info(
        service,
        game_name,
        service_urls,
        matched.files.len(),
        total_size,
        &matched.slice_sizes,
    )
}

pub(crate) fn detect_named_game_cache_info_incremental(
    service: &str,
    game_name: &str,
    service_urls: &[ServiceUrl],
    cache_dir: &Path,
    slice_sizes: &[u64],
    claimed: &mut HashSet<u128>,
) -> Result<GameCacheInfo> {
    let matched = match_files_in_cache(service_urls, cache_dir, slice_sizes)?;
    let owned_files = claim_first_on_disk(&matched.files, cache_dir, claimed);
    let total_size = cache_utils::total_size_from_filesystem(&owned_files);

    Ok(build_named_game_cache_info(
        service,
        game_name,
        service_urls,
        matched.files.len(),
        total_size,
        &matched.slice_sizes,
    ))
}

#[cfg(test)]
mod tests {
    use super::*;

    const ONE_MIB: &[u64] = &[cache_utils::DEFAULT_SLICE_SIZE];
    use crate::cache_detect_queries::NamedDownloadRecord;
    use std::fs;

    /// Same-service record (Blizzard/Riot): identity service == cache-hash service.
    fn rec(
        service: &str,
        game_name: &str,
        game_key: &str,
        url: &str,
        bytes: i64,
    ) -> NamedDownloadRecord {
        rec_split(service, service, game_name, game_key, url, bytes)
    }

    /// Split record (Xbox): identity service differs from the cache-hash (LogEntries) service.
    fn rec_split(
        service: &str,
        cache_service: &str,
        game_name: &str,
        game_key: &str,
        url: &str,
        bytes: i64,
    ) -> NamedDownloadRecord {
        NamedDownloadRecord {
            service: service.to_string(),
            cache_service: cache_service.to_string(),
            game_name: game_name.to_string(),
            url: url.to_string(),
            bytes_served: bytes,
            game_key: game_key.to_string(),
            newest_id: 0,
        }
    }

    /// Record that carries its newest download id.
    fn rec_keyed(
        service: &str,
        game_name: &str,
        game_key: &str,
        newest_id: i64,
        url: &str,
    ) -> NamedDownloadRecord {
        NamedDownloadRecord {
            newest_id,
            ..rec(service, game_name, game_key, url, 100)
        }
    }

    /// The one group of `service` whose key is `game_key`.
    fn keyed_group<'a>(
        grouped: &'a HashMap<String, (String, String, Vec<ServiceUrl>, String)>,
        game_key: &str,
    ) -> &'a (String, String, Vec<ServiceUrl>, String) {
        let matches: Vec<_> = grouped
            .values()
            .filter(|group| group.3 == game_key)
            .collect();
        assert_eq!(matches.len(), 1, "one group carries key {game_key}");
        matches[0]
    }

    #[test]
    fn a_renamed_game_is_one_group_under_its_newest_name() {
        let records = vec![
            rec_keyed("blizzard", "Overwatch", "pro", 10, "http://b/old"),
            rec_keyed("blizzard", "Overwatch 2", "pro", 20, "http://b/new"),
        ];
        let grouped = group_named_records(&records);
        assert_eq!(grouped.len(), 1);
        let group = keyed_group(&grouped, "pro");
        assert_eq!(group.1, "Overwatch 2");
        assert_eq!(group.2.len(), 2);
    }

    #[test]
    fn two_keys_are_two_groups() {
        let records = vec![
            rec_keyed("blizzard", "World of Warcraft", "wow", 1, "http://b/wow"),
            rec_keyed("blizzard", "World of Warcraft Classic", "wowf", 2, "http://b/wowf"),
        ];
        let grouped = group_named_records(&records);
        assert_eq!(grouped.len(), 2);
        keyed_group(&grouped, "wow");
        keyed_group(&grouped, "wowf");
    }

    #[test]
    fn two_editions_sharing_a_title_are_two_groups() {
        let records = vec![
            NamedDownloadRecord {
                newest_id: 1,
                ..rec_split("xbox", "wsus", "Halo", "9N1", "http://x/one", 100)
            },
            NamedDownloadRecord {
                newest_id: 2,
                ..rec_split("xbox", "wsus", "Halo", "9N2", "http://x/two", 100)
            },
        ];
        let grouped = group_named_records(&records);
        assert_eq!(grouped.len(), 2);
        assert_eq!(keyed_group(&grouped, "9N1").1, "Halo");
        assert_eq!(keyed_group(&grouped, "9N2").1, "Halo");
    }

    #[test]
    fn named_key_is_service_lowercased_plus_key() {
        // Service is lowercased; game key preserved verbatim.
        assert_eq!(named_game_key("Blizzard", "fore"), "blizzard\u{1}fore");
        assert_eq!(named_game_key("blizzard", "fore"), "blizzard\u{1}fore");
    }

    #[test]
    fn group_named_records_keeps_distinct_games_separate() {
        // Same game under two services must NOT collapse (Blizzard "X" vs Riot "X").
        let records = vec![
            rec("Blizzard", "Diablo", "d1", "http://b/1", 100),
            rec("Blizzard", "Diablo", "d1", "http://b/2", 200),
            rec("riot", "Diablo", "d1", "http://r/1", 50),
            rec("blizzard", "Overwatch", "pro", "http://b/3", 300),
        ];
        let grouped = group_named_records(&records);
        // 3 distinct (service, game) keys.
        assert_eq!(grouped.len(), 3);

        let blizz_diablo = grouped
            .get(&named_game_key("blizzard", "d1"))
            .expect("blizzard diablo present");
        assert_eq!(blizz_diablo.0, "blizzard");
        assert_eq!(blizz_diablo.1, "Diablo");
        assert_eq!(blizz_diablo.2.len(), 2);

        let riot_diablo = grouped
            .get(&named_game_key("riot", "d1"))
            .expect("riot diablo present");
        assert_eq!(riot_diablo.0, "riot");
        assert_eq!(riot_diablo.2.len(), 1);
    }

    #[test]
    fn group_named_records_splits_identity_from_cache_hash_service() {
        // Xbox: identity service = `xbox` (keys the game + the removal gate), but cache files are
        // hashed under the LogEntries service `wsus`. The grouped key + identity service must be
        // `xbox`, while every ServiceUrl tuple must carry `wsus` so the cache lookup hashes correctly.
        let records = vec![
            rec_split(
                "xbox",
                "wsus",
                "Halo Infinite",
                "9NP1P1WFS0LB",
                "http://x/filestreamingservice/files/abc",
                100,
            ),
            rec_split(
                "xbox",
                "wsus",
                "Halo Infinite",
                "9NP1P1WFS0LB",
                "http://x/filestreamingservice/files/def",
                200,
            ),
        ];
        let grouped = group_named_records(&records);
        assert_eq!(grouped.len(), 1);

        let halo = grouped
            .get(&named_game_key("xbox", "9NP1P1WFS0LB"))
            .expect("xbox halo present");
        // Identity service drives detection + removal.
        assert_eq!(halo.0, "xbox");
        assert_eq!(halo.1, "Halo Infinite");
        assert_eq!(halo.2.len(), 2);
        // Every ServiceUrl tuple hashes under the cache-hash service, NOT the identity.
        for (cache_service, _url, _bytes) in &halo.2 {
            assert_eq!(cache_service, "wsus");
        }
    }

    /// Build an index keyed by file-name digest containing the first `n_slices` ranged slices of
    /// (service, url), each `slice_size` bytes. Mirrors how the real on-disk index is keyed.
    fn build_multi_slice_index(
        service: &str,
        url: &str,
        n_slices: usize,
        slice_size: u64,
    ) -> HashMap<u128, u64> {
        let mut index = HashMap::new();
        for chunk in 0..n_slices {
            let start = chunk as u64 * cache_utils::DEFAULT_SLICE_SIZE;
            let end = start + cache_utils::DEFAULT_SLICE_SIZE - 1;
            let key = format!(
                "{}{}bytes={}-{}",
                cache_utils::service_name_lowercase(service),
                cache_utils::nginx_cache_uri(url),
                start,
                end
            );
            index.insert(cache_utils::calculate_md5_digest(&key), slice_size);
        }
        index
    }

    /// THE undercount regression gate: a range-served object spanning MANY 1 MiB slices under a
    /// SINGLE url must be counted as ALL its present slices (size = sum of every present slice),
    /// even though `bytes_served` (MAX per URL) is only ~one slice. The old `.find_map` early-exit
    /// stopped at the first slice → ~250x undercount; this proves the collect-all walk fixes it.
    #[test]
    fn multi_slice_url_counts_all_present_slices_not_just_first() {
        let service = "blizzard";
        let url = "/tpr/bnt001/data/05/d6/05d6a7b8c9d0e1f2a3b4c5d6e7f8a9b0";
        let n_slices = 100usize; // 100 contiguous 1 MiB slices, like a TACT archive
        let slice_size = cache_utils::DEFAULT_SLICE_SIZE;
        let index = build_multi_slice_index(service, url, n_slices, slice_size);

        // bytes_served is a SINGLE range (~1 MiB) — exactly the range-served undercount trigger.
        let service_urls: Vec<ServiceUrl> =
            vec![(service.to_string(), url.to_string(), slice_size as i64)];

        let found = match_files_with_index(&service_urls, &index, ONE_MIB).files;
        assert_eq!(
            found.len(),
            n_slices,
            "all {} present slices must be found, not just the first",
            n_slices
        );

        let total = total_size_from_index(&found, &index);
        assert_eq!(
            total,
            n_slices as u64 * slice_size,
            "total size must be the SUM of all present slices"
        );
    }

    #[test]
    fn each_game_reports_the_slice_size_of_its_own_files() {
        let service = "blizzard";
        let eight_mib = 8 * cache_utils::DEFAULT_SLICE_SIZE;
        let mut index: HashMap<u128, u64> = HashMap::new();
        for (url, slice_size, count) in [("/tpr/eight", eight_mib, 3u64), ("/tpr/one", cache_utils::DEFAULT_SLICE_SIZE, 2)] {
            for chunk in 0..count {
                let start = chunk * slice_size;
                let key = format!("{service}{url}bytes={start}-{}", start + slice_size - 1);
                index.insert(cache_utils::calculate_md5_digest(&key), slice_size);
            }
        }
        let urls = |list: &[&str]| -> Vec<ServiceUrl> {
            list.iter()
                .map(|url| (service.to_string(), url.to_string(), 1))
                .collect()
        };
        let mut claimed: HashSet<u128> = HashSet::new();

        let eight = detect_named_game_cache_info(service, "Eight", &urls(&["/tpr/eight"]), &index, ONE_MIB, &mut claimed);
        let one = detect_named_game_cache_info(service, "One", &urls(&["/tpr/one"]), &index, ONE_MIB, &mut claimed);
        let mixed = detect_named_game_cache_info(
            service,
            "Mixed",
            &urls(&["/tpr/eight", "/tpr/one"]),
            &index,
            ONE_MIB,
            &mut HashSet::new(),
        );

        assert_eq!(eight.cache_files_found, 3);
        assert_eq!(eight.total_size_bytes, 3 * eight_mib);
        assert_eq!(eight.slice_sizes.as_deref(), Some("8388608"));
        assert_eq!(one.cache_files_found, 2);
        assert_eq!(one.slice_sizes.as_deref(), Some("1048576"));
        assert_eq!(mixed.cache_files_found, 5);
        assert_eq!(mixed.slice_sizes.as_deref(), Some("1048576,8388608"));
    }

    /// Two rows whose URLs resolve to the SAME physical slices: the first to claim them reports
    /// the bytes and the second reports none, so a shared file is never counted twice in the
    /// scan-wide total. Both rows still report the file count their own URLs matched.
    #[test]
    fn a_slice_claimed_by_an_earlier_row_counts_once() {
        let service = "blizzard";
        let url = "/tpr/bnt001/data/05/d6/05d6a7b8c9d0e1f2a3b4c5d6e7f8a9b0";
        let n_slices = 100usize;
        let slice_size = cache_utils::DEFAULT_SLICE_SIZE;
        let index = build_multi_slice_index(service, url, n_slices, slice_size);
        let service_urls: Vec<ServiceUrl> =
            vec![(service.to_string(), url.to_string(), slice_size as i64)];

        let mut claimed: HashSet<u128> = HashSet::new();
        let first =
            detect_named_game_cache_info(service, "Overwatch", &service_urls, &index, ONE_MIB, &mut claimed);
        let second =
            detect_named_game_cache_info(service, "Diablo", &service_urls, &index, ONE_MIB, &mut claimed);

        assert_eq!(first.cache_files_found, n_slices);
        assert_eq!(first.total_size_bytes, n_slices as u64 * slice_size);
        assert_eq!(second.cache_files_found, n_slices);
        assert_eq!(second.total_size_bytes, 0);
        assert_eq!(claimed.len(), n_slices);
    }

    /// The incremental twin of the test above. An incremental run builds no index and probes the
    /// filesystem, and it must dedupe a shared slice the same way: two rows scanned in one run
    /// would otherwise both report the same bytes, and the disk-summary refresh no longer walks
    /// the cache to take one of the copies back out.
    #[test]
    fn an_incremental_row_does_not_re_count_a_slice_an_earlier_row_claimed() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let service = "blizzard";
        let url = "/tpr/bnt001/data/aa/bb/shared-incremental-archive";
        let slice_size = 41u64;
        // Real files at the digests the index fixture computes, so the fs probe walks the same
        // three slices the index-backed probe would find.
        let mut on_disk = 0;
        for digest in build_multi_slice_index(service, url, 3, slice_size).keys() {
            let path = cache_utils::cache_path_for_digest(&root, *digest);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(&path, vec![b'x'; slice_size as usize]).unwrap();
            on_disk += cache_utils::allocated_size(&fs::metadata(&path).unwrap());
        }
        let service_urls: Vec<ServiceUrl> = vec![(service.to_string(), url.to_string(), 0)];

        let mut claimed: HashSet<u128> = HashSet::new();
        let first = detect_named_game_cache_info_incremental(
            service,
            "Overwatch",
            &service_urls,
            &root,
            ONE_MIB,
            &mut claimed,
        )
        .unwrap();
        let second = detect_named_game_cache_info_incremental(
            service,
            "Diablo",
            &service_urls,
            &root,
            ONE_MIB,
            &mut claimed,
        )
        .unwrap();

        assert_eq!(first.cache_files_found, 3);
        assert_eq!(first.total_size_bytes, on_disk);
        assert_eq!(second.cache_files_found, 3);
        assert_eq!(second.total_size_bytes, 0);
        assert_eq!(claimed.len(), 3);
    }

    /// A linked 2-hex cache folder whose disk is not mounted may still hold the game's files, so
    /// an incremental run must fail rather than report the game smaller or leave it evicted.
    #[cfg(unix)]
    #[test]
    fn an_unmounted_linked_cache_folder_fails_incremental_detection() {
        use std::os::unix::fs::symlink;
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("cache");
        let service = "blizzard";
        let url = "/tpr/bnt001/data/aa/bb/unmounted-archive";
        let no_range = cache_utils::calculate_cache_path_no_range(&root, service, url);
        let folder = root.join(no_range.strip_prefix(&root).unwrap().components().next().unwrap());
        fs::create_dir_all(&root).unwrap();
        symlink(temp.path().join("unmounted-disk"), &folder).unwrap();
        let service_urls: Vec<ServiceUrl> = vec![(service.to_string(), url.to_string(), 0)];

        let game = format!(
            "{:?}",
            detect_named_game_cache_info_incremental(
                service,
                "Overwatch",
                &service_urls,
                &root,
                ONE_MIB,
                &mut HashSet::new(),
            )
        );
        let evicted = vec![EvictedDownloadUrl {
            download_id: 7,
            cache_service: service.to_string(),
            url: url.to_string(),
        }];
        let ids = format!("{:?}", unevict_candidates_incremental(&evicted, &root, ONE_MIB));

        assert!(game.starts_with("Err(") && game.contains("has no target"), "{game}");
        assert!(ids.starts_with("Err(") && ids.contains("has no target"), "{ids}");
    }

    fn steam_record(steam_app_id: u32, url: &str) -> DownloadRecord {
        DownloadRecord {
            service: "steam".to_string(),
            steam_app_id,
            game_name: format!("Game {steam_app_id}"),
            url: url.to_string(),
            depot_id: None,
            bytes_served: 0,
            is_unresolved_depot: false,
        }
    }

    /// Per-game (app id, reported bytes) for two games sharing every slice of `url`, run through
    /// the production claim order after filling the map `first` then `second`.
    fn shared_slice_sizes(
        first: u32,
        second: u32,
        url: &str,
        index: &HashMap<u128, u64>,
    ) -> Vec<(u32, u64)> {
        let mut games_map: HashMap<u32, Vec<DownloadRecord>> = HashMap::new();
        games_map.insert(first, vec![steam_record(first, url)]);
        games_map.insert(second, vec![steam_record(second, url)]);

        let mut claimed: HashSet<u128> = HashSet::new();
        games_in_claim_order(games_map)
            .into_iter()
            .map(|(steam_app_id, records)| {
                let info = detect_steam_game_cache_info(&records, index, ONE_MIB, &mut claimed).unwrap();
                (steam_app_id, info.total_size_bytes)
            })
            .collect()
    }

    /// The unresolved-depot flag set where the depot-only branch builds the placeholder name
    /// reaches the serialized row the host saves, under the name the host reads.
    #[test]
    fn an_unresolved_depot_row_is_flagged_on_the_wire() {
        let mut unresolved = steam_record(5001, "/depot/5001/chunk/aa");
        unresolved.is_unresolved_depot = true;
        let mapped = steam_record(440, "/depot/441/chunk/aa");
        let index: HashMap<u128, u64> = HashMap::new();
        let mut claimed: HashSet<u128> = HashSet::new();

        let unresolved_row =
            detect_steam_game_cache_info(&[unresolved], &index, ONE_MIB, &mut claimed).unwrap();
        let mapped_row =
            detect_steam_game_cache_info(&[mapped], &index, ONE_MIB, &mut claimed).unwrap();

        assert_eq!(
            serde_json::to_value(&unresolved_row).unwrap()["is_unresolved_depot"],
            serde_json::json!(true)
        );
        assert_eq!(
            serde_json::to_value(&mapped_row).unwrap()["is_unresolved_depot"],
            serde_json::json!(false)
        );
    }

    /// The lower app id claims the shared slices no matter which way the game map was filled.
    /// Iterating the map directly would hand the bytes to a different game between runs, and the
    /// disk summary would move bytes between two games nothing about the cache had changed.
    #[test]
    fn shared_slices_go_to_the_same_game_whichever_way_the_map_was_filled() {
        let url = "/depot/441/chunk/aa";
        let slice_size = cache_utils::DEFAULT_SLICE_SIZE;
        let index = build_multi_slice_index("steam", url, 3, slice_size);
        let expected = vec![(441u32, 3 * slice_size), (442u32, 0u64)];

        assert_eq!(shared_slice_sizes(441, 442, url, &index), expected);
        assert_eq!(shared_slice_sizes(442, 441, url, &index), expected);
    }

    /// The walk must bridge a small partial-eviction hole (gap < CONSECUTIVE_MISS_LIMIT) and still
    /// count slices on the far side of the gap.
    #[test]
    fn multi_slice_walk_bridges_small_eviction_holes() {
        let service = "riot";
        let url = "/channels/public/bundles/ABCDEF.bundle";
        let slice_size = cache_utils::DEFAULT_SLICE_SIZE;
        // Present slices 0..3, a 2-slice hole (3,4 absent), then 5..8 present → 7 present total.
        let mut index = build_multi_slice_index(service, url, 9, slice_size);
        for chunk in [3usize, 4usize] {
            let start = chunk as u64 * cache_utils::DEFAULT_SLICE_SIZE;
            let end = start + cache_utils::DEFAULT_SLICE_SIZE - 1;
            let digest = cache_utils::calculate_md5_digest(&format!(
                "{}{}bytes={}-{}",
                service,
                cache_utils::nginx_cache_uri(url),
                start,
                end
            ));
            index.remove(&digest);
        }

        let service_urls: Vec<ServiceUrl> = vec![(service.to_string(), url.to_string(), 0)];
        let found = match_files_with_index(&service_urls, &index, ONE_MIB).files;
        assert_eq!(
            found.len(),
            7,
            "walk must bridge the 2-slice hole and count slices 0-2 and 5-8"
        );
    }

    fn evicted(download_id: i64, cache_service: &str, url: &str) -> EvictedDownloadUrl {
        EvictedDownloadUrl {
            download_id,
            cache_service: cache_service.to_string(),
            url: url.to_string(),
        }
    }

    /// Un-evict is per-download: only downloads with at least one of their own slices present in
    /// the index come back; downloads whose URLs are all absent stay evicted.
    #[test]
    fn unevict_candidates_returns_only_downloads_with_files_present() {
        let service = "riot";
        let cached_url = "/channels/public/bundles/CACHED.bundle";
        let gone_url = "/channels/public/bundles/GONE.bundle";
        let index =
            build_multi_slice_index(service, cached_url, 3, cache_utils::DEFAULT_SLICE_SIZE);

        let records = vec![
            evicted(1, service, cached_url),
            evicted(2, service, gone_url),
            // Download 3 mixes a gone URL with the cached one — one hit is enough.
            evicted(3, service, gone_url),
            evicted(3, service, cached_url),
        ];

        assert_eq!(unevict_candidates_with_index(&records, &index, ONE_MIB), vec![1, 3]);
        assert!(unevict_candidates_with_index(&records, &HashMap::new(), ONE_MIB).is_empty());
    }

    /// Xbox split: the record carries the cache-hash service (wsus), and the probe must hash
    /// under it — the same identity/hash split the named detection path uses.
    #[test]
    fn unevict_candidates_hash_under_cache_service() {
        let url = "/filestreamingservice/files/abc123";
        let index = build_multi_slice_index("wsus", url, 1, cache_utils::DEFAULT_SLICE_SIZE);
        assert_eq!(
            unevict_candidates_with_index(&[evicted(7, "wsus", url)], &index, ONE_MIB),
            vec![7]
        );
    }

    #[test]
    fn build_named_game_cache_info_keeps_app_id_zero_and_no_epic_id() {
        let info = build_named_game_cache_info(
            "Blizzard",
            "Diablo",
            &[("blizzard".to_string(), "http://b/1".to_string(), 0)],
            0,
            0,
            &BTreeSet::new(),
        );
        assert_eq!(info.steam_app_id, 0);
        assert_eq!(info.epic_app_id, None);
        assert_eq!(info.service.as_deref(), Some("blizzard"));
        assert!(info.depot_ids.is_empty());
        assert_eq!(info.game_name, "Diablo");
    }

    #[test]
    fn build_epic_game_cache_info_keeps_steam_app_id_zero() {
        let game = build_epic_game_cache_info(
            "e1",
            "Fortnite",
            &[("epicgames".to_string(), "http://e/1".to_string(), 0)],
            0,
            0,
            &BTreeSet::new(),
        );
        assert_eq!(game.steam_app_id, 0);
        assert_eq!(game.epic_app_id.as_deref(), Some("e1"));
    }
}
