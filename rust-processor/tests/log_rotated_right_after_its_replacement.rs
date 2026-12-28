// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! logrotate can rename a log in the moment after a purge put the rewritten one in its place. nginx still writes into
//! the old file, and the old file is gone from the folder, so the requests it logs there are lost unless the program
//! tells the host how far it read that file.
#![cfg(target_os = "linux")]

mod deny_open;
#[allow(dead_code)] // nothing is imported here, so only the log line is used
mod ingest_run;
mod purge_run;

use std::fs;

use ingest_run::steam_line;
use lancache_processor::log_purge::file_identity;
use serde_json::{json, Value};

/// Every object in `value`, itself included.
fn objects(value: &Value) -> Vec<&Value> {
    let inner = match value {
        Value::Array(items) => items.iter().flat_map(objects).collect(),
        Value::Object(fields) => fields.values().flat_map(objects).collect(),
        _ => Vec::new(),
    };
    value
        .is_object()
        .then_some(value)
        .into_iter()
        .chain(inner)
        .collect()
}

#[test]
fn a_purge_says_how_far_it_read_a_log_that_was_rotated_right_after_its_replacement() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir(&logs).unwrap();
    let request = temp.path().join("request.json");
    fs::write(&request, r#"{"urls":["/removed"]}"#).unwrap();
    // The program and the host share this folder and nothing else.
    let shared = temp.path().join("shared");
    fs::create_dir(&shared).unwrap();

    let [removed, kept, late] = ["/removed", "/kept", "/late"].map(steam_line);
    let current = logs.join("access.log");
    let rotated = logs.join("access.log.1");
    let before = format!("{removed}{kept}");
    fs::write(&current, &before).unwrap();
    let created = temp.path().join("created-by-logrotate");
    fs::write(&created, "").unwrap();
    let check = shared.join("check.json");
    let result = shared.join("result.json");
    let file =
        json!({ "targetPath": current, "originalIdentity": file_identity(&current).unwrap() });
    fs::write(
        &check,
        json!({ "valid": true, "files": [file] }).to_string(),
    )
    .unwrap();
    let renames = [&current, &rotated, &created, &current]
        .map(|path| path.to_str().unwrap())
        .join("\n");

    let output = purge_run::run_log_purge(
        &logs,
        &request,
        &temp.path().join("report.json"),
        &[],
        &[
            ("LANCACHE_LOG_CHECK", check.as_os_str()),
            ("LANCACHE_LOG_RESULT", result.as_os_str()),
            ("LD_PRELOAD", shim.as_os_str()),
            ("LANCACHE_TEST_RENAME_AFTER_REPLACE", current.as_os_str()),
            ("LANCACHE_TEST_RENAMES", renames.as_ref()),
        ],
    );
    let told = String::from_utf8_lossy(&output.stderr);
    let rewritten = fs::read_to_string(&rotated).unwrap();
    assert_eq!(
        rewritten, kept,
        "the log was not replaced and then rotated: {told}"
    );
    assert_eq!(fs::read_to_string(&current).unwrap(), "", "{told}");

    // The line nginx writes into the old file after that.
    let old = format!("{before}{late}");
    let every_request = format!("{kept}{late}");
    let mut written = Vec::new();
    for entry in fs::read_dir(&shared).unwrap() {
        let path = entry.unwrap().path();
        if path != check {
            written.push(fs::read_to_string(path).unwrap());
        }
    }
    // Whatever the file and the number are called, one object names the log and says how much of it was read.
    let leads_to_every_request = written
        .iter()
        .flat_map(|text| text.lines().chain([text.as_str()]))
        .filter_map(|text| serde_json::from_str::<Value>(text).ok())
        .any(|value| {
            objects(&value).into_iter().any(|object| {
                let fields: Vec<&Value> = object.as_object().unwrap().values().collect();
                fields
                    .iter()
                    .any(|field| field.as_str() == current.to_str())
                    && fields
                        .iter()
                        .filter_map(|field| field.as_u64())
                        .filter_map(|read| old.get(read as usize..))
                        .any(|rest| format!("{rewritten}{rest}") == every_request)
            })
        });
    assert!(
        leads_to_every_request,
        "nothing says how far the replaced log was read, so the requests nginx wrote into it after that are lost; \
         the program told the host only: {}",
        written.join("; ")
    );
}
