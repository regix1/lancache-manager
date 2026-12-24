//! What a purge publishes about a log it may not open: a log the host's check bound is recorded as unchanged,
//! and one the host left out of the check gets no record. Both are permission errors, and neither fails the
//! publication.
#![cfg(target_os = "linux")]

mod deny_open;

use std::fs;
use std::path::Path;
use std::process::Command;

use lancache_processor::log_purge;
use serde_json::{json, Value};

#[test]
fn a_refused_log_is_recorded_only_when_the_check_bound_it() {
    let library = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(library.path());
    let read_json = |path: &Path| -> Value {
        serde_json::from_str(&fs::read_to_string(path).unwrap()).unwrap()
    };

    for refused_is_bound in [true, false] {
        let temp = tempfile::tempdir().unwrap();
        let logs = temp.path().join("logs");
        fs::create_dir_all(&logs).unwrap();
        let refused = logs.join("access.log.1");
        let readable = logs.join("access.log");
        let bind = |log: &Path| {
            json!({
                "targetPath": log,
                "originalIdentity": log_purge::file_identity(log).unwrap(),
            })
        };
        for log in [&refused, &readable] {
            fs::write(log, "a line that names no depot\n").unwrap();
        }
        let mut files = vec![bind(&readable)];
        if refused_is_bound {
            files.push(bind(&refused));
        }
        let refused_identity = json!(log_purge::file_identity(&refused).unwrap());
        let check = temp.path().join("check.json");
        fs::write(&check, json!({ "valid": true, "files": files }).to_string()).unwrap();
        let request = temp.path().join("request.json");
        fs::write(
            &request,
            json!({ "urls": [], "depot_ids": [1] }).to_string(),
        )
        .unwrap();
        let report = temp.path().join("report.json");
        let result = temp.path().join("result.json");

        let output = Command::new(env!("CARGO_BIN_EXE_cache_purge_log_entries"))
            .arg(&logs)
            .arg(&request)
            .arg(&report)
            .env("LANCACHE_LOG_CHECK", &check)
            .env("LANCACHE_LOG_RESULT", &result)
            .env("LD_PRELOAD", &shim)
            .env("LANCACHE_TEST_DENY_PATH", &refused)
            .output()
            .unwrap();

        assert!(
            output.status.success(),
            "{}",
            String::from_utf8_lossy(&output.stderr)
        );
        assert_eq!(read_json(&report)["permission_errors"], 1);
        let published = read_json(&result);
        assert_eq!(
            published["success"], true,
            "bound {refused_is_bound}: {published}"
        );
        let records = published["files"].as_array().unwrap();
        assert_eq!(
            records.len(),
            files.len(),
            "bound {refused_is_bound}: {published}"
        );
        let refused_record = records
            .iter()
            .find(|record| record["targetPath"] == json!(refused));
        assert_eq!(refused_record.is_some(), refused_is_bound);
        if let Some(record) = refused_record {
            assert_eq!(record["publishedIdentity"], refused_identity);
            assert_eq!(record["changed"], false);
        }
    }
}
