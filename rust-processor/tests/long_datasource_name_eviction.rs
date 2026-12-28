// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A log row holds only the first 100 characters of its datasource's name. The eviction scan still finds the
//! cache folder of such a datasource by the download's whole name, and never looks a download up in the folder
//! of another datasource whose name begins with the same 100 characters.

mod ingest_run;

use std::fs;
use std::process::Command;

use ingest_run::IngestSchema;
use lancache_processor::cache_utils;
use lancache_processor::models::{clamp_chars, LOG_ENTRY_DATASOURCE_MAX_CHARS};
use serde_json::json;

const CACHED: &str = "/depot/441/chunk/cached";
const GONE: &str = "/depot/441/chunk/gone";
/// Keeps a folder from being empty, since the scan judges nothing by an empty folder.
const UNRELATED: &str = "/depot/441/chunk/unrelated";

/// Runs one scan over `configured`, each a datasource name with the URLs its cache folder holds a file for, and
/// `downloads`, each a datasource name with the URL its one log row has. Returns whether each download is evicted.
async fn scan(configured: &[(&str, &str)], downloads: &[(&str, &str)]) -> Vec<bool> {
    let schema = IngestSchema::create("long_datasource_eviction_").await;
    for (datasource, url) in downloads {
        let id = ingest_run::insert_download(&schema.pool, "steam", "", datasource).await;
        let stored_name = clamp_chars(datasource, LOG_ENTRY_DATASOURCE_MAX_CHARS);
        ingest_run::insert_log_entry(&schema.pool, "steam", url, id, stored_name).await;
    }
    let temp = tempfile::tempdir().unwrap();
    let mut datasources = Vec::new();
    for (index, (name, url)) in configured.iter().enumerate() {
        let cache = temp.path().join(format!("cache-{index}"));
        let base = cache_utils::object_key_base("steam", url).unwrap();
        ingest_run::write_slice_zero(&cache, &base, cache_utils::DEFAULT_SLICE_SIZE);
        datasources.push(json!({
            "name": name,
            "cachePath": cache,
            "isDefault": index == 0,
            "keyScheme": "monolithic"
        }));
    }
    let config = temp.path().join("datasources.json");
    fs::write(&config, serde_json::to_vec(&datasources).unwrap()).unwrap();

    let output = Command::new(env!("CARGO_BIN_EXE_cache_eviction_scan"))
        .arg(&config)
        .arg("none")
        .env("DATABASE_URL", schema.scoped_database_url())
        .output()
        .unwrap();
    let evicted = sqlx::query_scalar(r#"SELECT "IsEvicted" FROM "Downloads" ORDER BY "Id""#)
        .fetch_all(&schema.pool)
        .await
        .unwrap();
    schema.drop().await;

    assert!(
        output.status.success(),
        "the eviction scan failed:\n{}",
        String::from_utf8_lossy(&output.stderr)
    );
    evicted
}

#[tokio::test]
async fn a_download_whose_file_is_gone_is_evicted_whatever_the_length_of_the_datasource_name() {
    for length in [
        5,
        LOG_ENTRY_DATASOURCE_MAX_CHARS,
        LOG_ENTRY_DATASOURCE_MAX_CHARS + 20,
    ] {
        let name = "D".repeat(length);

        let evicted = scan(&[(&name, CACHED)], &[(&name, CACHED), (&name, GONE)]).await;

        assert_eq!(
            evicted,
            [false, true],
            "a cached and a missing file, datasource name of {length} characters"
        );
    }
}

#[tokio::test]
async fn datasources_that_share_their_first_characters_are_each_looked_up_in_their_own_folder() {
    let first = format!("{}-first", "D".repeat(LOG_ENTRY_DATASOURCE_MAX_CHARS));
    let second = format!("{}-second", "D".repeat(LOG_ENTRY_DATASOURCE_MAX_CHARS));

    for (holds_first, holds_second, expected) in [
        (CACHED, UNRELATED, [false, true]),
        (UNRELATED, CACHED, [true, false]),
    ] {
        let evicted = scan(
            &[(&first, holds_first), (&second, holds_second)],
            &[(&first, CACHED), (&second, CACHED)],
        )
        .await;

        assert_eq!(
            evicted, expected,
            "downloads of the first and the second datasource"
        );
    }
}

/// The history of a datasource that is no longer configured stays as it was, also when a configured one has a name
/// that begins like it, or exactly the name its log rows hold.
#[tokio::test]
async fn the_history_of_a_datasource_no_longer_configured_is_not_judged_by_another_folder() {
    let stored_name = "D".repeat(LOG_ENTRY_DATASOURCE_MAX_CHARS);
    let retired = format!("{stored_name}-retired");
    let configured = format!("{stored_name}-configured");

    for name in [&configured, &stored_name] {
        let evicted = scan(&[(name, UNRELATED)], &[(&retired, CACHED), (name, CACHED)]).await;

        assert_eq!(
            evicted,
            [false, true],
            "a retired and a configured download, configured name of {} characters",
            name.len()
        );
    }
}
