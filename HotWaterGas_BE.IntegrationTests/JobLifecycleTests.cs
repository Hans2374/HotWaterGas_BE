using System.Text;
using System.Text.Json;
using HotWaterGas_BE.Tests;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Repos.Models;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace HotWaterGas_BE.IntegrationTests;

/// <summary>
/// The PostgreSQL integration tests for the job's lifecycle, its
/// persistence, its cancellation, its reconciliation and its retention.
/// </summary>
/// <remarks>
/// <para>
/// <b>These are the properties the offline harness cannot reach.</b> A
/// conditional transition that affects zero rows, a foreign key's
/// <c>ON DELETE SET NULL</c> or <c>ON DELETE CASCADE</c> action, a
/// <c>jsonb</c> round trip and a partial unique index are all behaviours
/// of the storage engine.
/// </para>
/// <para>
/// <b>The single-backend-instance assumption.</b> The startup
/// reconciliation's predicate has no instance discriminator, so it is
/// correct only because exactly one backend instance runs the worker. The
/// suite asserts the reconciliation's <i>database</i> effect and never
/// starts two workers, because cross-instance global exclusivity is
/// provided by the deployment constraint rather than by the database.
/// </para>
/// <para>
/// <b>The upstream is out of scope.</b> The reconciliation resolves the
/// <i>row</i>, not the upstream operation. The Python service exposes no
/// status query, no operation id and no cancellation contract, so no
/// assertion about the upstream's state is possible, and the suite makes
/// none.
/// </para>
/// </remarks>
public sealed class JobLifecycleTests
{
    private const string Suite = "PostgreSQL integration — job lifecycle";

    private readonly IntegrationSchema _schema;

    private JobLifecycleTests(IntegrationSchema schema)
    {
        _schema = schema;
    }

    /// <summary>
    /// Registers the suite.
    /// </summary>
    /// <param name="schema">The dedicated schema harness.</param>
    public static void Register(IntegrationSchema schema)
    {
        var suite = new JobLifecycleTests(schema);

        suite.RegisterCreationAndPersistence();
        suite.RegisterConditionalTransitions();
        suite.RegisterOwnerIsolation();
        suite.RegisterJsonbRoundTrip();
        suite.RegisterDeletionBehaviour();
        suite.RegisterCancellation();
        suite.RegisterReconciliation();
        suite.RegisterManualRetry();
        suite.RegisterRetention();
    }

    // ---------------------------------------------------------------------
    // Creation and persistence
    // ---------------------------------------------------------------------

    private void RegisterCreationAndPersistence()
    {
        TestRunner.Test(Suite, "A created job is persisted with the documented initial state", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var job = await service.CreateJobAsync(
                admin,
                new AdminAiCreateGenerationJobRequest
                {
                    OperationType = AiGenerationJobOperationTypes.Create,
                    SteamAppId = 440,
                    ProductName = "Aurora's Echo",
                });

            var persisted = await LoadAsync(job.Id);

            Assert.NotNull(persisted, "the job was persisted");
            Assert.Equal(admin, persisted!.UserId, "the owner");
            Assert.Equal(AiGenerationJobStatuses.Queued, persisted.Status, "the status");
            Assert.Null(persisted.Stage, "the stage is null while the job is queued");
            Assert.Equal(0, persisted.AttemptCount, "the attempt count");
            Assert.False(persisted.CancelRequested, "the cancellation flag");
            Assert.Null(persisted.StartedAt, "StartedAt is null");
            Assert.Null(persisted.CompletedAt, "CompletedAt is null");
            Assert.Null(persisted.NextAttemptAt, "the retry schedule is null");
            Assert.Null(persisted.ExpiresAt, "the retention deadline is null");
            Assert.Null(persisted.Result, "the result is null");
            Assert.Null(persisted.EditedDraft, "the draft is null");
            Assert.Equal(440, persisted.SteamAppId, "the Steam App ID");
            Assert.Equal("Aurora's Echo", persisted.ProductName, "the product name");
        });

        TestRunner.Test(Suite, "An Edit job copies the product's name and links the product", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);
            var productId = await _schema.SeedProductAsync("The Authoritative Name");

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var job = await service.CreateJobAsync(
                admin,
                new AdminAiCreateGenerationJobRequest
                {
                    OperationType = AiGenerationJobOperationTypes.Edit,
                    SteamAppId = 440,
                    ProductId = productId,
                    ProductName = "A client-supplied name that must be ignored",
                });

            var persisted = await LoadAsync(job.Id);

            Assert.NotNull(persisted, "the job was persisted");
            Assert.Equal(productId, persisted!.ProductId, "the product link");
            Assert.Equal(
                "The Authoritative Name",
                persisted.ProductName,
                "the product's name is copied, not the client's");
        });

        TestRunner.Test(Suite, "A Create job with a ProductId is rejected by the CHECK constraint", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);
            var productId = await _schema.SeedProductAsync();

            // The service rejects this before the database does, with a
            // clean 400. The CHECK constraint is the backstop, so the
            // constraint itself is exercised directly — with a raw
            // statement, so the refusal arrives as PostgreSQL's own
            // exception.
            var exception = await Assert.ThrowsAsync<PostgresException>(
                async () =>
                {
                    await _schema.ExecuteAsync(
                        """
                        INSERT INTO "AiGenerationJobs"
                        ("Id", "UserId", "OperationType", "SteamAppId", "ProductId", "ProductName",
                         "Status", "Stage", "ProgressMessage", "AttemptCount", "CancelRequested",
                         "CreatedAt", "StartedAt", "UpdatedAt", "CompletedAt", "NextAttemptAt",
                         "ExpiresAt", "ErrorCode", "ErrorMessage", "Result", "EditedDraft",
                         "ReplacementJobId")
                        VALUES
                        (@p_id, @p_user_id, 'Create', 440, @p_product_id, 'A create job with a product',
                         'Queued', NULL, NULL, 0, false,
                         now(), NULL, now(), NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL);
                        """,
                        new object[]
                        {
                            new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = Guid.NewGuid() },
                            new NpgsqlParameter("p_user_id", NpgsqlDbType.Uuid) { Value = admin },
                            new NpgsqlParameter("p_product_id", NpgsqlDbType.Uuid) { Value = productId },
                        });
                },
                "the CHECK constraint refused the row");

            var postgres = exception;

            Assert.NotNull(postgres, "the refusal came from PostgreSQL");
            Assert.Equal(
                PostgresErrorCodes.CheckViolation,
                postgres!.SqlState,
                "the refusal is a check-constraint violation");

            Assert.True(
                postgres.ConstraintName != null
                && postgres.ConstraintName.Contains(
                    "CHK_AiGenerationJobs_Operation_Product",
                    StringComparison.Ordinal),
                $"the violated constraint is the operation/product rule ({postgres.ConstraintName})");
        });
    }

    // ---------------------------------------------------------------------
    // The conditional transitions
    // ---------------------------------------------------------------------

    private void RegisterConditionalTransitions()
    {
        TestRunner.Test(Suite, "A legal transition is applied", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var jobId = await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var claimed = await service.MarkProcessingAsync(jobId, AiGenerationJobStages.FetchingData);
            Assert.NotNull(claimed, "the claim was applied");
            Assert.Equal(AiGenerationJobStatuses.Processing, claimed!.Status, "the job is Processing");

            var completed = await service.CompleteAsync(
                jobId,
                "{\"ok\":true}",
                AiGenerationJobStages.FetchingData,
                TimeSpan.FromHours(24));

            Assert.True(completed, "the completion was applied");
            Assert.Equal(
                AiGenerationJobStatuses.Completed,
                await _schema.StatusOfAsync(jobId),
                "the job is Completed");
        });

        TestRunner.Test(Suite, "An illegal transition affects zero rows", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            // A QUEUED job. The completion requires a PROCESSING job.
            var jobId = await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var completed = await service.CompleteAsync(
                jobId,
                "{\"ok\":true}",
                AiGenerationJobStages.FetchingData,
                TimeSpan.FromHours(24));

            Assert.False(completed, "the completion was refused — zero rows affected");

            var failed = await service.FailAsync(
                jobId,
                "upstream_error",
                "The upstream failed.",
                AiGenerationJobStages.FetchingData,
                TimeSpan.FromHours(24));

            Assert.False(failed, "the failure was refused — zero rows affected");

            var acknowledged = await service.AcknowledgeCancellationAsync(jobId, TimeSpan.FromHours(24));

            Assert.False(acknowledged, "the acknowledgement was refused — zero rows affected");

            // The job is untouched.
            Assert.Equal(
                AiGenerationJobStatuses.Queued,
                await _schema.StatusOfAsync(jobId),
                "the queued job was not moved");

            var result = await _schema.ScalarAsync(
                "SELECT \"Result\" FROM \"AiGenerationJobs\" WHERE \"Id\" = @p_id;",
                new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = jobId } });

            Assert.Null(result, "no result was written");
        });

        TestRunner.Test(Suite, "A terminal job can never be reactivated", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var jobId = await _schema.SeedJobAsync(
                admin,
                status: AiGenerationJobStatuses.Completed,
                createdAt: DateTime.UtcNow);

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            // Every transition that could revive the job is refused.
            var claimed = await service.MarkProcessingAsync(jobId, AiGenerationJobStages.FetchingData);
            Assert.Null(claimed, "the claim was refused");

            var retried = await service.ScheduleRetryAsync(
                jobId,
                DateTime.UtcNow.AddMinutes(-1),
                "upstream_unavailable",
                "The upstream is unavailable.",
                AiGenerationJobStages.FetchingData);

            Assert.False(retried, "the retry scheduling was refused");

            var acknowledged = await service.AcknowledgeCancellationAsync(jobId, TimeSpan.FromHours(24));
            Assert.False(acknowledged, "the acknowledgement was refused");

            var failed = await service.FailAsync(
                jobId,
                "upstream_error",
                "The upstream failed.",
                AiGenerationJobStages.FetchingData,
                TimeSpan.FromHours(24));

            Assert.False(failed, "the failure was refused");

            Assert.Equal(
                AiGenerationJobStatuses.Completed,
                await _schema.StatusOfAsync(jobId),
                "the job is still Completed");
        });

        TestRunner.Test(Suite, "The terminal transition writes the retention deadline and the completion time", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var jobId = await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            await service.MarkProcessingAsync(jobId, AiGenerationJobStages.FetchingData);
            await service.CompleteAsync(
                jobId,
                "{\"ok\":true}",
                AiGenerationJobStages.FetchingData,
                TimeSpan.FromHours(24));

            var persisted = await LoadAsync(jobId);

            Assert.NotNull(persisted, "the job is still there");
            Assert.True(persisted!.ExpiresAt.HasValue, "the terminal transition wrote the deadline");
            Assert.True(persisted.CompletedAt.HasValue, "the terminal transition wrote the completion time");

            // The deadline is roughly the retention window away.
            var delta = persisted.ExpiresAt!.Value - persisted.CompletedAt!.Value;
            Assert.True(
                Math.Abs(delta.TotalHours - 24) < 0.1,
                $"the deadline is one retention window away ({delta.TotalHours} hours)");
        });

        TestRunner.Test(Suite, "The database refuses to let an active job carry a deadline", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var exception = await Assert.ThrowsAsync<PostgresException>(
                async () =>
                {
                    await _schema.ExecuteAsync(
                        """
                        INSERT INTO "AiGenerationJobs"
                        ("Id", "UserId", "OperationType", "SteamAppId", "ProductId", "ProductName",
                         "Status", "Stage", "ProgressMessage", "AttemptCount", "CancelRequested",
                         "CreatedAt", "StartedAt", "UpdatedAt", "CompletedAt", "NextAttemptAt",
                         "ExpiresAt", "ErrorCode", "ErrorMessage", "Result", "EditedDraft",
                         "ReplacementJobId")
                        VALUES
                        (@p_id, @p_user_id, 'Create', 440, NULL, 'An active job with a deadline',
                         'Queued', NULL, NULL, 0, false,
                         now(), NULL, now(), NULL, NULL, @p_expires_at, NULL, NULL, NULL, NULL, NULL);
                        """,
                        new object[]
                        {
                            new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = Guid.NewGuid() },
                            new NpgsqlParameter("p_user_id", NpgsqlDbType.Uuid) { Value = admin },
                            new NpgsqlParameter("p_expires_at", NpgsqlDbType.TimestampTz)
                            {
                                Value = DateTime.UtcNow.AddHours(24),
                            },
                        });
                },
                "the CHECK constraint refused the active job with a deadline");

            var postgres = exception;

            Assert.NotNull(postgres, "the refusal came from PostgreSQL");
            Assert.Equal(
                PostgresErrorCodes.CheckViolation,
                postgres!.SqlState,
                "the refusal is a check-constraint violation");

            Assert.True(
                postgres.ConstraintName != null
                && postgres.ConstraintName.Contains(
                    "CHK_AiGenerationJobs_Active_NoExpiry",
                    StringComparison.Ordinal),
                $"the violated constraint is the active-no-expiry rule ({postgres.ConstraintName})");
        });
    }

    // ---------------------------------------------------------------------
    // Owner isolation
    // ---------------------------------------------------------------------

    private void RegisterOwnerIsolation()
    {
        TestRunner.Test(Suite, "A job owned by one Admin is invisible to another", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var adminA = await _schema.SeedAdminAsync(roleId);
            var adminB = await _schema.SeedAdminAsync(roleId);

            var jobId = await _schema.SeedJobAsync(adminA, createdAt: DateTime.UtcNow);

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var byOwner = await service.GetJobAsync(adminA, jobId);
            Assert.NotNull(byOwner, "the owner can see the job");

            var byOther = await service.GetJobAsync(adminB, jobId);
            Assert.Null(byOther, "the other Admin cannot see the job");

            // The other Admin's own list is empty.
            var (active, recent) = await service.GetOwnerJobsAsync(adminB);
            Assert.Null(active, "the other Admin has no active job");
            Assert.Equal(0, recent.Count, "the other Admin has no jobs");
        });
    }

    // ---------------------------------------------------------------------
    // The jsonb round trip
    // ---------------------------------------------------------------------

    private void RegisterJsonbRoundTrip()
    {
        TestRunner.Test(Suite, "The jsonb payload round trips with nested structures, non-ASCII text and escapes", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var jobId = await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);

            // A payload with a nested object, a nested array, non-ASCII
            // text (Vietnamese diacritics, an emoji, CJK), and the
            // escape sequences a JSON document must survive.
            var payload = new
            {
                title = "Aurora's Echo — \"Echo\"",
                unicode = "Bóng đèn — 日本語 — 🎮 — Ω",
                nested = new
                {
                    depth = 3,
                    list = new[] { 1, 2, 3 },
                    deeper = new { flag = true, ratio = 0.125 },
                },
                escapes = "line1\nline2\ttabbed\\backslash\"quoted\"",
                control = "",
            };

            var json = JsonSerializer.Serialize(payload);

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            await service.MarkProcessingAsync(jobId, AiGenerationJobStages.FetchingData);

            var written = await service.CompleteAsync(
                jobId,
                json,
                AiGenerationJobStages.FetchingData,
                TimeSpan.FromHours(24));

            Assert.True(written, "the result was written");

            // Read the raw column back and compare it semantically.
            var raw = await _schema.ScalarAsync(
                "SELECT \"Result\" FROM \"AiGenerationJobs\" WHERE \"Id\" = @p_id;",
                new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = jobId } });

            Assert.NotNull(raw, "the result column holds a value");

            var readBack = raw!.ToString()!;

            Assert.True(
                readBack.Contains("Bóng đèn", StringComparison.Ordinal),
                "the non-ASCII text survived");

            Assert.True(
                readBack.Contains("🎮", StringComparison.Ordinal),
                "the surrogate pair survived");

            // The column is really jsonb: PostgreSQL normalises a jsonb
            // document — it reorders the object keys (by key length, then
            // bytewise) and normalises the number and string forms — so
            // the stored form is a canonical JSON document rather than
            // the exact bytes that were sent.
            //
            // The round trip is therefore asserted SEMANTICALLY: both
            // documents are parsed and then re-serialised through a
            // canonicaliser that sorts every object's keys, so the
            // comparison is independent of PostgreSQL's key ordering but
            // still exact for every value.
            Assert.Equal(
                Canonicalize(JsonSerializer.Deserialize<JsonElement>(json)),
                Canonicalize(JsonSerializer.Deserialize<JsonElement>(readBack)),
                "the payload round trips semantically");

            // The nested structures survived intact.
            var element = JsonSerializer.Deserialize<JsonElement>(readBack);

            Assert.Equal(
                3,
                element.GetProperty("nested").GetProperty("depth").GetInt32(),
                "the nested value survived");

            Assert.Equal(
                3,
                element.GetProperty("nested").GetProperty("list").GetArrayLength(),
                "the nested array survived");

            Assert.True(
                element.GetProperty("nested").GetProperty("deeper").GetProperty("flag").GetBoolean(),
                "the deeply nested flag survived");

            Assert.Equal(
                "line1\nline2\ttabbed\\backslash\"quoted\"",
                element.GetProperty("escapes").GetString(),
                "the embedded escapes survived");
        });

        TestRunner.Test(Suite, "The result column is a real jsonb column", async () =>
        {
            await _schema.ResetAsync();

            var type = await _schema.ScalarAsync(
                """
                SELECT data_type
                FROM information_schema.columns
                WHERE table_schema = 'h_wg_integration'
                  AND table_name = 'AiGenerationJobs'
                  AND column_name = 'Result';
                """,
                Array.Empty<object>());

            Assert.Equal("jsonb", type as string, "the column type is jsonb");
        });
    }

    // ---------------------------------------------------------------------
    // The deletion behaviour
    // ---------------------------------------------------------------------

    private void RegisterDeletionBehaviour()
    {
        TestRunner.Test(Suite, "Deleting the product keeps the Edit job, nulls its ProductId and retains its data", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);
            var productId = await _schema.SeedProductAsync("A doomed product");

            var jobId = await _schema.SeedJobAsync(
                admin,
                status: AiGenerationJobStatuses.Completed,
                createdAt: DateTime.UtcNow,
                operationType: AiGenerationJobOperationTypes.Edit,
                productId: productId,
                productName: "A doomed product");

            await _schema.ExecuteAsync(
                "UPDATE \"AiGenerationJobs\" SET \"Result\" = @p_result, \"EditedDraft\" = @p_draft "
                + "WHERE \"Id\" = @p_id;",
                new object[]
                {
                    new NpgsqlParameter("p_result", NpgsqlDbType.Jsonb) { Value = "{\"ok\":true}" },
                    new NpgsqlParameter("p_draft", NpgsqlDbType.Text) { Value = "The Admin's edited draft." },
                    new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = jobId },
                });

            // The product is deleted.
            await _schema.ExecuteAsync(
                "DELETE FROM \"Products\" WHERE \"Id\" = @p_id;",
                new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = productId } });

            var persisted = await LoadAsync(jobId);

            Assert.NotNull(persisted, "the job survived the product's deletion");
            Assert.Null(persisted!.ProductId, "the product link was nulled");
            Assert.Equal("A doomed product", persisted.ProductName, "the product name of record survived");
            Assert.Equal("{\"ok\": true}", persisted.Result, "the result survived");
            Assert.Equal("The Admin's edited draft.", persisted.EditedDraft, "the draft survived");
            Assert.Equal(AiGenerationJobStatuses.Completed, persisted.Status, "the status survived");
        });

        TestRunner.Test(Suite, "Deleting the Admin cascades to the owned jobs", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);
            var other = await _schema.SeedAdminAsync(roleId);

            var owned = await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);
            var notOwned = await _schema.SeedJobAsync(other, createdAt: DateTime.UtcNow);

            await _schema.ExecuteAsync(
                "DELETE FROM \"Users\" WHERE \"Id\" = @p_id;",
                new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = admin } });

            Assert.Null(await LoadAsync(owned), "the owned job was cascaded away");
            Assert.NotNull(await LoadAsync(notOwned), "the other Admin's job survived");
        });

        TestRunner.Test(Suite, "A late worker result after the Admin's deletion cannot recreate the row", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var jobId = await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            await service.MarkProcessingAsync(jobId, AiGenerationJobStages.FetchingData);

            // The Admin is deleted while the upstream request is in flight.
            await _schema.ExecuteAsync(
                "DELETE FROM \"Users\" WHERE \"Id\" = @p_id;",
                new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = admin } });

            // The worker persists its late result.
            var written = await service.CompleteAsync(
                jobId,
                "{\"ok\":true}",
                AiGenerationJobStages.FetchingData,
                TimeSpan.FromHours(24));

            Assert.False(written, "the late result was refused — zero rows affected");

            Assert.Equal(
                0L,
                await _schema.CountJobsAsync(),
                "no row was re-created");
        });
    }

    // ---------------------------------------------------------------------
    // Cancellation
    // ---------------------------------------------------------------------

    private void RegisterCancellation()
    {
        TestRunner.Test(Suite, "A queued job is cancelled immediately", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var jobId = await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var (job, alreadyCancelled) = await service.RequestCancellationAsync(
                admin,
                jobId,
                TimeSpan.FromHours(24));

            Assert.True(alreadyCancelled, "the queued job was cancelled immediately");
            Assert.Equal(AiGenerationJobStatuses.Cancelled, job.Status, "the job is Cancelled");

            var persisted = await LoadAsync(jobId);

            Assert.NotNull(persisted, "the job is still there");
            Assert.True(persisted!.ExpiresAt.HasValue, "the cancellation wrote the retention deadline");
            Assert.True(persisted.CompletedAt.HasValue, "the cancellation wrote the completion time");
            Assert.Null(persisted.Result, "the cancelled job carries no result");

            // The job is no longer claimable.
            var claimed = await service.ClaimNextJobAsync();
            Assert.Null(claimed, "the cancelled job was not claimed");
        });

        TestRunner.Test(Suite, "Cancelling a delayed retry removes it from future claiming", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var jobId = await _schema.SeedJobAsync(
                admin,
                createdAt: DateTime.UtcNow.AddMinutes(-10),
                nextAttemptAt: DateTime.UtcNow.AddMinutes(-1));

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var (job, alreadyCancelled) = await service.RequestCancellationAsync(
                admin,
                jobId,
                TimeSpan.FromHours(24));

            Assert.True(alreadyCancelled, "the delayed retry was cancelled immediately");
            Assert.Equal(AiGenerationJobStatuses.Cancelled, job.Status, "the job is Cancelled");

            var nextAttempt = await _schema.ScalarAsync(
                "SELECT \"NextAttemptAt\" FROM \"AiGenerationJobs\" WHERE \"Id\" = @p_id;",
                new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = jobId } });

            Assert.Null(nextAttempt, "the retry schedule was cleared");

            var claimed = await service.ClaimNextJobAsync();
            Assert.Null(claimed, "the cancelled delayed retry is not claimable");
        });

        TestRunner.Test(Suite, "A processing job stays Processing until the worker acknowledges the cancellation", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var jobId = await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            await service.MarkProcessingAsync(jobId, AiGenerationJobStages.FetchingData);

            // The Admin requests the cancellation. The job is PROCESSING,
            // so the request only records the durable flag.
            var (job, alreadyCancelled) = await service.RequestCancellationAsync(
                admin,
                jobId,
                TimeSpan.FromHours(24));

            Assert.False(alreadyCancelled, "the processing job was not cancelled immediately");
            Assert.Equal(AiGenerationJobStatuses.Processing, job.Status, "the job is still Processing");
            Assert.True(job.CancelRequested, "the durable cancellation flag is set");

            Assert.Equal(
                AiGenerationJobStatuses.Processing,
                await _schema.StatusOfAsync(jobId),
                "the persisted status is still Processing");

            // The stage is unchanged.
            var stage = await _schema.ScalarAsync(
                "SELECT \"Stage\" FROM \"AiGenerationJobs\" WHERE \"Id\" = @p_id;",
                new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = jobId } });

            Assert.Equal(
                AiGenerationJobStages.FetchingData,
                stage as string,
                "the processing stage remains FetchingData");

            // The worker acknowledges the cancellation.
            var acknowledged = await service.AcknowledgeCancellationAsync(jobId, TimeSpan.FromHours(24));
            Assert.True(acknowledged, "the acknowledgement was applied");

            Assert.Equal(
                AiGenerationJobStatuses.Cancelled,
                await _schema.StatusOfAsync(jobId),
                "the job is Cancelled");
        });

        TestRunner.Test(Suite, "A late result on a cancelled job is rejected and no result is stored", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var jobId = await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            await service.MarkProcessingAsync(jobId, AiGenerationJobStages.FetchingData);
            await service.AcknowledgeCancellationAsync(jobId, TimeSpan.FromHours(24));

            // The worker's late result arrives after the cancellation.
            var written = await service.CompleteAsync(
                jobId,
                "{\"ok\":true}",
                AiGenerationJobStages.FetchingData,
                TimeSpan.FromHours(24));

            Assert.False(written, "the late result was refused — zero rows affected");

            var result = await _schema.ScalarAsync(
                "SELECT \"Result\" FROM \"AiGenerationJobs\" WHERE \"Id\" = @p_id;",
                new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = jobId } });

            Assert.Null(result, "the cancelled job carries no generated result");

            Assert.Equal(
                AiGenerationJobStatuses.Cancelled,
                await _schema.StatusOfAsync(jobId),
                "the job is still Cancelled");
        });

        TestRunner.Test(Suite, "No row ever carries the Generating or the Regenerating stage", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var jobId = await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            await service.MarkProcessingAsync(jobId, AiGenerationJobStages.FetchingData);
            await service.CompleteAsync(
                jobId,
                "{\"ok\":true}",
                AiGenerationJobStages.FetchingData,
                TimeSpan.FromHours(24));

            var offending = await _schema.ScalarAsync(
                "SELECT COUNT(*) FROM \"AiGenerationJobs\" "
                + "WHERE \"Stage\" IN ('Generating','Regenerating');",
                Array.Empty<object>());

            Assert.Equal(0L, Convert.ToInt64(offending!), "no row carries a forbidden stage");
        });
    }

    // ---------------------------------------------------------------------
    // The startup reconciliation
    // ---------------------------------------------------------------------

    private void RegisterReconciliation()
    {
        TestRunner.Test(Suite, "The reconciliation turns an interrupted Processing job into a Failed one", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var jobId = await _schema.SeedJobAsync(
                admin,
                status: AiGenerationJobStatuses.Processing,
                createdAt: DateTime.UtcNow.AddMinutes(-5));

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var affected = await service.ReconcileInterruptedJobsAsync(TimeSpan.FromHours(24));

            Assert.Equal(1, affected, "exactly one row was reconciled");

            var persisted = await LoadAsync(jobId);

            Assert.NotNull(persisted, "the job is still there");
            Assert.Equal(AiGenerationJobStatuses.Failed, persisted!.Status, "the job is Failed");
            Assert.Equal(
                "interrupted_by_restart",
                persisted.ErrorCode,
                "the stable interruption error code");

            Assert.True(persisted.ExpiresAt.HasValue, "the reconciled job carries a retention deadline");
            Assert.True(persisted.CompletedAt.HasValue, "the reconciled job carries a completion time");

            // The message is sanitised: no hostname, no port, no token.
            Assert.NotNull(persisted.ErrorMessage, "the reconciled job carries a message");
            Assert.True(
                !persisted.ErrorMessage!.Contains("://", StringComparison.Ordinal),
                $"the message carries no URL ({persisted.ErrorMessage})");
        });

        TestRunner.Test(Suite, "A queued job survives the reconciliation untouched", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var jobId = await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var affected = await service.ReconcileInterruptedJobsAsync(TimeSpan.FromHours(24));

            Assert.Equal(0, affected, "no row was reconciled");

            var persisted = await LoadAsync(jobId);

            Assert.NotNull(persisted, "the job survived");
            Assert.Equal(AiGenerationJobStatuses.Queued, persisted!.Status, "the job is still Queued");
            Assert.Null(persisted.ErrorCode, "no error code was written");
            Assert.Null(persisted.StartedAt, "the job was never started");

            // And it is still claimable.
            var claimed = await service.ClaimNextJobAsync();
            Assert.NotNull(claimed, "the queued job is still claimable");
        });

        TestRunner.Test(Suite, "A delayed retry survives the reconciliation with its schedule intact", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var nextAttemptAt = DateTime.UtcNow.AddMinutes(20);

            var jobId = await _schema.SeedJobAsync(
                admin,
                createdAt: DateTime.UtcNow.AddMinutes(-5),
                nextAttemptAt: nextAttemptAt);

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var affected = await service.ReconcileInterruptedJobsAsync(TimeSpan.FromHours(24));

            Assert.Equal(0, affected, "no row was reconciled");

            var persisted = await LoadAsync(jobId);

            Assert.NotNull(persisted, "the job survived");
            Assert.Equal(AiGenerationJobStatuses.Queued, persisted!.Status, "the job is still Queued");
            Assert.True(persisted.NextAttemptAt.HasValue, "the retry schedule survived");

            // PostgreSQL's "timestamp with time zone" has microsecond
            // resolution, so the value is compared at that resolution —
            // the .NET tick count is finer than the column can carry.
            Assert.Equal(
                TruncateToMicroseconds(nextAttemptAt),
                TruncateToMicroseconds(persisted.NextAttemptAt!.Value),
                "the retry schedule is unchanged");
        });
    }

    // ---------------------------------------------------------------------
    // The manual retry
    // ---------------------------------------------------------------------

    private void RegisterManualRetry()
    {
        TestRunner.Test(Suite, "A manual retry creates a new UUID linked to the old job and leaves the old job unchanged", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);
            var productId = await _schema.SeedProductAsync("A retried product");

            var originalId = await _schema.SeedJobAsync(
                admin,
                status: AiGenerationJobStatuses.Failed,
                createdAt: DateTime.UtcNow.AddMinutes(-30),
                operationType: AiGenerationJobOperationTypes.Edit,
                productId: productId);

            await _schema.ExecuteAsync(
                "UPDATE \"AiGenerationJobs\" SET \"ErrorCode\" = @p_code, \"ErrorMessage\" = @p_message "
                + "WHERE \"Id\" = @p_id;",
                new object[]
                {
                    new NpgsqlParameter("p_code", NpgsqlDbType.Varchar) { Value = "upstream_error" },
                    new NpgsqlParameter("p_message", NpgsqlDbType.Varchar) { Value = "The upstream failed." },
                    new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = originalId },
                });

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var replacement = await service.RetryJobAsync(admin, originalId);

            Assert.NotEqual(
                originalId.ToString("N"),
                replacement.Id.ToString("N"),
                "the retry has a new identifier");

            Assert.Equal(
                originalId.ToString("N"),
                replacement.ReplacementJobId!.Value.ToString("N"),
                "the retry links back to the job it replaces");

            Assert.Equal(AiGenerationJobStatuses.Queued, replacement.Status, "the retry is Queued");
            Assert.Equal(0, replacement.AttemptCount, "the retry's attempt count");
            Assert.Null(replacement.NextAttemptAt, "the retry has no schedule");
            Assert.Null(replacement.ExpiresAt, "the retry has no deadline");
            Assert.Equal(AiGenerationJobOperationTypes.Edit, replacement.OperationType, "the operation type");
            Assert.Equal(productId, replacement.ProductId, "the product link");
            Assert.Equal(440, replacement.SteamAppId, "the Steam App ID");

            // The old job is untouched.
            var original = await LoadAsync(originalId);

            Assert.NotNull(original, "the old job survives");
            Assert.Equal(AiGenerationJobStatuses.Failed, original!.Status, "the old job is still Failed");
            Assert.Equal("upstream_error", original.ErrorCode, "the old job keeps its error code");
            Assert.Equal("The upstream failed.", original.ErrorMessage, "the old job keeps its message");
            Assert.Null(original.ReplacementJobId, "the old job was not modified");
        });

        TestRunner.Test(Suite, "A retry of a still-active job is refused", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var jobId = await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            await Assert.ThrowsAsync<Services.Implementations.ApiException>(
                async () => await service.RetryJobAsync(admin, jobId),
                "the retry of an active job was refused");
        });

        // ── The retry's Steam identity ────────────────────────────────
        //
        // The identity pair is resolved BEFORE the job is loaded, so a
        // malformed pair is refused without touching the database. The
        // three properties below are the ones the database alone can
        // prove: the replacement's stored identity, the replaced job's
        // immutability, and the Admin's one-active-job slot.

        TestRunner.Test(Suite, "A retry with a replacement identity stores the supplied pair and leaves the replaced job untouched", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);
            var productId = await _schema.SeedProductAsync("The original product");

            var originalId = await _schema.SeedJobAsync(
                admin,
                status: AiGenerationJobStatuses.Failed,
                createdAt: DateTime.UtcNow.AddMinutes(-30),
                operationType: AiGenerationJobOperationTypes.Edit,
                productId: productId,
                productName: "The original game");

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var replacement = await service.RetryJobAsync(
                admin,
                originalId,
                new AdminAiRetryGenerationJobRequest
                {
                    SteamAppId = 570,
                    ProductName = "  Dota 2  ",
                });

            // The replacement carries the SUPPLIED identity, trimmed.
            Assert.Equal(570, replacement.SteamAppId, "the replacement carries the supplied App ID");
            Assert.Equal("Dota 2", replacement.ProductName, "the replacement carries the trimmed supplied name");
            Assert.Equal(productId, replacement.ProductId, "the product link is preserved");
            Assert.Equal(AiGenerationJobOperationTypes.Edit, replacement.OperationType, "the operation type is preserved");

            // The replacement links back to the replaced job.
            Assert.Equal(
                originalId.ToString("N"),
                replacement.ReplacementJobId!.Value.ToString("N"),
                "the replacement links back to the job it replaces");

            // The replaced job is untouched — its identity, its status and
            // its replacement link are all exactly as they were.
            var original = await LoadAsync(originalId);

            Assert.NotNull(original, "the replaced job survives");
            Assert.Equal(440, original!.SteamAppId, "the replaced job keeps its App ID");
            Assert.Equal("The original game", original.ProductName, "the replaced job keeps its product name");
            Assert.Equal(AiGenerationJobStatuses.Failed, original.Status, "the replaced job is still Failed");
            Assert.Null(original.ReplacementJobId, "the replaced job's replacement link is untouched");

            // Only one new row was created.
            Assert.Equal(2, await _schema.CountJobsAsync(), "exactly one row was added");
        });

        TestRunner.Test(Suite, "A retry with no identity keeps the replaced job's identity", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var originalId = await _schema.SeedJobAsync(
                admin,
                status: AiGenerationJobStatuses.Failed,
                createdAt: DateTime.UtcNow.AddMinutes(-30),
                productName: "The original game");

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var replacement = await service.RetryJobAsync(admin, originalId);

            Assert.Equal(440, replacement.SteamAppId, "the App ID comes from the replaced job");
            Assert.Equal("The original game", replacement.ProductName, "the product name comes from the replaced job");
        });

        TestRunner.Test(Suite, "A refused retry creates no row and consumes no active-job slot", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var originalId = await _schema.SeedJobAsync(
                admin,
                status: AiGenerationJobStatuses.Failed,
                createdAt: DateTime.UtcNow.AddMinutes(-30),
                productName: "The original game");

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            // An App ID without a name is refused.
            var error = await Assert.ThrowsAsync<Services.Implementations.ApiException>(
                async () => await service.RetryJobAsync(
                    admin,
                    originalId,
                    new AdminAiRetryGenerationJobRequest { SteamAppId = 570 }),
                "a partial identity is refused");

            Assert.Equal(400, error.StatusCode, "the refusal is a bad request");

            // A name without an App ID is refused — including a blank one.
            await Assert.ThrowsAsync<Services.Implementations.ApiException>(
                async () => await service.RetryJobAsync(
                    admin,
                    originalId,
                    new AdminAiRetryGenerationJobRequest { ProductName = "Dota 2" }),
                "a name without an App ID is refused");

            await Assert.ThrowsAsync<Services.Implementations.ApiException>(
                async () => await service.RetryJobAsync(
                    admin,
                    originalId,
                    new AdminAiRetryGenerationJobRequest { ProductName = "   " }),
                "a whitespace-only name is refused");

            // An out-of-range App ID is refused.
            await Assert.ThrowsAsync<Services.Implementations.ApiException>(
                async () => await service.RetryJobAsync(
                    admin,
                    originalId,
                    new AdminAiRetryGenerationJobRequest
                    {
                        SteamAppId = int.MinValue,
                        ProductName = "Dota 2",
                    }),
                "an out-of-range App ID is refused");

            // Nothing was created, and the replaced job is untouched.
            Assert.Equal(1, await _schema.CountJobsAsync(), "no row was created");

            var original = await LoadAsync(originalId);

            Assert.NotNull(original, "the replaced job survives");
            Assert.Equal(440, original!.SteamAppId, "the replaced job keeps its App ID");
            Assert.Equal("The original game", original.ProductName, "the replaced job keeps its product name");
            Assert.Null(original.ReplacementJobId, "the replaced job's replacement link is untouched");

            // The Admin's one-active-job slot is untouched: a valid retry
            // now succeeds, which it could not if the slot had been
            // consumed by a refused request.
            await using var slot = _schema.CreateContext();
            {
                var service2 = new AiGenerationJobService(slot);
                var replacement = await service2.RetryJobAsync(admin, originalId);

                Assert.Equal(AiGenerationJobStatuses.Queued, replacement.Status, "the slot was not consumed");
            }
        });
    }

    // ---------------------------------------------------------------------
    // The retention sweep
    // ---------------------------------------------------------------------

    private void RegisterRetention()
    {
        TestRunner.Test(Suite, "The retention sweep deletes the expired terminal jobs and keeps everything else", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var adminA = await _schema.SeedAdminAsync(roleId);
            var adminB = await _schema.SeedAdminAsync(roleId);
            var adminC = await _schema.SeedAdminAsync(roleId);
            var adminD = await _schema.SeedAdminAsync(roleId);

            var now = DateTime.UtcNow;

            // Expired and terminal — deleted.
            var expired = await _schema.SeedJobAsync(
                adminA,
                status: AiGenerationJobStatuses.Completed,
                createdAt: now.AddHours(-48),
                expiresAt: now.AddHours(-1));

            // Terminal but not yet expired — kept.
            var notExpired = await _schema.SeedJobAsync(
                adminB,
                status: AiGenerationJobStatuses.Completed,
                createdAt: now.AddHours(-2),
                expiresAt: now.AddHours(22));

            // Active — kept.
            var active = await _schema.SeedJobAsync(
                adminC,
                status: AiGenerationJobStatuses.Processing,
                createdAt: now.AddHours(-2));

            // A delayed retry — kept, even though it carries a deadline.
            var delayed = await _schema.SeedJobAsync(
                adminD,
                status: AiGenerationJobStatuses.Queued,
                createdAt: now.AddHours(-2),
                nextAttemptAt: now.AddHours(1));

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var deleted = await service.DeleteExpiredAsync();

            Assert.Equal(1, deleted, "exactly one row was deleted");
            Assert.Null(await LoadAsync(expired), "the expired terminal job was deleted");
            Assert.NotNull(await LoadAsync(notExpired), "the non-expired terminal job survived");
            Assert.NotNull(await LoadAsync(active), "the active job survived");
            Assert.NotNull(await LoadAsync(delayed), "the delayed retry survived");
        });

        TestRunner.Test(Suite, "A delayed retry is protected by the NextAttemptAt IS NULL predicate", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var now = DateTime.UtcNow;

            // A job that waits for a retry. It is QUEUED — an active job —
            // so it carries no deadline: the database's
            // CHK_AiGenerationJobs_Active_NoExpiry constraint forbids an
            // active row from carrying one.
            var jobId = await _schema.SeedJobAsync(
                admin,
                status: AiGenerationJobStatuses.Queued,
                createdAt: now.AddHours(-48),
                nextAttemptAt: now.AddHours(1));

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            // The candidate query must not return it.
            var candidates = await service.SelectCleanupCandidatesAsync(now, 100);

            Assert.True(
                !candidates.Any(c => c.JobId == jobId),
                "the candidate query excluded the delayed retry");

            // The single-statement sweep must not delete it.
            var deleted = await service.DeleteExpiredAsync();
            Assert.Equal(0, deleted, "the sweep deleted nothing");

            Assert.NotNull(await LoadAsync(jobId), "the delayed retry survived");

            // The conditional delete must not delete it either.
            var removed = await service.DeleteExpiredJobAsync(jobId, now);
            Assert.False(removed, "the conditional delete refused the delayed retry");

            Assert.NotNull(await LoadAsync(jobId), "the delayed retry still survived");
        });

        TestRunner.Test(Suite, "The database makes a delayed retry with a deadline unreachable", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var now = DateTime.UtcNow;

            // The state the sweep's "NextAttemptAt IS NULL" predicate
            // defends against — a QUEUED job that waits for a retry AND
            // carries a stale deadline — is unreachable in the database:
            // CHK_AiGenerationJobs_Active_NoExpiry forbids an active row
            // from carrying a deadline at all.
            //
            // The predicate is therefore a defence in depth, and the
            // constraint is the primary guard. This test proves the
            // constraint really holds against a live PostgreSQL server.
            var exception = await Assert.ThrowsAsync<PostgresException>(
                async () =>
                {
                    await _schema.ExecuteAsync(
                        """
                        INSERT INTO "AiGenerationJobs"
                        ("Id", "UserId", "OperationType", "SteamAppId", "ProductId", "ProductName",
                         "Status", "Stage", "ProgressMessage", "AttemptCount", "CancelRequested",
                         "CreatedAt", "StartedAt", "UpdatedAt", "CompletedAt", "NextAttemptAt",
                         "ExpiresAt", "ErrorCode", "ErrorMessage", "Result", "EditedDraft",
                         "ReplacementJobId")
                        VALUES
                        (@p_id, @p_user_id, 'Create', 440, NULL, 'A delayed retry with a deadline',
                         'Queued', NULL, NULL, 0, false,
                         now(), NULL, now(), NULL, @p_next_attempt_at, @p_expires_at,
                         NULL, NULL, NULL, NULL, NULL);
                        """,
                        new object[]
                        {
                            new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = Guid.NewGuid() },
                            new NpgsqlParameter("p_user_id", NpgsqlDbType.Uuid) { Value = admin },
                            new NpgsqlParameter("p_next_attempt_at", NpgsqlDbType.TimestampTz)
                            {
                                Value = now.AddHours(1),
                            },
                            new NpgsqlParameter("p_expires_at", NpgsqlDbType.TimestampTz)
                            {
                                Value = now.AddHours(-1),
                            },
                        });
                },
                "the database refused the delayed retry with a deadline");

            var postgres = exception;

            Assert.NotNull(postgres, "the refusal came from PostgreSQL");
            Assert.Equal(
                PostgresErrorCodes.CheckViolation,
                postgres!.SqlState,
                "the refusal is a check-constraint violation");

            Assert.True(
                postgres.ConstraintName != null
                && postgres.ConstraintName.Contains(
                    "CHK_AiGenerationJobs_Active_NoExpiry",
                    StringComparison.Ordinal),
                $"the violated constraint is the active-no-expiry rule ({postgres.ConstraintName})");
        });

        TestRunner.Test(Suite, "The conditional delete removes a row only while its predicate holds", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var now = DateTime.UtcNow;

            var jobId = await _schema.SeedJobAsync(
                admin,
                status: AiGenerationJobStatuses.Completed,
                createdAt: now.AddHours(-48),
                expiresAt: now.AddHours(-1));

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            // A deadline that has not passed refuses the delete.
            var tooEarly = await service.DeleteExpiredJobAsync(jobId, now.AddHours(-2));
            Assert.False(tooEarly, "the delete was refused before the deadline");
            Assert.NotNull(await LoadAsync(jobId), "the row survived the premature delete");

            // The passed deadline permits it.
            var removed = await service.DeleteExpiredJobAsync(jobId, now);
            Assert.True(removed, "the delete was applied");
            Assert.Null(await LoadAsync(jobId), "the row was deleted");
        });

        TestRunner.Test(Suite, "A concurrent state change prevents the conditional delete", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var now = DateTime.UtcNow;

            var jobId = await _schema.SeedJobAsync(
                admin,
                status: AiGenerationJobStatuses.Completed,
                createdAt: now.AddHours(-48),
                expiresAt: now.AddHours(-1));

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            // The candidate query selects the row.
            var candidates = await service.SelectCleanupCandidatesAsync(now, 100);
            Assert.True(
                candidates.Any(c => c.JobId == jobId),
                "the row was selected as a candidate");

            // Before the delete, the row's state changes: it becomes
            // active again. The delete re-asserts the predicate at the
            // storage layer, so it affects zero rows.
            await _schema.ExecuteAsync(
                "UPDATE \"AiGenerationJobs\" SET \"Status\" = 'Queued', \"CompletedAt\" = NULL, "
                + "\"ExpiresAt\" = NULL, \"NextAttemptAt\" = @p_next "
                + "WHERE \"Id\" = @p_id;",
                new object[]
                {
                    new NpgsqlParameter("p_next", NpgsqlDbType.TimestampTz)
                    {
                        Value = now.AddMinutes(5),
                    },
                    new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = jobId },
                });

            var removed = await service.DeleteExpiredJobAsync(jobId, now);

            Assert.False(removed, "the conditional delete affected zero rows");
            Assert.NotNull(await LoadAsync(jobId), "the row survived the concurrent state change");
        });
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    /// <summary>
    /// Truncates a timestamp to PostgreSQL's microsecond resolution.
    /// </summary>
    /// <param name="value">The timestamp.</param>
    /// <returns>The timestamp at microsecond resolution, in UTC.</returns>
    private static DateTime TruncateToMicroseconds(DateTime value)
    {
        var utc = value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();

        return new DateTime(
            utc.Ticks - (utc.Ticks % TimeSpan.TicksPerMicrosecond),
            DateTimeKind.Utc);
    }

    /// <summary>
    /// Canonicalises a JSON document: every object's keys are sorted, so
    /// two documents compare equal when they carry the same values
    /// regardless of the order their keys happen to be stored in.
    /// </summary>
    /// <param name="element">The parsed document.</param>
    /// <returns>The canonical form.</returns>
    private static string Canonicalize(JsonElement element)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteCanonical(writer, element);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>
    /// Writes a JSON element in its canonical form.
    /// </summary>
    /// <param name="writer">The writer.</param>
    /// <param name="element">The element to write.</param>
    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();

                foreach (var property in element.EnumerateObject()
                    .OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();

                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonical(writer, item);
                }

                writer.WriteEndArray();
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    /// <summary>
    /// Loads a job row through the production DbContext.
    /// </summary>
    /// <param name="jobId">The job's identifier.</param>
    /// <returns>The job, or <c>null</c> when the row does not exist.</returns>
    private async Task<AiGenerationJobs?> LoadAsync(Guid jobId)
    {
        await using var context = _schema.CreateContext();

        return await context.AiGenerationJobs
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.Id == jobId);
    }
}
