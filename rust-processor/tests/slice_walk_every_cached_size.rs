// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A cache whose files use more than one slice size: every walk that lists an object's slices for
//! a count or a removal finds the object's slices at each size they are stored at, and a one-size
//! lookup answers from its first hit.

#[allow(dead_code)] // these tests use only its slice key and object URL, not its database schema
mod ingest_run;

use std::fs;
use std::path::Path;

use ingest_run::{slice_key, BLIZZARD_URL};
use lancache_processor::cache_utils;

const ONE_MIB: u64 = cache_utils::DEFAULT_SLICE_SIZE;
const FOUR_MIB: u64 = 4 * cache_utils::DEFAULT_SLICE_SIZE;
const EIGHT_MIB: u64 = 8 * cache_utils::DEFAULT_SLICE_SIZE;
const SERVICE: &str = "blizzard";

/// The number of files each slice walk finds for one object whose ranged slices `stored`
/// (slice size, slice index) are the only files in the cache, by walk name.
fn files_found_by_each_walk(
    stored: &[(u64, u64)],
    slice_sizes: &[u64],
) -> Vec<(&'static str, usize)> {
    let monolithic_base = format!("{SERVICE}{BLIZZARD_URL}");
    let bare_metal_base = cache_utils::bare_metal_object_key_base(SERVICE, BLIZZARD_URL)
        .expect("blizzard has a bare metal key");
    let keys: Vec<String> = [&monolithic_base, &bare_metal_base]
        .into_iter()
        .flat_map(|base| {
            stored
                .iter()
                .map(move |&(slice_size, index)| slice_key(base, slice_size, index))
        })
        .collect();
    let digests: Vec<u128> = keys
        .iter()
        .map(|key| cache_utils::calculate_md5_digest(key))
        .collect();
    let hashes: Vec<String> = keys
        .iter()
        .map(|key| cache_utils::calculate_md5(key))
        .collect();

    let temp = tempfile::tempdir().unwrap();
    let cache: &Path = temp.path();
    for &digest in &digests {
        let path = cache_utils::cache_path_for_digest(cache, digest);
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(&path, b"body").unwrap();
    }

    let digest_present =
        |digest: u128| Ok::<_, std::convert::Infallible>(digests.contains(&digest));
    let hash_present = |hash: &str| hashes.iter().any(|stored_hash| stored_hash == hash);

    let Ok(monolithic_digests) = cache_utils::existing_cache_digests_for_url(
        SERVICE,
        BLIZZARD_URL,
        slice_sizes,
        digest_present,
    );
    let Ok(bare_metal_digests) = cache_utils::existing_bare_metal_keyed_digests_for_url(
        SERVICE,
        BLIZZARD_URL,
        slice_sizes,
        digest_present,
    );
    vec![
        (
            "existing_cache_digests_for_url",
            monolithic_digests.files.len(),
        ),
        (
            "existing_cache_hashes_for_url",
            cache_utils::existing_cache_hashes_for_url(
                SERVICE,
                BLIZZARD_URL,
                slice_sizes,
                hash_present,
            )
            .len(),
        ),
        (
            "existing_cache_paths_for_url",
            cache_utils::existing_cache_paths_for_url(cache, SERVICE, BLIZZARD_URL, slice_sizes)
                .unwrap()
                .files
                .len(),
        ),
        (
            "existing_bare_metal_keyed_digests_for_url",
            bare_metal_digests.files.len(),
        ),
        (
            "existing_bare_metal_keyed_hashes_for_url",
            cache_utils::existing_bare_metal_keyed_hashes_for_url(
                SERVICE,
                BLIZZARD_URL,
                slice_sizes,
                hash_present,
            )
            .len(),
        ),
        (
            "existing_bare_metal_keyed_paths_for_url",
            cache_utils::existing_bare_metal_keyed_paths_for_url(
                cache,
                SERVICE,
                BLIZZARD_URL,
                slice_sizes,
            )
            .unwrap()
            .files
            .len(),
        ),
    ]
}

/// Walks that found another number of files than `expected`, with the number each found.
fn walks_that_missed_files(
    found: &[(&'static str, usize)],
    expected: usize,
) -> Vec<(&'static str, usize)> {
    assert!(!found.is_empty(), "no slice walk was checked");
    found
        .iter()
        .copied()
        .filter(|&(_, files)| files != expected)
        .collect()
}

/// On a cache sampled at 8 MiB and 1 MiB, an object has 8 MiB slices 0 to 2 and a 1 MiB slice 1
/// whose slice 0 was evicted. The removal must delete all four files.
#[test]
fn a_slice_at_the_second_listed_size_is_found_when_the_first_size_has_files() {
    let stored = [(EIGHT_MIB, 0), (EIGHT_MIB, 1), (EIGHT_MIB, 2), (ONE_MIB, 1)];

    let missed =
        walks_that_missed_files(&files_found_by_each_walk(&stored, &[EIGHT_MIB, ONE_MIB]), 4);

    assert!(
        missed.is_empty(),
        "these walks left the 1 MiB slice of an object with 8 MiB slices on disk (expected 4 files): {missed:?}"
    );
}

/// On a cache sampled at 8 MiB and 1 MiB, an object has 8 MiB slices 0 and 1 and 4 MiB slices
/// 0 and 1. The removal must delete all four files.
#[test]
fn a_slice_at_an_unlisted_power_of_two_is_found_beside_a_listed_size() {
    let stored = [(EIGHT_MIB, 0), (EIGHT_MIB, 1), (FOUR_MIB, 0), (FOUR_MIB, 1)];

    let missed =
        walks_that_missed_files(&files_found_by_each_walk(&stored, &[EIGHT_MIB, ONE_MIB]), 4);

    assert!(
        missed.is_empty(),
        "these walks left the 4 MiB slices of an object with 8 MiB slices on disk (expected 4 files): {missed:?}"
    );
}

/// The corruption scan picks one slice size per URL. Its first slice exists at 8 MiB, and the
/// check of the 1 MiB first slice fails (a permission error). The 8 MiB answer stands.
#[test]
fn a_failed_check_at_a_size_after_the_first_hit_does_not_fail_the_lookup() {
    let resolved = cache_utils::resolve_slice_size(&[EIGHT_MIB, ONE_MIB], |slice_size| {
        if slice_size == EIGHT_MIB {
            Ok(true)
        } else {
            Err("permission denied")
        }
    });

    assert_eq!(
        resolved,
        Ok((EIGHT_MIB, true)),
        "a failed check of a size the lookup does not use failed the lookup"
    );
}
