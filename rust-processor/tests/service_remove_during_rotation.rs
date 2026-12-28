// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! logrotate renames the logs of a service while its removal reads them. The names then stand for logs the
//! removal never checked, one of them the new log nginx writes to, so none of these may be deleted.
#![cfg(target_os = "linux")]

mod deny_open;

use std::fs;
use std::process::Command;

#[test]
fn a_removal_deletes_no_log_that_took_the_name_of_a_checked_one() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let log = |name: &str| logs.join(name).display().to_string();
    fs::write(log("steam-access.log.1"), "oldest\n").unwrap();
    fs::write(log("steam-access.log"), "older\n").unwrap();
    let reopened = temp.path().join("reopened.log").display().to_string();
    fs::write(&reopened, "new\n").unwrap();
    let renames = [
        log("steam-access.log.1"),
        log("steam-access.log.2"),
        log("steam-access.log"),
        log("steam-access.log.1"),
        reopened,
        log("steam-access.log"),
    ]
    .join("\n");

    let output = Command::new(env!("CARGO_BIN_EXE_log_service_manager"))
        .arg("remove")
        .arg(&logs)
        .arg("steam")
        .arg(temp.path().join("progress.json"))
        .env("LD_PRELOAD", &shim)
        .env("LANCACHE_TEST_RENAME_AFTER_READ", log("steam-access.log.1"))
        .env("LANCACHE_TEST_RENAMES", renames)
        .output()
        .unwrap();

    assert!(
        logs.join("steam-access.log.2").exists(),
        "the logs did not rotate during the removal: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    let kept = |name: &str| fs::read_to_string(logs.join(name)).ok();
    assert_eq!(
        (kept("steam-access.log.1"), kept("steam-access.log")),
        (Some("older\n".to_string()), Some("new\n".to_string())),
        "the removal deleted a log it had not checked"
    );
    assert!(
        !output.status.success(),
        "the removal ended as completed although the service's logs are still there"
    );
}
