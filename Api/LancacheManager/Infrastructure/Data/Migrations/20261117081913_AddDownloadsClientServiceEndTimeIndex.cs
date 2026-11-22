using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LancacheManager.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDownloadsClientServiceEndTimeIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migration)
        {
            migration.CreateIndex(
                name: "IX_Downloads_Client_Service_EndTime",
                table: "Downloads",
                columns: new[] { "ClientIp", "Service", "EndTimeUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migration)
        {
            migration.DropIndex(
                name: "IX_Downloads_Client_Service_EndTime",
                table: "Downloads");
        }
    }
}
