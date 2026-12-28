// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A cache repair scan reads the repair document the server writes for a canceled, failed or
//! restarted removal, and rechecks only the removed game's downloads, chosen by the same key the
//! server's half of the repair uses.

use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::str::FromStr;

use lancache_processor::cache_repair;
use serde_json::{json, Value};
use sqlx::postgres::{PgConnectOptions, PgPoolOptions};
use sqlx::PgPool;

fn test_database_url() -> String {
    std::env::var("LANCACHE_TEST_DATABASE_URL")
        .or_else(|_| std::env::var("DATABASE_URL"))
        .expect("set LANCACHE_TEST_DATABASE_URL or DATABASE_URL to a PostgreSQL this test may create a schema in")
}

/// One download row: id, service, title, Epic app id, Xbox product id.
type Download<'a> = (i64, &'a str, &'a str, Option<&'a str>, Option<&'a str>);

/// The outcome of one repair scan: whether it succeeded, its stderr, and each download's
/// `IsEvicted` flag afterwards, ordered by id.
struct RepairScan {
    success: bool,
    stderr: String,
    evicted: Vec<(i64, bool)>,
}

async fn create_schema(admin: &PgPool, options: &PgConnectOptions, schema: &str) -> PgPool {
    sqlx::query(&format!(r#"CREATE SCHEMA "{schema}""#))
        .execute(admin)
        .await
        .expect("create test schema");
    let pool = PgPoolOptions::new()
        .max_connections(1)
        .connect_with(options.clone().options([("search_path", schema)]))
        .await
        .expect("connect to test schema");
    for statement in [
        r#"CREATE TABLE "Downloads" ("Id" BIGINT PRIMARY KEY, "IsEvicted" BOOLEAN NOT NULL, "CacheHitBytes" BIGINT NOT NULL, "CacheMissBytes" BIGINT NOT NULL, "Datasource" TEXT, "Service" TEXT, "GameName" TEXT, "SteamAppId" BIGINT, "DepotId" BIGINT, "EpicAppId" TEXT, "BattleNetAppId" TEXT, "RiotAppId" TEXT, "XboxAppId" TEXT, "IsActive" BOOLEAN NOT NULL, "EvictedAtUtc" TIMESTAMPTZ NULL)"#,
        r#"CREATE TABLE "LogEntries" ("DownloadId" BIGINT NOT NULL, "Service" TEXT, "Url" TEXT, "Datasource" TEXT, "BytesServed" BIGINT, "HttpRange" TEXT)"#,
        r#"CREATE TABLE "EvictionScanCheckpoints" ("OperationId" UUID PRIMARY KEY, "Processed" INTEGER NOT NULL, "Evicted" INTEGER NOT NULL, "UnEvicted" INTEGER NOT NULL, "StartedAtUtc" TIMESTAMPTZ NOT NULL, "FinalizedAtUtc" TIMESTAMPTZ NULL)"#,
    ] {
        sqlx::query(statement).execute(&pool).await.unwrap();
    }
    pool
}

/// Writes the repair document the way the server's `CacheRepairDocument` serializer does: camel
/// case names, every `CacheRepairTarget` property written, nulls included.
fn write_repair(
    directory: &Path,
    original_id: uuid::Uuid,
    cache: &Path,
    target: &Value,
) -> PathBuf {
    let path = directory.join("repair.json");
    fs::write(
        &path,
        serde_json::to_vec(&json!({
            "version": 1,
            "operationId": original_id.to_string(),
            "sources": [{ "name": "default", "cachePath": cache, "keyScheme": "monolithic" }],
            "target": target
        }))
        .unwrap(),
    )
    .unwrap();
    path
}

/// Runs one repair scan over an emptied cache (the removal deleted every file) with `target` as
/// the repair's selection, and reads every download's eviction flag afterwards.
async fn run_repair_scan(target: &Value, downloads: &[Download<'_>]) -> RepairScan {
    let database_url = test_database_url();
    let options = PgConnectOptions::from_str(&database_url).expect("parse test database URL");
    let admin = PgPoolOptions::new()
        .max_connections(1)
        .connect_with(options.clone())
        .await
        .expect("connect to test database");
    let schema = format!("eviction_repair_target_{}", uuid::Uuid::new_v4().simple());
    let pool = create_schema(&admin, &options, &schema).await;
    for (id, service, title, epic_app_id, xbox_app_id) in downloads {
        sqlx::query(
            r#"INSERT INTO "Downloads" ("Id", "IsEvicted", "CacheHitBytes", "CacheMissBytes", "Datasource", "Service", "GameName", "EpicAppId", "XboxAppId", "IsActive") VALUES ($1, false, 0, 500, 'default', $2, $3, $4, $5, false)"#,
        )
        .bind(id)
        .bind(service)
        .bind(title)
        .bind(epic_app_id)
        .bind(xbox_app_id)
        .execute(&pool)
        .await
        .unwrap();
    }

    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    let cache_file = cache
        .join("ef")
        .join("cd")
        .join("0123456789abcdef0123456789abcdef");
    fs::create_dir_all(cache_file.parent().unwrap()).unwrap();
    fs::write(&cache_file, b"cache").unwrap();
    let original_id = uuid::Uuid::new_v4();
    cache_repair::prepare_receipt(&cache, Some(&original_id.to_string()))
        .expect("prepare the removal's receipt")
        .expect("a receipt for a cache that held files");
    fs::remove_file(&cache_file).unwrap();
    let repair = write_repair(temp.path(), original_id, &cache, target);
    let datasources = temp.path().join("datasources.json");
    fs::write(
        &datasources,
        serde_json::to_vec(&json!([{
            "name": "default",
            "cachePath": cache,
            "isDefault": true,
            "keyScheme": "monolithic"
        }]))
        .unwrap(),
    )
    .unwrap();
    let attempt_id = uuid::Uuid::new_v4();
    sqlx::query(
        r#"INSERT INTO "EvictionScanCheckpoints" ("OperationId", "Processed", "Evicted", "UnEvicted", "StartedAtUtc") VALUES ($1::uuid, 0, 0, 0, NOW())"#,
    )
    .bind(attempt_id.hyphenated().to_string())
    .execute(&pool)
    .await
    .unwrap();

    let separator = if database_url.contains('?') { '&' } else { '?' };
    let output = Command::new(env!("CARGO_BIN_EXE_cache_eviction_scan"))
        .arg(&datasources)
        .arg("none")
        .arg("--operation-id")
        .arg(attempt_id.to_string())
        .arg("--repair")
        .arg(&repair)
        .env(
            "DATABASE_URL",
            format!("{database_url}{separator}options=-csearch_path%3D{schema}"),
        )
        .output()
        .unwrap();
    let evicted: Vec<(i64, bool)> =
        sqlx::query_as(r#"SELECT "Id", "IsEvicted" FROM "Downloads" ORDER BY "Id""#)
            .fetch_all(&pool)
            .await
            .unwrap();
    pool.close().await;
    sqlx::query(&format!(r#"DROP SCHEMA "{schema}" CASCADE"#))
        .execute(&admin)
        .await
        .unwrap();
    admin.close().await;

    RepairScan {
        success: output.status.success(),
        stderr: String::from_utf8_lossy(&output.stderr).into_owned(),
        evicted,
    }
}

#[tokio::test]
async fn a_repair_scan_reads_the_document_the_server_writes_for_every_target_kind() {
    let kinds = [
        (
            "steam",
            json!({ "steamAppId": 440, "steamDepotIds": [], "epicGame": null, "gameName": null, "service": null, "gameKey": null }),
        ),
        (
            "epic",
            json!({ "steamAppId": null, "steamDepotIds": [], "epicGame": "Fortnite", "gameName": null, "service": null, "gameKey": "fn-app" }),
        ),
        (
            "named",
            json!({ "steamAppId": null, "steamDepotIds": [], "epicGame": null, "gameName": "Halo", "service": "xboxlive", "gameKey": "9N1" }),
        ),
        (
            "service",
            json!({ "steamAppId": null, "steamDepotIds": [], "epicGame": null, "gameName": null, "service": "wsus", "gameKey": null }),
        ),
    ];
    let mut refused = Vec::new();
    for (kind, target) in &kinds {
        let scan = run_repair_scan(target, &[(1, "wsus", "Update", None, None)]).await;
        if !scan.success {
            refused.push(format!("{kind}: {}", scan.stderr.trim()));
        }
    }

    assert!(
        refused.is_empty(),
        "the repair scan refused the document the server wrote, so the removal's repair fails on every attempt:\n{}",
        refused.join("\n")
    );
}

#[tokio::test]
async fn a_repair_scan_rechecks_only_the_removed_game_and_not_another_game_with_its_title() {
    let cases = [
        (
            "epic",
            json!({ "steamAppId": null, "steamDepotIds": [], "epicGame": "Fortnite", "gameName": null, "service": null, "gameKey": "fn-app" }),
            [
                (1, "epicgames", "Fortnite", Some("fn-app"), None),
                (2, "epicgames", "Fortnite", Some("other-app"), None),
            ],
        ),
        (
            "named",
            json!({ "steamAppId": null, "steamDepotIds": [], "epicGame": null, "gameName": "Halo", "service": "xboxlive", "gameKey": "9N1" }),
            [
                (1, "xboxlive", "Halo", None, Some("9N1")),
                (2, "xboxlive", "Halo", None, Some("9N2")),
            ],
        ),
    ];
    let mut wrong = Vec::new();
    for (kind, target, downloads) in &cases {
        let scan = run_repair_scan(target, downloads).await;
        let expected = vec![(1, true), (2, false)];
        if !scan.success || scan.evicted != expected {
            wrong.push(format!(
                "{kind}: the scan {} and left the flags {:?}, expected {:?} (only the removed key's download rechecked)\n{}",
                if scan.success { "succeeded" } else { "failed" },
                scan.evicted,
                expected,
                scan.stderr.trim()
            ));
        }
    }

    assert!(
        wrong.is_empty(),
        "the repair scan did not pick the removed game by its key:\n{}",
        wrong.join("\n")
    );
}
