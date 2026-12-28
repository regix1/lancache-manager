// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A datasource whose cache-domains service is named `blizzard-eu` is still Blizzard: the live
//! speed card shows one row per World of Warcraft product a client downloads, as it does for a
//! service named exactly `blizzard`.

mod ingest_run;

use std::collections::BTreeSet;
use std::fs::{self, OpenOptions};
use std::io::{BufRead, BufReader, Write};
use std::process::{Command, Stdio};

use ingest_run::IngestSchema;

const CLIENT: &str = "10.0.4.9";
const SERVICE: &str = "blizzard-eu";
const PRODUCTS: [&str; 2] = ["wow", "wow_classic"];

#[tokio::test]
async fn a_blizzard_service_with_a_region_suffix_shows_one_speed_row_per_product() {
    let schema = IngestSchema::create("speed_blizzard_named_").await;
    for statement in [
        r#"CREATE TABLE "EpicCdnPatterns" ("ChunkBaseUrl" TEXT, "AppId" TEXT, "Name" TEXT)"#,
        r#"CREATE TABLE "EpicGameMappings" ("AppId" TEXT, "Name" TEXT)"#,
    ] {
        sqlx::query(statement).execute(&schema.pool).await.unwrap();
    }

    let temp = tempfile::tempdir().unwrap();
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let access_log = logs.join("access.log");
    fs::write(&access_log, "").unwrap();
    let mut child = Command::new(env!("CARGO_BIN_EXE_speed_tracker"))
        .arg(&logs)
        .env("DATABASE_URL", schema.scoped_database_url())
        .env("TZ", "UTC")
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .spawn()
        .unwrap();
    let mut snapshots = BufReader::new(child.stdout.take().unwrap()).lines();
    // The first snapshot comes after the first poll, which anchors the tail at the end of the log.
    snapshots.next().expect("a first snapshot").unwrap();

    // Every product row any snapshot shows for the client; a snapshot can land between two lines.
    let mut shown: BTreeSet<Option<String>> = BTreeSet::new();
    for round in 0..4 {
        let stamp = chrono::Utc::now().format("%d/%b/%Y:%H:%M:%S +0000");
        let mut log = OpenOptions::new().append(true).open(&access_log).unwrap();
        for (index, product) in PRODUCTS.into_iter().enumerate() {
            writeln!(
                log,
                "[{SERVICE}] {CLIENT} / - - - [{stamp}] \"GET /tpr/wow/data/{round:02}/{index:02}/{round:02}{index:02}aa1122334455 HTTP/1.1\" 200 1048576 \"-\" \"lancache-prefill-battlenet/{product}\" \"HIT\" \"level3.blizzard.com\" \"-\""
            )
            .unwrap();
        }
        drop(log);
        let line = snapshots.next().expect("another snapshot").unwrap();
        let snapshot: serde_json::Value = serde_json::from_str(&line).unwrap();
        shown.extend(
            snapshot["gameSpeeds"]
                .as_array()
                .unwrap()
                .iter()
                .filter(|row| row["clientIp"] == CLIENT && row["service"] == SERVICE)
                .map(|row| row["battleNetAppId"].as_str().map(str::to_string)),
        );
    }
    child.kill().unwrap();
    child.wait().unwrap();
    schema.drop().await;

    assert!(
        !shown.is_empty(),
        "the speed card never showed the client's Blizzard downloads"
    );
    assert_eq!(
        shown,
        PRODUCTS
            .iter()
            .map(|product| Some(product.to_string()))
            .collect::<BTreeSet<_>>(),
        "the {SERVICE} downloads of two World of Warcraft products from one client were not shown as one row each"
    );
}
