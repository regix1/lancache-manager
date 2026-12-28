// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

//! Epic game removal and whole-service cache removal must honor `--newest-log-entry-id` and
//! reread `late_holders` between deletion batches so cache files requested by downloads logged
//! after the removal's cut stay on disk while older files are deleted.

use std::fs;
use std::path::Path;
use std::process::Command;
use std::str::FromStr;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::Arc;

use lancache_processor::cache_utils;
use sqlx::postgres::{PgConnectOptions, PgPool, PgPoolOptions};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};

const DATASOURCE: &str = "alpha";
const SLICE_SIZE: &str = "1048576";
const TOTAL_URLS: usize = 1030;

fn test_database_url() -> String {
    std::env::var("LANCACHE_TEST_DATABASE_URL")
        .or_else(|_| std::env::var("DATABASE_URL"))
        .expect("set LANCACHE_TEST_DATABASE_URL or DATABASE_URL")
}

#[derive(Clone, Copy)]
enum RemoverKind {
    EpicGame,
    WholeService,
}

impl RemoverKind {
    fn label(self) -> &'static str {
        match self {
            Self::EpicGame => "cache_epic_remove",
            Self::WholeService => "cache_service_remove",
        }
    }

    fn service(self) -> &'static str {
        match self {
            Self::EpicGame => "epicgames",
            Self::WholeService => "wsus",
        }
    }

    fn url_for(self, index: usize) -> String {
        match self {
            Self::EpicGame => format!("/Builds/Fortnite/CloudDir/chunk-{index:04}.chunk"),
            Self::WholeService => format!("/c/msdownload/update/software/pkg-{index:04}.cab"),
        }
    }
}

async fn start_late_holder_proxy(
    upstream_addr: String,
    pool: PgPool,
    kind: RemoverKind,
) -> (u16, tokio::task::JoinHandle<()>) {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = listener.local_addr().unwrap().port();
    let late_queries_seen = Arc::new(AtomicUsize::new(0));

    let handle = tokio::spawn(async move {
        while let Ok((mut client, _)) = listener.accept().await {
            let upstream_addr = upstream_addr.clone();
            let pool = pool.clone();
            let seen = Arc::clone(&late_queries_seen);
            tokio::spawn(async move {
                let Ok(mut server) = TcpStream::connect(&upstream_addr).await else {
                    return;
                };
                let (mut client_read, mut client_write) = client.split();
                let (mut server_read, mut server_write) = server.split();

                let to_server = async {
                    let mut buf = [0u8; 8192];
                    while let Ok(n) = client_read.read(&mut buf).await {
                        if n == 0 {
                            break;
                        }
                        let packet = &buf[..n];
                        // Hold the second late-holder query (batch 1, after 1024 paths) until new
                        // log entries are committed for url_1..url_1029 so batch 1 must reread them.
                        if twoway_contains(packet, b"WHERE \"Id\" > $1") {
                            let count = seen.fetch_add(1, Ordering::SeqCst) + 1;
                            if count == 2 {
                                insert_mid_sweep_late_holders(&pool, kind).await;
                            }
                        }
                        if server_write.write_all(packet).await.is_err() {
                            break;
                        }
                    }
                };

                let to_client = async {
                    let mut buf = [0u8; 8192];
                    while let Ok(n) = server_read.read(&mut buf).await {
                        if n == 0 {
                            break;
                        }
                        if client_write.write_all(&buf[..n]).await.is_err() {
                            break;
                        }
                    }
                };

                tokio::select! {
                    _ = to_server => {}
                    _ = to_client => {}
                }
            });
        }
    });

    (port, handle)
}

fn twoway_contains(haystack: &[u8], needle: &[u8]) -> bool {
    haystack
        .windows(needle.len())
        .any(|window| window == needle)
}

async fn insert_mid_sweep_late_holders(pool: &PgPool, kind: RemoverKind) {
    let urls: Vec<String> = (1..TOTAL_URLS).map(|index| kind.url_for(index)).collect();
    let ids: Vec<i64> = (0..urls.len())
        .map(|offset| (TOTAL_URLS as i64) + 2 + (offset as i64))
        .collect();
    sqlx::query(
        r#"INSERT INTO "LogEntries" ("Id", "Service", "Url", "BytesServed", "DownloadId", "Datasource")
           SELECT id, $1, url, 5, 2, $2
           FROM UNNEST($3::bigint[], $4::text[]) AS t(id, url)"#,
    )
    .bind(kind.service())
    .bind(DATASOURCE)
    .bind(&ids)
    .bind(&urls)
    .execute(pool)
    .await
    .unwrap();
}

fn write_whole_cache_file(cache_dir: &Path, service: &str, url: &str) -> std::path::PathBuf {
    let path = cache_utils::calculate_cache_path_no_range(cache_dir, service, url);
    fs::create_dir_all(path.parent().unwrap()).unwrap();
    fs::write(&path, b"cache").unwrap();
    path
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn epic_and_service_removals_keep_cache_files_of_downloads_logged_after_the_cut() {
    let database_url = test_database_url();
    let base_options = PgConnectOptions::from_str(&database_url).expect("parse test database URL");
    let upstream_addr = format!("{}:{}", base_options.get_host(), base_options.get_port());
    let mut wrong: Vec<String> = Vec::new();

    for kind in [RemoverKind::EpicGame, RemoverKind::WholeService] {
        let temp = tempfile::tempdir().unwrap();
        let cache = temp.path().join("cache");
        let logs = temp.path().join("logs");
        fs::create_dir_all(&cache).unwrap();
        fs::create_dir_all(&logs).unwrap();

        let mut paths = Vec::with_capacity(TOTAL_URLS);
        for index in 0..TOTAL_URLS {
            let url = kind.url_for(index);
            paths.push(write_whole_cache_file(&cache, kind.service(), &url));
        }

        let schema = format!("late_holders_{}", uuid::Uuid::new_v4().simple());
        let admin = PgPoolOptions::new()
            .max_connections(1)
            .connect_with(base_options.clone())
            .await
            .expect("connect to test database");
        sqlx::query(&format!(r#"CREATE SCHEMA "{schema}""#))
            .execute(&admin)
            .await
            .unwrap();

        let pool = PgPoolOptions::new()
            .max_connections(2)
            .connect_with(base_options.clone().options([("search_path", schema.as_str())]))
            .await
            .unwrap();
        sqlx::raw_sql(
            r#"
            CREATE TABLE "Downloads" (
                "Id" BIGINT PRIMARY KEY,
                "EpicAppId" TEXT,
                "Service" TEXT NOT NULL,
                "Datasource" TEXT NOT NULL
            );
            CREATE TABLE "LogEntries" (
                "Id" BIGINT PRIMARY KEY,
                "Service" TEXT NOT NULL,
                "Url" TEXT NOT NULL,
                "BytesServed" BIGINT NOT NULL,
                "DownloadId" BIGINT,
                "Datasource" TEXT NOT NULL,
                "HttpRange" TEXT
            );
            "#,
        )
        .execute(&pool)
        .await
        .unwrap();

        let epic_app_id = match kind {
            RemoverKind::EpicGame => Some("Fortnite"),
            RemoverKind::WholeService => None,
        };
        for download_id in [1_i64, 2_i64] {
            sqlx::query(r#"INSERT INTO "Downloads" VALUES ($1, $2, $3, $4)"#)
                .bind(download_id)
                .bind(epic_app_id)
                .bind(kind.service())
                .bind(DATASOURCE)
                .execute(&pool)
                .await
                .unwrap();
        }

        let initial_urls: Vec<String> = (0..TOTAL_URLS).map(|index| kind.url_for(index)).collect();
        let initial_ids: Vec<i64> = (1..=(TOTAL_URLS as i64)).collect();
        sqlx::query(
            r#"INSERT INTO "LogEntries" ("Id", "Service", "Url", "BytesServed", "DownloadId", "Datasource")
               SELECT id, $1, url, 5, 1, $2
               FROM UNNEST($3::bigint[], $4::text[]) AS t(id, url)"#,
        )
        .bind(kind.service())
        .bind(DATASOURCE)
        .bind(&initial_ids)
        .bind(&initial_urls)
        .execute(&pool)
        .await
        .unwrap();

        let boundary = TOTAL_URLS as i64;
        // URL 0 is logged after `boundary` before the remover even starts, testing `--newest-log-entry-id`.
        sqlx::query(
            r#"INSERT INTO "LogEntries" ("Id", "Service", "Url", "BytesServed", "DownloadId", "Datasource")
               VALUES ($1, $2, $3, 5, 2, $4)"#,
        )
        .bind(boundary + 1)
        .bind(kind.service())
        .bind(kind.url_for(0))
        .bind(DATASOURCE)
        .execute(&pool)
        .await
        .unwrap();

        let (proxy_port, proxy_task) =
            start_late_holder_proxy(upstream_addr.clone(), pool.clone(), kind).await;
        let proxy_url = replace_host_port(&database_url, "127.0.0.1", proxy_port);
        let separator = if proxy_url.contains('?') { '&' } else { '?' };
        let scoped_proxy_url = format!("{proxy_url}{separator}options=-csearch_path%3D{schema}");

        let report_path = temp.path().join("report.json");
        let progress_path = temp.path().join("progress.json");
        let mut command = match kind {
            RemoverKind::EpicGame => {
                let mut cmd = Command::new(env!("CARGO_BIN_EXE_cache_epic_remove"));
                cmd.arg("--epic-app-id").arg("Fortnite");
                cmd
            }
            RemoverKind::WholeService => Command::new(env!("CARGO_BIN_EXE_cache_service_remove")),
        };
        command
            .arg("--slice-size")
            .arg(SLICE_SIZE)
            .arg("--skip-db-delete")
            .arg("--datasource")
            .arg(DATASOURCE)
            .arg(format!("--newest-log-entry-id={boundary}"))
            .arg("--")
            .arg(&logs)
            .arg(&cache)
            .arg(match kind {
                RemoverKind::EpicGame => "Fortnite",
                RemoverKind::WholeService => kind.service(),
            })
            .arg(&report_path)
            .arg(&progress_path)
            .env("DATABASE_URL", scoped_proxy_url);

        let output = tokio::task::spawn_blocking(move || command.output().unwrap())
            .await
            .unwrap();

        proxy_task.abort();
        pool.close().await;
        sqlx::query(&format!(r#"DROP SCHEMA "{schema}" CASCADE"#))
            .execute(&admin)
            .await
            .unwrap();
        admin.close().await;

        let stderr = String::from_utf8_lossy(&output.stderr);
        if !output.status.success() {
            wrong.push(format!(
                "{}: exited {:?}: {}",
                kind.label(),
                output.status.code(),
                stderr.trim()
            ));
            continue;
        }

        let url_zero_kept = paths[0].exists();
        let total_kept = paths.iter().filter(|path| path.exists()).count();
        // Batch 0 walks 1024 paths (keeping url_0 and deleting 1023); batch 1 walks the remaining
        // 6 paths after the mid-sweep late_holders reread and must keep all 6 (7 kept in total).
        if !url_zero_kept || total_kept != 7 {
            wrong.push(format!(
                "{}: url_zero_kept={url_zero_kept}, total_kept={total_kept} (expected 7 of {TOTAL_URLS}: 1 from --newest-log-entry-id plus 6 from batch-1 late_holders reread)",
                kind.label()
            ));
        }
    }

    assert!(
        wrong.is_empty(),
        "Epic or service cache removal deleted cache files held by downloads logged after the cut:\n{}",
        wrong.join("\n")
    );
}

fn replace_host_port(database_url: &str, host: &str, port: u16) -> String {
    let scheme_end = database_url.find("://").expect("URL scheme") + 3;
    let rest = &database_url[scheme_end..];
    let authority_end = rest.find('/').unwrap_or(rest.len());
    let authority = &rest[..authority_end];
    let host_start = authority.rfind('@').map(|idx| idx + 1).unwrap_or(0);
    format!(
        "{}{}{host}:{port}{}",
        &database_url[..scheme_end],
        &authority[..host_start],
        &rest[authority_end..]
    )
}
