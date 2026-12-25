//! A service log removal counts the readable lines of a damaged rotated log it deletes, the number the
//! line count gave for the same files before the removal.

mod log_manager_run;

use std::ffi::OsStr;
use std::fs;
use std::io::Write;

use flate2::write::GzEncoder;
use flate2::Compression;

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
    let run = |arguments: &[&OsStr], progress: &str| {
        let (output, written) =
            log_manager_run::run_log_manager(arguments, &temp.path().join(progress), &[]);
        assert!(
            output.status.success(),
            "{arguments:?}: {}",
            String::from_utf8_lossy(&output.stderr)
        );
        written
    };

    let counted = run(&["count-lines".as_ref(), logs.as_os_str()], "count.json")["lines_processed"]
        .as_u64()
        .unwrap();
    assert!(
        counted > 2,
        "the damaged rotation has no readable line, so the test proves nothing"
    );
    let removed = run(
        &["remove".as_ref(), logs.as_os_str(), "steam".as_ref()],
        "remove.json",
    );

    assert!(!current.exists() && !rotated.exists());
    assert!(
        removed["lines_removed"] == counted && removed["lines_processed"] == counted,
        "both files with {counted} counted lines were deleted, but the removal reported {} lines removed and {} read",
        removed["lines_removed"],
        removed["lines_processed"]
    );
}
