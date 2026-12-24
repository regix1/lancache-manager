//! The bare-metal catch-all log (`fallback-access.log`) belongs to no service and is never imported.
//! When the app may not open it, both counts of `log_service_manager` still end as completed with the
//! services' own lines, and `count-lines` names no unreadable log, since that name stops the first import.

#[cfg(target_os = "linux")]
mod deny_open;

#[cfg(target_os = "linux")]
#[test]
fn counts_go_on_while_the_fallback_log_is_refused() {
    use std::fs;
    use std::process::{Command, Output};

    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    fs::write(logs.join("steam-access.log"), "one line\n".repeat(2)).unwrap();
    let refused = logs.join("fallback-access.log");
    fs::write(&refused, "one line\n".repeat(3)).unwrap();

    let mut wrong = Vec::new();
    for (count, counts_field, steam_key) in [
        ("count", "service_counts", "steam"),
        ("count-lines", "source_line_counts", "steam-access.log"),
    ] {
        let progress = temp.path().join(format!("{count}.json"));
        let output: Output = Command::new(env!("CARGO_BIN_EXE_log_service_manager"))
            .arg(count)
            .arg(&logs)
            .arg(&progress)
            .env("LD_PRELOAD", &shim)
            .env("LANCACHE_TEST_DENY_PATH", &refused)
            .output()
            .unwrap();
        let written: serde_json::Value =
            serde_json::from_str(&fs::read_to_string(&progress).unwrap()).unwrap();
        let unreadable = written["unreadable_sources"]
            .as_array()
            .map_or(0, |sources| sources.len());
        if !output.status.success()
            || written["status"] != "completed"
            || written[counts_field][steam_key] != 2
            || unreadable != 0
        {
            wrong.push(format!(
                "{count}: exit {}, status {}, steam lines {}, unreadable logs {}",
                output.status,
                written["status"],
                written[counts_field][steam_key],
                written["unreadable_sources"]
            ));
        }
    }

    assert!(
        wrong.is_empty(),
        "a catch-all log the app may not open stopped the services' counts:\n{}",
        wrong.join("\n")
    );
}
