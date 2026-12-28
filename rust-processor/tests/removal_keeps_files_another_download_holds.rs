// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A removal deletes the cache files only the removed downloads hold. A file another download of the same
//! datasource also requested stays, also when the datasource's name is longer than the log rows can store, and
//! also when Steam has given the removed game's depot to another game since.

mod ingest_run;

use std::collections::BTreeSet;

use ingest_run::{add_download, IngestSchema, Remover, EPIC, REMOVERS, STEAM};
use lancache_processor::cache_utils;
use lancache_processor::models::LOG_ENTRY_DATASOURCE_MAX_CHARS;
use serde_json::Value;

/// A name every column holds, one as long as the log rows can store, and one they store cut.
fn datasource_names() -> [String; 3] {
    [
        "alpha".to_string(),
        "D".repeat(LOG_ENTRY_DATASOURCE_MAX_CHARS),
        "D".repeat(LOG_ENTRY_DATASOURCE_MAX_CHARS + 20),
    ]
}

/// Puts a cache file for each of `urls` into a new cache, runs the remover on it for `datasource` with the newest log
/// row the host read before the removal, and returns the URLs whose files are left and the remover's report.
fn remove(
    schema: &IngestSchema,
    remover: &Remover,
    datasource: &str,
    newest_row: i64,
    urls: &[&'static str],
) -> Result<(BTreeSet<&'static str>, Value), String> {
    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    let files: Vec<_> = urls
        .iter()
        .map(|url| {
            let base = cache_utils::object_key_base(remover.service, url).unwrap();
            let file = ingest_run::write_slice_zero(&cache, &base, cache_utils::DEFAULT_SLICE_SIZE);
            (*url, file)
        })
        .collect();
    let report = ingest_run::run_remover(
        schema,
        remover,
        datasource,
        temp.path(),
        &cache,
        &[&format!("--newest-log-entry-id={newest_row}")],
    )?;
    let left = files
        .iter()
        .filter(|(_, file)| file.exists())
        .map(|(url, _)| *url)
        .collect();
    Ok((left, report))
}

/// Every remover keeps the file of a download logged after the removal began, and a Battle.net, Riot or Xbox game's
/// removal also the file another game already held, whatever the length of the datasource's name.
#[tokio::test]
async fn a_removal_keeps_files_other_downloads_hold_whatever_the_length_of_the_datasource_name() {
    const OWN: &str = "/depot/441/chunk/own";
    const SHARED: &str = "/depot/441/chunk/shared";
    const REQUESTED_LATER: &str = "/depot/441/chunk/later";

    ingest_run::assert_every_remover_runs();

    let mut wrong = Vec::new();
    for remover in &REMOVERS {
        for datasource in datasource_names() {
            let schema = ingest_run::create_schema("long_datasource_remove_").await;
            let mut urls = vec![OWN, REQUESTED_LATER];
            let mut expected = BTreeSet::from([REQUESTED_LATER]);
            if remover.named {
                urls.push(SHARED);
                expected.insert(SHARED);
                add_download(
                    &schema.pool,
                    remover,
                    remover.other_key,
                    &datasource,
                    None,
                    &[SHARED],
                )
                .await;
            }
            let newest_row = add_download(
                &schema.pool,
                remover,
                remover.removed_key,
                &datasource,
                None,
                &urls,
            )
            .await;
            add_download(
                &schema.pool,
                remover,
                remover.other_key,
                &datasource,
                None,
                &[REQUESTED_LATER],
            )
            .await;

            let removal = remove(&schema, remover, &datasource, newest_row, &urls);
            schema.drop().await;

            let (left, _) = removal.unwrap_or_else(|error| panic!("{error}"));
            if left != expected {
                wrong.push(format!(
                    "{}, datasource name of {} characters: files left {left:?}, expected {expected:?}",
                    remover.source,
                    datasource.len()
                ));
            }
        }
    }

    assert!(
        wrong.is_empty(),
        "a removal deleted files other downloads hold, or left the removed download's own:\n{}",
        wrong.join("\n")
    );
}

/// Depot 441 was game 440's when it was downloaded and is game 570's now, and both games have downloads of it.
/// Removing game 440 keeps the files and the log lines of what game 570 downloaded, and removes the rest of 440.
#[tokio::test]
async fn removing_a_game_keeps_what_the_new_owner_of_its_depot_downloaded() {
    const SHARED: &str = "/depot/441/chunk/shared";
    const OWN_IN_MOVED_DEPOT: &str = "/depot/441/chunk/own";
    const OWN_IN_KEPT_DEPOT: &str = "/depot/442/chunk/own";
    const OTHER_ONLY: &str = "/depot/441/chunk/other";
    // Game 570 downloaded this one through another datasource, whose cache has a copy of its own.
    const OTHER_ELSEWHERE: &str = "/depot/441/chunk/elsewhere";

    let mut wrong = Vec::new();
    for datasource in datasource_names() {
        let schema = ingest_run::create_schema("moved_depot_remove_").await;
        let pool = &schema.pool;
        sqlx::query(
            r#"INSERT INTO "SteamDepotMappings" ("AppId", "DepotId") VALUES (570, 441), (440, 442)"#,
        )
        .execute(pool)
        .await
        .unwrap();
        for (key, name, depot, urls) in [
            (
                STEAM.removed_key,
                datasource.as_str(),
                441,
                &[SHARED, OWN_IN_MOVED_DEPOT, OTHER_ELSEWHERE][..],
            ),
            (STEAM.removed_key, &datasource, 442, &[OWN_IN_KEPT_DEPOT]),
            (STEAM.other_key, "beta", 441, &[OTHER_ELSEWHERE]),
        ] {
            add_download(pool, &STEAM, key, name, Some(depot), urls).await;
        }
        let newest_row = add_download(
            pool,
            &STEAM,
            STEAM.other_key,
            &datasource,
            Some(441),
            &[SHARED, OTHER_ONLY],
        )
        .await;

        let removal = remove(
            &schema,
            &STEAM,
            &datasource,
            newest_row,
            &[
                SHARED,
                OWN_IN_MOVED_DEPOT,
                OWN_IN_KEPT_DEPOT,
                OTHER_ONLY,
                OTHER_ELSEWHERE,
            ],
        );
        schema.drop().await;

        let (left, report) = removal.unwrap_or_else(|error| panic!("{error}"));
        let expected = BTreeSet::from([SHARED, OTHER_ONLY]);
        let purged = report["purge_urls"].as_array().unwrap();
        let shared_lines_purged = purged.iter().any(|url| url == SHARED);
        if left != expected || shared_lines_purged {
            wrong.push(format!(
                "datasource name of {} characters: files left {left:?}, expected {expected:?}; \
                 log lines of {SHARED} removed: {shared_lines_purged}",
                datasource.len()
            ));
        }
    }

    assert!(
        wrong.is_empty(),
        "removing the depot's first game did not keep exactly what its new owner downloaded:\n{}",
        wrong.join("\n")
    );
}

/// Two Epic games downloaded one file from the same address. Removing one game keeps that file and its log lines for
/// the other, and removes the rest of the first game.
#[tokio::test]
async fn removing_an_epic_game_keeps_the_file_another_epic_game_also_downloaded() {
    const SHARED: &str = "/Builds/Org/shared.chunk";
    const OWN: &str = "/Builds/Org/own.chunk";
    // The other game downloaded this one through another datasource, whose cache has a copy of its own.
    const OTHER_ELSEWHERE: &str = "/Builds/Org/elsewhere.chunk";

    let mut wrong = Vec::new();
    for datasource in datasource_names() {
        let schema = ingest_run::create_schema("shared_epic_remove_").await;
        let mut newest_row = 0;
        for (key, name, urls) in [
            (
                EPIC.removed_key,
                datasource.as_str(),
                &[SHARED, OWN, OTHER_ELSEWHERE][..],
            ),
            (EPIC.other_key, "beta", &[OTHER_ELSEWHERE]),
            (EPIC.other_key, &datasource, &[SHARED]),
        ] {
            newest_row = add_download(&schema.pool, &EPIC, key, name, None, urls).await;
        }

        let removal = remove(
            &schema,
            &EPIC,
            &datasource,
            newest_row,
            &[SHARED, OWN, OTHER_ELSEWHERE],
        );
        schema.drop().await;

        let (left, report) = removal.unwrap_or_else(|error| panic!("{error}"));
        let expected = BTreeSet::from([SHARED]);
        let purged = report["purge_urls"].as_array().unwrap();
        let shared_lines_purged = purged.iter().any(|url| url == SHARED);
        if left != expected || shared_lines_purged {
            wrong.push(format!(
                "datasource name of {} characters: files left {left:?}, expected {expected:?}; \
                 log lines of {SHARED} removed: {shared_lines_purged}",
                datasource.len()
            ));
        }
    }

    assert!(
        wrong.is_empty(),
        "removing an Epic game did not keep exactly what another Epic game downloaded:\n{}",
        wrong.join("\n")
    );
}
