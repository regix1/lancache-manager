// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A current log whose status fails with EACCES has size 0 in the pre-pass. As the only log, the
//! import must fail; beside an empty log that opens, it must record saved_nothing_beside_refused_log.
#![cfg(target_os = "linux")]

mod deny_open;
mod ingest_run;

use std::fs;

use ingest_run::{steam_line, IngestSchema};
use serde_json::json;

#[tokio::test]
async fn a_refused_only_current_log_fails_the_import() {
    let temp = tempfile::tempdir().expect("create fixture directory");
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).expect("create logs directory");
    let refused = logs.join("steam-access.log");
    fs::write(&refused, steam_line("/depot/480/chunk/a")).expect("write steam log");

    let schema = IngestSchema::create("status_refused_only_").await;
    let progress = schema.import(
        &logs,
        temp.path(),
        &json!({}),
        &[
            ("LD_PRELOAD", shim.as_os_str()),
            ("LANCACHE_TEST_STATUS_REFUSED_PATH", refused.as_os_str()),
        ],
    );
    schema.drop().await;

    assert_eq!(progress["terminal_status"], "failed", "{progress}");
    assert_eq!(
        progress["saved_nothing_beside_refused_log"], false,
        "{progress}"
    );
}

#[tokio::test]
async fn a_refused_current_log_beside_an_empty_log_marks_saved_nothing_beside_refused_log() {
    let temp = tempfile::tempdir().expect("create fixture directory");
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).expect("create logs directory");
    let refused = logs.join("steam-access.log");
    fs::write(&refused, steam_line("/depot/480/chunk/a")).expect("write steam log");
    fs::write(logs.join("riot-access.log"), "").expect("write empty riot log");

    let schema = IngestSchema::create("status_refused_beside_empty_").await;
    let progress = schema.import(
        &logs,
        temp.path(),
        &json!({}),
        &[
            ("LD_PRELOAD", shim.as_os_str()),
            ("LANCACHE_TEST_STATUS_REFUSED_PATH", refused.as_os_str()),
        ],
    );
    schema.drop().await;

    assert_eq!(progress["terminal_status"], "partial", "{progress}");
    assert_eq!(
        progress["saved_nothing_beside_refused_log"], true,
        "{progress}"
    );
}

#[tokio::test]
async fn a_refused_only_current_link_fails_the_import() {
    let temp = tempfile::tempdir().expect("create fixture directory");
    let shim = deny_open::compile_open_deny_shim(temp.path());
    for variable in [
        "LANCACHE_TEST_STATUS_REFUSED_PATH",
        "LANCACHE_TEST_STATUS_ERROR_PATH",
    ] {
        let case = tempfile::tempdir().expect("create case directory");
        let logs = case.path().join("logs");
        fs::create_dir_all(&logs).expect("create logs directory");
        let target = case.path().join("steam.log");
        fs::write(&target, steam_line("/depot/480/chunk/a")).expect("write target log");
        let refused = logs.join("steam-access.log");
        std::os::unix::fs::symlink(&target, &refused).expect("link steam log");

        let schema = IngestSchema::create("status_refused_link_only_").await;
        let progress = schema.import(
            &logs,
            case.path(),
            &json!({}),
            &[
                ("LD_PRELOAD", shim.as_os_str()),
                (variable, refused.as_os_str()),
            ],
        );
        schema.drop().await;

        assert_eq!(
            progress["terminal_status"], "failed",
            "{variable}: {progress}"
        );
        assert_eq!(
            progress["saved_nothing_beside_refused_log"], false,
            "{variable}: {progress}"
        );
    }
}

#[tokio::test]
async fn a_refused_current_link_beside_an_empty_log_ends_partial() {
    let temp = tempfile::tempdir().expect("create fixture directory");
    let shim = deny_open::compile_open_deny_shim(temp.path());
    for variable in [
        "LANCACHE_TEST_STATUS_REFUSED_PATH",
        "LANCACHE_TEST_STATUS_ERROR_PATH",
    ] {
        let case = tempfile::tempdir().expect("create case directory");
        let logs = case.path().join("logs");
        fs::create_dir_all(&logs).expect("create logs directory");
        let target = case.path().join("steam.log");
        fs::write(&target, steam_line("/depot/480/chunk/a")).expect("write target log");
        let refused = logs.join("steam-access.log");
        std::os::unix::fs::symlink(&target, &refused).expect("link steam log");
        fs::write(logs.join("riot-access.log"), "").expect("write empty riot log");

        let schema = IngestSchema::create("status_refused_link_beside_empty_").await;
        let progress = schema.import(
            &logs,
            case.path(),
            &json!({}),
            &[
                ("LD_PRELOAD", shim.as_os_str()),
                (variable, refused.as_os_str()),
            ],
        );
        schema.drop().await;

        assert_eq!(
            progress["terminal_status"], "partial",
            "{variable}: {progress}"
        );
        assert_eq!(progress["files_left_unread"], 1, "{variable}: {progress}");
        let named = progress["files_with_errors"].as_array().unwrap();
        assert_eq!(named.len(), 1, "{variable}: {progress}");
        assert!(
            named[0].as_str().unwrap().contains("steam-access.log"),
            "{variable}: {progress}"
        );
        assert_eq!(
            progress["saved_nothing_beside_refused_log"], true,
            "{variable}: {progress}"
        );
    }
}
