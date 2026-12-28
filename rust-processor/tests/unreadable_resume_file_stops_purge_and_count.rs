// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! An existing resume file that cannot be read must fail both `cache_purge_log_entries` (leaving
//! logs untouched) and `log_service_manager count-lines --resume`.

#[allow(dead_code)] // only steam_line is used from this shared test helper module
mod ingest_run;
mod purge_run;

use std::ffi::OsStr;
use std::fs;
use std::process::Command;

#[test]
fn an_unreadable_resume_file_fails_the_purge_and_leaves_the_log_unchanged() {
    let steam_line = ingest_run::steam_line("/depot/1/chunk/a");
    let temp = tempfile::tempdir().expect("create fixture directory");
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).expect("create logs directory");
    let log_path = logs.join("access.log");
    fs::write(&log_path, &steam_line).expect("write log file");
    let request = temp.path().join("request.json");
    fs::write(&request, r#"{"urls":[],"depot_ids":[1]}"#).expect("write purge request");
    let positions = temp.path().join("positions.json");
    fs::write(&positions, r#"{"access.log":1}"#).expect("write positions file");
    let resume_dir = temp.path().join("resume.json");
    fs::create_dir(&resume_dir).expect("create directory in place of resume file");

    let output = purge_run::run_log_purge(
        &logs,
        &request,
        &temp.path().join("report.json"),
        &[
            OsStr::new("--stem-positions"),
            positions.as_os_str(),
            OsStr::new("--resume"),
            resume_dir.as_os_str(),
            OsStr::new("--keep-unread-lines"),
        ],
        &[],
    );

    assert!(
        !output.status.success(),
        "purge succeeded with an unreadable resume file: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    assert_eq!(
        fs::read_to_string(&log_path).expect("read log after failed purge"),
        steam_line
    );
}

#[test]
fn an_unreadable_resume_file_fails_the_purge_without_keep_unread_lines() {
    let steam_line = ingest_run::steam_line("/depot/1/chunk/a");
    let temp = tempfile::tempdir().expect("create fixture directory");
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).expect("create logs directory");
    let log_path = logs.join("access.log");
    fs::write(&log_path, &steam_line).expect("write log file");
    let request = temp.path().join("request.json");
    fs::write(&request, r#"{"urls":[],"depot_ids":[1]}"#).expect("write purge request");
    let resume_dir = temp.path().join("resume.json");
    fs::create_dir(&resume_dir).expect("create directory in place of resume file");

    let output = purge_run::run_log_purge(
        &logs,
        &request,
        &temp.path().join("report.json"),
        &[OsStr::new("--resume"), resume_dir.as_os_str()],
        &[],
    );

    assert!(
        !output.status.success(),
        "purge without --keep-unread-lines succeeded with an unreadable resume file: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    assert_eq!(
        fs::read_to_string(&log_path).expect("read log after failed purge"),
        steam_line
    );
}

#[test]
fn an_unreadable_resume_file_fails_the_line_count() {
    let steam_line = ingest_run::steam_line("/depot/1/chunk/a");
    let temp = tempfile::tempdir().expect("create fixture directory");
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).expect("create logs directory");
    fs::write(logs.join("access.log"), &steam_line).expect("write log file");
    let resume_dir = temp.path().join("resume.json");
    fs::create_dir(&resume_dir).expect("create directory in place of resume file");

    let output = Command::new(env!("CARGO_BIN_EXE_log_service_manager"))
        .arg("count-lines")
        .arg(&logs)
        .arg("--progress")
        .arg("--resume")
        .arg(&resume_dir)
        .output()
        .expect("run log_service_manager count-lines");

    assert!(
        !output.status.success(),
        "count-lines succeeded with an unreadable resume file: stdout={} stderr={}",
        String::from_utf8_lossy(&output.stdout),
        String::from_utf8_lossy(&output.stderr)
    );
}
