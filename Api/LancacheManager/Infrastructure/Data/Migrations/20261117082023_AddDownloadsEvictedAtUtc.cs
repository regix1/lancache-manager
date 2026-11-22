using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LancacheManager.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDownloadsEvictedAtUtc : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migration)
        {
            migration.AddColumn<DateTime>(
                name: "EvictedAtUtc",
                table: "Downloads",
                type: "timestamp with time zone",
                nullable: true);

            // Rows the old version evicted, an interrupted scan's committed batches included, prove
            // gone every record written before the upgrade, as the old rules did; records written
            // after the upgrade are judged by real times.
            migration.Sql("UPDATE \"Downloads\" SET \"EvictedAtUtc\" = now() WHERE \"IsEvicted\" AND \"EvictedAtUtc\" IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migration)
        {
            migration.DropColumn(
                name: "EvictedAtUtc",
                table: "Downloads");
        }
    }
}
