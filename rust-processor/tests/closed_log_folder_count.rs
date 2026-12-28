// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! `log_service_manager count-lines` for a user who may not enter a folder on the way to the logs must
//! not answer the finished 0-line count it gives for a log folder that does not exist.

#[cfg(target_os = "linux")]
mod program_events;

#[cfg(target_os = "linux")]
#[test]
fn line_count_tells_a_closed_log_folder_from_a_missing_one() {
    use std::fs;
    use std::os::unix::fs::{MetadataExt, PermissionsExt};
    use std::os::unix::process::CommandExt;
    use std::path::Path;
    use std::process::Command;

    const NOBODY: u32 = 65534;

    let temp = tempfile::tempdir().unwrap();
    let set_mode = |path: &Path, mode: u32| {
        fs::set_permissions(path, fs::Permissions::from_mode(mode)).unwrap();
    };
    set_mode(temp.path(), 0o777);
    let run_as_root = fs::metadata("/proc/self").unwrap().uid() == 0;
    // Counts as a user the closed folder refuses: root enters every folder, so root hands over to nobody.
    let count = |logs: &Path| {
        let mut command = Command::new(env!("CARGO_BIN_EXE_log_service_manager"));
        command.arg("count-lines").arg(logs).arg("--progress");
        if run_as_root {
            command.uid(NOBODY).gid(NOBODY);
        }
        let output = command.output().unwrap();
        (output.status.success(), program_events::last_event(&output))
    };

    let mut wrong = Vec::new();
    // The closed folder, the folder with the log files, the folder the app is given and the closed mode.
    for (name, closed, files, given, mode) in [
        ("list-only-root", "", "http", "", 0o444),
        ("parent", "closed", "closed/logs", "closed/logs", 0o000),
        (
            "grandparent",
            "closed",
            "closed/inner/logs",
            "closed/inner/logs",
            0o000,
        ),
    ] {
        let root = temp.path().join(name);
        let files = root.join(files);
        fs::create_dir_all(&files).unwrap();
        fs::write(files.join("steam-access.log"), b"one\ntwo\nthree\n").unwrap();
        let closed = root.join(closed);
        let given = root.join(given);

        set_mode(&closed, mode);
        let (succeeded, refused) = count(&given);
        set_mode(&closed, 0o755);
        let (_, open) = count(&given);

        assert_eq!(
            open["context"]["linesProcessed"], 3,
            "{name}: the open folder was not counted, so the test proves nothing: {open}"
        );
        let names_unreadable = refused["context"]["unreadableSources"]
            .as_array()
            .is_some_and(|sources| !sources.is_empty());
        if succeeded && refused["status"] == "completed" && !names_unreadable {
            wrong.push(format!(
                "{name}: completed with {} lines and no unreadable source",
                refused["context"]["linesProcessed"]
            ));
        }
    }

    let (succeeded, missing) = count(&temp.path().join("missing/logs"));
    assert!(
        succeeded && missing["status"] == "completed",
        "a log folder that does not exist ended as {missing}"
    );
    assert!(
        wrong.is_empty(),
        "a closed log folder was counted as no log folder:\n{}",
        wrong.join("\n")
    );
}
