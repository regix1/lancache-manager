// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! logrotate renames every log one number up while a program is still reading the older ones. Whichever log
//! it had read by then, each reader still covers every log that was there when it started: the import stores
//! every line once, both counts of `log_service_manager` count every line, and the repeated-MISS scan sees
//! the evidence of every log.
#![cfg(target_os = "linux")]

mod deny_open;
mod ingest_run;
mod program_events;

use std::collections::{BTreeMap, BTreeSet};
use std::ffi::{OsStr, OsString};
use std::fs;
use std::path::{Path, PathBuf};
use std::process::{Command, Output};
use std::time::{Duration, UNIX_EPOCH};

use ingest_run::IngestSchema;
use serde_json::{json, Value};

/// Each log with the one URL it requests and how often. The sizes differ, so no log can stand in for another.
const LOGS: [(&str, &str, i64); 4] = [
    ("access.log.3", "/depot/480/chunk/a3", 3),
    ("access.log.2", "/depot/480/chunk/a2", 4),
    ("access.log.1", "/depot/480/chunk/a1", 5),
    ("access.log", "/depot/480/chunk/a0", 6),
];
/// The one request in the log nginx opens after the rotation.
const REOPENED_URL: &str = "/depot/480/chunk/reopened";
const LINE_BYTES: i64 = 64;

fn line(second: i64, url: &str) -> String {
    format!(
        "[steam] 10.0.2.9 / - - - [03/Jan/2026:12:00:{second:02} +0000] \"GET {url} HTTP/1.1\" 206 {LINE_BYTES} \"-\" \"Valve/Steam HTTP Client 1.0\" \"MISS\" \"lancache.steamcontent.com\" \"bytes=0-1048575\"\n"
    )
}

/// A folder with the four logs, and the environment that rotates them once a program read one to its end.
struct RotatingLogs {
    temp: tempfile::TempDir,
    logs: PathBuf,
    environment: [(&'static str, OsString); 3],
}

impl RotatingLogs {
    fn create(shim: &Path, rotate_after: &str) -> Self {
        let temp = tempfile::tempdir().unwrap();
        let logs = temp.path().join("logs");
        fs::create_dir_all(&logs).unwrap();
        let mut second = 0;
        for (name, url, requests) in LOGS {
            let mut text = String::new();
            for _ in 0..requests {
                text.push_str(&line(second, url));
                second += 1;
            }
            fs::write(logs.join(name), text).unwrap();
        }
        let reopened = temp.path().join("reopened.log");
        fs::write(&reopened, line(second, REOPENED_URL)).unwrap();

        let path = |name: &str| logs.join(name).display().to_string();
        let renames = [
            path("access.log.3"),
            path("access.log.4"),
            path("access.log.2"),
            path("access.log.3"),
            path("access.log.1"),
            path("access.log.2"),
            path("access.log"),
            path("access.log.1"),
            reopened.display().to_string(),
            path("access.log"),
        ]
        .join("\n");
        let environment = [
            ("LD_PRELOAD", shim.as_os_str().to_owned()),
            (
                "LANCACHE_TEST_RENAME_AFTER_READ",
                logs.join(rotate_after).into_os_string(),
            ),
            ("LANCACHE_TEST_RENAMES", renames.into()),
        ];
        Self {
            temp,
            logs,
            environment,
        }
    }

    fn environment(&self) -> Vec<(&str, &OsStr)> {
        self.environment
            .iter()
            .map(|(name, value)| (*name, value.as_os_str()))
            .collect()
    }

    fn assert_rotated(&self) {
        assert!(
            self.logs.join("access.log.4").exists(),
            "the logs did not rotate during the read, so this case proves nothing"
        );
    }

    fn run(&self, command: &mut Command) -> Output {
        let output = command.envs(self.environment()).output().unwrap();
        assert!(
            output.status.success(),
            "{command:?}: {}",
            String::from_utf8_lossy(&output.stderr)
        );
        self.assert_rotated();
        output
    }
}

/// The import the logs rotate under, then the next one, which goes on from the saved position.
async fn import_twice(rotating: &RotatingLogs) -> Vec<String> {
    let schema = IngestSchema::create("rotation_").await;
    let state = rotating.temp.path();
    let first = schema.import(&rotating.logs, state, &json!({}), &rotating.environment());
    let second = schema.import(&rotating.logs, state, &first["source_positions"], &[]);
    let stored: Vec<(String, i64)> =
        sqlx::query_as(r#"SELECT "Url", COUNT(*) FROM "LogEntries" GROUP BY "Url""#)
            .fetch_all(&schema.pool)
            .await
            .unwrap();
    let downloaded: i64 =
        sqlx::query_scalar(r#"SELECT COALESCE(SUM("CacheMissBytes"), 0)::bigint FROM "Downloads""#)
            .fetch_one(&schema.pool)
            .await
            .unwrap();
    schema.drop().await;
    rotating.assert_rotated();

    let mut expected: BTreeMap<String, i64> = LOGS
        .iter()
        .map(|(_, url, requests)| (url.to_string(), *requests))
        .collect();
    expected.insert(REOPENED_URL.to_string(), 1);
    let requests: i64 = expected.values().sum();
    let stored: BTreeMap<String, i64> = stored.into_iter().collect();

    let mut wrong = Vec::new();
    for (pass, progress) in [("first", &first), ("second", &second)] {
        if progress["terminal_status"] != "completed" {
            wrong.push(format!("the {pass} import ended as {progress}"));
        }
    }
    if stored != expected {
        wrong.push(format!(
            "after two imports the stored requests are {stored:?}, not {expected:?}"
        ));
    }
    if downloaded != requests * LINE_BYTES {
        wrong.push(format!(
            "Downloads holds {downloaded} bytes, not {}",
            requests * LINE_BYTES
        ));
    }
    if second["source_positions"]["access.log"] != requests {
        wrong.push(format!(
            "the saved position is {}, not {requests}",
            second["source_positions"]["access.log"]
        ));
    }
    if second["lines_parsed"] != requests {
        wrong.push(format!(
            "the line total is {}, not {requests}",
            second["lines_parsed"]
        ));
    }
    wrong
}

/// What `log_service_manager count-lines` reports.
fn count_lines(rotating: &RotatingLogs) -> Vec<String> {
    let output = rotating.run(
        Command::new(env!("CARGO_BIN_EXE_log_service_manager"))
            .arg("count-lines")
            .arg(&rotating.logs)
            .arg("--progress"),
    );
    let answer = program_events::last_event(&output);
    missed_lines(&answer["context"]["sourceLineCounts"]["access.log"])
}

/// What `log_service_manager count` reports.
fn count_services(rotating: &RotatingLogs) -> Vec<String> {
    let progress = rotating.temp.path().join("progress.json");
    rotating.run(
        Command::new(env!("CARGO_BIN_EXE_log_service_manager"))
            .arg("count")
            .arg(&rotating.logs)
            .arg(&progress),
    );
    let written: Value = serde_json::from_str(&fs::read_to_string(&progress).unwrap()).unwrap();
    missed_lines(&written["service_counts"]["steam"])
}

/// The line of the log nginx opened during the count may be in it.
fn missed_lines(counted: &Value) -> Vec<String> {
    let lines: i64 = LOGS.iter().map(|(_, _, requests)| requests).sum();
    if counted == lines || counted == lines + 1 {
        Vec::new()
    } else {
        vec![format!("counted {counted} of {lines} lines")]
    }
}

/// The URLs the repeated-MISS scan reports. Every URL of the four logs has enough MISS lines, and its cached
/// file is older than all of them.
fn scan(rotating: &RotatingLogs) -> Vec<String> {
    let cache = rotating.temp.path().join("cache");
    let expected: BTreeSet<&str> = LOGS.iter().map(|(_, url, _)| *url).collect();
    for url in &expected {
        let slice = ingest_run::write_slice_zero(
            &cache,
            &format!("steam{url}"),
            lancache_processor::cache_utils::DEFAULT_SLICE_SIZE,
        );
        fs::File::options()
            .write(true)
            .open(slice)
            .unwrap()
            .set_modified(UNIX_EPOCH + Duration::from_secs(1_767_312_000)) // 2026-01-02
            .unwrap();
    }
    let report = rotating.temp.path().join("report.json");
    rotating.run(
        Command::new(env!("CARGO_BIN_EXE_cache_corruption"))
            .arg("detect")
            .arg(&rotating.logs)
            .arg(&cache)
            .arg(&report)
            .arg("--scan-started-utc")
            .arg("2026-01-04T00:00:00Z"),
    );
    let written: Value = serde_json::from_str(&fs::read_to_string(&report).unwrap()).unwrap();
    let found: BTreeSet<&str> = written["candidates"]
        .as_array()
        .unwrap()
        .iter()
        .map(|candidate| candidate["evidence"]["raw_url"].as_str().unwrap())
        .collect();
    if found == expected {
        Vec::new()
    } else {
        vec![format!(
            "a complete scan reports {found:?}, not {expected:?}"
        )]
    }
}

#[tokio::test]
async fn every_log_is_read_once_when_the_logs_rotate_during_the_read() {
    let library = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(library.path());

    let mut wrong = Vec::new();
    for (rotate_after, _, _) in LOGS {
        let logs = || RotatingLogs::create(&shim, rotate_after);
        for (reader, problems) in [
            ("import", import_twice(&logs()).await),
            ("line count", count_lines(&logs())),
            ("service count", count_services(&logs())),
            ("repeated-MISS scan", scan(&logs())),
        ] {
            for problem in problems {
                wrong.push(format!(
                    "{reader}, rotated after {rotate_after} was read: {problem}"
                ));
            }
        }
    }

    assert!(
        wrong.is_empty(),
        "a rotation during the read left a whole log out or read one twice:\n{}",
        wrong.join("\n")
    );
}
