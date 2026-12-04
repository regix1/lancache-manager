//! A named or service count saves its KEY-header sweep residue so the removal that follows can
//! reuse it without reading the whole cache's headers a second time when nothing changed, and
//! falls back to a fresh sweep whenever metadata, log history, or the forward walk's claimed set
//! changed.
#![cfg(unix)]

mod ingest_run;

use std::fs;
use std::path::Path;
use std::process::Stdio;
use std::time::{Duration, SystemTime};

use ingest_run::{
    run_blizzard_bin, slice_key, write_slice, write_slice_zero, IngestSchema, BLIZZARD_URL,
    DATASOURCE, GAME_KEY,
};
use lancache_processor::cache_utils;
use lancache_processor::removal_core::SavedSweep;

const SERVICE_WSUS: &str = "wsus";
const WSUS_URL: &str = "/filestreamingservice/files/object";

async fn run_service_count_bin(
    schema: &IngestSchema,
    temp: &Path,
    service: &str,
    sweep_file: &Path,
) -> String {
    let logs = temp.join("logs");
    let cache = temp.join("cache");
    fs::create_dir_all(&logs).unwrap();
    fs::create_dir_all(&cache).unwrap();
    let stderr_path = temp.join("stderr-service-count.txt");

    let mut child = tokio::process::Command::new(env!("CARGO_BIN_EXE_cache_service_remove"))
        .arg(&logs)
        .arg(&cache)
        .arg(service)
        .arg(temp.join("service-count.json"))
        .arg(temp.join("service-progress.json"))
        .arg("--slice-size")
        .arg(cache_utils::DEFAULT_SLICE_SIZE.to_string())
        .arg("--datasource")
        .arg(DATASOURCE)
        .arg("--skip-db-delete")
        .arg("--count-only")
        .arg("--sweep-file")
        .arg(sweep_file)
        .env("DATABASE_URL", schema.scoped_database_url())
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(fs::File::create(&stderr_path).unwrap())
        .spawn()
        .unwrap();

    let status = match tokio::time::timeout(Duration::from_secs(60), child.wait()).await {
        Ok(status) => status.unwrap(),
        Err(_) => {
            child.kill().await.unwrap();
            panic!("cache_service_remove did not exit within 60 s");
        }
    };
    let log = fs::read_to_string(&stderr_path).unwrap();
    assert!(status.success(), "cache_service_remove failed:\n{log}");
    log
}

/// The count writes the saved sweep file when the sweep ran and does not write it when
/// `every_slice_claimed` skipped the sweep.
#[tokio::test]
async fn count_writes_sweep_file_only_when_sweep_runs() {
    let schema = IngestSchema::create("sweep_a_named_").await;
    let dl = ingest_run::insert_download(&schema.pool, "blizzard", GAME_KEY, DATASOURCE).await;
    let max_id =
        ingest_run::insert_log_entry(&schema.pool, "blizzard", BLIZZARD_URL, dl, DATASOURCE).await;

    // Sweep runs: slice 50 sits behind a hole past slice 0.
    let temp_sweep = tempfile::tempdir().unwrap();
    let base = cache_utils::object_key_base("blizzard", BLIZZARD_URL).expect("monolithic object key");
    write_slice_zero(
        &temp_sweep.path().join("cache"),
        &base,
        51 * cache_utils::DEFAULT_SLICE_SIZE,
    );
    write_slice(&temp_sweep.path().join("cache"), &base, 50);
    let sweep_path = temp_sweep.path().join("saved-sweep.json");

    run_blizzard_bin(
        &schema,
        temp_sweep.path(),
        true,
        "monolithic",
        Some(&sweep_path),
        false,
        true,
    )
    .await;

    assert!(sweep_path.exists(), "expected saved sweep file when sweep ran");
    let saved: SavedSweep =
        serde_json::from_slice(&fs::read(&sweep_path).unwrap()).expect("valid SavedSweep JSON");
    assert_eq!(saved.version, 2);
    assert!(saved.sweep_started_secs > 0);
    assert_eq!(saved.datasource, DATASOURCE);
    assert_eq!(saved.key_scheme, "monolithic");
    assert_eq!(saved.log_boundary, max_id);
    assert_eq!(saved.residue.len(), 1);

    // Gate skips sweep: complete 2-slice object on a single-size cache.
    let temp_skip = tempfile::tempdir().unwrap();
    write_slice_zero(
        &temp_skip.path().join("cache"),
        &base,
        2 * cache_utils::DEFAULT_SLICE_SIZE,
    );
    write_slice(&temp_skip.path().join("cache"), &base, 1);
    let skipped_path = temp_skip.path().join("skipped-sweep.json");

    run_blizzard_bin(
        &schema,
        temp_skip.path(),
        true,
        "monolithic",
        Some(&skipped_path),
        false,
        true,
    )
    .await;
    schema.drop().await;

    assert!(
        !skipped_path.exists(),
        "saved sweep file must not be written when the gate skipped the sweep"
    );
}

/// The service count records the highest seeded LogEntries Id as
/// `log_boundary`, not 0.
#[tokio::test]
async fn service_count_records_real_log_boundary_in_saved_sweep() {
    let schema = IngestSchema::create("sweep_a_service_").await;
    let dl = ingest_run::insert_download(&schema.pool, SERVICE_WSUS, "wsus", DATASOURCE).await;
    let _first =
        ingest_run::insert_log_entry(&schema.pool, SERVICE_WSUS, WSUS_URL, dl, DATASOURCE).await;
    let _second = ingest_run::insert_log_entry(
        &schema.pool,
        SERVICE_WSUS,
        "/filestreamingservice/files/other",
        dl,
        DATASOURCE,
    )
    .await;
    let highest =
        ingest_run::insert_log_entry(&schema.pool, SERVICE_WSUS, WSUS_URL, dl, DATASOURCE).await;
    assert!(highest > 0);

    let temp = tempfile::tempdir().unwrap();
    let base =
        cache_utils::object_key_base(SERVICE_WSUS, WSUS_URL).expect("monolithic object key");
    write_slice_zero(
        &temp.path().join("cache"),
        &base,
        51 * cache_utils::DEFAULT_SLICE_SIZE,
    );
    write_slice(&temp.path().join("cache"), &base, 50);
    let sweep_path = temp.path().join("service-sweep.json");

    run_service_count_bin(&schema, temp.path(), SERVICE_WSUS, &sweep_path).await;
    schema.drop().await;

    let saved: SavedSweep =
        serde_json::from_slice(&fs::read(&sweep_path).unwrap()).expect("valid SavedSweep JSON");
    assert_eq!(saved.log_boundary, highest);
    assert_eq!(saved.residue.len(), 1);
}

/// The delete reuses a valid saved sweep when no newer log rows arrived: residue is deleted,
/// the saved sweep is not rejected, and a pre-count file omitted from the saved residue is not
/// reopened by the mtime-filtered tail scan.
#[tokio::test]
async fn delete_reuses_saved_sweep_when_nothing_changed() {
    let schema = IngestSchema::create("sweep_b_").await;
    let dl = ingest_run::insert_download(&schema.pool, "blizzard", GAME_KEY, DATASOURCE).await;
    ingest_run::insert_log_entry(&schema.pool, "blizzard", BLIZZARD_URL, dl, DATASOURCE).await;

    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    let base = cache_utils::object_key_base("blizzard", BLIZZARD_URL).expect("monolithic object key");
    let slice_zero = write_slice_zero(&cache, &base, 51 * cache_utils::DEFAULT_SLICE_SIZE);
    let slice_50 = write_slice(&cache, &base, 50);
    let sweep_path = temp.path().join("saved-sweep.json");

    run_blizzard_bin(
        &schema,
        temp.path(),
        true,
        "monolithic",
        Some(&sweep_path),
        false,
        true,
    )
    .await;

    // A file carrying an mtime well before the count started is skipped by the reuse tail scan,
    // proving the saved sweep was reused without re-reading pre-count file headers.
    let slice_60 = write_slice(&cache, &base, 60);
    fs::File::options()
        .write(true)
        .open(&slice_60)
        .unwrap()
        .set_modified(SystemTime::now() - Duration::from_secs(60))
        .unwrap();

    let (_, log) = run_blizzard_bin(
        &schema,
        temp.path(),
        false,
        "monolithic",
        Some(&sweep_path),
        false,
        true,
    )
    .await;
    schema.drop().await;

    assert!(!slice_zero.exists(), "walked slice 0 must be deleted");
    assert!(!slice_50.exists(), "saved residue slice 50 must be deleted");
    assert!(
        !log.contains("Ignoring saved sweep") && !log.contains("Saved sweep claimed set changed"),
        "expected saved sweep reuse without fallback:\n{log}"
    );
    assert!(
        slice_60.exists(),
        "pre-count slice 60 should stay when the saved sweep is reused without reading old headers"
    );
    assert!(
        sweep_path.exists(),
        "Rust delete must not delete the saved sweep file"
    );
}

/// A log row arriving after the count's boundary for one of the removal's objects forces
/// a fresh sweep, which deletes the new slice.
#[tokio::test]
async fn delete_sweeps_again_when_newer_log_row_arrives_for_object() {
    let schema = IngestSchema::create("sweep_c_").await;
    let dl = ingest_run::insert_download(&schema.pool, "blizzard", GAME_KEY, DATASOURCE).await;
    ingest_run::insert_log_entry(&schema.pool, "blizzard", BLIZZARD_URL, dl, DATASOURCE).await;

    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    let base = cache_utils::object_key_base("blizzard", BLIZZARD_URL).expect("monolithic object key");
    let slice_zero = write_slice_zero(&cache, &base, 51 * cache_utils::DEFAULT_SLICE_SIZE);
    let slice_50 = write_slice(&cache, &base, 50);
    let sweep_path = temp.path().join("saved-sweep.json");

    run_blizzard_bin(
        &schema,
        temp.path(),
        true,
        "monolithic",
        Some(&sweep_path),
        false,
        true,
    )
    .await;

    let slice_60 = write_slice(&cache, &base, 60);
    fs::File::options()
        .write(true)
        .open(&slice_60)
        .unwrap()
        .set_modified(SystemTime::now() - Duration::from_secs(60))
        .unwrap();
    // Different query string, same cache key base: must still invalidate the saved sweep.
    ingest_run::insert_log_entry(
        &schema.pool,
        "blizzard",
        &format!("{BLIZZARD_URL}?token=late"),
        dl,
        DATASOURCE,
    )
    .await;

    run_blizzard_bin(
        &schema,
        temp.path(),
        false,
        "monolithic",
        Some(&sweep_path),
        false,
        true,
    )
    .await;
    schema.drop().await;

    assert!(!slice_zero.exists());
    assert!(!slice_50.exists());
    assert!(
        !slice_60.exists(),
        "newer log row past boundary must force a fresh sweep and delete slice 60"
    );
}

/// A saved sweep whose version, datasource, cache_dir, key_scheme, slice_sizes, or
/// objects differ — or that is missing or unreadable — is ignored and a fresh sweep deletes slice 60.
#[tokio::test]
async fn delete_sweeps_again_when_saved_sweep_fields_differ_or_file_is_invalid() {
    let cases: &[(&str, fn(&Path))] = &[
        ("version", |p| {
            let mut s: SavedSweep = serde_json::from_slice(&fs::read(p).unwrap()).unwrap();
            s.version = 99;
            fs::write(p, serde_json::to_vec(&s).unwrap()).unwrap();
        }),
        ("datasource", |p| {
            let mut s: SavedSweep = serde_json::from_slice(&fs::read(p).unwrap()).unwrap();
            s.datasource = "other".to_string();
            fs::write(p, serde_json::to_vec(&s).unwrap()).unwrap();
        }),
        ("cache_dir", |p| {
            let mut s: SavedSweep = serde_json::from_slice(&fs::read(p).unwrap()).unwrap();
            s.cache_dir = "/other/cache".to_string();
            fs::write(p, serde_json::to_vec(&s).unwrap()).unwrap();
        }),
        ("key_scheme", |p| {
            let mut s: SavedSweep = serde_json::from_slice(&fs::read(p).unwrap()).unwrap();
            s.key_scheme = "bare_metal".to_string();
            fs::write(p, serde_json::to_vec(&s).unwrap()).unwrap();
        }),
        ("slice_sizes", |p| {
            let mut s: SavedSweep = serde_json::from_slice(&fs::read(p).unwrap()).unwrap();
            s.slice_sizes = vec![2 * cache_utils::DEFAULT_SLICE_SIZE];
            fs::write(p, serde_json::to_vec(&s).unwrap()).unwrap();
        }),
        ("objects", |p| {
            let mut s: SavedSweep = serde_json::from_slice(&fs::read(p).unwrap()).unwrap();
            s.objects = "00000000000000000000000000000000".to_string();
            fs::write(p, serde_json::to_vec(&s).unwrap()).unwrap();
        }),
        ("unreadable_json", |p| {
            fs::write(p, b"{not valid json").unwrap();
        }),
        ("missing_file", |p| {
            fs::remove_file(p).unwrap();
        }),
    ];

    for (label, mutate) in cases {
        let schema = IngestSchema::create(&format!("sweep_d_{label}_")).await;
        let dl = ingest_run::insert_download(&schema.pool, "blizzard", GAME_KEY, DATASOURCE).await;
        ingest_run::insert_log_entry(&schema.pool, "blizzard", BLIZZARD_URL, dl, DATASOURCE).await;

        let temp = tempfile::tempdir().unwrap();
        let cache = temp.path().join("cache");
        let base =
            cache_utils::object_key_base("blizzard", BLIZZARD_URL).expect("monolithic object key");
        write_slice_zero(&cache, &base, 51 * cache_utils::DEFAULT_SLICE_SIZE);
        write_slice(&cache, &base, 50);
        let sweep_path = temp.path().join("saved-sweep.json");

        run_blizzard_bin(
            &schema,
            temp.path(),
            true,
            "monolithic",
            Some(&sweep_path),
            false,
            true,
        )
        .await;

        let slice_60 = write_slice(&cache, &base, 60);
        fs::File::options()
        .write(true)
        .open(&slice_60)
        .unwrap()
        .set_modified(SystemTime::now() - Duration::from_secs(60))
        .unwrap();
        mutate(&sweep_path);

        run_blizzard_bin(
            &schema,
            temp.path(),
            false,
            "monolithic",
            Some(&sweep_path),
            false,
            true,
        )
        .await;
        schema.drop().await;

        assert!(
            !slice_60.exists(),
            "case '{label}': expected fresh sweep to delete slice 60"
        );
    }
}

/// A residue entry in the saved sweep whose key base is outside the delete's object set
/// is skipped without panicking and leaves that file untouched on disk.
#[tokio::test]
async fn saved_residue_outside_object_set_is_skipped_without_panic() {
    let schema = IngestSchema::create("sweep_e_").await;
    let dl = ingest_run::insert_download(&schema.pool, "blizzard", GAME_KEY, DATASOURCE).await;
    ingest_run::insert_log_entry(&schema.pool, "blizzard", BLIZZARD_URL, dl, DATASOURCE).await;

    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    let base = cache_utils::object_key_base("blizzard", BLIZZARD_URL).expect("monolithic object key");
    let slice_zero = write_slice_zero(&cache, &base, 51 * cache_utils::DEFAULT_SLICE_SIZE);
    let slice_50 = write_slice(&cache, &base, 50);
    let sweep_path = temp.path().join("saved-sweep.json");

    run_blizzard_bin(
        &schema,
        temp.path(),
        true,
        "monolithic",
        Some(&sweep_path),
        false,
        true,
    )
    .await;

    let foreign_base =
        cache_utils::object_key_base("blizzard", "/tpr/wow/data/ff/ff/foreign.index")
            .expect("monolithic object key");
    let foreign_key = slice_key(&foreign_base, cache_utils::DEFAULT_SLICE_SIZE, 0);
    let foreign_digest = cache_utils::calculate_md5_digest(&foreign_key);
    let foreign_path = write_slice(&cache, &foreign_base, 0);

    let mut saved: SavedSweep = serde_json::from_slice(&fs::read(&sweep_path).unwrap()).unwrap();
    saved
        .residue
        .push((format!("{foreign_digest:032x}"), foreign_key));
    fs::write(&sweep_path, serde_json::to_vec(&saved).unwrap()).unwrap();

    run_blizzard_bin(
        &schema,
        temp.path(),
        false,
        "monolithic",
        Some(&sweep_path),
        false,
        true,
    )
    .await;
    schema.drop().await;

    assert!(!slice_zero.exists());
    assert!(!slice_50.exists());
    assert!(
        foreign_path.exists(),
        "residue entry outside the removal's objects must be skipped and kept on disk"
    );
}

/// Under bare-metal, a saved residue file whose embedded KEY header was replaced with
/// another key is skipped by the deletion KEY check and not deleted.
#[tokio::test]
async fn bare_metal_saved_residue_with_replaced_key_is_skipped() {
    let schema = IngestSchema::create("sweep_f_").await;
    let dl = ingest_run::insert_download(&schema.pool, "blizzard", GAME_KEY, DATASOURCE).await;
    ingest_run::insert_log_entry(&schema.pool, "blizzard", BLIZZARD_URL, dl, DATASOURCE).await;

    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    let base = cache_utils::bare_metal_object_key_base("blizzard", BLIZZARD_URL).unwrap();
    let slice_zero = write_slice_zero(&cache, &base, 51 * cache_utils::DEFAULT_SLICE_SIZE);
    let slice_50 = write_slice(&cache, &base, 50);
    let sweep_path = temp.path().join("saved-sweep-bare.json");

    run_blizzard_bin(
        &schema,
        temp.path(),
        true,
        "bare_metal",
        Some(&sweep_path),
        false,
        true,
    )
    .await;

    // Replace the file's embedded KEY header so the bare-metal deletion gate must refuse it.
    fs::write(&slice_50, "\nKEY: lancache-blizzard/other/replaced\nbody").unwrap();

    let (status, log) = run_blizzard_bin(
        &schema,
        temp.path(),
        false,
        "bare_metal",
        Some(&sweep_path),
        false,
        false,
    )
    .await;
    schema.drop().await;

    assert!(
        !status.success(),
        "bare-metal verification skip must fail closed:\n{log}"
    );
    assert!(!slice_zero.exists(), "verified slice 0 should be deleted");
    assert!(
        slice_50.exists(),
        "bare-metal residue file whose KEY header changed must not be deleted"
    );
}

/// A count canceled before the collector returns writes no saved sweep file.
#[tokio::test]
async fn canceled_count_writes_no_saved_sweep_file() {
    let schema = IngestSchema::create("sweep_g_").await;
    let dl = ingest_run::insert_download(&schema.pool, "blizzard", GAME_KEY, DATASOURCE).await;
    ingest_run::insert_log_entry(&schema.pool, "blizzard", BLIZZARD_URL, dl, DATASOURCE).await;

    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    let base = cache_utils::object_key_base("blizzard", BLIZZARD_URL).expect("monolithic object key");
    write_slice_zero(&cache, &base, 51 * cache_utils::DEFAULT_SLICE_SIZE);
    write_slice(&cache, &base, 50);
    let sweep_path = temp.path().join("canceled-sweep.json");

    run_blizzard_bin(
        &schema,
        temp.path(),
        true,
        "monolithic",
        Some(&sweep_path),
        true,
        true,
    )
    .await;
    schema.drop().await;

    assert!(
        !sweep_path.exists(),
        "a canceled count must not write a saved sweep file"
    );
}

/// An eviction hole punched in the walked chain between count and delete changes the
/// claimed digest hash, forcing a fresh sweep that deletes the stranded tail slices.
#[tokio::test]
async fn eviction_hole_in_walked_chain_forces_resweep_and_deletes_tail_slices() {
    let schema = IngestSchema::create("sweep_h_").await;
    let dl = ingest_run::insert_download(&schema.pool, "blizzard", GAME_KEY, DATASOURCE).await;
    ingest_run::insert_log_entry(&schema.pool, "blizzard", BLIZZARD_URL, dl, DATASOURCE).await;

    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    let base = cache_utils::object_key_base("blizzard", BLIZZARD_URL).expect("monolithic object key");
    let slice_zero = write_slice_zero(&cache, &base, 51 * cache_utils::DEFAULT_SLICE_SIZE);
    let mut walked_slices = vec![slice_zero];
    for idx in 1..=20 {
        walked_slices.push(write_slice(&cache, &base, idx));
    }
    let slice_50 = write_slice(&cache, &base, 50);
    let sweep_path = temp.path().join("hole-sweep.json");

    run_blizzard_bin(
        &schema,
        temp.path(),
        true,
        "monolithic",
        Some(&sweep_path),
        false,
        true,
    )
    .await;

    // Evict slices 2..=9 (8 consecutive misses), stranding slices 10..=20 behind a new hole.
    for path in &walked_slices[2..=9] {
        fs::remove_file(path).unwrap();
    }

    run_blizzard_bin(
        &schema,
        temp.path(),
        false,
        "monolithic",
        Some(&sweep_path),
        false,
        true,
    )
    .await;
    schema.drop().await;

    assert!(!walked_slices[0].exists());
    assert!(!walked_slices[1].exists());
    for idx in 10..=20 {
        assert!(
            !walked_slices[idx].exists(),
            "slice {idx} behind the new eviction hole must be deleted by the resweep"
        );
    }
    assert!(!slice_50.exists(), "residue slice 50 must be deleted");
}

/// Two logged URLs sharing one cache key base plus a non-empty residue still match the
/// saved claimed hash and reuse the saved sweep without re-reading pre-count file headers.
#[tokio::test]
async fn two_urls_sharing_key_base_with_residue_reuse_saved_sweep() {
    let schema = IngestSchema::create("sweep_i_").await;
    let dl = ingest_run::insert_download(&schema.pool, "blizzard", GAME_KEY, DATASOURCE).await;
    ingest_run::insert_log_entry(
        &schema.pool,
        "blizzard",
        &format!("{BLIZZARD_URL}?token=first"),
        dl,
        DATASOURCE,
    )
    .await;
    ingest_run::insert_log_entry(
        &schema.pool,
        "blizzard",
        &format!("{BLIZZARD_URL}?token=second"),
        dl,
        DATASOURCE,
    )
    .await;

    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    let base = cache_utils::object_key_base("blizzard", BLIZZARD_URL).expect("monolithic object key");
    let slice_zero = write_slice_zero(&cache, &base, 51 * cache_utils::DEFAULT_SLICE_SIZE);
    let slice_50 = write_slice(&cache, &base, 50);
    let sweep_path = temp.path().join("shared-base-sweep.json");

    run_blizzard_bin(
        &schema,
        temp.path(),
        true,
        "monolithic",
        Some(&sweep_path),
        false,
        true,
    )
    .await;

    let slice_60 = write_slice(&cache, &base, 60);
    fs::File::options()
        .write(true)
        .open(&slice_60)
        .unwrap()
        .set_modified(SystemTime::now() - Duration::from_secs(60))
        .unwrap();

    let (_, log) = run_blizzard_bin(
        &schema,
        temp.path(),
        false,
        "monolithic",
        Some(&sweep_path),
        false,
        true,
    )
    .await;
    schema.drop().await;

    assert!(!slice_zero.exists());
    assert!(!slice_50.exists());
    assert!(
        !log.contains("Ignoring saved sweep") && !log.contains("Saved sweep claimed set changed"),
        "expected saved sweep reuse without fallback:\n{log}"
    );
    assert!(
        slice_60.exists(),
        "pre-count slice 60 should stay when two URLs sharing a base reuse the saved sweep"
    );
}
