//! `log_service_manager count` with a current log file the app may not open must not end as a finished
//! count that leaves the file out, and must count it once it can be opened.

#[cfg(target_os = "linux")]
mod deny_open;

#[cfg(target_os = "linux")]
#[test]
fn service_count_fails_while_a_current_log_is_refused_and_counts_it_afterwards() {
    use std::fs;
    use std::path::Path;
    use std::process::{Command, Output};

    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let run_count = |logs: &Path, progress: &Path, refused: Option<&Path>| {
        let mut command = Command::new(env!("CARGO_BIN_EXE_log_service_manager"));
        command.arg("count").arg(logs).arg(progress);
        if let Some(refused) = refused {
            command.env("LD_PRELOAD", &shim);
            command.env("LANCACHE_TEST_DENY_PATH", refused);
        }
        let output: Output = command.output().unwrap();
        let written: serde_json::Value =
            serde_json::from_str(&fs::read_to_string(progress).unwrap()).unwrap();
        (output.status.success(), written)
    };

    let mut wrong = Vec::new();
    for (current, line, readable) in [
        ("access.log", "[steam] one line\n", None),
        (
            "steam-access.log",
            "one line\n",
            Some("blizzard-access.log"),
        ),
    ] {
        let logs = temp.path().join(format!("logs-{current}"));
        fs::create_dir_all(&logs).unwrap();
        let refused = logs.join(current);
        fs::write(&refused, line.repeat(2)).unwrap();
        // A damaged rotation is still left out of a count that goes on.
        fs::write(logs.join(format!("{current}.1.gz")), b"not valid gzip").unwrap();
        if let Some(readable) = readable {
            fs::write(logs.join(readable), b"one\n").unwrap();
        }
        let progress = temp.path().join(format!("{current}.json"));

        let (succeeded, written) = run_count(&logs, &progress, Some(&refused));
        if succeeded && written["status"] == "completed" {
            wrong.push(format!(
                "{current} refused: the count ended as completed with the services {}",
                written["service_counts"]
            ));
        }

        // The rights are corrected, which leaves the log's own time as it was.
        let (succeeded, written) = run_count(&logs, &progress, None);
        if !succeeded || written["service_counts"]["steam"] != 2 {
            wrong.push(format!(
                "{current} readable again: success {succeeded}, services {} instead of steam 2",
                written["service_counts"]
            ));
        }
    }

    assert!(
        wrong.is_empty(),
        "a log the app may not open was counted as empty:\n{}",
        wrong.join("\n")
    );
}
