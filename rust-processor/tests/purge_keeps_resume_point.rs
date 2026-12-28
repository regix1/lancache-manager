// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! After a purge the next import goes on where the last one stopped: it reads the lines nobody has read, in
//! whichever log they are, and no other line.
#![cfg(target_os = "linux")]

mod deny_open;
mod ingest_run;
mod numbered_logs;
mod purge_run;

use std::fs;

use numbered_logs::NumberedLogs;

/// Runs the next import with an empty table and returns the numbers it read, with whether it had to go
/// through read lines to find its place.
async fn read_next(logs: &mut NumberedLogs) -> (Vec<u32>, bool) {
    logs.forget_rows().await;
    let progress = logs.import(&[]);
    assert_eq!(progress["terminal_status"], "completed", "{progress}");
    (logs.stored().await, logs.skipped_lines())
}

fn numbers(ranges: &[std::ops::Range<u32>]) -> Vec<u32> {
    ranges.iter().cloned().flatten().collect()
}

#[tokio::test]
async fn the_import_goes_on_after_a_purge_of_a_plain_log() {
    let mut logs = NumberedLogs::create("purge_plain_").await;
    logs.append("access.log", 0..40);
    logs.import(&[]);
    let removed = logs.purge(5..10, false, &[]);
    logs.append("access.log", 40..45);
    let position = logs.position;
    let (read, skipped) = read_next(&mut logs).await;
    logs.drop().await;

    assert_eq!((removed, position), (5, 35));
    assert_eq!(read, numbers(&[40..45]));
    assert!(!skipped);
}

#[tokio::test]
async fn the_import_goes_on_after_a_purge_of_a_rotated_series() {
    let mut logs = NumberedLogs::create("purge_rotated_").await;
    logs.append("access.log.2", 0..30);
    logs.compress("access.log.2", "access.log.2.gz");
    logs.append("access.log.1", 30..50);
    logs.append("access.log", 50..60);
    logs.import(&[]);
    // Lines of all three logs.
    let removed = logs.purge(25..55, false, &[]);
    logs.append("access.log", 60..65);
    let position = logs.position;
    let (read, skipped) = read_next(&mut logs).await;
    logs.drop().await;

    assert_eq!((removed, position), (30, 30));
    assert_eq!(read, numbers(&[60..65]));
    assert!(!skipped);
}

#[tokio::test]
async fn the_import_goes_on_after_a_purge_when_logrotate_deleted_the_oldest_log() {
    let mut logs = NumberedLogs::create("purge_deleted_").await;
    logs.append("access.log.2", 0..30);
    logs.append("access.log.1", 30..50);
    logs.append("access.log", 50..60);
    logs.import(&[]);
    fs::remove_file(logs.logs.join("access.log.2")).unwrap();
    logs.purge(35..40, false, &[]);
    logs.append("access.log", 60..65);
    let position = logs.position;
    let (read, skipped) = read_next(&mut logs).await;
    logs.drop().await;

    // The deleted log's 30 lines leave the position with the five the purge took.
    assert_eq!(position, 25);
    assert_eq!(read, numbers(&[60..65]));
    assert!(!skipped);
}

#[tokio::test]
async fn late_lines_of_the_rotated_log_are_read_after_a_purge() {
    let mut logs = NumberedLogs::create("purge_late_").await;
    logs.append("access.log.1", 0..20);
    logs.append("access.log", 20..40);
    logs.import(&[]);
    logs.append("access.log.1", 100..105);
    // The purge asks for the late lines too, and keeps them because no import has read them.
    let removed = logs.purge(10..110, true, &[]);
    let (read, _) = read_next(&mut logs).await;
    logs.drop().await;

    assert_eq!(removed, 30);
    assert_eq!(read, numbers(&[100..105]));
}

#[tokio::test]
async fn unread_lines_after_a_log_that_does_not_open_stay_and_are_read() {
    let mut logs = NumberedLogs::create("purge_denied_").await;
    logs.append("access.log.1", 0..20);
    logs.append("access.log", 20..40);
    logs.import(&[]);
    logs.append("access.log", 40..70);
    let denied = logs.logs.join("access.log.1");
    let environment = [("LANCACHE_TEST_DENY_PATH", denied.as_os_str())];
    let removed = logs.purge(30..70, true, &environment);
    logs.forget_rows().await;
    logs.import(&environment);
    let read = logs.stored().await;
    logs.drop().await;

    assert_eq!(removed, 10);
    assert_eq!(read, numbers(&[40..70]));
}

#[tokio::test]
async fn late_lines_are_read_when_the_purge_takes_the_last_read_lines() {
    let mut logs = NumberedLogs::create("purge_tail_").await;
    logs.append("access.log.1", 0..20);
    logs.append("access.log", 20..40);
    logs.import(&[]);
    logs.append("access.log.1", 100..105);
    logs.append("access.log", 40..44);
    let removed = logs.purge(35..40, true, &[]);
    let (read, _) = read_next(&mut logs).await;
    logs.drop().await;

    assert_eq!(removed, 5);
    assert_eq!(read, numbers(&[40..44, 100..105]));
}

#[tokio::test]
async fn a_log_that_refused_its_status_is_read_on_after_a_purge() {
    let mut logs = NumberedLogs::create("purge_refused_").await;
    logs.append("access.log", 0..30);
    logs.import(&[]);
    logs.append("access.log", 30..50);
    logs.rename("access.log", "access.log.1");
    logs.append("access.log", 50..110);
    let refused = logs.logs.join("access.log.1");
    let progress = logs.import(&[("LANCACHE_TEST_STATUS_ERROR_PATH", refused.as_os_str())]);
    // Lines 20 to 39 of the new log.
    let removed = logs.purge(70..90, true, &[]);
    let (read, _) = read_next(&mut logs).await;
    logs.drop().await;

    assert_eq!(progress["files_left_unread"], 1, "{progress}");
    assert_eq!(removed, 20);
    assert_eq!(read, numbers(&[30..50]));
}

#[tokio::test]
async fn unread_lines_of_a_compressed_log_are_read_after_a_purge_of_it() {
    let mut logs = NumberedLogs::create("purge_archive_").await;
    logs.append("access.log", 0..30);
    logs.import(&[]);
    logs.append("access.log", 30..40);
    logs.compress("access.log", "access.log.1.gz");
    logs.append("access.log", 40..45);
    let removed = logs.purge(5..35, true, &[]);
    let (read, _) = read_next(&mut logs).await;
    logs.drop().await;

    assert_eq!(removed, 25);
    assert_eq!(read, numbers(&[30..45]));
}

#[tokio::test]
async fn a_purge_that_changes_nothing_leaves_the_record_as_it_is() {
    let mut logs = NumberedLogs::create("purge_nothing_").await;
    logs.append("access.log", 0..10);
    logs.import(&[]);
    // The purge would write the record in its own form.
    let record = fs::read_to_string(logs.record()).unwrap() + "\n";
    fs::write(logs.record(), &record).unwrap();
    let removed = logs.purge(500..510, false, &[]);
    let after = fs::read_to_string(logs.record()).unwrap();
    logs.drop().await;

    assert_eq!(removed, 0);
    assert_eq!(after, record);
}
