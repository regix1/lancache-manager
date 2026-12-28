// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A download the app has not matched to a game counts as another use of the files it requested. Removing a Steam or
//! Epic game keeps them, except in a Steam depot only that game has, whose downloads are all this game's. The count
//! shown before a removal is the number of files the removal then deletes.

mod ingest_run;

use std::collections::BTreeSet;
use std::path::PathBuf;

use ingest_run::{Remover, DATASOURCE, EPIC, STEAM};
use lancache_processor::cache_utils;

const OWN: &str = "/depot/441/chunk/own";
const SHARED: &str = "/depot/441/chunk/shared";

struct Case {
    name: &'static str,
    remover: Remover,
    /// The games the table maps depot 441 to.
    depot_owners: &'static [i64],
    left: &'static [&'static str],
}

const CASES: [Case; 4] = [
    Case {
        name: "a Steam depot only this game has",
        remover: STEAM,
        depot_owners: &[440],
        left: &[],
    },
    Case {
        name: "a Steam depot of two games",
        remover: STEAM,
        depot_owners: &[440, 570],
        left: &[SHARED],
    },
    Case {
        name: "a Steam depot no game is known for",
        remover: STEAM,
        depot_owners: &[],
        left: &[SHARED],
    },
    Case {
        name: "an Epic game",
        remover: EPIC,
        depot_owners: &[],
        left: &[SHARED],
    },
];

#[tokio::test]
async fn a_removal_keeps_what_a_download_without_a_game_requested_and_its_count_says_so() {
    let mut wrong = Vec::new();
    for case in &CASES {
        let remover = &case.remover;
        let schema = ingest_run::create_schema("remove_without_game_").await;
        for owner in case.depot_owners {
            sqlx::query(
                r#"INSERT INTO "SteamDepotMappings" ("AppId", "DepotId") VALUES ($1, 441)"#,
            )
            .bind(owner)
            .execute(&schema.pool)
            .await
            .unwrap();
        }
        // The download without a game in the other datasource holds a file in that datasource's own cache only.
        for (key, datasource, urls) in [
            (Some(remover.removed_key), DATASOURCE, &[OWN, SHARED][..]),
            (None, DATASOURCE, &[SHARED]),
            (None, "beta", &[OWN]),
        ] {
            let id =
                ingest_run::insert_download(&schema.pool, remover.service, "", datasource).await;
            let game = key.map_or("NULL".to_string(), |key| format!("'{key}'"));
            for url in urls {
                ingest_run::insert_log_entry(&schema.pool, remover.service, url, id, datasource)
                    .await;
            }
            sqlx::raw_sql(&format!(
                r#"UPDATE "Downloads" SET "BattleNetAppId" = NULL, "{}" = {game} WHERE "Id" = {id}"#,
                remover.key_column
            ))
            .execute(&schema.pool)
            .await
            .unwrap();
            if remover.service == "steam" {
                sqlx::raw_sql(&format!(
                    r#"UPDATE "Downloads" SET "DepotId" = 441 WHERE "Id" = {id};
                       UPDATE "LogEntries" SET "DepotId" = 441 WHERE "DownloadId" = {id}"#
                ))
                .execute(&schema.pool)
                .await
                .unwrap();
            }
        }
        let temp = tempfile::tempdir().unwrap();
        let cache = temp.path().join("cache");
        let files: Vec<(&str, PathBuf)> = [OWN, SHARED]
            .into_iter()
            .map(|url| {
                let base = cache_utils::object_key_base(remover.service, url).unwrap();
                let file =
                    ingest_run::write_slice_zero(&cache, &base, cache_utils::DEFAULT_SLICE_SIZE);
                (url, file)
            })
            .collect();

        let run = |extra: &[&str]| {
            ingest_run::run_remover(&schema, remover, DATASOURCE, temp.path(), &cache, extra)
                .unwrap_or_else(|error| panic!("{}: {error}", case.name))
        };
        let counted = run(&["--count-only"]);
        let removed = run(&[]);
        schema.drop().await;

        let left: BTreeSet<&str> = files
            .iter()
            .filter(|(_, file)| file.exists())
            .map(|(url, _)| *url)
            .collect();
        let expected: BTreeSet<&str> = case.left.iter().copied().collect();
        let counted = &counted["cache_files_found"];
        let deleted = &removed["cache_files_deleted"];
        let shared_lines_purged = removed["purge_urls"]
            .as_array()
            .unwrap()
            .iter()
            .any(|url| url == SHARED);
        if left != expected || counted != deleted || shared_lines_purged {
            wrong.push(format!(
                "{}: files left {left:?}, expected {expected:?}; counted {counted}, deleted {deleted}; \
                 log lines of {SHARED} in the report: {shared_lines_purged}",
                case.name
            ));
        }
    }

    assert!(wrong.is_empty(), "{}", wrong.join("\n"));
}
