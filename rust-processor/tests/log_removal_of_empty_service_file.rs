// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A service log removal that deletes the service's own log files ends as a removal, also when
//! those files held no complete record: the files are gone, so "nothing matched" is false.

use std::fs;
use std::process::Command;

#[test]
fn deleting_service_files_with_no_complete_record_ends_as_a_removal() {
    let temp = tempfile::tempdir().unwrap();
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let service_file = logs.join("steam-access.log");
    fs::write(&service_file, b"").unwrap();
    let progress_path = temp.path().join("progress.json");

    let output = Command::new(env!("CARGO_BIN_EXE_log_service_manager"))
        .arg("remove")
        .arg(&logs)
        .arg("steam")
        .arg(&progress_path)
        .output()
        .unwrap();

    let stderr = String::from_utf8_lossy(&output.stderr);
    assert!(output.status.success(), "{stderr}");
    assert!(
        !service_file.exists(),
        "the removal kept the steam log file, so it deleted nothing: {stderr}"
    );
    let progress: serde_json::Value =
        serde_json::from_str(&fs::read_to_string(&progress_path).unwrap()).unwrap();
    assert_eq!(
        progress["stage_key"], "signalr.logRemoval.complete",
        "the removal deleted the steam log file but ended as {}",
        progress["stage_key"]
    );
}
