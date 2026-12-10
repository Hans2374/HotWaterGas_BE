using System.Reflection;
using HotWaterGas_BE.Background;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Offline tests for the S4 worker's job lifecycle: the startup
/// reconciliation, the claim, the retry policy, the stage semantics, the
/// cancellation handling and the late-result guard.
/// </summary>
/// <remarks>
/// <para>
/// <b>No database, no network, no upstream.</b> The job service is an
/// in-memory double that applies the same rules the real service does,
/// and the upstream generator is a scriptable double that can hold the
/// call open. The PostgreSQL-specific behaviour — the claim's row
/// locking, the FIFO ordering under contention — genuinely requires the
/// dedicated integration database, and it is asserted at the level of the
/// statement text instead.
/// </para>
/// </remarks>
public static class AiGenerationWorkerLifecycleTests
{
    private const string Suite = "AI generation worker (S4 lifecycle)";

    /// <summary>The worker under test, and the doubles it drives.</summary>
    private sealed class Harness : IDisposable
    {
        public Harness(
            AiGenerationJobOptions? jobOptions = null,
            ProductAiDescriptionOptions? upstream = null,
            TimeSpan? shutdownTimeout = null)
        {
            JobService = new InMemoryJobService();
            ScopeFactory = new CountingScopeFactory(JobService);
            Generator = new ScriptedAiGenerator();
            Lifetime = new FakeApplicationLifetime();
            Notifier = new RecordingNotifier
            {
                JobService = JobService,
                ScopeFactory = ScopeFactory,
            };

            var options = jobOptions ?? new AiGenerationJobOptions
            {
                Enabled = true,
                MaxAttempts = 3,
                RetryBaseDelaySeconds = 5,
                RetryMaxDelaySeconds = 60,
                PollIntervalSeconds = 1,
                RetentionHours = 24,
            };

            // The effective switch is the conjunction of the master switch
            // and the job switch. The master value is carried on the
            // options object by its setup, so the test sets it through the
            // same reflection the production setup uses.
            SetMasterSwitch(options, upstream?.Enabled ?? true);

            Worker = new AiGenerationWorker(
                ScopeFactory,
                Generator,
                Notifier,
                Options.Create(options),
                Options.Create(upstream ?? new ProductAiDescriptionOptions { Enabled = true }),
                Options.Create(new HostOptions
                {
                    ShutdownTimeout = shutdownTimeout ?? TimeSpan.FromSeconds(30),
                }),
                Lifetime,
                NullLogger<AiGenerationWorker>.Instance);
        }

        public InMemoryJobService JobService { get; }

        public CountingScopeFactory ScopeFactory { get; }

        public ScriptedAiGenerator Generator { get; }

        public FakeApplicationLifetime Lifetime { get; }

        /// <summary>
        /// The notifier the worker publishes through.
        /// </summary>
        public RecordingNotifier Notifier { get; }

        public AiGenerationWorker Worker { get; }

        public void Dispose() => Worker.Dispose();
    }

    /// <summary>
    /// Sets the master switch on the options object, through the same
    /// non-public property the production setup populates.
    /// </summary>
    private static void SetMasterSwitch(AiGenerationJobOptions options, bool enabled)
    {
        var property = typeof(AiGenerationJobOptions)
            .GetProperty("MasterServiceEnabled", BindingFlags.NonPublic | BindingFlags.Instance)!;

        property.SetValue(options, enabled);
    }

    /// <summary>
    /// Builds a job the worker can claim.
    /// </summary>
    private static AiGenerationJobWorkItem NewJob(
        Guid? jobId = null,
        int attemptCount = 1,
        bool cancelRequested = false,
        Guid? productId = null) => new()
        {
            JobId = jobId ?? Guid.NewGuid(),
            OperationType = AiGenerationJobOperationTypes.Create,
            SteamAppId = 440,
            ProductId = productId,
            ProductName = "Aurora's Echo",
            Status = AiGenerationJobStatuses.Processing,
            Stage = AiGenerationJobStages.FetchingData,
            AttemptCount = attemptCount,
            CancelRequested = cancelRequested,
        };

    public static void Register()
    {
        RegisterStartupReconciliation();
        RegisterClaimAndScope();
        RegisterRetryPolicy();
        RegisterStageSemantics();
        RegisterCancellation();
        RegisterLateResults();
        RegisterBackoff();
    }

    // ---------------------------------------------------------------------
    // The startup reconciliation
    // ---------------------------------------------------------------------

    private static void RegisterStartupReconciliation()
    {
        TestRunner.Test(Suite, "The startup reconciliation runs before any claim", async () =>
        {
            using var harness = new Harness();

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                Assert.Equal(1, harness.JobService.ReconciliationCallCount,
                    "the reconciliation ran exactly once");
                Assert.True(harness.JobService.ClaimCallCount >= 1,
                    "the claim ran");

                var reconciliationIndex = harness.JobService.CallOrder
                    .IndexOf(nameof(IAiGenerationJobService.ReconcileInterruptedJobsAsync));
                var claimIndex = harness.JobService.CallOrder
                    .IndexOf(nameof(IAiGenerationJobService.ClaimNextJobAsync));

                Assert.True(reconciliationIndex >= 0, "the reconciliation was called");
                Assert.True(claimIndex >= 0, "the claim was called");
                Assert.True(reconciliationIndex < claimIndex,
                    "the reconciliation precedes the first claim");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The reconciliation runs exactly once, not once per poll", async () =>
        {
            using var harness = new Harness();

            // The claim always succeeds, so the loop keeps going.
            harness.JobService.ClaimAlwaysSucceeds = true;
            harness.JobService.Jobs.Add(NewJob());
            harness.Generator.Gate = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                // Let the loop settle into its poll cycle.
                await Task.Delay(200);

                Assert.Equal(1, harness.JobService.ReconciliationCallCount,
                    "the reconciliation ran once and only once");
            }
            finally
            {
                harness.Generator.Gate?.TrySetResult(true);
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "No job row is written before the worker has claimed one", async () =>
        {
            using var harness = new Harness();

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(150);

                // The reconciliation is the only call that may touch a
                // 'Processing' row at startup, and it does so with its own
                // statement — never through the worker's own writes.
                Assert.False(
                    harness.JobService.Calls.Contains(nameof(IAiGenerationJobService.FailAsync)),
                    "the worker wrote no failure before claiming");
                Assert.False(
                    harness.JobService.Calls.Contains(nameof(IAiGenerationJobService.CompleteAsync)),
                    "the worker wrote no completion before claiming");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The reconciliation's SQL touches only the processing rows", () =>
        {
            var sql = AiGenerationJobSql.ReconcileInterrupted;

            Assert.Contains(sql, "\"Status\" = 'Processing'",
                "the predicate is the processing status");
            Assert.Contains(sql, "'interrupted_by_restart'",
                "the stable interruption error code");
            Assert.Contains(sql, "\"ExpiresAt\" = now() + @p_retention",
                "the interrupted job gets a retention deadline");
            Assert.DoesNotContain(sql, "\"Status\" = 'Queued'",
                "a queued job is never touched by the reconciliation");
            Assert.DoesNotContain(sql, "\"NextAttemptAt\"",
                "the reconciliation never touches a delayed retry's schedule");
        });

        TestRunner.Test(Suite, "The interruption message is sanitised and stable", () =>
        {
            var message = AiGenerationJobSql.InterruptedByRestartMessage;

            Assert.NotNullOrWhiteSpace(message, "the message is not empty");
            Assert.DoesNotContain(message, "Exception", "the message names no exception");
            Assert.DoesNotContain(message, "stack", "the message names no stack");
            Assert.DoesNotContain(message, "http", "the message names no endpoint");
        });
    }

    // ---------------------------------------------------------------------
    // The claim and the scope discipline
    // ---------------------------------------------------------------------

    private static void RegisterClaimAndScope()
    {
        TestRunner.Test(Suite, "The claim's SQL has the corrected PostgreSQL clause order", () =>
        {
            var sql = AiGenerationJobSql.ClaimSelect;

            // The locking clause comes AFTER LIMIT in PostgreSQL's SELECT
            // grammar. The unparseable form is "FOR UPDATE SKIP LOCKED
            // LIMIT 1".
            var limitIndex = sql.IndexOf("LIMIT 1", StringComparison.Ordinal);
            var lockIndex = sql.IndexOf("FOR UPDATE SKIP LOCKED", StringComparison.Ordinal);

            Assert.True(limitIndex > 0, "the statement has a LIMIT");
            Assert.True(lockIndex > 0, "the statement has the locking clause");
            Assert.True(limitIndex < lockIndex,
                "LIMIT precedes the locking clause, as PostgreSQL's grammar requires");
        });

        TestRunner.Test(Suite, "The claim's SQL selects the FIFO head", () =>
        {
            var sql = AiGenerationJobSql.ClaimSelect;

            Assert.Contains(sql, "\"Status\" = 'Queued'", "only queued jobs are claimable");
            Assert.Contains(sql, "\"CancelRequested\" = false",
                "a cancel-requested job is not claimable");
            Assert.Contains(sql,
                "\"NextAttemptAt\" IS NULL OR \"NextAttemptAt\" <= now()", "a delayed retry is invisible until it is eligible");
            Assert.Contains(sql, "ORDER BY \"CreatedAt\" ASC, \"Id\" ASC",
                "the FIFO ordering is CreatedAt then Id");
        });

        TestRunner.Test(Suite, "The claim's update sets the stage, the attempt count and the schedule", () =>
        {
            var sql = AiGenerationJobSql.ClaimUpdate;

            Assert.Contains(sql, "\"Status\" = 'Processing'", "the status becomes Processing");
            Assert.Contains(sql, "\"Stage\" = 'FetchingData'", "the stage becomes FetchingData");
            Assert.Contains(sql, "\"StartedAt\" = COALESCE(\"StartedAt\", now())",
                "StartedAt is set on the first processing start only");
            Assert.Contains(sql, "\"AttemptCount\" = \"AttemptCount\" + 1",
                "the attempt count is incremented atomically");
            Assert.Contains(sql, "\"NextAttemptAt\" = NULL", "the retry schedule is cleared");
            Assert.Contains(sql, "\"Status\" = 'Queued'",
                "the update is conditional on the job still being queued");
            Assert.DoesNotContain(sql, "\"CreatedAt\" =",
                "the claim never rewrites the creation time, so the FIFO position survives");
        });

        TestRunner.Test(Suite, "No scope is held across the upstream call", async () =>
        {
            using var harness = new Harness();
            harness.JobService.Jobs.Add(NewJob());

            var gate = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Generator.Gate = gate;

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                // Wait until the upstream call is genuinely in flight.
                var waited = 0;
                while (harness.Generator.CallCount == 0 && waited < 5000)
                {
                    await Task.Delay(10);
                    waited += 10;
                }

                Assert.Equal(1, harness.Generator.CallCount, "the upstream call started");

                // The scope that read the job's parameters must already be
                // disposed: the upstream request may take minutes.
                Assert.Equal(0, harness.ScopeFactory.OpenScopes,
                    "no scope is open while the upstream request is in flight");
            }
            finally
            {
                gate.TrySetResult(true);
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "Every scope the worker opens is disposed", async () =>
        {
            using var harness = new Harness();
            harness.JobService.Jobs.Add(NewJob());

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(250);
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }

            Assert.True(harness.ScopeFactory.ScopesCreated > 0, "the worker opened scopes");
            Assert.Equal(harness.ScopeFactory.ScopesCreated, harness.ScopeFactory.ScopesDisposed,
                "every scope was disposed");
        });

        TestRunner.Test(Suite, "The worker injects no scoped service directly", () =>
        {
            var constructor = typeof(AiGenerationWorker).GetConstructors().Single();

            var parameterTypeNames = constructor.GetParameters()
                .Select(p => p.ParameterType.Name)
                .ToList();

            Assert.False(
                parameterTypeNames.Any(t => t.Contains("JobService", StringComparison.Ordinal)),
                "the worker never takes an IAiGenerationJobService");
            Assert.False(
                parameterTypeNames.Any(t => t.Contains("DbContext", StringComparison.Ordinal)),
                "the worker never takes a DbContext");
            Assert.True(
                parameterTypeNames.Contains("IServiceScopeFactory"),
                "the worker takes the scope factory");
        });

        TestRunner.Test(Suite, "A delayed retry does not block a later eligible job", async () =>
        {
            using var harness = new Harness();

            // The first job is waiting out its backoff; the second is
            // eligible. The claim must take the second.
            var delayed = NewJob();
            var eligible = NewJob();

            harness.JobService.Jobs.Add(delayed);
            harness.JobService.Jobs.Add(eligible);
            harness.JobService.DelayedUntil[delayed.JobId] = DateTime.UtcNow.AddMinutes(10);

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(250);

                Assert.Equal(1, harness.Generator.CallCount, "one upstream call was made");
                Assert.Equal(eligible.JobId, harness.Generator.Requests.Count > 0
                    ? harness.JobService.CompletedJobIds[0]
                    : Guid.Empty,
                    "the eligible job was the one that ran");
                Assert.False(
                    harness.JobService.CompletedJobIds.Contains(delayed.JobId),
                    "the delayed job was not run");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });
    }

    // ---------------------------------------------------------------------
    // The retry policy
    // ---------------------------------------------------------------------

    private static void RegisterRetryPolicy()
    {
        TestRunner.Test(Suite, "A retryable failure returns the job to the queue with a next attempt", async () =>
        {
            using var harness = new Harness();

            var job = NewJob(attemptCount: 1);
            harness.JobService.Jobs.Add(job);
            harness.Generator.ExceptionToThrow = new ApiException(
                503, AiErrorMessages.UpstreamUnavailable,
                AiGenerationJobErrorCodes.UpstreamUnavailable,
                isRetryable: true);

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                Assert.Equal(1, harness.JobService.RetriedJobIds.Count,
                    "the job was scheduled for a retry");
                Assert.Equal(job.JobId, harness.JobService.RetriedJobIds[0], "the same job");
                Assert.Equal(1, harness.JobService.WrittenNextAttemptAt.Count,
                    "a next attempt was written");
                Assert.Equal(0, harness.JobService.FailedJobIds.Count,
                    "the job was not failed");

                // The delay is the exponential backoff: base × 2^(attempt-1).
                var expected = TimeSpan.FromSeconds(5);
                var actual = harness.JobService.WrittenNextAttemptAt[0] - DateTime.UtcNow;

                Assert.True(
                    actual > expected - TimeSpan.FromSeconds(3) && actual <= expected,
                    $"the backoff is about {expected.TotalSeconds}s, was {actual.TotalSeconds}s");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A permanent failure is not retried", async () =>
        {
            using var harness = new Harness();

            harness.JobService.Jobs.Add(NewJob(attemptCount: 1));
            harness.Generator.ExceptionToThrow = new ApiException(
                503, AiErrorMessages.NotConfigured,
                AiGenerationJobErrorCodes.UpstreamNotConfigured,
                isRetryable: false);

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                Assert.Equal(0, harness.JobService.RetriedJobIds.Count,
                    "the job was not retried");
                Assert.Equal(1, harness.JobService.FailedJobIds.Count,
                    "the job was failed");
                Assert.Equal(
                    AiGenerationJobErrorCodes.UpstreamNotConfigured,
                    harness.JobService.WrittenErrorCodes[0],
                    "the configuration failure keeps its own error code");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A missing-description failure is not retried and reaches the terminal failure path", async () =>
        {
            using var harness = new Harness();

            // The job has consumed only one of its three attempts, so a
            // RETRYABLE failure would still have attempts left.
            harness.JobService.Jobs.Add(NewJob(attemptCount: 1));

            // The upstream reports the dedicated permanent condition.
            harness.Generator.ExceptionToThrow = new ApiException(
                502,
                AiErrorMessages.SteamNoDescription,
                AiGenerationJobErrorCodes.SteamNoDescription,
                isRetryable: false);

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                Assert.Equal(0, harness.JobService.RetriedJobIds.Count,
                    "the job was NOT scheduled for a retry — the condition consumed no retry attempt");
                Assert.Equal(1, harness.JobService.FailedJobIds.Count,
                    "the job reached the terminal failure path");
                Assert.Equal(
                    AiGenerationJobErrorCodes.SteamNoDescription,
                    harness.JobService.WrittenErrorCodes[0],
                    "the failure keeps the dedicated error code");
                Assert.Equal(
                    "Failed",
                    harness.JobService.StatusOf(harness.JobService.Jobs[0].JobId),
                    "the job's status is the terminal Failed status");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A retryable failure with no attempts left becomes a failure", async () =>        {
            using var harness = new Harness();

            // The default is three attempts, and this job has consumed all
            // three.
            harness.JobService.Jobs.Add(NewJob(attemptCount: 3));
            harness.Generator.ExceptionToThrow = new ApiException(
                503, AiErrorMessages.UpstreamUnavailable,
                AiGenerationJobErrorCodes.UpstreamUnavailable,
                isRetryable: true);

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                Assert.Equal(0, harness.JobService.RetriedJobIds.Count,
                    "the job was not retried");
                Assert.Equal(1, harness.JobService.FailedJobIds.Count,
                    "the job was failed");
                Assert.Equal(
                    AiGenerationJobErrorCodes.MaxAttemptsExhausted,
                    harness.JobService.WrittenErrorCodes[0],
                    "the exhausted job carries the max-attempts error code");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A retry releases the slot rather than sleeping through the backoff", async () =>
        {
            using var harness = new Harness();

            harness.JobService.Jobs.Add(NewJob(attemptCount: 1));
            harness.Generator.ExceptionToThrow = new ApiException(
                503, AiErrorMessages.UpstreamUnavailable,
                AiGenerationJobErrorCodes.UpstreamUnavailable,
                isRetryable: true);

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                // The backoff is five seconds, so the job stays invisible
                // to the claim for that long. The worker must nevertheless
                // return to its claim loop immediately — it does not hold
                // the slot and sleep through the backoff.
                await Task.Delay(300);

                Assert.Equal(1, harness.JobService.RetriedJobIds.Count,
                    "the job was scheduled for a retry");

                // The delay the worker wrote is the backoff — the worker
                // did not sleep for it, and the job is still waiting.
                var written = harness.JobService.WrittenNextAttemptAt[0];

                Assert.True(
                    written > DateTime.UtcNow.AddSeconds(3),
                    "the job's next attempt is in the future");

                // The claim was attempted again — the loop kept running.
                Assert.True(harness.JobService.ClaimCallCount >= 2,
                    "the worker returned to the claim loop immediately rather than sleeping");

                // And the job itself was not re-claimed inside its backoff.
                Assert.Equal(1, harness.Generator.CallCount,
                    "the job was not re-run inside its backoff");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The effective switch is re-checked before the generation", async () =>
        {
            // The master switch is off, so the effective switch is false.
            using var harness = new Harness(
                upstream: new ProductAiDescriptionOptions { Enabled = false });

            harness.JobService.Jobs.Add(NewJob());

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                Assert.Equal(0, harness.Generator.CallCount,
                    "no upstream call was made while the feature was disabled");
                Assert.Equal(1, harness.JobService.FailedJobIds.Count,
                    "the job was failed");
                Assert.Equal(
                    AiGenerationJobErrorCodes.FeatureDisabled,
                    harness.JobService.WrittenErrorCodes[0],
                    "the disable is a permanent failure with the stable code");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });
    }

    // ---------------------------------------------------------------------
    // The stage semantics
    // ---------------------------------------------------------------------

    private static void RegisterStageSemantics()
    {
        TestRunner.Test(Suite, "The stage stays FetchingData for the whole request", async () =>
        {
            using var harness = new Harness();
            harness.JobService.Jobs.Add(NewJob());

            var gate = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Generator.Gate = gate;

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                var waited = 0;
                while (harness.Generator.CallCount == 0 && waited < 5000)
                {
                    await Task.Delay(10);
                    waited += 10;
                }

                // The progress write is the only write that happens during
                // the request, and it must not have touched the stage.
                Assert.Equal(1, harness.JobService.WrittenProgressMessages.Count,
                    "the progress message was written");

                Assert.False(
                    harness.JobService.WrittenStages.Any(s => s == AiGenerationJobStages.Generating),
                    "no code path wrote 'Generating'");
                Assert.False(
                    harness.JobService.WrittenStages.Any(s => s == AiGenerationJobStages.Regenerating),
                    "no code path wrote 'Regenerating'");
            }
            finally
            {
                gate.TrySetResult(true);
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The completion writes the FetchingData stage", async () =>
        {
            using var harness = new Harness();
            harness.JobService.Jobs.Add(NewJob());

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                Assert.Equal(1, harness.JobService.CompletedJobIds.Count, "the job completed");
                Assert.Equal(
                    AiGenerationJobStages.FetchingData,
                    harness.JobService.WrittenStages[0],
                    "the terminal job retains the FetchingData stage");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A retry re-claim keeps the FetchingData stage, never Regenerating", async () =>
        {
            using var harness = new Harness();

            harness.JobService.Jobs.Add(NewJob(attemptCount: 1));
            harness.Generator.ExceptionToThrow = new ApiException(
                503, AiErrorMessages.UpstreamUnavailable,
                AiGenerationJobErrorCodes.UpstreamUnavailable,
                isRetryable: true);

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                Assert.Equal(1, harness.JobService.WrittenStages.Count, "the retry wrote a stage");
                Assert.Equal(
                    AiGenerationJobStages.FetchingData,
                    harness.JobService.WrittenStages[0],
                    "the automatic retry keeps the FetchingData stage");
                Assert.False(
                    harness.JobService.WrittenStages.Any(s => s == AiGenerationJobStages.Regenerating),
                    "an automatic retry never writes 'Regenerating'");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The progress message is honest about what the backend can observe", async () =>
        {
            using var harness = new Harness();
            harness.JobService.Jobs.Add(NewJob());

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                var message = harness.JobService.WrittenProgressMessages[0];

                Assert.Contains(message, "Running the AI generation request",
                    "the message describes the backend's own activity");
                Assert.DoesNotContain(message, "Retrieving from Steam",
                    "the message never claims a Steam retrieval is happening");
                Assert.DoesNotContain(message, "Ollama",
                    "the message never names an internal upstream stage");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "No code path in the worker writes the Generating or Regenerating stage", () =>
        {
            var source = ReadWorkerSource();

            Assert.DoesNotContain(
                $"AiGenerationJobStages.{AiGenerationJobStages.Generating}",
                source,
                "the worker never references the Generating stage");
            Assert.DoesNotContain(
                $"AiGenerationJobStages.{AiGenerationJobStages.Regenerating}",
                source,
                "the worker never references the Regenerating stage");
        });
    }

    // ---------------------------------------------------------------------
    // The cancellation
    // ---------------------------------------------------------------------

    private static void RegisterCancellation()
    {
        TestRunner.Test(Suite, "A user cancellation aborts the upstream request", async () =>
        {
            using var harness = new Harness();

            var job = NewJob();
            harness.JobService.Jobs.Add(job);

            var gate = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Generator.Gate = gate;
            harness.Generator.ObserveCancellation = true;

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                var waited = 0;
                while (harness.Generator.CallCount == 0 && waited < 5000)
                {
                    await Task.Delay(10);
                    waited += 10;
                }

                Assert.Equal(1, harness.Generator.CallCount, "the upstream call started");

                // The cancellation is raised while the upstream request is
                // in flight. The worker observes the durable flag and
                // aborts the request on the wire.
                harness.JobService.RequestCancellation(job.JobId);

                waited = 0;
                while (!harness.Generator.LastToken.IsCancellationRequested && waited < 5000)
                {
                    await Task.Delay(10);
                    waited += 10;
                }

                Assert.True(
                    harness.Generator.LastToken.IsCancellationRequested,
                    "the upstream request's token was cancelled by the user's request");

                waited = 0;
                while (harness.JobService.CancelledJobIds.Count == 0 && waited < 5000)
                {
                    await Task.Delay(10);
                    waited += 10;
                }

                Assert.Equal(1, harness.JobService.CancelledJobIds.Count,
                    "the job has been acknowledged as cancelled");
            }
            finally
            {
                gate.TrySetResult(true);
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A late result after a cancellation is discarded", async () =>
        {
            using var harness = new Harness();

            harness.JobService.Jobs.Add(NewJob());
            harness.JobService.CancelRequestedNow = true;

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                Assert.Equal(0, harness.JobService.CompletedJobIds.Count,
                    "the generated result was not persisted");
                Assert.Equal(1, harness.JobService.CancelledJobIds.Count,
                    "the job was acknowledged as cancelled");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The slot is released only after the cancellation's terminal write", async () =>
        {
            using var harness = new Harness();

            harness.JobService.Jobs.Add(NewJob());
            harness.JobService.CancelRequestedNow = true;

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                var completeIndex = harness.JobService.CallOrder
                    .IndexOf(nameof(IAiGenerationJobService.CompleteAsync));
                var cancelIndex = harness.JobService.CallOrder
                    .IndexOf(nameof(IAiGenerationJobService.AcknowledgeCancellationAsync));

                Assert.True(cancelIndex >= 0, "the cancellation was acknowledged");

                // The result was discarded, so there is no completion
                // write; the acknowledgement is the terminal write and it
                // is the last write of the cycle.
                Assert.True(
                    completeIndex < 0 || completeIndex < cancelIndex,
                    "the terminal cancellation write is the last write of the cycle");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The upstream token is never the host's stopping token", async () =>
        {
            using var harness = new Harness();
            harness.JobService.Jobs.Add(NewJob());

            using var stopping = new CancellationTokenSource();

            await harness.Worker.StartAsync(stopping.Token);

            try
            {
                var waited = 0;
                while (harness.Generator.CallCount == 0 && waited < 5000)
                {
                    await Task.Delay(10);
                    waited += 10;
                }

                Assert.Equal(1, harness.Generator.CallCount, "the upstream call started");
                Assert.False(
                    harness.Generator.LastToken == stopping.Token,
                    "the upstream request's token is the worker's own drain token");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });
    }

    // ---------------------------------------------------------------------
    // The late-result guard
    // ---------------------------------------------------------------------

    private static void RegisterLateResults()
    {
        TestRunner.Test(Suite, "A result for a deleted job is discarded", async () =>
        {
            using var harness = new Harness();

            var job = NewJob();
            harness.JobService.Jobs.Add(job);

            var gate = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Generator.Gate = gate;

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                var waited = 0;
                while (harness.Generator.CallCount == 0 && waited < 5000)
                {
                    await Task.Delay(10);
                    waited += 10;
                }

                Assert.Equal(1, harness.Generator.CallCount, "the upstream call started");

                // The row disappears while the upstream request is in
                // flight — the owner was deleted and the cascade removed
                // it.
                harness.JobService.Jobs.Clear();

                gate.TrySetResult(true);

                await Task.Delay(250);

                Assert.Equal(0, harness.JobService.CompletedJobIds.Count,
                    "no result was persisted for a deleted job");
                Assert.Equal(0, harness.JobService.FailedJobIds.Count,
                    "the deleted job was not failed either");
            }
            finally
            {
                gate.TrySetResult(true);
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A refused completion write discards the result", async () =>
        {
            using var harness = new Harness();

            harness.JobService.Jobs.Add(NewJob());
            harness.JobService.CompletionAffectsNoRows = true;

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                // The write was attempted but affected no rows, so the
                // result was discarded.
                Assert.Equal(1, harness.JobService.CompletedJobIds.Count,
                    "the completion write was attempted");
                Assert.Equal(0, harness.JobService.FailedJobIds.Count,
                    "the refused write did not fail the job");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A deleted product does not abort the generation", async () =>
        {
            using var harness = new Harness();

            // The product was deleted, so the job's ProductId is null.
            harness.JobService.Jobs.Add(NewJob(productId: null));

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                Assert.Equal(1, harness.Generator.CallCount,
                    "the generation ran even though the product is gone");
                Assert.Equal(1, harness.Generator.Requests.Count, "the upstream was called");

                // The job's persisted name and App ID are the authoritative
                // inputs.
                Assert.Equal("Aurora's Echo", harness.Generator.Requests[0].ProductName,
                    "the persisted product name was used");
                Assert.Equal(440, harness.Generator.Requests[0].SteamAppId,
                    "the persisted Steam App ID was used");
                Assert.Equal(1, harness.JobService.CompletedJobIds.Count,
                    "the job completed");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });
    }

    // ---------------------------------------------------------------------
    // The backoff formula
    // ---------------------------------------------------------------------

    private static void RegisterBackoff()
    {
        TestRunner.Test(Suite, "The backoff is the configured exponential formula", () =>
        {
            var options = new AiGenerationJobOptions
            {
                RetryBaseDelaySeconds = 5,
                RetryMaxDelaySeconds = 60,
            };

            Assert.Equal(
                TimeSpan.FromSeconds(5),
                AiGenerationWorker.ComputeBackoffDelay(1, options),
                "the first attempt waits the base delay");
            Assert.Equal(
                TimeSpan.FromSeconds(10),
                AiGenerationWorker.ComputeBackoffDelay(2, options),
                "the second attempt doubles");
            Assert.Equal(
                TimeSpan.FromSeconds(20),
                AiGenerationWorker.ComputeBackoffDelay(3, options),
                "the third attempt quadruples");
        });

        TestRunner.Test(Suite, "The backoff never exceeds the configured ceiling", () =>
        {
            var options = new AiGenerationJobOptions
            {
                RetryBaseDelaySeconds = 5,
                RetryMaxDelaySeconds = 60,
            };

            Assert.Equal(
                TimeSpan.FromSeconds(60),
                AiGenerationWorker.ComputeBackoffDelay(10, options),
                "a late attempt is clamped to the ceiling");
            Assert.Equal(
                TimeSpan.FromSeconds(60),
                AiGenerationWorker.ComputeBackoffDelay(1000, options),
                "a very late attempt is clamped too, without overflowing");
        });

        TestRunner.Test(Suite, "The backoff uses the effective, clamped options", () =>
        {
            var options = new AiGenerationJobOptions
            {
                RetryBaseDelaySeconds = 0,
                RetryMaxDelaySeconds = 0,
            };

            // Both fall back to their documented defaults: a base of 5 and
            // a ceiling of 60.
            Assert.Equal(
                TimeSpan.FromSeconds(5),
                AiGenerationWorker.ComputeBackoffDelay(1, options),
                "a zero base falls back to the default");
            Assert.Equal(
                TimeSpan.FromSeconds(60),
                AiGenerationWorker.ComputeBackoffDelay(9, options),
                "a zero ceiling falls back to the default");
        });
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    /// <summary>
    /// Reads the worker's source, for the assertions that are about the
    /// code rather than about its behaviour.
    /// </summary>
    private static string ReadWorkerSource()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            var candidate = Path.Combine(
                directory.FullName, "HotWaterGas_BE", "Background", "AiGenerationWorker.cs");

            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            var sibling = Path.Combine(
                directory.FullName, "Background", "AiGenerationWorker.cs");

            if (File.Exists(sibling))
            {
                return File.ReadAllText(sibling);
            }

            directory = directory.Parent;
        }

        throw new AssertionException("The worker's source file was not found.");
    }
}
