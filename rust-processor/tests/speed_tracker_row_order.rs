// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! Live download rows that tie on service, title and client keep one order from snapshot to
//! snapshot, so the dashboard rows do not jump while one client downloads several games that
//! share a title.

use std::fs::{self, OpenOptions};
use std::io::{BufRead, BufReader, Write};
use std::process::{Command, Stdio};
use std::str::FromStr;

use sqlx::postgres::{PgConnectOptions, PgPoolOptions};

const CLIENT: &str = "10.0.0.11";
const TITLE: &str = "Fortnite";
const APPS: [&str; 5] = ["app-1", "app-2", "app-3", "app-4", "app-5"];
const SNAPSHOTS: usize = 6;

fn test_database_url() -> String {
    std::env::var("LANCACHE_TEST_DATABASE_URL")
        .or_else(|_| std::env::var("DATABASE_URL"))
        .expect("set LANCACHE_TEST_DATABASE_URL or DATABASE_URL to a PostgreSQL this test may create a schema in")
}

#[tokio::test]
async fn rows_that_share_service_title_and_client_keep_one_order_between_snapshots() {
    let database_url = test_database_url();
    let schema = format!("speed_row_order_{}", uuid::Uuid::new_v4().simple());
    let options = PgConnectOptions::from_str(&database_url).expect("parse test database URL");
    let admin = PgPoolOptions::new()
        .max_connections(1)
        .connect_with(options.clone())
        .await
        .expect("connect to test database");
    sqlx::query(&format!(r#"CREATE SCHEMA "{schema}""#))
        .execute(&admin)
        .await
        .expect("create test schema");
    let pool = PgPoolOptions::new()
        .max_connections(1)
        .connect_with(options.options([("search_path", schema.as_str())]))
        .await
        .expect("connect to test schema");
    for statement in [
        r#"CREATE TABLE "EpicCdnPatterns" ("ChunkBaseUrl" TEXT, "AppId" TEXT, "Name" TEXT)"#,
        r#"CREATE TABLE "EpicGameMappings" ("AppId" TEXT, "Name" TEXT)"#,
    ] {
        sqlx::query(statement).execute(&pool).await.unwrap();
    }
    for app in APPS {
        sqlx::query(r#"INSERT INTO "EpicCdnPatterns" VALUES ($1, $2, $3)"#)
            .bind(format!("/Builds/Org/{app}"))
            .bind(app)
            .bind(TITLE)
            .execute(&pool)
            .await
            .unwrap();
    }
    pool.close().await;

    let temp = tempfile::tempdir().unwrap();
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let access_log = logs.join("access.log");
    fs::write(&access_log, "").unwrap();
    let separator = if database_url.contains('?') { '&' } else { '?' };
    let mut child = Command::new(env!("CARGO_BIN_EXE_speed_tracker"))
        .arg(&logs)
        .env(
            "DATABASE_URL",
            format!("{database_url}{separator}options=-csearch_path%3D{schema}"),
        )
        .env("TZ", "UTC")
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .spawn()
        .unwrap();
    let mut snapshots = BufReader::new(child.stdout.take().unwrap()).lines();
    // The first snapshot comes after the first poll, which anchors the tail at the end of the log.
    snapshots.next().expect("a first snapshot").unwrap();

    let mut orders: Vec<Vec<String>> = Vec::new();
    for _ in 0..40 {
        if orders.len() == SNAPSHOTS {
            break;
        }
        let stamp = chrono::Utc::now().format("%d/%b/%Y:%H:%M:%S +0000");
        let mut log = OpenOptions::new().append(true).open(&access_log).unwrap();
        for app in APPS {
            writeln!(
                log,
                "[epicgames] {CLIENT} / - - - [{stamp}] \"GET /Builds/Org/{app}/CloudDir/ChunksV4/00/a.chunk HTTP/1.1\" 200 1048576 \"-\" \"EpicGamesLauncher\" \"HIT\" \"epicgames-download1.akamaized.net\" \"-\""
            )
            .unwrap();
        }
        drop(log);
        let line = snapshots.next().expect("another snapshot").unwrap();
        let snapshot: serde_json::Value = serde_json::from_str(&line).unwrap();
        let order: Vec<String> = snapshot["gameSpeeds"]
            .as_array()
            .unwrap()
            .iter()
            .filter(|row| row["gameName"] == TITLE)
            .map(|row| row["key"].as_str().unwrap().to_string())
            .collect();
        if order.len() == APPS.len() {
            orders.push(order);
        }
    }
    child.kill().unwrap();
    child.wait().unwrap();
    sqlx::query(&format!(r#"DROP SCHEMA "{schema}" CASCADE"#))
        .execute(&admin)
        .await
        .unwrap();
    admin.close().await;

    assert_eq!(
        orders.len(),
        SNAPSHOTS,
        "the tracker never showed all five {TITLE} rows in {SNAPSHOTS} snapshots: {orders:?}"
    );
    assert!(
        orders.windows(2).all(|pair| pair[0] == pair[1]),
        "the {TITLE} rows of one client swapped places between snapshots, so the dashboard rows jump:\n{}",
        orders
            .iter()
            .map(|order| order.join(", "))
            .collect::<Vec<_>>()
            .join("\n")
    );
}
