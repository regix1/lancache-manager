// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! An rsync-mode clear of a cache whose folders are already empty (a second clear in a row, a new
//! install) must complete. Its workers all reach the shared empty template folder at once, and a
//! worker that fails to share it leaves its folder uncleared and fails the whole clear.
#![cfg(target_os = "linux")]

use std::fs;
use std::process::Command;

const CLEARS: usize = 5;
const WORKERS: &str = "8";

#[test]
fn an_rsync_clear_of_an_empty_cache_completes() {
    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    for folder in 0..=0xff_u32 {
        fs::create_dir_all(cache.join(format!("{folder:02x}"))).unwrap();
    }
    // The template folder is made under the temp directory; keep it inside this test's folder.
    let template_root = temp.path().join("tmp");
    fs::create_dir_all(&template_root).unwrap();

    // Each clear is a new process, so each one starts with no template folder.
    for clear in 1..=CLEARS {
        let progress_path = temp.path().join(format!("progress-{clear}.json"));
        let output = Command::new(env!("CARGO_BIN_EXE_cache_clear"))
            .arg(&cache)
            .arg(&progress_path)
            .arg("rsync")
            .arg(WORKERS)
            .env("TMPDIR", &template_root)
            .output()
            .unwrap();
        let stderr = String::from_utf8_lossy(&output.stderr);
        let progress: serde_json::Value =
            serde_json::from_slice(&fs::read(&progress_path).unwrap()).unwrap();
        assert_eq!(
            progress["status"], "completed",
            "rsync clear {clear} of {CLEARS} on an empty cache did not complete: {progress}\n{stderr}"
        );
        assert!(
            output.status.success(),
            "rsync clear {clear} of {CLEARS} exited with {}:\n{stderr}",
            output.status
        );
    }
}
