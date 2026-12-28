// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! Corruption scan commands must emit scan completion and failure stage keys, never removal keys.
#![cfg(target_os = "linux")]

mod program_events;

use std::fs;
use std::process::{Command, Output};

fn last_complete_event(output: &Output) -> serde_json::Value {
    let stdout = String::from_utf8_lossy(&output.stdout);
    let events: Vec<serde_json::Value> = program_events::json_lines(&stdout)
        .filter(|event| event["event"] == "complete")
        .collect();
    events.last().cloned().unwrap_or_else(|| {
        panic!(
            "the command wrote no complete event\nstdout:\n{stdout}\nstderr:\n{}",
            String::from_utf8_lossy(&output.stderr)
        )
    })
}

#[test]
fn detect_and_summary_finish_with_scan_complete_key() {
    let temp = tempfile::tempdir().unwrap();
    let logs = temp.path().join("logs");
    let cache = temp.path().join("cache");
    let report = temp.path().join("report.json");
    fs::create_dir_all(&logs).unwrap();
    fs::create_dir_all(&cache).unwrap();
    fs::write(logs.join("access.log"), "").unwrap();

    let detect = Command::new(env!("CARGO_BIN_EXE_cache_corruption"))
        .arg("detect")
        .arg(&logs)
        .arg(&cache)
        .arg(&report)
        .arg("--progress")
        .output()
        .unwrap();
    assert!(
        detect.status.success(),
        "detect failed: {}",
        String::from_utf8_lossy(&detect.stderr)
    );
    let detect_event = last_complete_event(&detect);
    assert_eq!(detect_event["status"], "completed");
    assert_eq!(detect_event["stageKey"], "signalr.corruptionDetect.complete");

    let summary = Command::new(env!("CARGO_BIN_EXE_cache_corruption"))
        .arg("summary")
        .arg(&logs)
        .arg(&cache)
        .arg("--progress")
        .output()
        .unwrap();
    assert!(
        summary.status.success(),
        "summary failed: {}",
        String::from_utf8_lossy(&summary.stderr)
    );
    let summary_event = last_complete_event(&summary);
    assert_eq!(summary_event["status"], "completed");
    assert_eq!(summary_event["stageKey"], "signalr.corruptionDetect.complete");
}

#[test]
fn detect_and_summary_fail_with_scan_failed_key() {
    let temp = tempfile::tempdir().unwrap();
    let missing_logs = temp.path().join("missing-logs");
    let cache = temp.path().join("cache");
    let report = temp.path().join("report.json");
    fs::create_dir_all(&cache).unwrap();

    let detect = Command::new(env!("CARGO_BIN_EXE_cache_corruption"))
        .arg("detect")
        .arg(&missing_logs)
        .arg(&cache)
        .arg(&report)
        .arg("--progress")
        .output()
        .unwrap();
    assert!(!detect.status.success());
    let detect_event = last_complete_event(&detect);
    assert_eq!(detect_event["status"], "failed");
    assert_eq!(detect_event["stageKey"], "signalr.corruptionDetect.failed");

    let summary = Command::new(env!("CARGO_BIN_EXE_cache_corruption"))
        .arg("summary")
        .arg(&missing_logs)
        .arg(&cache)
        .arg("--progress")
        .output()
        .unwrap();
    assert!(!summary.status.success());
    let summary_event = last_complete_event(&summary);
    assert_eq!(summary_event["status"], "failed");
    assert_eq!(summary_event["stageKey"], "signalr.corruptionDetect.failed");
}

#[test]
fn structural_summary_fails_with_scan_failed_key() {
    let temp = tempfile::tempdir().unwrap();
    let missing_cache = temp.path().join("missing-cache");

    let output = Command::new(env!("CARGO_BIN_EXE_cache_corruption"))
        .arg("structural-summary")
        .arg(&missing_cache)
        .arg("--progress")
        .output()
        .unwrap();
    assert!(!output.status.success());
    let event = last_complete_event(&output);
    assert_eq!(event["status"], "failed");
    assert_eq!(event["stageKey"], "signalr.corruptionDetect.failed");
}
