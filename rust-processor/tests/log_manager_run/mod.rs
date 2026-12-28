// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! One run of the log service program, shared by the integration tests that count or remove log lines.

use std::ffi::OsStr;
use std::fs;
use std::path::Path;
use std::process::{Command, Output};

use serde_json::Value;

/// Runs `log_service_manager` with `arguments` and `environment` added, and returns its output and what its
/// `progress` file holds after it ended.
pub fn run_log_manager(
    arguments: &[&OsStr],
    progress: &Path,
    environment: &[(&str, &OsStr)],
) -> (Output, Value) {
    let output = Command::new(env!("CARGO_BIN_EXE_log_service_manager"))
        .args(arguments)
        .arg(progress)
        .envs(environment.iter().copied())
        .output()
        .unwrap();
    let written = serde_json::from_str(&fs::read_to_string(progress).unwrap()).unwrap();
    (output, written)
}
