using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LancacheManager.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPrefillAddressProbes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migration)
        {
            migration.CreateTable(
                name: "PrefillAddressProbes",
                columns: table => new
                {
                    Token = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientIp = table.Column<string>(type: "text", nullable: false),
                    Datasource = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrefillAddressProbes", x => x.Token);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migration)
        {
            migration.DropTable(
                name: "PrefillAddressProbes");
        }
    }
}
