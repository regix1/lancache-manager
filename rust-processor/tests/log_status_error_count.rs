// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! The first start of a new install counts the lines that are already in the logs, so that only later
//! lines are imported. A log whose status cannot be read, in a folder that still lists it, must not be
//! left out of `log_service_manager count-lines` as if it were not there: the start position would miss
//! its lines, and they would be imported as new ones once the file answers again.

#[cfg(target_os = "linux")]
mod deny_open;
#[cfg(target_os = "linux")]
mod program_events;

#[cfg(target_os = "linux")]
#[test]
fn line_count_does_not_leave_out_a_log_whose_status_cannot_be_read() {
    use std::fs;
    use std::path::Path;
    use std::process::Command;

    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let count = |logs: &Path, failing: Option<&Path>| {
        let mut command = Command::new(env!("CARGO_BIN_EXE_log_service_manager"));
        command
            .arg("count-lines")
            .arg(logs)
            .arg("--progress")
            .env("LD_PRELOAD", &shim);
        if let Some(path) = failing {
            command.env("LANCACHE_TEST_STATUS_ERROR_PATH", path);
        }
        let output = command.output().unwrap();
        (output.status.success(), program_events::last_event(&output))
    };

    let mut wrong = Vec::new();
    // The log files with their line counts; the status of the first one cannot be read.
    for (name, files) in [
        ("only-log", &[("access.log", 3)][..]),
        (
            "one-service-of-two",
            &[("steam-access.log", 3), ("blizzard-access.log", 2)],
        ),
        ("only-log-in-http", &[("http/steam-access.log", 3)]),
        (
            "current-beside-rotated",
            &[("access.log", 3), ("access.log.1", 2)],
        ),
        (
            "rotated-beside-current",
            &[("access.log.1", 3), ("access.log", 2)],
        ),
    ] {
        let logs = temp.path().join(name);
        fs::create_dir_all(logs.join("http")).unwrap();
        for (file, lines) in files {
            fs::write(logs.join(file), "one line\n".repeat(*lines)).unwrap();
        }
        let all_lines = files.iter().map(|(_, lines)| *lines).sum::<usize>();
        let failing = files[0].0;

        let (_, answered) = count(&logs, None);
        assert_eq!(
            answered["context"]["linesProcessed"], all_lines,
            "{name}: the logs were not counted while every file answers, so the test proves nothing: {answered}"
        );

        let (succeeded, refused) = count(&logs, Some(&logs.join(failing)));
        let counted_whole = refused["context"]["linesProcessed"] == all_lines;
        let names_unreadable = refused["context"]["unreadableSources"]
            .as_array()
            .is_some_and(|sources| !sources.is_empty());
        // A rotated log that cannot be read is reported as a file with an error, and the count goes on.
        let reports_rotated =
            failing.ends_with(".1") && refused["context"]["filesWithErrors"].as_u64() == Some(1);
        if succeeded
            && refused["status"] == "completed"
            && !counted_whole
            && !names_unreadable
            && !reports_rotated
        {
            wrong.push(format!(
                "{name}: completed with {} of {all_lines} lines and no word about {failing}",
                refused["context"]["linesProcessed"]
            ));
        }
    }

    assert!(
        wrong.is_empty(),
        "a log whose status could not be read was counted as no log:\n{}",
        wrong.join("\n")
    );
}
