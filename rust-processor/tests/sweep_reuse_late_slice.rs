//! A removal that reuses its count's saved sweep still deletes a slice of the game's object that
//! a client request wrote after the count, while that request had not yet reached the access log.
#![cfg(unix)]

mod ingest_run;

use ingest_run::{
    run_blizzard_bin, write_slice, write_slice_zero, IngestSchema, BLIZZARD_URL, DATASOURCE,
    GAME_KEY,
};
use lancache_processor::cache_utils;

/// The count sweeps (slice 50 sits behind a hole) and saves its sweep. A request still in flight
/// then writes slice 60 behind the hole, with no log row yet. The removal reuses the saved sweep
/// and must delete slice 60 with the rest, since the game's log rows are purged with it.
#[tokio::test]
async fn delete_with_a_saved_sweep_removes_a_slice_written_after_the_count() {
    let schema = IngestSchema::create("sweep_late_slice_").await;
    let dl = ingest_run::insert_download(&schema.pool, "blizzard", GAME_KEY, DATASOURCE).await;
    ingest_run::insert_log_entry(&schema.pool, "blizzard", BLIZZARD_URL, dl, DATASOURCE).await;

    let temp = tempfile::tempdir().unwrap();
    let cache = temp.path().join("cache");
    let base =
        cache_utils::object_key_base("blizzard", BLIZZARD_URL).expect("monolithic object key");
    let slice_zero = write_slice_zero(&cache, &base, 61 * cache_utils::DEFAULT_SLICE_SIZE);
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
    assert!(
        sweep_path.exists(),
        "the count saved no sweep, so the delete cannot reuse one"
    );

    let slice_60 = write_slice(&cache, &base, 60);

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
        !slice_zero.exists(),
        "slice 0 of the removed object is still on disk"
    );
    assert!(
        !slice_50.exists(),
        "slice 50 of the removed object is still on disk"
    );
    assert!(
        !slice_60.exists(),
        "slice 60, written after the count by a request not yet in the log, is still on disk after the removal"
    );
}
