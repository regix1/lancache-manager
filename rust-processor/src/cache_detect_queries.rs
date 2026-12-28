// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

use anyhow::{Context, Result};
use futures_util::TryStreamExt;
use sqlx::{PgConnection, PgPool, Postgres, QueryBuilder, Row, Transaction};
use std::collections::HashMap;

use lancache_processor::cache_utils;

#[derive(Debug)]
pub struct DownloadRecord {
    pub(crate) service: String,
    pub(crate) steam_app_id: u32,
    pub(crate) game_name: String,
    pub(crate) url: String,
    pub(crate) depot_id: Option<u32>,
    /// Max bytes observed for this URL (`MAX(LogEntries.BytesServed)`); sizes the probe chunk
    /// count via `cache_utils::probe_chunks_for_bytes`. 0 means unknown → falls back to floor.
    pub(crate) bytes_served: i64,
    /// True for a depot no owning app is mapped to; its `game_name` is a placeholder.
    pub(crate) is_unresolved_depot: bool,
}

#[derive(Debug)]
pub struct EpicDownloadRecord {
    pub(crate) epic_app_id: String,
    pub(crate) game_name: String,
    pub(crate) service: String,
    pub(crate) url: String,
    /// Max bytes observed for this URL (`MAX(LogEntries.BytesServed)`); sizes the probe chunk count.
    pub(crate) bytes_served: i64,
}

/// Named game record for services without an AppId or EpicAppId (Blizzard, Riot, Xbox).
/// Identity = (Service, GameKey); SteamAppId/EpicAppId are both NULL on the Download.
/// Mirrors `EpicDownloadRecord` but drops the `epic_app_id` column.
///
/// `service` (Downloads.Service) is the IDENTITY used for the (service, game_key) key and the
/// removal gate. `cache_service` (LogEntries.Service) is the CACHE-HASH service used to derive
/// cache keys, because cache files are hashed `(service, url)`. For Blizzard/Riot the two
/// are equal; for Xbox the identity is `xbox` while the cache-hash service stays `wsus` (Xbox
/// content is delivered as lancache-tagged `wsus` traffic). Splitting them is load-bearing — using
/// the identity for hashing would miss every Xbox cache file.
#[derive(Debug)]
pub struct NamedDownloadRecord {
    pub(crate) service: String,
    pub(crate) cache_service: String,
    pub(crate) game_name: String,
    pub(crate) url: String,
    /// Max bytes observed for this URL (`MAX(LogEntries.BytesServed)`); sizes the probe chunk count.
    pub(crate) bytes_served: i64,
    /// The daemon's key for the game (Battle.net product code, Riot patchline or Xbox product
    /// id); the query reads only keyed downloads, so every record carries one.
    pub(crate) game_key: String,
    /// Newest download id behind this record (`MAX(Downloads.Id)`); a renamed game takes the
    /// name of its newest record.
    pub(crate) newest_id: i64,
}

/// Shared by the sampling and no-limit paths so the two cannot drift apart - they diverge only
/// at the GROUP BY/ORDER BY pushed later.
///
/// The DISTINCT ON subquery reduces SteamDepotMappings to one owner row per depot before the
/// join: the unique index is (DepotId, AppId) and IsOwner is a plain column, so a depot can
/// carry several IsOwner = true rows (prefill used to claim shared and DLC depots another app
/// already owned). Joining the raw table would return each log row once per owning app, and
/// every one of those apps would then probe and count the same cache files. The tie-break
/// matches SteamDepotMapping.SelectOwner on the C# side: a non-Prefill source wins (false
/// orders before true; Source is non-null, defaulting to 'observed'), then the lowest AppId.
const MAPPED_GAME_QUERY_BASE: &str = r#"SELECT le."Service", sdm."AppId", COALESCE(sdm."AppName", sdm."DepotName", 'App ' || sdm."AppId"), le."Url", le."DepotId", MAX(le."BytesServed")
 FROM "LogEntries" le
 INNER JOIN (
     SELECT DISTINCT ON ("DepotId") "DepotId", "AppId", "AppName", "DepotName"
     FROM "SteamDepotMappings"
     WHERE "IsOwner" = true AND "AppId" IS NOT NULL
     ORDER BY "DepotId", ("Source" = 'Prefill'), "AppId"
 ) sdm ON le."DepotId" = sdm."DepotId"
 WHERE le."Url" IS NOT NULL"#;

/// Opens the transaction every claim query of an unmapped-files run reads from. The snapshot
/// is fixed by the first query, so a download that moves from one bucket to another during the
/// run is still claimed where it was when the run began.
pub async fn begin_claim_snapshot(pool: &PgPool) -> Result<Transaction<'static, Postgres>> {
    Ok(pool
        .begin_with("BEGIN ISOLATION LEVEL REPEATABLE READ, READ ONLY")
        .await?)
}

/// Returns the per-game record map directly. Rows are streamed off the connection straight
/// into the map: fetch_all would buffer every GROUP BY row (one per unique URL, millions on a
/// large library) as PgRows and then again as a flat Vec before grouping.
pub async fn query_game_downloads(
    conn: &mut PgConnection,
    max_urls_per_game: Option<usize>,
    excluded_game_ids: &[u32],
) -> Result<HashMap<u32, Vec<DownloadRecord>>> {
    eprintln!("Querying LogEntries for game URLs...");

    if !excluded_game_ids.is_empty() {
        eprintln!(
            "Excluding {} already-detected games (incremental scan)",
            excluded_game_ids.len()
        );
    }

    // No name filter: an unknown-depot row starts as "Unknown Game (Depot D)" with the depot
    // id in SteamAppId, but the post-scan resolver renames it in place (depot 4000 becomes
    // "Garry's Mod", SteamAppId still 4000). Matching on the name meant a renamed row stopped
    // excluding its depot, so every incremental scan re-detected it and reported one phantom
    // "new game". Any detection row whose SteamAppId equals the depot id already carries that
    // depot's bytes, whatever it is currently named.
    let excluded_unknown_depot_ids: Vec<i64> = if excluded_game_ids.is_empty() {
        Vec::new()
    } else {
        let mut unknown_exclusions = QueryBuilder::<Postgres>::new(
            r#"
            SELECT "SteamAppId"
            FROM "CachedGameDetections"
            WHERE "SteamAppId" IN (
            "#,
        );

        let mut separated = unknown_exclusions.separated(", ");
        for id in excluded_game_ids {
            separated.push_bind(*id as i64);
        }
        separated.push_unseparated(")");

        unknown_exclusions
            .build_query_scalar::<i64>()
            .fetch_all(&mut *conn)
            .await?
    };

    // Both branches GROUP BY the projected non-aggregate columns and select
    // MAX(le."BytesServed") so each unique (game, url, depot) yields one row carrying the
    // largest observed byte size for that URL — the value that sizes the probe chunk count.
    // (The no-limit branch was previously SELECT DISTINCT over the same column set; GROUP BY
    // over that exact set is equivalent for row identity while letting us aggregate bytes.)
    if let Some(limit) = max_urls_per_game {
        eprintln!("Using sampling strategy: max {} URLs per game", limit);
    }
    let mut mapped_query = QueryBuilder::<Postgres>::new(MAPPED_GAME_QUERY_BASE);

    if !excluded_game_ids.is_empty() {
        mapped_query.push(" AND sdm.\"AppId\" NOT IN (");
        let mut separated = mapped_query.separated(", ");
        for id in excluded_game_ids {
            separated.push_bind(*id as i64);
        }
        separated.push_unseparated(")");
    }

    if max_urls_per_game.is_some() {
        mapped_query.push(
            " GROUP BY sdm.\"AppId\", le.\"Url\", le.\"Service\", sdm.\"AppName\", sdm.\"DepotName\", le.\"DepotId\"
              ORDER BY sdm.\"AppId\", MAX(le.\"BytesServed\") DESC",
        );
    } else {
        mapped_query.push(
            " GROUP BY le.\"Service\", sdm.\"AppId\", sdm.\"AppName\", sdm.\"DepotName\", le.\"Url\", le.\"DepotId\"
              ORDER BY sdm.\"AppId\"",
        );
    }

    let mut games_map: HashMap<u32, Vec<DownloadRecord>> = HashMap::new();
    let mut mapped_url_count = 0usize;
    let mut current_game_id: Option<u32> = None;
    let mut current_game_count = 0;

    {
        let mut rows = mapped_query.build().fetch(&mut *conn);
        while let Some(row) = rows.try_next().await? {
            let service: String = row.get(0);
            let steam_app_id: i64 = row.get(1);
            let game_name: String = row.get(2);
            let url: String = row.get(3);
            let depot_id: Option<i64> = row.get(4);
            // MAX() is typed nullable; NULL means no usable size → 0 → probe-chunk floor.
            let bytes_served: Option<i64> = row.get(5);

            let record = DownloadRecord {
                service,
                steam_app_id: steam_app_id as u32,
                game_name,
                url,
                depot_id: depot_id.map(|d| d as u32),
                bytes_served: bytes_served.unwrap_or(0),
                is_unresolved_depot: false,
            };

            if let Some(limit) = max_urls_per_game {
                if Some(record.steam_app_id) != current_game_id {
                    current_game_id = Some(record.steam_app_id);
                    current_game_count = 0;
                }

                if current_game_count >= limit {
                    continue;
                }
                current_game_count += 1;
            }

            mapped_url_count += 1;
            games_map
                .entry(record.steam_app_id)
                .or_default()
                .push(record);
        }
    }

    eprintln!("Found {} URLs across all mapped games", mapped_url_count);
    eprintln!("Querying unknown games...");

    // The sampled and unsampled paths GROUP BY (depot, url, service) and carry
    // MAX(le."BytesServed") as the URL's size for probe sizing. (No-limit was SELECT DISTINCT
    // over the same column set; GROUP BY over that set is equivalent for row identity and lets
    // us aggregate bytes.) They diverge only at the GROUP BY/LIMIT push below, so the SELECT is
    // built once - two byte-identical copies drift apart the first time one of them needs a
    // predicate change.
    //
    // NOT EXISTS tests for an OWNED mapping, the exact complement of the mapped branch above,
    // so between them the two branches take every row carrying a DepotId - which is what lets
    // query_service_downloads leave depot rows alone entirely. A depot whose only mapping rows
    // carry IsOwner = false has no owning app to name it, so it belongs here as an Unknown Game
    // row; an owner-blind test drops it out of both game branches and its bytes end up in the
    // anonymous service bucket instead.
    let mut unknown_query = QueryBuilder::<Postgres>::new(
        "SELECT le.\"Service\", le.\"DepotId\", le.\"Url\", MAX(le.\"BytesServed\")
         FROM \"LogEntries\" le
         WHERE le.\"DepotId\" IS NOT NULL
         AND le.\"Url\" IS NOT NULL
         AND NOT EXISTS (
             SELECT 1 FROM \"SteamDepotMappings\" sdm
             WHERE sdm.\"DepotId\" = le.\"DepotId\" AND sdm.\"IsOwner\" = true
         )",
    );

    if !excluded_unknown_depot_ids.is_empty() {
        unknown_query.push(" AND le.\"DepotId\" NOT IN (");
        let mut separated = unknown_query.separated(", ");
        for depot_id in &excluded_unknown_depot_ids {
            separated.push_bind(*depot_id);
        }
        separated.push_unseparated(")");
    }

    // ORDER BY le."DepotId" belongs to both paths, not just the unsampled one: the row loop
    // below caps URLs per depot by counting and resetting that count when the depot id changes,
    // so it caps nothing unless a depot's rows arrive together. Pushed once, ahead of the
    // LIMIT the sampled path adds, so the two cannot drift apart.
    unknown_query
        .push(" GROUP BY le.\"DepotId\", le.\"Url\", le.\"Service\" ORDER BY le.\"DepotId\"");

    if let Some(limit) = max_urls_per_game {
        unknown_query.push(" LIMIT ");
        unknown_query.push_bind((limit * 10) as i64);
    }

    let mut total_url_count = mapped_url_count;
    let mut unknown_current_depot: Option<u32> = None;
    let mut unknown_depot_count = 0;

    {
        let mut rows = unknown_query.build().fetch(&mut *conn);
        while let Some(row) = rows.try_next().await? {
            let service: String = row.get(0);
            let depot_id: i64 = row.get(1);
            let url: String = row.get(2);
            let bytes_served: Option<i64> = row.get(3);
            let depot_id_u32 = depot_id as u32;

            if let Some(limit) = max_urls_per_game {
                if Some(depot_id_u32) != unknown_current_depot {
                    unknown_current_depot = Some(depot_id_u32);
                    unknown_depot_count = 0;
                }

                if unknown_depot_count >= limit {
                    continue;
                }
                unknown_depot_count += 1;
            }

            total_url_count += 1;
            games_map
                .entry(depot_id_u32)
                .or_default()
                .push(DownloadRecord {
                    service,
                    steam_app_id: depot_id_u32,
                    game_name: format!("Unknown Game (Depot {})", depot_id_u32),
                    url,
                    depot_id: Some(depot_id_u32),
                    bytes_served: bytes_served.unwrap_or(0),
                    is_unresolved_depot: true,
                });
        }
    }

    eprintln!("Found {} total URLs to check", total_url_count);
    Ok(games_map)
}

pub async fn query_service_downloads(
    conn: &mut PgConnection,
) -> Result<HashMap<String, Vec<(String, String, i64)>>> {
    eprintln!("Querying LogEntries for non-game services...");

    // Hold out every URL already handled per-game in Phase 3 (Steam depots), Phase 3b (Epic
    // downloads) or Phase 3c (named Blizzard/Riot games) so it is not re-probed here.
    // Without these, the service bucket re-scans every URL already matched per-game -
    // typically millions of redundant probes - AND double-counts named-game URLs as both a
    // game and the service.
    //
    // Steam depots are held out by le."DepotId" IS NULL rather than by an anti-join on
    // "SteamDepotMappings". query_game_downloads splits every row carrying a DepotId between
    // its mapped branch (an owned mapping exists) and its unknown branch (none does), and
    // those two tests are exact complements, so a depot row always belongs to one of them.
    // Taking any depot row here as well would leave the steam service row reporting the file
    // count of objects whose bytes a game claimed first: the scan sizes a file under the first
    // row that matches it, so the service would show a large file count against no bytes. Steam
    // URLs with no depot id stay service bytes, which is right: neither game branch takes
    // them, and only steam traffic is given a DepotId in the first place (parser.rs).
    //
    // The `dn` anti-join excludes ONLY Downloads that resolved to a named game
    // (GameName IS NOT NULL). Shared/agnostic paths with NULL GameName (e.g. shared
    // Blizzard TACT segments) legitimately stay in the service bucket - that is correct.
    //
    // GROUP BY (Service, Url) + MAX(BytesServed) replaces the old SELECT DISTINCT so each
    // (service, url) carries the URL's largest observed size for probe-chunk sizing.
    let query = "
        SELECT le.\"Service\", le.\"Url\", MAX(le.\"BytesServed\")
        FROM \"LogEntries\" le
        LEFT JOIN \"Downloads\" d
            ON le.\"DownloadId\" = d.\"Id\" AND d.\"EpicAppId\" IS NOT NULL
        LEFT JOIN \"Downloads\" dn
            ON le.\"DownloadId\" = dn.\"Id\"
           AND dn.\"SteamAppId\" IS NULL
           AND dn.\"EpicAppId\" IS NULL
           AND dn.\"GameName\" IS NOT NULL
        WHERE le.\"Service\" IS NOT NULL
          AND le.\"Url\" IS NOT NULL
          AND LOWER(le.\"Service\") NOT IN ('unknown', 'localhost')
          AND le.\"Service\" != ''
          AND le.\"DepotId\" IS NULL
          AND d.\"Id\" IS NULL
          AND dn.\"Id\" IS NULL
        GROUP BY le.\"Service\", le.\"Url\"
        ORDER BY le.\"Service\"
    ";

    // Stream rows straight into the per-service map - the steam bucket alone can be millions
    // of URLs, and fetch_all would buffer every PgRow next to the map being built.
    let mut services: HashMap<String, Vec<(String, String, i64)>> = HashMap::new();

    {
        let mut rows = sqlx::query(query).fetch(&mut *conn);
        while let Some(row) = rows.try_next().await? {
            let service: String = row.get(0);
            let url: String = row.get(1);
            let bytes_served: Option<i64> = row.get(2);
            let service_lower = cache_utils::service_name_lowercase(&service);
            services.entry(service_lower.clone()).or_default().push((
                service_lower,
                url,
                bytes_served.unwrap_or(0),
            ));
        }
    }

    let service_count = services.len();
    let total_urls: usize = services.values().map(|v| v.len()).sum();
    eprintln!(
        "Found {} unique services with {} URLs",
        service_count, total_urls
    );

    Ok(services)
}

pub async fn query_epic_game_downloads(conn: &mut PgConnection) -> Result<Vec<EpicDownloadRecord>> {
    eprintln!("Querying LogEntries for Epic game URLs...");

    // GROUP BY (Service, Url, EpicAppId, GameName) + MAX(BytesServed) replaces SELECT DISTINCT
    // so each Epic (service, url) carries the URL's largest observed size for probe-chunk sizing.
    //
    // Evicted rows are INCLUDED on purpose: the disk probe is the arbiter of what is cached.
    // Filtering on IsEvicted here left a stuck-evicted game invisible to every scan (the service
    // bucket anti-joins game URLs out unconditionally, so they reached NO bucket), and files that
    // returned to disk could never be rediscovered. Zero-file games are dropped after the probe,
    // and the post-detection un-evict pass flips IsEvicted back when a probe hits.
    let rows = sqlx::query(
        "SELECT le.\"Service\", le.\"Url\", d.\"EpicAppId\", d.\"GameName\", MAX(le.\"BytesServed\") AS \"MaxBytes\"
         FROM \"LogEntries\" le
         INNER JOIN \"Downloads\" d ON le.\"DownloadId\" = d.\"Id\"
         WHERE d.\"EpicAppId\" IS NOT NULL
           AND d.\"GameName\" IS NOT NULL
           AND le.\"Url\" IS NOT NULL
         GROUP BY le.\"Service\", le.\"Url\", d.\"EpicAppId\", d.\"GameName\"
         ORDER BY d.\"EpicAppId\"",
    )
    .fetch_all(&mut *conn)
    .await?;

    let records: Vec<EpicDownloadRecord> = rows
        .iter()
        .map(|row| EpicDownloadRecord {
            service: row.get::<String, _>("Service"),
            url: row.get::<String, _>("Url"),
            epic_app_id: row.get::<String, _>("EpicAppId"),
            game_name: row.get::<String, _>("GameName"),
            bytes_served: row.get::<Option<i64>, _>("MaxBytes").unwrap_or(0),
        })
        .collect();

    eprintln!("Found {} Epic game URLs", records.len());
    Ok(records)
}

/// GROUP BY (d.Service, le.Service, Url, GameName) + MAX(BytesServed) so each named
/// (identity-service, url) carries the URL's largest observed size for probe-chunk sizing.
///
/// IDENTITY vs CACHE-HASH split (load-bearing for Xbox):
///   - d."Service" (aliased "Service") is the IDENTITY — it matches the column the removal
///     binary (cache_{service}_remove) gates on (LOWER(d."Service") = $service) and is what
///     the (service, game_key) detection key uses.
///   - le."Service" (aliased "CacheService") is the CACHE-HASH service — cache files are hashed
///     `(service, url)`, so file paths must be derived from the LogEntries service.
///
/// For Blizzard/Riot the two are equal (d.Service == le.Service at ingest). For Xbox the identity
/// is `xbox` while the cache-hash service stays `wsus` — selecting le."Service" separately is what
/// lets Xbox detection find its cache files under the wsus hash.
///
/// Evicted rows are INCLUDED on purpose — same rationale as query_epic_game_downloads: the
/// disk probe decides what is cached, and the post-detection un-evict pass heals rows whose
/// files are back on disk.
///
/// A download without a key is left out: detection groups a named game by its key alone, and
/// the upgrade keys or un-names every row stored before the ingest wrote keys.
const NAMED_GAME_QUERY: &str = r#"SELECT d."Service", le."Service" AS "CacheService", le."Url", d."GameName", MAX(le."BytesServed") AS "MaxBytes",
        COALESCE(d."BattleNetAppId", d."RiotAppId", d."XboxAppId") AS "GameKey",
        MAX(d."Id") AS "NewestId"
 FROM "LogEntries" le
 INNER JOIN "Downloads" d ON le."DownloadId" = d."Id"
 WHERE d."SteamAppId" IS NULL
   AND d."EpicAppId" IS NULL
   AND d."GameName" IS NOT NULL
   AND le."Url" IS NOT NULL
   AND COALESCE(d."BattleNetAppId", d."RiotAppId", d."XboxAppId") IS NOT NULL
 GROUP BY d."Service", le."Service", le."Url", d."GameName",
          COALESCE(d."BattleNetAppId", d."RiotAppId", d."XboxAppId")
 ORDER BY d."Service", d."GameName""#;

/// Query LogEntries for named game URLs (Blizzard, Riot) - games that have a
/// GameName but neither a Steam AppId nor an Epic AppId. Identity = (Service, GameKey).
/// Mirrors `query_epic_game_downloads` but gates on
/// `SteamAppId IS NULL AND EpicAppId IS NULL AND GameName IS NOT NULL` and a non-null key
/// instead of EpicAppId.
pub async fn query_named_game_downloads(conn: &mut PgConnection) -> Result<Vec<NamedDownloadRecord>> {
    eprintln!("Querying LogEntries for named (Blizzard/Riot) game URLs...");

    let rows = sqlx::query(NAMED_GAME_QUERY).fetch_all(&mut *conn).await?;

    let records: Vec<NamedDownloadRecord> = rows
        .iter()
        .map(|row| NamedDownloadRecord {
            service: row.get::<String, _>("Service"),
            cache_service: row.get::<String, _>("CacheService"),
            url: row.get::<String, _>("Url"),
            game_name: row.get::<String, _>("GameName"),
            bytes_served: row.get::<Option<i64>, _>("MaxBytes").unwrap_or(0),
            game_key: row.get::<String, _>("GameKey"),
            newest_id: row.get::<i64, _>("NewestId"),
        })
        .collect();

    eprintln!("Found {} named game URLs", records.len());
    Ok(records)
}

/// One `(evicted download, url)` pair for the post-detection un-evict probe. `cache_service`
/// is LogEntries.Service — the cache-hash service (Xbox: `wsus`), the same identity/hash split
/// as `NamedDownloadRecord`.
#[derive(Debug)]
pub struct EvictedDownloadUrl {
    pub(crate) download_id: i64,
    pub(crate) cache_service: String,
    pub(crate) url: String,
}

/// Query the URLs of evicted Epic + named (Blizzard/Riot/Xbox) game Downloads so detection can
/// probe whether their cache files are back on disk and un-evict the rows that re-cached. Steam
/// is excluded: the Steam bucket joins SteamDepotMappings rather than Downloads and never
/// filtered on IsEvicted, so Steam games were never blind here and their per-download eviction
/// state stays owned by cache_eviction_scan.
pub async fn query_evicted_game_download_urls(pool: &PgPool) -> Result<Vec<EvictedDownloadUrl>> {
    eprintln!("Querying LogEntries for evicted Epic/named game URLs...");

    // Byte-backed rows only: zero-byte Downloads are never flagged evicted, so this predicate is
    // redundant today — it exists to keep this gate aligned with every other eviction gate should
    // that invariant ever loosen. GROUP BY dedupes repeated log rows for the same (download, url).
    let rows = sqlx::query(
        "SELECT d.\"Id\", le.\"Service\", le.\"Url\"
         FROM \"LogEntries\" le
         INNER JOIN \"Downloads\" d ON le.\"DownloadId\" = d.\"Id\"
         WHERE d.\"IsEvicted\" = true
           AND d.\"GameName\" IS NOT NULL
           AND (d.\"EpicAppId\" IS NOT NULL
                OR (d.\"SteamAppId\" IS NULL AND d.\"EpicAppId\" IS NULL))
           AND (d.\"CacheHitBytes\" > 0 OR d.\"CacheMissBytes\" > 0)
           AND le.\"Url\" IS NOT NULL
         GROUP BY d.\"Id\", le.\"Service\", le.\"Url\"",
    )
    .fetch_all(pool)
    .await?;

    let records: Vec<EvictedDownloadUrl> = rows
        .iter()
        .map(|row| EvictedDownloadUrl {
            download_id: row.get::<i64, _>("Id"),
            cache_service: row.get::<String, _>("Service"),
            url: row.get::<String, _>("Url"),
        })
        .collect();

    eprintln!("Found {} evicted game URLs to re-probe", records.len());
    Ok(records)
}

/// Flip `IsEvicted` back to false for downloads whose probe found files on disk. The reverse of
/// cache_eviction_scan's update, but one-directional: detection only ever un-evicts, because a
/// probe miss against a single datasource root is not eviction evidence (the files may live in
/// another datasource's cache, which cache_eviction_scan probes holistically).
pub async fn unevict_downloads(pool: &PgPool, download_ids: &[i64]) -> Result<u64> {
    let result = sqlx::query(r#"UPDATE "Downloads" SET "IsEvicted" = false WHERE "Id" = ANY($1)"#)
        .bind(download_ids)
        .execute(pool)
        .await
        .with_context(|| "Failed to un-evict re-cached downloads")?;
    Ok(result.rows_affected())
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Pins the query's source text because the invariant lives in the SQL itself: the unique
    /// index on SteamDepotMappings is (DepotId, AppId) and IsOwner is a plain column, so one
    /// depot can carry several IsOwner = true rows (prefill used to claim shared and DLC depots
    /// another app already owned). Joining the raw table hands each log row to every owning
    /// app, and every one of those apps then probes and counts the same cache files.
    #[test]
    fn mapped_game_query_picks_one_owner_per_depot() {
        // One owner per depot, chosen before the join.
        assert!(
            MAPPED_GAME_QUERY_BASE.contains(r#"SELECT DISTINCT ON ("DepotId")"#),
            "mapped-game query must reduce SteamDepotMappings to one owner row per depot before joining"
        );
        // Same tie-break as SteamDepotMapping.SelectOwner: a non-Prefill source wins
        // (false orders before true), then the lowest AppId.
        assert!(
            MAPPED_GAME_QUERY_BASE
                .contains(r#"ORDER BY "DepotId", ("Source" = 'Prefill'), "AppId""#),
            "owner tie-break must match SteamDepotMapping.SelectOwner"
        );
        // The owner gate stays inside the subquery so the mapped branch still claims exactly
        // the depots the unknown branch's NOT EXISTS (IsOwner = true) excludes.
        assert!(
            MAPPED_GAME_QUERY_BASE.contains(r#""IsOwner" = true AND "AppId" IS NOT NULL"#),
            "owner filter must live in the per-depot subquery"
        );
    }

    /// Detection groups a named game by its key alone, so a row without a key has no game to
    /// join; the query must leave such rows out instead of handing them a title-based group.
    #[test]
    fn named_game_query_reads_only_keyed_downloads() {
        assert!(
            NAMED_GAME_QUERY.contains(
                r#"AND COALESCE(d."BattleNetAppId", d."RiotAppId", d."XboxAppId") IS NOT NULL"#
            ),
            "named detection must read only downloads that carry a game key"
        );
    }

    /// A download whose Epic claim lands between two claim queries must still be claimed where
    /// the run began: the service query has to keep its URL in the service group.
    #[tokio::test]
    async fn unmapped_claims_read_one_snapshot() {
        use sqlx::postgres::{PgConnectOptions, PgPoolOptions};
        use std::str::FromStr;

        let Ok(url) = std::env::var("LANCACHE_TEST_DATABASE_URL") else {
            println!("SKIP (LANCACHE_TEST_DATABASE_URL unset): unmapped_claims_read_one_snapshot");
            return;
        };
        let schema = format!("claims_test_{}", uuid::Uuid::new_v4().simple());
        let options = PgConnectOptions::from_str(&url).expect("parse test database URL");
        let admin = PgPoolOptions::new()
            .max_connections(1)
            .connect_with(options.clone())
            .await
            .expect("connect to test database");
        sqlx::query(&format!(r#"CREATE SCHEMA "{schema}""#))
            .execute(&admin)
            .await
            .expect("create test schema");
        let pool = PgPoolOptions::new()
            .max_connections(5)
            .connect_with(options.options([("search_path", schema.as_str())]))
            .await
            .expect("connect to test schema");

        sqlx::query(
            r#"CREATE TABLE "Downloads" ("Id" BIGINT PRIMARY KEY, "SteamAppId" BIGINT, "EpicAppId" TEXT, "GameName" TEXT)"#,
        )
        .execute(&pool)
        .await
        .unwrap();
        sqlx::query(
            r#"CREATE TABLE "LogEntries" ("Service" TEXT, "Url" TEXT, "BytesServed" BIGINT, "DownloadId" BIGINT, "DepotId" BIGINT)"#,
        )
        .execute(&pool)
        .await
        .unwrap();
        sqlx::query(r#"INSERT INTO "Downloads" ("Id") VALUES (1)"#)
            .execute(&pool)
            .await
            .unwrap();
        sqlx::query(
            r#"INSERT INTO "LogEntries" VALUES ('epicgames', '/Builds/chunk-a', 10, 1, NULL)"#,
        )
        .execute(&pool)
        .await
        .unwrap();

        let mut snapshot = begin_claim_snapshot(&pool).await.unwrap();
        let epic_records = query_epic_game_downloads(&mut snapshot).await.unwrap();
        assert!(epic_records.is_empty());

        sqlx::query(
            r#"UPDATE "Downloads" SET "EpicAppId" = 'app-1', "GameName" = 'Some Game' WHERE "Id" = 1"#,
        )
        .execute(&pool)
        .await
        .unwrap();

        let services = query_service_downloads(&mut snapshot).await.unwrap();
        snapshot.rollback().await.unwrap();

        pool.close().await;
        sqlx::query(&format!(r#"DROP SCHEMA "{schema}" CASCADE"#))
            .execute(&admin)
            .await
            .unwrap();
        admin.close().await;

        let epicgames = services.get("epicgames").expect("the URL stays in its service group");
        assert_eq!(epicgames.len(), 1);
        assert_eq!(epicgames[0].1, "/Builds/chunk-a");
    }
}
