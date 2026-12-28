// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! The resume file says where an import goes on. While it is there and cannot be read, the import fails before
//! it reads a log, and the next one goes on from the old place. A missing or damaged file stops no import.

mod ingest_run;

use std::fs;
use std::path::Path;

use ingest_run::IngestSchema;
use serde_json::{json, Value};

fn line(number: u32) -> String {
    format!(
        "[steam] 10.0.2.9 / - - - [03/Jan/2026:12:00:{number:02} +0000] \"GET /line/{number} HTTP/1.1\" 200 64 \"-\" \"Test\" \"MISS\" \"cdn.test\" \"-\"\n"
    )
}

/// The stored URLs in order. They are deleted, so the next call returns what was read since.
async fn take_stored(schema: &IngestSchema) -> Vec<String> {
    let mut urls: Vec<String> = sqlx::query_scalar(r#"DELETE FROM "LogEntries" RETURNING "Url""#)
        .fetch_all(&schema.pool)
        .await
        .unwrap();
    urls.sort();
    urls
}

#[tokio::test]
async fn an_unreadable_resume_file_fails_the_import_and_a_damaged_one_does_not() {
    let temp = tempfile::tempdir().unwrap();
    let state: &Path = temp.path();
    let logs = state.join("logs");
    fs::create_dir_all(&logs).unwrap();
    let current = logs.join("access.log");
    fs::write(logs.join("access.log.1"), line(0) + &line(1)).unwrap();
    fs::write(&current, line(2)).unwrap();
    let record = state.join("rust_resume_default.json");
    let aside = state.join("aside.json");

    let schema = IngestSchema::create("unreadable_record_").await;
    let first = schema.import(&logs, state, &json!({}), &[]);
    take_stored(&schema).await;
    let position: Value = first["source_positions"].clone();
    fs::remove_file(logs.join("access.log.1")).unwrap();
    fs::write(&current, line(2) + &line(3) + &line(4)).unwrap();

    // A folder in its place fails to read with an error other than a missing file.
    fs::rename(&record, &aside).unwrap();
    fs::create_dir(&record).unwrap();
    let blocked = schema.import(&logs, state, &position, &[]);
    let stored_while_blocked = take_stored(&schema).await;

    fs::remove_dir(&record).unwrap();
    fs::rename(&aside, &record).unwrap();
    let resumed = schema.import(&logs, state, &position, &[]);
    let stored_after = take_stored(&schema).await;

    let mut others = Vec::new();
    for damaged in [None, Some(&b"not json"[..]), Some(&b"\xff\xfe"[..])] {
        match damaged {
            Some(bytes) => fs::write(&record, bytes).unwrap(),
            None => fs::remove_file(&record).unwrap(),
        }
        others.push(schema.import(&logs, state, &resumed["source_positions"], &[]));
    }
    schema.drop().await;

    assert_eq!(blocked["terminal_status"], "failed", "{blocked}");
    let message = blocked["message"].as_str().unwrap();
    assert!(message.contains("resume file"), "{message}");
    assert_eq!(blocked["lines_parsed"], 0);
    assert_eq!(blocked["source_positions"], json!({}));
    assert!(stored_while_blocked.is_empty(), "{stored_while_blocked:?}");
    // Without the record this import would take the two lines of the deleted log for lines of this one.
    assert_eq!(resumed["terminal_status"], "completed", "{resumed}");
    assert_eq!(stored_after, ["/line/3", "/line/4"]);
    for progress in others {
        assert_eq!(progress["terminal_status"], "completed", "{progress}");
    }
}
