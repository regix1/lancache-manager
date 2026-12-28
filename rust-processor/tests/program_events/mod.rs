// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! JSON lines written to stdout by a processor binary, shared by the integration tests that read
//! progress or completion events.

/// Parses every line of `stdout` that is valid JSON and skips any other text the binary printed.
pub fn json_lines(stdout: &str) -> impl Iterator<Item = serde_json::Value> + '_ {
    stdout
        .lines()
        .filter_map(|line| serde_json::from_str::<serde_json::Value>(line).ok())
}

/// The last event a run with `--progress` printed, which is the whole answer of count-lines.
#[allow(dead_code)] // each test binary compiles this module; some read every line instead
pub fn last_event(output: &std::process::Output) -> serde_json::Value {
    json_lines(&String::from_utf8_lossy(&output.stdout))
        .last()
        .unwrap()
}
