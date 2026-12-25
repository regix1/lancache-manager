//! One run of the log purge program, shared by the integration tests that purge a log folder.

use std::ffi::OsStr;
use std::path::Path;
use std::process::{Command, Output};

/// Purges `logs` for the `request` file with `arguments` and `environment` added. The program writes what it
/// removed to `report`.
pub fn run_log_purge(
    logs: &Path,
    request: &Path,
    report: &Path,
    arguments: &[&OsStr],
    environment: &[(&str, &OsStr)],
) -> Output {
    Command::new(env!("CARGO_BIN_EXE_cache_purge_log_entries"))
        .arg(logs)
        .arg(request)
        .arg(report)
        .args(arguments)
        .envs(environment.iter().copied())
        .output()
        .unwrap()
}
