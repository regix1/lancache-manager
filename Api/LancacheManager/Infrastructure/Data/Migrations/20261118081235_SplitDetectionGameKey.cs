using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LancacheManager.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class SplitDetectionGameKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migration)
        {
            migration.AddColumn<string>(
                name: "BattleNetAppId",
                table: "CachedGameDetections",
                type: "text",
                nullable: true);

            migration.AddColumn<string>(
                name: "RiotAppId",
                table: "CachedGameDetections",
                type: "text",
                nullable: true);

            migration.AddColumn<string>(
                name: "XboxAppId",
                table: "CachedGameDetections",
                type: "text",
                nullable: true);

            // A row's one key column becomes the column of its store, chosen by the row's service.
            migration.Sql("""
                UPDATE "CachedGameDetections" SET "BattleNetAppId" = "GameKey" WHERE "GameKey" IS NOT NULL AND lower("Service") LIKE '%blizzard%';
                UPDATE "CachedGameDetections" SET "RiotAppId" = "GameKey" WHERE "GameKey" IS NOT NULL AND lower("Service") = 'riot';
                UPDATE "CachedGameDetections" SET "XboxAppId" = "GameKey" WHERE "GameKey" IS NOT NULL AND lower("Service") = 'xbox';
                """);

            migration.DropColumn(
                name: "GameKey",
                table: "CachedGameDetections");

            // An Epic row is known by its Epic app id, so its Steam app id is set to 0.
            migration.Sql("""
                UPDATE "CachedGameDetections" SET "SteamAppId" = 0 WHERE "EpicAppId" IS NOT NULL AND "SteamAppId" <> 0;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migration)
        {
            migration.AddColumn<string>(
                name: "GameKey",
                table: "CachedGameDetections",
                type: "text",
                nullable: true);

            // The one key column takes whichever store column holds the row's key.
            migration.Sql("""
                UPDATE "CachedGameDetections" SET "GameKey" = COALESCE("BattleNetAppId", "RiotAppId", "XboxAppId");
                """);

            migration.DropColumn(
                name: "BattleNetAppId",
                table: "CachedGameDetections");

            migration.DropColumn(
                name: "RiotAppId",
                table: "CachedGameDetections");

            migration.DropColumn(
                name: "XboxAppId",
                table: "CachedGameDetections");
        }
    }
}
