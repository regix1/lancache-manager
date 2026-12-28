// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! The cache walk's running count carries the exact bytes walked beside the GB it shows. The GB is
//! rounded to a tenth, so the manager adds earlier datasources to the exact bytes and rounds once;
//! adding to the rounded GB is what made the shown count drop between datasources.
#![cfg(target_os = "linux")]

mod program_events;

use std::fs;
use std::process::Command;

use lancache_processor::cache_utils;

const FILE_BYTES: usize = 3_000;

#[test]
fn a_walk_tick_carries_the_exact_bytes_it_walked() {
    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    let mut walked_bytes = 0;
    for digest in 1..=2_u128 {
        let path = cache_utils::cache_path_for_digest(&cache, digest);
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(&path, vec![b'x'; FILE_BYTES]).unwrap();
        // The walk counts the bytes a file takes on disk, not its length.
        walked_bytes += cache_utils::allocated_size(&fs::metadata(&path).unwrap());
    }

    let output = Command::new(env!("CARGO_BIN_EXE_cache_game_detect"))
        .arg(&cache)
        .arg(temp.path().join("report.json"))
        .arg("--progress")
        .output()
        .unwrap();
    let stdout = String::from_utf8_lossy(&output.stdout);
    let ticks: Vec<serde_json::Value> = program_events::json_lines(&stdout)
        .filter(|event| event["stageKey"] == "signalr.gameDetect.scan.counting")
        .collect();
    let last = ticks.last().unwrap_or_else(|| {
        panic!(
            "the detection wrote no walk tick\n{stdout}\n{}",
            String::from_utf8_lossy(&output.stderr)
        )
    });

    assert_eq!(
        last["context"]["bytesScanned"],
        serde_json::json!(walked_bytes),
        "the walk's last tick does not carry the exact bytes it walked: {last}"
    );
}
