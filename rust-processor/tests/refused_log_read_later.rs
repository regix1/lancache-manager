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
