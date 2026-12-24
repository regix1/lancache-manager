//! A service log removal counts the readable lines of a damaged rotated log it deletes, the number the
//! line count gave for the same files before the removal.

use std::fs;
use std::io::Write;
use std::path::Path;
use std::process::Command;

use flate2::write::GzEncoder;
use flate2::Compression;

fn run_log_manager(arguments: &[&str], progress: &Path) -> serde_json::Value {
    let output = Command::new(env!("CARGO_BIN_EXE_log_service_manager"))
        .args(arguments)
        .arg(progress)
        .output()
        .unwrap();
    assert!(
        output.status.success(),
        "{arguments:?}: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    serde_json::from_str(&fs::read_to_string(progress).unwrap()).unwrap()
}

#[test]
fn removal_counts_the_readable_lines_of_a_damaged_rotation() {
    let temp = tempfile::tempdir().unwrap();
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    let current = logs.join("steam-access.log");
    let rotated = logs.join("steam-access.log.1.gz");
    fs::write(&current, b"line 1\nline 2\n").unwrap();
    let mut encoder = GzEncoder::new(Vec::new(), Compression::default());
    for number in 0..50_000 {
        writeln!(encoder, "line {number}").unwrap();
    }
    let whole = encoder.finish().unwrap();
    fs::write(&rotated, &whole[..whole.len() / 2]).unwrap();
    let logs_path = logs.to_str().unwrap();

    let counted = run_log_manager(&["count-lines", logs_path], &temp.path().join("count.json"))
        ["lines_processed"]
        .as_u64()
        .unwrap();
    assert!(
        counted > 2,
        "the damaged rotation has no readable line, so the test proves nothing"
    );
    let removed = run_log_manager(
        &["remove", logs_path, "steam"],
        &temp.path().join("remove.json"),
    );

    assert!(!current.exists() && !rotated.exists());
    assert!(
        removed["lines_removed"] == counted && removed["lines_processed"] == counted,
        "both files with {counted} counted lines were deleted, but the removal reported {} lines removed and {} read",
        removed["lines_removed"],
        removed["lines_processed"]
    );
}
