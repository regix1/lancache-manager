//! While the app may not open one log, a purge still rewrites the others, counts the refused one as a
//! permission error and reports a finished publication: the host keeps the removal and warns that some log
//! lines stay. A publication reported as failed makes the host fail the whole removal.
#![cfg(target_os = "linux")]

mod deny_open;
mod purge_run;

use std::fs;
use std::path::Path;

use lancache_processor::log_purge;
use serde_json::{json, Value};

fn read_json(path: &Path) -> Value {
    serde_json::from_str(&fs::read_to_string(path).unwrap()).unwrap()
}

#[test]
fn a_purge_reports_success_while_one_log_is_refused() {
    let library = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(library.path());
    let line = |depot: u32| {
        format!(
            "[steam] 10.0.2.9 / - - - [03/Jan/2026:12:00:00 +0000] \"GET /depot/{depot}/chunk/a HTTP/1.1\" 200 64 \"-\" \"Valve/Steam HTTP Client 1.0\" \"MISS\" \"lancache.steamcontent.com\" \"-\"\n"
        )
    };

    let mut wrong = Vec::new();
    for (refused, readable) in [
        ("access.log.1", "access.log"),
        ("access.log", "access.log.1"),
    ] {
        let temp = tempfile::tempdir().unwrap();
        let logs = temp.path().join("logs");
        fs::create_dir_all(&logs).unwrap();
        let mut files = Vec::new();
        for name in [refused, readable] {
            let log = logs.join(name);
            fs::write(&log, format!("{}{}", line(1), line(2))).unwrap();
            files.push(json!({
                "targetPath": log,
                "originalIdentity": log_purge::file_identity(&log).unwrap(),
            }));
        }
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

        let output = purge_run::run_log_purge(
            &logs,
            &request,
            &report,
            &[],
            &[
                ("LANCACHE_LOG_CHECK", check.as_os_str()),
                ("LANCACHE_LOG_RESULT", result.as_os_str()),
                ("LD_PRELOAD", shim.as_os_str()),
                ("LANCACHE_TEST_DENY_PATH", logs.join(refused).as_os_str()),
            ],
        );

        assert!(
            output.status.success(),
            "{}",
            String::from_utf8_lossy(&output.stderr)
        );
        assert_eq!(read_json(&report)["permission_errors"], 1);
        assert_eq!(fs::read_to_string(logs.join(readable)).unwrap(), line(2));
        let published = read_json(&result);
        if published["success"] != true {
            wrong.push(format!("{refused} refused: {published}"));
        }
    }

    assert!(
        wrong.is_empty(),
        "a purge that could not open one log reported its publication as failed, which fails the removal:\n{}",
        wrong.join("\n")
    );
}
