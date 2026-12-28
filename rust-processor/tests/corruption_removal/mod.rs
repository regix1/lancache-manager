// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A scan for a corrupted file and the removal of its log lines and rows, run with the real program as the host
//! runs them, shared by the tests of that removal.

use std::ffi::OsStr;
use std::fs;
use std::path::Path;
use std::process::Command;
use std::time::{Duration, UNIX_EPOCH};

use crate::ingest_run::{self, IngestSchema};
use lancache_processor::cache_utils::DEFAULT_SLICE_SIZE;
use serde_json::{json, Value};

const SCAN_STARTED: &str = "2026-01-04T00:00:00Z";

/// A log line of a hit for another file, which no removal of these tests may touch.
pub fn other_line(second: u32) -> String {
    format!("[origin] 10.0.2.9 / - - - [03/Jan/2026:12:00:{second:02} +0000] \"GET /other HTTP/1.1\" 200 64 \"-\" \"Test\" \"HIT\" \"cdn.test\" \"-\"\n")
}

/// A log line of a request for the first bytes of `url` that the cache did not have.
#[allow(dead_code)] // one test of this module writes misses with another client and range itself
pub fn missed_line(service: &str, url: &str, second: u32) -> String {
    format!("[{service}] 10.0.2.9 / - - - [03/Jan/2026:12:00:{second:02} +0000] \"GET {url} HTTP/1.1\" 206 1024 \"-\" \"Test\" \"MISS\" \"cdn.test\" \"bytes=0-1023\"\n")
}

fn run(schema: &IngestSchema, command: &mut Command) -> Result<(), String> {
    let output = command
        .env("DATABASE_URL", schema.scoped_database_url())
        .env("TZ", "UTC")
        .output()
        .unwrap();
    if output.status.success() {
        Ok(())
    } else {
        Err(String::from_utf8_lossy(&output.stderr).into_owned())
    }
}

/// Puts the file of `url` into a cache below `temp`, scans `logs` for files requested `threshold` times without
/// a hit, and writes what the scan found as the evidence for `remove_logs`.
pub fn scan(
    schema: &IngestSchema,
    temp: &Path,
    logs: &Path,
    service: &str,
    url: &str,
    threshold: usize,
) -> Result<(), String> {
    let cache = temp.join("cache");
    let cached =
        ingest_run::write_slice_zero(&cache, &format!("{service}{url}"), DEFAULT_SLICE_SIZE);
    fs::File::options()
        .write(true)
        .open(cached)
        .unwrap()
        .set_modified(UNIX_EPOCH + Duration::from_secs(1_767_312_000)) // 2026-01-02
        .unwrap();
    let report = temp.join("report.json");
    run(
        schema,
        Command::new(env!("CARGO_BIN_EXE_cache_corruption"))
            .arg("detect")
            .arg(logs)
            .arg(&cache)
            .arg(&report)
            .arg("--scan-started-utc")
            .arg(SCAN_STARTED),
    )?;

    // The host stores the report and sends its candidates back with their datasource.
    let written: Value = serde_json::from_str(&fs::read_to_string(&report).unwrap()).unwrap();
    let mut candidates = written["candidates"].as_array().unwrap().clone();
    for candidate in &mut candidates {
        candidate["datasource"] = json!(schema.datasource);
    }
    fs::write(
        temp.join("evidence.json"),
        json!({
            "contract_version": written["contract_version"],
            "scan_id": "123e4567-e89b-12d3-a456-426614174000",
            "detection_method": written["detection_method"],
            "threshold": threshold,
            "datasource": schema.datasource,
            "scan_started_utc": SCAN_STARTED,
            "candidates": candidates,
        })
        .to_string(),
    )
    .unwrap();
    Ok(())
}

/// Removes the log lines and rows of what `scan` found, with `environment` added, and returns what the removal
/// says it did.
pub fn remove_logs(
    schema: &IngestSchema,
    temp: &Path,
    logs: &Path,
    service: &str,
    environment: &[(&str, &OsStr)],
) -> Result<Value, String> {
    let progress = temp.join("removal.json");
    run(
        schema,
        Command::new(env!("CARGO_BIN_EXE_cache_corruption"))
            .arg("remove-logs")
            .arg(logs)
            .arg(temp.join("cache"))
            .arg(service)
            .arg(&progress)
            .arg("--evidence-file")
            .arg(temp.join("evidence.json"))
            .envs(environment.iter().copied()),
    )?;
    Ok(serde_json::from_str(&fs::read_to_string(&progress).unwrap()).unwrap())
}
