using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LancacheManager.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class ClearStoredPlaceholderTitles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migration)
        {
            // DATA-ONLY migration (no schema/column/index change). Older versions stored these
            // placeholders as names; no current writer does. Each is matched once here and replaced by
            // what the store-key lookup gives, so no read path needs to know them. The mappings are
            // cleared first, so the download and detection rows below copy a name that names a game.
            migration.Sql("""
                UPDATE "SteamDepotMappings" SET "AppName" = NULL
                WHERE "AppName" = 'App ' || "AppId" OR "AppName" = 'Steam App ' || "AppId";

                UPDATE "PrefillCachedDepots" SET "AppName" = NULL
                WHERE "AppName" = 'App ' || "AppId";

                UPDATE "Downloads" d SET "GameName" = (
                    SELECT MAX(m."AppName") FROM "SteamDepotMappings" m
                    WHERE m."DepotId" = d."DepotId" AND m."IsOwner" AND m."AppName" IS NOT NULL)
                WHERE d."GameName" ~ '^Steam App [0-9]+$';

                UPDATE "CachedGameDetections" c SET "GameName" = n."Name"
                FROM (SELECT "AppId", MAX("AppName") AS "Name" FROM "SteamDepotMappings"
                      WHERE "IsOwner" AND "AppName" IS NOT NULL GROUP BY "AppId") n
                WHERE c."GameName" ~ '^Steam App [0-9]+$' AND n."AppId" = c."SteamAppId";
                """);

            // One statement per store-key column (EpicAppId, XboxAppId, BattleNetAppId, RiotAppId): a
            // row whose name is its own service's label, beside another row of the same service and key
            // that holds a different name, loses the label. Labels and service values are copied frozen
            // from RustSpeedTrackerService._serviceFallbackLabels; services with no key column (origin,
            // ea, wsus, windows and the rest) get no statement. A key whose rows hold only the label
            // keeps it, since that label is all the store gave.
            migration.Sql("""
                UPDATE "Downloads" d SET "GameName" = NULL
                FROM (VALUES ('epic', 'Epic Games'), ('epicgames', 'Epic Games')) AS l("Service", "Label")
                WHERE d."Service" = l."Service" AND d."GameName" = l."Label" AND d."EpicAppId" IS NOT NULL
                  AND EXISTS (SELECT 1 FROM "Downloads" o
                              WHERE o."Service" = d."Service" AND o."EpicAppId" = d."EpicAppId"
                                AND o."GameName" IS NOT NULL AND o."GameName" <> l."Label");
                """);

            migration.Sql("""
                UPDATE "Downloads" d SET "GameName" = NULL
                FROM (VALUES ('xbox', 'Xbox Live'), ('xboxlive', 'Xbox Live')) AS l("Service", "Label")
                WHERE d."Service" = l."Service" AND d."GameName" = l."Label" AND d."XboxAppId" IS NOT NULL
                  AND EXISTS (SELECT 1 FROM "Downloads" o
                              WHERE o."Service" = d."Service" AND o."XboxAppId" = d."XboxAppId"
                                AND o."GameName" IS NOT NULL AND o."GameName" <> l."Label");
                """);

            migration.Sql("""
                UPDATE "Downloads" d SET "GameName" = NULL
                FROM (VALUES ('blizzard', 'Blizzard / Battle.net'), ('battlenet', 'Blizzard / Battle.net'),
                             ('battle.net', 'Blizzard / Battle.net')) AS l("Service", "Label")
                WHERE d."Service" = l."Service" AND d."GameName" = l."Label" AND d."BattleNetAppId" IS NOT NULL
                  AND EXISTS (SELECT 1 FROM "Downloads" o
                              WHERE o."Service" = d."Service" AND o."BattleNetAppId" = d."BattleNetAppId"
                                AND o."GameName" IS NOT NULL AND o."GameName" <> l."Label");
                """);

            migration.Sql("""
                UPDATE "Downloads" d SET "GameName" = NULL
                FROM (VALUES ('riot', 'Riot Games'), ('riotgames', 'Riot Games')) AS l("Service", "Label")
                WHERE d."Service" = l."Service" AND d."GameName" = l."Label" AND d."RiotAppId" IS NOT NULL
                  AND EXISTS (SELECT 1 FROM "Downloads" o
                              WHERE o."Service" = d."Service" AND o."RiotAppId" = d."RiotAppId"
                                AND o."GameName" IS NOT NULL AND o."GameName" <> l."Label");
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migration)
        {
            // The placeholders carried no information the store keys do not, so nothing is restored.
        }
    }
}
