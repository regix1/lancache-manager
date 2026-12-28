// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! nginx and the app share the cache folders and the logs through their owner, group and mode. A clear that
//! empties a cache folder, and a removal that puts a new log in the place of an old one, must leave all three
//! as they were, or the other program can no longer write or read there.
#![cfg(target_os = "linux")]

#[allow(dead_code)] // nothing is imported here, so only the log line is used
mod ingest_run;
mod purge_run;

use std::ffi::OsStr;
use std::fs;
use std::io::Write;
use std::os::unix::fs::{chown, MetadataExt, PermissionsExt};
use std::path::Path;
use std::process::Command;

const NGINX_USER: u32 = 33;
const SHARED_GROUP: u32 = 1000;

/// Gives `path` this mode and, when the test runs as root, an owner and a group that are not the test's own.
/// Another user may not give a file away, so only the mode is checked then.
fn share(path: &Path, mode: u32) {
    if fs::metadata("/proc/self").unwrap().uid() == 0 {
        chown(path, Some(NGINX_USER), Some(SHARED_GROUP)).unwrap();
    }
    fs::set_permissions(path, fs::Permissions::from_mode(mode)).unwrap();
}

/// Owner, group and mode, as `ls -ln` shows them.
fn rights(path: &Path) -> String {
    let status = fs::metadata(path).unwrap();
    format!(
        "{}:{} {:o}",
        status.uid(),
        status.gid(),
        status.mode() & 0o7777
    )
}

#[test]
fn an_rsync_clear_leaves_the_owner_and_rights_of_the_cache_folders() {
    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    let folders = [("00", 0o775), ("ab", 0o2770), ("ff", 0o700)];
    for (name, mode) in folders {
        let folder = cache.join(name);
        fs::create_dir_all(folder.join("cd")).unwrap();
        fs::write(folder.join("cd").join("cached"), "body").unwrap();
        share(&folder, mode);
    }
    let all_rights = || folders.map(|(name, _)| format!("{name}: {}", rights(&cache.join(name))));
    let before = all_rights();

    let output = Command::new(env!("CARGO_BIN_EXE_cache_clear"))
        .arg(&cache)
        .arg(temp.path().join("progress.json"))
        .arg("rsync")
        .arg("1")
        .output()
        .unwrap();
    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    for (name, _) in folders {
        assert!(
            !cache.join(name).join("cd").exists(),
            "{name} was not cleared, so the test proves nothing"
        );
    }

    assert_eq!(
        all_rights(),
        before,
        "the clear changed who may use the cache folders"
    );
}

/// A log of two lines, as nginx or logrotate leaves it under this name.
fn write_log(path: &Path) {
    let lines = ["/removed", "/kept"].map(ingest_run::steam_line).concat();
    let contents = match path.extension().and_then(OsStr::to_str) {
        Some("gz") => {
            let mut encoder =
                flate2::write::GzEncoder::new(Vec::new(), flate2::Compression::default());
            encoder.write_all(lines.as_bytes()).unwrap();
            encoder.finish().unwrap()
        }
        Some("zst") => zstd::encode_all(lines.as_bytes(), 3).unwrap(),
        _ => lines.into_bytes(),
    };
    fs::write(path, contents).unwrap();
}

#[test]
fn a_removal_leaves_the_owner_and_rights_of_the_logs_it_rewrites() {
    let temp = tempfile::tempdir().unwrap();
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let files = [
        ("access.log", 0o644),
        ("access.log.1", 0o640),
        ("access.log.2.gz", 0o664),
        ("access.log.3.zst", 0o660),
    ];
    for (name, mode) in files {
        write_log(&logs.join(name));
        share(&logs.join(name), mode);
    }
    let all_rights = || files.map(|(name, _)| format!("{name}: {}", rights(&logs.join(name))));
    let before = all_rights();
    let request = temp.path().join("request.json");
    fs::write(&request, r#"{"urls":["/removed"]}"#).unwrap();
    let report = temp.path().join("report.json");

    let output = purge_run::run_log_purge(&logs, &request, &report, &[], &[]);
    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    let written: serde_json::Value =
        serde_json::from_str(&fs::read_to_string(&report).unwrap()).unwrap();
    assert_eq!(
        written["lines_removed"],
        files.len(),
        "not every log was rewritten, so the test proves nothing: {written}"
    );

    assert_eq!(
        all_rights(),
        before,
        "the removal changed who may read and write the logs"
    );
}
