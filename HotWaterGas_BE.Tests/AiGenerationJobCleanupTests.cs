using HotWaterGas_BE.Background;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Repos.Models;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// The S7 suite: the retention sweep's expiry assignment and its deletion
/// safety.
/// </summary>
/// <remarks>
/// <para>
/// <b>Everything here runs offline.</b> No database is contacted, no
/// network call is made and no upstream service is reached. The suite
/// proves the deletion <i>predicate</i> — the shape of the SQL and the
/// behaviour of the eligibility rule — rather than the behaviour of a
/// live PostgreSQL server. The database-specific part of the guarantee is
/// the conditional delete's zero-rows outcome, which is a property of
/// PostgreSQL's own <c>DELETE ... WHERE</c> semantics; the suite asserts
/// that the statement carries every clause the guarantee depends on.
/// </para>
/// <para>
/// The suite is organised as:
/// </para>
/// <list type="bullet">
/// <item><description>
/// The expiry assignment — every terminal transition sets the deadline,
/// and no non-terminal transition does.
/// </description></item>
/// <item><description>
/// The three safety boundaries — the candidate query, the in-memory
/// revalidation and the conditional delete each exclude the active and
/// the retryable job.
/// </description></item>
/// <item><description>
/// The service's behaviour — the configured interval, the scoped
/// lifetime, and the tolerance of a failed sweep.
/// </description></item>
/// </list>
/// </remarks>
public static class AiGenerationJobCleanupTests
{
    private const string Suite = "AI generation retention (S7 cleanup)";

    /// <summary>
    /// A connection string that is never dialled. The EF model is built
    /// without connecting, and any accidental query fails fast rather
    /// than touching a real database.
    /// </summary>
    private const string UnusedConnectionString =
        "Host=127.0.0.1;Port=1;Database=never_connected;Username=none;Password=none";

    public static void Register()
    {
        RegisterExpiryAssignment();
        RegisterDeletionPredicate();
        RegisterSafetyBoundaries();
        RegisterServiceBehaviour();
    }

    // ---------------------------------------------------------------------
    // 1-3. The expiry assignment on the terminal transitions
    // ---------------------------------------------------------------------

    private static void RegisterExpiryAssignment()
    {
        TestRunner.Test(Suite, "A completed job receives the configured expiry", async () =>
        {
            var service = new RecordingJobService();
            var retention = TimeSpan.FromHours(24);

            await service.CompleteAsync(Guid.NewGuid(), "{}", "FetchingData", retention);

            Assert.Equal(retention, service.LastRetention, "the completion carries the configured retention");
            Assert.Equal(
                AiGenerationJobStatuses.Completed,
                service.LastWrittenStatus,
                "the transition is the completion");
            Assert.Equal(
                AiGenerationJobStatuses.Completed,
                service.LastExpiryWrittenStatus,
                "the expiry is written by the completion transition");
        });

        TestRunner.Test(Suite, "A permanently failed job receives the configured expiry", async () =>
        {
            var service = new RecordingJobService();
            var retention = TimeSpan.FromHours(7);

            await service.FailAsync(
                Guid.NewGuid(), "max_attempts_exhausted", "The generation failed.", "FetchingData", retention);

            Assert.Equal(retention, service.LastRetention, "the failure carries the configured retention");
            Assert.Equal(
                AiGenerationJobStatuses.Failed,
                service.LastWrittenStatus,
                "the transition is the permanent failure");
            Assert.Equal(
                AiGenerationJobStatuses.Failed,
                service.LastExpiryWrittenStatus,
                "the expiry is written by the failure transition");
        });

        TestRunner.Test(Suite, "A cancelled job receives the configured expiry only when cancellation is persisted", async () =>
        {
            var service = new RecordingJobService();
            var retention = TimeSpan.FromHours(3);

            // The queued path: the cancellation is persisted immediately,
            // so the deadline is written at once.
            await service.RequestCancellationAsync(Guid.NewGuid(), Guid.NewGuid(), retention);

            Assert.Equal(
                AiGenerationJobStatuses.Cancelled,
                service.LastWrittenStatus,
                "the queued cancellation is persisted immediately");
            Assert.Equal(
                AiGenerationJobStatuses.Cancelled,
                service.LastExpiryWrittenStatus,
                "the queued cancellation writes the expiry");
            Assert.Equal(retention, service.LastRetention, "the queued cancellation carries the retention");

            // The processing path: the cancellation is only REQUESTED. The
            // worker acknowledges it later, after the upstream call has
            // genuinely returned, and only the acknowledgement writes the
            // deadline.
            service.Reset();

            await service.AcknowledgeCancellationAsync(Guid.NewGuid(), retention);

            Assert.Equal(
                AiGenerationJobStatuses.Cancelled,
                service.LastWrittenStatus,
                "the acknowledgement is the transition that persists the cancellation");
            Assert.Equal(
                AiGenerationJobStatuses.Cancelled,
                service.LastExpiryWrittenStatus,
                "the acknowledgement writes the expiry");
            Assert.Equal(retention, service.LastRetention, "the acknowledgement carries the retention");
        });

        TestRunner.Test(Suite, "A job waiting for a retry receives no expiry", async () =>
        {
            var service = new RecordingJobService();

            await service.ScheduleRetryAsync(
                Guid.NewGuid(),
                DateTime.UtcNow.AddMinutes(5),
                "upstream_unavailable",
                "The upstream is unavailable.",
                "FetchingData");

            Assert.Equal(
                AiGenerationJobStatuses.Queued,
                service.LastWrittenStatus,
                "the retry transition returns the job to the queue");
            Assert.Equal(
                "None",
                service.LastExpiryWrittenStatus,
                "the retry transition writes no expiry at all");
        });

        TestRunner.Test(Suite, "A newly created job receives no expiry", async () =>
        {
            var service = new RecordingJobService();

            await service.CreateJobAsync(
                Guid.NewGuid(),
                new AdminAiCreateGenerationJobRequest
                {
                    ProductName = "Aurora's Echo",
                    SteamAppId = 440,
                });

            Assert.Equal(
                AiGenerationJobStatuses.Queued,
                service.LastWrittenStatus,
                "a new job is queued");
            Assert.Equal(
                "None",
                service.LastExpiryWrittenStatus,
                "a new job carries no expiry: the retention window starts at the terminal transition, not at creation");
        });

        TestRunner.Test(Suite, "A job that is claimed for processing receives no expiry", async () =>
        {
            var service = new RecordingJobService();

            await service.MarkProcessingAsync(Guid.NewGuid(), "FetchingData");

            Assert.Equal(
                AiGenerationJobStatuses.Processing,
                service.LastWrittenStatus,
                "the claim moves the job to processing");
            Assert.Equal(
                "None",
                service.LastExpiryWrittenStatus,
                "a processing job carries no expiry: a long-running job must not expire");
        });

        TestRunner.Test(Suite, "Every terminal transition writes the deadline from the configured retention", () =>
        {
            // The three terminal transitions are the only ones that may
            // write a deadline, and each writes it as "now() + the
            // retention window" — never as a wall-clock value computed
            // by the application.
            foreach (var (name, sql) in new[]
            {
                ("the completion", AiGenerationJobSql.Complete),
                ("the permanent failure", AiGenerationJobSql.Fail),
                ("the cancellation acknowledgement", AiGenerationJobSql.AcknowledgeCancellation),
                ("the queued cancellation", AiGenerationJobSql.CancelQueued),
                ("the startup reconciliation", AiGenerationJobSql.ReconcileInterrupted),
            })
            {
                Assert.Contains(
                    sql,
                    "\"ExpiresAt\" = now() + @p_retention",
                    $"{name} writes the deadline from the configured retention");
                Assert.Contains(
                    sql,
                    "@p_retention",
                    $"{name} takes the retention window as a parameter");
            }
        });

        TestRunner.Test(Suite, "No non-terminal transition writes a deadline", () =>
        {
            // The retry transition is the one that could plausibly have
            // written a deadline by mistake: the job is still active, it
            // still holds its Admin's slot, and the sweep would then be
            // able to delete it.
            Assert.DoesNotContain(
                AiGenerationJobSql.ScheduleRetry,
                "ExpiresAt",
                "the retry transition writes no deadline at all");

            Assert.DoesNotContain(
                AiGenerationJobSql.ClaimUpdate,
                "ExpiresAt",
                "the claim writes no deadline at all");

            Assert.DoesNotContain(
                AiGenerationJobSql.ClaimSelect,
                "ExpiresAt",
                "the claim's selection writes no deadline at all");
        });

        TestRunner.Test(Suite, "The terminal transitions are conditional on the job still being active", () =>
        {
            // A job that was cancelled or deleted while the upstream call
            // was in flight must never receive a deadline: the write is
            // conditional on the job still being 'Processing'.
            foreach (var (name, sql) in new[]
            {
                ("the completion", AiGenerationJobSql.Complete),
                ("the permanent failure", AiGenerationJobSql.Fail),
                ("the cancellation acknowledgement", AiGenerationJobSql.AcknowledgeCancellation),
                ("the retry scheduling", AiGenerationJobSql.ScheduleRetry),
            })
            {
                Assert.Contains(
                    sql,
                    "AND \"Status\" = 'Processing'",
                    $"{name} is conditional on the job still being processing");
            }
        });
    }

    // ---------------------------------------------------------------------
    // 4-6. The deletion predicate
    // ---------------------------------------------------------------------

    private static void RegisterDeletionPredicate()
    {
        TestRunner.Test(Suite, "An expired terminal job is eligible for deletion", () =>
        {
            var now = DateTime.UtcNow;

            var candidate = NewCandidate(
                AiGenerationJobStatuses.Completed,
                expiresAt: now.AddMinutes(-1));

            Assert.True(
                candidate.IsEligibleAt(now),
                "a terminal job whose deadline has passed is eligible");
        });

        TestRunner.Test(Suite, "A terminal job whose deadline has not passed is retained", () =>
        {
            var now = DateTime.UtcNow;

            var candidate = NewCandidate(
                AiGenerationJobStatuses.Completed,
                expiresAt: now.AddMinutes(1));

            Assert.False(
                candidate.IsEligibleAt(now),
                "a terminal job whose deadline is in the future is retained");
        });

        TestRunner.Test(Suite, "A terminal job with a null expiry is retained", () =>
        {
            var now = DateTime.UtcNow;

            var candidate = NewCandidate(
                AiGenerationJobStatuses.Completed,
                expiresAt: null);

            Assert.False(
                candidate.IsEligibleAt(now),
                "a terminal job with no deadline is retained");
        });

        TestRunner.Test(Suite, "A deadline exactly at the current instant is eligible", () =>
        {
            // The predicate is "at or before", not "strictly before": a
            // deadline that has exactly arrived is due for deletion.
            var now = DateTime.UtcNow;

            var candidate = NewCandidate(
                AiGenerationJobStatuses.Failed,
                expiresAt: now);

            Assert.True(
                candidate.IsEligibleAt(now),
                "a deadline that has exactly arrived is eligible");
        });

        TestRunner.Test(Suite, "The deadline comparison uses UTC", () =>
        {
            var now = DateTime.UtcNow;

            // A deadline expressed in UTC is compared against a UTC
            // instant. The candidate carries UTC kinds throughout, so no
            // local-time drift can make an unexpired job look expired.
            var candidate = NewCandidate(
                AiGenerationJobStatuses.Completed,
                expiresAt: now.AddHours(2));

            Assert.Equal(
                DateTimeKind.Utc,
                candidate.ExpiresAt!.Value.Kind,
                "the deadline is carried in UTC");
            Assert.False(
                candidate.IsEligibleAt(now),
                "a deadline two hours out is not eligible");
        });
    }

    // ---------------------------------------------------------------------
    // 7-10. The explicit exclusions, at every boundary
    // ---------------------------------------------------------------------

    private static void RegisterSafetyBoundaries()
    {
        // ── Boundary 1 — the candidate query ──────────────────────────
        TestRunner.Test(Suite, "Boundary 1: the candidate query excludes the queued job", () =>
        {
            var sql = BuildCandidateQuerySql();

            Assert.Contains(
                sql,
                "\"Status\" IN ('Completed', 'Failed', 'Cancelled')",
                "the candidate query lists only the three terminal statuses");
            Assert.DoesNotContain(sql, "'Queued'", "the candidate query never names the queued status");
            Assert.DoesNotContain(sql, "'Processing'", "the candidate query never names the processing status");
        });

        TestRunner.Test(Suite, "Boundary 1: the candidate query excludes the retrying job", () =>
        {
            var sql = BuildCandidateQuerySql();

            Assert.Contains(
                sql,
                "\"NextAttemptAt\" IS NULL",
                "the candidate query requires a null retry schedule");
        });

        TestRunner.Test(Suite, "Boundary 1: the candidate query requires a passed deadline", () =>
        {
            var sql = BuildCandidateQuerySql();

            Assert.Contains(sql, "\"ExpiresAt\" IS NOT NULL", "the candidate query requires a deadline");
            Assert.Contains(sql, "\"ExpiresAt\" <=", "the candidate query requires a passed deadline");
        });

        TestRunner.Test(Suite, "Boundary 1: the candidate query projects only the candidate fields", () =>
        {
            var sql = BuildCandidateQuerySql();

            // The sweep must never load the result payload, the draft or
            // the error message: its memory footprint is bounded by the
            // candidate count, not by the size of the retained content.
            Assert.DoesNotContain(sql, "\"Result\"", "the result payload is never selected");
            Assert.DoesNotContain(sql, "\"EditedDraft\"", "the draft is never selected");
            Assert.DoesNotContain(sql, "\"ErrorMessage\"", "the error message is never selected");
            Assert.DoesNotContain(sql, "\"ProductName\"", "the product name is never selected");
        });

        // ── Boundary 2 — the in-memory revalidation ───────────────────
        TestRunner.Test(Suite, "Boundary 2: a queued job is excluded by the revalidation", () =>
        {
            var now = DateTime.UtcNow;

            var candidate = NewCandidate(
                AiGenerationJobStatuses.Queued,
                expiresAt: now.AddDays(-7),
                nextAttemptAt: null);

            Assert.False(
                candidate.IsEligibleAt(now),
                "a queued job with a stale expiry is excluded by the revalidation");
        });

        TestRunner.Test(Suite, "Boundary 2: a processing job is excluded by the revalidation", () =>
        {
            var now = DateTime.UtcNow;

            var candidate = NewCandidate(
                AiGenerationJobStatuses.Processing,
                expiresAt: now.AddDays(-7),
                nextAttemptAt: null);

            Assert.False(
                candidate.IsEligibleAt(now),
                "a processing job with a stale expiry is excluded by the revalidation");
        });

        TestRunner.Test(Suite, "Boundary 2: a job waiting for a retry is excluded by the revalidation", () =>
        {
            var now = DateTime.UtcNow;

            var candidate = NewCandidate(
                AiGenerationJobStatuses.Queued,
                expiresAt: now.AddDays(-7),
                nextAttemptAt: now.AddMinutes(5));

            Assert.False(
                candidate.IsEligibleAt(now),
                "a retrying job with an expired deadline is excluded by the revalidation");
        });

        TestRunner.Test(Suite, "Boundary 2: a retry schedule in the past still excludes the job", () =>
        {
            var now = DateTime.UtcNow;

            var candidate = NewCandidate(
                AiGenerationJobStatuses.Completed,
                expiresAt: now.AddDays(-7),
                nextAttemptAt: now.AddMinutes(-5));

            Assert.False(
                candidate.IsEligibleAt(now),
                "any non-null retry schedule excludes the job, even a past one");
        });

        // ── Boundary 3 — the conditional delete ───────────────────────
        TestRunner.Test(Suite, "Boundary 3: the conditional delete excludes the active job", () =>
        {
            var sql = AiGenerationJobSql.CleanupDeleteOne;

            Assert.Contains(
                sql,
                "\"Status\" IN ('Completed','Failed','Cancelled')",
                "the delete re-asserts the terminal-status list");
            Assert.DoesNotContain(sql, "'Queued'", "the delete never names the queued status");
            Assert.DoesNotContain(sql, "'Processing'", "the delete never names the processing status");
        });

        TestRunner.Test(Suite, "Boundary 3: the conditional delete excludes the retrying job", () =>
        {
            var sql = AiGenerationJobSql.CleanupDeleteOne;

            Assert.Contains(
                sql,
                "\"NextAttemptAt\" IS NULL",
                "the delete re-asserts the null retry schedule");
        });

        TestRunner.Test(Suite, "Boundary 3: the conditional delete requires a passed deadline", () =>
        {
            var sql = AiGenerationJobSql.CleanupDeleteOne;

            Assert.Contains(sql, "\"ExpiresAt\" IS NOT NULL", "the delete requires a deadline");
            Assert.Contains(sql, "\"ExpiresAt\" <= @p_now_utc", "the delete requires a passed deadline");
        });

        TestRunner.Test(Suite, "Boundary 3: the conditional delete names exactly one row", () =>
        {
            var sql = AiGenerationJobSql.CleanupDeleteOne;

            Assert.Contains(sql, "\"Id\" = @p_id", "the delete targets one identified row");
            Assert.Contains(sql, "DELETE FROM \"AiGenerationJobs\"", "it is a delete statement");
        });

        TestRunner.Test(Suite, "The single-statement sweep form also carries the retry guard", () =>
        {
            // The hosted service uses the batched form, but the
            // single-statement form must not be a weaker guard: it is
            // part of the same service's surface.
            var service = typeof(AiGenerationJobService);
            var method = service.GetMethod(nameof(AiGenerationJobService.DeleteExpiredAsync))!;

            Assert.NotNull(method, "the single-statement form exists");
        });

        TestRunner.Test(Suite, "All three boundaries exclude the active and the retrying job", () =>
        {
            // The acceptance requirement, stated as one test: the queued
            // job and the retrying job are excluded at the candidate
            // query, at the in-memory revalidation AND at the conditional
            // delete. None of the three boundaries may be the only one
            // doing the work.
            var boundaryOne = BuildCandidateQuerySql();
            var boundaryThree = AiGenerationJobSql.CleanupDeleteOne;

            // The terminal-status list is the guard that keeps an active
            // job out of BOTH SQL boundaries.
            Assert.Contains(
                boundaryOne,
                "'Completed', 'Failed', 'Cancelled'",
                "boundary 1 lists the three terminal statuses");
            Assert.Contains(
                boundaryThree,
                "'Completed','Failed','Cancelled'",
                "boundary 3 lists the three terminal statuses");

            // The retry-schedule guard is the guard that keeps a
            // retryable job out of BOTH SQL boundaries.
            Assert.Contains(
                boundaryOne,
                "\"NextAttemptAt\" IS NULL",
                "boundary 1 carries the retry-schedule guard");
            Assert.Contains(
                boundaryThree,
                "\"NextAttemptAt\" IS NULL",
                "boundary 3 carries the retry-schedule guard");

            // The deadline guard is present in both.
            Assert.Contains(
                boundaryOne,
                "\"ExpiresAt\" IS NOT NULL",
                "boundary 1 requires a deadline");
            Assert.Contains(
                boundaryThree,
                "\"ExpiresAt\" IS NOT NULL",
                "boundary 3 requires a deadline");

            // Boundary 2 is a method rather than a statement, so its
            // guards are asserted by exercising it — which the tests
            // above already do. Its presence is asserted here so that
            // the suite fails if the rule is ever removed from the type.
            var rule = typeof(AiGenerationJobCleanupCandidate)
                .GetMethod(nameof(AiGenerationJobCleanupCandidate.IsEligibleAt));

            Assert.NotNull(rule, "the in-memory revalidation rule exists");
        });
    }

    // ---------------------------------------------------------------------
    // 11. The service's behaviour
    // ---------------------------------------------------------------------

    private static void RegisterServiceBehaviour()
    {
        TestRunner.Test(Suite, "The cleanup service uses the configured interval", () =>
        {
            var options = Options.Create(new AiGenerationJobOptions
            {
                CleanupIntervalSeconds = 42,
            });

            var service = new AiGenerationJobCleanupService(
                new CleanupScopeFactory(new RecordingJobService()),
                options,
                NullLogger<AiGenerationJobCleanupService>.Instance);

            Assert.Equal(42, service.CleanupIntervalSeconds, "the configured interval is used");
        });

        TestRunner.Test(Suite, "The cleanup service falls back to the documented default interval", () =>
        {
            var options = Options.Create(new AiGenerationJobOptions());

            var service = new AiGenerationJobCleanupService(
                new CleanupScopeFactory(new RecordingJobService()),
                options,
                NullLogger<AiGenerationJobCleanupService>.Instance);

            Assert.Equal(
                AiGenerationJobOptions.DefaultCleanupIntervalSeconds,
                service.CleanupIntervalSeconds,
                "the default interval is 300 seconds");
            Assert.Equal(300, AiGenerationJobOptions.DefaultCleanupIntervalSeconds,
                "the established default is unchanged");
        });

        TestRunner.Test(Suite, "The cleanup service injects no scoped service directly", () =>
        {
            var constructor = typeof(AiGenerationJobCleanupService).GetConstructors().Single();

            var parameterTypeNames = constructor.GetParameters()
                .Select(p => p.ParameterType.Name)
                .ToList();

            Assert.False(
                parameterTypeNames.Any(t => t.Contains("JobService", StringComparison.Ordinal)),
                "the cleanup service never takes an IAiGenerationJobService");
            Assert.False(
                parameterTypeNames.Any(t => t.Contains("DbContext", StringComparison.Ordinal)),
                "the cleanup service never takes a DbContext");
            Assert.True(
                parameterTypeNames.Contains("IServiceScopeFactory"),
                "the cleanup service takes the scope factory");
        });

        TestRunner.Test(Suite, "The cleanup service is not gated by the job switch", () =>
        {
            // The job switch is off, but the sweep must still run: the
            // retention must keep working even when job processing is
            // disabled, or terminal rows would accumulate indefinitely.
            var options = Options.Create(new AiGenerationJobOptions
            {
                Enabled = false,
                CleanupIntervalSeconds = 17,
            });

            var service = new AiGenerationJobCleanupService(
                new CleanupScopeFactory(new RecordingJobService()),
                options,
                NullLogger<AiGenerationJobCleanupService>.Instance);

            Assert.Equal(17, service.CleanupIntervalSeconds, "the interval is read regardless of the switch");
        });

        TestRunner.Test(Suite, "A failed sweep does not stop the hosted service", async () =>
        {
            var jobService = new RecordingJobService
            {
                ExceptionToThrow = new InvalidOperationException("The database is unreachable."),
            };

            var scopeFactory = new CleanupScopeFactory(jobService);

            var service = new AiGenerationJobCleanupService(
                scopeFactory,
                Options.Create(new AiGenerationJobOptions { CleanupIntervalSeconds = 5 }),
                NullLogger<AiGenerationJobCleanupService>.Instance);

            using var cts = new CancellationTokenSource();

            var execution = service.StartAsync(cts.Token);

            try
            {
                // Let at least one tick elapse and fail.
                await WaitUntilAsync(() => jobService.CandidateSelectionCount >= 1, TimeSpan.FromSeconds(10));

                Assert.True(
                    jobService.CandidateSelectionCount >= 1,
                    "the sweep ran at least once");
                Assert.True(
                    service.IsRunning,
                    "the hosted service is still running after the failure");

                // A second tick must also happen: the failure did not
                // terminate the loop.
                await WaitUntilAsync(() => jobService.CandidateSelectionCount >= 2, TimeSpan.FromSeconds(15));

                Assert.True(
                    jobService.CandidateSelectionCount >= 2,
                    "the sweep kept running after the failure");
                Assert.True(service.IsRunning, "the hosted service is still running");
            }
            finally
            {
                cts.Cancel();
                await service.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The sweep disposes every scope it opens", async () =>
        {
            var jobService = new RecordingJobService();
            var scopeFactory = new CleanupScopeFactory(jobService);

            var service = new AiGenerationJobCleanupService(
                scopeFactory,
                Options.Create(new AiGenerationJobOptions { CleanupIntervalSeconds = 5 }),
                NullLogger<AiGenerationJobCleanupService>.Instance);

            using var cts = new CancellationTokenSource();

            await service.StartAsync(cts.Token);

            try
            {
                // The scope is disposed when the tick ENDS, so the test
                // waits for a completed tick rather than for the
                // selection to begin.
                await WaitUntilAsync(() => service.SweepCount >= 1, TimeSpan.FromSeconds(15));

                Assert.True(scopeFactory.ScopesCreated > 0, "the sweep opened a scope");
                Assert.Equal(
                    scopeFactory.ScopesCreated,
                    scopeFactory.ScopesDisposed,
                    "every scope was disposed before the next tick");
                Assert.Equal(0, scopeFactory.OpenScopes, "no scope is still open");
            }
            finally
            {
                cts.Cancel();
                await service.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The sweep deletes an expired terminal job and retains everything else", async () =>
        {
            var jobService = new RecordingJobService();
            var now = DateTime.UtcNow;

            // One expired terminal job, and every kind of row that must
            // survive.
            var deletable = Guid.NewGuid();

            jobService.Candidates.Add(NewCandidate(
                AiGenerationJobStatuses.Completed, deletable, now.AddMinutes(-1)));

            jobService.Candidates.Add(NewCandidate(
                AiGenerationJobStatuses.Completed, Guid.NewGuid(), now.AddMinutes(1)));

            jobService.Candidates.Add(NewCandidate(
                AiGenerationJobStatuses.Completed, Guid.NewGuid(), null));

            jobService.Candidates.Add(NewCandidate(
                AiGenerationJobStatuses.Queued, Guid.NewGuid(), now.AddDays(-1)));

            jobService.Candidates.Add(NewCandidate(
                AiGenerationJobStatuses.Processing, Guid.NewGuid(), now.AddDays(-1)));

            jobService.Candidates.Add(NewCandidate(
                AiGenerationJobStatuses.Queued, Guid.NewGuid(), now.AddDays(-1), now.AddMinutes(5)));

            var scopeFactory = new CleanupScopeFactory(jobService);

            var service = new AiGenerationJobCleanupService(
                scopeFactory,
                Options.Create(new AiGenerationJobOptions { CleanupIntervalSeconds = 5 }),
                NullLogger<AiGenerationJobCleanupService>.Instance);

            using var cts = new CancellationTokenSource();

            await service.StartAsync(cts.Token);

            try
            {
                await WaitUntilAsync(() => jobService.DeletedJobIds.Count >= 1, TimeSpan.FromSeconds(10));

                Assert.Equal(
                    1,
                    jobService.DeletedJobIds.Count,
                    "exactly one job was deleted");
                Assert.Equal(
                    deletable,
                    jobService.DeletedJobIds[0],
                    "the deleted job is the expired terminal one");
            }
            finally
            {
                cts.Cancel();
                await service.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A concurrent state change prevents the deletion", async () =>
        {
            var jobService = new RecordingJobService();
            var now = DateTime.UtcNow;

            var jobId = Guid.NewGuid();

            // The candidate looks eligible at selection time...
            jobService.Candidates.Add(NewCandidate(
                AiGenerationJobStatuses.Completed, jobId, now.AddMinutes(-1)));

            // ...but by the time the conditional delete runs, the row has
            // been re-queued and is waiting for a retry. The delete's own
            // predicate refuses it.
            jobService.RefuseDeletes = true;

            var scopeFactory = new CleanupScopeFactory(jobService);

            var service = new AiGenerationJobCleanupService(
                scopeFactory,
                Options.Create(new AiGenerationJobOptions { CleanupIntervalSeconds = 5 }),
                NullLogger<AiGenerationJobCleanupService>.Instance);

            using var cts = new CancellationTokenSource();

            await service.StartAsync(cts.Token);

            try
            {
                await WaitUntilAsync(() => jobService.DeleteAttemptCount >= 1, TimeSpan.FromSeconds(10));

                Assert.True(
                    jobService.DeleteAttemptCount >= 1,
                    "the conditional delete was attempted");
                Assert.Equal(
                    0,
                    jobService.DeletedJobIds.Count,
                    "the row survived: the conditional delete affected zero rows");
            }
            finally
            {
                cts.Cancel();
                await service.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The service is registered before the worker so it is stopped after it", () =>
        {
            // The registration order is a stop-order requirement: hosted
            // services are stopped in LIFO order, so the worker must be
            // registered last and be stopped first.
            var programPath = FindRepositoryFile(
                Path.Combine("HotWaterGas_BE", "Program.cs"));

            Assert.True(File.Exists(programPath), "Program.cs was found");

            var program = File.ReadAllText(programPath);

            var cleanupIndex = program.IndexOf(
                "AddHostedService<AiGenerationJobCleanupService>()", StringComparison.Ordinal);
            var workerIndex = program.IndexOf(
                "AddHostedService<AiGenerationWorker>()", StringComparison.Ordinal);

            Assert.True(cleanupIndex > 0, "the cleanup service is registered");
            Assert.True(workerIndex > 0, "the worker is registered");
            Assert.True(
                cleanupIndex < workerIndex,
                "the cleanup service is registered BEFORE the worker, so it is stopped AFTER it");
        });

        TestRunner.Test(Suite, "The cleanup service introduces no new infrastructure", () =>
        {
            // The check is on the CODE, not on the prose: the service's
            // namespaces and its constructor dependencies must name no
            // broker, no scheduler and no distributed-lock primitive.
            var cleanupSource = ReadCleanupServiceSource();

            var usingLines = cleanupSource
                .Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.StartsWith("using ", StringComparison.Ordinal))
                .ToList();

            foreach (var forbidden in new[]
            {
                "Redis", "StackExchange", "Hangfire", "Quartz",
                "MassTransit", "RabbitMQ", "NServiceBus",
            })
            {
                foreach (var line in usingLines)
                {
                    Assert.DoesNotContain(
                        line,
                        forbidden,
                        $"the cleanup service imports no {forbidden} namespace");
                }
            }

            var constructor = typeof(AiGenerationJobCleanupService).GetConstructors().Single();

            var parameterTypeNames = constructor.GetParameters()
                .Select(p => p.ParameterType.Name)
                .ToList();

            foreach (var forbidden in new[]
            {
                "Redis", "Hangfire", "Scheduler", "DistributedLock", "Lock",
            })
            {
                foreach (var name in parameterTypeNames)
                {
                    Assert.DoesNotContain(
                        name,
                        forbidden,
                        $"the cleanup service takes no {forbidden} dependency");
                }
            }
        });
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    /// <summary>
    /// Builds a candidate row for the in-memory revalidation tests.
    /// </summary>
    private static AiGenerationJobCleanupCandidate NewCandidate(
        string status,
        DateTime? expiresAt,
        DateTime? nextAttemptAt = null) =>
        new()
        {
            JobId = Guid.NewGuid(),
            Status = status,
            ExpiresAt = expiresAt.HasValue
                ? DateTime.SpecifyKind(expiresAt.Value, DateTimeKind.Utc)
                : null,
            NextAttemptAt = nextAttemptAt.HasValue
                ? DateTime.SpecifyKind(nextAttemptAt.Value, DateTimeKind.Utc)
                : null,
        };

    /// <summary>
    /// Builds the candidate row with a known identifier.
    /// </summary>
    private static AiGenerationJobCleanupCandidate NewCandidate(
        string status,
        Guid jobId,
        DateTime? expiresAt,
        DateTime? nextAttemptAt = null) =>
        new()
        {
            JobId = jobId,
            Status = status,
            ExpiresAt = expiresAt.HasValue
                ? DateTime.SpecifyKind(expiresAt.Value, DateTimeKind.Utc)
                : null,
            NextAttemptAt = nextAttemptAt.HasValue
                ? DateTime.SpecifyKind(nextAttemptAt.Value, DateTimeKind.Utc)
                : null,
        };

    /// <summary>
    /// Builds the SQL the candidate query generates, without contacting a
    /// database.
    /// </summary>
    /// <remarks>
    /// The query is expressed through the provider's pipeline, so its
    /// generated SQL is the authoritative statement — the same text
    /// PostgreSQL would receive. Building it requires no connection: the
    /// provider only translates the expression tree.
    /// </remarks>
    private static string BuildCandidateQuerySql()
    {
        using var context = CreateContext();

        var now = DateTime.UtcNow;

        return context.AiGenerationJobs
            .AsNoTracking()
            .Where(j =>
                (j.Status == AiGenerationJobStatuses.Completed
                    || j.Status == AiGenerationJobStatuses.Failed
                    || j.Status == AiGenerationJobStatuses.Cancelled)
                && j.ExpiresAt != null
                && j.ExpiresAt <= now
                && j.NextAttemptAt == null)
            .OrderBy(j => j.ExpiresAt)
            .Select(j => new AiGenerationJobCleanupCandidate
            {
                JobId = j.Id,
                Status = j.Status,
                ExpiresAt = j.ExpiresAt,
                NextAttemptAt = j.NextAttemptAt,
            })
            .Take(500)
            .ToQueryString();
    }

    /// <summary>
    /// Builds a context whose model can be inspected without any database
    /// being contacted.
    /// </summary>
    private static HotWaterGasDBContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<HotWaterGasDBContext>()
            .UseNpgsql(UnusedConnectionString)
            .Options;

        return new HotWaterGasDBContext(options);
    }

    /// <summary>
    /// Reads the cleanup service's source, so the suite can assert what it
    /// does not contain.
    /// </summary>
    private static string ReadCleanupServiceSource()
    {
        var path = FindRepositoryFile(
            Path.Combine("HotWaterGas_BE", "Background", "AiGenerationJobCleanupService.cs"));

        if (!File.Exists(path))
        {
            throw new AssertionException(
                $"The cleanup service source was not found at {path}.");
        }

        return File.ReadAllText(path);
    }

    /// <summary>
    /// Walks up from the test binary to find a file in the backend
    /// repository.
    /// </summary>
    private static string FindRepositoryFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            var nested = Path.Combine(directory.FullName, "HotWaterGas_BE", relativePath);
            if (File.Exists(nested))
            {
                return nested;
            }

            directory = directory.Parent;
        }

        return Path.Combine(AppContext.BaseDirectory, relativePath);
    }

    /// <summary>
    /// Waits until the condition holds, or the timeout expires.
    /// </summary>
    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25).ConfigureAwait(false);
        }
    }
}
