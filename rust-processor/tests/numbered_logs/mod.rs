// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A log folder whose lines are numbered, with imports and purges that keep the position as the host does,
//! shared by the tests of the place an import goes on from. After `forget_rows` the stored numbers are the
//! lines the next import read, because the duplicate check then drops nothing.

use std::ffi::OsStr;
use std::fs;
use std::io::Write;
use std::ops::Range;
use std::path::PathBuf;

use crate::deny_open::compile_open_deny_shim;
use crate::ingest_run::{insert_download, insert_log_entry, IngestSchema};
use crate::purge_run::run_log_purge;
use lancache_processor::log_resume;
use serde_json::{json, Value};

const STEM: &str = "access.log";
/// The number of the one row that is always there: an import into an empty table checks no duplicates.
const KEPT_ROW: &str = "/line/none";

pub struct NumberedLogs {
    pub temp: tempfile::TempDir,
    pub logs: PathBuf,
    pub position: u64,
    /// What the last import wrote to stderr.
    pub messages: String,
    schema: IngestSchema,
    shim: PathBuf,
}

/// The text of the lines with these numbers.
pub fn text(numbers: Range<u32>) -> String {
    numbers
        .map(|number| {
            format!(
                "[steam] 10.0.2.9 / - - - [03/Jan/2026:12:{:02}:{:02} +0000] \"GET /line/{number} HTTP/1.1\" 200 64 \"-\" \"Test\" \"MISS\" \"cdn.test\" \"-\"\n",
                number / 60,
                number % 60
            )
        })
        .collect()
}

pub fn gzip(text: &str) -> Vec<u8> {
    let mut encoder = flate2::write::GzEncoder::new(Vec::new(), flate2::Compression::default());
    encoder.write_all(text.as_bytes()).unwrap();
    encoder.finish().unwrap()
}

impl NumberedLogs {
    pub async fn create(prefix: &str) -> Self {
        let temp = tempfile::tempdir().unwrap();
        let logs = temp.path().join("logs");
        fs::create_dir_all(&logs).unwrap();
        let shim = compile_open_deny_shim(temp.path());
        let schema = IngestSchema::create(prefix).await;
        let download = insert_download(&schema.pool, "steam", "none", "default").await;
        insert_log_entry(&schema.pool, "steam", KEPT_ROW, download, "default").await;
        Self {
            temp,
            logs,
            position: 0,
            messages: String::new(),
            schema,
            shim,
        }
    }

    /// Adds lines to the end of a log, which is created when it is not there.
    pub fn append(&self, name: &str, numbers: Range<u32>) {
        fs::OpenOptions::new()
            .create(true)
            .append(true)
            .open(self.logs.join(name))
            .unwrap()
            .write_all(text(numbers).as_bytes())
            .unwrap();
    }

    pub fn rename(&self, from: &str, to: &str) {
        fs::rename(self.logs.join(from), self.logs.join(to)).unwrap();
    }

    /// Replaces the plain log `from` with the archive `to`, as logrotate does.
    pub fn compress(&self, from: &str, to: &str) {
        let plain = self.logs.join(from);
        let packed = gzip(&fs::read_to_string(&plain).unwrap());
        fs::write(self.logs.join(to), packed).unwrap();
        fs::remove_file(plain).unwrap();
    }

    pub fn record(&self) -> PathBuf {
        self.temp.path().join("rust_resume_default.json")
    }

    /// One import from the saved position. As the host does, a failed one keeps the position.
    pub fn import(&mut self, environment: &[(&str, &OsStr)]) -> Value {
        let output = self
            .schema
            .import_command(
                &self.logs,
                self.temp.path(),
                &json!({ STEM: self.position }),
                &[&[("LD_PRELOAD", self.shim.as_os_str())], environment].concat(),
            )
            .output()
            .unwrap();
        self.messages = String::from_utf8_lossy(&output.stderr).into_owned();
        let progress: Value = serde_json::from_str(
            &fs::read_to_string(self.temp.path().join("progress.json")).unwrap(),
        )
        .unwrap();
        if progress["terminal_status"] != "failed" {
            self.position = progress["source_positions"][STEM].as_u64().unwrap();
        }
        progress
    }

    /// Whether the last import went through read lines to find its place.
    #[allow(dead_code)] // each test binary compiles this module; the compression tests go by the read lines alone
    pub fn skipped_lines(&self) -> bool {
        self.messages.contains("to reach start position")
    }

    /// Takes the lines with these numbers out of the logs, lowers the position by what the purge reports, and
    /// checks that the record names the same position. Returns how many lines went.
    #[allow(dead_code)] // each test binary compiles this module; the renumbering tests purge with `try_purge`
    pub fn purge(
        &mut self,
        numbers: Range<u32>,
        keep_unread: bool,
        environment: &[(&str, &OsStr)],
    ) -> u64 {
        self.try_purge(numbers, keep_unread, environment)
            .unwrap_or_else(|messages| panic!("{messages}"))
    }

    /// `purge` for a run that may be refused, which returns what the program wrote to stderr then.
    pub fn try_purge(
        &mut self,
        numbers: Range<u32>,
        keep_unread: bool,
        environment: &[(&str, &OsStr)],
    ) -> Result<u64, String> {
        let request = self.temp.path().join("request.json");
        let report = self.temp.path().join("report.json");
        let positions = self.temp.path().join("stem-positions.json");
        let record = self.record();
        let urls: Vec<String> = numbers.map(|number| format!("/line/{number}")).collect();
        fs::write(
            &request,
            json!({ "service": "steam", "urls": urls }).to_string(),
        )
        .unwrap();
        fs::write(&positions, json!({ STEM: self.position }).to_string()).unwrap();
        let mut arguments = vec![
            OsStr::new("--stem-positions"),
            positions.as_os_str(),
            OsStr::new("--resume"),
            record.as_os_str(),
        ];
        if keep_unread {
            arguments.push(OsStr::new("--keep-unread-lines"));
        }
        let output = run_log_purge(
            &self.logs,
            &request,
            &report,
            &arguments,
            &[&[("LD_PRELOAD", self.shim.as_os_str())], environment].concat(),
        );
        if !output.status.success() {
            return Err(String::from_utf8_lossy(&output.stderr).into_owned());
        }
        let written: Value = serde_json::from_str(&fs::read_to_string(&report).unwrap()).unwrap();
        let taken = written["log_lines_removed_before_position_by_source"][STEM]
            .as_u64()
            .unwrap_or(0);
        self.position = self.position.saturating_sub(taken);
        if let Some(entry) = log_resume::load(&record).stems.get(STEM) {
            assert_eq!(entry.position, self.position, "{written}");
        }
        Ok(written["lines_removed"].as_u64().unwrap())
    }

    #[allow(dead_code)] // each test binary compiles this module; the renumbering tests look at the rows of every import
    pub async fn forget_rows(&self) {
        sqlx::query(r#"DELETE FROM "LogEntries" WHERE "Url" <> $1"#)
            .bind(KEPT_ROW)
            .execute(&self.schema.pool)
            .await
            .unwrap();
    }

    /// The numbers of the stored lines in order, a line stored twice named twice.
    pub async fn stored(&self) -> Vec<u32> {
        let urls: Vec<String> =
            sqlx::query_scalar(r#"SELECT "Url" FROM "LogEntries" WHERE "Url" <> $1"#)
                .bind(KEPT_ROW)
                .fetch_all(&self.schema.pool)
                .await
                .unwrap();
        let mut numbers: Vec<u32> = urls
            .iter()
            .map(|url| url.strip_prefix("/line/").unwrap().parse().unwrap())
            .collect();
        numbers.sort_unstable();
        numbers
    }

    pub async fn drop(self) {
        self.schema.drop().await;
    }
}
