using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LancacheManager.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCachedGameDetectionGameKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migration)
        {
            migration.AddColumn<string>(
                name: "GameKey",
                table: "CachedGameDetections",
                type: "text",
                nullable: true);

            // A Blizzard, Riot or Xbox row written before this version has no key, while the eviction
            // steps compare keys, so it would never follow its downloads. Give each such row the one key
            // its title's downloads carry. A title whose downloads carry two keys is two editions that
            // one old row cannot stand for: the row goes, and the next detection scan writes one row per
            // edition.
            migration.Sql("""
                WITH "TitleKeys" AS (
                    SELECT lower("Service") AS "Service", "GameName",
                           min(COALESCE("BattleNetProductCode", "RiotPatchline", "XboxProductId")) AS "GameKey",
                           count(DISTINCT COALESCE("BattleNetProductCode", "RiotPatchline", "XboxProductId")) AS "KeyCount"
                    FROM "Downloads"
                    WHERE "GameAppId" IS NULL AND "EpicAppId" IS NULL AND "GameName" IS NOT NULL
                      AND COALESCE("BattleNetProductCode", "RiotPatchline", "XboxProductId") IS NOT NULL
                    GROUP BY lower("Service"), "GameName"
                )
                UPDATE "CachedGameDetections" AS "Row"
                SET "GameKey" = "TitleKeys"."GameKey"
                FROM "TitleKeys"
                WHERE "Row"."GameKey" IS NULL AND "Row"."GameAppId" = 0 AND "Row"."EpicAppId" IS NULL
                  AND "Row"."GameName" <> '' AND lower("Row"."Service") = "TitleKeys"."Service"
                  AND "Row"."GameName" = "TitleKeys"."GameName" AND "TitleKeys"."KeyCount" = 1;
                """);
            migration.Sql("""
                DELETE FROM "CachedGameDetections" AS "Row"
                WHERE "Row"."GameKey" IS NULL AND "Row"."GameAppId" = 0 AND "Row"."EpicAppId" IS NULL
                  AND "Row"."GameName" <> ''
                  AND (SELECT count(DISTINCT COALESCE(d."BattleNetProductCode", d."RiotPatchline", d."XboxProductId"))
                       FROM "Downloads" AS d
                       WHERE d."GameAppId" IS NULL AND d."EpicAppId" IS NULL
                         AND lower(d."Service") = lower("Row"."Service") AND d."GameName" = "Row"."GameName") > 1;
                """);
            // A named row still keyless has no key the eviction and removal steps can follow; it goes, and
            // the next detection scan writes it keyed.
            migration.Sql("""
                DELETE FROM "CachedGameDetections"
                WHERE "GameAppId" = 0 AND "EpicAppId" IS NULL AND "GameKey" IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migration)
        {
            migration.DropColumn(
                name: "GameKey",
                table: "CachedGameDetections");
        }
    }
}
