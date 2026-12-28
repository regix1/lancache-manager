// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! `log_service_manager count-lines` must distinguish an unreadable current log file from a
//! readable empty file and from a readable current file that has an unreadable rotated member.

#[cfg(target_os = "linux")]
mod deny_open;
#[cfg(target_os = "linux")]
mod program_events;

#[cfg(target_os = "linux")]
mod linux {
    use std::fs;
    use std::path::Path;
    use std::process::{Command, Output};

    use super::deny_open::compile_open_deny_shim;
    use super::program_events::last_event;
    use flate2::write::GzEncoder;
    use flate2::Compression;
    use std::io::Write;

    const IGNORED_KEYS: &[&str] = &[
        "message",
        "linesProcessed",
        "linesRemoved",
        "filesProcessed",
        "bytesDeleted",
        "serviceCounts",
        "sourceLineCounts",
        "sourceLinesSince",
        "fileLineCounts",
        "staleReadRecords",
        "filesWithErrors",
        "datasourceName",
    ];

    /// The output of a count and the last event it printed.
    fn run_count(
        logs: &Path,
        shim: Option<&Path>,
        deny_path: Option<&Path>,
    ) -> (Output, serde_json::Value) {
        let mut command = Command::new(env!("CARGO_BIN_EXE_log_service_manager"));
        command.arg("count-lines").arg(logs).arg("--progress");
        if let (Some(library), Some(target)) = (shim, deny_path) {
            command.env("LD_PRELOAD", library);
            command.env("LANCACHE_TEST_DENY_PATH", target);
        }
        let output = command.output().unwrap();
        let answer = last_event(&output);
        (output, answer)
    }

    fn extra_fields_naming_stem(answer: &serde_json::Value, stem: &str) -> Vec<String> {
        answer["context"]
            .as_object()
            .unwrap()
            .iter()
            .filter(|(key, _)| !IGNORED_KEYS.contains(&key.as_str()))
            .filter(|(_, value)| value.to_string().contains(stem))
            .map(|(key, value)| format!("{key}={value}"))
            .collect()
    }

    #[test]
    fn count_lines_distinguishes_unreadable_current_file_from_rotated_error_and_empty() {
        let temp = tempfile::tempdir().unwrap();
        let shim = compile_open_deny_shim(temp.path());

        let unreadable_logs = temp.path().join("unreadable");
        fs::create_dir_all(&unreadable_logs).unwrap();
        let unreadable_current = unreadable_logs.join("access.log");
        fs::write(&unreadable_current, b"one\ntwo\n").unwrap();

        let bad_rotation_logs = temp.path().join("bad_rotation");
        fs::create_dir_all(&bad_rotation_logs).unwrap();
        fs::write(bad_rotation_logs.join("access.log"), b"one\ntwo\n").unwrap();
        fs::write(bad_rotation_logs.join("access.log.1.gz"), b"not valid gzip").unwrap();

        let empty_logs = temp.path().join("empty");
        fs::create_dir_all(&empty_logs).unwrap();
        fs::write(empty_logs.join("access.log"), b"").unwrap();

        // Also confirm a valid compressed rotation reads cleanly in this environment.
        let valid_logs = temp.path().join("valid");
        fs::create_dir_all(&valid_logs).unwrap();
        fs::write(valid_logs.join("access.log"), b"three\n").unwrap();
        let mut encoder = GzEncoder::new(Vec::new(), Compression::default());
        encoder.write_all(b"one\ntwo\n").unwrap();
        fs::write(
            valid_logs.join("access.log.1.gz"),
            encoder.finish().unwrap(),
        )
        .unwrap();

        let (unreadable_out, unreadable) =
            run_count(&unreadable_logs, Some(&shim), Some(&unreadable_current));
        let (bad_rot_out, bad_rot) = run_count(&bad_rotation_logs, None, None);
        let (empty_out, empty) = run_count(&empty_logs, None, None);
        let (valid_out, valid) = run_count(&valid_logs, None, None);

        assert!(
            valid_out.status.success(),
            "{}",
            String::from_utf8_lossy(&valid_out.stderr)
        );
        assert_eq!(
            valid["context"]["sourceLineCounts"]["access.log"], 3,
            "{valid}"
        );

        assert!(
            empty_out.status.success(),
            "{}",
            String::from_utf8_lossy(&empty_out.stderr)
        );
        assert_eq!(empty["status"], "completed");
        assert!(extra_fields_naming_stem(&empty, "access.log").is_empty());

        assert!(
            bad_rot_out.status.success(),
            "{}",
            String::from_utf8_lossy(&bad_rot_out.stderr)
        );
        assert_eq!(bad_rot["status"], "completed");
        assert_eq!(bad_rot["context"]["sourceLineCounts"]["access.log"], 2);
        assert_eq!(bad_rot["context"]["filesWithErrors"], 1);
        assert!(
            extra_fields_naming_stem(&bad_rot, "access.log").is_empty(),
            "a readable current file with a damaged rotation must not be marked unreadable: {bad_rot}"
        );

        let unreadable_failed =
            !unreadable_out.status.success() || unreadable["status"] != "completed";
        let unreadable_marked = extra_fields_naming_stem(&unreadable, "access.log");

        assert!(
            unreadable_failed || !unreadable_marked.is_empty(),
            "unreadable current access.log exited {} with {unreadable}, indistinguishable from a readable 0-line log or a damaged rotation",
            unreadable_out.status
        );
    }
}
