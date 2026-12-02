using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LancacheManager.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class SplitMergedXboxDownloads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migration)
        {
            // DATA-ONLY migration (no schema/column/index change). Versions before 1.10.4 kept every
            // Xbox game a client downloaded in one sitting in one wsus row, and 1.10.4-1.10.6 let a
            // second game join an active unnamed row. Each log row of such a row is matched to a
            // product the way the ingest matches it: the longest stored CDN fragment the URL contains,
            // ignoring case, among fragments with a title and a valid shape (a frozen copy of
            // cache_utils::is_valid_xbox_fragment and load_xbox_patterns in rust-processor as they stood
            // at this version). A row splits only when every log row names a product, there are two or
            // more, and its log rows add up to the stored hit and miss totals under the ingest's byte
            // rule; older versions counted only exact HIT and MISS lines, and such a row keeps its
            // totals unsplit rather than gain or lose bytes. The product seen first keeps the row's id.
            // Split rows lose the stored name and art so the Xbox resolver names each by its own
            // product. One statement keeps the temporary tables alive until it ends.
            migration.Sql("""
                CREATE TEMP TABLE "XboxSplitEntries" ON COMMIT DROP AS
                WITH patterns AS MATERIALIZED (
                    SELECT lower(p."UrlFragment") AS "Fragment", p."ProductId"
                    FROM "XboxCdnPatterns" p
                    LEFT JOIN "XboxGameMappings" m ON m."ProductId" = p."ProductId"
                    WHERE btrim(COALESCE(m."Title", p."Title")) <> ''
                      AND (p."UrlFragment" ~* '/filestreamingservice/files/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}'
                           OR (SELECT count(*) FROM regexp_matches(p."UrlFragment",
                                   '[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}', 'gi')) >= 2)
                )
                SELECT e."Id" AS "EntryId", e."DownloadId", e."Timestamp", e."Url", e."BytesServed", e."CacheStatus",
                       (SELECT p."ProductId" FROM patterns p
                        WHERE (lower(e."Service") LIKE '%wsus%' OR lower(e."Service") LIKE '%xboxlive%')
                          AND strpos(lower(e."Url"), p."Fragment") > 0
                        ORDER BY length(p."Fragment") DESC, p."Fragment"
                        LIMIT 1) AS "ProductId"
                FROM "LogEntries" e
                JOIN "Downloads" d ON d."Id" = e."DownloadId"
                WHERE d."DepotId" IS NULL
                  AND (lower(d."Service") LIKE '%wsus%' OR lower(d."Service") LIKE '%xbox%');

                CREATE TEMP TABLE "XboxSplitRows" ON COMMIT DROP AS
                SELECT s."DownloadId", s."ProductId",
                       min(s."Timestamp") AS "StartTimeUtc",
                       max(s."Timestamp") AS "EndTimeUtc",
                       COALESCE(sum(s."BytesServed") FILTER (WHERE upper(s."CacheStatus") = 'HIT'), 0) AS "CacheHitBytes",
                       COALESCE(sum(s."BytesServed") FILTER (WHERE upper(s."CacheStatus") NOT IN ('HIT', 'BYPASS')), 0) AS "CacheMissBytes",
                       (array_agg(s."Url" ORDER BY s."Timestamp" DESC, s."EntryId" DESC))[1] AS "LastUrl",
                       row_number() OVER (PARTITION BY s."DownloadId" ORDER BY min(s."Timestamp"), s."ProductId") AS "Position",
                       NULL::bigint AS "NewId"
                FROM "XboxSplitEntries" s
                WHERE s."DownloadId" IN (
                    SELECT g."DownloadId"
                    FROM "XboxSplitEntries" g
                    JOIN "Downloads" d ON d."Id" = g."DownloadId"
                    GROUP BY g."DownloadId", d."CacheHitBytes", d."CacheMissBytes"
                    HAVING count(g."ProductId") = count(*)
                       AND count(DISTINCT g."ProductId") > 1
                       AND COALESCE(sum(g."BytesServed") FILTER (WHERE upper(g."CacheStatus") = 'HIT'), 0) = d."CacheHitBytes"
                       AND COALESCE(sum(g."BytesServed") FILTER (WHERE upper(g."CacheStatus") NOT IN ('HIT', 'BYPASS')), 0) = d."CacheMissBytes")
                GROUP BY s."DownloadId", s."ProductId";

                UPDATE "XboxSplitRows"
                SET "NewId" = nextval(pg_get_serial_sequence('"Downloads"', 'Id'))
                WHERE "Position" > 1;

                INSERT INTO "Downloads" ("Id", "Service", "ClientIp", "StartTimeUtc", "EndTimeUtc", "CacheHitBytes",
                    "CacheMissBytes", "IsActive", "IsEvicted", "EvictedAtUtc", "IsPrefill", "SteamAppId", "GameName",
                    "GameImageUrl", "LastUrl", "DepotId", "EpicAppId", "XboxAppId", "BattleNetAppId", "RiotAppId",
                    "Datasource")
                SELECT r."NewId", d."Service", d."ClientIp", r."StartTimeUtc", r."EndTimeUtc", r."CacheHitBytes",
                       r."CacheMissBytes", d."IsActive", d."IsEvicted", d."EvictedAtUtc", d."IsPrefill", d."SteamAppId", NULL,
                       NULL, r."LastUrl", d."DepotId", d."EpicAppId", r."ProductId", d."BattleNetAppId", d."RiotAppId",
                       d."Datasource"
                FROM "XboxSplitRows" r
                JOIN "Downloads" d ON d."Id" = r."DownloadId"
                WHERE r."NewId" IS NOT NULL;

                UPDATE "LogEntries" e
                SET "DownloadId" = r."NewId"
                FROM "XboxSplitEntries" s
                JOIN "XboxSplitRows" r ON r."DownloadId" = s."DownloadId" AND r."ProductId" = s."ProductId"
                WHERE e."Id" = s."EntryId" AND r."NewId" IS NOT NULL;

                UPDATE "Downloads" d
                SET "StartTimeUtc" = r."StartTimeUtc",
                    "EndTimeUtc" = r."EndTimeUtc",
                    "CacheHitBytes" = r."CacheHitBytes",
                    "CacheMissBytes" = r."CacheMissBytes",
                    "LastUrl" = r."LastUrl",
                    "XboxAppId" = r."ProductId",
                    "GameName" = NULL,
                    "GameImageUrl" = NULL
                FROM "XboxSplitRows" r
                WHERE d."Id" = r."DownloadId" AND r."Position" = 1;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migration)
        {
            // Each split row holds exactly its own product's log rows, so nothing is merged back.
        }
    }
}
