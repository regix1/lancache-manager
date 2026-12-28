// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! When a symbolic link replaces a deleted rotated log between two surviving neighbors and refuses
//! during one import, the deleted log's records must not be skipped from the link's target once it
//! answers, and a purge that lowers the position must not leave the link's mark behind to be
//! subtracted a second time.
#![cfg(target_os = "linux")]

mod deny_open;
mod ingest_run;
mod numbered_logs;
mod purge_run;

use std::fs;
use std::os::unix::fs::symlink;

use numbered_logs::NumberedLogs;

#[tokio::test]
async fn a_link_replacing_a_deleted_rotated_log_imports_all_its_lines_once_it_answers() {
    let mut wrong = Vec::new();
    let expected_read = vec![9, 100, 101, 102, 103, 104, 105];

    for variable in [
        "LANCACHE_TEST_STATUS_ERROR_PATH",
        "LANCACHE_TEST_STATUS_REFUSED_PATH",
    ] {
        // Case 1: import directly after the link answers.
        let mut logs = NumberedLogs::create("replaced_link_import_").await;
        logs.append("access.log.2", 0..3);
        logs.append("access.log.1", 3..7);
        logs.append("access.log", 7..9);
        logs.import(&[]);
        assert_eq!(logs.position, 9);

        let link = logs.logs.join("access.log.1");
        fs::remove_file(&link).unwrap();
        let target = logs.temp.path().join("target.log");
        fs::write(&target, numbered_logs::text(100..106)).unwrap();
        symlink(&target, &link).unwrap();

        logs.import(&[(variable, link.as_os_str())]);
        logs.append("access.log", 9..10);
        logs.forget_rows().await;
        let answered = logs.import(&[]);
        let stored = logs.stored().await;
        let position = logs.position;
        logs.forget_rows().await;
        logs.import(&[]);
        let reread = logs.stored().await;
        logs.drop().await;

        if stored != expected_read || position != 12 || !reread.is_empty() {
            wrong.push(format!(
                "{variable} import: stored={stored:?} (expected {expected_read:?}), position={position} (expected 12), reread={reread:?}, progress={answered}"
            ));
        }

        // Case 2: purge lowers the position before the next import after the link answers.
        let mut purged = NumberedLogs::create("replaced_link_purge_").await;
        purged.append("access.log.2", 0..3);
        purged.append("access.log.1", 3..7);
        purged.append("access.log", 7..9);
        purged.import(&[]);
        assert_eq!(purged.position, 9);

        let link = purged.logs.join("access.log.1");
        fs::remove_file(&link).unwrap();
        let target = purged.temp.path().join("target.log");
        fs::write(&target, numbered_logs::text(100..106)).unwrap();
        symlink(&target, &link).unwrap();

        purged.import(&[(variable, link.as_os_str())]);
        let removed = purged.purge(7..8, true, &[]);
        purged.append("access.log", 9..10);
        purged.forget_rows().await;
        let answered = purged.import(&[]);
        let stored = purged.stored().await;
        let position = purged.position;
        purged.drop().await;

        if removed != 1 || stored != expected_read || position != 11 {
            wrong.push(format!(
                "{variable} purge: removed={removed} (expected 1), stored={stored:?} (expected {expected_read:?}), position={position} (expected 11), progress={answered}"
            ));
        }
    }

    assert!(wrong.is_empty(), "{}", wrong.join("\n"));
}

#[tokio::test]
async fn a_plain_log_replacing_a_deleted_rotated_log_imports_all_its_lines() {
    let mut wrong = Vec::new();
    let expected_read = vec![9, 100, 101, 102, 103, 104, 105];

    // Case 1: import directly after replacing the deleted middle log with a readable plain log.
    let mut logs = NumberedLogs::create("replaced_plain_import_").await;
    logs.append("access.log.2", 0..3);
    logs.append("access.log.1", 3..7);
    logs.append("access.log", 7..9);
    logs.import(&[]);
    assert_eq!(logs.position, 9);

    fs::remove_file(logs.logs.join("access.log.1")).unwrap();
    logs.append("access.log.1", 100..106);
    logs.append("access.log", 9..10);
    logs.forget_rows().await;
    let answered = logs.import(&[]);
    let stored = logs.stored().await;
    let position = logs.position;
    logs.forget_rows().await;
    logs.import(&[]);
    let reread = logs.stored().await;
    logs.drop().await;

    if stored != expected_read || position != 12 || !reread.is_empty() {
        wrong.push(format!(
            "plain import: stored={stored:?} (expected {expected_read:?}), position={position} (expected 12), reread={reread:?}, progress={answered}"
        ));
    }

    // Case 2: purge lowers the position before the next import after the replacement.
    let mut purged = NumberedLogs::create("replaced_plain_purge_").await;
    purged.append("access.log.2", 0..3);
    purged.append("access.log.1", 3..7);
    purged.append("access.log", 7..9);
    purged.import(&[]);
    assert_eq!(purged.position, 9);

    fs::remove_file(purged.logs.join("access.log.1")).unwrap();
    purged.append("access.log.1", 100..106);
    let removed = purged.purge(7..8, true, &[]);
    purged.append("access.log", 9..10);
    purged.forget_rows().await;
    let answered = purged.import(&[]);
    let stored = purged.stored().await;
    let position = purged.position;
    purged.drop().await;

    if removed != 1 || stored != expected_read || position != 11 {
        wrong.push(format!(
            "plain purge: removed={removed} (expected 1), stored={stored:?} (expected {expected_read:?}), position={position} (expected 11), progress={answered}"
        ));
    }

    assert!(wrong.is_empty(), "{}", wrong.join("\n"));
}
