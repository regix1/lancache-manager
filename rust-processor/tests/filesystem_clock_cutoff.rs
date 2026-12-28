// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! Verifies that cache mtime cutoffs and stability checks compare file mtimes against the
//! cache filesystem's own clock rather than the host wall clock.
#![cfg(all(unix, target_pointer_width = "64"))]

#[allow(dead_code)]
mod ingest_run;

use std::collections::HashMap;
use std::fs;
use std::path::Path;
use std::time::{Duration, SystemTime};

use chrono::Utc;
use ingest_run::{write_slice, write_slice_zero, BLIZZARD_URL, DATASOURCE};
use lancache_processor::cache_structural_scanner::{
    self, write_linux_v5_test_fixture, MIN_STABLE_AGE_SECONDS,
};
use lancache_processor::cache_utils::{self, CacheKeyScheme, FilesystemClock, DEFAULT_SLICE_SIZE};
use lancache_processor::removal_core::{collect_cache_digests_with_clock, SliceReach};

fn set_mtime(path: &Path, modified: SystemTime) {
    fs::File::options()
        .write(true)
        .open(path)
        .unwrap()
        .set_modified(modified)
        .unwrap();
}

#[test]
fn key_index_reuse_collects_late_slice_under_lagging_filesystem_clock() {
    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    let key_index = temp.path().join("cache-key-index.txt");
    let base = cache_utils::object_key_base("blizzard", BLIZZARD_URL).unwrap();

    let host_now = SystemTime::now();
    let lagging_fs_now = host_now - Duration::from_secs(30);

    let slice_0 = write_slice_zero(&cache, &base, 15 * DEFAULT_SLICE_SIZE);
    let slice_12 = write_slice(&cache, &base, 12);
    set_mtime(&slice_0, lagging_fs_now - Duration::from_secs(60));
    set_mtime(&slice_12, lagging_fs_now - Duration::from_secs(60));

    let mut url_data = HashMap::new();
    url_data.insert(
        ("blizzard".to_string(), BLIZZARD_URL.to_string()),
        15 * DEFAULT_SLICE_SIZE as i64,
    );
    let slice_sizes = [DEFAULT_SLICE_SIZE];
    let reach = SliceReach::SweepKeyHeaders {
        stage_key: "signalr.gameRemove.cache.sweeping",
        one_slice_size: true,
        key_index: Some((&key_index, DATASOURCE)),
    };

    let first = collect_cache_digests_with_clock(
        &cache,
        &url_data,
        CacheKeyScheme::Monolithic,
        &slice_sizes,
        reach,
        None,
        &|_, _| {},
        Some(lagging_fs_now),
    )
    .unwrap();
    assert_eq!(first.files.len(), 2);
    assert!(key_index.exists(), "first walk should write key index");

    // Late slice written after the walk started on the lagging share: mtime is 1s after
    // lagging_fs_now, yet still 29s behind host_now.
    let slice_13 = write_slice(&cache, &base, 13);
    set_mtime(&slice_13, lagging_fs_now + Duration::from_secs(1));

    let second = collect_cache_digests_with_clock(
        &cache,
        &url_data,
        CacheKeyScheme::Monolithic,
        &slice_sizes,
        reach,
        None,
        &|_, _| {},
        Some(lagging_fs_now + Duration::from_secs(2)),
    )
    .unwrap();
    assert_eq!(
        second.files.len(),
        3,
        "key-index reuse missed late slice 13 written after the lagging filesystem walk start"
    );
}

#[test]
fn structural_scan_skips_unstable_file_under_lagging_filesystem_clock() {
    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    // Structurally corrupt: claims Content-Length: 100 but only 4 payload bytes exist.
    let path = write_linux_v5_test_fixture(
        &cache,
        b"steam/lagging-share-fixture",
        b"HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\n",
        b"1234",
    );

    let scan_started_utc = Utc::now();
    let host_now = SystemTime::from(scan_started_utc);
    let lagging_fs_now = host_now - Duration::from_secs(30);
    // File mtime is 605s before host_now (appears stable on host clock) but only 575s before
    // lagging_fs_now (still below MIN_STABLE_AGE_SECONDS on the share's own clock).
    set_mtime(
        &path,
        host_now - Duration::from_secs(MIN_STABLE_AGE_SECONDS + 5),
    );

    let result = cache_structural_scanner::scan_with_filesystem_now(
        &cache,
        scan_started_utc,
        lagging_fs_now,
        None,
    )
    .unwrap();

    assert!(
        result.report.candidates.is_empty(),
        "structural scan flagged an active file as corrupt because it used host time instead of the lagging filesystem clock: {:?}",
        result.report.candidates
    );
}

#[test]
fn filesystem_clock_probe_reads_time_and_leaves_no_temp_files() {
    let temp = tempfile::tempdir().unwrap();
    let clock = FilesystemClock::probe(temp.path()).unwrap();
    let probed = clock.now();
    let host_now = SystemTime::now();
    let skew = probed
        .duration_since(host_now)
        .or_else(|_| host_now.duration_since(probed))
        .unwrap();
    assert!(
        skew < Duration::from_secs(10),
        "probed local filesystem clock differed from host clock by {skew:?}"
    );
    let entries: Vec<_> = fs::read_dir(temp.path())
        .unwrap()
        .map(|entry| entry.unwrap().file_name())
        .collect();
    assert!(
        entries.is_empty(),
        "FilesystemClock::probe left temporary files behind: {entries:?}"
    );
}
