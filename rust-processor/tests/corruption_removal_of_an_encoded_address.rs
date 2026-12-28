// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! nginx reads the `%XX` of an address once to name the cached file. The removal of a corrupted file that was
//! requested with an encoded `?` or an encoded `%` removes that file, and no file whose name a second reading gives.
#![cfg(target_os = "linux")]

#[allow(dead_code)] // this test scans with the shared module and removes the cached file itself
mod corruption_removal;
mod ingest_run;

use std::fs;
use std::process::Command;

use ingest_run::IngestSchema;
use lancache_processor::cache_utils;
use serde_json::json;

const SERVICE: &str = "epicgames";
/// As many misses as the scan needs to report a file.
const REPEATS: usize = 3;

struct Case {
    requested: &'static str,
    /// The path in the cache key of the requested file.
    cached_as: &'static str,
    /// The path a second reading of the address gives, which is another file.
    another_file: &'static str,
}

const CASES: [Case; 2] = [
    Case {
        requested: "/files/a%3Fb.chunk",
        cached_as: "/files/a?b.chunk",
        another_file: "/files/a",
    },
    Case {
        requested: "/files/a%2541.chunk",
        cached_as: "/files/a%41.chunk",
        another_file: "/files/aA.chunk",
    },
];

#[tokio::test]
async fn removing_a_corrupted_file_removes_the_file_nginx_stored_for_an_encoded_address() {
    let mut wrong = Vec::new();
    for case in &CASES {
        let schema = IngestSchema::create("encoded_corruption_").await;
        let temp = tempfile::tempdir().unwrap();
        let logs = temp.path().join("logs");
        let cache = temp.path().join("cache");
        fs::create_dir_all(&logs).unwrap();
        let lines: String = (0..REPEATS as u32)
            .map(|second| corruption_removal::missed_line(SERVICE, case.requested, second))
            .collect();
        fs::write(logs.join("access.log"), lines).unwrap();
        schema.import(&logs, temp.path(), &json!({ "access.log": 0 }), &[]);
        let stored: Vec<String> = sqlx::query_scalar(r#"SELECT DISTINCT "Url" FROM "LogEntries""#)
            .fetch_all(&schema.pool)
            .await
            .unwrap();
        // Each scan puts one of the two files into the cache, so the second one sees both.
        let scanned = [case.another_file, case.cached_as].map(|url| {
            corruption_removal::scan(&schema, temp.path(), &logs, SERVICE, url, REPEATS)
        });
        let removal = Command::new(env!("CARGO_BIN_EXE_cache_corruption"))
            .arg("remove")
            .arg(&logs)
            .arg(&cache)
            .arg(SERVICE)
            .arg(temp.path().join("removal.json"))
            .arg("--evidence-file")
            .arg(temp.path().join("evidence.json"))
            .env("DATABASE_URL", schema.scoped_database_url())
            .output()
            .unwrap();
        schema.drop().await;

        assert_eq!(
            stored,
            [case.requested],
            "the import stores another address"
        );
        for scan in scanned {
            scan.unwrap_or_else(|error| panic!("{}: {error}", case.requested));
        }
        let exists = |url: &str| {
            cache_utils::cache_path_for_digest(
                &cache,
                cache_utils::calculate_md5_digest(&ingest_run::slice_key(
                    &format!("{SERVICE}{url}"),
                    cache_utils::DEFAULT_SLICE_SIZE,
                    0,
                )),
            )
            .exists()
        };
        if exists(case.cached_as) || !exists(case.another_file) || !removal.status.success() {
            wrong.push(format!(
                "requested {}: its file {} is left: {}, the other file {} is left: {}, the removal said:\n{}",
                case.requested,
                case.cached_as,
                exists(case.cached_as),
                case.another_file,
                exists(case.another_file),
                String::from_utf8_lossy(&removal.stderr)
            ));
        }
    }

    assert!(
        wrong.is_empty(),
        "the removal of a corrupted file did not remove exactly that file:\n{}",
        wrong.join("\n")
    );
}
