// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A symbolic link that loops or fails its status check must count toward
//! `refused_files_left_unread` at every import count site: initial rotated failure, resuming from a
//! saved point, resuming past a link that may hold unread lines on a line-skipping pass, and a
//! current log link. A plain log whose status fails with an input/output error keeps count 0.
#![cfg(target_os = "linux")]

mod deny_open;
mod ingest_run;
mod numbered_logs;
mod purge_run;

use std::ffi::OsStr;
use std::fs;
use std::os::unix::fs::symlink;

use ingest_run::{steam_line, IngestSchema};
use numbered_logs::NumberedLogs;
use serde_json::{json, Value};

fn check_counts(wrong: &mut Vec<String>, label: &str, progress: &Value, refused: u64) {
    let unread = progress["files_left_unread"].as_u64();
    let got_refused = progress["refused_files_left_unread"].as_u64();
    if unread != Some(1) || got_refused != Some(refused) {
        wrong.push(format!(
            "{label}: files_left_unread={unread:?}, refused_files_left_unread={got_refused:?} (expected 1 and {refused})"
        ));
    }
}

#[tokio::test]
async fn a_refused_link_counts_as_refused_at_every_import_count_site() {
    let mut wrong = Vec::new();

    for kind in ["loop", "status_error"] {
        // Sites 1 and 2: rotated link on first import, then resuming from the saved point.
        let mut logs = NumberedLogs::create("refused_link_rot_").await;
        let link = logs.logs.join("access.log.1");
        let env: Vec<(&str, &OsStr)> = if kind == "loop" {
            symlink(&link, &link).unwrap();
            Vec::new()
        } else {
            let target = logs.temp.path().join("target.log");
            fs::write(&target, numbered_logs::text(0..3)).unwrap();
            symlink(&target, &link).unwrap();
            vec![("LANCACHE_TEST_STATUS_ERROR_PATH", link.as_os_str())]
        };
        logs.append("access.log", 3..6);

        let first = logs.import(&env);
        check_counts(&mut wrong, &format!("{kind} rotated first"), &first, 1);

        logs.append("access.log", 6..8);
        let second = logs.import(&env);
        assert!(
            !logs.skipped_lines(),
            "{kind} rotated second did not resume from the saved point"
        );
        check_counts(&mut wrong, &format!("{kind} rotated resumed"), &second, 1);
        logs.drop().await;

        // Site 3: rotated link with `may_hold_unread` on a line-skipping pass.
        let mut skipped = NumberedLogs::create("refused_link_skip_").await;
        let target = skipped.temp.path().join("target.log");
        fs::write(&target, numbered_logs::text(0..3)).unwrap();
        let skipped_link = skipped.logs.join("access.log.1");
        symlink(&target, &skipped_link).unwrap();
        skipped.append("access.log", 3..6);
        let seeded = skipped.import(&[]);
        assert_eq!(seeded["terminal_status"], "completed", "{kind}: {seeded}");

        skipped.append("access.log", 6..8);
        let open_failed =
            skipped.import(&[("LANCACHE_TEST_OPEN_ERROR_PATH", skipped_link.as_os_str())]);
        assert_eq!(open_failed["files_left_unread"], 1, "{kind}: {open_failed}");

        let pass_env: Vec<(&str, &OsStr)> = if kind == "loop" {
            fs::remove_file(&skipped_link).unwrap();
            symlink(&skipped_link, &skipped_link).unwrap();
            Vec::new()
        } else {
            vec![("LANCACHE_TEST_STATUS_ERROR_PATH", skipped_link.as_os_str())]
        };
        skipped.append("access.log", 8..10);
        let third = skipped.import(&pass_env);
        check_counts(
            &mut wrong,
            &format!("{kind} rotated may_hold_unread"),
            &third,
            1,
        );
        skipped.drop().await;

        // Site 4: current log link beside a readable service log.
        let temp = tempfile::tempdir().unwrap();
        let shim = deny_open::compile_open_deny_shim(temp.path());
        let dir = temp.path().join("logs");
        fs::create_dir_all(&dir).unwrap();
        let current_link = dir.join("steam-access.log");
        let mut current_env = vec![("LD_PRELOAD", shim.as_os_str())];
        if kind == "loop" {
            symlink(&current_link, &current_link).unwrap();
        } else {
            let target = temp.path().join("steam.log");
            fs::write(&target, steam_line("/depot/480/chunk/a")).unwrap();
            symlink(&target, &current_link).unwrap();
            current_env.push(("LANCACHE_TEST_STATUS_ERROR_PATH", current_link.as_os_str()));
        }
        fs::write(
            dir.join("riot-access.log"),
            steam_line("/lancache-heartbeat"),
        )
        .unwrap();

        let schema = IngestSchema::create("refused_link_cur_").await;
        let current = schema.import(&dir, temp.path(), &json!({}), &current_env);
        schema.drop().await;
        check_counts(&mut wrong, &format!("{kind} current"), &current, 1);
    }

    // Control: a plain log whose status fails with EIO must keep refused_files_left_unread at 0.
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let dir = temp.path().join("logs");
    fs::create_dir_all(&dir).unwrap();
    let plain = dir.join("riot-access.log");
    fs::write(&plain, steam_line("/lancache-heartbeat")).unwrap();
    fs::write(
        dir.join("steam-access.log"),
        steam_line("/lancache-heartbeat"),
    )
    .unwrap();
    let schema = IngestSchema::create("plain_status_eio_").await;
    let plain_progress = schema.import(
        &dir,
        temp.path(),
        &json!({}),
        &[
            ("LD_PRELOAD", shim.as_os_str()),
            ("LANCACHE_TEST_STATUS_ERROR_PATH", plain.as_os_str()),
        ],
    );
    schema.drop().await;
    check_counts(&mut wrong, "plain status EIO", &plain_progress, 0);

    assert!(wrong.is_empty(), "{}", wrong.join("\n"));
}
