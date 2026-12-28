// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! While the status of one log cannot be read, an import names it and does not count past its unread lines,
//! and once the log answers its lines are imported once. A log that was read to its end already is no error,
//! and the import does not start over because of it.
#![cfg(target_os = "linux")]

mod deny_open;
mod ingest_run;
mod numbered_logs;
mod purge_run;

use std::ffi::OsStr;
use std::fs;
use std::path::Path;

use numbered_logs::NumberedLogs;
use serde_json::{json, Value};

fn refused(log: &Path) -> [(&str, &OsStr); 1] {
    [("LANCACHE_TEST_STATUS_ERROR_PATH", log.as_os_str())]
}

fn assert_names_one_log(progress: &Value, name: &str) {
    let named = progress["files_with_errors"].as_array().unwrap();
    assert_eq!(named.len(), 1, "{progress}");
    assert!(named[0].as_str().unwrap().contains(name), "{progress}");
}

#[tokio::test]
async fn a_refused_log_with_unread_lines_is_read_once_it_answers() {
    let mut logs = NumberedLogs::create("refused_unread_").await;
    logs.append("access.log.1", 0..10);
    logs.append("access.log", 10..40);
    logs.import(&[]);
    logs.append("access.log", 40..60);
    logs.rename("access.log.1", "access.log.2");
    logs.rename("access.log", "access.log.1");
    logs.append("access.log", 60..75);
    let log = logs.logs.join("access.log.1");

    logs.forget_rows().await;
    let first = logs.import(&refused(&log));
    let first_read = logs.stored().await;
    let first_position = logs.position;
    logs.forget_rows().await;
    let second = logs.import(&refused(&log));
    let second_read = logs.stored().await;
    let second_skipped = logs.skipped_lines();
    let answered = logs.import(&[]);
    let answered_read = logs.stored().await;
    logs.forget_rows().await;
    logs.import(&[]);
    let read_after = logs.stored().await;
    logs.drop().await;

    assert_eq!(first["terminal_status"], "partial", "{first}");
    assert_names_one_log(&first, "access.log.1");
    assert_eq!(first["files_left_unread"], 1);
    assert_eq!(first_read, (60..75).collect::<Vec<u32>>());
    // 10 and 30 read lines of the older logs and the 15 of the new one.
    assert_eq!(first_position, 55);
    assert_eq!(second["files_left_unread"], 1, "{second}");
    assert!(second_read.is_empty(), "{second_read:?}");
    assert!(!second_skipped);
    assert_eq!(answered["files_left_unread"], 0, "{answered}");
    assert_eq!(answered["source_positions"]["access.log"], 75);
    assert_eq!(answered_read, (40..60).collect::<Vec<u32>>());
    assert!(read_after.is_empty(), "{read_after:?}");
}

#[tokio::test]
async fn a_read_log_that_refuses_once_is_no_error_and_keeps_its_lines_in_the_position() {
    let mut logs = NumberedLogs::create("refused_read_").await;
    logs.append("access.log.2", 0..20);
    logs.append("access.log.1", 20..40);
    logs.append("access.log", 40..50);
    logs.import(&[]);
    let log = logs.logs.join("access.log.2");

    logs.append("access.log", 50..55);
    logs.forget_rows().await;
    let resumed = logs.import(&refused(&log));
    let resumed_read = logs.stored().await;
    let resumed_skipped = logs.skipped_lines();

    // Late lines of a rotated log make the import look for its place line by line.
    logs.append("access.log.1", 100..103);
    logs.append("access.log", 55..60);
    logs.forget_rows().await;
    let skipping = logs.import(&refused(&log));
    let skipping_read = logs.stored().await;
    let position = logs.position;

    let removed = logs.purge(40..43, true, &refused(&log));
    let position_after_purge = logs.position;
    logs.append("access.log", 60..62);
    logs.forget_rows().await;
    let answered = logs.import(&[]);
    let answered_read = logs.stored().await;
    logs.drop().await;

    for progress in [&resumed, &skipping, &answered] {
        assert_eq!(progress["terminal_status"], "completed", "{progress}");
        assert_eq!(progress["files_left_unread"], 0, "{progress}");
    }
    assert_eq!(resumed_read, (50..55).collect::<Vec<u32>>());
    assert!(!resumed_skipped);
    assert_eq!(
        skipping_read,
        (55..60).chain(100..103).collect::<Vec<u32>>()
    );
    assert_eq!(position, 63);
    assert_eq!((removed, position_after_purge), (3, 60));
    assert_eq!(answered_read, vec![60, 61]);
}

#[tokio::test]
async fn a_log_that_was_just_compressed_and_refuses_costs_no_line_and_doubles_none() {
    let mut logs = NumberedLogs::create("refused_archive_").await;
    logs.append("access.log.1", 0..50);
    logs.append("access.log", 50..80);
    logs.import(&[]);
    logs.append("access.log", 80..90);
    logs.compress("access.log.1", "access.log.2.gz");
    logs.rename("access.log", "access.log.1");
    logs.append("access.log", 90..95);
    let log = logs.logs.join("access.log.2.gz");

    logs.forget_rows().await;
    let progress = logs.import(&refused(&log));
    let read = logs.stored().await;
    logs.import(&[]);
    let stored = logs.stored().await;
    let position = logs.position;
    logs.drop().await;

    assert_names_one_log(&progress, "access.log.2.gz");
    // The logs after it are read again from their start.
    assert_eq!(read, (50..95).collect::<Vec<u32>>());
    assert_eq!(stored, (0..95).collect::<Vec<u32>>());
    assert_eq!(position, 95);
}

#[tokio::test]
async fn a_refused_log_without_a_record_costs_no_line_and_doubles_none() {
    let mut logs = NumberedLogs::create("refused_no_record_").await;
    logs.append("access.log.1", 0..100);
    logs.append("access.log", 100..160);
    logs.position = 130;
    let log = logs.logs.join("access.log.1");

    let progress = logs.import(&refused(&log));
    let read = logs.stored().await;
    logs.import(&[]);
    let stored = logs.stored().await;
    let position = logs.position;
    logs.drop().await;

    assert_names_one_log(&progress, "access.log.1");
    assert_eq!(read, (100..160).collect::<Vec<u32>>());
    assert_eq!(stored, (0..160).collect::<Vec<u32>>());
    assert_eq!(position, 160);
}

#[tokio::test]
async fn the_only_log_that_refuses_is_named_and_the_position_stays() {
    let mut logs = NumberedLogs::create("refused_only_").await;
    logs.append("access.log", 0..10);
    logs.import(&[]);
    logs.append("access.log", 10..15);
    let log = logs.logs.join("access.log");
    let record = fs::read(logs.record()).unwrap();

    let progress = logs.import(&refused(&log));
    let position = logs.position;
    let record_after = fs::read(logs.record()).unwrap();
    logs.forget_rows().await;
    logs.import(&[]);
    let read = logs.stored().await;
    logs.drop().await;

    assert_names_one_log(&progress, "access.log");
    assert_eq!(progress["source_positions"], json!({ "access.log": 10 }));
    assert_eq!(position, 10);
    assert_eq!(record_after, record);
    assert_eq!(read, (10..15).collect::<Vec<u32>>());
}

#[tokio::test]
async fn a_refused_current_log_holds_the_position_without_a_new_start() {
    let mut logs = NumberedLogs::create("refused_current_").await;
    logs.append("access.log.1", 0..20);
    logs.append("access.log", 20..30);
    logs.import(&[]);
    logs.append("access.log", 30..35);
    let log = logs.logs.join("access.log");

    for _ in 0..2 {
        let progress = logs.import(&refused(&log));
        assert_names_one_log(&progress, "access.log");
        assert_eq!(progress["source_positions"], json!({ "access.log": 30 }));
        assert!(!logs.skipped_lines());
    }
    logs.forget_rows().await;
    logs.import(&[]);
    let read = logs.stored().await;
    let skipped = logs.skipped_lines();
    logs.drop().await;

    assert_eq!(read, (30..35).collect::<Vec<u32>>());
    assert!(!skipped);
}

#[tokio::test]
async fn a_refused_older_link_with_unread_lines_is_named_and_read_once_it_answers() {
    use std::os::unix::fs::symlink;

    for variable in [
        "LANCACHE_TEST_STATUS_ERROR_PATH",
        "LANCACHE_TEST_STATUS_REFUSED_PATH",
    ] {
        // Brand-new link among the older logs.
        let mut logs = NumberedLogs::create("refused_new_link_").await;
        let target = logs.temp.path().join("target.log");
        fs::write(&target, numbered_logs::text(0..10)).unwrap();
        let link = logs.logs.join("access.log.1");
        symlink(&target, &link).unwrap();
        logs.append("access.log", 10..20);

        let first = logs.import(&[(variable, link.as_os_str())]);
        let first_read = logs.stored().await;
        let first_position = logs.position;
        logs.append("access.log", 20..25);
        logs.forget_rows().await;
        let second = logs.import(&[(variable, link.as_os_str())]);
        let second_read = logs.stored().await;
        let second_skipped = logs.skipped_lines();
        logs.forget_rows().await;
        let answered = logs.import(&[]);
        let answered_read = logs.stored().await;
        logs.forget_rows().await;
        logs.import(&[]);
        let read_after = logs.stored().await;
        logs.drop().await;

        assert_eq!(first["terminal_status"], "partial", "{variable}: {first}");
        assert_names_one_log(&first, "access.log.1");
        assert_eq!(first["files_left_unread"], 1, "{variable}: {first}");
        assert_eq!(first_read, (10..20).collect::<Vec<u32>>(), "{variable}");
        assert_eq!(first_position, 10, "{variable}");
        assert_eq!(second["files_left_unread"], 1, "{variable}: {second}");
        assert_eq!(second_read, (20..25).collect::<Vec<u32>>(), "{variable}");
        assert!(!second_skipped, "{variable}");
        assert_eq!(answered["files_left_unread"], 0, "{variable}: {answered}");
        assert_eq!(answered["source_positions"]["access.log"], 25, "{variable}");
        assert_eq!(answered_read, (0..10).collect::<Vec<u32>>(), "{variable}");
        assert!(read_after.is_empty(), "{variable}: {read_after:?}");

        // Link that was read partway as the current log, rotated with unread lines, then refused.
        let mut rotated = NumberedLogs::create("refused_rot_link_").await;
        rotated.append("access.log.1", 0..10);
        let curr_target = rotated.temp.path().join("curr_target.log");
        fs::write(&curr_target, numbered_logs::text(10..40)).unwrap();
        let curr_link = rotated.logs.join("access.log");
        symlink(&curr_target, &curr_link).unwrap();
        rotated.import(&[]);
        {
            use std::io::Write;
            fs::OpenOptions::new()
                .append(true)
                .open(&curr_target)
                .unwrap()
                .write_all(numbered_logs::text(40..60).as_bytes())
                .unwrap();
        }
        rotated.rename("access.log.1", "access.log.2");
        rotated.rename("access.log", "access.log.1");
        rotated.append("access.log", 60..75);
        let rotated_link = rotated.logs.join("access.log.1");

        rotated.forget_rows().await;
        let first = rotated.import(&[(variable, rotated_link.as_os_str())]);
        let first_read = rotated.stored().await;
        let first_position = rotated.position;
        rotated.append("access.log", 75..80);
        rotated.forget_rows().await;
        let second = rotated.import(&[(variable, rotated_link.as_os_str())]);
        let second_read = rotated.stored().await;
        let second_skipped = rotated.skipped_lines();
        rotated.forget_rows().await;
        let answered = rotated.import(&[]);
        let answered_read = rotated.stored().await;
        rotated.forget_rows().await;
        rotated.import(&[]);
        let read_after = rotated.stored().await;
        rotated.drop().await;

        assert_eq!(first["terminal_status"], "partial", "{variable}: {first}");
        assert_names_one_log(&first, "access.log.1");
        assert_eq!(first["files_left_unread"], 1, "{variable}: {first}");
        assert_eq!(first_read, (60..75).collect::<Vec<u32>>(), "{variable}");
        assert_eq!(first_position, 55, "{variable}");
        assert_eq!(second["files_left_unread"], 1, "{variable}: {second}");
        assert_eq!(second_read, (75..80).collect::<Vec<u32>>(), "{variable}");
        assert!(!second_skipped, "{variable}");
        assert_eq!(answered["files_left_unread"], 0, "{variable}: {answered}");
        assert_eq!(answered["source_positions"]["access.log"], 80, "{variable}");
        assert_eq!(answered_read, (40..60).collect::<Vec<u32>>(), "{variable}");
        assert!(read_after.is_empty(), "{variable}: {read_after:?}");
    }
}

#[tokio::test]
async fn a_read_link_that_refuses_is_not_read_a_second_time() {
    use std::os::unix::fs::{symlink, MetadataExt};

    for variable in [
        "LANCACHE_TEST_STATUS_ERROR_PATH",
        "LANCACHE_TEST_STATUS_REFUSED_PATH",
    ] {
        let mut logs = NumberedLogs::create("refused_read_link_").await;
        let target = logs.temp.path().join("target.log");
        fs::write(&target, numbered_logs::text(0..10)).unwrap();
        let link = logs.logs.join("access.log.1");
        symlink(&target, &link).unwrap();
        let link_ino = fs::symlink_metadata(&link).unwrap().ino();
        let target_ino = fs::metadata(&target).unwrap().ino();
        logs.append("access.log", 10..20);
        logs.import(&[]);

        logs.append("access.log", 20..25);
        logs.forget_rows().await;
        let refused_first = logs.import(&[(variable, link.as_os_str())]);
        let refused_first_read = logs.stored().await;
        let saved_while_refused = lancache_processor::log_resume::load(&logs.record());
        let saved_mark = saved_while_refused.stems["access.log"].older_files[0].clone();

        logs.append("access.log", 25..30);
        logs.forget_rows().await;
        let refused_second = logs.import(&[(variable, link.as_os_str())]);
        let refused_second_read = logs.stored().await;
        let refused_second_skipped = logs.skipped_lines();

        logs.append("access.log", 30..32);
        logs.forget_rows().await;
        let answered = logs.import(&[]);
        let answered_read = logs.stored().await;
        let final_position = logs.position;
        logs.drop().await;

        assert_ne!(saved_mark.identity.second, link_ino, "{variable}");
        assert_ne!(saved_mark.identity.second, target_ino, "{variable}");
        for progress in [&refused_first, &refused_second, &answered] {
            assert_eq!(progress["terminal_status"], "completed", "{variable}: {progress}");
            assert_eq!(progress["files_left_unread"], 0, "{variable}: {progress}");
        }
        assert_eq!(refused_first_read, (20..25).collect::<Vec<u32>>(), "{variable}");
        assert_eq!(refused_second_read, (25..30).collect::<Vec<u32>>(), "{variable}");
        assert!(!refused_second_skipped, "{variable}");
        assert_eq!(answered_read, vec![30, 31], "{variable}");
        assert_eq!(final_position, 32, "{variable}");
    }
}

async fn run_listed_numbers_single(mode: &str, older: bool, passes: u32, rotate_again: bool) {
    let mut logs = NumberedLogs::create("listed_single_").await;
    let listed = [("LANCACHE_TEST_LISTED_NUMBERS", OsStr::new(mode))];
    if older {
        logs.append("access.log.1", 0..10);
    }
    let base = if older { 10 } else { 0 };
    logs.append("access.log", base..40);
    logs.import(&listed);
    logs.append("access.log", 40..60);
    if older {
        logs.rename("access.log.1", "access.log.2");
    }
    logs.rename("access.log", "access.log.1");
    logs.append("access.log", 60..100);
    let mut refused_path = logs.logs.join("access.log.1");
    let mut end = 100u32;
    for pass in 0..passes {
        logs.import(&[
            ("LANCACHE_TEST_LISTED_NUMBERS", OsStr::new(mode)),
            ("LANCACHE_TEST_STATUS_ERROR_PATH", refused_path.as_os_str()),
        ]);
        logs.append("access.log", end..end + 5);
        end += 5;
        if rotate_again && pass == 0 {
            if older {
                logs.rename("access.log.2", "access.log.3");
            }
            logs.rename("access.log.1", "access.log.2");
            logs.rename("access.log", "access.log.1");
            logs.append("access.log", end..end + 7);
            end += 7;
            refused_path = logs.logs.join("access.log.2");
        }
    }
    for _ in 0..2 {
        logs.import(&listed);
    }
    let stored = logs.stored().await;
    let position = logs.position;
    logs.drop().await;

    let label = format!("mode={mode} older={older} passes={passes} rotate_again={rotate_again}");
    assert_eq!(stored, (0..end).collect::<Vec<u32>>(), "{label}");
    assert_eq!(position, u64::from(end), "{label}");
}

async fn run_listed_numbers_moves(mode: &str) {
    let mut logs = NumberedLogs::create("listed_moves_").await;
    let listed = [("LANCACHE_TEST_LISTED_NUMBERS", OsStr::new(mode))];
    logs.append("access.log", 0..40);
    logs.import(&listed);
    logs.append("access.log", 40..60);
    logs.rename("access.log", "access.log.1");
    logs.append("access.log", 60..100);
    let refused_path = logs.logs.join("access.log.1");
    logs.import(&[
        ("LANCACHE_TEST_LISTED_NUMBERS", OsStr::new(mode)),
        ("LANCACHE_TEST_STATUS_ERROR_PATH", refused_path.as_os_str()),
    ]);
    logs.append("access.log", 100..110);
    logs.rename("access.log.1", "access.log.2");
    logs.rename("access.log", "access.log.1");
    logs.append("access.log", 110..130);
    logs.import(&[
        ("LANCACHE_TEST_LISTED_NUMBERS", OsStr::new(mode)),
        ("LANCACHE_TEST_STATUS_ERROR_PATH", refused_path.as_os_str()),
    ]);
    logs.append("access.log", 130..133);
    for _ in 0..2 {
        logs.import(&listed);
    }
    let stored = logs.stored().await;
    let position = logs.position;
    logs.drop().await;

    assert_eq!(stored, (0..133).collect::<Vec<u32>>(), "mode={mode}");
    assert_eq!(position, 133, "mode={mode}");
}

#[tokio::test]
async fn changed_listed_numbers_lose_no_line_and_import_none_twice() {
    for mode in ["other", "same"] {
        for older in [false, true] {
            for passes in [1, 2] {
                for rotate_again in [false, true] {
                    run_listed_numbers_single(mode, older, passes, rotate_again).await;
                }
            }
        }
        run_listed_numbers_moves(mode).await;
    }
}
