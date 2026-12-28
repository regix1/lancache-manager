// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! nginx keeps a replaced or deleted log open and writes on into it until the host tells it to open the log again.
//! The host copies those lines into the new log, so the result of a removal has to say how far the program read the
//! old one: what the program kept, followed by everything behind that point, is each request once.
#![cfg(target_os = "linux")]

#[allow(dead_code)] // nothing is imported here, so only the log line is used
mod ingest_run;
mod log_manager_run;
mod purge_run;

use std::ffi::OsStr;
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};

use ingest_run::steam_line;
use lancache_processor::log_purge::file_identity;
use serde_json::{json, Value};

/// Runs `removal` over `logs`, whose files hold `before`, while nginx writes on into the files it had open, and
/// checks for each file that its record leads the host to `requests`. `removal` gets the environment that names the
/// host's check and result files.
fn check_records(
    logs: &Path,
    files: &[(&str, String, &str, String)],
    removal: impl FnOnce(&[(&str, &OsStr)]),
) {
    fs::create_dir_all(logs).unwrap();
    let mut open_logs = Vec::new();
    let mut expected_files = Vec::new();
    for (name, before, _, _) in files {
        let path = logs.join(name);
        fs::write(&path, before).unwrap();
        open_logs.push(
            OpenOptions::new()
                .read(true)
                .append(true)
                .open(&path)
                .unwrap(),
        );
        expected_files
            .push(json!({ "targetPath": path, "originalIdentity": file_identity(&path).unwrap() }));
    }
    let check = logs.with_file_name("check.json");
    let result = logs.with_file_name("result.json");
    fs::write(
        &check,
        json!({ "valid": true, "files": expected_files }).to_string(),
    )
    .unwrap();

    removal(&[
        ("LANCACHE_LOG_CHECK", check.as_os_str()),
        ("LANCACHE_LOG_RESULT", result.as_os_str()),
    ]);

    let written: Value = serde_json::from_str(&fs::read_to_string(&result).unwrap()).unwrap();
    let mut wrong = Vec::new();
    for ((name, before, late, requests), mut open_log) in files.iter().zip(open_logs) {
        let path = logs.join(name);
        open_log.write_all(late.as_bytes()).unwrap();
        let old = format!("{before}{late}");
        let kept = fs::read_to_string(&path).unwrap_or_default();
        let record = written["files"]
            .as_array()
            .unwrap()
            .iter()
            .find(|record| record["targetPath"].as_str().map(PathBuf::from) == Some(path.clone()))
            .unwrap();
        assert_eq!(
            record["changed"], true,
            "{name} was not changed, so the test proves nothing"
        );
        // Whatever the number is called, it is the only one in a record.
        let leads_to_every_request = record
            .as_object()
            .unwrap()
            .values()
            .filter_map(Value::as_u64)
            .filter_map(|read| old.get(read as usize..))
            .any(|rest| format!("{kept}{rest}") == *requests);
        if !leads_to_every_request {
            wrong.push(format!("{name}: {record}"));
        }
    }
    assert!(
        wrong.is_empty(),
        "no record says how far the old log was read, so the requests nginx wrote after that are lost: {}",
        wrong.join("; ")
    );
}

#[test]
fn a_purge_says_how_far_it_read_the_logs_it_replaces_and_deletes() {
    let temp = tempfile::tempdir().unwrap();
    let logs = temp.path().join("logs");
    let request = temp.path().join("request.json");
    fs::write(&request, r#"{"urls":["/removed"]}"#).unwrap();
    let report = temp.path().join("report.json");
    let [removed, kept, split, late] = ["/removed", "/kept", "/split", "/late"].map(steam_line);
    // nginx writes its buffer in blocks, so a log can end in the middle of a line.
    let (first_half, second_half) = split.split_at(60);

    check_records(
        &logs,
        &[
            (
                "access.log",
                format!("{removed}{kept}{first_half}"),
                &format!("{second_half}{late}"),
                format!("{kept}{split}{late}"),
            ),
            (
                "access.log.1",
                format!("{removed}{removed}"),
                &late,
                late.clone(),
            ),
        ],
        |environment| {
            let output = purge_run::run_log_purge(&logs, &request, &report, &[], environment);
            assert!(
                output.status.success(),
                "{}",
                String::from_utf8_lossy(&output.stderr)
            );
        },
    );
}

#[test]
fn a_service_removal_says_how_far_it_read_the_logs_it_replaces_and_deletes() {
    let temp = tempfile::tempdir().unwrap();
    let logs = temp.path().join("logs");
    let progress = temp.path().join("progress.json");
    let [removed, late] = ["/removed", "/late"].map(steam_line);
    let kept = steam_line("/kept").replace("[steam]", "[riot]");

    check_records(
        &logs,
        &[
            (
                "access.log",
                format!("{removed}{kept}"),
                &late,
                format!("{kept}{late}"),
            ),
            ("steam-access.log", removed.clone(), &late, late.clone()),
        ],
        |environment| {
            let (output, _) = log_manager_run::run_log_manager(
                &[OsStr::new("remove"), logs.as_os_str(), OsStr::new("steam")],
                &progress,
                environment,
            );
            assert!(
                output.status.success(),
                "{}",
                String::from_utf8_lossy(&output.stderr)
            );
        },
    );
}
