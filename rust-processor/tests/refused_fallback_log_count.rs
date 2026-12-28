// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! The bare-metal catch-all log (`fallback-access.log`) belongs to no service and is never imported.
//! When the app may not open it, both counts of `log_service_manager` still end as completed with the
//! services' own lines, and `count-lines` names no unreadable log, since that name stops the first import.

#[cfg(target_os = "linux")]
mod deny_open;
#[cfg(target_os = "linux")]
mod log_manager_run;
#[cfg(target_os = "linux")]
mod program_events;

#[cfg(target_os = "linux")]
#[test]
fn counts_go_on_while_the_fallback_log_is_refused() {
    use std::ffi::OsStr;
    use std::fs;
    use std::process::Command;

    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    fs::write(logs.join("steam-access.log"), "one line\n".repeat(2)).unwrap();
    let refused = logs.join("fallback-access.log");
    fs::write(&refused, "one line\n".repeat(3)).unwrap();

    let environment: [(&str, &OsStr); 2] = [
        ("LD_PRELOAD", shim.as_os_str()),
        ("LANCACHE_TEST_DENY_PATH", refused.as_os_str()),
    ];
    let (services_output, services) = log_manager_run::run_log_manager(
        &["count".as_ref(), logs.as_os_str()],
        &temp.path().join("count.json"),
        &environment,
    );
    let lines_output = Command::new(env!("CARGO_BIN_EXE_log_service_manager"))
        .arg("count-lines")
        .arg(&logs)
        .arg("--progress")
        .envs(environment)
        .output()
        .unwrap();
    let lines = program_events::last_event(&lines_output);

    let mut wrong = Vec::new();
    for (count, exit, status, steam_lines, unreadable_logs) in [
        (
            "count",
            services_output.status,
            &services["status"],
            &services["service_counts"]["steam"],
            &services["unreadable_sources"],
        ),
        (
            "count-lines",
            lines_output.status,
            &lines["status"],
            &lines["context"]["sourceLineCounts"]["steam-access.log"],
            &lines["context"]["unreadableSources"],
        ),
    ] {
        let unreadable = unreadable_logs
            .as_array()
            .map_or(0, |sources| sources.len());
        if !exit.success() || status != "completed" || steam_lines != 2 || unreadable != 0 {
            wrong.push(format!(
                "{count}: exit {exit}, status {status}, steam lines {steam_lines}, unreadable logs {unreadable_logs}"
            ));
        }
    }

    assert!(
        wrong.is_empty(),
        "a catch-all log the app may not open stopped the services' counts:\n{}",
        wrong.join("\n")
    );
}
