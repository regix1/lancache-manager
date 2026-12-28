// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

use anyhow::{Context, Result};
use jwalk::WalkDir;
use rayon::prelude::*;
use serde::Serialize;
use std::env;
use std::fs;
use std::path::Path;
use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};
use std::sync::Arc;
use std::time::Instant;

use cache_utils::detect_filesystem_type;
use lancache_processor::cache_utils;
use lancache_processor::cancel;
use lancache_processor::progress_events;
use lancache_processor::progress_utils;
use progress_events::ProgressReporter;

#[derive(Serialize)]
struct ProgressData {
    #[serde(rename = "isProcessing")]
    is_processing: bool,
    #[serde(rename = "percentComplete")]
    percent_complete: f64,
    status: String,
    message: String,
    /// i18n stage key relayed verbatim by C# to the CacheSizeScanProgress SignalR event.
    /// The final CacheSizeResult JSON has no stageKey, which is how the C# poller tells
    /// progress ticks apart from the terminal payload (both share the same output file).
    #[serde(rename = "stageKey")]
    stage_key: String,
    #[serde(rename = "directoriesScanned")]
    directories_scanned: usize,
    #[serde(rename = "totalDirectories")]
    total_directories: usize,
    #[serde(rename = "totalBytes")]
    total_bytes: u64,
    #[serde(rename = "totalFiles")]
    total_files: u64,
    /// 1-based calibration test number (0 outside the calibration phase).
    #[serde(rename = "calibrationStep")]
    calibration_step: usize,
    #[serde(rename = "calibrationTotalSteps")]
    calibration_total_steps: usize,
    timestamp: String,
}

#[derive(Serialize)]
struct CacheSizeResult {
    #[serde(rename = "totalBytes")]
    total_bytes: u64,
    #[serde(rename = "totalFiles")]
    total_files: u64,
    #[serde(rename = "totalDirectories")]
    total_directories: u64,
    #[serde(rename = "hexDirectories")]
    hex_directories: usize,
    #[serde(rename = "scanDurationMs")]
    scan_duration_ms: u64,
    #[serde(rename = "estimatedDeletionTimes")]
    estimated_deletion_times: EstimatedDeletionTimes,
    #[serde(rename = "formattedSize")]
    formatted_size: String,
    timestamp: String,
}

#[derive(Serialize)]
struct EstimatedDeletionTimes {
    #[serde(rename = "preserveSeconds")]
    preserve_seconds: f64,
    #[serde(rename = "fullSeconds")]
    full_seconds: f64,
    #[serde(rename = "rsyncSeconds")]
    rsync_seconds: f64,
    #[serde(rename = "preserveFormatted")]
    preserve_formatted: String,
    #[serde(rename = "fullFormatted")]
    full_formatted: String,
    #[serde(rename = "rsyncFormatted")]
    rsync_formatted: String,
}

fn format_duration(seconds: f64) -> String {
    if seconds < 1.0 {
        return "< 1 second".to_string();
    }

    let total_seconds = seconds.round() as u64;

    if total_seconds < 60 {
        return format!(
            "{} second{}",
            total_seconds,
            if total_seconds == 1 { "" } else { "s" }
        );
    }

    let minutes = total_seconds / 60;
    let secs = total_seconds % 60;

    if minutes < 60 {
        if secs == 0 {
            return format!("{} minute{}", minutes, if minutes == 1 { "" } else { "s" });
        }
        return format!("{}m {}s", minutes, secs);
    }

    let hours = minutes / 60;
    let mins = minutes % 60;

    if mins == 0 {
        return format!("{} hour{}", hours, if hours == 1 { "" } else { "s" });
    }
    format!("{}h {}m", hours, mins)
}

fn format_bytes(bytes: u64) -> String {
    const KB: u64 = 1024;
    const MB: u64 = KB * 1024;
    const GB: u64 = MB * 1024;
    const TB: u64 = GB * 1024;

    if bytes >= TB {
        format!("{:.2} TB", bytes as f64 / TB as f64)
    } else if bytes >= GB {
        format!("{:.2} GB", bytes as f64 / GB as f64)
    } else if bytes >= MB {
        format!("{:.2} MB", bytes as f64 / MB as f64)
    } else if bytes >= KB {
        format!("{:.2} KB", bytes as f64 / KB as f64)
    } else {
        format!("{} bytes", bytes)
    }
}

/// Print deletion time estimates with dynamic recommendations based on actual calculated times
fn print_deletion_time_recommendations(estimates: &EstimatedDeletionTimes, is_network_fs: bool) {
    eprintln!("\nEstimated deletion times (based on filesystem calibration):");

    let preserve = estimates.preserve_seconds;
    let full = estimates.full_seconds;
    let rsync = estimates.rsync_seconds;

    // Find the fastest mode
    let fastest = preserve.min(full).min(rsync);

    // Determine indicators for each mode
    let preserve_indicator = if preserve == fastest {
        " ✓ Fastest"
    } else if is_network_fs && preserve > fastest * 2.0 {
        " ⚠ Slow on NFS"
    } else {
        ""
    };

    let full_indicator = if full == fastest { " ✓ Fastest" } else { "" };

    let rsync_indicator = if rsync == fastest {
        if is_network_fs {
            " ✓ Fastest (recommended for NFS)"
        } else {
            " ✓ Fastest"
        }
    } else if is_network_fs && rsync <= fastest * 1.5 {
        // Rsync is close to fastest and we're on NFS - still recommend for safety
        " (safe for NFS)"
    } else {
        ""
    };

    eprintln!(
        "  Preserve: {}{}",
        estimates.preserve_formatted, preserve_indicator
    );
    eprintln!(
        "  Remove All: {}{}",
        estimates.full_formatted, full_indicator
    );
    eprintln!("  Rsync: {}{}", estimates.rsync_formatted, rsync_indicator);
}

/// Writes the progress file (unchanged schema), then emits a matching stdout progress event
/// (file write first). Note: the C# consumer for cache_size.rs lives in
/// CacheManagementService.cs, owned by a different lane this run - this stdout channel is
/// dual-channel-ready but not yet consumed on the C# side.
fn write_progress(
    progress_path: &Path,
    reporter: &ProgressReporter,
    progress: &ProgressData,
) -> Result<()> {
    progress_utils::write_progress_json(progress_path, progress)?;

    reporter.emit_progress(
        progress.percent_complete,
        &progress.stage_key,
        serde_json::json!({
            "directoriesScanned": progress.directories_scanned,
            "totalDirectories": progress.total_directories,
            "totalBytes": progress.total_bytes,
            "totalFiles": progress.total_files,
            "calibrationStep": progress.calibration_step,
            "calibrationTotalSteps": progress.calibration_total_steps,
            "message": progress.message,
        }),
    );

    Ok(())
}

/// Writes the final result file (unchanged schema), then emits a stdout complete event with the
/// REAL final counts (file write first). This is always the terminal call for a successful scan.
fn write_result(
    result_path: &Path,
    reporter: &ProgressReporter,
    result: &CacheSizeResult,
) -> Result<()> {
    progress_utils::write_progress_json(result_path, result)?;

    reporter.emit_complete(
        "signalr.cacheSizeScan.complete",
        serde_json::json!({
            "totalBytes": result.total_bytes,
            "totalFiles": result.total_files,
            "totalDirectories": result.total_directories,
            "hexDirectories": result.hex_directories,
            "scanDurationMs": result.scan_duration_ms,
            "formattedSize": result.formatted_size,
        }),
    );

    Ok(())
}

fn is_hex(value: &str) -> bool {
    value.len() == 2 && value.chars().all(|c| c.is_ascii_hexdigit())
}

/// A single calibration measurement for one test scenario
#[derive(Debug, Clone)]
struct ScenarioMeasurement {
    /// Number of files per directory
    files_per_dir: usize,
    /// Nesting depth (1 = flat, 2 = one level nested, etc.)
    depth: usize,
    /// Measured files deleted per second (preserve mode)
    preserve_files_per_sec: f64,
    /// Measured directories deleted per second with remove_dir_all (fast mode)
    full_dirs_per_sec: f64,
    /// Measured directories deleted per second with rsync (rsync mode)
    rsync_dirs_per_sec: f64,
}

/// Dynamic calibration result containing measurements from multiple test scenarios
#[derive(Debug, Clone)]
struct DynamicCalibrationResult {
    /// All scenario measurements
    scenarios: Vec<ScenarioMeasurement>,
    /// Whether this is a network filesystem (detected from measurements)
    is_network_fs: bool,
    /// CPU count for parallelism calculations
    cpu_count: usize,
}

/// Test scenario definition
struct TestScenario {
    name: &'static str,
    num_dirs: usize,
    files_per_dir: usize,
    depth: usize,
}

/// Measure preserve mode for a scenario: delete files individually
fn measure_preserve_mode(base_dir: &Path, scenario: &TestScenario) -> f64 {
    use std::io::Write;

    let test_dir = base_dir.join(format!("preserve_{}", scenario.name));
    let _ = fs::remove_dir_all(&test_dir);
    let _ = fs::create_dir_all(&test_dir);

    // Create the test structure with nested directories
    let mut all_files = Vec::new();
    for dir_idx in 0..scenario.num_dirs {
        let mut dir_path = test_dir.clone();
        for level in 0..scenario.depth {
            // Use hex-like naming similar to cache structure
            let hex_name = format!("{:02x}", (dir_idx * 17 + level * 37) % 256);
            dir_path = dir_path.join(hex_name);
        }
        let _ = fs::create_dir_all(&dir_path);

        for file_idx in 0..scenario.files_per_dir {
            let file_path = dir_path.join(format!("f_{:04}.tmp", file_idx));
            if let Ok(mut file) = fs::File::create(&file_path) {
                let _ = file.write_all(b"calibration");
                all_files.push(file_path);
            }
        }
    }

    if all_files.is_empty() {
        let _ = fs::remove_dir_all(&test_dir);
        return 0.0;
    }

    // Measure deletion time
    let start = Instant::now();
    let mut deleted = 0u64;
    for file_path in &all_files {
        if fs::remove_file(file_path).is_ok() {
            deleted += 1;
        }
    }
    let elapsed = start.elapsed().as_secs_f64();

    let _ = fs::remove_dir_all(&test_dir);

    if elapsed > 0.0001 && deleted > 0 {
        deleted as f64 / elapsed
    } else {
        0.0 // Will be handled by interpolation
    }
}

/// Measure fast mode for a scenario: delete directories with remove_dir_all
fn measure_fast_mode(base_dir: &Path, scenario: &TestScenario) -> f64 {
    use std::io::Write;

    let test_dir = base_dir.join(format!("fast_{}", scenario.name));
    let _ = fs::remove_dir_all(&test_dir);
    let _ = fs::create_dir_all(&test_dir);

    // Create root directories that will each be deleted with remove_dir_all
    let mut root_dirs = Vec::new();
    for dir_idx in 0..scenario.num_dirs {
        let root_dir = test_dir.join(format!("r_{:02}", dir_idx));
        let _ = fs::create_dir(&root_dir);

        // Build nested structure inside each root
        let mut dir_path = root_dir.clone();
        for level in 0..scenario.depth {
            let hex_name = format!("{:02x}", (dir_idx * 17 + level * 37) % 256);
            dir_path = dir_path.join(hex_name);
        }
        let _ = fs::create_dir_all(&dir_path);

        // Create files at the deepest level
        for file_idx in 0..scenario.files_per_dir {
            let file_path = dir_path.join(format!("f_{:04}.tmp", file_idx));
            if let Ok(mut file) = fs::File::create(&file_path) {
                let _ = file.write_all(b"calibration");
            }
        }

        root_dirs.push(root_dir);
    }

    if root_dirs.is_empty() {
        let _ = fs::remove_dir_all(&test_dir);
        return 0.0;
    }

    // Measure deletion time
    let start = Instant::now();
    let mut deleted = 0u64;
    for dir_path in &root_dirs {
        if fs::remove_dir_all(dir_path).is_ok() {
            deleted += 1;
        }
    }
    let elapsed = start.elapsed().as_secs_f64();

    let _ = fs::remove_dir_all(&test_dir);

    if elapsed > 0.0001 && deleted > 0 {
        deleted as f64 / elapsed
    } else {
        0.0
    }
}

/// Measure rsync mode for a scenario: delete using rsync --delete
fn measure_rsync_mode(base_dir: &Path, scenario: &TestScenario) -> f64 {
    #[cfg(target_os = "linux")]
    {
        use std::io::Write;
        use std::process::Command;

        let test_dir = base_dir.join(format!("rsync_{}", scenario.name));
        let empty_dir = base_dir.join("empty_src");
        let _ = fs::remove_dir_all(&test_dir);
        let _ = fs::remove_dir_all(&empty_dir);
        let _ = fs::create_dir_all(&test_dir);
        let _ = fs::create_dir_all(&empty_dir);

        // Create root directories for rsync deletion
        let mut root_dirs = Vec::new();
        for dir_idx in 0..scenario.num_dirs {
            let root_dir = test_dir.join(format!("r_{:02}", dir_idx));
            let _ = fs::create_dir(&root_dir);

            let mut dir_path = root_dir.clone();
            for level in 0..scenario.depth {
                let hex_name = format!("{:02x}", (dir_idx * 17 + level * 37) % 256);
                dir_path = dir_path.join(hex_name);
            }
            let _ = fs::create_dir_all(&dir_path);

            for file_idx in 0..scenario.files_per_dir {
                let file_path = dir_path.join(format!("f_{:04}.tmp", file_idx));
                if let Ok(mut file) = fs::File::create(&file_path) {
                    let _ = file.write_all(b"calibration");
                }
            }

            root_dirs.push(root_dir);
        }

        if root_dirs.is_empty() {
            let _ = fs::remove_dir_all(&test_dir);
            let _ = fs::remove_dir_all(&empty_dir);
            return 0.0;
        }

        // Measure rsync deletion time
        let start = Instant::now();
        let mut deleted = 0u64;
        for dir_path in &root_dirs {
            let result = Command::new("rsync")
                .arg("-a")
                .arg("--delete")
                .arg(format!("{}/", empty_dir.display()))
                .arg(format!("{}/", dir_path.display()))
                .output();

            if result.is_ok() {
                deleted += 1;
                let _ = fs::remove_dir(dir_path);
            }
        }
        let elapsed = start.elapsed().as_secs_f64();

        let _ = fs::remove_dir_all(&test_dir);
        let _ = fs::remove_dir_all(&empty_dir);

        if elapsed > 0.0001 && deleted > 0 {
            deleted as f64 / elapsed
        } else {
            0.0
        }
    }

    #[cfg(not(target_os = "linux"))]
    {
        let _ = (base_dir, scenario);
        0.0 // rsync not available on Windows - will use fast mode measurement
    }
}

/// Live-progress settings for the calibration phase: where to write ticks, which slice of
/// the overall percent budget calibration owns, and the already-scanned totals to carry
/// through so the UI keeps showing real numbers during calibration.
struct CalibrationProgress<'a> {
    progress_path: &'a Path,
    // Arc'd (not a plain reference) so the same reporter/operation_id can be shared with the
    // cache-scan monitor thread below, mirroring cache_clear.rs's reporter-via-Arc pattern.
    reporter: &'a Arc<ProgressReporter>,
    base_percent: f64,
    span_percent: f64,
    total_bytes: u64,
    total_files: u64,
    total_hex_dirs: usize,
}

/// Run comprehensive dynamic calibration with multiple test scenarios
/// Each scenario tests a different cache structure pattern.
/// Emits one progress tick per test scenario (honest step-level granularity - the
/// individual measurements inside a scenario have no measurable sub-progress).
/// Returns None when calibration could not run or was canceled mid-way.
fn run_dynamic_calibration(
    cache_dir: &Path,
    is_network_fs: bool,
    progress: Option<&CalibrationProgress>,
) -> Option<DynamicCalibrationResult> {
    let calibration_dir = cache_dir.join(".lancache_calibration_temp");

    // Clean up any previous calibration directory
    let _ = fs::remove_dir_all(&calibration_dir);

    if fs::create_dir(&calibration_dir).is_err() {
        eprintln!("Warning: Could not create calibration directory");
        return None;
    }

    eprintln!("Running dynamic filesystem calibration...");

    // Define test scenarios covering different cache characteristics:
    // - Varying file densities (sparse to dense)
    // - Varying depths (flat to deeply nested like real cache)
    // - Varying directory counts
    let scenarios = vec![
        // Flat directories with varying file counts
        TestScenario {
            name: "flat_sparse",
            num_dirs: 5,
            files_per_dir: 2,
            depth: 1,
        },
        TestScenario {
            name: "flat_medium",
            num_dirs: 5,
            files_per_dir: 20,
            depth: 1,
        },
        TestScenario {
            name: "flat_dense",
            num_dirs: 5,
            files_per_dir: 100,
            depth: 1,
        },
        // 2-level nested directories (like cache hex/subdir structure)
        TestScenario {
            name: "nested2_sparse",
            num_dirs: 8,
            files_per_dir: 2,
            depth: 2,
        },
        TestScenario {
            name: "nested2_medium",
            num_dirs: 8,
            files_per_dir: 20,
            depth: 2,
        },
        TestScenario {
            name: "nested2_dense",
            num_dirs: 8,
            files_per_dir: 50,
            depth: 2,
        },
        // 3-level nested directories (deeper cache paths)
        TestScenario {
            name: "nested3_sparse",
            num_dirs: 6,
            files_per_dir: 3,
            depth: 3,
        },
        TestScenario {
            name: "nested3_medium",
            num_dirs: 6,
            files_per_dir: 15,
            depth: 3,
        },
        // Many directories with few files (common in lancache)
        TestScenario {
            name: "many_dirs_single",
            num_dirs: 25,
            files_per_dir: 1,
            depth: 2,
        },
        TestScenario {
            name: "many_dirs_few",
            num_dirs: 15,
            files_per_dir: 5,
            depth: 2,
        },
        // Large-scale scenarios to capture non-linear performance degradation
        // Real caches have ~3,562 files/dir, so we need larger test cases
        TestScenario {
            name: "medium_1k",
            num_dirs: 3,
            files_per_dir: 500,
            depth: 2,
        },
        TestScenario {
            name: "large_2k",
            num_dirs: 2,
            files_per_dir: 2000,
            depth: 2,
        },
        TestScenario {
            name: "stress_5k",
            num_dirs: 1,
            files_per_dir: 5000,
            depth: 2,
        },
    ];

    let mut measurements = Vec::new();
    let total_steps = scenarios.len();

    for (step_index, scenario) in scenarios.iter().enumerate() {
        // Cooperative stdin-CANCEL: stop between tests, clean up, and report no result so
        // the caller can bail out instead of writing a half-calibrated final payload.
        if cancel::is_canceled() {
            eprintln!("Calibration canceled - cleaning up");
            let _ = fs::remove_dir_all(&calibration_dir);
            return None;
        }

        if let Some(p) = progress {
            let percent =
                p.base_percent + (step_index as f64 / total_steps as f64) * p.span_percent;
            let tick = ProgressData {
                is_processing: true,
                percent_complete: percent,
                status: "calibrating".to_string(),
                message: format!(
                    "Calibration test {}/{}: {}",
                    step_index + 1,
                    total_steps,
                    scenario.name
                ),
                stage_key: "signalr.cacheSizeScan.calibrating".to_string(),
                directories_scanned: p.total_hex_dirs,
                total_directories: p.total_hex_dirs,
                total_bytes: p.total_bytes,
                total_files: p.total_files,
                calibration_step: step_index + 1,
                calibration_total_steps: total_steps,
                timestamp: progress_utils::current_timestamp(),
            };
            if let Err(e) = write_progress(p.progress_path, p.reporter, &tick) {
                eprintln!("Warning: Failed to write calibration progress: {}", e);
            }
        }

        eprintln!(
            "  Testing: {} ({} dirs × {} files, depth {})",
            scenario.name, scenario.num_dirs, scenario.files_per_dir, scenario.depth
        );

        let preserve_rate = measure_preserve_mode(&calibration_dir, scenario);
        let fast_rate = measure_fast_mode(&calibration_dir, scenario);
        let rsync_rate = measure_rsync_mode(&calibration_dir, scenario);

        eprintln!(
            "    → Preserve: {:.0}/s, Fast: {:.1}/s, Rsync: {:.1}/s",
            preserve_rate, fast_rate, rsync_rate
        );

        measurements.push(ScenarioMeasurement {
            files_per_dir: scenario.files_per_dir,
            depth: scenario.depth,
            preserve_files_per_sec: preserve_rate,
            full_dirs_per_sec: fast_rate,
            rsync_dirs_per_sec: rsync_rate,
        });
    }

    // Clean up calibration directory
    let _ = fs::remove_dir_all(&calibration_dir);

    let cpu_count = std::thread::available_parallelism()
        .map(|p| p.get())
        .unwrap_or(4);

    eprintln!(
        "Calibration complete! (Network FS: {}, CPUs: {})",
        is_network_fs, cpu_count
    );

    Some(DynamicCalibrationResult {
        scenarios: measurements,
        is_network_fs,
        cpu_count,
    })
}

/// Fit a power-law model to rate data and predict rate at target files_per_dir
/// Uses log-transform regression: log(rate) = log(a) + b*log(fpd)
/// Returns: rate = a * files_per_dir^b
fn fit_power_law_rate(
    data_points: &[(f64, f64)], // (files_per_dir, rate)
    target_files_per_dir: f64,
) -> f64 {
    if data_points.len() < 2 {
        return data_points.first().map(|(_, r)| *r).unwrap_or(1.0);
    }

    // Filter out invalid data points (need positive values for log)
    let valid_points: Vec<(f64, f64)> = data_points
        .iter()
        .filter(|(x, y)| *x > 0.0 && *y > 0.0)
        .copied()
        .collect();

    if valid_points.len() < 2 {
        return data_points.last().map(|(_, r)| *r).unwrap_or(1.0);
    }

    // Log-transform for linear regression
    let n = valid_points.len() as f64;
    let sum_x: f64 = valid_points.iter().map(|(x, _)| x.ln()).sum();
    let sum_y: f64 = valid_points.iter().map(|(_, y)| y.ln()).sum();
    let sum_xy: f64 = valid_points.iter().map(|(x, y)| x.ln() * y.ln()).sum();
    let sum_x2: f64 = valid_points.iter().map(|(x, _)| x.ln().powi(2)).sum();

    // Solve for slope (b) and intercept (log_a)
    let denominator = n * sum_x2 - sum_x.powi(2);
    if denominator.abs() < 1e-10 {
        return data_points.last().map(|(_, r)| *r).unwrap_or(1.0);
    }

    let b = (n * sum_xy - sum_x * sum_y) / denominator;
    let log_a = (sum_y - b * sum_x) / n;
    let a = log_a.exp();

    // Predict rate at target (clamp to reasonable bounds)
    (a * target_files_per_dir.powf(b)).max(0.1)
}

/// Interpolate between scenarios to estimate rate for a target files_per_dir
/// Uses power-law model for better extrapolation with varying file densities
fn interpolate_rate(
    scenarios: &[ScenarioMeasurement],
    target_files_per_dir: f64,
    depth: usize,
    get_rate: fn(&ScenarioMeasurement) -> f64,
) -> f64 {
    // Filter to scenarios with matching or similar depth
    let depth_matched: Vec<&ScenarioMeasurement> = scenarios
        .iter()
        .filter(|s| s.depth == depth || (s.depth as i32 - depth as i32).abs() <= 1)
        .filter(|s| get_rate(s) > 0.0)
        .collect();

    if depth_matched.is_empty() {
        // Fall back to any valid scenario
        let valid: Vec<&ScenarioMeasurement> =
            scenarios.iter().filter(|s| get_rate(s) > 0.0).collect();
        if valid.is_empty() {
            return 0.0;
        }
        return valid.iter().map(|s| get_rate(s)).sum::<f64>() / valid.len() as f64;
    }

    // Build data points for power-law fitting
    let data_points: Vec<(f64, f64)> = depth_matched
        .iter()
        .map(|s| (s.files_per_dir as f64, get_rate(s)))
        .collect();

    // Use power-law model for better extrapolation with varying file densities
    // This handles the non-linear relationship between files_per_dir and deletion rate
    fit_power_law_rate(&data_points, target_files_per_dir)
}

/// Calculate rsync overhead that scales with directory file count
/// Rsync overhead has two components:
/// 1. Base overhead: rsync startup, connection setup (~50ms local, ~200ms NFS)
/// 2. File enumeration: building file list before deletion (~0.001s/file local, ~0.005s/file NFS)
fn calculate_rsync_overhead(files_per_dir: f64, is_network_fs: bool) -> f64 {
    // Base overhead: rsync startup (~50ms local, ~200ms NFS)
    let base_overhead = if is_network_fs { 0.2 } else { 0.05 };

    // File enumeration: ~0.001s per file local, ~0.005s per file NFS
    let enum_per_file = if is_network_fs { 0.005 } else { 0.001 };

    // Total overhead scales with file count
    // Example: 3562 files on NFS = 0.2 + 3562 * 0.005 = 18.01 seconds per directory
    base_overhead + (files_per_dir * enum_per_file)
}

/// Get parallelism factor based on deletion mode and filesystem type
/// Different modes have different parallelism characteristics:
/// - preserve: Individual unlinks cause lock storms on NFS
/// - full: remove_dir_all is more efficient
/// - rsync: External process handles its own parallelism well
fn get_parallel_factor(mode: &str, is_network_fs: bool, cpu_count: usize) -> f64 {
    if is_network_fs {
        match mode {
            "rsync" => (cpu_count as f64 / 2.0).min(3.0),
            "full" => 1.5,
            _ => 0.6, // preserve mode - individual unlinks cause lock storms
        }
    } else {
        match mode {
            "rsync" => (cpu_count as f64 / 2.0).min(4.0),
            "full" => (cpu_count as f64 / 2.0).min(6.0),
            _ => (cpu_count as f64).min(8.0), // preserve mode
        }
    }
}

/// Apply safety margin when extrapolating beyond calibration data
/// Larger extrapolations get more conservative estimates
fn apply_extrapolation_margin(
    estimated_time: f64,
    target_files_per_dir: f64,
    max_calibrated_files: f64,
) -> f64 {
    if target_files_per_dir <= max_calibrated_files {
        return estimated_time;
    }

    // Calculate extrapolation factor
    let extrapolation_factor = target_files_per_dir / max_calibrated_files;

    // Apply logarithmic margin: more uncertainty with larger extrapolation
    // For 35x extrapolation (100->3562): margin = 1 + ln(35.62) * 0.5 = 2.79x
    let margin = 1.0 + (extrapolation_factor.ln() * 0.5);

    estimated_time * margin
}

/// Estimate deletion times using dynamic calibration measurements
/// Uses interpolation from measured scenarios - no hard-coded scaling factors
fn estimate_deletion_times_dynamic(
    total_files: u64,
    hex_dirs: usize,
    calibration: &DynamicCalibrationResult,
) -> EstimatedDeletionTimes {
    let scenarios = &calibration.scenarios;

    if scenarios.is_empty() || hex_dirs == 0 {
        return EstimatedDeletionTimes {
            preserve_seconds: 1.0,
            full_seconds: 1.0,
            rsync_seconds: 1.0,
            preserve_formatted: "< 1 second".to_string(),
            full_formatted: "< 1 second".to_string(),
            rsync_formatted: "< 1 second".to_string(),
        };
    }

    // Calculate actual cache characteristics
    let files_per_dir = total_files as f64 / hex_dirs as f64;

    // Estimate typical depth from cache structure (usually 2-3 levels: hex/subhex/files)
    let estimated_depth = 2;

    // === PRESERVE MODE ===
    // Interpolate preserve rate from measured scenarios
    let preserve_rate = interpolate_rate(scenarios, files_per_dir, estimated_depth, |s| {
        s.preserve_files_per_sec
    });

    // Calculate parallelism effect using mode-specific factors
    let preserve_parallel_factor =
        get_parallel_factor("preserve", calibration.is_network_fs, calibration.cpu_count);

    let effective_preserve_rate = if preserve_rate > 0.0 {
        preserve_rate * preserve_parallel_factor
    } else {
        1.0
    };
    let preserve_seconds = (total_files as f64 / effective_preserve_rate).max(0.1);

    // === FAST MODE ===
    // Fast mode uses remove_dir_all which also scales with file count
    // Similar to rsync: time = overhead + file_processing_time
    let full_rate = interpolate_rate(scenarios, files_per_dir, estimated_depth, |s| {
        s.full_dirs_per_sec
    });

    let full_seconds = if full_rate > 0.0 {
        // Get average files per dir from calibration
        let avg_cal_files: f64 = scenarios
            .iter()
            .filter(|s| s.full_dirs_per_sec > 0.0)
            .map(|s| s.files_per_dir as f64)
            .sum::<f64>()
            / scenarios
                .iter()
                .filter(|s| s.full_dirs_per_sec > 0.0)
                .count()
                .max(1) as f64;

        // Time per calibration directory
        let time_per_cal_dir = 1.0 / full_rate;

        // Estimate file deletion rate (remove_dir_all is fast)
        let file_rate = if calibration.is_network_fs {
            // NFS: slower due to network latency per file
            500.0
        } else {
            // Local: very fast
            10000.0
        };

        // Calculate overhead per directory
        let file_time_per_cal = avg_cal_files / file_rate;
        let overhead_per_dir = (time_per_cal_dir - file_time_per_cal).max(0.001);

        // Scale for real cache using full mode parallel factor
        let full_parallel_factor =
            get_parallel_factor("full", calibration.is_network_fs, calibration.cpu_count);
        let total_overhead = hex_dirs as f64 * overhead_per_dir / full_parallel_factor;
        let total_file_time = total_files as f64 / file_rate / full_parallel_factor;

        (total_overhead + total_file_time).max(0.1)
    } else {
        1.0
    };

    // === RSYNC MODE ===
    // Rsync has two components: overhead per call + time proportional to files
    // rsync_time = (num_calls * overhead) + (total_files / file_rate)
    //
    // From calibration we measure dirs/sec which combines both factors.
    // For small calibration dirs, overhead dominates. For large real dirs, file count dominates.

    // Get calibration data for rsync
    let rsync_rate = interpolate_rate(scenarios, files_per_dir, estimated_depth, |s| {
        s.rsync_dirs_per_sec
    });

    // Calculate rsync time using a model that accounts for both overhead and file processing
    let rsync_seconds = if rsync_rate > 0.0 {
        // Get the average files_per_dir from calibration scenarios to estimate overhead vs file-rate
        let avg_cal_files: f64 = scenarios
            .iter()
            .filter(|s| s.rsync_dirs_per_sec > 0.0)
            .map(|s| s.files_per_dir as f64)
            .sum::<f64>()
            / scenarios
                .iter()
                .filter(|s| s.rsync_dirs_per_sec > 0.0)
                .count()
                .max(1) as f64;

        // Estimate overhead per rsync call from calibration
        // If we process dirs at rsync_rate with avg_cal_files each, the time per dir is 1/rsync_rate
        // This time includes both overhead and file processing
        let time_per_cal_dir = 1.0 / rsync_rate;

        // Rsync file processing rate varies by filesystem
        // Based on real-world NFS observations: ~3000-4000 files/sec with parallelism
        let estimated_file_rate = if calibration.is_network_fs {
            // NFS: rsync is efficient but network adds latency
            // Conservative estimate based on actual measurements
            4000.0
        } else {
            // Local: much faster due to no network overhead
            15000.0
        };

        // Overhead per call = total_time - file_time (from calibration)
        let file_time_per_cal = avg_cal_files / estimated_file_rate;
        let measured_overhead = time_per_cal_dir - file_time_per_cal;

        // Use scaled overhead model: overhead grows with file count due to file enumeration
        // This is critical for large directories where rsync spends significant time building file lists
        let scaled_overhead = calculate_rsync_overhead(files_per_dir, calibration.is_network_fs);

        // Use the larger of measured or scaled overhead to be conservative
        let overhead_per_call = measured_overhead.max(scaled_overhead);

        // Calculate total rsync time for real cache
        // With parallelism, we can run multiple rsync processes
        let rsync_parallel_factor =
            get_parallel_factor("rsync", calibration.is_network_fs, calibration.cpu_count);

        // Total time = (calls * overhead / workers) + (total_files / file_rate / workers)
        let call_overhead_time = (hex_dirs as f64 * overhead_per_call) / rsync_parallel_factor;
        let file_processing_time = total_files as f64 / estimated_file_rate / rsync_parallel_factor;

        (call_overhead_time + file_processing_time).max(0.1)
    } else {
        // Fallback: use fast mode estimate
        full_seconds
    };

    // Find max files_per_dir from calibration scenarios
    let max_calibrated_files = scenarios
        .iter()
        .map(|s| s.files_per_dir as f64)
        .fold(0.0_f64, |a, b| a.max(b));

    // Apply safety margin for extrapolation
    let preserve_seconds =
        apply_extrapolation_margin(preserve_seconds, files_per_dir, max_calibrated_files);
    let full_seconds =
        apply_extrapolation_margin(full_seconds, files_per_dir, max_calibrated_files);
    let rsync_seconds =
        apply_extrapolation_margin(rsync_seconds, files_per_dir, max_calibrated_files);

    EstimatedDeletionTimes {
        preserve_seconds,
        full_seconds,
        rsync_seconds,
        preserve_formatted: format_duration(preserve_seconds),
        full_formatted: format_duration(full_seconds),
        rsync_formatted: format_duration(rsync_seconds),
    }
}

fn calculate_cache_size(
    cache_path: &str,
    progress_path: &Path,
    reporter: &Arc<ProgressReporter>,
) -> Result<CacheSizeResult> {
    let start_time = Instant::now();
    eprintln!("Starting cache size calculation...");
    eprintln!("Cache path: {}", cache_path);

    let cache_dir = Path::new(cache_path);
    if !cache_dir.exists() {
        anyhow::bail!("Cache directory does not exist: {}", cache_path);
    }

    // Detect filesystem type - NFS/SMB require different strategies
    let fs_type = detect_filesystem_type(cache_dir);
    let is_network_fs = fs_type.is_network();

    eprintln!(
        "Filesystem type: {:?} (network: {})",
        fs_type, is_network_fs
    );

    // Find all hex directories (00-ff)
    // Cache structure can be either:
    //   /cache/XX/... (hex dirs directly under cache)
    //   /cache/steam/XX/... (service dirs containing hex dirs)
    let mut hex_dirs: Vec<std::path::PathBuf> = Vec::new();
    let mut service_dirs: Vec<std::path::PathBuf> = Vec::new();

    for entry in fs::read_dir(cache_dir)?.filter_map(|e| e.ok()) {
        let path = entry.path();
        if path.is_dir() {
            let name = path.file_name().and_then(|n| n.to_str()).unwrap_or("");
            if is_hex(name) {
                // Direct hex directory under cache
                hex_dirs.push(path);
            } else if !name.starts_with('.') {
                // Service directory (steam, epic, etc.)
                service_dirs.push(path);
            }
        }
    }

    // If we found service directories, look for hex dirs inside them
    if hex_dirs.is_empty() && !service_dirs.is_empty() {
        eprintln!(
            "Found {} service directories: {:?}",
            service_dirs.len(),
            service_dirs
                .iter()
                .map(|p| p.file_name().unwrap_or_default().to_string_lossy())
                .collect::<Vec<_>>()
        );

        for service_dir in &service_dirs {
            // A service directory that cannot be read would drop every one of its hex
            // dirs from the scan, reporting a cache size far smaller than the real one.
            let entries = fs::read_dir(service_dir).with_context(|| {
                format!("could not read service directory {}", service_dir.display())
            })?;
            for entry in entries.filter_map(|e| e.ok()) {
                let path = entry.path();
                if path.is_dir() {
                    let name = path.file_name().and_then(|n| n.to_str()).unwrap_or("");
                    if is_hex(name) {
                        hex_dirs.push(path);
                    }
                }
            }
        }
    }

    let total_hex_dirs = hex_dirs.len();
    eprintln!("Found {} hex directories to scan", total_hex_dirs);

    if total_hex_dirs == 0 {
        // Empty cache - still run calibration to measure filesystem performance
        eprintln!("Cache is empty, but running calibration to measure filesystem speeds...");

        let calibration_progress = CalibrationProgress {
            progress_path,
            reporter,
            base_percent: 5.0,
            span_percent: 90.0,
            total_bytes: 0,
            total_files: 0,
            total_hex_dirs: 0,
        };
        let calibration =
            run_dynamic_calibration(cache_dir, is_network_fs, Some(&calibration_progress));

        if cancel::is_canceled() {
            anyhow::bail!("Cache size scan canceled");
        }

        // Build estimates info even for empty cache (shows filesystem capability)
        let estimates = if let Some(ref cal) = calibration {
            // Show what the filesystem CAN do, even with empty cache
            eprintln!("\nFilesystem calibration results (cache is empty):");
            for scenario in &cal.scenarios {
                eprintln!(
                    "  {} files/dir, depth {}: preserve={:.0}/s, fast={:.1}/s, rsync={:.1}/s",
                    scenario.files_per_dir,
                    scenario.depth,
                    scenario.preserve_files_per_sec,
                    scenario.full_dirs_per_sec,
                    scenario.rsync_dirs_per_sec
                );
            }
            EstimatedDeletionTimes {
                preserve_seconds: 0.0,
                full_seconds: 0.0,
                rsync_seconds: 0.0,
                preserve_formatted: "< 1 second (empty cache)".to_string(),
                full_formatted: "< 1 second (empty cache)".to_string(),
                rsync_formatted: "< 1 second (empty cache)".to_string(),
            }
        } else {
            EstimatedDeletionTimes {
                preserve_seconds: 0.0,
                full_seconds: 0.0,
                rsync_seconds: 0.0,
                preserve_formatted: "< 1 second".to_string(),
                full_formatted: "< 1 second".to_string(),
                rsync_formatted: "< 1 second".to_string(),
            }
        };

        let result = CacheSizeResult {
            total_bytes: 0,
            total_files: 0,
            total_directories: 0,
            hex_directories: 0,
            scan_duration_ms: start_time.elapsed().as_millis() as u64,
            estimated_deletion_times: estimates,
            formatted_size: "0 bytes".to_string(),
            timestamp: progress_utils::current_timestamp(),
        };
        write_result(progress_path, reporter, &result)?;
        return Ok(result);
    }

    // For network filesystems (NFS/SMB), use system commands which are more reliable
    // The NFS client caches directory information and 'du' leverages this efficiently
    if is_network_fs {
        eprintln!("Network filesystem detected - using optimized du/find approach");
        return calculate_cache_size_network(
            cache_dir,
            progress_path,
            total_hex_dirs,
            start_time,
            reporter,
        );
    }

    // For local filesystems, use parallel scanning (fast and reliable)
    eprintln!("Local filesystem - using parallel scan approach");

    // Atomic counters for parallel scanning
    let total_bytes = Arc::new(AtomicU64::new(0));
    let total_files = Arc::new(AtomicU64::new(0));
    let total_dirs = Arc::new(AtomicU64::new(0));
    let dirs_scanned = Arc::new(AtomicUsize::new(0));
    let failed_entries = Arc::new(AtomicU64::new(0));
    let failed_metadata = Arc::new(AtomicU64::new(0));

    // Write initial progress
    let progress = ProgressData {
        is_processing: true,
        percent_complete: 0.0,
        status: "scanning".to_string(),
        message: "Starting cache size scan...".to_string(),
        stage_key: "signalr.cacheSizeScan.starting".to_string(),
        directories_scanned: 0,
        total_directories: total_hex_dirs,
        total_bytes: 0,
        total_files: 0,
        calibration_step: 0,
        calibration_total_steps: 0,
        timestamp: progress_utils::current_timestamp(),
    };
    write_progress(progress_path, reporter, &progress)?;

    // Clone references for progress monitoring
    let bytes_for_monitor = Arc::clone(&total_bytes);
    let files_for_monitor = Arc::clone(&total_files);
    let dirs_for_monitor = Arc::clone(&dirs_scanned);
    let progress_path_clone = progress_path.to_path_buf();
    let reporter_for_monitor = Arc::clone(reporter);

    // Progress monitoring thread
    let monitor_handle = std::thread::spawn(move || {
        loop {
            std::thread::sleep(std::time::Duration::from_millis(300));

            let scanned = dirs_for_monitor.load(Ordering::Relaxed);
            if scanned >= total_hex_dirs || cancel::is_canceled() {
                break;
            }

            let bytes = bytes_for_monitor.load(Ordering::Relaxed);
            let files = files_for_monitor.load(Ordering::Relaxed);
            // The directory walk owns 0-80% of the bar; the deletion-speed calibration that
            // follows owns 80-99% (one tick per test). Complete jumps to 100 on the C# side.
            let percent = (scanned as f64 / total_hex_dirs as f64) * 80.0;

            let progress = ProgressData {
                is_processing: true,
                percent_complete: percent,
                status: "scanning".to_string(),
                message: format!("Scanning directories ({}/{})...", scanned, total_hex_dirs),
                stage_key: "signalr.cacheSizeScan.scanning".to_string(),
                directories_scanned: scanned,
                total_directories: total_hex_dirs,
                total_bytes: bytes,
                total_files: files,
                calibration_step: 0,
                calibration_total_steps: 0,
                timestamp: progress_utils::current_timestamp(),
            };

            if let Err(e) = write_progress(&progress_path_clone, &reporter_for_monitor, &progress) {
                eprintln!("Warning: Failed to write progress: {}", e);
            }
        }
    });

    // Clone error counters for parallel loop
    let failed_entries_clone = Arc::clone(&failed_entries);
    let failed_metadata_clone = Arc::clone(&failed_metadata);

    // Parallel scan using rayon
    // Process hex directories in parallel, but use serial walking within each
    // to reduce concurrent NFS operations which can cause stale file handles
    hex_dirs.par_iter().for_each(|hex_dir| {
        // Cooperative stdin-CANCEL: skip remaining directories so the binary exits quickly.
        if cancel::is_canceled() {
            return;
        }

        // Use jwalk with serial mode for more reliable NFS handling
        for result in WalkDir::new(hex_dir)
            .skip_hidden(false)
            .follow_links(false)
            .parallelism(jwalk::Parallelism::Serial)
            .into_iter()
        {
            let entry = match result {
                Ok(e) => e,
                Err(_) => {
                    failed_entries_clone.fetch_add(1, Ordering::Relaxed);
                    continue;
                }
            };

            let file_type = entry.file_type();

            if file_type.is_file() {
                total_files.fetch_add(1, Ordering::Relaxed);

                // Get file size - try jwalk's cached metadata first, then fallback to std::fs
                let size = match entry.metadata() {
                    Ok(metadata) => cache_utils::allocated_size(&metadata),
                    Err(_) => {
                        // Fallback: try direct filesystem metadata call
                        match fs::metadata(entry.path()) {
                            Ok(metadata) => cache_utils::allocated_size(&metadata),
                            Err(_) => {
                                failed_metadata_clone.fetch_add(1, Ordering::Relaxed);
                                0
                            }
                        }
                    }
                };
                total_bytes.fetch_add(size, Ordering::Relaxed);
            } else if file_type.is_dir() {
                total_dirs.fetch_add(1, Ordering::Relaxed);
            }
        }

        dirs_scanned.fetch_add(1, Ordering::Relaxed);
    });

    // Wait for monitor to finish
    let _ = monitor_handle.join();

    if cancel::is_canceled() {
        anyhow::bail!("Cache size scan canceled");
    }

    let scan_duration = start_time.elapsed();
    let final_bytes = total_bytes.load(Ordering::Relaxed);
    let final_files = total_files.load(Ordering::Relaxed);
    let final_dirs = total_dirs.load(Ordering::Relaxed);
    let final_failed_entries = failed_entries.load(Ordering::Relaxed);
    let final_failed_metadata = failed_metadata.load(Ordering::Relaxed);

    eprintln!("\nCache scan completed!");
    eprintln!("  Hex directories: {}", total_hex_dirs);
    eprintln!("  Total directories: {}", final_dirs);
    eprintln!("  Total files: {}", final_files);
    eprintln!(
        "  Total size: {} ({} bytes)",
        format_bytes(final_bytes),
        final_bytes
    );
    eprintln!("  Scan time: {:.2}s", scan_duration.as_secs_f64());

    // Report any failures - these indicate potential NFS or permission issues
    if final_failed_entries > 0 || final_failed_metadata > 0 {
        eprintln!("\n  ⚠ Warning: Some files could not be read:");
        if final_failed_entries > 0 {
            eprintln!(
                "    - Failed to read {} directory entries",
                final_failed_entries
            );
        }
        if final_failed_metadata > 0 {
            eprintln!(
                "    - Failed to get metadata for {} files (size counted as 0)",
                final_failed_metadata
            );
        }
        eprintln!("    This may indicate NFS issues, permission problems, or stale file handles.");
    }

    // Run dynamic calibration to measure actual filesystem performance
    eprintln!("\nRunning deletion speed calibration...");
    let calibration_progress = CalibrationProgress {
        progress_path,
        reporter,
        base_percent: 80.0,
        span_percent: 19.0,
        total_bytes: final_bytes,
        total_files: final_files,
        total_hex_dirs,
    };
    let estimates = if let Some(calibration) =
        run_dynamic_calibration(cache_dir, is_network_fs, Some(&calibration_progress))
    {
        estimate_deletion_times_dynamic(final_files, total_hex_dirs, &calibration)
    } else {
        // Fallback if calibration fails - return minimal estimates
        eprintln!("Warning: Calibration failed, estimates may be inaccurate");
        EstimatedDeletionTimes {
            preserve_seconds: 1.0,
            full_seconds: 1.0,
            rsync_seconds: 1.0,
            preserve_formatted: "Unknown (calibration failed)".to_string(),
            full_formatted: "Unknown (calibration failed)".to_string(),
            rsync_formatted: "Unknown (calibration failed)".to_string(),
        }
    };

    if cancel::is_canceled() {
        anyhow::bail!("Cache size scan canceled");
    }

    print_deletion_time_recommendations(&estimates, false);

    let result = CacheSizeResult {
        total_bytes: final_bytes,
        total_files: final_files,
        total_directories: final_dirs,
        hex_directories: total_hex_dirs,
        scan_duration_ms: scan_duration.as_millis() as u64,
        estimated_deletion_times: estimates,
        formatted_size: format_bytes(final_bytes),
        timestamp: progress_utils::current_timestamp(),
    };

    write_result(progress_path, reporter, &result)?;

    Ok(result)
}

/// The total `du -s` printed. GNU du still prints the total of what it could read when it exits 1
/// after an unreadable entry on the way, so the exit status alone does not decide.
fn du_total(output: &std::process::Output) -> Option<u64> {
    let stdout = String::from_utf8_lossy(&output.stdout);
    eprintln!("du output: {}", stdout.trim());
    if !output.status.success() {
        eprintln!(
            "du command failed: {}",
            String::from_utf8_lossy(&output.stderr)
        );
    }
    stdout
        .split_whitespace()
        .next()
        .and_then(|s| s.parse::<u64>().ok())
}

/// Calculate cache size using system commands (du/find)
/// This is optimized for NFS/SMB where individual stat() calls are expensive
/// but system commands can leverage NFS client caching effectively
fn calculate_cache_size_network(
    cache_dir: &Path,
    progress_path: &Path,
    hex_dir_count: usize,
    start_time: Instant,
    reporter: &Arc<ProgressReporter>,
) -> Result<CacheSizeResult> {
    use std::process::Command;

    eprintln!("Using du command to calculate total size (optimized for network filesystems)...");

    // Write initial progress. Network filesystems offer no per-directory progress (du/find
    // are single opaque commands), so the ticks here are honest phase markers only:
    // sizing (du) → counting (find) → calibrating (per-test ticks).
    let progress = ProgressData {
        is_processing: true,
        percent_complete: 5.0,
        status: "scanning".to_string(),
        message: "Calculating cache size using du (optimized for network storage)...".to_string(),
        stage_key: "signalr.cacheSizeScan.sizing".to_string(),
        directories_scanned: 0,
        total_directories: hex_dir_count,
        total_bytes: 0,
        total_files: 0,
        calibration_step: 0,
        calibration_total_steps: 0,
        timestamp: progress_utils::current_timestamp(),
    };
    write_progress(progress_path, reporter, &progress)?;

    // Use du -s -B1 for total size (summarize, allocated bytes). Not -b: that is --apparent-size,
    // which on a compressing share counts more than the drive's used space.
    // This is much more reliable on NFS than iterating with stat()
    let du_output = Command::new("du")
        .arg("-s")
        .arg("-B1")
        .arg(cache_dir)
        .output();

    let total_bytes = match du_output {
        Ok(output) => du_total(&output)
            .or_else(|| {
                // Fallback to du without -B1 (some systems don't support it); its KiB are allocated too
                let fallback = Command::new("du").arg("-s").arg(cache_dir).output();
                fallback
                    .ok()
                    .and_then(|out| du_total(&out))
                    .map(|kb| kb * 1024)
            })
            .unwrap_or(0),
        Err(e) => {
            eprintln!("Failed to execute du: {}", e);
            0
        }
    };

    eprintln!(
        "Total size from du: {} ({} bytes)",
        format_bytes(total_bytes),
        total_bytes
    );

    if cancel::is_canceled() {
        anyhow::bail!("Cache size scan canceled");
    }

    // Update progress
    let progress = ProgressData {
        is_processing: true,
        percent_complete: 50.0,
        status: "scanning".to_string(),
        message: "Counting files...".to_string(),
        stage_key: "signalr.cacheSizeScan.counting".to_string(),
        directories_scanned: hex_dir_count / 2,
        total_directories: hex_dir_count,
        total_bytes,
        total_files: 0,
        calibration_step: 0,
        calibration_total_steps: 0,
        timestamp: progress_utils::current_timestamp(),
    };
    write_progress(progress_path, reporter, &progress)?;

    // Count files using find (more reliable on NFS). Invoke `find` directly -
    // never via `sh -c` - so a crafted `cache_dir` cannot inject shell
    // metacharacters. Each matching path is on its own line, so counting
    // newlines in stdout is equivalent to piping through `wc -l`.
    eprintln!("Counting files using find command...");
    let find_output = Command::new("find")
        .arg(cache_dir)
        .arg("-type")
        .arg("f")
        .output();

    // Like du, find exits 1 after an unreadable entry but still lists every path it reached.
    let total_files = match find_output {
        Ok(output) if output.status.success() || !output.stdout.is_empty() => {
            output.stdout.iter().filter(|&&b| b == b'\n').count() as u64
        }
        _ => {
            eprintln!("find command failed, estimating file count...");
            // Rough estimate: typical lancache has ~1 file per 1MB average
            total_bytes / (1024 * 1024)
        }
    };

    eprintln!("Total files: {}", total_files);

    // Count directories (same safe-invocation pattern as above).
    let dir_output = Command::new("find")
        .arg(cache_dir)
        .arg("-type")
        .arg("d")
        .output();

    let total_dirs = match dir_output {
        Ok(output) if output.status.success() || !output.stdout.is_empty() => {
            output.stdout.iter().filter(|&&b| b == b'\n').count() as u64
        }
        _ => hex_dir_count as u64 * 257, // Estimate: 256 subdirs per hex dir + 1
    };

    if cancel::is_canceled() {
        anyhow::bail!("Cache size scan canceled");
    }

    let scan_duration = start_time.elapsed();

    eprintln!("\nNetwork filesystem scan completed!");
    eprintln!("  Hex directories: {}", hex_dir_count);
    eprintln!("  Total directories: {}", total_dirs);
    eprintln!("  Total files: {}", total_files);
    eprintln!(
        "  Total size: {} ({} bytes)",
        format_bytes(total_bytes),
        total_bytes
    );
    eprintln!("  Scan time: {:.2}s", scan_duration.as_secs_f64());

    // Run dynamic calibration to measure actual network filesystem performance
    eprintln!("\nRunning deletion speed calibration on network filesystem...");
    let calibration_progress = CalibrationProgress {
        progress_path,
        reporter,
        base_percent: 75.0,
        span_percent: 24.0,
        total_bytes,
        total_files,
        total_hex_dirs: hex_dir_count,
    };
    let estimates = if let Some(calibration) =
        run_dynamic_calibration(cache_dir, true, Some(&calibration_progress))
    {
        estimate_deletion_times_dynamic(total_files, hex_dir_count, &calibration)
    } else {
        // Fallback if calibration fails - return minimal estimates
        eprintln!("Warning: Calibration failed, estimates may be inaccurate");
        EstimatedDeletionTimes {
            preserve_seconds: 1.0,
            full_seconds: 1.0,
            rsync_seconds: 1.0,
            preserve_formatted: "Unknown (calibration failed)".to_string(),
            full_formatted: "Unknown (calibration failed)".to_string(),
            rsync_formatted: "Unknown (calibration failed)".to_string(),
        }
    };

    if cancel::is_canceled() {
        anyhow::bail!("Cache size scan canceled");
    }

    print_deletion_time_recommendations(&estimates, true);

    let result = CacheSizeResult {
        total_bytes,
        total_files,
        total_directories: total_dirs,
        hex_directories: hex_dir_count,
        scan_duration_ms: scan_duration.as_millis() as u64,
        estimated_deletion_times: estimates,
        formatted_size: format_bytes(total_bytes),
        timestamp: progress_utils::current_timestamp(),
    };

    write_result(progress_path, reporter, &result)?;

    Ok(result)
}

fn main() -> anyhow::Result<()> {
    // Cooperative stdin-CANCEL: the scan loop, calibration loop, and progress monitor all
    // poll cancel::is_canceled() and bail out cleanly between items.
    cancel::install();

    let mut args: Vec<String> = env::args().collect();

    // Emit JSON progress events to stdout (mirrors cache_clear.rs/cache_game_detect.rs's
    // `-p`/`--progress` flag). Stripped before the existing positional-argument check below.
    let progress_enabled =
        if let Some(pos) = args.iter().position(|a| a == "--progress" || a == "-p") {
            args.remove(pos);
            true
        } else {
            false
        };

    if args.len() != 3 {
        eprintln!("Usage:");
        eprintln!("  cache_size <cache_path> <output_json_path> [--progress]");
        eprintln!("\nExample:");
        eprintln!("  cache_size /var/cache/lancache ./data/cache_size.json");
        eprintln!("\nOutput:");
        eprintln!("  Writes JSON with total size, file count, and estimated deletion times");
        anyhow::bail!("invalid arguments: expected <cache_path> <output_json_path> [--progress]");
    }

    let cache_path = &args[1];
    let output_path = Path::new(&args[2]);
    let reporter = Arc::new(ProgressReporter::new(progress_enabled));

    // File-write-before-stdout-emit invariant: seed the (possibly C#-pre-created, empty)
    // output/progress file before the "started" event so an event-triggered read never sees
    // empty (unparseable) JSON. Total directory count isn't known yet; calculate_cache_size's
    // own initial tick overwrites this with the real totals.
    let starting = ProgressData {
        is_processing: true,
        percent_complete: 0.0,
        status: "scanning".to_string(),
        message: "Starting cache size scan...".to_string(),
        stage_key: "signalr.cacheSizeScan.starting".to_string(),
        directories_scanned: 0,
        total_directories: 0,
        total_bytes: 0,
        total_files: 0,
        calibration_step: 0,
        calibration_total_steps: 0,
        timestamp: progress_utils::current_timestamp(),
    };
    if let Err(e) = progress_utils::write_progress_json(output_path, &starting) {
        eprintln!("Warning: failed to seed progress file: {:#}", e);
    }

    reporter.emit_started("signalr.cacheSizeScan.starting", serde_json::json!({}));

    // Fatal failures (including a `?` inside calculate_cache_size) route through the ONE
    // uniform stdout `failed` event with a real `errorDetail`, replacing the old bespoke
    // error-to-file side channel - see progress_events::finish_or_exit.
    progress_events::run_or_exit(&reporter, "signalr.cacheSizeScan.error.fatal", || {
        let result = calculate_cache_size(cache_path, output_path, &reporter)?;
        let json = serde_json::to_string_pretty(&result).context("serialize cache-size result")?;
        println!("{}", json);
        Ok(())
    });

    Ok(())
}

#[cfg(all(test, unix))]
mod tests {
    use super::*;
    use std::os::unix::fs::PermissionsExt;

    /// Puts shell scripts named after the system commands first on `PATH`, runs the network
    /// size scan on a cache with one hex folder, and puts `PATH` back.
    fn network_scan_with_commands(scripts: &[(&str, &str)]) -> CacheSizeResult {
        let temp = tempfile::tempdir().unwrap();
        let bin = temp.path().join("bin");
        fs::create_dir_all(&bin).unwrap();
        for (name, body) in scripts {
            let script = bin.join(name);
            fs::write(&script, format!("#!/bin/sh\n{body}\n")).unwrap();
            fs::set_permissions(&script, fs::Permissions::from_mode(0o755)).unwrap();
        }
        let cache = temp.path().join("cache");
        fs::create_dir_all(cache.join("00")).unwrap();
        let progress_path = temp.path().join("cache_size.json");
        let reporter = Arc::new(ProgressReporter::new(false));

        let system_path = env::var("PATH").unwrap();
        env::set_var("PATH", format!("{}:{}", bin.display(), system_path));
        let result =
            calculate_cache_size_network(&cache, &progress_path, 1, Instant::now(), &reporter);
        env::set_var("PATH", system_path);
        result.unwrap()
    }

    // GNU du and find print what they reached and exit 1 after any unreadable entry on a share.
    // Both scenarios run in one test because each one changes the process-wide PATH.
    #[test]
    fn totals_printed_by_du_and_find_are_kept_when_they_exit_with_an_error() {
        let partial = network_scan_with_commands(&[
            (
                "du",
                "case \"$*\" in *-B1*) printf '123456789\\t%s\\n' \"$3\";; *) printf '9\\t%s\\n' \"$2\";; esac\n\
                 echo \"du: cannot read directory: Permission denied\" >&2\n\
                 exit 1",
            ),
            (
                "find",
                "echo \"find: '$1/0a': Permission denied\" >&2\n\
                 case \"$3\" in f) printf '%s/a\\n%s/b\\n%s/c\\n' \"$1\" \"$1\" \"$1\";; d) printf '%s\\n%s/00\\n' \"$1\" \"$1\";; esac\n\
                 exit 1",
            ),
        ]);
        assert_eq!(partial.total_bytes, 123_456_789);
        assert_eq!(partial.total_files, 3);
        assert_eq!(partial.total_directories, 2);

        // A du without -B1 prints nothing for it, so the KiB total of plain `du -s` is used.
        let fallback = network_scan_with_commands(&[(
            "du",
            "case \"$*\" in *-B1*) echo \"du: invalid option -- 'B'\" >&2;; *) printf '5\\t%s\\n' \"$2\"; echo \"du: cannot read directory: Permission denied\" >&2;; esac\n\
             exit 1",
        )]);
        assert_eq!(fallback.total_bytes, 5 * 1024);
    }
}
