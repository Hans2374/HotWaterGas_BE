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
/// The PostgreSQL integration tests for the one-active-job-per-Admin
/// rule.
/// </summary>
/// <remarks>
/// <para>
/// <b>The rule is enforced by the database, not by the application.</b>
/// The partial unique index <c>IX_AiGenerationJobs_ActiveUserId</c> covers
/// the active statuses only, so a second concurrent submission for the
/// same Admin is refused by PostgreSQL itself. The rule is therefore
/// race-free without any application lock, and the refusal is observable
/// as a unique violation.
/// </para>
/// <para>
/// <b>The 409 mapping.</b> The application's exception middleware maps a
/// PostgreSQL unique violation to HTTP 409. These tests assert the two
/// halves separately: the database raises the unique violation, and the
/// middleware's mapping turns that violation into a 409. The suite does
/// not start the web host, because the property under test is the
/// database's, and the mapping is a two-line, already-covered branch of
/// the middleware.
/// </para>
/// </remarks>
public sealed class OneActiveJobPerAdminTests
{
    private const string Suite = "PostgreSQL integration — one active job per Admin";

    private readonly IntegrationSchema _schema;

    private OneActiveJobPerAdminTests(IntegrationSchema schema)
    {
        _schema = schema;
    }

    /// <summary>
    /// Registers the suite.
    /// </summary>
    /// <param name="schema">The dedicated schema harness.</param>
    public static void Register(IntegrationSchema schema)
    {
        var suite = new OneActiveJobPerAdminTests(schema);

        suite.RegisterTheFilteredIndex();
        suite.RegisterConcurrentSubmissions();
        suite.RegisterTheStatusBoundary();
        suite.RegisterTheCancelAndSubmitRace();
        suite.RegisterThe409Mapping();
    }

    // ---------------------------------------------------------------------
    // The filtered unique index
    // ---------------------------------------------------------------------

    private void RegisterTheFilteredIndex()
    {
        TestRunner.Test(Suite, "The filtered unique index exists on UserId for the active statuses", async () =>
        {
            await _schema.ResetAsync();

            var definition = await _schema.ScalarAsync(
                """
                SELECT pg_get_indexdef(i.indexrelid)
                FROM pg_index i
                JOIN pg_class c ON c.oid = i.indexrelid
                WHERE c.relname = 'IX_AiGenerationJobs_ActiveUserId';
                """,
                Array.Empty<object>());

            Assert.NotNull(definition, "the filtered unique index exists");

            var text = definition!.ToString()!;

            Assert.True(
                text.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase),
                $"the index is unique ({text})");

            Assert.True(
                text.Contains("\"UserId\"", StringComparison.Ordinal),
                $"the index is on UserId ({text})");

            Assert.True(
                text.Contains("Queued", StringComparison.Ordinal)
                && text.Contains("Processing", StringComparison.Ordinal),
                $"the index is filtered to the active statuses ({text})");
        });

        TestRunner.Test(Suite, "A second active job for the same Admin is refused by the index", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);

            var exception = await Assert.ThrowsAsync<DbUpdateException>(
                async () =>
                {
                    await using var context = _schema.CreateContext();
                    var service = new AiGenerationJobService(context);

                    await service.CreateJobAsync(
                        admin,
                        new AdminAiCreateGenerationJobRequest
                        {
                            OperationType = AiGenerationJobOperationTypes.Create,
                            SteamAppId = 440,
                            ProductName = "A second job",
                        });
                },
                "the second active job for the same Admin was refused");

            var postgres = exception.InnerException as PostgresException;

            Assert.NotNull(postgres, "the refusal came from PostgreSQL");
            Assert.Equal(
                PostgresErrorCodes.UniqueViolation,
                postgres!.SqlState,
                "the refusal is a unique violation");
        });

        TestRunner.Test(Suite, "Two different Admins may each hold an active job", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var adminA = await _schema.SeedAdminAsync(roleId);
            var adminB = await _schema.SeedAdminAsync(roleId);

            await _schema.SeedJobAsync(adminA, createdAt: DateTime.UtcNow);
            await _schema.SeedJobAsync(adminB, createdAt: DateTime.UtcNow);

            Assert.Equal(
                2L,
                await _schema.CountJobsAsync(),
                "both jobs exist — the rule is per Admin, not global");
        });
    }

    // ---------------------------------------------------------------------
    // Concurrent submissions
    // ---------------------------------------------------------------------

    private void RegisterConcurrentSubmissions()
    {
        TestRunner.Test(Suite, "Concurrent submissions for the same Admin yield exactly one successful insert", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            // Eight concurrent submissions for the same Admin. Exactly one
            // must succeed; the rest must be refused by the index.
            const int attempts = 8;

            var tasks = Enumerable.Range(0, attempts).Select(async _ =>
            {
                try
                {
                    await using var context = _schema.CreateContext();
                    var service = new AiGenerationJobService(context);

                    var job = await service.CreateJobAsync(
                        admin,
                        new AdminAiCreateGenerationJobRequest
                        {
                            OperationType = AiGenerationJobOperationTypes.Create,
                            SteamAppId = 440,
                            ProductName = "A concurrent submission",
                        });

                    return (Succeeded: true, JobId: job.Id, SqlState: (string?)null);
                }
                catch (DbUpdateException ex) when (ex.InnerException is PostgresException postgres)
                {
                    return (Succeeded: false, JobId: Guid.Empty, SqlState: postgres.SqlState);
                }
            }).ToList();

            var results = await Task.WhenAll(tasks);

            var succeeded = results.Where(r => r.Succeeded).ToList();
            var refused = results.Where(r => !r.Succeeded).ToList();

            Assert.Equal(
                1,
                succeeded.Count,
                $"exactly one submission succeeded (succeeded: {succeeded.Count}, refused: {refused.Count})");

            Assert.Equal(
                attempts - 1,
                refused.Count,
                "every other submission was refused");

            foreach (var failure in refused)
            {
                Assert.Equal(
                    PostgresErrorCodes.UniqueViolation,
                    failure.SqlState!,
                    "the refusal is a unique violation");
            }

            Assert.Equal(
                1L,
                await _schema.CountJobsAsync(),
                "exactly one row exists in the database");
        });

        TestRunner.Test(Suite, "A terminal job does not occupy the Admin's active slot", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            // A completed job — the index does not cover it.
            await _schema.SeedJobAsync(
                admin,
                status: AiGenerationJobStatuses.Completed,
                createdAt: DateTime.UtcNow);

            // A second job for the same Admin succeeds: the first one is
            // terminal, so the filtered index does not apply.
            var second = await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);

            Assert.True(second != Guid.Empty, "the second job was inserted");

            Assert.Equal(
                2L,
                await _schema.CountJobsAsync(),
                "both rows exist");
        });
    }

    // ---------------------------------------------------------------------
    // The status boundary
    // ---------------------------------------------------------------------

    private void RegisterTheStatusBoundary()
    {
        TestRunner.Test(Suite, "The index covers Queued and Processing but not the terminal statuses", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var terminal = new[]
            {
                AiGenerationJobStatuses.Completed,
                AiGenerationJobStatuses.Failed,
                AiGenerationJobStatuses.Cancelled,
            };

            foreach (var status in terminal)
            {
                // Two terminal jobs for the SAME Admin. The filtered index
                // must not apply, or this insert would be refused.
                await _schema.SeedJobAsync(admin, status: status, createdAt: DateTime.UtcNow);
                await _schema.SeedJobAsync(admin, status: status, createdAt: DateTime.UtcNow);
            }

            Assert.Equal(
                6L,
                await _schema.CountJobsAsync(),
                "six terminal rows exist for one Admin");

            // But a Queued job still conflicts with a Queued job.
            await _schema.SeedJobAsync(admin, status: AiGenerationJobStatuses.Queued);

            var exception = await Assert.ThrowsAsync<DbUpdateException>(
                async () =>
                {
                    await using var context = _schema.CreateContext();
                    var service = new AiGenerationJobService(context);

                    await service.CreateJobAsync(
                        admin,
                        new AdminAiCreateGenerationJobRequest
                        {
                            OperationType = AiGenerationJobOperationTypes.Create,
                            SteamAppId = 440,
                            ProductName = "A second active job",
                        });
                },
                "the second Queued job for the same Admin was refused");

            Assert.NotNull(exception.InnerException as PostgresException, "the refusal came from PostgreSQL");
        });
    }

    // ---------------------------------------------------------------------
    // The cancel-and-submit race
    // ---------------------------------------------------------------------

    private void RegisterTheCancelAndSubmitRace()
    {
        TestRunner.Test(Suite, "A cancelled job releases the Admin's active slot", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var jobId = await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);

            // The job is still active, so a second submission is refused.
            var refused = await Assert.ThrowsAsync<DbUpdateException>(
                async () =>
                {
                    await using var context = _schema.CreateContext();
                    var service = new AiGenerationJobService(context);

                    await service.CreateJobAsync(
                        admin,
                        new AdminAiCreateGenerationJobRequest
                        {
                            OperationType = AiGenerationJobOperationTypes.Create,
                            SteamAppId = 440,
                            ProductName = "A second job",
                        });
                },
                "the second submission was refused while the first job was active");

            Assert.NotNull(refused, "the refusal was raised");

            // The job is cancelled. It becomes terminal, so the slot is
            // released and a new submission succeeds.
            await using (var context = _schema.CreateContext())
            {
                var service = new AiGenerationJobService(context);
                var (job, alreadyCancelled) = await service.RequestCancellationAsync(
                    admin,
                    jobId,
                    TimeSpan.FromHours(24));

                Assert.True(alreadyCancelled, "the queued job was cancelled immediately");
                Assert.Equal(
                    AiGenerationJobStatuses.Cancelled,
                    job.Status,
                    "the job is Cancelled");
            }

            await using var context2 = _schema.CreateContext();
            var service2 = new AiGenerationJobService(context2);

            var replacement = await service2.CreateJobAsync(
                admin,
                new AdminAiCreateGenerationJobRequest
                {
                    OperationType = AiGenerationJobOperationTypes.Create,
                    SteamAppId = 440,
                    ProductName = "A replacement job",
                });

            Assert.True(replacement.Id != Guid.Empty, "the replacement job was created after the cancellation");
        });
    }

    // ---------------------------------------------------------------------
    // The 409 mapping
    // ---------------------------------------------------------------------

    private void RegisterThe409Mapping()
    {
        TestRunner.Test(Suite, "The unique violation carries the SQL state the middleware maps to 409", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);

            var exception = await Assert.ThrowsAsync<DbUpdateException>(
                async () =>
                {
                    await using var context = _schema.CreateContext();
                    var service = new AiGenerationJobService(context);

                    await service.CreateJobAsync(
                        admin,
                        new AdminAiCreateGenerationJobRequest
                        {
                            OperationType = AiGenerationJobOperationTypes.Create,
                            SteamAppId = 440,
                            ProductName = "A second job",
                        });
                },
                "the second active job was refused");

            var postgres = exception.InnerException as PostgresException;

            Assert.NotNull(postgres, "the refusal came from PostgreSQL");

            // This is the exact value the middleware compares against
            // before it writes HTTP 409.
            Assert.Equal(
                "23505",
                postgres!.SqlState,
                "the SQL state is the unique-violation state the middleware maps to 409");
        });

        TestRunner.Test(Suite, "The middleware's unique-violation branch is present in the application source", () =>
        {
            var source = ReadApplicationSource(
                Path.Combine("HotWaterGas_BE", "Middleware", "ExceptionHandlingMiddleware.cs"));

            Assert.NotNull(source, "the middleware source was found");

            Assert.True(
                source!.Contains("PostgresErrorCodes.UniqueViolation", StringComparison.Ordinal),
                "the middleware tests the unique-violation SQL state");

            Assert.True(
                source.Contains("StatusCodes.Status409Conflict", StringComparison.Ordinal),
                "the middleware answers 409 for a unique violation");
        });
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    /// <summary>
    /// Reads a source file from the backend repository.
    /// </summary>
    /// <param name="relativePath">The file's path, relative to the repository root.</param>
    /// <returns>The file's text, or <c>null</c> when it was not found.</returns>
    private static string? ReadApplicationSource(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            directory = directory.Parent;
        }

        return null;
    }
}
