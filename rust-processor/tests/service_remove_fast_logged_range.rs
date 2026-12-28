// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A Fast service removal reaches a slice behind an eviction hole only through the byte range the
//! service's log rows recorded for it, so the service's URL query must return those ranges.
#![cfg(unix)]

mod ingest_run;

use std::fs;
use std::path::Path;
use std::process::Command;

use ingest_run::{IngestSchema, DATASOURCE};
use lancache_processor::cache_utils;

const SERVICE: &str = "wsus";
const URL: &str = "/c/msdownload/update/software/ranged-update.cab";

/// One Fast count run of the service remover; returns the files it found.
fn fast_count(schema: &IngestSchema, temp: &Path) -> Result<u64, String> {
    let logs = temp.join("logs");
    fs::create_dir_all(&logs).map_err(|err| format!("create logs dir: {err}"))?;
    let report_path = temp.join("report.json");
    let output = Command::new(env!("CARGO_BIN_EXE_cache_service_remove"))
        .arg(&logs)
        .arg(temp.join("cache"))
        .arg(SERVICE)
        .arg(&report_path)
        .arg(temp.join("progress.json"))
        .arg("--slice-size")
        .arg(cache_utils::DEFAULT_SLICE_SIZE.to_string())
        .arg("--datasource")
        .arg(DATASOURCE)
        .arg("--skip-db-delete")
        .arg("--count-only")
        .arg("--removal-mode")
        .arg("fast")
        .env("DATABASE_URL", schema.scoped_database_url())
        .output()
        .map_err(|err| format!("spawn cache_service_remove: {err}"))?;
    if !output.status.success() {
        let stderr = String::from_utf8_lossy(&output.stderr);
        return Err(format!("cache_service_remove failed:\n{stderr}"));
    }
    let report_bytes = fs::read(&report_path).map_err(|err| format!("read report: {err}"))?;
    let report: serde_json::Value =
        serde_json::from_slice(&report_bytes).map_err(|err| format!("parse report: {err}"))?;
    report["cache_files_found"]
        .as_u64()
        .ok_or_else(|| format!("report missing cache_files_found: {report}"))
}

#[tokio::test]
async fn a_fast_service_count_finds_the_slice_its_logged_range_names_behind_a_hole() {
    let schema = IngestSchema::create("service_fast_range_").await;
    let download = ingest_run::insert_download(&schema.pool, SERVICE, "", DATASOURCE).await;
    let slice_size = cache_utils::DEFAULT_SLICE_SIZE;
    let range = format!("bytes={}-{}", 12 * slice_size, 13 * slice_size - 1);
    // One slice served: the size alone would send the forward walk no further than slice 0.
    sqlx::query(
        r#"INSERT INTO "LogEntries" ("Timestamp", "ClientIp", "Service", "Method", "HttpRange", "Url", "StatusCode",
               "BytesServed", "CacheStatus", "DownloadId", "CreatedAt", "Datasource")
           VALUES (now(), '10.0.0.5', $1, 'GET', $2, $3, 206, $4, 'HIT', $5, now(), $6)"#,
    )
    .bind(SERVICE)
    .bind(&range)
    .bind(URL)
    .bind(slice_size as i64)
    .bind(download)
    .bind(DATASOURCE)
    .execute(&schema.pool)
    .await
    .expect("insert ranged log entry");

    let temp = tempfile::tempdir().unwrap();
    let base = cache_utils::object_key_base(SERVICE, URL).unwrap();
    let slice_12 = ingest_run::write_slice(&temp.path().join("cache"), &base, 12);

    let found = fast_count(&schema, temp.path());
    schema.drop().await;

    let found = found.unwrap_or_else(|err| panic!("{err}"));
    assert!(slice_12.exists());
    assert_eq!(
        found, 1,
        "a Fast count missed slice 12, which only the logged range {range} reaches"
    );
}
