// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! Random series of what happens to a log folder: nginx writes, logrotate rotates and deletes, the status of
//! one log cannot be read or it does not open, imports run and are canceled, purges take one service's lines
//! out. The test keeps the position as the host does. Once every log answers and an import has run, every line
//! written after the install is stored once, unless its log was gone before an import could read it, and no
//! line from before the install is stored.
//!
//! One case may store an old line: a log that cannot be read while its saved records are not proven, because
//! no saved mark names it or it grew and does not open. That log and the ones after it are read again.
#![cfg(target_os = "linux")]

mod deny_open;
mod ingest_run;
mod purge_run;

use std::collections::{HashMap, HashSet};
use std::ffi::OsStr;
use std::fs;
use std::io::{Read, Write};
use std::path::{Path, PathBuf};
use std::process::Stdio;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::Mutex;
use std::time::Instant;

use ingest_run::IngestSchema;
use lancache_processor::log_resume;
use serde_json::{json, Value};

const SERIES: u64 = 200;
const SEED: u64 = 0x6c61_6e63_6163_6865;
const THREADS: usize = 12;
const STEM: &str = "access.log";
const SERVICES: [&str; 3] = ["steam", "epicgames", "origin"];

/// The random choices of one series (SplitMix64), so a series number always gives the same steps.
struct Choices(u64);

impl Choices {
    fn below(&mut self, limit: u64) -> u64 {
        self.0 = self.0.wrapping_add(0x9e37_79b9_7f4a_7c15);
        let mut value = self.0;
        value = (value ^ (value >> 30)).wrapping_mul(0xbf58_476d_1ce4_e5b9);
        value = (value ^ (value >> 27)).wrapping_mul(0x94d0_49bb_1331_11eb);
        (value ^ (value >> 31)) % limit
    }

    fn one_in(&mut self, chances: u64) -> bool {
        self.below(chances) == 0
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Rotation {
    Plain,
    DelayCompress,
    Compress,
    CopyTruncate,
}

const ROTATIONS: [Rotation; 4] = [
    Rotation::Plain,
    Rotation::DelayCompress,
    Rotation::Compress,
    Rotation::CopyTruncate,
];

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Fault {
    StatusFails,
    DoesNotOpen,
}

/// One log of the series. It stays the same log while logrotate renames, compresses or copies it.
struct Log {
    number: u64,
    extension: &'static str,
    lines: Vec<usize>,
    /// How many lines it had when an import saved its place in it, None before that.
    saved_lines: Option<usize>,
    /// logrotate gave it a new identity after that import.
    new_identity: bool,
}

struct Line {
    url: String,
    service: &'static str,
    before_install: bool,
    /// An import that saved its position ran while the line's log could be read.
    must_be_stored: bool,
}

struct Series<'a> {
    schema: &'a IngestSchema,
    shim: &'a Path,
    number: u64,
    choices: Choices,
    temp: tempfile::TempDir,
    logs: PathBuf,
    /// How many rotated logs logrotate keeps.
    keep: usize,
    usual_rotation: Rotation,
    archive: &'static str,
    /// Oldest log first; the last one is the log nginx writes.
    files: Vec<Log>,
    next_log: u64,
    lines: Vec<Line>,
    position: u64,
    imported: bool,
    /// The fault, the log it is on and how many program runs it lasts.
    fault: Option<(Fault, u64, u64)>,
    reads_again: bool,
    canceled: u64,
    steps: Vec<String>,
    wrong: Vec<String>,
}

impl<'a> Series<'a> {
    fn create(schema: &'a IngestSchema, shim: &'a Path, number: u64) -> Self {
        let mut choices = Choices(SEED ^ number.wrapping_mul(0xa076_1d64_78bd_642f));
        let temp = tempfile::tempdir().unwrap();
        let logs = temp.path().join("logs");
        fs::create_dir_all(&logs).unwrap();
        let keep = 1 + choices.below(4) as usize;
        let usual_rotation = ROTATIONS[choices.below(4) as usize];
        let archive = if choices.one_in(4) { ".zst" } else { ".gz" };
        let mut series = Self {
            schema,
            shim,
            number,
            choices,
            temp,
            logs,
            keep,
            usual_rotation,
            archive,
            files: Vec::new(),
            next_log: 0,
            lines: Vec::new(),
            position: 0,
            imported: false,
            fault: None,
            reads_again: false,
            canceled: 0,
            steps: Vec::new(),
            wrong: Vec::new(),
        };
        series.open_new_log();
        // The install finds logs that are there already and starts at their end.
        for _ in 0..=series.choices.below(keep as u64) {
            series.write(true);
            if series.files.len() < keep {
                series.rotate();
            }
        }
        series.write(true);
        series.position = series.lines.len() as u64;
        series
    }

    /// Creates the empty log nginx opens.
    fn open_new_log(&mut self) {
        fs::write(self.logs.join(STEM), "").unwrap();
        self.files.push(Log {
            number: self.next_log,
            extension: "",
            lines: Vec::new(),
            saved_lines: None,
            new_identity: false,
        });
        self.next_log += 1;
    }

    fn path(&self, index: usize) -> PathBuf {
        let age = self.files.len() - 1 - index;
        let name = if age == 0 {
            STEM.to_string()
        } else {
            format!("{STEM}.{age}{}", self.files[index].extension)
        };
        self.logs.join(name)
    }

    fn text(&self, line: usize) -> String {
        let time = chrono::DateTime::from_timestamp(1_767_225_600 + line as i64, 0).unwrap();
        let Line { url, service, .. } = &self.lines[line];
        format!(
            "[{service}] 10.7.{}.{} / - - - [{}] \"GET {url} HTTP/1.1\" 200 64 \"-\" \"Test\" \"MISS\" \"cdn.test\" \"-\"\n",
            self.number / 250,
            self.number % 250 + 1,
            time.format("%d/%b/%Y:%H:%M:%S +0000"),
        )
    }

    /// Appends `count` new lines to the log at `index`.
    fn append(&mut self, index: usize, count: u64, before_install: bool) {
        let mut text = String::new();
        for _ in 0..count {
            let line = self.lines.len();
            self.lines.push(Line {
                url: format!("/series-{}/line-{line}", self.number),
                service: SERVICES[self.choices.below(3) as usize],
                before_install,
                must_be_stored: false,
            });
            text.push_str(&self.text(line));
            self.files[index].lines.push(line);
        }
        fs::OpenOptions::new()
            .append(true)
            .open(self.path(index))
            .unwrap()
            .write_all(text.as_bytes())
            .unwrap();
    }

    fn write(&mut self, before_install: bool) {
        let count = 1 + self.choices.below(12);
        self.steps.push(format!("nginx writes {count} lines"));
        self.append(self.files.len() - 1, count, before_install);
    }

    /// nginx goes on writing into the renamed log until it opens the new one. Before the first import only
    /// a line count says where the install was, and nothing can tell these lines from the old ones.
    fn write_late(&mut self) {
        if !self.imported
            || self.files.len() < 2
            || !self.files[self.files.len() - 2].extension.is_empty()
        {
            return;
        }
        let count = 1 + self.choices.below(3);
        self.steps
            .push(format!("nginx writes {count} late lines into {STEM}.1"));
        self.append(self.files.len() - 2, count, false);
    }

    /// Replaces the plain log at `index` with its archive.
    fn compress(&mut self, index: usize) {
        let plain = self.path(index);
        let text = fs::read(&plain).unwrap();
        self.files[index].extension = self.archive;
        self.files[index].new_identity = true;
        let packed = if self.archive == ".gz" {
            let mut encoder =
                flate2::write::GzEncoder::new(Vec::new(), flate2::Compression::default());
            encoder.write_all(&text).unwrap();
            encoder.finish().unwrap()
        } else {
            zstd::encode_all(text.as_slice(), 3).unwrap()
        };
        fs::write(self.path(index), packed).unwrap();
        fs::remove_file(plain).unwrap();
    }

    fn rotate(&mut self) {
        let rotation = if self.choices.one_in(5) {
            ROTATIONS[self.choices.below(4) as usize]
        } else {
            self.usual_rotation
        };
        self.steps.push(format!("rotation {rotation:?}"));
        if self.files.len() > self.keep {
            self.steps.push("the oldest log is deleted".to_string());
            fs::remove_file(self.path(0)).unwrap();
            self.files.remove(0);
        }
        let old: Vec<PathBuf> = (0..self.files.len())
            .map(|index| self.path(index))
            .collect();
        let current = self.files.len() - 1;
        let writing = self.logs.join(STEM);
        // Every log moves one number up before the new log takes the old name.
        self.files.push(Log {
            number: self.next_log,
            extension: "",
            lines: Vec::new(),
            saved_lines: None,
            new_identity: false,
        });
        self.next_log += 1;
        for (index, old) in old.iter().enumerate() {
            let new = self.path(index);
            if index == current && rotation == Rotation::CopyTruncate {
                fs::copy(old, new).unwrap();
                fs::write(&writing, "").unwrap();
                self.files[index].new_identity = true;
            } else {
                fs::rename(old, new).unwrap();
            }
        }
        if rotation != Rotation::CopyTruncate {
            fs::write(&writing, "").unwrap();
        }
        match rotation {
            Rotation::Compress => self.compress(current),
            Rotation::DelayCompress if current > 0 => {
                if self.files[current - 1].extension.is_empty() {
                    self.compress(current - 1);
                }
            }
            _ => {}
        }
    }

    fn start_fault(&mut self) {
        if self.fault.is_some() {
            return;
        }
        let index = self.choices.below(self.files.len() as u64) as usize;
        let fault = if self.choices.one_in(2) {
            Fault::StatusFails
        } else {
            Fault::DoesNotOpen
        };
        let runs = 1 + self.choices.below(3);
        self.steps.push(format!(
            "{fault:?} on {} for {runs} runs",
            self.path(index).file_name().unwrap().to_string_lossy()
        ));
        self.fault = Some((fault, self.files[index].number, runs));
    }

    fn faulty_log(&self) -> Option<(Fault, usize)> {
        let (fault, number, _) = self.fault?;
        let index = self.files.iter().position(|log| log.number == number)?;
        Some((fault, index))
    }

    fn environment(&self) -> Vec<(&'static str, PathBuf)> {
        let Some((fault, index)) = self.faulty_log() else {
            return Vec::new();
        };
        let variable = match fault {
            Fault::StatusFails => "LANCACHE_TEST_STATUS_ERROR_PATH",
            Fault::DoesNotOpen => "LANCACHE_TEST_DENY_PATH",
        };
        vec![
            ("LD_PRELOAD", self.shim.to_path_buf()),
            (variable, self.path(index)),
        ]
    }

    /// Notes the read-again case before a run, for the logs as they are now.
    fn note_read_again(&mut self, is_purge: bool) {
        let Some((_, index)) = self.faulty_log() else {
            return;
        };
        // An import holds the position at a current log it cannot read.
        if index == self.files.len() - 1 && !is_purge {
            return;
        }
        let log = &self.files[index];
        let proven = !log.new_identity && log.saved_lines.is_some();
        let read_before = self.files[index..].iter().any(|log| {
            log.saved_lines.is_some()
                || log
                    .lines
                    .iter()
                    .any(|line| self.lines[*line].before_install)
        });
        if !proven && read_before && !self.reads_again {
            self.steps.push("(may read logs again)".to_string());
            self.reads_again = true;
        }
    }

    fn end_run(&mut self) {
        if let Some((_, _, runs)) = self.fault.as_mut() {
            *runs -= 1;
            if *runs == 0 {
                self.steps.push("the log answers again".to_string());
                self.fault = None;
            }
        }
    }

    fn resume_path(&self) -> PathBuf {
        self.temp.path().join("rust_resume_default.json")
    }

    /// The record's position is the host's, or the next import cannot use the record.
    fn check_record(&mut self, after: &str) {
        let record = log_resume::load(&self.resume_path());
        if let Some(entry) = record.stems.get(STEM) {
            if entry.position != self.position {
                self.wrong.push(format!(
                    "after {after} the record is for position {}, the host has {}",
                    entry.position, self.position
                ));
            }
        }
    }

    fn import(&mut self, cancel: bool) {
        self.note_read_again(false);
        let environment = self.environment();
        let environment: Vec<(&str, &OsStr)> = environment
            .iter()
            .map(|(name, value)| (*name, value.as_os_str()))
            .collect();
        let positions = json!({ STEM: self.position });
        let record_before = fs::read(self.resume_path()).ok();
        let progress: Value = if cancel {
            let mut child = self
                .schema
                .import_command(&self.logs, self.temp.path(), &positions, &environment)
                .stdin(Stdio::piped())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .spawn()
                .unwrap();
            // A run that ended before it could read the request has closed the pipe.
            let _ = child.stdin.take().unwrap().write_all(b"CANCEL\n");
            child.wait().unwrap();
            serde_json::from_str(
                &fs::read_to_string(self.temp.path().join("progress.json")).unwrap(),
            )
            .unwrap()
        } else {
            self.schema
                .import(&self.logs, self.temp.path(), &positions, &environment)
        };
        let status = progress["terminal_status"].as_str().unwrap();
        self.steps.push(format!(
            "import from {} ends {status} at {}, saved {}, left unread {}",
            self.position,
            progress["source_positions"][STEM],
            progress["entries_saved"],
            progress["files_left_unread"]
        ));
        if matches!(status, "canceled" | "failed") {
            if status == "canceled" {
                self.canceled += 1;
            }
            if fs::read(self.resume_path()).ok() != record_before {
                self.wrong
                    .push(format!("a {status} import changed the record"));
            }
        } else {
            // The host keeps the position of a series the import did not name.
            if let Some(position) = progress["source_positions"][STEM].as_u64() {
                self.position = position;
            }
            self.imported |= status == "completed";
            let faulty = self.faulty_log().map(|(_, index)| index);
            for (index, log) in self.files.iter_mut().enumerate() {
                if Some(index) == faulty {
                    continue;
                }
                log.saved_lines = Some(log.lines.len());
                log.new_identity = false;
                for line in &log.lines {
                    self.lines[*line].must_be_stored = true;
                }
            }
            self.check_record("an import");
        }
        if self.fault.is_none() && status != "completed" && status != "canceled" {
            self.wrong
                .push(format!("an import of readable logs ended {progress}"));
        }
        self.end_run();
    }

    fn lines_on_disk(&self, path: &Path) -> Vec<usize> {
        let mut text = String::new();
        let file = fs::File::open(path).unwrap();
        match path.extension().unwrap().to_str().unwrap() {
            "gz" => flate2::read::GzDecoder::new(file).read_to_string(&mut text),
            "zst" => zstd::Decoder::new(file).unwrap().read_to_string(&mut text),
            _ => (&file).read_to_string(&mut text),
        }
        .unwrap();
        text.lines()
            .map(|line| {
                let number = line.split("/line-").nth(1).unwrap();
                number.split(' ').next().unwrap().parse().unwrap()
            })
            .collect()
    }

    fn purge(&mut self) {
        self.note_read_again(true);
        let service = SERVICES[self.choices.below(3) as usize];
        let keep_unread = self.choices.one_in(2);
        let state = self.temp.path();
        let urls: Vec<&str> = self
            .lines
            .iter()
            .filter(|line| line.service == service)
            .map(|line| line.url.as_str())
            .collect();
        if urls.is_empty() {
            return;
        }
        let request = state.join("request.json");
        let report = state.join("report.json");
        let positions = state.join("stem-positions.json");
        let resume = self.resume_path();
        fs::write(
            &request,
            json!({ "service": service, "urls": urls }).to_string(),
        )
        .unwrap();
        fs::write(&positions, json!({ STEM: self.position }).to_string()).unwrap();
        let mut arguments = vec![
            OsStr::new("--stem-positions"),
            positions.as_os_str(),
            OsStr::new("--resume"),
            resume.as_os_str(),
        ];
        if keep_unread {
            arguments.push(OsStr::new("--keep-unread-lines"));
        }
        let environment = self.environment();
        let environment: Vec<(&str, &OsStr)> = environment
            .iter()
            .map(|(name, value)| (*name, value.as_os_str()))
            .collect();
        let output =
            purge_run::run_log_purge(&self.logs, &request, &report, &arguments, &environment);
        let written: Value = serde_json::from_str(&fs::read_to_string(&report).unwrap()).unwrap();
        if !output.status.success() {
            // The purge refuses while no log shows where the importer stopped; the host imports first.
            let error = written["error"].to_string();
            self.steps.push(format!("purge of {service}: {error}"));
            if !error.contains("import it again") {
                self.wrong.push(format!("a purge failed: {error}"));
            }
            self.end_run();
            return;
        }
        let taken = written["log_lines_removed_before_position_by_source"][STEM]
            .as_u64()
            .unwrap_or(0);
        self.steps.push(format!(
            "purge of {service}, keep unread {keep_unread}: removed {}, position {} less {taken}",
            written["lines_removed"], self.position
        ));
        self.position = self.position.saturating_sub(taken);
        self.check_record("a purge");

        let current = self.files.last().unwrap().number;
        for index in (0..self.files.len()).rev() {
            let path = self.path(index);
            let left = if path.exists() {
                self.lines_on_disk(&path)
            } else {
                Vec::new()
            };
            let log = &mut self.files[index];
            let removed: Vec<usize> = log
                .lines
                .iter()
                .copied()
                .filter(|line| !left.contains(line))
                .collect();
            if keep_unread {
                for line in &removed {
                    if !self.lines[*line].must_be_stored && !self.lines[*line].before_install {
                        self.wrong
                            .push(format!("the purge took unread line {line}"));
                    }
                }
            }
            if let Some(saved) = log.saved_lines.as_mut() {
                let read: HashSet<usize> = log.lines[..*saved].iter().copied().collect();
                *saved -= removed.iter().filter(|line| read.contains(line)).count();
            }
            if !removed.is_empty() {
                log.new_identity = false;
            }
            log.lines = left;
        }
        // A log whose every line went is deleted. nginx then opens a new current log.
        let gone: Vec<bool> = (0..self.files.len())
            .map(|index| !self.path(index).exists())
            .collect();
        if gone.contains(&true) {
            self.close_gaps(&gone, current);
        }
        self.end_run();
    }

    /// Takes the deleted logs out of the list. A number logrotate finds no log for stays free, so the older
    /// logs move down only here in the list; on disk they are renamed to match it.
    fn close_gaps(&mut self, gone: &[bool], current: u64) {
        let old: Vec<PathBuf> = (0..self.files.len())
            .map(|index| self.path(index))
            .collect();
        let mut kept = Vec::new();
        for (index, log) in std::mem::take(&mut self.files).into_iter().enumerate() {
            if !gone[index] {
                kept.push(old[index].clone());
                self.files.push(log);
            }
        }
        if self.files.last().is_none_or(|log| log.number != current) {
            self.open_new_log();
        }
        for index in (0..kept.len()).rev() {
            fs::rename(&kept[index], self.path(index)).unwrap();
        }
    }

    fn step(&mut self) {
        match self.choices.below(100) {
            0..30 => self.write(false),
            30..38 => self.write_late(),
            // The first import reads the logs of the install before logrotate deletes one of them.
            38..58 if self.imported || self.files.len() <= self.keep => self.rotate(),
            38..78 => self.import(false),
            78..83 => self.import(true),
            83..94 => self.purge(),
            _ => self.start_fault(),
        }
    }

    fn run(&mut self) {
        for _ in 0..12 + self.choices.below(14) {
            self.step();
        }
        self.fault = None;
        self.import(false);
    }

    /// What is wrong with the rows stored for each URL.
    fn check_rows(&mut self, stored: &HashMap<String, i64>) {
        for (number, line) in self.lines.iter().enumerate() {
            let rows = stored.get(&line.url).copied().unwrap_or(0);
            let expected = if line.before_install {
                0..=i64::from(self.reads_again)
            } else if line.must_be_stored {
                1..=1
            } else {
                0..=1
            };
            if !expected.contains(&rows) {
                let origin = if line.before_install { "old" } else { "new" };
                self.wrong
                    .push(format!("{origin} line {number} is stored {rows} times"));
            }
        }
    }
}

#[tokio::test]
async fn every_new_line_is_stored_once_whatever_happens_to_the_logs() {
    let library = tempfile::tempdir().unwrap();
    let shim = deny_open::compile_open_deny_shim(library.path());
    let schema = IngestSchema::create("random_series_").await;
    // A first pass into an empty table checks no duplicates; one row keeps every series on the usual path.
    let download = ingest_run::insert_download(&schema.pool, "steam", "none", "default").await;
    ingest_run::insert_log_entry(&schema.pool, "steam", "/none", download, "default").await;

    let started = Instant::now();
    let next = AtomicU64::new(0);
    let finished: Mutex<Vec<Series>> = Mutex::new(Vec::new());
    std::thread::scope(|scope| {
        for _ in 0..THREADS {
            scope.spawn(|| loop {
                let number = next.fetch_add(1, Ordering::Relaxed);
                if number >= SERIES {
                    break;
                }
                let mut series = Series::create(&schema, &shim, number);
                series.run();
                finished.lock().unwrap().push(series);
            });
        }
    });
    let mut finished = finished.into_inner().unwrap();
    let elapsed = started.elapsed();
    let stored: HashMap<String, i64> = sqlx::query_as::<_, (String, i64)>(
        r#"SELECT "Url", COUNT(*) FROM "LogEntries" GROUP BY "Url""#,
    )
    .fetch_all(&schema.pool)
    .await
    .unwrap()
    .into_iter()
    .collect();
    for series in &mut finished {
        series.check_rows(&stored);
    }
    let reads_again = finished.iter().filter(|series| series.reads_again).count();
    let canceled: u64 = finished.iter().map(|series| series.canceled).sum();
    let mut wrong: Vec<(u64, String)> = finished
        .iter()
        .filter(|series| !series.wrong.is_empty())
        .map(|series| {
            let report = format!(
                "series {} (keeps {} rotated logs):\n  {}\n  wrong: {}",
                series.number,
                series.keep,
                series.steps.join("\n  "),
                series.wrong.join("\n         ")
            );
            (series.number, report)
        })
        .collect();
    wrong.sort();
    drop(finished);
    schema.drop().await;

    println!(
        "{SERIES} series in {:.1} s, {} without a read-again case, {canceled} canceled imports",
        elapsed.as_secs_f64(),
        SERIES as usize - reads_again
    );
    let reports: Vec<&str> = wrong.iter().map(|(_, report)| report.as_str()).collect();
    assert!(
        reports.is_empty(),
        "{} of {SERIES} series are wrong; the first ones:\n{}",
        reports.len(),
        reports[..reports.len().min(5)].join("\n\n")
    );
    assert!(
        reads_again * 2 <= SERIES as usize,
        "{reads_again} of {SERIES} series met a read-again case"
    );
    assert!(canceled > 0, "no import ended canceled");
}
