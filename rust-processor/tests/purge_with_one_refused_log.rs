// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! While the app may not open one log, a purge still rewrites the others, counts the refused one as a
//! permission error and reports a finished publication: the host keeps the removal and warns that some log
//! lines stay. A publication reported as failed makes the host fail the whole removal. The publication
//! records a refused log that the host's check bound as unchanged, and one that the host left out of the
//! check gets no record.
#![cfg(target_os = "linux")]

mod deny_open;
mod purge_run;

use std::fs;
use std::path::Path;

use lancache_processor::log_purge;
use serde_json::{json, Value};

fn read_json(path: &Path) -> Value {
    serde_json::from_str(&fs::read_to_string(path).unwrap()).unwrap()
}

/// Purges the lines of depot 1 from `logs` while `refused` may not be opened, with `files` in the host's
/// check, and returns the report and the published result.
fn purge(shim: &Path, temp: &Path, logs: &Path, refused: &Path, files: &[Value]) -> (Value, Value) {
    let check = temp.join("check.json");
    fs::write(&check, json!({ "valid": true, "files": files }).to_string()).unwrap();
    let request = temp.join("request.json");
    fs::write(
        &request,
        json!({ "urls": [], "depot_ids": [1] }).to_string(),
    )
    .unwrap();
    let report = temp.join("report.json");
    let result = temp.join("result.json");

    let output = purge_run::run_log_purge(
        logs,
        &request,
        &report,
        &[],
        &[
            ("LANCACHE_LOG_CHECK", check.as_os_str()),
            ("LANCACHE_LOG_RESULT", result.as_os_str()),
            ("LD_PRELOAD", shim.as_os_str()),
            ("LANCACHE_TEST_DENY_PATH", refused.as_os_str()),
        ],
    );

    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    (read_json(&report), read_json(&result))
}

#[test]
fn a_purge_reports_success_while_one_log_is_refused() {
    let library = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(library.path());
    let line = |depot: u32| {
        format!(
            "[steam] 10.0.2.9 / - - - [03/Jan/2026:12:00:00 +0000] \"GET /depot/{depot}/chunk/a HTTP/1.1\" 200 64 \"-\" \"Valve/Steam HTTP Client 1.0\" \"MISS\" \"lancache.steamcontent.com\" \"-\"\n"
        )
    };

    let mut wrong = Vec::new();
    for (refused, readable) in [
        ("access.log.1", "access.log"),
        ("access.log", "access.log.1"),
    ] {
        let temp = tempfile::tempdir().unwrap();
        let logs = temp.path().join("logs");
        fs::create_dir_all(&logs).unwrap();
        let mut files = Vec::new();
        for name in [refused, readable] {
            let log = logs.join(name);
            fs::write(&log, format!("{}{}", line(1), line(2))).unwrap();
            files.push(json!({
                "targetPath": log,
                "originalIdentity": log_purge::file_identity(&log).unwrap(),
            }));
        }

        let (report, published) = purge(&shim, temp.path(), &logs, &logs.join(refused), &files);

        assert_eq!(report["permission_errors"], 1);
        assert_eq!(fs::read_to_string(logs.join(readable)).unwrap(), line(2));
        if published["success"] != true {
            wrong.push(format!("{refused} refused: {published}"));
        }
    }

    assert!(
        wrong.is_empty(),
        "a purge that could not open one log reported its publication as failed, which fails the removal:\n{}",
        wrong.join("\n")
    );
}

#[test]
fn a_refused_log_is_recorded_only_when_the_check_bound_it() {
    let library = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(library.path());

    for refused_is_bound in [true, false] {
        let temp = tempfile::tempdir().unwrap();
        let logs = temp.path().join("logs");
        fs::create_dir_all(&logs).unwrap();
        let refused = logs.join("access.log.1");
        let readable = logs.join("access.log");
        let bind = |log: &Path| {
            json!({
                "targetPath": log,
                "originalIdentity": log_purge::file_identity(log).unwrap(),
            })
        };
        for log in [&refused, &readable] {
            fs::write(log, "a line that names no depot\n").unwrap();
        }
        let mut files = vec![bind(&readable)];
        if refused_is_bound {
            files.push(bind(&refused));
        }
        let refused_identity = json!(log_purge::file_identity(&refused).unwrap());

        let (report, published) = purge(&shim, temp.path(), &logs, &refused, &files);

        assert_eq!(report["permission_errors"], 1);
        assert_eq!(
            published["success"], true,
            "bound {refused_is_bound}: {published}"
        );
        let records = published["files"].as_array().unwrap();
        assert_eq!(
            records.len(),
            files.len(),
            "bound {refused_is_bound}: {published}"
        );
        let refused_record = records
            .iter()
            .find(|record| record["targetPath"] == json!(refused));
        assert_eq!(refused_record.is_some(), refused_is_bound);
        if let Some(record) = refused_record {
            assert_eq!(record["publishedIdentity"], refused_identity);
            assert_eq!(record["changed"], false);
        }
    }
}

#[test]
fn a_purge_beside_a_refused_link_leaves_the_same_lines_as_without_it() {
    use flate2::read::GzDecoder;
    use flate2::write::GzEncoder;
    use flate2::Compression;
    use std::io::{Read, Write};

    let library = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(library.path());
    let line = |depot: u32| {
        format!(
            "[steam] 10.0.2.9 / - - - [03/Jan/2026:12:00:00 +0000] \"GET /depot/{depot}/chunk/a HTTP/1.1\" 200 64 \"-\" \"Valve/Steam HTTP Client 1.0\" \"MISS\" \"lancache.steamcontent.com\" \"-\"\n"
        )
    };
    let both = format!("{}{}", line(1), line(2));

    for keep_unread in [false, true] {
        let base_temp = tempfile::tempdir().unwrap();
        let base_logs = base_temp.path().join("logs");
        fs::create_dir_all(&base_logs).unwrap();
        fs::write(base_logs.join("access.log"), &both).unwrap();
        let base_request = base_temp.path().join("request.json");
        fs::write(&base_request, json!({ "urls": [], "depot_ids": [1] }).to_string()).unwrap();
        let base_report = base_temp.path().join("report.json");
        let base_positions = base_temp.path().join("positions.json");
        fs::write(&base_positions, json!({ "access.log": 2 }).to_string()).unwrap();
        let mut base_args = vec![
            std::ffi::OsStr::new("--stem-positions"),
            base_positions.as_os_str(),
        ];
        if keep_unread {
            base_args.push(std::ffi::OsStr::new("--keep-unread-lines"));
        }
        let base_output = purge_run::run_log_purge(&base_logs, &base_request, &base_report, &base_args, &[]);
        assert!(base_output.status.success(), "{}", String::from_utf8_lossy(&base_output.stderr));
        let expected_lines = fs::read_to_string(base_logs.join("access.log")).unwrap();
        assert_eq!(expected_lines, line(2), "keep_unread={keep_unread}");

        for variable in [
            "LANCACHE_TEST_STATUS_ERROR_PATH",
            "LANCACHE_TEST_STATUS_REFUSED_PATH",
        ] {
            let temp = tempfile::tempdir().unwrap();
            let logs = temp.path().join("logs");
            fs::create_dir_all(&logs).unwrap();
            let target = temp.path().join("target.log");
            fs::write(&target, &both).unwrap();
            let link = logs.join("access.log.1");
            std::os::unix::fs::symlink(&target, &link).unwrap();
            fs::write(logs.join("access.log"), &both).unwrap();
            let request = temp.path().join("request.json");
            fs::write(&request, json!({ "urls": [], "depot_ids": [1] }).to_string()).unwrap();
            let report = temp.path().join("report.json");
            let positions = temp.path().join("positions.json");
            fs::write(&positions, json!({ "access.log": 2 }).to_string()).unwrap();
            let mut args = vec![
                std::ffi::OsStr::new("--stem-positions"),
                positions.as_os_str(),
            ];
            if keep_unread {
                args.push(std::ffi::OsStr::new("--keep-unread-lines"));
            }
            let output = purge_run::run_log_purge(
                &logs,
                &request,
                &report,
                &args,
                &[
                    ("LD_PRELOAD", shim.as_os_str()),
                    (variable, link.as_os_str()),
                ],
            );
            assert!(
                output.status.success(),
                "keep_unread={keep_unread} {variable}: {}",
                String::from_utf8_lossy(&output.stderr)
            );
            assert_eq!(
                fs::read_to_string(logs.join("access.log")).unwrap(),
                expected_lines,
                "keep_unread={keep_unread} {variable}"
            );
            assert_eq!(fs::read_to_string(&target).unwrap(), both);
        }
    }

    // A refused plain-named link must not hide a readable archive of the same rotation number.
    let temp = tempfile::tempdir().unwrap();
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let target = temp.path().join("target.log");
    fs::write(&target, &both).unwrap();
    let link = logs.join("access.log.1");
    std::os::unix::fs::symlink(&target, &link).unwrap();
    let archive = logs.join("access.log.1.gz");
    let mut encoder = GzEncoder::new(fs::File::create(&archive).unwrap(), Compression::fast());
    encoder.write_all(both.as_bytes()).unwrap();
    encoder.finish().unwrap();
    let request = temp.path().join("request.json");
    fs::write(&request, json!({ "urls": [], "depot_ids": [1] }).to_string()).unwrap();
    let report = temp.path().join("report.json");
    let output = purge_run::run_log_purge(
        &logs,
        &request,
        &report,
        &[],
        &[
            ("LD_PRELOAD", shim.as_os_str()),
            ("LANCACHE_TEST_STATUS_ERROR_PATH", link.as_os_str()),
        ],
    );
    assert!(output.status.success(), "{}", String::from_utf8_lossy(&output.stderr));
    let mut decoded = String::new();
    GzDecoder::new(fs::File::open(&archive).unwrap())
        .read_to_string(&mut decoded)
        .unwrap();
    assert_eq!(decoded, line(2));
}
