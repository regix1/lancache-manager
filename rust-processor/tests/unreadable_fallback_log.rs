//! The bare-metal catch-all log (`fallback-access.log`) is never imported. While the app may not open
//! it, an import still ends as completed and names no file, and a log purge that keeps unread lines
//! still purges the services' logs. An import fails when the only service log is one the app may not open.
#![cfg(target_os = "linux")]

mod deny_open;
mod ingest_run;
mod purge_run;

use std::ffi::OsStr;
use std::fs;
use std::path::Path;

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

#[tokio::test]
async fn an_import_with_nothing_new_goes_on_beside_a_refused_service_log() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let steam = logs.join("steam-access.log");
    let refused = logs.join("riot-access.log");
    fs::write(&steam, steam_line("/lancache-heartbeat")).unwrap();
    fs::write(&refused, steam_line("/lancache-heartbeat")).unwrap();

    let schema = IngestSchema::create("beside_refused_").await;
    let nothing_new = import(&schema, &shim, &logs, temp.path(), &json!({}), &refused);
    let record = log_resume::load(&temp.path().join("rust_resume_default.json"));
    let read = fs::read_to_string(&steam).unwrap();
    fs::write(&steam, read + &steam_line("/depot/480/chunk/a")).unwrap();
    let one_new = import(
        &schema,
        &shim,
        &logs,
        temp.path(),
        &nothing_new["source_positions"],
        &refused,
    );
    schema.drop().await;

    assert_eq!(record.stems["steam-access.log"].position, 1);
    for (progress, entries, steam_position) in [(&nothing_new, 0, 1), (&one_new, 1, 2)] {
        assert_eq!(progress["terminal_status"], "partial", "{progress}");
        assert_eq!(progress["entries_saved"], entries, "{progress}");
        let named = progress["files_with_errors"].as_array().unwrap();
        assert_eq!(named.len(), 1, "{progress}");
        assert!(named[0].as_str().unwrap().contains("riot-access.log"));
        assert_eq!(progress["files_left_unread"], 1, "{progress}");
        assert_eq!(progress["refused_files_left_unread"], 1, "{progress}");
        assert_eq!(
            progress["saved_nothing_beside_refused_log"],
            entries == 0,
            "{progress}"
        );
        assert_eq!(
            progress["source_positions"],
            json!({ "steam-access.log": steam_position, "riot-access.log": 0 })
        );
    }
}

#[tokio::test]
async fn an_import_reads_the_rotated_log_of_a_series_whose_current_log_is_refused() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let refused = logs.join("steam-access.log");
    fs::write(
        logs.join("steam-access.log.1"),
        steam_line("/lancache-heartbeat"),
    )
    .unwrap();
    fs::write(&refused, steam_line("/depot/480/chunk/a")).unwrap();

    let schema = IngestSchema::create("rotated_beside_refused_").await;
    let progress = import(&schema, &shim, &logs, temp.path(), &json!({}), &refused);
    schema.drop().await;

    assert_eq!(progress["terminal_status"], "partial", "{progress}");
    assert_eq!(progress["refused_files_left_unread"], 1, "{progress}");
    assert_eq!(
        progress["source_positions"],
        json!({ "steam-access.log": 1 })
    );
}

/// A pass that resumes past the log never opens it again, so it counts the log from its own listing.
#[tokio::test]
async fn a_refused_rotated_log_counts_as_refused_in_later_imports_too() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let current = logs.join("steam-access.log");
    let refused = logs.join("steam-access.log.1");
    fs::write(&refused, steam_line("/depot/480/chunk/a")).unwrap();
    fs::write(&current, steam_line("/lancache-heartbeat")).unwrap();

    let schema = IngestSchema::create("rotated_refused_").await;
    let first = import(&schema, &shim, &logs, temp.path(), &json!({}), &refused);
    let read = fs::read_to_string(&current).unwrap();
    fs::write(&current, read + &steam_line("/depot/480/chunk/b")).unwrap();
    let second = import(
        &schema,
        &shim,
        &logs,
        temp.path(),
        &first["source_positions"],
        &refused,
    );
    schema.drop().await;

    assert_eq!(first["terminal_status"], "partial", "{first}");
    assert_eq!(second["terminal_status"], "completed", "{second}");
    for progress in [&first, &second] {
        assert_eq!(progress["files_left_unread"], 1, "{progress}");
        assert_eq!(progress["refused_files_left_unread"], 1, "{progress}");
        assert_eq!(progress["saved_nothing_beside_refused_log"], false);
    }
}

/// The status of the log fails with an I/O error, which says nothing about the app's rights.
#[tokio::test]
async fn a_log_unread_for_another_reason_does_not_count_as_refused() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let failing = logs.join("riot-access.log");
    fs::write(
        logs.join("steam-access.log"),
        steam_line("/lancache-heartbeat"),
    )
    .unwrap();
    fs::write(&failing, steam_line("/lancache-heartbeat")).unwrap();

    let schema = IngestSchema::create("status_fails_").await;
    let progress = schema.import(
        &logs,
        temp.path(),
        &json!({}),
        &[
            ("LD_PRELOAD", shim.as_os_str()),
            ("LANCACHE_TEST_STATUS_ERROR_PATH", failing.as_os_str()),
        ],
    );
    schema.drop().await;

    assert_eq!(progress["terminal_status"], "failed", "{progress}");
    assert_eq!(progress["files_left_unread"], 1, "{progress}");
    assert_eq!(progress["refused_files_left_unread"], 0, "{progress}");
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

    let output = purge_run::run_log_purge(
        &logs,
        &request,
        &temp.path().join("report.json"),
        &[
            OsStr::new("--stem-positions"),
            positions.as_os_str(),
            OsStr::new("--resume"),
            resume_path.as_os_str(),
            OsStr::new("--keep-unread-lines"),
        ],
        &[
            ("LD_PRELOAD", shim.as_os_str()),
            ("LANCACHE_TEST_DENY_PATH", refused.as_os_str()),
        ],
    );

    assert!(
        output.status.success(),
        "the purge refused: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    assert_eq!(fs::read_to_string(&service_log).unwrap(), kept);
}
