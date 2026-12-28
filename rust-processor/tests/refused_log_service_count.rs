// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! `log_service_manager count` goes on without a log the app may not look at or open and names it, so the
//! person knows which file is missing from the numbers. It fails when nothing else could be counted. A count
//! is used again only when it read every log and no log changed since it began.
#![cfg(target_os = "linux")]

mod deny_open;
mod log_manager_run;

use std::fs;
use std::io::Write;
use std::path::Path;
use std::process::{Command, Stdio};
use std::time::{Duration, Instant};

use flate2::write::GzEncoder;
use flate2::Compression;
use serde_json::{json, Value};

use deny_open::compile_open_deny_shim;

/// The two ways a log is refused: its open and its status.
const FAILURES: [&str; 2] = ["LANCACHE_TEST_DENY_PATH", "LANCACHE_TEST_STATUS_ERROR_PATH"];

/// Counts the services of `logs`, with one log refused when `failure` names it.
fn run_count(
    logs: &Path,
    progress: &Path,
    shim: &Path,
    failure: Option<(&str, &Path)>,
) -> (bool, Value) {
    let mut environment = Vec::new();
    if let Some((variable, refused)) = failure {
        environment.extend([
            ("LD_PRELOAD", shim.as_os_str()),
            (variable, refused.as_os_str()),
        ]);
    }
    let (output, written) = log_manager_run::run_log_manager(
        &["count".as_ref(), logs.as_os_str()],
        progress,
        &environment,
    );
    (output.status.success(), written)
}

#[test]
fn service_count_names_a_refused_log_and_counts_it_once_it_can_be_read() {
    let temp = tempfile::tempdir().unwrap();
    let shim = compile_open_deny_shim(temp.path());

    let mut wrong = Vec::new();
    for failure in FAILURES {
        for (series, refused, steam_left) in [
            ("steam-access.log", "steam-access.log", 3),
            ("steam-access.log", "steam-access.log.1", 2),
            ("access.log", "access.log", 3),
            ("access.log", "access.log.1", 2),
        ] {
            let case = format!("{failure} {refused}");
            let logs = temp.path().join(&case);
            fs::create_dir_all(&logs).unwrap();
            fs::write(logs.join(series), "[steam] one\n".repeat(2)).unwrap();
            fs::write(logs.join(format!("{series}.1")), "[steam] one\n".repeat(3)).unwrap();
            fs::write(logs.join("blizzard-access.log"), "one\n").unwrap();
            let progress = temp.path().join(format!("{case}.json"));

            let (succeeded, written) = run_count(
                &logs,
                &progress,
                &shim,
                Some((failure, &logs.join(refused))),
            );
            if !succeeded
                || written["status"] != "completed"
                || written["service_counts"] != json!({ "steam": steam_left, "blizzard": 1 })
                || written["unreadable_sources"] != json!([refused])
            {
                wrong.push(format!("{case}: success {succeeded}, progress {written}"));
            }

            // The rights are corrected, which leaves the log's own time as it was.
            let (succeeded, written) = run_count(&logs, &progress, &shim, None);
            if !succeeded
                || written["service_counts"] != json!({ "steam": 5, "blizzard": 1 })
                || !written["unreadable_sources"].is_null()
            {
                wrong.push(format!(
                    "{case}, readable again: success {succeeded}, progress {written}"
                ));
            }
        }
    }

    assert!(wrong.is_empty(), "{}", wrong.join("\n"));
}

#[test]
fn a_count_that_could_read_no_log_fails_and_one_that_read_an_empty_log_does_not() {
    let temp = tempfile::tempdir().unwrap();
    let shim = compile_open_deny_shim(temp.path());

    let mut wrong = Vec::new();
    for failure in FAILURES {
        for (beside, content, ends) in [
            ("access.log.1.gz", "not valid gzip", "error"),
            ("fallback-access.log", "one\n", "error"),
            ("blizzard-access.log", "", "completed"),
        ] {
            let case = format!("{failure} beside {beside}");
            let logs = temp.path().join(&case);
            fs::create_dir_all(&logs).unwrap();
            let refused = logs.join("access.log");
            fs::write(&refused, "[steam] one\n").unwrap();
            fs::write(logs.join(beside), content).unwrap();
            let progress = temp.path().join(format!("{case}.json"));

            let (_, written) = run_count(&logs, &progress, &shim, Some((failure, &refused)));
            if written["status"] != ends {
                wrong.push(format!("{case}: ended as {written} instead of {ends}"));
            }

            let (_, written) = run_count(&logs, &progress, &shim, None);
            if written["service_counts"]["steam"] != 1 {
                wrong.push(format!("{case}, readable again: {written}"));
            }
        }
    }

    assert!(wrong.is_empty(), "{}", wrong.join("\n"));
}

#[test]
fn a_line_written_after_its_log_was_counted_is_in_the_next_count() {
    let temp = tempfile::tempdir().unwrap();
    let shim = compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let counted_first = logs.join("blizzard-access.log");
    fs::write(&counted_first, "one\n").unwrap();
    // Takes over a second to count, so the line below is written while the count still runs.
    let mut slow = GzEncoder::new(
        fs::File::create(logs.join("steam-access.log.1.gz")).unwrap(),
        Compression::fast(),
    );
    for _ in 0..400 {
        slow.write_all(&[b'\n'; 100_000]).unwrap();
    }
    slow.finish().unwrap();
    let waiting = temp.path().join("waiting");
    let reached = temp.path().join("reached");
    fs::write(&waiting, "").unwrap();
    let progress = temp.path().join("progress.json");

    let mut count = Command::new(env!("CARGO_BIN_EXE_log_service_manager"))
        .arg("count")
        .arg(&logs)
        .arg(&progress)
        .env("LD_PRELOAD", &shim)
        .env("LANCACHE_TEST_RENAME_AFTER_READ", &counted_first)
        .env(
            "LANCACHE_TEST_RENAMES",
            format!("{}\n{}", waiting.display(), reached.display()),
        )
        .stderr(Stdio::null())
        .spawn()
        .unwrap();
    let started = Instant::now();
    while !reached.exists() {
        assert!(
            started.elapsed() < Duration::from_secs(60),
            "the first log was never read to its end"
        );
        std::thread::sleep(Duration::from_millis(1));
    }
    fs::File::options()
        .append(true)
        .open(&counted_first)
        .unwrap()
        .write_all(b"two\n")
        .unwrap();
    assert!(
        count.try_wait().unwrap().is_none(),
        "the count ended before the line was written, so the test proves nothing"
    );
    assert!(count.wait().unwrap().success());

    let (succeeded, written) = run_count(&logs, &progress, &shim, None);

    assert!(succeeded, "{written}");
    assert_eq!(written["service_counts"]["blizzard"], 2, "{written}");
}

#[test]
fn a_whole_count_is_used_again_while_no_log_changed() {
    let temp = tempfile::tempdir().unwrap();
    let shim = compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let log = logs.join("steam-access.log");
    fs::write(&log, "one\n").unwrap();
    fs::File::options()
        .write(true)
        .open(&log)
        .unwrap()
        .set_modified(std::time::SystemTime::now() - Duration::from_secs(60))
        .unwrap();
    let progress = temp.path().join("progress.json");

    let (_, first) = run_count(&logs, &progress, &shim, None);
    let (_, second) = run_count(&logs, &progress, &shim, None);

    assert_eq!(first["service_counts"]["steam"], 1, "{first}");
    assert_eq!(
        first["timestamp"], second["timestamp"],
        "the log was counted twice"
    );
}

#[test]
fn service_count_names_a_refused_link_and_counts_it_once_it_can_be_read() {
    let temp = tempfile::tempdir().unwrap();
    let shim = compile_open_deny_shim(temp.path());

    for variable in [
        "LANCACHE_TEST_STATUS_ERROR_PATH",
        "LANCACHE_TEST_STATUS_REFUSED_PATH",
    ] {
        let case = temp.path().join(format!("link_{variable}"));
        let logs = case.join("logs");
        fs::create_dir_all(&logs).unwrap();
        let target = case.join("steam.log");
        fs::write(&target, "[steam] one\n".repeat(3)).unwrap();
        let link = logs.join("steam-access.log.1");
        std::os::unix::fs::symlink(&target, &link).unwrap();
        fs::write(logs.join("steam-access.log"), "[steam] one\n".repeat(2)).unwrap();
        fs::write(logs.join("blizzard-access.log"), "one\n").unwrap();
        let progress = case.join("progress.json");

        let (succeeded, written) = run_count(&logs, &progress, &shim, Some((variable, &link)));
        assert!(succeeded, "{variable}: {written}");
        assert_eq!(written["status"], "completed", "{variable}: {written}");
        assert_eq!(
            written["service_counts"],
            json!({ "steam": 2, "blizzard": 1 }),
            "{variable}: {written}"
        );
        assert_eq!(
            written["unreadable_sources"],
            json!(["steam-access.log.1"]),
            "{variable}: {written}"
        );

        let (succeeded, written) = run_count(&logs, &progress, &shim, None);
        assert!(succeeded, "{variable}: {written}");
        assert_eq!(
            written["service_counts"],
            json!({ "steam": 5, "blizzard": 1 }),
            "{variable}: {written}"
        );
        assert!(written["unreadable_sources"].is_null(), "{variable}: {written}");
    }
}

#[test]
fn corruption_scan_handles_refused_and_broken_logs() {
    use std::os::unix::fs::symlink;
    use std::time::UNIX_EPOCH;

    let temp = tempfile::tempdir().unwrap();
    let shim = compile_open_deny_shim(temp.path());
    let miss_lines = (0..3)
        .map(|second| {
            format!(
                "[steam] 10.0.2.9 / - - - [03/Jan/2026:12:00:{second:02} +0000] \"GET /depot/424242/chunk/corrupt HTTP/1.1\" 206 1048576 \"-\" \"Test\" \"MISS\" \"cdn.test\" \"bytes=0-1048575\"\n"
            )
        })
        .collect::<String>();
    let run_scan = |case: &Path, logs: &Path, cache: &Path, env: &[(&str, &std::ffi::OsStr)]| {
        let report = case.join("report.json");
        let output = Command::new(env!("CARGO_BIN_EXE_cache_corruption"))
            .arg("detect")
            .arg(logs)
            .arg(cache)
            .arg(&report)
            .arg("--scan-started-utc")
            .arg("2026-01-04T00:00:00Z")
            .env("LD_PRELOAD", &shim)
            .env("TZ", "UTC")
            .envs(env.iter().copied())
            .output()
            .unwrap();
        (output.status.success(), String::from_utf8_lossy(&output.stderr).into_owned(), report)
    };
    let setup_cache = |case: &Path| {
        let cache = case.join("cache");
        let cached = lancache_processor::cache_utils::calculate_cache_path(
            &cache,
            "steam",
            "/depot/424242/chunk/corrupt",
            0,
            lancache_processor::cache_utils::DEFAULT_SLICE_SIZE - 1,
        );
        fs::create_dir_all(cached.parent().unwrap()).unwrap();
        fs::write(&cached, "slice").unwrap();
        fs::File::options()
            .write(true)
            .open(&cached)
            .unwrap()
            .set_modified(UNIX_EPOCH + Duration::from_secs(1_767_312_000))
            .unwrap();
        cache
    };

    // Status refused (EIO/EACCES) and open denied (EACCES), plain and symlink, beside a readable log.
    for (variable, is_link) in [
        ("LANCACHE_TEST_STATUS_ERROR_PATH", false),
        ("LANCACHE_TEST_STATUS_ERROR_PATH", true),
        ("LANCACHE_TEST_STATUS_REFUSED_PATH", false),
        ("LANCACHE_TEST_STATUS_REFUSED_PATH", true),
        ("LANCACHE_TEST_DENY_PATH", false),
        ("LANCACHE_TEST_DENY_PATH", true),
    ] {
        let case = temp.path().join(format!("warn_{variable}_{is_link}"));
        let logs = case.join("logs");
        fs::create_dir_all(&logs).unwrap();
        let cache = setup_cache(&case);
        fs::write(logs.join("access.log"), &miss_lines).unwrap();
        let extra = logs.join("access.log.1");
        if is_link {
            let target = case.join("target.log");
            fs::write(&target, "").unwrap();
            symlink(&target, &extra).unwrap();
        } else {
            fs::write(&extra, "").unwrap();
        }

        let (ok, stderr, report) = run_scan(&case, &logs, &cache, &[(variable, extra.as_os_str())]);
        assert!(ok, "{variable} link={is_link}: {stderr}");
        assert!(stderr.contains("unreadable_log_files=1"), "{variable} link={is_link}: {stderr}");
        let parsed: Value = serde_json::from_str(&fs::read_to_string(&report).unwrap()).unwrap();
        assert_eq!(parsed["total"], 1, "{variable} link={is_link}: {parsed}");
    }

    // Fallback log refusing its status is excluded from unreadable_log_files.
    {
        let case = temp.path().join("fallback_status");
        let logs = case.join("logs");
        fs::create_dir_all(&logs).unwrap();
        let cache = setup_cache(&case);
        fs::write(logs.join("access.log"), &miss_lines).unwrap();
        let fallback = logs.join("fallback-access.log");
        fs::write(&fallback, "").unwrap();

        let (ok, stderr, report) = run_scan(
            &case,
            &logs,
            &cache,
            &[("LANCACHE_TEST_STATUS_ERROR_PATH", fallback.as_os_str())],
        );
        assert!(ok, "{stderr}");
        assert!(!stderr.contains("unreadable_log_files="), "{stderr}");
        let parsed: Value = serde_json::from_str(&fs::read_to_string(&report).unwrap()).unwrap();
        assert_eq!(parsed["total"], 1, "{parsed}");
    }

    // No log could be opened, open failed for another reason, or a log broke while reading -> no report.
    for (name, variable, extra_name, extra_bytes, expected) in [
        ("all_open_denied", "LANCACHE_TEST_DENY_PATH", "access.log", b"".as_slice(), "no report was produced"),
        ("all_status_refused", "LANCACHE_TEST_STATUS_ERROR_PATH", "access.log", b"".as_slice(), "no access log files were found"),
        ("open_io_error", "LANCACHE_TEST_OPEN_ERROR_PATH", "access.log.1", b"".as_slice(), "no report was produced"),
        ("broken_archive", "", "access.log.1.gz", b"not a gzip stream".as_slice(), "no report was produced"),
    ] {
        let case = temp.path().join(name);
        let logs = case.join("logs");
        fs::create_dir_all(&logs).unwrap();
        let cache = setup_cache(&case);
        if extra_name != "access.log" {
            fs::write(logs.join("access.log"), &miss_lines).unwrap();
        }
        let target = logs.join(extra_name);
        fs::write(&target, extra_bytes).unwrap();
        let env: Vec<(&str, &std::ffi::OsStr)> = if variable.is_empty() {
            Vec::new()
        } else {
            vec![(variable, target.as_os_str())]
        };

        let (ok, stderr, report) = run_scan(&case, &logs, &cache, &env);
        assert!(!ok, "{name}: expected failure, stderr={stderr}");
        assert!(!report.exists(), "{name}: report should not exist");
        assert!(stderr.contains(expected), "{name}: {stderr}");
    }
}
