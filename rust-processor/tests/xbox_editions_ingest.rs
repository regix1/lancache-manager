// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! Two Xbox editions that share a title are two games: one client downloading both gets one
//! Downloads row per edition, each holding its own product id and bytes.

mod ingest_run;

use ingest_run::IngestSchema;

const FIRST_EDITION: &str = "/filestreamingservice/files/11111111-90ab-cdef-1234-567890abcdef";
const SECOND_EDITION: &str = "/filestreamingservice/files/22222222-90ab-cdef-1234-567890abcdef";

#[tokio::test]
async fn two_editions_sharing_a_title_get_one_download_row_each() {
    let schema = IngestSchema::create("xbox_editions_ingest_").await;
    for (fragment, product_id) in [(FIRST_EDITION, "9N1"), (SECOND_EDITION, "9N2")] {
        sqlx::query(
            r#"INSERT INTO "XboxCdnPatterns" ("UrlFragment", "Title", "ProductId") VALUES ($1, 'Halo', $2)"#,
        )
        .bind(fragment)
        .bind(product_id)
        .execute(&schema.pool)
        .await
        .unwrap();
    }

    let lines: String = [
        (FIRST_EDITION, "03/Jan/2026:12:00:00", 10),
        (SECOND_EDITION, "03/Jan/2026:12:00:01", 20),
        (FIRST_EDITION, "03/Jan/2026:12:00:02", 30),
    ]
    .iter()
    .map(|(fragment, time, bytes)| {
        format!(
            "[xboxlive] 10.0.2.9 / - - - [{time} +0000] \"GET {fragment}/game.bin HTTP/1.1\" 200 {bytes} \"-\" \"Fixture/1.0\" \"HIT\" \"assets1.xboxlive.com\" \"-\"\n"
        )
    })
    .collect();
    let output = schema.run_log_processor("access.log", lines, false);
    let rows: Vec<(Option<String>, Option<String>, i64)> = sqlx::query_as(
        r#"SELECT "GameName", "XboxAppId", "CacheHitBytes" FROM "Downloads" ORDER BY "XboxAppId", "Id""#,
    )
    .fetch_all(&schema.pool)
    .await
    .unwrap();
    schema.drop().await;

    let stderr = String::from_utf8_lossy(&output.stderr);
    assert!(output.status.success(), "{stderr}");
    let halo = |product_id: &str, bytes: i64| {
        (
            Some("Halo".to_string()),
            Some(product_id.to_string()),
            bytes,
        )
    };
    assert_eq!(
        rows,
        vec![halo("9N1", 40), halo("9N2", 20)],
        "the two Halo editions 9N1 and 9N2 of one client were not stored as one Downloads row each with its own bytes"
    );
}
