// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! World of Warcraft products share one CDN path, and the product User-Agent the prefill daemon
//! sends names each one: one client prefilling two gets one row per product, and a client
//! without that User-Agent stays under `wow`.

mod ingest_run;

use ingest_run::IngestSchema;

type Row = (String, Option<String>, Option<String>, i64);

/// (client, time of day, url, user agent) of every request, the same in every log format.
fn requests() -> Vec<(&'static str, String, String, &'static str)> {
    [
        ("10.0.2.9", 0, "lancache-prefill-battlenet/wow"),
        ("10.0.2.9", 4, "lancache-prefill-battlenet/wow_classic"),
        ("10.0.2.10", 0, "Battle.net/1.0"),
    ]
    .into_iter()
    .flat_map(
        |(client, first_minute, user_agent): (&'static str, u32, &'static str)| {
            (first_minute..first_minute + 4).map(move |minute| (client, minute, user_agent))
        },
    )
    .enumerate()
    .map(|(index, (client, minute, user_agent))| {
        (
            client,
            format!("10:{minute:02}:00"),
            format!("/tpr/wow/data/{index:02}/aa/{index:02}aa1122334455"),
            user_agent,
        )
    })
    .collect()
}

/// Runs the log processor over one log file and checks the stored Downloads rows.
async fn assert_one_row_per_product(file_name: &str, lines: String) {
    let schema = IngestSchema::create("battlenet_product_ingest_").await;
    // Auto-map on: the processor names Blizzard rows from the catalog as it ingests.
    let output = schema.run_log_processor(file_name, lines, true);
    let rows: Vec<Row> = sqlx::query_as(
        r#"SELECT "ClientIp", "BattleNetAppId", "GameName", "CacheHitBytes" FROM "Downloads" ORDER BY "ClientIp", "BattleNetAppId""#,
    )
    .fetch_all(&schema.pool)
    .await
    .unwrap();
    schema.drop().await;

    let stderr = String::from_utf8_lossy(&output.stderr);
    assert!(output.status.success(), "{stderr}");
    let row = |client: &str, code: &str, name: &str| -> Row {
        (
            client.to_string(),
            Some(code.to_string()),
            Some(name.to_string()),
            4000,
        )
    };
    assert_eq!(
        rows,
        vec![
            row("10.0.2.10", "wow", "World of Warcraft"),
            row("10.0.2.9", "wow", "World of Warcraft"),
            row("10.0.2.9", "wow_classic", "WoW Mists of Pandaria Classic"),
        ],
        "the two World of Warcraft products one client prefilled were not stored as one row each, or the client with no product User-Agent did not stay under wow"
    );
}

#[tokio::test]
async fn json_cache_log_lines_key_each_product_by_its_user_agent() {
    let lines: String = requests()
        .into_iter()
        .map(|(client, time, url, user_agent)| {
            let line = serde_json::json!({
                "cache_identifier": "blizzard",
                "remote_addr": client,
                "time_local": format!("03/Jan/2026:{time} +0000"),
                "method": "GET",
                "path": url,
                "status": "200",
                "bytes_sent": 1000,
                "user_agent": user_agent,
                "upstream_cache_status": "HIT",
                "host": "level3.blizzard.com",
                "http_range": "-"
            });
            format!("{line}\n")
        })
        .collect();
    assert_one_row_per_product("access.log", lines).await;
}

#[tokio::test]
async fn bracket_cache_log_lines_key_each_product_by_its_user_agent() {
    let lines: String = requests()
        .into_iter()
        .map(|(client, time, url, user_agent)| {
            format!(
                "[blizzard] {client} / - - - [03/Jan/2026:{time} +0000] \"GET {url} HTTP/1.1\" 200 1000 \"-\" \"{user_agent}\" \"HIT\" \"level3.blizzard.com\" \"-\"\n"
            )
        })
        .collect();
    assert_one_row_per_product("access.log", lines).await;
}

#[tokio::test]
async fn detailed_log_lines_key_each_product_by_its_user_agent() {
    // The per-service bare-metal file name names the service; the last quoted field is the
    // User-Agent.
    let lines: String = requests()
        .into_iter()
        .map(|(client, time, url, user_agent)| {
            format!(
                "[03/Jan/2026:{time} +0000] {client} GET \"{url}\" - HTTP/1.1 200 \"-\" 128 1000 1000 0.000 - HIT level3.blizzard.com - - \"{user_agent}\"\n"
            )
        })
        .collect();
    assert_one_row_per_product("blizzard-access.log", lines).await;
}
