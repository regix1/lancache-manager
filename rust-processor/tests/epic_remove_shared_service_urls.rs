// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! An Epic game removal matches purged log lines by URL alone. When the game requested a URL under
//! both `epic` and `epicgames` and another download requested that URL under `epicgames`, the URL
//! must stay out of `purge_urls`.

mod ingest_run;

use ingest_run::{insert_log_entry, write_slice_zero, EPIC};
use lancache_processor::cache_utils;

#[tokio::test]
async fn epic_removal_leaves_a_url_shared_under_another_service_name_out_of_purge_urls() {
    const SHARED: &str = "/Builds/Org/shared.chunk";
    const OWN: &str = "/Builds/Org/own.chunk";

    let schema = ingest_run::create_schema("epic_shared_service_").await;
    let pool = &schema.pool;
    let own_download = sqlx::query_scalar::<_, i64>(
        r#"INSERT INTO "Downloads" ("Service", "ClientIp", "StartTimeUtc", "EndTimeUtc", "CacheHitBytes",
               "CacheMissBytes", "IsActive", "Datasource", "EpicAppId")
           VALUES ('epicgames', '10.0.0.5', now(), now(), 100, 0, false, 'alpha', 'Fortnite') RETURNING "Id""#,
    )
    .fetch_one(pool)
    .await
    .expect("insert epic game Fortnite download");
    let other_download = sqlx::query_scalar::<_, i64>(
        r#"INSERT INTO "Downloads" ("Service", "ClientIp", "StartTimeUtc", "EndTimeUtc", "CacheHitBytes",
               "CacheMissBytes", "IsActive", "Datasource", "EpicAppId")
           VALUES ('epicgames', '10.0.0.6', now(), now(), 100, 0, false, 'alpha', 'A2') RETURNING "Id""#,
    )
    .fetch_one(pool)
    .await
    .expect("insert epic game A2 download");

    insert_log_entry(pool, "epic", SHARED, own_download, "alpha").await;
    insert_log_entry(pool, "epicgames", SHARED, own_download, "alpha").await;
    insert_log_entry(pool, "epicgames", OWN, own_download, "alpha").await;
    let newest_row = insert_log_entry(pool, "epicgames", SHARED, other_download, "alpha").await;

    let temp = tempfile::tempdir().expect("create fixture directory");
    let cache = temp.path().join("cache");
    for (service, url) in [("epic", SHARED), ("epicgames", SHARED), ("epicgames", OWN)] {
        let base = cache_utils::object_key_base(service, url).expect("build cache key base");
        write_slice_zero(&cache, &base, cache_utils::DEFAULT_SLICE_SIZE);
    }

    let report = ingest_run::run_remover(
        &schema,
        &EPIC,
        "alpha",
        temp.path(),
        &cache,
        &[&format!("--newest-log-entry-id={newest_row}")],
    );
    schema.drop().await;

    let report = report.expect("run cache_epic_remove");
    let purged: Vec<&str> = report["purge_urls"]
        .as_array()
        .expect("read purge_urls")
        .iter()
        .map(|value| value.as_str().expect("purge url string"))
        .collect();
    assert!(
        !purged.contains(&SHARED),
        "shared URL {SHARED} appeared in purge_urls: {purged:?}"
    );
    assert!(
        purged.contains(&OWN),
        "own URL {OWN} was missing from purge_urls: {purged:?}"
    );
}
