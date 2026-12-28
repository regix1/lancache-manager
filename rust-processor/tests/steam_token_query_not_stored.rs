// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A Steam chunk request that carries a CDN auth token in its query string must not leave the token
//! in the stored download: `LastUrl` is sent to every session that lists downloads.

mod ingest_run;

use ingest_run::IngestSchema;

const URL: &str = "/depot/1/chunk/ab?token=SECRET";

/// Runs the log processor over one log file and returns every stored `LastUrl`.
async fn stored_last_urls(file_name: &str, line: String) -> Vec<Option<String>> {
    let schema = IngestSchema::create("steam_token_query_").await;
    let output = schema.run_log_processor(file_name, line, false);
    let rows: Vec<(Option<String>,)> = sqlx::query_as(r#"SELECT "LastUrl" FROM "Downloads""#)
        .fetch_all(&schema.pool)
        .await
        .unwrap();
    schema.drop().await;

    let stderr = String::from_utf8_lossy(&output.stderr);
    assert!(output.status.success(), "{stderr}");
    rows.into_iter().map(|(url,)| url).collect()
}

#[tokio::test]
async fn a_steam_auth_token_never_reaches_the_stored_last_url_in_any_log_format() {
    let formats = [
        (
            "bracket cache log",
            "access.log",
            format!(
                "[steam] 10.0.3.9 / - - - [03/Jan/2026:10:00:00 +0000] \"GET {URL} HTTP/1.1\" 200 1000 \"-\" \"Valve/Steam HTTP Client 1.0\" \"MISS\" \"cache1-fra1.steamcontent.com\" \"-\"\n"
            ),
        ),
        (
            "JSON cache log",
            "access.log",
            format!(
                "{}\n",
                serde_json::json!({
                    "cache_identifier": "steam",
                    "remote_addr": "10.0.3.9",
                    "time_local": "03/Jan/2026:10:00:00 +0000",
                    "method": "GET",
                    "path": URL,
                    "status": "200",
                    "bytes_sent": 1000,
                    "user_agent": "Valve/Steam HTTP Client 1.0",
                    "upstream_cache_status": "MISS",
                    "host": "cache1-fra1.steamcontent.com",
                    "http_range": "-"
                })
            ),
        ),
        (
            "per-service detailed log",
            "steam-access.log",
            format!(
                "[03/Jan/2026:10:00:00 +0000] 10.0.3.9 GET \"{URL}\" - HTTP/1.1 200 \"-\" 128 1000 1000 0.000 - MISS cache1-fra1.steamcontent.com - - \"Valve/Steam HTTP Client 1.0\"\n"
            ),
        ),
    ];

    let mut leaked = Vec::new();
    for (format, file_name, line) in formats {
        let urls = stored_last_urls(file_name, line).await;
        assert!(!urls.is_empty(), "the {format} line stored no download");
        leaked.extend(
            urls.into_iter()
                .flatten()
                .filter(|url| url.contains('?'))
                .map(|url| format!("{format}: {url}")),
        );
    }
    assert!(
        leaked.is_empty(),
        "a stored download kept the request's query string, auth token included: {leaked:?}"
    );
}
