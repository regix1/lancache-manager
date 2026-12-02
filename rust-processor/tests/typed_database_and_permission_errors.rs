//! `log_processor` must classify a mid-ingest lost connection (`sqlx::Error::Io`) as
//! `database_error` rather than a broken log file, and `log_purge` must classify errors by
//! `io::ErrorKind::PermissionDenied` rather than matching `"Permission denied"` in error text.

mod ingest_run;

use std::collections::HashSet;
use std::fs;
use std::process::Command;
use std::str::FromStr;

use ingest_run::IngestSchema;
use lancache_processor::log_purge;
use sqlx::postgres::PgConnectOptions;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, TcpStream};

async fn start_drop_on_ingest_proxy(upstream_addr: String) -> (u16, tokio::task::JoinHandle<()>) {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = listener.local_addr().unwrap().port();

    let handle = tokio::spawn(async move {
        while let Ok((mut client, _)) = listener.accept().await {
            let upstream_addr = upstream_addr.clone();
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
                        // Allow pool startup and initial empty-table probe to pass, then drop the
                        // TCP connection mid-query as soon as the processor inserts into Downloads.
                        if packet
                            .windows(b"INSERT INTO \"Downloads\"".len())
                            .any(|window| window == b"INSERT INTO \"Downloads\"")
                        {
                            break;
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

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn lost_database_connection_and_non_permission_check_failure_are_classified_by_type() {
    let mut wrong: Vec<String> = Vec::new();

    // 1. Mid-ingest dropped PostgreSQL socket produces sqlx::Error::Io ("unexpected end of file").
    let schema = IngestSchema::create("typed_db_err_").await;
    let scoped_url = schema.scoped_database_url();
    let options = PgConnectOptions::from_str(&scoped_url).expect("parse scoped database URL");
    let upstream_addr = format!("{}:{}", options.get_host(), options.get_port());
    let (proxy_port, proxy_task) = start_drop_on_ingest_proxy(upstream_addr.clone()).await;
    let proxy_url = scoped_url.replacen(&upstream_addr, &format!("127.0.0.1:{proxy_port}"), 1);

    let temp = tempfile::tempdir().unwrap();
    let logs = temp.path().join("logs");
    fs::create_dir_all(&logs).unwrap();
    fs::write(
        logs.join("access.log"),
        "[steam] 10.0.2.9 / - - - [03/Jan/2026:12:00:00 +0000] \"GET /depot/480/chunk/1111111111111111111111111111111111111111 HTTP/1.1\" 200 64 \"-\" \"Valve/Steam HTTP Client 1.0\" \"MISS\" \"lancache.steamcontent.com\" \"-\"\n",
    )
    .unwrap();
    let positions = temp.path().join("positions.json");
    fs::write(&positions, r#"{"schema_version":1,"sources":{}}"#).unwrap();
    let progress_path = temp.path().join("progress.json");

    let run_progress = progress_path.clone();
    let run_logs = logs.clone();
    let run_positions = positions.clone();
    let _output = tokio::task::spawn_blocking(move || {
        Command::new(env!("CARGO_BIN_EXE_log_processor"))
            .arg(&run_logs)
            .arg(&run_progress)
            .arg("0")
            .arg("default")
            .arg(&run_positions)
            .env("DATABASE_URL", proxy_url)
            .env("TZ", "UTC")
            .output()
            .unwrap()
    })
    .await
    .unwrap();

    proxy_task.abort();
    schema.drop().await;

    let progress: serde_json::Value =
        serde_json::from_slice(&fs::read(&progress_path).unwrap()).expect("read progress.json");
    let database_error = progress["database_error"].as_str();
    if database_error.is_none() {
        wrong.push(format!(
            "log_processor left database_error={:?} on a dropped database connection (files_with_errors={})",
            progress["database_error"], progress["files_with_errors"]
        ));
    }

    // 2. A publication-check failure on a path containing "Permission denied" has no io::ErrorKind::PermissionDenied.
    let purge_temp = tempfile::tempdir().unwrap();
    let misleading_logs = purge_temp.path().join("Permission denied").join("logs");
    fs::create_dir_all(&misleading_logs).unwrap();
    fs::write(
        misleading_logs.join("access.log"),
        "[steam] 10.0.2.9 / - - - [03/Jan/2026:12:00:00 +0000] \"GET /depot/480/chunk/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa HTTP/1.1\" 200 64 \"-\" \"Valve/Steam HTTP Client 1.0\" \"HIT\" \"lancache.steamcontent.com\" \"-\"\n",
    )
    .unwrap();
    let check_path = purge_temp.path().join("check.json");
    let result_path = purge_temp.path().join("result.json");
    fs::write(&check_path, r#"{"valid":true,"files":[]}"#).unwrap();

    std::env::set_var("LANCACHE_LOG_CHECK", &check_path);
    std::env::set_var("LANCACHE_LOG_RESULT", &result_path);
    let outcome = log_purge::remove_log_entries_for_game(
        &misleading_logs,
        &HashSet::new(),
        &HashSet::from([480_u32]),
        None,
        None,
        None,
        false,
    );
    std::env::remove_var("LANCACHE_LOG_CHECK");
    std::env::remove_var("LANCACHE_LOG_RESULT");

    let outcome = outcome.expect("purge returns outcome recording file errors");
    if outcome.permission_errors != 0 || outcome.other_errors != 1 {
        wrong.push(format!(
            "log_purge counted a non-permission publication-check error under 'Permission denied' path as permission_errors={}, other_errors={} (expected 0 and 1)",
            outcome.permission_errors, outcome.other_errors
        ));
    }

    assert!(
        wrong.is_empty(),
        "errors were classified by English substring text instead of typed database and permission errors:\n{}",
        wrong.join("\n")
    );
}
