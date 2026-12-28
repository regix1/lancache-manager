// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! Some mounts give every file a new number, for example after a remount. The logs are the same ones, so an
//! import goes on where the last one stopped, and a purge and a line count still know which lines were read.
//! The history that was there before the first import stays out.
#![cfg(target_os = "linux")]

mod deny_open;
mod ingest_run;
mod numbered_logs;
mod program_events;
mod purge_run;

use std::fs;
use std::ops::Range;
use std::process::Command;

use lancache_processor::log_purge::file_identity;
use numbered_logs::NumberedLogs;
use serde_json::Value;

/// The lines before the first import, the ones it reads and the ones that come after the new numbers.
const HISTORY: Range<u32> = 0..40;
const READ: Range<u32> = 40..50;
const UNREAD: Range<u32> = 50..55;

/// The logs that hold the history, oldest first. The last one is the log nginx writes.
const FOLDERS: [(&str, &[(&str, Range<u32>)]); 4] = [
    ("one log", &[("access.log", 0..40)]),
    (
        "a rotated log",
        &[("access.log.1", 0..30), ("access.log", 30..40)],
    ),
    (
        "a rotated log and an archive",
        &[
            ("access.log.2.gz", 0..20),
            ("access.log.1", 20..30),
            ("access.log", 30..40),
        ],
    ),
    (
        "two archives",
        &[
            ("access.log.3.gz", 0..15),
            ("access.log.2.gz", 15..20),
            ("access.log.1", 20..30),
            ("access.log", 30..40),
        ],
    ),
];

/// The folder after the first import, which starts behind the history.
async fn first_import(files: &[(&str, Range<u32>)]) -> NumberedLogs {
    let mut logs = NumberedLogs::create("renumbered_").await;
    for (name, numbers) in files {
        match name.strip_suffix(".gz") {
            Some(plain) => {
                logs.append(plain, numbers.clone());
                logs.compress(plain, name);
            }
            None => logs.append(name, numbers.clone()),
        }
    }
    logs.position = u64::from(HISTORY.end);
    logs.append("access.log", READ);
    logs.import(&[]);
    logs
}

/// Puts a copy of every log in its place. The old files are there until the copies are made, so no copy gets
/// an old number.
fn renumber(logs: &NumberedLogs) {
    let copies = logs.temp.path().join("copies");
    fs::create_dir(&copies).unwrap();
    for entry in fs::read_dir(&logs.logs).unwrap() {
        let old = entry.unwrap();
        let copy = copies.join(old.file_name());
        fs::copy(old.path(), &copy).unwrap();
        assert_ne!(
            file_identity(&old.path()).unwrap(),
            file_identity(&copy).unwrap()
        );
    }
    fs::remove_dir_all(&logs.logs).unwrap();
    fs::rename(copies, &logs.logs).unwrap();
}

/// The first and last number of each unbroken run.
fn runs(numbers: &[u32]) -> Vec<String> {
    let mut runs: Vec<(u32, u32)> = Vec::new();
    for number in numbers {
        match runs.last_mut() {
            Some((_, last)) if *last + 1 == *number => *last = *number,
            _ => runs.push((*number, *number)),
        }
    }
    runs.iter()
        .map(|(first, last)| format!("{first} to {last}"))
        .collect()
}

#[tokio::test]
async fn an_import_goes_on_after_the_logs_got_new_numbers() {
    let mut wrong = Vec::new();
    for (folder, files) in FOLDERS {
        for rotated in ["no", "before the new numbers", "after the new numbers"] {
            let mut logs = first_import(files).await;
            let first = logs.stored().await;
            let rotate = |logs: &NumberedLogs| {
                for (name, _) in files {
                    let (stem, extension) = match name.strip_suffix(".gz") {
                        Some(stem) => (stem, ".gz"),
                        None => (*name, ""),
                    };
                    let age: u32 = stem
                        .strip_prefix("access.log.")
                        .map_or(0, |age| age.parse().unwrap());
                    logs.rename(name, &format!("access.log.{}{extension}", age + 1));
                }
            };
            if rotated == "before the new numbers" {
                rotate(&logs);
            }
            renumber(&logs);
            if rotated == "after the new numbers" {
                rotate(&logs);
            }
            logs.append("access.log", UNREAD);
            let progress = logs.import(&[]);
            let second = logs.stored().await;
            let position = logs.position;
            logs.drop().await;

            assert_eq!(
                first,
                READ.collect::<Vec<u32>>(),
                "{folder}: the first import did not start behind the history"
            );
            assert_eq!(progress["terminal_status"], "completed", "{progress}");
            if second != (READ.start..UNREAD.end).collect::<Vec<u32>>()
                || position != u64::from(UNREAD.end)
            {
                wrong.push(format!(
                    "{folder}, rotated: {rotated}: lines {} are stored and the position is {position}",
                    runs(&second).join(", ")
                ));
            }
        }
    }

    assert!(
        wrong.is_empty(),
        "only lines 40 to 54 are new, and the logs have 55 lines:\n{}",
        wrong.join("\n")
    );
}

#[tokio::test]
async fn a_purge_knows_the_read_lines_after_the_logs_got_new_numbers() {
    let mut wrong = Vec::new();
    for (folder, files) in FOLDERS {
        for keep_unread in [true, false] {
            let mut logs = first_import(files).await;
            renumber(&logs);
            logs.append("access.log", UNREAD);
            // Three lines of the history and three the import read.
            let removed = logs
                .try_purge(37..43, keep_unread, &[])
                .map_err(|messages| messages.lines().last().unwrap_or_default().to_string());
            let position = logs.position;
            logs.import(&[]);
            let stored = logs.stored().await;
            logs.drop().await;

            if removed != Ok(6)
                || position != u64::from(READ.end) - 6
                || stored != (READ.start..UNREAD.end).collect::<Vec<u32>>()
            {
                wrong.push(format!(
                    "{folder}, keep unread lines {keep_unread}: removed {removed:?}, the position is {position}, and lines {} are stored after the next import",
                    runs(&stored).join(", ")
                ));
            }
        }
    }

    assert!(
        wrong.is_empty(),
        "the purge takes 6 read lines off position 50, and only lines 40 to 54 are new:\n{}",
        wrong.join("\n")
    );
}

/// What `count-lines` says about the read lines whose logs are gone.
fn lines_of_deleted_logs(logs: &NumberedLogs) -> Value {
    let output = Command::new(env!("CARGO_BIN_EXE_log_service_manager"))
        .arg("count-lines")
        .arg(&logs.logs)
        .arg("--progress")
        .arg("--resume")
        .arg(logs.record())
        .output()
        .unwrap();
    program_events::last_event(&output)["context"]["staleReadRecords"]["access.log"].clone()
}

#[tokio::test]
async fn a_line_count_names_no_deleted_log_after_the_logs_got_new_numbers() {
    let mut wrong = Vec::new();
    for (folder, files) in FOLDERS {
        let logs = first_import(files).await;
        let before = lines_of_deleted_logs(&logs);
        renumber(&logs);
        let after = lines_of_deleted_logs(&logs);
        logs.drop().await;

        assert_eq!(before["records"], 0, "{folder}: {before}");
        if after != before {
            wrong.push(format!(
                "{folder}: {} read lines count as deleted",
                after["records"]
            ));
        }
    }

    assert!(
        wrong.is_empty(),
        "no log was deleted:\n{}",
        wrong.join("\n")
    );
}
