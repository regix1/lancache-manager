// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! Hash matching of missing marks must keep log order and prefer the newest mark that fits.

use std::fs::{self, File};
use std::io::Write;
use std::path::Path;

use flate2::write::GzEncoder;
use flate2::Compression;
use lancache_processor::log_purge::file_identity;
use lancache_processor::log_resume::{
    deleted_records, marks_of_logs, tail_crc, FileMark, StemResume, TAIL_CRC_BYTES,
};

fn write_gzip(path: &Path, contents: &[u8]) {
    let file = File::create(path).expect("create compressed log");
    let mut encoder = GzEncoder::new(file, Compression::default());
    encoder.write_all(contents).expect("write compressed log");
    encoder.finish().expect("finish compressed log");
}

#[test]
fn a_new_log_sharing_a_deleted_logs_tail_does_not_take_its_mark() {
    let temp = tempfile::tempdir().expect("create fixture directory");
    let oldest = temp.path().join("access.log.1");
    let packed = temp.path().join("access.log.1.gz");
    let current = temp.path().join("access.log");

    let tail_0 = format!("{}\n", "x".repeat(TAIL_CRC_BYTES as usize - 1));
    let tail_1 = format!("{}\n", "y".repeat(TAIL_CRC_BYTES as usize - 1));
    let log_0 = format!("old-0\n{tail_0}");
    let log_1 = format!("old-1\n{tail_1}");
    let new_log = format!("new-0\n{tail_0}");
    assert_eq!(log_0.len(), new_log.len());

    fs::write(&oldest, &log_0).expect("write oldest log");
    fs::write(&current, &log_1).expect("write current log");
    let mark_0 = FileMark {
        identity: file_identity(&oldest).expect("read oldest identity"),
        len: log_0.len() as u64,
        records: 2,
        offset: Some(log_0.len() as u64),
        tail_crc: Some(tail_crc(&oldest, log_0.len() as u64).expect("hash oldest log")),
        unread: false,
        may_hold_unread: false,
    };
    let saved = StemResume {
        position: 4,
        older_files: vec![mark_0.clone()],
        file_identity: file_identity(&current).expect("read current identity"),
        offset: log_1.len() as u64,
        file_records: 2,
        tail_crc: tail_crc(&current, log_1.len() as u64).expect("hash current log"),
    };

    // Delete log 0, pack log 1 under a new identity, and write a new current log with the same
    // trailing 4096 bytes and offset as log 0 but different bytes before that tail.
    fs::remove_file(&oldest).expect("delete oldest log");
    write_gzip(&packed, log_1.as_bytes());
    fs::remove_file(&current).expect("remove original current log");
    fs::write(&current, &new_log).expect("write replacement current log");

    let named = marks_of_logs(&saved, &[packed, current], &[]);
    assert_eq!(named, vec![Some(1), None]);
    assert_eq!(deleted_records(&saved, &named), Some(mark_0.records));
}
