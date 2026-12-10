using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NLightning.Infrastructure.Persistence.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddShrincsCounters : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "shrincs_counters",
                columns: table => new
                {
                    public_key = table.Column<byte[]>(type: "bytea", nullable: false),
                    next_counter = table.Column<long>(type: "bigint", nullable: false),
                    stateless_only = table.Column<bool>(type: "boolean", nullable: false),
                    stateless_only_reason = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_shrincs_counters", x => x.public_key);
                });

            migrationBuilder.CreateTable(
                name: "shrincs_counter_claims",
                columns: table => new
                {
                    public_key = table.Column<byte[]>(type: "bytea", nullable: false),
                    counter = table.Column<long>(type: "bigint", nullable: false),
                    message_digest = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_shrincs_counter_claims", x => new { x.public_key, x.counter });
                    table.ForeignKey(
                        name: "fk_shrincs_counter_claims_shrincs_counters_public_key",
                        column: x => x.public_key,
                        principalTable: "shrincs_counters",
                        principalColumn: "public_key",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_shrincs_counter_claims_public_key_message_digest",
                table: "shrincs_counter_claims",
                columns: new[] { "public_key", "message_digest" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "shrincs_counter_claims");

            migrationBuilder.DropTable(
                name: "shrincs_counters");
        }
    }
}