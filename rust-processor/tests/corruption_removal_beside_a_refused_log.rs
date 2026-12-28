// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! While the app may not open one log, the removal of a corrupted file still takes its lines out of the other
//! logs and its rows out of the database and reports the end of its work, the first time and on every Retry.
//! The host deleted the cached file before this step, so a step that fails leaves the misses of a file that is gone.
#![cfg(target_os = "linux")]

mod corruption_removal;
mod deny_open;
mod ingest_run;

use std::fs;

use corruption_removal::{missed_line, other_line};
use deny_open::compile_open_deny_shim;
use ingest_run::IngestSchema;
use serde_json::json;

const SERVICE: &str = "epicgames";
const URL: &str = "/Builds/file";
/// The logs from the oldest to the newest, each with the second of its one request for the file. The scan needs
/// that many misses within a minute to report the file, and the removal gets exactly these.
const LOGS: [(&str, u32); 3] = [
    ("access.log.2", 0),
    ("access.log.1", 20),
    ("access.log", 40),
];

#[tokio::test]
async fn a_corruption_removal_finishes_beside_a_log_the_app_may_not_open() {
    let library = tempfile::tempdir().unwrap();
    let shim = compile_open_deny_shim(library.path());
    let mut wrong = Vec::new();
    for (refused, refused_second) in LOGS {
        let schema = IngestSchema::create("corruption_refused_").await;
        let temp = tempfile::tempdir().unwrap();
        let logs = temp.path().join("logs");
        fs::create_dir_all(&logs).unwrap();
        for (name, second) in LOGS {
            let miss = missed_line(SERVICE, URL, second);
            fs::write(logs.join(name), miss + &other_line(second)).unwrap();
        }
        schema.import(&logs, temp.path(), &json!({ "access.log": 0 }), &[]);
        corruption_removal::scan(&schema, temp.path(), &logs, SERVICE, URL, LOGS.len()).unwrap();
        let refused_lines = fs::read_to_string(logs.join(refused)).unwrap();
        let refused_path = logs.join(refused);
        let environment = [
            ("LD_PRELOAD", shim.as_os_str()),
            ("LANCACHE_TEST_DENY_PATH", refused_path.as_os_str()),
        ];

        for attempt in ["the removal", "its Retry"] {
            let ended =
                corruption_removal::remove_logs(&schema, temp.path(), &logs, SERVICE, &environment);
            let rows: i64 = sqlx::query_scalar(
                r#"SELECT COUNT(*) FROM "LogEntries" WHERE "Url" = $1
                       AND EXTRACT(SECOND FROM "Timestamp")::int <> $2"#,
            )
            .bind(URL)
            .bind(refused_second as i32)
            .fetch_one(&schema.pool)
            .await
            .unwrap();
            for (name, second) in LOGS {
                let expected = if name == refused {
                    refused_lines.clone()
                } else {
                    other_line(second)
                };
                assert_eq!(
                    fs::read_to_string(logs.join(name)).unwrap(),
                    expected,
                    "{refused} refused, {name} after {attempt}: {ended:?}"
                );
            }
            match ended {
                Err(error) => wrong.push(format!(
                    "{refused} refused: {attempt} failed with {rows} rows of the readable logs left: {}",
                    error.lines().last().unwrap_or_default()
                )),
                Ok(checkpoint) if checkpoint["status"] != "completed" || rows != 0 => {
                    wrong.push(format!(
                        "{refused} refused: {attempt} left {rows} rows of the readable logs: {checkpoint}"
                    ));
                }
                Ok(_) => {}
            }
        }
        schema.drop().await;
    }

    assert!(
        wrong.is_empty(),
        "one log the app may not open stopped the removal of a corrupted file:\n{}",
        wrong.join("\n")
    );
}
