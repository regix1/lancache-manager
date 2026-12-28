// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! logrotate compresses or deletes a log while an import reads it, or between two imports. The next import
//! repeats no line and skips none.
#![cfg(target_os = "linux")]

mod deny_open;
mod ingest_run;
mod numbered_logs;
mod purge_run;

use std::ffi::OsStr;
use std::fs;

use numbered_logs::{gzip, text, NumberedLogs};

#[derive(Clone, Copy, Debug, PartialEq)]
enum OlderLog {
    None,
    Kept,
    /// logrotate deletes it before the next import.
    Deleted,
}

/// Imports lines 0 to 29 from the current log, and from an older log lines 100 to 119, while logrotate takes
/// the current log away once it was read. With `compressed` its archive holds five lines that came after the
/// read. Returns what the next import read, and its position.
async fn read_after_rotation_during_the_import(
    compressed: bool,
    older_log: OlderLog,
) -> (Vec<u32>, u64) {
    let with_older_log = older_log != OlderLog::None;
    let mut logs = NumberedLogs::create("taken_during_read_").await;
    if with_older_log {
        logs.append("access.log.1", 100..120);
    }
    logs.append("access.log", 0..30);
    let outside = logs.temp.path();
    let archive = outside.join("archive.gz");
    let reopened = outside.join("reopened");
    fs::write(&archive, gzip(&text(0..35))).unwrap();
    fs::write(&reopened, text(35..40)).unwrap();
    let current = logs.logs.join("access.log");
    let mut renames = Vec::new();
    if with_older_log {
        renames.push((
            logs.logs.join("access.log.1"),
            logs.logs.join("access.log.2"),
        ));
    }
    renames.push((current.clone(), outside.join("deleted")));
    if compressed {
        renames.push((archive, logs.logs.join("access.log.1.gz")));
    }
    renames.push((reopened, current.clone()));
    let renames: Vec<String> = renames
        .iter()
        .flat_map(|(from, to)| [from.display().to_string(), to.display().to_string()])
        .collect();
    let deleted = outside.join("deleted");
    let first = logs.import(&[
        ("LANCACHE_TEST_RENAME_AFTER_READ", current.as_os_str()),
        ("LANCACHE_TEST_RENAMES", OsStr::new(&renames.join("\n"))),
    ]);
    assert_eq!(first["terminal_status"], "completed", "{first}");
    assert!(deleted.exists(), "no rotation ran during the read");
    fs::remove_file(deleted).unwrap();
    if older_log == OlderLog::Deleted {
        fs::remove_file(logs.logs.join("access.log.2")).unwrap();
    }

    logs.forget_rows().await;
    logs.import(&[]);
    let read = logs.stored().await;
    let position = logs.position;
    logs.drop().await;
    (read, position)
}

#[tokio::test]
async fn a_log_compressed_during_the_read_is_read_on() {
    for (older_log, older_lines) in [
        (OlderLog::None, 0),
        (OlderLog::Kept, 20),
        (OlderLog::Deleted, 0),
    ] {
        let (read, position) = read_after_rotation_during_the_import(true, older_log).await;

        assert_eq!(
            read,
            (30..40).collect::<Vec<u32>>(),
            "older log: {older_log:?}"
        );
        assert_eq!(position, older_lines + 40);
    }
}

#[tokio::test]
async fn a_log_deleted_during_the_read_leaves_the_position() {
    for (older_log, older_lines) in [(OlderLog::None, 0), (OlderLog::Kept, 20)] {
        let (read, position) = read_after_rotation_during_the_import(false, older_log).await;

        assert_eq!(
            read,
            (35..40).collect::<Vec<u32>>(),
            "older log: {older_log:?}"
        );
        assert_eq!(position, older_lines + 5);
    }
}

#[tokio::test]
async fn a_current_log_that_does_not_open_across_two_rotations_costs_no_line() {
    let mut logs = NumberedLogs::create("denied_rotations_").await;
    logs.append("access.log.1", 0..40);
    logs.append("access.log", 40..60);
    logs.import(&[]);
    logs.append("access.log", 60..65);
    let current = logs.logs.join("access.log");
    let denied = [("LANCACHE_TEST_DENY_PATH", current.as_os_str())];

    logs.rename("access.log.1", "access.log.2");
    logs.rename("access.log", "access.log.1");
    logs.append("access.log", 65..75);
    logs.forget_rows().await;
    logs.import(&denied);
    let first = logs.stored().await;

    logs.rename("access.log.1", "access.log.2");
    logs.rename("access.log", "access.log.1");
    logs.append("access.log", 75..83);
    logs.forget_rows().await;
    logs.import(&denied);
    let second = logs.stored().await;

    logs.forget_rows().await;
    logs.import(&[]);
    let third = logs.stored().await;
    let position = logs.position;
    logs.drop().await;

    assert_eq!(first, (60..65).collect::<Vec<u32>>());
    assert_eq!(second, (65..75).collect::<Vec<u32>>());
    assert_eq!(third, (75..83).collect::<Vec<u32>>());
    assert_eq!(position, 43);
}

#[tokio::test]
async fn an_older_log_compressed_between_two_imports_is_not_read_again() {
    let mut logs = NumberedLogs::create("archived_between_").await;
    logs.append("access.log.1", 0..40);
    logs.append("access.log", 40..60);
    logs.import(&[]);
    logs.compress("access.log.1", "access.log.1.gz");
    logs.append("access.log", 60..65);
    logs.forget_rows().await;
    logs.import(&[]);
    let read = logs.stored().await;
    let position = logs.position;
    logs.drop().await;

    assert_eq!(read, (60..65).collect::<Vec<u32>>());
    assert_eq!(position, 65);
}

#[derive(Clone, Copy, Debug, PartialEq)]
enum Purge {
    None,
    BeforeCompression,
    AfterCompression,
}

#[tokio::test]
async fn late_lines_of_a_log_compressed_before_the_next_import_are_read() {
    for purge in [
        Purge::None,
        Purge::BeforeCompression,
        Purge::AfterCompression,
    ] {
        let mut logs = NumberedLogs::create("late_archive_").await;
        logs.append("access.log.2", 0..100);
        logs.append("access.log.1", 100..150);
        logs.append("access.log", 150..180);
        logs.import(&[]);
        logs.append("access.log", 180..190);
        logs.append("access.log.1", 200..205);
        if purge == Purge::BeforeCompression {
            logs.purge(100..150, true, &[]);
        }
        logs.compress("access.log.1", "access.log.1.gz");
        if purge == Purge::AfterCompression {
            logs.purge(100..150, true, &[]);
        }
        logs.forget_rows().await;
        logs.import(&[]);
        let read = logs.stored().await;
        logs.drop().await;

        assert_eq!(
            read,
            (180..190).chain(200..205).collect::<Vec<u32>>(),
            "purge: {purge:?}"
        );
    }
}
