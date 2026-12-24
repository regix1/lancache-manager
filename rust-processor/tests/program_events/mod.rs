//! JSON lines written to stdout by a processor binary, shared by the integration tests that read
//! progress or completion events.

/// Parses every line of `stdout` that is valid JSON and skips any other text the binary printed.
pub fn json_lines(stdout: &str) -> impl Iterator<Item = serde_json::Value> + '_ {
    stdout
        .lines()
        .filter_map(|line| serde_json::from_str::<serde_json::Value>(line).ok())
}
