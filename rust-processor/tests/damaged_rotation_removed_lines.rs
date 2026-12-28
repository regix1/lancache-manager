// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A service log removal counts the readable lines of a damaged rotated log it deletes, the number the
//! line count gave for the same files before the removal. A delete of whole log files reports their bytes,
//! and needs no file of its own to do so.

mod log_manager_run;
mod program_events;

use std::fs;
use std::io::Write;
use std::process::{Command, Output};

use flate2::write::GzEncoder;
use flate2::Compression;

#[test]
fn removal_counts_the_readable_lines_of_a_damaged_rotation() {
    let temp = tempfile::tempdir().unwrap();
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let current = logs.join("steam-access.log");
    let rotated = logs.join("steam-access.log.1.gz");
    fs::write(&current, b"line 1\nline 2\n").unwrap();
    let mut encoder = GzEncoder::new(Vec::new(), Compression::default());
    for number in 0..50_000 {
        writeln!(encoder, "line {number}").unwrap();
    }
    let whole = encoder.finish().unwrap();
    fs::write(&rotated, &whole[..whole.len() / 2]).unwrap();
    let assert_succeeded = |output: &Output| {
        assert!(
            output.status.success(),
            "{}",
            String::from_utf8_lossy(&output.stderr)
        );
    };

    let count = Command::new(env!("CARGO_BIN_EXE_log_service_manager"))
        .arg("count-lines")
        .arg(&logs)
        .arg("--progress")
        .output()
        .unwrap();
    assert_succeeded(&count);
    let counted = program_events::last_event(&count)["context"]["linesProcessed"]
        .as_u64()
        .unwrap();
    assert!(
        counted > 2,
        "the damaged rotation has no readable line, so the test proves nothing"
    );
    let (removal, removed) = log_manager_run::run_log_manager(
        &["remove".as_ref(), logs.as_os_str(), "steam".as_ref()],
        &temp.path().join("remove.json"),
        &[],
    );
    assert_succeeded(&removal);

    assert!(!current.exists() && !rotated.exists());
    assert!(
        removed["lines_removed"] == counted && removed["lines_processed"] == counted,
        "both files with {counted} counted lines were deleted, but the removal reported {} lines removed and {} read",
        removed["lines_removed"],
        removed["lines_processed"]
    );
}

#[test]
fn a_deleted_log_is_reported_in_the_last_event_while_no_file_can_be_made() {
    let temp = tempfile::tempdir().unwrap();
    let log = temp.path().join("access.log");
    fs::write(&log, b"one\ntwo\n").unwrap();
    let missing = temp.path().join("missing");

    let output = Command::new(env!("CARGO_BIN_EXE_log_service_manager"))
        .arg("delete-file")
        .arg(&log)
        .arg("--progress")
        .env("TMPDIR", &missing)
        .env("TMP", &missing)
        .env("TEMP", &missing)
        .output()
        .unwrap();

    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    let answer = program_events::last_event(&output);
    assert_eq!(answer["status"], "completed", "{answer}");
    assert_eq!(answer["context"]["bytesDeleted"], 8, "{answer}");
    assert!(!log.exists());
}
