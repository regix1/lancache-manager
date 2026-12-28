// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A named removal launched with `--key-index` saves the KEY headers its sweep read, and the next
//! removal on the same datasource reads that index instead of every header again.
#![cfg(unix)]

mod ingest_run;
mod program_events;

use std::fs;
use std::path::Path;
use std::process::Command;
use std::time::{Duration, SystemTime};

use ingest_run::{IngestSchema, BLIZZARD_URL, DATASOURCE, GAME_KEY};
use lancache_processor::cache_utils;

const SWEEP_STAGE_KEY: &str = "signalr.gameRemove.cache.sweeping";

/// One count run of the Blizzard remover with `--key-index`; returns the files it found and the
/// header counts of its sweep ticks.
fn count_with_key_index(
    schema: &IngestSchema,
    temp: &Path,
    name: &str,
    key_index: &Path,
) -> Result<(u64, Vec<u64>), String> {
    let logs = temp.join("logs");
    fs::create_dir_all(&logs).map_err(|err| format!("create logs dir: {err}"))?;
    let report_path = temp.join(format!("report-{name}.json"));
    let output = Command::new(env!("CARGO_BIN_EXE_cache_blizzard_remove"))
        .arg(&logs)
        .arg(temp.join("cache"))
        .arg("WoW Classic")
        .arg(&report_path)
        .arg(temp.join(format!("progress-{name}.json")))
        .arg("--game-key")
        .arg(GAME_KEY)
        .arg("--service")
        .arg("blizzard")
        .arg("--slice-size")
        .arg(cache_utils::DEFAULT_SLICE_SIZE.to_string())
        .arg("--datasource")
        .arg(DATASOURCE)
        .arg("--skip-db-delete")
        .arg("--count-only")
        .arg("--progress")
        .arg("--key-index")
        .arg(key_index)
        .env("DATABASE_URL", schema.scoped_database_url())
        .output()
        .map_err(|err| format!("spawn cache_blizzard_remove {name}: {err}"))?;
    if !output.status.success() {
        let stderr = String::from_utf8_lossy(&output.stderr);
        return Err(format!("cache_blizzard_remove {name} failed:\n{stderr}"));
    }

    let stdout = String::from_utf8_lossy(&output.stdout);
    let sweep_counts = program_events::json_lines(&stdout)
        .filter(|event| event["stageKey"] == SWEEP_STAGE_KEY)
        .map(|event| {
            event["context"]["count"]
                .as_u64()
                .ok_or_else(|| format!("sweep tick missing count in {name}: {event}"))
        })
        .collect::<Result<Vec<_>, _>>()?;
    let report_bytes = fs::read(&report_path).map_err(|err| format!("read report {name}: {err}"))?;
    let report: serde_json::Value = serde_json::from_slice(&report_bytes)
        .map_err(|err| format!("parse report {name}: {err}"))?;
    let found = report["cache_files_found"]
        .as_u64()
        .ok_or_else(|| format!("report {name} missing cache_files_found: {report}"))?;
    Ok((found, sweep_counts))
}

#[tokio::test]
async fn a_second_removal_with_the_same_key_index_reads_no_headers_it_already_indexed() {
    let schema = IngestSchema::create("named_key_index_").await;
    let download =
        ingest_run::insert_download(&schema.pool, "blizzard", GAME_KEY, DATASOURCE).await;
    ingest_run::insert_log_entry(&schema.pool, "blizzard", BLIZZARD_URL, download, DATASOURCE)
        .await;

    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    let base = cache_utils::object_key_base("blizzard", BLIZZARD_URL).unwrap();
    let mut files = vec![
        ingest_run::write_slice_zero(&cache, &base, 13 * cache_utils::DEFAULT_SLICE_SIZE),
        // Behind an eviction hole: only a KEY-header sweep reaches it.
        ingest_run::write_slice(&cache, &base, 12),
    ];
    // Other objects' files spread over many top-level folders, so the sweep ticks between them.
    let other =
        cache_utils::object_key_base("blizzard", "/tpr/wow/data/ef/01/other.index").unwrap();
    files.extend((0..40).map(|index| ingest_run::write_slice(&cache, &other, index)));
    // Older than the first run's walk, so the index answers for every one of them.
    for path in &files {
        fs::File::options()
            .write(true)
            .open(path)
            .unwrap()
            .set_modified(SystemTime::now() - Duration::from_secs(60))
            .unwrap();
    }

    let key_index = temp.path().join("cache-key-index-alpha.txt");
    let first = count_with_key_index(&schema, temp.path(), "first", &key_index);
    let index_written = key_index.exists();
    let second = if first.is_ok() {
        Some(count_with_key_index(&schema, temp.path(), "second", &key_index))
    } else {
        None
    };
    schema.drop().await;

    let (first_found, first_ticks) = first.unwrap_or_else(|err| panic!("{err}"));
    let (second_found, second_ticks) = second
        .expect("the second run executed after the first succeeded")
        .unwrap_or_else(|err| panic!("{err}"));

    assert_eq!(
        first_found, 2,
        "the first run missed a slice of the removed object"
    );
    assert!(
        index_written,
        "the first run saved no key index at {}",
        key_index.display()
    );
    assert!(
        first_ticks.iter().any(|&count| count > 0),
        "the first run's sweep read no headers: {first_ticks:?}"
    );
    assert_eq!(
        second_found, 2,
        "the run that reused the index missed a slice of the removed object"
    );
    assert!(!second_ticks.is_empty(), "the second run reported no sweep");
    assert!(
        second_ticks.iter().all(|&count| count == 0),
        "the second run read headers the index already held: {second_ticks:?}"
    );
}
