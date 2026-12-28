// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A request can carry a value longer than its column, which the import stores cut to the column's width. The
//! stored row still stands for that request: reading its line again adds nothing, and a removal takes the
//! row and the line away like any other.
#![cfg(target_os = "linux")]

mod corruption_removal;
mod ingest_run;
mod purge_run;

use std::fs;
use std::path::PathBuf;

use ingest_run::IngestSchema;
use serde_json::{json, Value};

/// How often each request is in the log, which is as often as the scan needs to report its file.
const REPEATS: usize = 3;

/// A request with one value that is longer than its column, or with none.
struct Request {
    long_value: &'static str,
    datasource: String,
    service: String,
    client: String,
    url: String,
    range: String,
}

fn requests() -> Vec<Request> {
    let request = |long_value| Request {
        long_value,
        datasource: "default".to_string(),
        service: "epicgames".to_string(),
        client: "10.0.2.9".to_string(),
        url: "/Builds/file".to_string(),
        range: "bytes=0-1023".to_string(),
    };
    vec![
        request("none"),
        Request {
            url: format!("/Builds/{}", "a".repeat(2100)),
            ..request("address")
        },
        Request {
            service: format!("cache-{}", "b".repeat(60)),
            ..request("service")
        },
        Request {
            client: format!("client-{}", "c".repeat(60)),
            ..request("client")
        },
        Request {
            datasource: "d".repeat(120),
            ..request("datasource")
        },
        Request {
            range: format!("bytes={}-1023", "0".repeat(2100)),
            ..request("range")
        },
    ]
}

/// The log of one request and the tables one import of it filled.
struct Imported {
    request: Request,
    schema: IngestSchema,
    temp: tempfile::TempDir,
    logs: PathBuf,
}

impl Imported {
    async fn create(request: Request) -> Self {
        let mut schema = IngestSchema::create("long_values_").await;
        schema.datasource = request.datasource.clone();
        let temp = tempfile::tempdir().unwrap();
        let logs = temp.path().join("logs");
        fs::create_dir_all(&logs).unwrap();
        let Request {
            service,
            client,
            url,
            range,
            ..
        } = &request;
        let mut lines: String = (0..REPEATS)
            .map(|second| {
                format!(
                    "[{service}] {client} / - - - [03/Jan/2026:12:00:0{second} +0000] \"GET {url} HTTP/1.1\" 206 1024 \"-\" \"Test\" \"MISS\" \"cdn.test\" \"{range}\"\n"
                )
            })
            .collect();
        lines.push_str(&corruption_removal::other_line(3));
        fs::write(logs.join("access.log"), lines).unwrap();
        let imported = Self {
            request,
            schema,
            temp,
            logs,
        };
        imported.import_from_the_first_line();
        imported
    }

    fn import_from_the_first_line(&self) {
        self.schema.import(
            &self.logs,
            self.temp.path(),
            &json!({ "access.log": 0 }),
            &[],
        );
    }

    /// How many rows the request has, and the bytes all downloads add up to.
    async fn stored(&self) -> (i64, i64) {
        sqlx::query_as(
            r#"SELECT (SELECT COUNT(*) FROM "LogEntries" WHERE "Url" <> '/other'),
                      (SELECT COALESCE(SUM("CacheHitBytes" + "CacheMissBytes"), 0)::bigint FROM "Downloads")"#,
        )
        .fetch_one(&self.schema.pool)
        .await
        .unwrap()
    }
}

#[tokio::test]
async fn a_line_that_is_read_again_is_stored_once_whatever_the_length_of_its_values() {
    let mut wrong = Vec::new();
    for request in requests() {
        let imported = Imported::create(request).await;
        let first = imported.stored().await;
        imported.import_from_the_first_line();
        let second = imported.stored().await;
        let long_value = imported.request.long_value;
        imported.schema.drop().await;

        assert_eq!(
            first,
            (REPEATS as i64, REPEATS as i64 * 1024 + 64),
            "long value: {long_value}: the first import is not complete"
        );
        if second != first {
            wrong.push(format!(
                "long value: {long_value}: {first:?} rows and bytes after one import, {second:?} after the same lines were read again"
            ));
        }
    }

    assert!(wrong.is_empty(), "{}", wrong.join("\n"));
}

/// Scans for the request's cached file, removes the log lines and rows of what the scan found, and returns
/// what the removal says it did.
fn remove_corrupted(imported: &Imported) -> Result<Value, String> {
    let (schema, temp, logs) = (&imported.schema, imported.temp.path(), &imported.logs);
    let Request { service, url, .. } = &imported.request;
    corruption_removal::scan(schema, temp, logs, service, url, REPEATS)?;
    corruption_removal::remove_logs(schema, temp, logs, service, &[])
}

#[tokio::test]
async fn removing_a_corrupted_file_removes_its_rows_whatever_the_length_of_their_values() {
    let mut wrong = Vec::new();
    for request in requests() {
        let imported = Imported::create(request).await;
        let removal = remove_corrupted(&imported);
        let (rows, _) = imported.stored().await;
        let lines = fs::read_to_string(imported.logs.join("access.log")).unwrap();
        let long_value = imported.request.long_value;
        imported.schema.drop().await;

        let removal = removal.unwrap_or_else(|error| panic!("long value: {long_value}: {error}"));
        assert_eq!(
            lines,
            corruption_removal::other_line(3),
            "long value: {long_value}: the removal did not reach the request's lines: {removal}"
        );
        if rows != 0 {
            wrong.push(format!(
                "long value: {long_value}: the lines are gone from the log and {rows} of {REPEATS} rows are still stored"
            ));
        }
    }

    assert!(wrong.is_empty(), "{}", wrong.join("\n"));
}

/// A game removal sends the stored addresses, a service removal also the service. The service is the stored
/// one when a scan of the cache found it, and the whole one when its download did.
#[tokio::test]
async fn a_removal_takes_the_lines_of_its_rows_whatever_the_length_of_their_values() {
    let mut wrong = Vec::new();
    for request in requests() {
        let imported = Imported::create(request).await;
        let (stored_service, stored_url): (String, String) = sqlx::query_as(
            r#"SELECT DISTINCT "Service", "Url" FROM "LogEntries" WHERE "Url" <> '/other'"#,
        )
        .fetch_one(&imported.schema.pool)
        .await
        .unwrap();
        let log = imported.logs.join("access.log");
        let long_value = imported.request.long_value;
        let whole_service = imported.request.service.clone();
        let temp = imported.temp;
        imported.schema.drop().await;

        let lines = fs::read_to_string(&log).unwrap();
        for (removal, service) in [
            ("game", None),
            ("service by its stored name", Some(stored_service)),
            ("service by its whole name", Some(whole_service)),
        ] {
            fs::write(&log, &lines).unwrap();
            let purge = temp.path().join("purge.json");
            fs::write(
                &purge,
                json!({ "service": service, "urls": [&stored_url] }).to_string(),
            )
            .unwrap();
            let output = purge_run::run_log_purge(
                &imported.logs,
                &purge,
                &temp.path().join("purged.json"),
                &[],
                &[],
            );
            assert!(
                output.status.success(),
                "{}",
                String::from_utf8_lossy(&output.stderr)
            );
            let left = fs::read_to_string(&log).unwrap();
            if left != corruption_removal::other_line(3) {
                wrong.push(format!(
                    "long value: {long_value}: a removal of the {removal} leaves {} of {REPEATS} lines, which the next read from the start brings back",
                    left.lines().count() - 1
                ));
            }
        }
    }

    assert!(wrong.is_empty(), "{}", wrong.join("\n"));
}
