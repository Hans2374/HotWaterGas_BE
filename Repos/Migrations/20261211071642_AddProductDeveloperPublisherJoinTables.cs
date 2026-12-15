using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Repos.Migrations
{
    /// <inheritdoc />
    public partial class AddProductDeveloperPublisherJoinTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ProductDevelopers",
                columns: table => new
                {
                    ProductId = table.Column<Guid>(type: "uuid", nullable: false),
                    DeveloperId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProductDevelopers", x => new { x.ProductId, x.DeveloperId });
                    table.ForeignKey(
                        name: "FK_ProductDevelopers_Developers_DeveloperId",
                        column: x => x.DeveloperId,
                        principalTable: "Developers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ProductDevelopers_Products_ProductId",
                        column: x => x.ProductId,
                        principalTable: "Products",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ProductPublishers",
                columns: table => new
                {
                    ProductId = table.Column<Guid>(type: "uuid", nullable: false),
                    PublisherId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProductPublishers", x => new { x.ProductId, x.PublisherId });
                    table.ForeignKey(
                        name: "FK_ProductPublishers_Products_ProductId",
                        column: x => x.ProductId,
                        principalTable: "Products",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ProductPublishers_Publishers_PublisherId",
                        column: x => x.PublisherId,
                        principalTable: "Publishers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProductDevelopers_DeveloperId",
                table: "ProductDevelopers",
                column: "DeveloperId");

            migrationBuilder.CreateIndex(
                name: "IX_ProductPublishers_PublisherId",
                table: "ProductPublishers",
                column: "PublisherId");

            // ── Backfill from the legacy scalar foreign keys ──────────────
            // Every non-null Products.DeveloperId becomes one ProductDevelopers
            // row, and likewise for publishers. ON CONFLICT DO NOTHING keeps the
            // statement idempotent and safe against duplicate insertion: the
            // composite primary keys already prevent duplicate assignments.
            // The legacy columns are intentionally left untouched.
            migrationBuilder.Sql(
                """
                INSERT INTO "ProductDevelopers" ("ProductId", "DeveloperId")
                SELECT p."Id", p."DeveloperId"
                FROM "Products" p
                WHERE p."DeveloperId" IS NOT NULL
                ON CONFLICT DO NOTHING;
                """);

            migrationBuilder.Sql(
                """
                INSERT INTO "ProductPublishers" ("ProductId", "PublisherId")
                SELECT p."Id", p."PublisherId"
                FROM "Products" p
                WHERE p."PublisherId" IS NOT NULL
                ON CONFLICT DO NOTHING;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProductDevelopers");

            migrationBuilder.DropTable(
                name: "ProductPublishers");
        }
    }
}
