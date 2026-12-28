// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! After a power cut nginx's log keeps its length, but the last bytes it wrote read as zeros, and nginx
//! adds its next line behind them. Wherever the cut fell, the import goes on past that record and stores
//! the downloads logged after it.
#![cfg(target_os = "linux")]

mod ingest_run;

use ingest_run::IngestSchema;

const NEWER_URL: &str = "/depot/480/chunk/newer";

#[tokio::test]
async fn an_import_goes_on_past_a_line_a_power_cut_filled_with_zeros() {
    let bracket = |minute: usize, url: &str| {
        format!(
            "[steam] 10.0.2.9 / - - - [03/Jan/2026:12:{minute:02}:00 +0000] \"GET {url} HTTP/1.1\" 206 64 \"-\" \"Valve/Steam HTTP Client 1.0\" \"MISS\" \"lancache.steamcontent.com\" \"bytes=0-63\"\n"
        )
    };
    let detailed = |minute: usize, url: &str| {
        format!(
            "[03/Jan/2026:12:{minute:02}:00 +0000] 10.0.2.9 GET \"{url}\" - HTTP/1.1 206 \"bytes=0-63\" 128 64 64 0.000 - MISS lancache.steamcontent.com - - \"Valve/Steam HTTP Client 1.0\"\n"
        )
    };
    let formats: [(&str, &str, &dyn Fn(usize, &str) -> String); 2] = [
        ("bracket cache log", "access.log", &bracket),
        ("per-service detailed log", "steam-access.log", &detailed),
    ];

    let mut wrong = Vec::new();
    for (format, file_name, line) in formats {
        let cut = line(0, "/depot/480/chunk/cut");
        let mut log = String::new();
        for kept in 0..cut.len() {
            log.push_str(&cut[..kept]);
            log.push_str(&"\0".repeat(cut.len() - kept));
            log.push_str(&line(1, "/depot/480/chunk/behind-the-zeros"));
        }
        log.push_str(&line(30, NEWER_URL));

        let schema = IngestSchema::create("zero_bytes_").await;
        let output = schema.run_log_processor(file_name, log, false);
        let newer_downloads: i64 =
            sqlx::query_scalar(r#"SELECT COUNT(*) FROM "Downloads" WHERE "LastUrl" = $1"#)
                .bind(NEWER_URL)
                .fetch_one(&schema.pool)
                .await
                .unwrap();
        schema.drop().await;

        if !output.status.success() || newer_downloads != 1 {
            let stderr = String::from_utf8_lossy(&output.stderr);
            wrong.push(format!(
                "{format}: the import ended with {}, and {newer_downloads} downloads hold the newer request: {}",
                output.status,
                stderr
                    .lines()
                    .find(|line| line.contains("ERROR"))
                    .unwrap_or_default()
            ));
        }
    }

    assert!(
        wrong.is_empty(),
        "a log line with zero bytes stopped the import, so no newer download was recorded:\n{}",
        wrong.join("\n")
    );
}
