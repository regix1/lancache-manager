//! `log_service_manager count-lines` must distinguish an unreadable current log file from a
//! readable empty file and from a readable current file that has an unreadable rotated member.

#[cfg(target_os = "linux")]
mod deny_open;

#[cfg(target_os = "linux")]
mod linux {
    use std::fs;
    use std::path::Path;
    use std::process::{Command, Output};

    use super::deny_open::compile_open_deny_shim;
    use flate2::write::GzEncoder;
    use flate2::Compression;
    use std::io::Write;

    const IGNORED_KEYS: &[&str] = &[
        "is_processing",
        "percent_complete",
        "status",
        "message",
        "lines_processed",
        "lines_removed",
        "files_processed",
        "bytes_deleted",
        "service_counts",
        "source_line_counts",
        "source_lines_since",
        "file_line_counts",
        "stale_read_records",
        "fallback_lines",
        "files_with_errors",
        "lines_removed_by_stem",
        "lines_removed_before_position_by_stem",
        "datasource_name",
        "stage_key",
        "timestamp",
    ];

    fn run_count(
        logs: &Path,
        progress: &Path,
        shim: Option<&Path>,
        deny_path: Option<&Path>,
    ) -> (Output, Option<serde_json::Value>) {
        let mut command = Command::new(env!("CARGO_BIN_EXE_log_service_manager"));
        command.arg("count-lines").arg(logs).arg(progress);
        if let (Some(library), Some(target)) = (shim, deny_path) {
            command.env("LD_PRELOAD", library);
            command.env("LANCACHE_TEST_DENY_PATH", target);
        }
        let output = command.output().unwrap();
        let parsed = fs::read_to_string(progress)
            .ok()
            .and_then(|text| serde_json::from_str(&text).ok());
        (output, parsed)
    }

    fn extra_fields_naming_stem(progress: &serde_json::Value, stem: &str) -> Vec<String> {
        let Some(object) = progress.as_object() else {
            return Vec::new();
        };
        object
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
        let unreadable_progress_path = temp.path().join("unreadable.json");

        let bad_rotation_logs = temp.path().join("bad_rotation");
        fs::create_dir_all(&bad_rotation_logs).unwrap();
        fs::write(bad_rotation_logs.join("access.log"), b"one\ntwo\n").unwrap();
        fs::write(bad_rotation_logs.join("access.log.1.gz"), b"not valid gzip").unwrap();
        let bad_rotation_progress_path = temp.path().join("bad_rotation.json");

        let empty_logs = temp.path().join("empty");
        fs::create_dir_all(&empty_logs).unwrap();
        fs::write(empty_logs.join("access.log"), b"").unwrap();
        let empty_progress_path = temp.path().join("empty.json");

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
        let valid_progress_path = temp.path().join("valid.json");

        let (unreadable_out, unreadable_json) = run_count(
            &unreadable_logs,
            &unreadable_progress_path,
            Some(&shim),
            Some(&unreadable_current),
        );
        let (bad_rot_out, bad_rot_json) =
            run_count(&bad_rotation_logs, &bad_rotation_progress_path, None, None);
        let (empty_out, empty_json) = run_count(&empty_logs, &empty_progress_path, None, None);
        let (valid_out, valid_json) = run_count(&valid_logs, &valid_progress_path, None, None);

        assert!(
            valid_out.status.success(),
            "{}",
            String::from_utf8_lossy(&valid_out.stderr)
        );
        assert_eq!(
            valid_json.as_ref().unwrap()["source_line_counts"]["access.log"],
            3
        );

        assert!(
            empty_out.status.success(),
            "{}",
            String::from_utf8_lossy(&empty_out.stderr)
        );
        assert_eq!(empty_json.as_ref().unwrap()["status"], "completed");
        assert!(extra_fields_naming_stem(empty_json.as_ref().unwrap(), "access.log").is_empty());

        assert!(
            bad_rot_out.status.success(),
            "{}",
            String::from_utf8_lossy(&bad_rot_out.stderr)
        );
        let bad_rot = bad_rot_json.as_ref().unwrap();
        assert_eq!(bad_rot["status"], "completed");
        assert_eq!(bad_rot["source_line_counts"]["access.log"], 2);
        assert_eq!(bad_rot["files_with_errors"], 1);
        assert!(
            extra_fields_naming_stem(bad_rot, "access.log").is_empty(),
            "a readable current file with a damaged rotation must not be marked unreadable: {bad_rot}"
        );

        let unreadable_failed = !unreadable_out.status.success()
            || unreadable_json
                .as_ref()
                .is_some_and(|json| json["status"] != "completed");
        let unreadable_marked = unreadable_json
            .as_ref()
            .map(|json| extra_fields_naming_stem(json, "access.log"))
            .unwrap_or_default();

        assert!(
            unreadable_failed || !unreadable_marked.is_empty(),
            "unreadable current access.log exited {} with progress {}, indistinguishable from a readable 0-line log or a damaged rotation",
            unreadable_out.status,
            unreadable_json
                .as_ref()
                .map(|v| v.to_string())
                .unwrap_or_else(|| "<missing>".to_string())
        );
    }
}
