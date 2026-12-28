// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! A named game's removal deletes the cache files of the URLs its downloads requested and keeps a file
//! another download still holds. Which downloads hold a file is decided by the datasource whose cache the
//! removal sweeps, by the Blizzard service name the removal names (any of them, and only that one), and by the
//! downloads that exist when the file is deleted, not only those read before a minutes-long sweep.
#![cfg(unix)]

mod ingest_run;

use std::ffi::CString;
use std::fs;
use std::os::unix::ffi::OsStrExt;
use std::os::unix::fs::OpenOptionsExt;
use std::path::{Path, PathBuf};
use std::process::Stdio;
use std::time::Duration;

use ingest_run::IngestSchema;
use lancache_processor::cache_utils;
use sqlx::PgPool;

const URL: &str = "/tpr/wow/data/ab/cd/abcd0011.index";
const REMOVED_KEY: &str = "wow_classic";
const OTHER_KEY: &str = "wow";

/// One download with one log row for `url`, as the import stores them.
async fn add_download(pool: &PgPool, service: &str, key: &str, datasource: &str, url: &str) {
    let id = ingest_run::insert_download(pool, service, key, datasource).await;
    ingest_run::insert_log_entry(pool, service, url, id, datasource).await;
}

/// The first slice's cache file of `url` and the header nginx writes at its start, with an object
/// small enough that the first slice is all of it.
fn first_slice(cache: &Path, service: &str, url: &str) -> (PathBuf, String) {
    let key = format!(
        "{}bytes=0-{}",
        cache_utils::object_key_base(service, url).expect("monolithic object key"),
        cache_utils::DEFAULT_SLICE_SIZE - 1
    );
    let path = cache_utils::cache_path_for_digest(cache, cache_utils::calculate_md5_digest(&key));
    fs::create_dir_all(path.parent().unwrap()).unwrap();
    (
        path,
        format!("\nKEY: {key}\nContent-Range: bytes 0-99/100\n\n"),
    )
}

/// Starts the Blizzard named remover for the removed game under `service` on `datasource`'s logs and cache.
fn start_remover(
    schema: &IngestSchema,
    temp: &Path,
    service: &str,
    datasource: &str,
) -> (tokio::process::Child, PathBuf) {
    let logs = temp.join("logs");
    fs::create_dir_all(&logs).unwrap();
    let stderr = temp.join("stderr.txt");
    let child = tokio::process::Command::new(env!("CARGO_BIN_EXE_cache_blizzard_remove"))
        .arg(&logs)
        .arg(temp.join("cache"))
        .arg("WoW Classic")
        .arg(temp.join("report.json"))
        .arg(temp.join("progress.json"))
        .arg("--game-key")
        .arg(REMOVED_KEY)
        .arg("--service")
        .arg(service)
        .arg("--slice-size")
        .arg(cache_utils::DEFAULT_SLICE_SIZE.to_string())
        .arg("--datasource")
        .arg(datasource)
        .arg("--skip-db-delete")
        .env("DATABASE_URL", schema.scoped_database_url())
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(fs::File::create(&stderr).unwrap())
        .spawn()
        .unwrap();
    (child, stderr)
}

/// Waits for the remover to exit and returns what it wrote to stderr.
async fn finish(mut child: tokio::process::Child, stderr: &Path) -> Result<String, String> {
    let status = match tokio::time::timeout(Duration::from_secs(60), child.wait()).await {
        Ok(Ok(status)) => status,
        Ok(Err(err)) => return Err(format!("waiting for the remover failed: {err}")),
        Err(_) => {
            let _ = child.kill().await;
            let _ = child.wait().await;
            return Err("the remover did not exit within 60 s".to_string());
        }
    };
    let log = fs::read_to_string(stderr)
        .map_err(|err| format!("reading remover stderr failed: {err}"))?;
    if !status.success() {
        return Err(format!("the remover failed:\n{log}"));
    }
    Ok(log)
}

/// The removed game's download in `alpha` requested a file that only another game's download in `beta`
/// also requested. `beta`'s file sits in `beta`'s own cache, so the removal of `alpha` deletes `alpha`'s copy.
#[tokio::test]
async fn a_url_only_another_datasources_download_holds_leaves_this_datasources_cache() {
    let schema = IngestSchema::create("named_keep_datasource_").await;
    add_download(&schema.pool, "blizzard", REMOVED_KEY, "alpha", URL).await;
    add_download(&schema.pool, "blizzard", OTHER_KEY, "beta", URL).await;
    let temp = tempfile::tempdir().unwrap();
    let (file, header) = first_slice(&temp.path().join("cache"), "blizzard", URL);
    fs::write(&file, header).unwrap();

    let (child, stderr) = start_remover(&schema, temp.path(), "blizzard", "alpha");
    let outcome = finish(child, &stderr).await;
    schema.drop().await;

    let log = outcome.unwrap_or_else(|err| panic!("{err}"));
    assert!(
        !file.exists(),
        "alpha's cache file for {URL} stayed although only beta's download holds that URL:\n{log}"
    );
}

/// Another product's download that requests the file while the removal sweeps holds it from then on, so the
/// file is kept whether that download was logged before the removal started or during its sweep.
#[tokio::test]
async fn a_download_logged_during_the_sweep_keeps_the_file_it_requested() {
    for logged_during_the_sweep in [false, true] {
        let schema = IngestSchema::create("named_keep_sweep_").await;
        add_download(&schema.pool, "blizzard", REMOVED_KEY, "alpha", URL).await;
        if !logged_during_the_sweep {
            add_download(&schema.pool, "blizzard", OTHER_KEY, "alpha", URL).await;
        }
        let temp = tempfile::tempdir().unwrap();
        let (file, header) = first_slice(&temp.path().join("cache"), "blizzard", URL);
        let mut fifo_error: Option<String> = None;
        if logged_during_the_sweep {
            // Seed one regular 1 MiB slice so the slice-size sample observes a single-size cache;
            // a FIFO is not a regular file, so an empty sample would run the sweep without opening slice 0.
            let (sample_file, sample_header) =
                first_slice(&temp.path().join("cache"), "steam", "/depot/1/chunk/sample");
            fs::write(&sample_file, sample_header).unwrap();
            // The sweep reads the first slice's header after it has read which downloads hold each URL and
            // before it deletes anything, so a FIFO there holds the sweep until the test answers it.
            let path = CString::new(file.as_os_str().as_bytes()).unwrap();
            let rc = unsafe { libc::mkfifo(path.as_ptr(), 0o644) };
            if rc != 0 {
                fifo_error = Some(format!("mkfifo failed with exit {rc}"));
            }
        } else {
            fs::write(&file, &header).unwrap();
        }

        let outcome = if let Some(err) = fifo_error {
            Err(err)
        } else {
            let (mut child, stderr) = start_remover(&schema, temp.path(), "blizzard", "alpha");
            if logged_during_the_sweep {
                let fifo = file.clone();
                let opened = tokio::time::timeout(
                    Duration::from_secs(60),
                    tokio::task::spawn_blocking(move || {
                        fs::OpenOptions::new().write(true).open(fifo)
                    }),
                )
                .await;
                let writer = match opened {
                    Ok(Ok(Ok(writer))) => Ok(writer),
                    Ok(Ok(Err(err))) => Err(format!("opening FIFO for {URL} failed: {err}")),
                    Ok(Err(err)) => Err(format!("FIFO open task panicked for {URL}: {err}")),
                    Err(_) => {
                        // Opening the read end frees the blocked writer thread before the test fails.
                        let _ = fs::OpenOptions::new()
                            .read(true)
                            .custom_flags(libc::O_NONBLOCK)
                            .open(&file);
                        Err(format!("the remover never read the first slice of {URL}"))
                    }
                };
                match writer {
                    Ok(mut writer) => {
                        add_download(&schema.pool, "blizzard", OTHER_KEY, "alpha", URL).await;
                        if let Err(err) = std::io::Write::write_all(&mut writer, header.as_bytes()) {
                            drop(writer);
                            let _ = child.kill().await;
                            let _ = child.wait().await;
                            Err(format!("writing FIFO header for {URL} failed: {err}"))
                        } else {
                            drop(writer);
                            finish(child, &stderr).await
                        }
                    }
                    Err(err) => {
                        let _ = child.kill().await;
                        let _ = child.wait().await;
                        Err(err)
                    }
                }
            } else {
                finish(child, &stderr).await
            }
        };
        schema.drop().await;

        let log = outcome.unwrap_or_else(|err| panic!("{err}"));
        assert!(
            file.symlink_metadata().is_ok(),
            "logged during the sweep: {logged_during_the_sweep}; the removal deleted the file of {URL}, which \
             another product's download holds:\n{log}"
        );
    }
}

/// A cache-domains list may name Blizzard's service `blizzard-eu` or `battlenet`; the import stores that name
/// on the download, and the Blizzard remover removes such a game's files as it does under `blizzard`.
#[tokio::test]
async fn a_game_stored_under_another_blizzard_service_name_is_removed_by_the_blizzard_remover() {
    for service in ["blizzard-eu", "battlenet"] {
        let schema = IngestSchema::create("named_blizzard_name_").await;
        add_download(&schema.pool, service, REMOVED_KEY, "alpha", URL).await;
        let temp = tempfile::tempdir().unwrap();
        let (file, header) = first_slice(&temp.path().join("cache"), service, URL);
        fs::write(&file, header).unwrap();

        let (child, stderr) = start_remover(&schema, temp.path(), service, "alpha");
        let outcome = finish(child, &stderr).await;
        schema.drop().await;

        let log = outcome.unwrap_or_else(|err| panic!("{err}"));
        assert!(
            !file.exists(),
            "the Blizzard remover kept the file of a game stored under '{service}':\n{log}"
        );
    }
}

/// One product logged under both `blizzard` and `blizzard-eu` shows as two cards, and removing one card removes only
/// that card's files: the other card keeps its rows, so its files have to stay with them.
#[tokio::test]
async fn removing_a_game_under_one_blizzard_service_name_keeps_its_files_under_another() {
    let schema = IngestSchema::create("named_blizzard_one_name_").await;
    add_download(&schema.pool, "blizzard", REMOVED_KEY, "alpha", URL).await;
    add_download(&schema.pool, "blizzard-eu", REMOVED_KEY, "alpha", URL).await;
    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    let (kept, kept_header) = first_slice(&cache, "blizzard", URL);
    fs::write(&kept, kept_header).unwrap();
    let (removed, removed_header) = first_slice(&cache, "blizzard-eu", URL);
    fs::write(&removed, removed_header).unwrap();

    let (child, stderr) = start_remover(&schema, temp.path(), "blizzard-eu", "alpha");
    let outcome = finish(child, &stderr).await;
    schema.drop().await;

    let log = outcome.unwrap_or_else(|err| panic!("{err}"));
    assert!(
        kept.exists() && !removed.exists(),
        "removing the 'blizzard-eu' card must delete its file and keep the 'blizzard' card's; \
         blizzard-eu file left: {}, blizzard file left: {}\n{log}",
        removed.exists(),
        kept.exists()
    );
}
