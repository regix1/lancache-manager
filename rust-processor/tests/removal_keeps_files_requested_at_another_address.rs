// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! Two requests can name one cached file with different addresses: the cache key leaves out what follows the `?` and
//! reads `%7E` as `~`. A removal keeps such a file while another download uses it. On a bare-metal cache the Epic and
//! Riot keys take the address as it was requested, so there each address has a file of its own and only the removed
//! game's goes. The count shown before a removal is the number of files the removal then deletes.

mod ingest_run;

use std::collections::{BTreeMap, BTreeSet};
use std::path::{Path, PathBuf};

use ingest_run::{add_download, IngestSchema, Remover, DATASOURCE, REMOVERS, XBOX};
use lancache_processor::cache_utils;
use lancache_processor::parser::LogParser;

/// The removed game's requests: one file nobody else uses, at two addresses, and three files the other download uses
/// too. It requested `again.chunk` at the other download's address as well as at one of its own.
const REMOVED: [&str; 6] = [
    "/files/own.chunk?P1=1",
    "/files/own.chunk?P1=2",
    "/files/shared.chunk?P1=1",
    "/files/again.chunk?P1=1",
    "/files/again.chunk?P1=2",
    "/files/a%7Eb.chunk",
];
const OTHER: [&str; 3] = [
    "/files/shared.chunk?P1=2",
    "/files/again.chunk?P1=2",
    "/files/a~b.chunk",
];

/// Writes the file nginx keeps for `url` and returns its path. A second address of one file writes it again.
fn write_file(cache: &Path, bare_metal: bool, service: &str, url: &str) -> PathBuf {
    let scheme = if bare_metal {
        cache_utils::CacheKeyScheme::BareMetal
    } else {
        cache_utils::CacheKeyScheme::Monolithic
    };
    let base = cache_utils::object_key_base_for(scheme, service, url).unwrap();
    if !bare_metal || cache_utils::bare_metal_service_slices(service) {
        return ingest_run::write_slice_zero(cache, &base, cache_utils::DEFAULT_SLICE_SIZE);
    }
    ingest_run::write_keyed_file(cache, &base)
}

/// Takes the download away from the log rows after `cut`. The import stores a request it has not grouped yet like
/// that, so only the remover's look at the rows that arrive while it runs finds them.
async fn requested_during_the_removal(schema: &IngestSchema, cut: i64) {
    sqlx::raw_sql(&format!(
        r#"ALTER TABLE "LogEntries" ALTER COLUMN "DownloadId" DROP NOT NULL;
           UPDATE "LogEntries" SET "DownloadId" = NULL WHERE "Id" > {cut}"#
    ))
    .execute(&schema.pool)
    .await
    .unwrap();
}

/// Removes the game while another download uses some of its files at other addresses, and returns what went wrong.
/// The other download's requests are stored before the removal, or `during` it.
async fn remove_beside_another_download(
    remover: &Remover,
    bare_metal: bool,
    during: bool,
) -> Vec<String> {
    // A whole service's removal takes every file requested before it, so only later requests keep one.
    let other: &[&str] = if remover.source == "cache_service_remove.rs" && !during {
        &[]
    } else {
        &OTHER
    };
    let [removed, other] = [&REMOVED[..], other].map(|urls| {
        urls.iter()
            .map(|url| LogParser::normalize_url(remover.service, url))
            .collect::<Vec<String>>()
    });
    let schema = ingest_run::create_schema("other_address_remove_").await;
    let mut rows = Vec::new();
    for (key, urls) in [(remover.removed_key, &removed), (remover.other_key, &other)] {
        let urls: Vec<&str> = urls.iter().map(String::as_str).collect();
        rows.push(add_download(&schema.pool, remover, key, DATASOURCE, None, &urls).await);
    }
    let cut = if during {
        requested_during_the_removal(&schema, rows[0]).await;
        rows[0]
    } else {
        rows[0].max(rows[1])
    };

    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    let mut files: BTreeMap<PathBuf, BTreeSet<&str>> = BTreeMap::new();
    let mut used = BTreeSet::new();
    for url in &removed {
        let file = write_file(&cache, bare_metal, remover.service, url);
        files.entry(file).or_default().insert(url);
    }
    for url in &other {
        let file = write_file(&cache, bare_metal, remover.service, url);
        files.entry(file.clone()).or_default().insert(url);
        used.insert(file);
    }
    let scheme = if bare_metal {
        "bare_metal"
    } else {
        "monolithic"
    };
    let cut = format!("--newest-log-entry-id={cut}");
    let run = |extra: &[&str]| {
        let arguments = [&["--key-scheme", scheme, &cut], extra].concat();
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
    let removal = run(&[]);
    schema.drop().await;
    let counted = counted.unwrap_or_else(|error| panic!("{error}"));
    let removal = removal.unwrap_or_else(|error| panic!("{error}"));

    // Whether two addresses are one file is a fact of the key, so it is checked apart from the removal.
    let own_file_each = bare_metal && ["epicgames", "riot"].contains(&remover.service);
    assert_eq!(
        files.values().all(|addresses| addresses.len() == 1),
        own_file_each,
        "{}, {scheme}: the test's files do not match the cache key: {files:?}",
        remover.source
    );

    let mut wrong = Vec::new();
    let mut deleted = 0;
    for (file, addresses) in &files {
        let exists = file.exists();
        deleted += usize::from(!exists);
        if used.contains(file) && !exists {
            wrong.push(format!(
                "deleted the file of {addresses:?}, which another download uses"
            ));
        } else if !used.contains(file) && exists {
            wrong.push(format!("left the file of {addresses:?}"));
        }
    }
    if removal["cache_files_deleted"] != deleted {
        wrong.push(format!(
            "{deleted} files are gone and the report says {}",
            removal["cache_files_deleted"]
        ));
    }
    let purged: BTreeSet<&str> = removal["purge_urls"]
        .as_array()
        .unwrap()
        .iter()
        .map(|url| url.as_str().unwrap())
        .collect();
    let others: BTreeSet<&str> = other.iter().map(String::as_str).collect();
    if during {
        // Log lines are matched by their whole address, so the game's own addresses go, also those of a kept file.
        let own: BTreeSet<&str> = removed
            .iter()
            .map(String::as_str)
            .filter(|url| !others.contains(url))
            .collect();
        if purged != own {
            wrong.push(format!(
                "removes the log lines of {purged:?}, expected {own:?}"
            ));
        }
    } else {
        if counted["cache_files_found"] != deleted
            || counted["bytes_found"] != removal["total_bytes_freed"]
        {
            wrong.push(format!(
                "the count said {} files and {} bytes, and {deleted} files and {} bytes were deleted",
                counted["cache_files_found"], counted["bytes_found"], removal["total_bytes_freed"]
            ));
        }
        if !purged.is_disjoint(&others) {
            wrong.push(format!(
                "removes the log lines of {purged:?}, and the other download requested {others:?}"
            ));
        }
    }
    let moment = if during { "during" } else { "before" };
    wrong
        .into_iter()
        .map(|what| {
            format!(
                "{}, {scheme} cache, requested {moment} the removal: {what}",
                remover.source
            )
        })
        .collect()
}

#[tokio::test]
async fn a_removal_keeps_a_file_another_download_requested_at_another_address() {
    ingest_run::assert_every_remover_runs();

    let mut wrong = Vec::new();
    for remover in &REMOVERS {
        for bare_metal in [false, true] {
            for during in [false, true] {
                wrong.extend(remove_beside_another_download(remover, bare_metal, during).await);
            }
        }
    }

    assert!(
        wrong.is_empty(),
        "a removal did not delete exactly the files no other download uses:\n{}",
        wrong.join("\n")
    );
}

/// An Xbox game's files come to the cache as "wsus" from a Windows client and as "xboxlive" from the prefill
/// container. One address under both names is two files, and each stays only while another download uses that one.
#[tokio::test]
async fn removing_an_xbox_game_removes_an_address_under_each_of_its_service_names() {
    const URL: &str = "/filestreamingservice/files/one";
    let xbox = &XBOX;
    let mut wrong = Vec::new();
    for (other_requests, during) in [(false, false), (true, false), (true, true)] {
        let schema = ingest_run::create_schema("xbox_two_services_").await;
        let pool = &schema.pool;
        let last_row =
            add_download(pool, xbox, xbox.removed_key, DATASOURCE, None, &[URL, URL]).await;
        let mut cut = last_row;
        if other_requests {
            cut = add_download(pool, xbox, xbox.other_key, DATASOURCE, None, &[URL]).await;
        }
        sqlx::raw_sql(&format!(
            r#"UPDATE "LogEntries" SET "Service" = CASE WHEN "Id" = {last_row} THEN 'xboxlive' ELSE 'wsus' END"#
        ))
        .execute(pool)
        .await
        .unwrap();
        if during {
            cut = last_row;
            requested_during_the_removal(&schema, cut).await;
        }
        let temp = tempfile::tempdir().unwrap();
        let cache = temp.path().join("cache");
        let [wsus, xboxlive] =
            ["wsus", "xboxlive"].map(|service| write_file(&cache, false, service, URL));

        let cut = format!("--newest-log-entry-id={cut}");
        let run = |extra: &[&str]| {
            ingest_run::run_remover(&schema, xbox, DATASOURCE, temp.path(), &cache, extra)
        };
        let counted = run(&["--count-only", &cut]);
        let removal = run(&[&cut]);
        schema.drop().await;
        let counted = counted.unwrap_or_else(|error| panic!("{error}"));
        let removal = removal.unwrap_or_else(|error| panic!("{error}"));

        // Log lines are matched by their address alone, so naming it would take the other download's lines too.
        let purged = removal["purge_urls"].as_array().unwrap();
        if other_requests && purged.iter().any(|url| url == URL) {
            wrong.push(format!(
                "requested during the removal: {during}: removes the log lines of {URL}, which another download requested"
            ));
        }
        let left = (wsus.exists(), xboxlive.exists());
        let count_right = during || counted["cache_files_found"] == 2 - usize::from(other_requests);
        if left != (other_requests, false) || !count_right {
            wrong.push(format!(
                "another download uses the \"wsus\" file: {other_requests}, requested during the removal: {during}: \
                 \"wsus\" file left: {}, \"xboxlive\" file left: {}, the count said {}",
                left.0, left.1, counted["cache_files_found"]
            ));
        }
    }

    assert!(
        wrong.is_empty(),
        "removing an Xbox game did not remove exactly its own files:\n{}",
        wrong.join("\n")
    );
}
