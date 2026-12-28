// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! Only the line count refuses to go on while the status of one log cannot be read, because the host saves
//! that count as a position. The service count goes on with the logs that answer and names the one left out.
//! The removal of another service's log and the purge of log entries go on too. The catch-all log and a log
//! that is gone stop no line count either.
#![cfg(target_os = "linux")]

mod deny_open;
mod program_events;

use std::fs;
use std::path::Path;
use std::process::{Command, Output};

use serde_json::{json, Value};

/// Runs the program while the status of `failing` cannot be read.
fn run(program: &str, arguments: &[&Path], shim: &Path, failing: &Path) -> Output {
    let output = Command::new(program)
        .args(arguments)
        .env("LD_PRELOAD", shim)
        .env("LANCACHE_TEST_STATUS_ERROR_PATH", failing)
        .output()
        .unwrap();
    assert!(
        output.status.success(),
        "{arguments:?}: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    output
}

fn read_json(path: &Path) -> Value {
    serde_json::from_str(&fs::read_to_string(path).unwrap()).unwrap()
}

#[test]
fn other_services_are_counted_and_removed_while_the_status_of_one_log_cannot_be_read() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let steam = logs.join("steam-access.log");
    let failing = logs.join("blizzard-access.log");
    fs::write(&steam, "one line\n".repeat(3)).unwrap();
    fs::write(&failing, "one line\n".repeat(2)).unwrap();
    let program = env!("CARGO_BIN_EXE_log_service_manager");

    let counts = temp.path().join("count.json");
    run(
        program,
        &[Path::new("count"), &logs, &counts],
        &shim,
        &failing,
    );
    let counted = read_json(&counts);
    assert_eq!(counted["service_counts"]["steam"], 3, "{counted}");
    assert_eq!(
        counted["unreadable_sources"],
        json!(["blizzard-access.log"]),
        "{counted}"
    );

    let removal = temp.path().join("remove.json");
    run(
        program,
        &[Path::new("remove"), &logs, Path::new("steam"), &removal],
        &shim,
        &failing,
    );
    let removed = read_json(&removal);
    assert_eq!(removed["status"], "completed", "{removed}");
    assert_eq!(removed["lines_removed"], 3, "{removed}");
    assert!(!steam.exists());
    assert!(failing.exists());
}

#[test]
fn a_purge_goes_on_while_the_status_of_one_log_cannot_be_read() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let line = |depot: u32| {
        format!(
            "[steam] 10.0.2.9 / - - - [03/Jan/2026:12:00:00 +0000] \"GET /depot/{depot}/chunk/a HTTP/1.1\" 200 64 \"-\" \"Valve/Steam HTTP Client 1.0\" \"MISS\" \"lancache.steamcontent.com\" \"-\"\n"
        )
    };
    let failing = logs.join("access.log.1");
    let readable = logs.join("access.log");
    for log in [&failing, &readable] {
        fs::write(log, format!("{}{}", line(1), line(2))).unwrap();
    }
    let request = temp.path().join("request.json");
    fs::write(
        &request,
        json!({ "urls": [], "depot_ids": [1] }).to_string(),
    )
    .unwrap();
    let report = temp.path().join("report.json");

    run(
        env!("CARGO_BIN_EXE_cache_purge_log_entries"),
        &[&logs, &request, &report],
        &shim,
        &failing,
    );
    let purged = read_json(&report);

    assert_eq!(purged["lines_removed"], 1, "{purged}");
    assert_eq!(fs::read_to_string(&readable).unwrap(), line(2));
}

#[test]
fn a_line_count_goes_on_without_the_fallback_log_and_without_a_log_that_is_gone() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    fs::write(logs.join("steam-access.log"), "one line\n".repeat(3)).unwrap();
    let failing = logs.join("fallback-access.log");
    fs::write(&failing, "one line\n").unwrap();
    // Listed by its folder, and not there when it is asked: a log that logrotate removes in between.
    std::os::unix::fs::symlink(temp.path().join("gone"), logs.join("steam-access.log.1")).unwrap();

    let output = run(
        env!("CARGO_BIN_EXE_log_service_manager"),
        &[Path::new("count-lines"), &logs, Path::new("--progress")],
        &shim,
        &failing,
    );

    let counted = program_events::last_event(&output);
    assert_eq!(counted["status"], "completed", "{counted}");
    assert_eq!(
        counted["context"]["sourceLineCounts"]["steam-access.log"], 3,
        "{counted}"
    );
}
