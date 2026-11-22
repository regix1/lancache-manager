using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace LancacheManager.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class DropEventDownloads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migration)
        {
            migration.DropTable(
                name: "EventDownloads");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migration)
        {
            migration.CreateTable(
                name: "EventDownloads",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    EventId = table.Column<long>(type: "bigint", nullable: false),
                    DownloadId = table.Column<long>(type: "bigint", nullable: false),
                    TaggedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AutoTagged = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EventDownloads", x => x.Id);
                    table.ForeignKey(
                        name: "FK_EventDownloads_Downloads_DownloadId",
                        column: x => x.DownloadId,
                        principalTable: "Downloads",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_EventDownloads_Events_EventId",
                        column: x => x.EventId,
                        principalTable: "Events",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migration.CreateIndex(
                name: "IX_EventDownloads_DownloadId",
                table: "EventDownloads",
                column: "DownloadId");

            migration.CreateIndex(
                name: "IX_EventDownloads_EventId_DownloadId",
                table: "EventDownloads",
                columns: new[] { "EventId", "DownloadId" },
                unique: true);

            migration.CreateIndex(
                name: "IX_EventDownloads_TaggedAtUtc",
                table: "EventDownloads",
                column: "TaggedAtUtc");
        }
    }
}
