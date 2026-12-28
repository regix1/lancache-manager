// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! Before deleting a per-service log file, `log_service_manager` reads its length and identity.
//! Replacing the file between those two reads must keep the new file, and a non-NotFound error on
//! either read must skip the delete and report a failure.
#![cfg(target_os = "linux")]

mod deny_open;

use std::fs;
use std::process::Command;

#[test]
fn replacing_a_log_between_pre_delete_reads_keeps_the_new_log_and_fails() {
    let temp = tempfile::tempdir().expect("create fixture directory");
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).expect("create logs directory");
    let target = logs.join("steam-access.log");
    let replacement = temp.path().join("replacement.log");
    fs::write(&target, "old\n").expect("write original log");
    fs::write(&replacement, "new\n").expect("write replacement log");

    let output = Command::new(env!("CARGO_BIN_EXE_log_service_manager"))
        .arg("remove")
        .arg(&logs)
        .arg("steam")
        .arg(temp.path().join("progress.json"))
        .env("LD_PRELOAD", &shim)
        .env("LANCACHE_TEST_TARGET_PATH", &target)
        .env("LANCACHE_TEST_REPLACE_WITH", &replacement)
        .output()
        .expect("run log_service_manager");

    assert_eq!(
        fs::read_to_string(&target).ok().as_deref(),
        Some("new\n"),
        "the replacement log was deleted: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    assert!(
        !output.status.success(),
        "the removal exited with success after the log was replaced: {}",
        String::from_utf8_lossy(&output.stderr)
    );
}

#[test]
fn failing_a_pre_delete_read_keeps_the_log_and_fails() {
    let temp = tempfile::tempdir().expect("create fixture directory");
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).expect("create logs directory");
    let target = logs.join("steam-access.log");
    fs::write(&target, "old\n").expect("write original log");

    let output = Command::new(env!("CARGO_BIN_EXE_log_service_manager"))
        .arg("remove")
        .arg(&logs)
        .arg("steam")
        .arg(temp.path().join("progress.json"))
        .env("LD_PRELOAD", &shim)
        .env("LANCACHE_TEST_TARGET_PATH", &target)
        .env("LANCACHE_TEST_FAIL_STATUS", "1")
        .output()
        .expect("run log_service_manager");

    assert_eq!(
        fs::read_to_string(&target).ok().as_deref(),
        Some("old\n"),
        "the log was deleted after its pre-delete read failed: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    assert!(
        !output.status.success(),
        "the removal exited with success after a pre-delete read failed: {}",
        String::from_utf8_lossy(&output.stderr)
    );
}
