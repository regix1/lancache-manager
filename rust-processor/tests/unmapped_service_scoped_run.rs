// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! An unmapped-files run named for one service label counts and deletes only that label's files,
//! inside limits sized for that label alone, and reports the other labels as still on disk.
#![cfg(unix)]

mod ingest_run;

use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::{Duration, SystemTime};

use ingest_run::IngestSchema;
use lancache_processor::cache_structural_scanner::MIN_STABLE_AGE_SECONDS;
use lancache_processor::cache_utils;

/// A cache file named by the md5 of its own key, last changed long enough ago to be removable.
fn write_aged_file(cache: &Path, key: &str, body: &str) -> PathBuf {
    let path = cache_utils::cache_path_for_digest(cache, cache_utils::calculate_md5_digest(key));
    fs::create_dir_all(path.parent().unwrap()).unwrap();
    fs::write(&path, format!("KEY: {key}\n{body}")).unwrap();
    fs::File::options()
        .write(true)
        .open(&path)
        .unwrap()
        .set_modified(SystemTime::now() - Duration::from_secs(MIN_STABLE_AGE_SECONDS + 1))
        .unwrap();
    path
}

/// Runs a full detection of `cache` with `--unmapped-files` and the given extra arguments, and
/// returns its report.
fn run_detection(
    schema: &IngestSchema,
    temp: &Path,
    name: &str,
    extra: &[String],
) -> Result<serde_json::Value, String> {
    let report_path = temp.join(format!("report-{name}.json"));
    let output = Command::new(env!("CARGO_BIN_EXE_cache_game_detect"))
        .arg(temp.join("cache"))
        .arg(&report_path)
        .arg("--slice-size")
        .arg(cache_utils::DEFAULT_SLICE_SIZE.to_string())
        .args(extra)
        .env("DATABASE_URL", schema.scoped_database_url())
        .output()
        .map_err(|err| format!("spawn cache_game_detect {name}: {err}"))?;
    if !output.status.success() {
        let stderr = String::from_utf8_lossy(&output.stderr);
        return Err(format!("cache_game_detect {name} failed:\n{stderr}"));
    }
    let bytes = fs::read(&report_path).map_err(|err| format!("read report {name}: {err}"))?;
    serde_json::from_slice(&bytes).map_err(|err| format!("parse report {name}: {err}"))
}

fn group<'a>(groups: &'a serde_json::Value, service: &str) -> Option<&'a serde_json::Value> {
    groups
        .as_array()
        .expect("the report lists unmapped groups")
        .iter()
        .find(|row| row["service"] == service)
}

#[tokio::test]
async fn a_run_named_for_one_label_counts_and_deletes_only_that_label() {
    let schema = IngestSchema::create("unmapped_scoped_").await;
    sqlx::raw_sql(
        r#"
        CREATE TABLE "SteamDepotMappings" ("DepotId" BIGINT, "AppId" BIGINT, "AppName" TEXT, "DepotName" TEXT, "IsOwner" BOOLEAN, "Source" TEXT);
        CREATE TABLE "CachedGameDetections" ("SteamAppId" BIGINT);
        "#,
    )
    .execute(&schema.pool)
    .await
    .expect("create detection tables");

    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    let steam = [
        write_aged_file(&cache, "steam/depot/1/chunk/a", "aaa"),
        write_aged_file(&cache, "steam/depot/1/chunk/b", "bbbbb"),
    ];
    let epic = write_aged_file(&cache, "epicgames/Builds/e", "ccccccc");

    let unmapped_count = [
        "--unmapped-files".to_string(),
        "count".to_string(),
        "--unmapped-service".to_string(),
        "steam".to_string(),
    ];
    let counted = run_detection(&schema, temp.path(), "count", &unmapped_count);
    let steam_bytes = counted
        .as_ref()
        .ok()
        .and_then(|report| report["unmapped_eligible"].as_array())
        .and_then(|rows| rows.iter().find(|row| row["service"] == "steam"))
        .and_then(|row| row["total_bytes"].as_u64());

    // Limits sized for the steam label alone: a run that ignored the label would be over them.
    let removed = steam_bytes.map(|bytes| {
        let unmapped_remove = [
            "--unmapped-files".to_string(),
            "remove".to_string(),
            "--unmapped-service".to_string(),
            "steam".to_string(),
            "--max-files".to_string(),
            "2".to_string(),
            "--max-bytes".to_string(),
            bytes.to_string(),
        ];
        run_detection(&schema, temp.path(), "remove", &unmapped_remove)
    });
    schema.drop().await;

    let counted = counted.unwrap_or_else(|err| panic!("{err}"));
    let eligible = &counted["unmapped_eligible"];
    let steam_group = group(eligible, "steam")
        .unwrap_or_else(|| panic!("the count lists no steam group: {counted}"))
        .clone();
    assert_eq!(steam_group["file_count"], 2, "{counted}");
    assert!(
        group(eligible, "epicgames").is_none(),
        "a count named for steam also counted epicgames: {counted}"
    );

    let steam_bytes = steam_bytes.expect("the steam group reports total_bytes");
    let removed = removed
        .expect("the remove pass ran after the count")
        .unwrap_or_else(|err| panic!("{err}"));

    assert_eq!(removed["unmapped_over_limit"], false, "{removed}");
    assert_eq!(removed["unmapped_removed_files"], 2, "{removed}");
    assert_eq!(removed["unmapped_removed_bytes"], steam_bytes, "{removed}");
    for path in &steam {
        assert!(
            !path.exists(),
            "steam file {} stayed on disk: {removed}",
            path.display()
        );
    }
    assert!(
        epic.exists(),
        "the epicgames file was deleted by a run named for steam"
    );
    let remaining = &removed["unmapped_services"];
    assert_eq!(
        group(remaining, "epicgames").map(|row| row["file_count"].clone()),
        Some(serde_json::json!(1)),
        "{removed}"
    );
    assert!(group(remaining, "steam").is_none(), "{removed}");
}
