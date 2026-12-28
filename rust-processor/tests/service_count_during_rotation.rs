// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A cache with one log per service: logrotate renames the logs while the service count reads them, and
//! every line that was there when the count started is still counted.
#![cfg(target_os = "linux")]

mod deny_open;
mod log_manager_run;

use std::fs;

#[test]
fn a_service_with_its_own_log_is_counted_whole_when_it_rotates() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let log = |name: &str| logs.join(name).display().to_string();
    fs::write(log("steam-access.log.2"), "one\n".repeat(3)).unwrap();
    fs::write(log("steam-access.log.1"), "one\n".repeat(4)).unwrap();
    fs::write(log("steam-access.log"), "one\n".repeat(5)).unwrap();
    let reopened = temp.path().join("reopened.log").display().to_string();
    fs::write(&reopened, "").unwrap();
    let renames = [
        log("steam-access.log.2"),
        log("steam-access.log.3"),
        log("steam-access.log.1"),
        log("steam-access.log.2"),
        log("steam-access.log"),
        log("steam-access.log.1"),
        reopened,
        log("steam-access.log"),
    ]
    .join("\n");

    let (output, written) = log_manager_run::run_log_manager(
        &["count".as_ref(), logs.as_os_str()],
        &temp.path().join("progress.json"),
        &[
            ("LD_PRELOAD", shim.as_os_str()),
            (
                "LANCACHE_TEST_RENAME_AFTER_READ",
                log("steam-access.log.2").as_ref(),
            ),
            ("LANCACHE_TEST_RENAMES", renames.as_ref()),
        ],
    );

    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    assert!(
        logs.join("steam-access.log.3").exists(),
        "the logs did not rotate during the count"
    );
    assert_eq!(written["service_counts"]["steam"], 12);
}

#[test]
fn a_current_log_that_is_renamed_before_its_open_is_counted_whole() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());

    let mut wrong = Vec::new();
    for series in ["steam-access.log", "access.log"] {
        let logs = temp.path().join(format!("logs-{series}"));
        fs::create_dir_all(&logs).unwrap();
        let log = |suffix: &str| logs.join(format!("{series}{suffix}")).display().to_string();
        fs::write(log(".1"), "[steam] one\n".repeat(4)).unwrap();
        fs::write(log(""), "[steam] one\n".repeat(5)).unwrap();
        let renames = [log(".1"), log(".2"), log(""), log(".1")].join("\n");

        let (output, written) = log_manager_run::run_log_manager(
            &["count".as_ref(), logs.as_os_str()],
            &temp.path().join(format!("{series}.json")),
            &[
                ("LD_PRELOAD", shim.as_os_str()),
                ("LANCACHE_TEST_RENAME_AFTER_READ", log(".1").as_ref()),
                ("LANCACHE_TEST_RENAMES", renames.as_ref()),
            ],
        );

        assert!(
            logs.join(format!("{series}.2")).exists(),
            "the logs did not rotate during the count"
        );
        if !output.status.success() || written["service_counts"]["steam"] != 9 {
            wrong.push(format!("{series}: {} with {written}", output.status));
        }
    }

    assert!(wrong.is_empty(), "{}", wrong.join("\n"));
}
