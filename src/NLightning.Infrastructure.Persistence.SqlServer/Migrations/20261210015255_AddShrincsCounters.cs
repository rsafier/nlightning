using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NLightning.Infrastructure.Persistence.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddShrincsCounters : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ShrincsCounters",
                columns: table => new
                {
                    PublicKey = table.Column<byte[]>(type: "varbinary(48)", nullable: false),
                    NextCounter = table.Column<long>(type: "bigint", nullable: false),
                    StatelessOnly = table.Column<bool>(type: "bit", nullable: false),
                    StatelessOnlyReason = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShrincsCounters", x => x.PublicKey);
                });

            migrationBuilder.CreateTable(
                name: "ShrincsCounterClaims",
                columns: table => new
                {
                    PublicKey = table.Column<byte[]>(type: "varbinary(48)", nullable: false),
                    Counter = table.Column<long>(type: "bigint", nullable: false),
                    MessageDigest = table.Column<byte[]>(type: "varbinary(32)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShrincsCounterClaims", x => new { x.PublicKey, x.Counter });
                    table.ForeignKey(
                        name: "FK_ShrincsCounterClaims_ShrincsCounters_PublicKey",
                        column: x => x.PublicKey,
                        principalTable: "ShrincsCounters",
                        principalColumn: "PublicKey",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ShrincsCounterClaims_PublicKey_MessageDigest",
                table: "ShrincsCounterClaims",
                columns: new[] { "PublicKey", "MessageDigest" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ShrincsCounterClaims");

            migrationBuilder.DropTable(
                name: "ShrincsCounters");
        }
    }
}