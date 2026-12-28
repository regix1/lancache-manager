// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! The key sweep finds the slices of a big file behind an eviction gap by the key they carry. A game that requested
//! one file at two addresses has it once in the count, and all its slices stay when a later download asks for the
//! file at any address. A saved key index gives the same answer as a new sweep.

mod ingest_run;

use ingest_run::{add_download, Remover, BLIZZARD, DATASOURCE};
use lancache_processor::cache_utils;

#[tokio::test]
async fn the_slices_behind_a_gap_stay_for_a_later_request_at_any_address_of_the_file() {
    const FILE: &str = "/tpr/wow/data/ab/cd/abcd0011";
    let remover = &BLIZZARD;
    let requested = ["?P1=1", "?P1=2"].map(|query| format!("{FILE}{query}"));

    let mut wrong = Vec::new();
    for later in [None, Some("?P1=1"), Some("?P1=2"), Some("?P1=3")] {
        for saved_index in [false, true] {
            let schema = ingest_run::create_schema("sweep_by_key_").await;
            let urls = requested.each_ref().map(String::as_str);
            let key = remover.removed_key;
            let cut = add_download(&schema.pool, remover, key, DATASOURCE, None, &urls).await;
            if let Some(query) = later {
                let url = format!("{FILE}{query}");
                add_download(&schema.pool, remover, key, DATASOURCE, None, &[&url]).await;
            }
            let temp = tempfile::tempdir().unwrap();
            let cache = temp.path().join("cache");
            let base = cache_utils::object_key_base(remover.service, FILE).unwrap();
            let slices = [
                ingest_run::write_slice(&cache, &base, 0),
                ingest_run::write_slice(&cache, &base, 12),
            ];
            let index = temp.path().join("index.txt");
            let cut = format!("--newest-log-entry-id={cut}");
            let index_argument = format!("--key-index={}", index.display());
            let mut arguments = vec![cut.as_str()];
            if saved_index {
                arguments.push(&index_argument);
            }
            let run = |extra: &[&str]| {
                let arguments = [&arguments, extra].concat();
                ingest_run::run_remover(
                    &schema,
                    remover,
                    DATASOURCE,
                    temp.path(),
                    &cache,
                    &arguments,
                )
            };
            let counted = run(&["--count-only"]);
            let index_written = index.exists();
            let removal = run(&[]);
            schema.drop().await;
            let counted = counted.unwrap_or_else(|error| panic!("{error}"));
            let removal = removal.unwrap_or_else(|error| panic!("{error}"));
            assert_eq!(index_written, saved_index, "the count saves the index");

            let left = slices.iter().filter(|slice| slice.exists()).count();
            let expected = if later.is_some() { 2 } else { 0 };
            if left != expected
                || counted["cache_files_found"] != 2
                || removal["cache_files_deleted"] != 2 - expected
            {
                wrong.push(format!(
                    "requested later: {later:?}, saved index: {saved_index}: {left} of 2 slices are left, expected \
                     {expected}; the count said {}, the removal {}",
                    counted["cache_files_found"], removal["cache_files_deleted"]
                ));
            }
        }
    }

    assert!(
        wrong.is_empty(),
        "a removal did not treat the slices of one file alike:\n{}",
        wrong.join("\n")
    );
}

/// A bare-metal cache has no layout for "battlenet", so no address of it has a key. The log lines of an address
/// another game also requested stay all the same.
#[tokio::test]
async fn an_address_without_a_cache_key_keeps_the_log_lines_of_another_game() {
    const OWN: &str = "/tpr/wow/data/own";
    const SHARED: &str = "/tpr/wow/data/shared";
    let remover = Remover {
        service: "battlenet",
        arguments: &["--game-key", "wow_classic", "--service", "battlenet"],
        ..BLIZZARD
    };
    let schema = ingest_run::create_schema("no_layout_").await;
    let mut last_row = 0;
    for (key, urls) in [
        (remover.removed_key, &[OWN, SHARED][..]),
        (remover.other_key, &[SHARED]),
    ] {
        last_row = add_download(&schema.pool, &remover, key, DATASOURCE, None, urls).await;
    }
    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    std::fs::create_dir_all(&cache).unwrap();

    let cut = format!("--newest-log-entry-id={last_row}");
    let removal = ingest_run::run_remover(
        &schema,
        &remover,
        DATASOURCE,
        temp.path(),
        &cache,
        &["--key-scheme", "bare_metal", &cut],
    );
    schema.drop().await;

    let removal = removal.unwrap_or_else(|error| panic!("{error}"));
    assert_eq!(removal["purge_urls"], serde_json::json!([OWN]));
}
