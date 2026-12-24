//! The bare-metal catch-all log (`fallback-access.log`) is never imported. While the app may not open
//! it, an import still ends as completed and names no file, and a log purge that keeps unread lines
//! still purges the services' logs. A service log the app may not open still fails the import.
#![cfg(target_os = "linux")]

mod deny_open;
mod ingest_run;

use std::fs;
use std::path::Path;
use std::process::Command;

use ingest_run::IngestSchema;
use lancache_processor::{log_purge, log_resume};
use serde_json::{json, Value};

fn steam_line(url: &str) -> String {
    format!(
        "[steam] 10.0.2.9 / - - - [03/Jan/2026:12:00:00 +0000] \"GET {url} HTTP/1.1\" 200 64 \"-\" \"Valve/Steam HTTP Client 1.0\" \"MISS\" \"lancache.steamcontent.com\" \"-\"\n"
    )
}

/// One import pass over `logs` while `refused` may not be opened.
fn import(
    schema: &IngestSchema,
    shim: &Path,
    logs: &Path,
    state: &Path,
    source_positions: &Value,
    refused: &Path,
) -> Value {
    schema.import(
        logs,
        state,
        source_positions,
        &[
            ("LD_PRELOAD", shim.as_os_str()),
            ("LANCACHE_TEST_DENY_PATH", refused.as_os_str()),
        ],
    )
}

/// What a pass that read every log it imports reports, with `entries` saved entries.
fn assert_completed(progress: &Value, entries: u64) {
    assert_eq!(progress["terminal_status"], "completed", "{progress}");
    assert_eq!(progress["files_with_errors"], json!([]));
    assert_eq!(progress["files_left_unread"], 0);
    assert_eq!(progress["entries_saved"], entries);
}

#[tokio::test]
async fn an_import_goes_on_while_the_fallback_log_is_refused() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let steam = logs.join("steam-access.log");
    let refused = logs.join("fallback-access.log");
    fs::write(&steam, steam_line("/lancache-heartbeat")).unwrap();
    fs::write(&refused, "one\n").unwrap();

    let schema = IngestSchema::create("fallback_refused_").await;
    let nothing_to_save = import(&schema, &shim, &logs, temp.path(), &json!({}), &refused);
    let read = fs::read_to_string(&steam).unwrap();
    fs::write(&steam, read + &steam_line("/depot/480/chunk/a")).unwrap();
    let one_to_save = import(
        &schema,
        &shim,
        &logs,
        temp.path(),
        &json!({ "steam-access.log": 1 }),
        &refused,
    );
    schema.drop().await;

    assert_completed(&nothing_to_save, 0);
    assert_completed(&one_to_save, 1);
}

#[tokio::test]
async fn an_import_goes_on_while_a_rotated_fallback_log_is_refused() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let refused = logs.join("fallback-access.log.1");
    let current = logs.join("fallback-access.log");
    fs::write(&refused, "one\n").unwrap();
    fs::write(&current, "two\n").unwrap();

    let schema = IngestSchema::create("fallback_rotated_").await;
    let first = import(&schema, &shim, &logs, temp.path(), &json!({}), &refused);
    fs::write(&current, "two\nthree\n").unwrap();
    // The saved resume record names the refused log, and this pass goes on past it.
    let second = import(
        &schema,
        &shim,
        &logs,
        temp.path(),
        &first["source_positions"],
        &refused,
    );
    schema.drop().await;

    assert_completed(&first, 0);
    assert_completed(&second, 0);
    assert_eq!(second["source_positions"]["fallback-access.log"], 2);
}

#[tokio::test]
async fn an_import_still_fails_while_a_service_log_is_refused() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let refused = logs.join("steam-access.log");
    fs::write(&refused, steam_line("/depot/480/chunk/a")).unwrap();
    fs::write(logs.join("fallback-access.log"), "one\n").unwrap();

    let schema = IngestSchema::create("service_refused_").await;
    let progress = import(&schema, &shim, &logs, temp.path(), &json!({}), &refused);
    schema.drop().await;

    assert_eq!(progress["terminal_status"], "failed", "{progress}");
    assert_eq!(progress["files_left_unread"], 1);
    let named = progress["files_with_errors"][0].as_str().unwrap();
    assert!(named.contains("steam-access.log"), "{named}");
}

#[test]
fn a_purge_does_not_refuse_over_the_fallback_log() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let service_log = logs.join("access.log");
    let kept = steam_line("/depot/2/chunk/b");
    fs::write(
        &service_log,
        format!("{}{kept}", steam_line("/depot/1/chunk/a")),
    )
    .unwrap();
    let refused = logs.join("fallback-access.log");
    fs::write(&refused, "one\n").unwrap();

    // The importer read the catch-all log while it still could.
    let mut resume = log_resume::ResumeFile::default();
    resume.stems.insert(
        "fallback-access.log".to_string(),
        log_resume::StemResume {
            position: 1,
            older_files: Vec::new(),
            file_identity: log_purge::file_identity(&refused).unwrap(),
            offset: 4,
            file_records: 1,
            tail_crc: log_resume::tail_crc(&refused, 4).unwrap(),
        },
    );
    let resume_path = temp.path().join("resume.json");
    log_resume::save(&resume_path, &resume).unwrap();
    let positions = temp.path().join("positions.json");
    fs::write(
        &positions,
        json!({ "access.log": 2, "fallback-access.log": 1 }).to_string(),
    )
    .unwrap();
    let request = temp.path().join("request.json");
    fs::write(
        &request,
        json!({ "urls": [], "depot_ids": [1] }).to_string(),
    )
    .unwrap();

    let output = Command::new(env!("CARGO_BIN_EXE_cache_purge_log_entries"))
        .arg(&logs)
        .arg(&request)
        .arg(temp.path().join("report.json"))
        .arg("--stem-positions")
        .arg(&positions)
        .arg("--resume")
        .arg(&resume_path)
        .arg("--keep-unread-lines")
        .env("LD_PRELOAD", &shim)
        .env("LANCACHE_TEST_DENY_PATH", &refused)
        .output()
        .unwrap();

    assert!(
        output.status.success(),
        "the purge refused: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    assert_eq!(fs::read_to_string(&service_log).unwrap(), kept);
}
