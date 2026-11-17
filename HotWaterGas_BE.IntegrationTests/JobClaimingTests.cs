using HotWaterGas_BE.Tests;
using Npgsql;
using NpgsqlTypes;
using Repos.Models;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace HotWaterGas_BE.IntegrationTests;

/// <summary>
/// The PostgreSQL integration tests for claiming and concurrency.
/// </summary>
/// <remarks>
/// <para>
/// <b>These properties genuinely require a live PostgreSQL server.</b>
/// The offline harness cannot assert them: a filtered index, a row lock,
/// <c>FOR UPDATE SKIP LOCKED</c>, a partial unique index and a
/// <c>CHECK</c> constraint are all behaviours of the storage engine, not
/// of the SQL text that a string comparison could inspect.
/// </para>
/// <para>
/// <b>The single-backend-instance assumption.</b> The suite never starts
/// two workers. The properties asserted here are the ones the accepted
/// architecture actually provides — the row-level guarantees PostgreSQL
/// enforces — and not the cross-instance global exclusivity, which is
/// provided by the deployment constraint rather than by the database.
/// </para>
/// </remarks>
public sealed class JobClaimingTests
{
    private const string Suite = "PostgreSQL integration — job claiming";

    private readonly IntegrationSchema _schema;

    private JobClaimingTests(IntegrationSchema schema)
    {
        _schema = schema;
    }

    /// <summary>
    /// Registers the suite.
    /// </summary>
    /// <param name="schema">The dedicated schema harness.</param>
    public static void Register(IntegrationSchema schema)
    {
        var suite = new JobClaimingTests(schema);

        suite.RegisterFifoOrdering();
        suite.RegisterDelayedRetries();
        suite.RegisterAttemptBookkeeping();
        suite.RegisterSingleClaimInvariant();
        suite.RegisterConcurrentClaimants();
    }

    // ---------------------------------------------------------------------
    // FIFO ordering
    // ---------------------------------------------------------------------

    private void RegisterFifoOrdering()
    {
        TestRunner.Test(Suite, "The claim returns the jobs in CreatedAt ASC, Id ASC order", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var adminA = await _schema.SeedAdminAsync(roleId);
            var adminB = await _schema.SeedAdminAsync(roleId);
            var adminC = await _schema.SeedAdminAsync(roleId);

            var baseTime = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

            // Three jobs, deliberately inserted out of order, across three
            // different Admins so the one-active-job index never applies.
            var third = await _schema.SeedJobAsync(adminC, createdAt: baseTime.AddMinutes(2));
            var first = await _schema.SeedJobAsync(adminA, createdAt: baseTime);
            var second = await _schema.SeedJobAsync(adminB, createdAt: baseTime.AddMinutes(1));

            var claimed = new List<Guid>();

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            for (var i = 0; i < 3; i++)
            {
                var job = await service.ClaimNextJobAsync();
                Assert.NotNull(job, $"the claim {i + 1} found a job");
                claimed.Add(job!.JobId);
            }

            Assert.Equal(
                $"{first:N},{second:N},{third:N}",
                string.Join(",", claimed.Select(id => id.ToString("N"))),
                "the claims followed CreatedAt ASC");

            // Nothing is left.
            var none = await service.ClaimNextJobAsync();
            Assert.Null(none, "the queue is empty");
        });

        TestRunner.Test(Suite, "Two jobs with the same CreatedAt are ordered by Id ASC", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var adminA = await _schema.SeedAdminAsync(roleId);
            var adminB = await _schema.SeedAdminAsync(roleId);

            var sameTime = new DateTime(2026, 3, 2, 9, 0, 0, DateTimeKind.Utc);

            // Two jobs created at the SAME instant. The tie-breaker is the
            // identifier, so the claim order is decided by it.
            var low = Guid.Parse("00000000-0000-0000-0000-000000000001");
            var high = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");

            var firstId = await _schema.SeedJobAsync(adminA, createdAt: sameTime);

            // Force the second job's identifier to the higher value so the
            // expected order is unambiguous.
            await _schema.ExecuteAsync(
                "UPDATE \"AiGenerationJobs\" SET \"Id\" = @p_id WHERE \"Id\" = @p_old;",
                new object[]
                {
                    new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = high },
                    new NpgsqlParameter("p_old", NpgsqlDbType.Uuid) { Value = firstId },
                });

            var secondId = await _schema.SeedJobAsync(adminB, createdAt: sameTime);
            await _schema.ExecuteAsync(
                "UPDATE \"AiGenerationJobs\" SET \"Id\" = @p_id WHERE \"Id\" = @p_old;",
                new object[]
                {
                    new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = low },
                    new NpgsqlParameter("p_old", NpgsqlDbType.Uuid) { Value = secondId },
                });

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var first = await service.ClaimNextJobAsync();
            var second = await service.ClaimNextJobAsync();

            Assert.NotNull(first, "the first claim found a job");
            Assert.NotNull(second, "the second claim found a job");

            Assert.Equal(
                low.ToString("N"),
                first!.JobId.ToString("N"),
                "the lower identifier is claimed first when the creation times are equal");

            Assert.Equal(
                high.ToString("N"),
                second!.JobId.ToString("N"),
                "the higher identifier is claimed second");
        });
    }

    // ---------------------------------------------------------------------
    // The delayed retry
    // ---------------------------------------------------------------------

    private void RegisterDelayedRetries()
    {
        TestRunner.Test(Suite, "A future delayed retry is skipped by the claim", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var adminA = await _schema.SeedAdminAsync(roleId);
            var adminB = await _schema.SeedAdminAsync(roleId);

            var now = DateTime.UtcNow;

            var delayed = await _schema.SeedJobAsync(
                adminA,
                createdAt: now.AddMinutes(-5),
                nextAttemptAt: now.AddMinutes(30));

            var eligible = await _schema.SeedJobAsync(
                adminB,
                createdAt: now.AddMinutes(-1),
                nextAttemptAt: now.AddMinutes(-1));

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var claimed = await service.ClaimNextJobAsync();

            Assert.NotNull(claimed, "a job was claimable");
            Assert.Equal(
                eligible.ToString("N"),
                claimed!.JobId.ToString("N"),
                "the future-delayed job was skipped and the elapsed one was claimed");

            // The delayed job is untouched: still queued, still delayed.
            Assert.Equal(
                AiGenerationJobStatuses.Queued,
                await _schema.StatusOfAsync(delayed),
                "the delayed job is still queued");

            var nextAttempt = await _schema.ScalarAsync(
                "SELECT \"NextAttemptAt\" FROM \"AiGenerationJobs\" WHERE \"Id\" = @p_id;",
                new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = delayed } });

            Assert.NotNull(nextAttempt, "the delayed job kept its schedule");
        });

        TestRunner.Test(Suite, "An elapsed retry becomes claimable", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var now = DateTime.UtcNow;

            var jobId = await _schema.SeedJobAsync(
                admin,
                createdAt: now.AddMinutes(-10),
                nextAttemptAt: now.AddSeconds(-1));

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var claimed = await service.ClaimNextJobAsync();

            Assert.NotNull(claimed, "the elapsed retry was claimable");
            Assert.Equal(
                jobId.ToString("N"),
                claimed!.JobId.ToString("N"),
                "the elapsed retry was claimed");
        });

        TestRunner.Test(Suite, "A delayed job keeps its FIFO position once its delay elapses", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var adminA = await _schema.SeedAdminAsync(roleId);
            var adminB = await _schema.SeedAdminAsync(roleId);

            var now = DateTime.UtcNow;

            // The OLDER job is the delayed one. It was created first, so
            // it holds the first FIFO position — but it is invisible to
            // the claim until its delay elapses.
            var olderDelayed = await _schema.SeedJobAsync(
                adminA,
                createdAt: now.AddMinutes(-10),
                nextAttemptAt: now.AddSeconds(2));

            var newer = await _schema.SeedJobAsync(
                adminB,
                createdAt: now.AddMinutes(-1),
                nextAttemptAt: null);

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            // Before the delay elapses, the newer job is claimed.
            var firstClaim = await service.ClaimNextJobAsync();
            Assert.NotNull(firstClaim, "the newer job was claimable");
            Assert.Equal(
                newer.ToString("N"),
                firstClaim!.JobId.ToString("N"),
                "the delayed older job is skipped while it waits");

            // The delayed job still holds its FIFO position: it was
            // created first, so once its delay elapses it is the head of
            // the queue again.
            await Task.Delay(2500);

            var secondClaim = await service.ClaimNextJobAsync();
            Assert.NotNull(secondClaim, "the delayed job became claimable");
            Assert.Equal(
                olderDelayed.ToString("N"),
                secondClaim!.JobId.ToString("N"),
                "the older delayed job retains its FIFO position");
        });
    }

    // ---------------------------------------------------------------------
    // The attempt bookkeeping
    // ---------------------------------------------------------------------

    private void RegisterAttemptBookkeeping()
    {
        TestRunner.Test(Suite, "The claim increments the attempt count atomically and clears the schedule", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var now = DateTime.UtcNow;

            var jobId = await _schema.SeedJobAsync(
                admin,
                createdAt: now.AddMinutes(-10),
                nextAttemptAt: now.AddSeconds(-1));

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var claimed = await service.ClaimNextJobAsync();
            Assert.NotNull(claimed, "the job was claimed");

            Assert.Equal(1, claimed!.AttemptCount, "the attempt count was incremented to 1");

            var persisted = await _schema.ScalarAsync(
                "SELECT \"AttemptCount\" FROM \"AiGenerationJobs\" WHERE \"Id\" = @p_id;",
                new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = jobId } });

            Assert.Equal(1L, Convert.ToInt64(persisted!), "the persisted attempt count is 1");

            var nextAttempt = await _schema.ScalarAsync(
                "SELECT \"NextAttemptAt\" FROM \"AiGenerationJobs\" WHERE \"Id\" = @p_id;",
                new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = jobId } });

            Assert.Null(nextAttempt, "the claim cleared the retry schedule");

            var startedAt = await _schema.ScalarAsync(
                "SELECT \"StartedAt\" FROM \"AiGenerationJobs\" WHERE \"Id\" = @p_id;",
                new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = jobId } });

            Assert.NotNull(startedAt, "the claim set StartedAt");

            var stage = await _schema.ScalarAsync(
                "SELECT \"Stage\" FROM \"AiGenerationJobs\" WHERE \"Id\" = @p_id;",
                new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = jobId } });

            Assert.Equal(
                AiGenerationJobStages.FetchingData,
                stage as string,
                "the claim set the FetchingData stage");
        });

        TestRunner.Test(Suite, "A retry re-claim increments the attempt count again and keeps the original StartedAt", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var jobId = await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow.AddMinutes(-10));

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var first = await service.ClaimNextJobAsync();
            Assert.NotNull(first, "the first claim succeeded");
            Assert.Equal(1, first!.AttemptCount, "the first attempt count");

            var originalStartedAt = await _schema.ScalarAsync(
                "SELECT \"StartedAt\" FROM \"AiGenerationJobs\" WHERE \"Id\" = @p_id;",
                new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = jobId } });

            // The job fails transiently and is released back to the queue
            // with a schedule.
            var released = await service.ScheduleRetryAsync(
                jobId,
                DateTime.UtcNow.AddSeconds(-1),
                "upstream_unavailable",
                "The upstream is unavailable.",
                AiGenerationJobStages.FetchingData);

            Assert.True(released, "the retry was scheduled");

            var second = await service.ClaimNextJobAsync();
            Assert.NotNull(second, "the second claim succeeded");
            Assert.Equal(2, second!.AttemptCount, "the attempt count was incremented to 2");

            var currentStartedAt = await _schema.ScalarAsync(
                "SELECT \"StartedAt\" FROM \"AiGenerationJobs\" WHERE \"Id\" = @p_id;",
                new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = jobId } });

            Assert.Equal(
                Convert.ToDateTime(originalStartedAt!).ToUniversalTime().Ticks,
                Convert.ToDateTime(currentStartedAt!).ToUniversalTime().Ticks,
                "StartedAt was NOT moved by the re-claim");

            var stage = await _schema.ScalarAsync(
                "SELECT \"Stage\" FROM \"AiGenerationJobs\" WHERE \"Id\" = @p_id;",
                new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = jobId } });

            Assert.Equal(
                AiGenerationJobStages.FetchingData,
                stage as string,
                "the re-claim sets FetchingData, never Regenerating");
        });
    }

    // ---------------------------------------------------------------------
    // The single-claim invariant
    // ---------------------------------------------------------------------

    private void RegisterSingleClaimInvariant()
    {
        TestRunner.Test(Suite, "A job cannot be claimed twice", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var first = await service.ClaimNextJobAsync();
            Assert.NotNull(first, "the first claim succeeded");

            var second = await service.ClaimNextJobAsync();
            Assert.Null(second, "the second claim found nothing — the job was already claimed");
        });

        TestRunner.Test(Suite, "A job whose cancellation was requested is not claimable", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var jobId = await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);

            await _schema.ExecuteAsync(
                "UPDATE \"AiGenerationJobs\" SET \"CancelRequested\" = true WHERE \"Id\" = @p_id;",
                new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = jobId } });

            await using var context = _schema.CreateContext();
            var service = new AiGenerationJobService(context);

            var claimed = await service.ClaimNextJobAsync();

            Assert.Null(claimed, "a cancel-requested job is not claimable");
        });
    }

    // ---------------------------------------------------------------------
    // Concurrent claimants
    // ---------------------------------------------------------------------

    private void RegisterConcurrentClaimants()
    {
        TestRunner.Test(Suite, "Two concurrent claimants cannot both claim the same row", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var admin = await _schema.SeedAdminAsync(roleId);

            var jobId = await _schema.SeedJobAsync(admin, createdAt: DateTime.UtcNow);

            // Two independent claimants, each with its own context and its
            // own connection — the same shape as two worker processes.
            var firstClaim = ClaimAsync();
            var secondClaim = ClaimAsync();

            var results = await Task.WhenAll(firstClaim, secondClaim);

            var winners = results.Where(r => r is not null).ToList();

            Assert.Equal(
                1,
                winners.Count,
                $"exactly one claimant won (the other found nothing) — " +
                $"results: {string.Join(", ", results.Select(r => r?.ToString("N") ?? "null"))}");

            Assert.Equal(
                jobId.ToString("N"),
                winners[0]!.Value.ToString("N"),
                "the winner claimed the job");

            // The row was claimed exactly once.
            var status = await _schema.StatusOfAsync(jobId);
            Assert.Equal(AiGenerationJobStatuses.Processing, status, "the job is Processing");

            var attempts = await _schema.ScalarAsync(
                "SELECT \"AttemptCount\" FROM \"AiGenerationJobs\" WHERE \"Id\" = @p_id;",
                new object[] { new NpgsqlParameter("p_id", NpgsqlDbType.Uuid) { Value = jobId } });

            Assert.Equal(1L, Convert.ToInt64(attempts!), "the attempt count is 1 — the claim was applied once");

            async Task<Guid?> ClaimAsync()
            {
                await using var context = _schema.CreateContext();
                var service = new AiGenerationJobService(context);
                var claimed = await service.ClaimNextJobAsync();
                return claimed?.JobId;
            }
        });

        TestRunner.Test(Suite, "Concurrent claimants each take a different job", async () =>
        {
            await _schema.ResetAsync();

            var roleId = await _schema.SeedRoleAsync();
            var adminA = await _schema.SeedAdminAsync(roleId);
            var adminB = await _schema.SeedAdminAsync(roleId);
            var adminC = await _schema.SeedAdminAsync(roleId);

            var baseTime = new DateTime(2026, 3, 3, 8, 0, 0, DateTimeKind.Utc);

            var jobA = await _schema.SeedJobAsync(adminA, createdAt: baseTime);
            var jobB = await _schema.SeedJobAsync(adminB, createdAt: baseTime.AddSeconds(1));
            var jobC = await _schema.SeedJobAsync(adminC, createdAt: baseTime.AddSeconds(2));

            var claims = await Task.WhenAll(ClaimAsync(), ClaimAsync(), ClaimAsync());

            var claimed = claims.Where(c => c is not null).Select(c => c!.Value).ToList();

            Assert.Equal(3, claimed.Count, "every job was claimed exactly once");
            Assert.Equal(3, claimed.Distinct().Count(), "no job was claimed twice");

            foreach (var expected in new[] { jobA, jobB, jobC })
            {
                Assert.True(
                    claimed.Contains(expected),
                    $"the job {expected:N} was claimed");
            }

            async Task<Guid?> ClaimAsync()
            {
                await using var context = _schema.CreateContext();
                var service = new AiGenerationJobService(context);
                var claimed = await service.ClaimNextJobAsync();
                return claimed?.JobId;
            }
        });
    }

}
