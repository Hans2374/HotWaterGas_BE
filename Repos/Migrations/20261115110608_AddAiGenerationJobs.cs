using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Repos.Migrations
{
    /// <inheritdoc />
    public partial class AddAiGenerationJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AiGenerationJobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    OperationType = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    SteamAppId = table.Column<int>(type: "integer", nullable: false),
                    ProductId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProductName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Stage = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ProgressMessage = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    AttemptCount = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    CancelRequested = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "NOW()"),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "NOW()"),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ErrorCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ErrorMessage = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    Result = table.Column<string>(type: "jsonb", nullable: true),
                    EditedDraft = table.Column<string>(type: "text", nullable: true),
                    ReplacementJobId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiGenerationJobs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AiGenerationJobs_AiGenerationJobs_ReplacementJobId",
                        column: x => x.ReplacementJobId,
                        principalTable: "AiGenerationJobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_AiGenerationJobs_Products_ProductId",
                        column: x => x.ProductId,
                        principalTable: "Products",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_AiGenerationJobs_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AiGenerationJobs_ActiveUserId",
                table: "AiGenerationJobs",
                column: "UserId",
                unique: true,
                filter: "\"Status\" IN ('Queued','Processing')");

            migrationBuilder.CreateIndex(
                name: "IX_AiGenerationJobs_ExpiresAt",
                table: "AiGenerationJobs",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_AiGenerationJobs_NextAttemptAt",
                table: "AiGenerationJobs",
                column: "NextAttemptAt");

            migrationBuilder.CreateIndex(
                name: "IX_AiGenerationJobs_ProductId",
                table: "AiGenerationJobs",
                column: "ProductId");

            migrationBuilder.CreateIndex(
                name: "IX_AiGenerationJobs_Queue",
                table: "AiGenerationJobs",
                columns: new[] { "Status", "CreatedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_AiGenerationJobs_ReplacementJobId",
                table: "AiGenerationJobs",
                column: "ReplacementJobId");

            migrationBuilder.CreateIndex(
                name: "IX_AiGenerationJobs_UserId_CreatedAt",
                table: "AiGenerationJobs",
                columns: new[] { "UserId", "CreatedAt" },
                descending: new[] { false, true });

            // ------------------------------------------------------------------
            // CHECK constraints.
            //
            // These are stated in exactly one place — here — because EF Core 8
            // has no first-class HasCheckConstraint on the
            // modelBuilder.Entity<T>() form, and authoring them as raw SQL
            // keeps the constraint text exactly as specified. The entity's
            // Fluent block in HotWaterGasDBContext carries a matching
            // comment.
            // ------------------------------------------------------------------

            // The status vocabulary. Prevents an out-of-vocabulary status.
            migrationBuilder.Sql(
                """
                ALTER TABLE "AiGenerationJobs"
                ADD CONSTRAINT "CHK_AiGenerationJobs_Status_Valid"
                CHECK ("Status" IN ('Queued','Processing','Completed','Failed','Cancelled'));
                """);

            // The stage vocabulary. Null while the job is queued.
            migrationBuilder.Sql(
                """
                ALTER TABLE "AiGenerationJobs"
                ADD CONSTRAINT "CHK_AiGenerationJobs_Stage_Valid"
                CHECK ("Stage" IS NULL OR "Stage" IN ('FetchingData','Generating','Regenerating'));
                """);

            // The operation vocabulary.
            migrationBuilder.Sql(
                """
                ALTER TABLE "AiGenerationJobs"
                ADD CONSTRAINT "CHK_AiGenerationJobs_Operation_Valid"
                CHECK ("OperationType" IN ('Create','Edit'));
                """);

            // "Active jobs must never expire" — enforced in the database,
            // not only in the worker. An active job (Queued or Processing)
            // must carry a NULL ExpiresAt.
            migrationBuilder.Sql(
                """
                ALTER TABLE "AiGenerationJobs"
                ADD CONSTRAINT "CHK_AiGenerationJobs_Active_NoExpiry"
                CHECK ("Status" NOT IN ('Queued','Processing') OR "ExpiresAt" IS NULL);
                """);

            // A terminal job sets CompletedAt on its terminal transition.
            //
            // The predicate is ("Status" IN ('Queued','Processing') OR
            // "CompletedAt" IS NOT NULL): a row is accepted when it is
            // still ACTIVE — in which case it has no completion time yet
            // — or when it carries a completion time. Equivalently, a
            // TERMINAL row must carry a non-null "CompletedAt".
            //
            // NOTE (S8): the original body read ("Status" NOT IN
            // ('Queued','Processing') OR "CompletedAt" IS NOT NULL),
            // which is INVERTED: it accepted a terminal row with a NULL
            // "CompletedAt" and rejected an active row that had not
            // completed yet — the exact opposite of the rule's intent,
            // and it rejected every freshly inserted job. The body is
            // corrected here. The constraint is created only by this
            // migration, which has never been applied, so no database
            // carries the incorrect form.
            migrationBuilder.Sql(
                """
                ALTER TABLE "AiGenerationJobs"
                ADD CONSTRAINT "CHK_AiGenerationJobs_Terminal_HasCompletedAt"
                CHECK ("Status" IN ('Queued','Processing') OR "CompletedAt" IS NOT NULL);
                """);

            // The ProductId rule is ONE-DIRECTIONAL by design:
            //
            //   ("OperationType" = 'Create' AND "ProductId" IS NULL)
            //   OR ("OperationType" = 'Edit')
            //
            // Read it as: a Create job must never carry a ProductId; an Edit
            // job may carry one, and may lose it. The "Edit => ProductId IS
            // NOT NULL" direction is deliberately absent — it would be
            // violated by PostgreSQL's own ON DELETE SET NULL action the
            // moment the product row is deleted, which would make the
            // database reject its own foreign-key action.
            //
            // What preserves the "an Edit job always targets a product"
            // intent at creation time is the application: the service
            // verifies the target product exists and is not soft-deleted
            // before the row is inserted, so an Edit job always STARTS with
            // a non-null ProductId. The NULL state is reachable only
            // through the FK's SET NULL action.
            migrationBuilder.Sql(
                """
                ALTER TABLE "AiGenerationJobs"
                ADD CONSTRAINT "CHK_AiGenerationJobs_Operation_Product"
                CHECK ("OperationType" = 'Create' AND "ProductId" IS NULL OR "OperationType" = 'Edit');
                """);

            // Trivial, but it makes a negative increment impossible.
            migrationBuilder.Sql(
                """
                ALTER TABLE "AiGenerationJobs"
                ADD CONSTRAINT "CHK_AiGenerationJobs_AttemptCount"
                CHECK ("AttemptCount" >= 0);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Dropping the table drops the foreign keys, the indexes and the
            // CHECK constraints with it: they are all owned by the table.
            // The self-referencing FK to "AiGenerationJobs" is dropped as
            // part of the same statement.
            migrationBuilder.DropTable(
                name: "AiGenerationJobs");
        }
    }
}
