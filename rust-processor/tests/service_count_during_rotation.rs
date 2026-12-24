//! A cache with one log per service: logrotate renames the logs while the service count reads them, and
//! every line that was there when the count started is still counted.
#![cfg(target_os = "linux")]

mod deny_open;

use std::fs;
use std::process::Command;

#[test]
fn a_service_with_its_own_log_is_counted_whole_when_it_rotates() {
    let temp = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(temp.path());
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let log = |name: &str| logs.join(name).display().to_string();
    fs::write(log("steam-access.log.2"), "one\n".repeat(3)).unwrap();
    fs::write(log("steam-access.log.1"), "one\n".repeat(4)).unwrap();
    fs::write(log("steam-access.log"), "one\n".repeat(5)).unwrap();
    let reopened = temp.path().join("reopened.log").display().to_string();
    fs::write(&reopened, "").unwrap();
    let renames = [
        log("steam-access.log.2"),
        log("steam-access.log.3"),
        log("steam-access.log.1"),
        log("steam-access.log.2"),
        log("steam-access.log"),
        log("steam-access.log.1"),
        reopened,
        log("steam-access.log"),
    ]
    .join("\n");
    let progress = temp.path().join("progress.json");

    let output = Command::new(env!("CARGO_BIN_EXE_log_service_manager"))
        .arg("count")
        .arg(&logs)
        .arg(&progress)
        .env("LD_PRELOAD", &shim)
        .env("LANCACHE_TEST_RENAME_AFTER_READ", log("steam-access.log.2"))
        .env("LANCACHE_TEST_RENAMES", renames)
        .output()
        .unwrap();

    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    assert!(
        logs.join("steam-access.log.3").exists(),
        "the logs did not rotate during the count"
    );
    let written: serde_json::Value =
        serde_json::from_str(&fs::read_to_string(&progress).unwrap()).unwrap();
    assert_eq!(written["service_counts"]["steam"], 12);
}
