// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! When a full cache disk or quota prevents writing a repair receipt, clearing the cache still
//! deletes its files and completes without leaving a temporary or partial receipt behind. Other
//! errors such as missing permissions still fail and leave the cache files untouched.
#![cfg(target_os = "linux")]

mod deny_open;

use std::fs;
use std::process::Command;

use serde_json::Value;
use uuid::Uuid;

const SAMPLE_DIGEST: &str = "0123456789abcdef0123456789abcdef";

#[test]
fn cache_clear_deletes_files_when_receipt_hits_full_disk_and_fails_on_other_errors() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let mut wrong = Vec::new();

    for (errno, stage, expect_success) in [
        ("ENOSPC", "create", true),
        ("ENOSPC", "write", true),
        ("ENOSPC", "sync", true),
        ("ENOSPC", "dir_sync", true),
        ("EDQUOT", "create", true),
        ("EDQUOT", "write", true),
        ("EDQUOT", "sync", true),
        ("EDQUOT", "dir_sync", true),
        ("EACCES", "create", false),
        ("EACCES", "write", false),
    ] {
        let case = temp.path().join(format!("{errno}_{stage}"));
        let cache = case.join("cache");
        let cached = cache.join("00").join("00").join(SAMPLE_DIGEST);
        fs::create_dir_all(cached.parent().unwrap()).unwrap();
        fs::write(&cached, b"cache").unwrap();
        let canonical_cache = cache.canonicalize().unwrap();
        let progress_path = case.join("progress.json");
        let hit_file = case.join("hit");
        let operation_id = Uuid::new_v4().to_string();

        let output = Command::new(env!("CARGO_BIN_EXE_cache_clear"))
            .arg(&cache)
            .arg(&progress_path)
            .arg("preserve")
            .arg("1")
            .arg("--operation-id")
            .arg(&operation_id)
            .env("LD_PRELOAD", &shim)
            .env("LANCACHE_TEST_RECEIPT_DIR", &canonical_cache)
            .env("LANCACHE_TEST_RECEIPT_STAGE", stage)
            .env("LANCACHE_TEST_RECEIPT_ERRNO", errno)
            .env("LANCACHE_TEST_RECEIPT_HIT_FILE", &hit_file)
            .output()
            .unwrap();
        let stderr = String::from_utf8_lossy(&output.stderr);
        assert!(
            hit_file.exists(),
            "{errno} at {stage}: injected receipt failure never ran; stderr:\n{stderr}"
        );

        let leftover_receipts: Vec<String> = fs::read_dir(&canonical_cache)
            .unwrap()
            .flatten()
            .map(|entry| entry.file_name().to_string_lossy().into_owned())
            .filter(|name| name.starts_with(".lancache-repair-"))
            .collect();

        if expect_success {
            let progress: Value =
                serde_json::from_slice(&fs::read(&progress_path).unwrap()).unwrap();
            if !output.status.success()
                || progress["status"] != "completed"
                || cached.exists()
                || (stage != "dir_sync" && !leftover_receipts.is_empty())
            {
                wrong.push(format!(
                    "{errno} at {stage}: exit={}, progress={}, file_exists={}, receipts={leftover_receipts:?}, stderr={}",
                    output.status,
                    progress["status"],
                    cached.exists(),
                    stderr.trim()
                ));
            }
        } else if output.status.success() || !cached.exists() {
            wrong.push(format!(
                "{errno} at {stage}: expected failure keeping the file, exit={}, file_exists={}, stderr={}",
                output.status,
                cached.exists(),
                stderr.trim()
            ));
        }
    }

    assert!(wrong.is_empty(), "{}", wrong.join("\n"));
}
