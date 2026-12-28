// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A service's lines may sit in a log whose status the removal cannot read. The removal then changes no log,
//! ends as failed and names that log. A removal that fails after it rewrote a log says how many lines it took
//! from each series.
#![cfg(target_os = "linux")]

mod deny_open;
mod log_manager_run;

use std::fs;
use std::path::Path;

use serde_json::{json, Value};

const TAGGED: &str = "[steam] one\n[blizzard] two\n";

/// Runs the removal of steam under the shim with `failure` set, and returns whether it succeeded and what
/// its progress file holds after the program ended.
fn remove_steam(shim: &Path, folder: &Path, failure: Option<(&str, &Path)>) -> (bool, Value) {
    let mut environment = vec![("LD_PRELOAD", shim.as_os_str())];
    environment.extend(failure.map(|(variable, path)| (variable, path.as_os_str())));
    let (output, written) = log_manager_run::run_log_manager(
        &[
            "--resume".as_ref(),
            folder.join("resume.json").as_os_str(),
            "remove".as_ref(),
            folder.join("logs").as_os_str(),
            "steam".as_ref(),
        ],
        &folder.join("progress.json"),
        &environment,
    );
    (output.status.success(), written)
}

#[test]
fn a_removal_changes_no_log_while_one_that_can_hold_the_service_is_refused() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());

    let mut wrong = Vec::new();
    for (case, refused, logs) in [
        (
            "a rotated log of the service",
            "steam-access.log.1",
            &["steam-access.log", "access.log"][..],
        ),
        (
            "a rotated shared log",
            "access.log.1",
            &["steam-access.log", "access.log"][..],
        ),
        ("the only log of the service", "steam-access.log", &[][..]),
        ("the only shared log", "access.log", &[][..]),
    ] {
        let folder = temp.path().join(case);
        let log_folder = folder.join("logs");
        fs::create_dir_all(&log_folder).unwrap();
        let mut files = vec![folder.join("resume.json")];
        fs::write(&files[0], r#"{"stems":{}}"#).unwrap();
        for name in logs.iter().chain([&refused]) {
            files.push(log_folder.join(name));
            fs::write(log_folder.join(name), TAGGED).unwrap();
        }
        let contents = || {
            files
                .iter()
                .map(|file| fs::read(file).ok())
                .collect::<Vec<_>>()
        };
        let before = contents();

        let (succeeded, written) = remove_steam(
            &shim,
            &folder,
            Some(("LANCACHE_TEST_STATUS_ERROR_PATH", &log_folder.join(refused))),
        );

        if succeeded
            || written["status"] != "failed"
            || written["stage_key"] != "signalr.logRemoval.error.logUnread"
            || written["unreadable_sources"] != json!([refused])
        {
            wrong.push(format!("{case}: success {succeeded}, progress {written}"));
        }
        if contents() != before {
            wrong.push(format!("{case}: a log or the resume file changed"));
        }
    }

    assert!(wrong.is_empty(), "{}", wrong.join("\n"));
}

#[test]
fn a_removal_that_fails_after_a_rewrite_reports_the_lines_it_removed_from_each_series() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());

    let mut wrong = Vec::new();
    for (case, failing, refused) in [
        ("no right to open", "access.log.1", true),
        ("a damaged archive", "access.log.1.gz", false),
    ] {
        let folder = temp.path().join(case);
        let log_folder = folder.join("logs");
        fs::create_dir_all(&log_folder).unwrap();
        fs::write(log_folder.join("access.log"), TAGGED).unwrap();
        let failing = log_folder.join(failing);
        fs::write(&failing, TAGGED).unwrap();

        let (succeeded, written) = remove_steam(
            &shim,
            &folder,
            refused.then_some(("LANCACHE_TEST_DENY_PATH", failing.as_path())),
        );

        assert_eq!(
            fs::read_to_string(log_folder.join("access.log")).unwrap(),
            "[blizzard] two\n",
            "{case}: the readable log was not rewritten, so the test proves nothing"
        );
        if succeeded
            || written["status"] != "failed"
            || written["lines_removed_by_stem"] != json!({ "access.log": 1 })
            || written["lines_removed_before_position_by_stem"] != json!({ "access.log": 1 })
        {
            wrong.push(format!("{case}: success {succeeded}, progress {written}"));
        }
    }

    assert!(wrong.is_empty(), "{}", wrong.join("\n"));
}

#[test]
fn a_removal_beside_a_refused_link_of_another_service_leaves_the_same_lines_as_without_it() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());

    let base = temp.path().join("base");
    let base_logs = base.join("logs");
    fs::create_dir_all(&base_logs).unwrap();
    fs::write(base_logs.join("access.log"), TAGGED).unwrap();
    let (base_ok, base_written) = remove_steam(&shim, &base, None);
    assert!(base_ok, "{base_written}");
    let expected = fs::read_to_string(base_logs.join("access.log")).unwrap();
    assert_eq!(expected, "[blizzard] two\n");

    for variable in [
        "LANCACHE_TEST_STATUS_ERROR_PATH",
        "LANCACHE_TEST_STATUS_REFUSED_PATH",
    ] {
        let folder = temp.path().join(variable);
        let log_folder = folder.join("logs");
        fs::create_dir_all(&log_folder).unwrap();
        let target = folder.join("blizzard.log");
        fs::write(&target, "[blizzard] two\n").unwrap();
        let link = log_folder.join("blizzard-access.log.1");
        std::os::unix::fs::symlink(&target, &link).unwrap();
        fs::write(log_folder.join("access.log"), TAGGED).unwrap();

        let (succeeded, written) = remove_steam(&shim, &folder, Some((variable, &link)));

        assert!(succeeded, "{variable}: {written}");
        assert_eq!(
            fs::read_to_string(log_folder.join("access.log")).unwrap(),
            expected,
            "{variable}"
        );
    }

    let blocked = temp.path().join("blocked");
    let blocked_logs = blocked.join("logs");
    fs::create_dir_all(&blocked_logs).unwrap();
    let target = blocked.join("steam.log");
    fs::write(&target, TAGGED).unwrap();
    let link = blocked_logs.join("steam-access.log.1");
    std::os::unix::fs::symlink(&target, &link).unwrap();
    fs::write(blocked_logs.join("steam-access.log"), TAGGED).unwrap();

    let (succeeded, written) =
        remove_steam(&shim, &blocked, Some(("LANCACHE_TEST_STATUS_ERROR_PATH", &link)));

    assert!(!succeeded, "{written}");
    assert_eq!(written["status"], "failed", "{written}");
    assert_eq!(
        written["stage_key"], "signalr.logRemoval.error.logUnread",
        "{written}"
    );
    assert_eq!(
        written["unreadable_sources"],
        json!(["steam-access.log.1"]),
        "{written}"
    );
    assert_eq!(
        fs::read_to_string(blocked_logs.join("steam-access.log")).unwrap(),
        TAGGED
    );
}
