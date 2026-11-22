using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LancacheManager.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class NameStoreIdsByStore : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migration)
        {
            migration.RenameColumn(
                name: "XboxProductId",
                table: "Downloads",
                newName: "XboxAppId");

            migration.RenameColumn(
                name: "RiotPatchline",
                table: "Downloads",
                newName: "RiotAppId");

            migration.RenameColumn(
                name: "GameAppId",
                table: "Downloads",
                newName: "SteamAppId");

            migration.RenameColumn(
                name: "BattleNetProductCode",
                table: "Downloads",
                newName: "BattleNetAppId");

            migration.RenameIndex(
                name: "IX_Downloads_XboxProductId",
                table: "Downloads",
                newName: "IX_Downloads_XboxAppId");

            migration.RenameIndex(
                name: "IX_Downloads_RiotPatchline",
                table: "Downloads",
                newName: "IX_Downloads_RiotAppId");

            migration.RenameIndex(
                name: "IX_Downloads_GameAppId",
                table: "Downloads",
                newName: "IX_Downloads_SteamAppId");

            migration.RenameIndex(
                name: "IX_Downloads_BattleNetProductCode",
                table: "Downloads",
                newName: "IX_Downloads_BattleNetAppId");

            migration.RenameColumn(
                name: "GameAppId",
                table: "CachedGameDetections",
                newName: "SteamAppId");

            migration.RenameIndex(
                name: "IX_CachedGameDetection_GameAppId_EpicAppId",
                table: "CachedGameDetections",
                newName: "IX_CachedGameDetection_SteamAppId_EpicAppId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migration)
        {
            migration.RenameIndex(
                name: "IX_CachedGameDetection_SteamAppId_EpicAppId",
                table: "CachedGameDetections",
                newName: "IX_CachedGameDetection_GameAppId_EpicAppId");

            migration.RenameColumn(
                name: "SteamAppId",
                table: "CachedGameDetections",
                newName: "GameAppId");

            migration.RenameIndex(
                name: "IX_Downloads_BattleNetAppId",
                table: "Downloads",
                newName: "IX_Downloads_BattleNetProductCode");

            migration.RenameIndex(
                name: "IX_Downloads_SteamAppId",
                table: "Downloads",
                newName: "IX_Downloads_GameAppId");

            migration.RenameIndex(
                name: "IX_Downloads_RiotAppId",
                table: "Downloads",
                newName: "IX_Downloads_RiotPatchline");

            migration.RenameIndex(
                name: "IX_Downloads_XboxAppId",
                table: "Downloads",
                newName: "IX_Downloads_XboxProductId");

            migration.RenameColumn(
                name: "BattleNetAppId",
                table: "Downloads",
                newName: "BattleNetProductCode");

            migration.RenameColumn(
                name: "SteamAppId",
                table: "Downloads",
                newName: "GameAppId");

            migration.RenameColumn(
                name: "RiotAppId",
                table: "Downloads",
                newName: "RiotPatchline");

            migration.RenameColumn(
                name: "XboxAppId",
                table: "Downloads",
                newName: "XboxProductId");
        }
    }
}
