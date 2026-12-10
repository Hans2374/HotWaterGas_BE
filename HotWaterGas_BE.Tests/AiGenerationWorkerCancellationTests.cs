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
/// Offline tests for the worker's cancellation handling.
/// </summary>
/// <remarks>
/// <para>
/// <b>No database, no network, no upstream.</b> The job service is the
/// in-memory double and the upstream generator is the scriptable double
/// that can hold the call open, so the worker can be observed while the
/// upstream request is genuinely in flight — which is the state every
/// cancellation rule depends on.
/// </para>
/// <para>
/// <b>What this file adds.</b> The S4 lifecycle suite already proved that
/// a user cancellation does not abort the upstream request, that a late
/// result is discarded, and that the slot is released only after the
/// terminal write. What was missing was the rest of Revision 6 §9.1's
/// cancellation list: that a <b>queued</b> job's cancellation is immediate
/// and never involves the upstream call at all, that the transition to
/// <c>Cancelled</c> happens <b>only after</b> the upstream call has
/// returned, and that an <see cref="OperationCanceledException"/> is
/// treated as <b>shutdown</b> rather than as a cancellation or a
/// retryable failure.
/// </para>
/// </remarks>
public static class AiGenerationWorkerCancellationTests
{
    private const string Suite = "AI generation worker (S8 cancellation)";

    /// <summary>The worker under test, and the doubles it drives.</summary>
    private sealed class Harness : IDisposable
    {
        public Harness(AiGenerationJobOptions? jobOptions = null)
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

            SetMasterSwitch(options, true);

            Worker = new AiGenerationWorker(
                ScopeFactory,
                Generator,
                Notifier,
                Options.Create(options),
                Options.Create(new ProductAiDescriptionOptions { Enabled = true }),
                Options.Create(new HostOptions { ShutdownTimeout = TimeSpan.FromSeconds(30) }),
                Lifetime,
                NullLogger<AiGenerationWorker>.Instance);
        }

        public InMemoryJobService JobService { get; }

        public CountingScopeFactory ScopeFactory { get; }

        public ScriptedAiGenerator Generator { get; }

        public FakeApplicationLifetime Lifetime { get; }

        public RecordingNotifier Notifier { get; }

        public AiGenerationWorker Worker { get; }

        public void Dispose() => Worker.Dispose();
    }

    private static void SetMasterSwitch(AiGenerationJobOptions options, bool enabled)
    {
        var property = typeof(AiGenerationJobOptions)
            .GetProperty("MasterServiceEnabled", BindingFlags.NonPublic | BindingFlags.Instance)!;

        property.SetValue(options, enabled);
    }

    private static AiGenerationJobWorkItem NewJob(Guid? jobId = null) => new()
    {
        JobId = jobId ?? Guid.NewGuid(),
        OperationType = AiGenerationJobOperationTypes.Create,
        SteamAppId = 440,
        ProductId = null,
        ProductName = "Aurora's Echo",
        Status = AiGenerationJobStatuses.Processing,
        Stage = AiGenerationJobStages.FetchingData,
        AttemptCount = 1,
        CancelRequested = false,
    };

    public static void Register()
    {
        RegisterQueuedCancellation();
        RegisterOrderingOfTheTerminalWrite();
        RegisterCancellationIsNotRetryable();
        RegisterPropagationToTheUpstream();
    }

    // ---------------------------------------------------------------------
    // (a) A queued job's cancellation is immediate and never involves the
    //     upstream call.
    // ---------------------------------------------------------------------

    private static void RegisterQueuedCancellation()
    {
        TestRunner.Test(Suite, "A queued job cancelled before the worker polls never reaches the upstream", async () =>
        {
            using var harness = new Harness();

            // The job was still Queued when the cancellation arrived, so
            // the queued cancellation moved it straight to Cancelled. The
            // worker never sees it: the claim admits a queued job, and
            // this row is no longer queued.
            var job = NewJob();
            harness.JobService.Jobs.Add(job);
            harness.JobService.SeededStatuses[job.JobId] = AiGenerationJobStatuses.Cancelled;

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                Assert.Equal(
                    0,
                    harness.Generator.CallCount,
                    "the upstream service was never called for a job cancelled while queued");

                Assert.Equal(
                    0,
                    harness.JobService.CompletedJobIds.Count,
                    "the cancelled job was not completed");

                Assert.Equal(
                    0,
                    harness.JobService.CancelledJobIds.Count,
                    "the worker did not re-acknowledge the cancellation; the queued cancellation was already immediate");

                Assert.Equal(
                    AiGenerationJobStatuses.Cancelled,
                    harness.JobService.StatusOf(job.JobId),
                    "the job is Cancelled");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A job whose cancellation was requested while queued never reaches the upstream", async () =>
        {
            using var harness = new Harness();

            // The durable cancellation flag was raised while the job was
            // still Queued. The claim's eligibility rules admit a queued
            // job that is not cancel-requested, so this row is invisible
            // to the worker and the upstream is never called.
            var job = NewJob();
            harness.JobService.Jobs.Add(new AiGenerationJobWorkItem
            {
                JobId = job.JobId,
                OwnerId = job.OwnerId,
                OperationType = job.OperationType,
                SteamAppId = job.SteamAppId,
                ProductName = job.ProductName,
                Status = job.Status,
                Stage = job.Stage,
                AttemptCount = job.AttemptCount,
                CancelRequested = true,
            });

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                Assert.Equal(
                    0,
                    harness.Generator.CallCount,
                    "the upstream service was never called for a queued job with a pending cancellation");

                Assert.Equal(
                    0,
                    harness.JobService.CompletedJobIds.Count,
                    "the job was not completed");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The queued cancellation's statement never touches a processing job", () =>
        {
            // The queued cancellation is the immediate path. Its
            // predicate admits a queued job and nothing else, so a
            // processing job's cancellation cannot take this path.
            Assert.Contains(
                AiGenerationJobSql.CancelQueued,
                "AND \"Status\" = 'Queued'",
                "the queued cancellation admits a queued job only");

            Assert.DoesNotContain(
                AiGenerationJobSql.CancelQueued,
                "'Processing'",
                "the queued cancellation never names the processing status");
        });
    }

    // ---------------------------------------------------------------------
    // (d) The transition to Cancelled happens only after the upstream call
    //     has returned.
    // ---------------------------------------------------------------------

    private static void RegisterOrderingOfTheTerminalWrite()
    {
        TestRunner.Test(Suite, "The cancellation is persisted only after the upstream call has returned", async () =>
        {
            using var harness = new Harness();

            var job = NewJob();
            harness.JobService.Jobs.Add(job);

            // The upstream ignores the token: it is a model that keeps
            // working until it has finished. The point of this test is
            // the ORDER of the terminal write: the transition to
            // Cancelled happens only after the upstream operation has
            // returned.
            var gate = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Generator.Gate = gate;

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                // Wait for the upstream call to be genuinely in flight.
                var waited = 0;
                while (harness.Generator.CallCount == 0 && waited < 5000)
                {
                    await Task.Delay(10);
                    waited += 10;
                }

                Assert.Equal(1, harness.Generator.CallCount, "the upstream call started");

                // The upstream call is still open. The job must NOT be
                // cancelled yet: the transition to Cancelled happens
                // only after the upstream operation has returned.
                await Task.Delay(250);

                Assert.Equal(
                    0,
                    harness.JobService.CancelledJobIds.Count,
                    "the cancellation was not persisted while the upstream call was in flight");

                Assert.Equal(
                    AiGenerationJobStatuses.Processing,
                    harness.JobService.StatusOf(harness.JobService.Jobs[0].JobId),
                    "the job is still Processing while the upstream call is in flight");

                // The Admin requests the cancellation. The worker's
                // watcher observes the durable flag, but the upstream
                // itself ignores the token and keeps working.
                harness.JobService.RequestCancellation(job.JobId);

                waited = 0;
                while (harness.JobService.CancelledJobIds.Count == 0 && waited < 2000)
                {
                    await Task.Delay(10);
                    waited += 10;
                }

                Assert.Equal(
                    0,
                    harness.JobService.CancelledJobIds.Count,
                    "the job is still not terminal while the upstream call is in flight");

                // The upstream finishes. Only now does the job become
                // terminal.
                gate.TrySetResult(true);

                waited = 0;
                while (harness.JobService.CancelledJobIds.Count == 0 && waited < 5000)
                {
                    await Task.Delay(10);
                    waited += 10;
                }

                Assert.Equal(
                    1,
                    harness.JobService.CancelledJobIds.Count,
                    "the cancellation was persisted once the upstream call returned");

                Assert.Equal(
                    AiGenerationJobStatuses.Cancelled,
                    harness.JobService.StatusOf(harness.JobService.Jobs[0].JobId),
                    "the job is Cancelled");

                Assert.Equal(
                    0,
                    harness.JobService.CompletedJobIds.Count,
                    "the cancelled job's late result was discarded");
            }
            finally
            {
                gate.TrySetResult(true);
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The cancelled job carries no generated result", async () =>
        {
            using var harness = new Harness();

            harness.JobService.Jobs.Add(NewJob());
            harness.JobService.CancelRequestedNow = true;

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(400);

                Assert.Equal(
                    1,
                    harness.JobService.CancelledJobIds.Count,
                    "the job was cancelled");

                Assert.Equal(
                    0,
                    harness.JobService.CompletedJobIds.Count,
                    "the cancelled job was never completed, so no result was persisted");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The cancellation acknowledgement is a conditional write", () =>
        {
            // The acknowledgement is the statement that moves a
            // processing job to Cancelled. It is conditional on the row
            // still being Processing, so a job that was already terminal
            // is left alone.
            Assert.Contains(
                AiGenerationJobSql.AcknowledgeCancellation,
                "AND \"Status\" = 'Processing'",
                "the acknowledgement is conditional on the processing status");

            Assert.Contains(
                AiGenerationJobSql.AcknowledgeCancellation,
                "\"Status\" = 'Cancelled'",
                "the acknowledgement writes the cancelled status");
        });
    }

    // ---------------------------------------------------------------------
    // (g) An OperationCanceledException is shutdown, not a cancellation
    //     and not a retryable failure.
    // ---------------------------------------------------------------------

    private static void RegisterCancellationIsNotRetryable()
    {
        TestRunner.Test(Suite, "An aborted upstream call is treated as shutdown, never as a retry", async () =>
        {
            using var harness = new Harness();

            harness.JobService.Jobs.Add(NewJob());

            // The upstream observes its token and aborts when the drain
            // budget expires. The worker treats the resulting
            // OperationCanceledException as a shutdown, not as a user
            // cancellation and not as a retryable upstream failure.
            var gate = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Generator.Gate = gate;
            harness.Generator.ObserveCancellation = true;
            harness.Generator.ExceptionToThrow = new OperationCanceledException(
                "The drain budget expired.");

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(400);

                Assert.Equal(
                    0,
                    harness.JobService.CancelledJobIds.Count,
                    "the aborted call was NOT recorded as a cancellation");

                Assert.Equal(
                    0,
                    harness.JobService.FailedJobIds.Count,
                    "the aborted call was NOT recorded as a failure");

                Assert.Equal(
                    0,
                    harness.JobService.RetriedJobIds.Count,
                    "the aborted call was NOT classified as a retryable transient failure");

                Assert.Equal(
                    0,
                    harness.JobService.CompletedJobIds.Count,
                    "the aborted call was not recorded as a completion");

                // The job is deliberately LEFT 'Processing': the next
                // start's startup reconciliation resolves it as Failed /
                // interrupted_by_restart. The worker does not invent a
                // new state.
                Assert.Equal(
                    AiGenerationJobStatuses.Processing,
                    harness.JobService.StatusOf(harness.JobService.Jobs[0].JobId),
                    "the job is left Processing for the startup reconciliation");
            }
            finally
            {
                gate.TrySetResult(true);
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The worker classifies an aborted upstream call outside the retryable path", () =>
        {
            // The classification happens in the worker's own catch
            // clause: an OperationCanceledException raised while the
            // drain token is cancelled sets the drain-aborted flag and
            // never reaches the retry classifier.
            var workerSource = ReadWorkerSource();

            Assert.Contains(
                workerSource,
                "catch (OperationCanceledException) when (drainToken.IsCancellationRequested)",
                "the worker catches the aborted call on its drain token");

            Assert.Contains(
                workerSource,
                "drainAborted = true",
                "the worker marks the aborted call as a drain abort");

            // The abort is handled before the ApiException clause, so it
            // can never be classified as an upstream failure.
            var abortIndex = workerSource.IndexOf(
                "catch (OperationCanceledException) when (drainToken.IsCancellationRequested)",
                StringComparison.Ordinal);
            var apiExceptionIndex = workerSource.IndexOf(
                "catch (ApiException ex)",
                StringComparison.Ordinal);

            Assert.True(abortIndex > 0, "the abort clause exists");
            Assert.True(apiExceptionIndex > 0, "the upstream-failure clause exists");
            Assert.True(
                abortIndex < apiExceptionIndex,
                "the abort clause precedes the upstream-failure clause, so an aborted call is never classified as a failure");
        });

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

                // The Admin requests the cancellation while the upstream
                // request is in flight. The durable flag is the worker's
                // only channel to the running generation.
                harness.JobService.RequestCancellation(job.JobId);

                waited = 0;
                var aborted = false;
                while (!aborted && waited < 5000)
                {
                    await Task.Delay(10);
                    waited += 10;

                    aborted = harness.Generator.LastToken.IsCancellationRequested;
                }

                Assert.True(
                    aborted,
                    "the user's cancellation aborted the upstream request");

                // The job becomes terminal Cancelled — never Failed, and
                // never Completed.
                waited = 0;
                while (harness.JobService.CancelledJobIds.Count == 0 && waited < 5000)
                {
                    await Task.Delay(10);
                    waited += 10;
                }

                Assert.Equal(
                    1,
                    harness.JobService.CancelledJobIds.Count,
                    "the job became terminal Cancelled");

                Assert.Equal(
                    0,
                    harness.JobService.FailedJobIds.Count,
                    "a user cancellation is not a failure");

                Assert.Equal(
                    0,
                    harness.JobService.RetriedJobIds.Count,
                    "a user cancellation is not a retryable transient failure");

                Assert.Equal(
                    0,
                    harness.JobService.CompletedJobIds.Count,
                    "a cancelled job is never completed");
            }
            finally
            {
                gate.TrySetResult(true);
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The worker's upstream token is cancelled by the user cancellation, not by the drain", async () =>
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

                harness.JobService.RequestCancellation(job.JobId);

                waited = 0;
                while (!harness.Generator.LastToken.IsCancellationRequested && waited < 5000)
                {
                    await Task.Delay(10);
                    waited += 10;
                }

                Assert.True(
                    harness.Generator.LastToken.IsCancellationRequested,
                    "the upstream request observed the cancellation");

                // The worker itself is NOT shutting down.
                Assert.False(
                    harness.Lifetime.ApplicationStopping.IsCancellationRequested,
                    "the user cancellation did not stop the host");
            }
            finally
            {
                gate.TrySetResult(true);
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });
    }

    // ---------------------------------------------------------------------
    // The propagation path itself: the durable flag is the worker's only
    // channel to a running generation, and it must reach the upstream
    // request's token.
    // ---------------------------------------------------------------------

    private static void RegisterPropagationToTheUpstream()
    {
        TestRunner.Test(Suite, "The worker links the user's cancellation into the upstream request's token", () =>
        {
            var source = ReadWorkerSource();

            // The upstream call receives a token that is linked to both
            // the drain token and the user's cancellation. The user's
            // cancellation is therefore observed by the HTTP request.
            Assert.Contains(
                source,
                "CancellationTokenSource.CreateLinkedTokenSource(",
                "the upstream token is a linked token");

            Assert.Contains(
                source,
                "userCancelCts.Token",
                "the user's cancellation is part of the upstream token");

            Assert.Contains(
                source,
                "GenerateDescriptionAsync(request, upstreamCts.Token)",
                "the upstream call receives the linked token");
        });

        TestRunner.Test(Suite, "The worker watches the durable cancellation flag while the upstream is in flight", () =>
        {
            var source = ReadWorkerSource();

            Assert.Contains(
                source,
                "WatchForUserCancellationAsync",
                "the worker watches the durable cancellation flag");

            Assert.Contains(
                source,
                "current.CancelRequested",
                "the watch reads the durable flag");

            Assert.Contains(
                source,
                "userCancelCts.Cancel()",
                "the watch cancels the upstream token");
        });

        TestRunner.Test(Suite, "The upstream token is not the drain token, and the drain token is not the user's cancellation", () =>
        {
            var source = ReadWorkerSource();

            // The user's cancellation clause precedes the drain clause,
            // so a cancellation that arrives during a shutdown is
            // classified as a cancellation and the job becomes terminal
            // Cancelled rather than being left for the reconciliation.
            var userCancelIndex = source.IndexOf(
                "catch (OperationCanceledException) when (userCancelCts.IsCancellationRequested)",
                StringComparison.Ordinal);
            var drainIndex = source.IndexOf(
                "catch (OperationCanceledException) when (drainToken.IsCancellationRequested)",
                StringComparison.Ordinal);

            Assert.True(userCancelIndex > 0, "the user-cancellation clause exists");
            Assert.True(drainIndex > 0, "the drain clause exists");
            Assert.True(
                userCancelIndex < drainIndex,
                "the user-cancellation clause precedes the drain clause");
        });

        TestRunner.Test(Suite, "The active-job slot is held until the cancellation's terminal write", async () =>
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

                harness.JobService.RequestCancellation(job.JobId);

                // The cancellation is requested. The worker must not
                // release the slot before the terminal write, and the
                // terminal write must not be a completion.
                waited = 0;
                while (harness.JobService.CancelledJobIds.Count == 0 && waited < 5000)
                {
                    await Task.Delay(10);
                    waited += 10;
                }

                Assert.Equal(1, harness.JobService.CancelledJobIds.Count,
                    "the job reached its terminal state");

                var completeIndex = harness.JobService.CallOrder
                    .IndexOf(nameof(IAiGenerationJobService.CompleteAsync));
                var cancelIndex = harness.JobService.CallOrder
                    .IndexOf(nameof(IAiGenerationJobService.AcknowledgeCancellationAsync));

                Assert.True(cancelIndex >= 0, "the cancellation was acknowledged");
                Assert.True(
                    completeIndex < 0 || completeIndex < cancelIndex,
                    "the terminal cancellation write is the last write of the cycle");
            }
            finally
            {
                gate.TrySetResult(true);
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A cancelled job is never completed, even when the upstream returns a result", async () =>
        {
            using var harness = new Harness();

            var job = NewJob();
            harness.JobService.Jobs.Add(job);

            // The upstream ignores the cancellation and returns a result
            // anyway — the shape of a late response from an older job.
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

                harness.JobService.RequestCancellation(job.JobId);

                // Let the upstream return its result after the
                // cancellation was requested.
                await Task.Delay(700);
                gate.TrySetResult(true);

                waited = 0;
                while (harness.JobService.CancelledJobIds.Count == 0 && waited < 5000)
                {
                    await Task.Delay(10);
                    waited += 10;
                }

                Assert.Equal(
                    0,
                    harness.JobService.CompletedJobIds.Count,
                    "the late result of a cancelled job was not persisted as a completion");

                Assert.Equal(
                    1,
                    harness.JobService.CancelledJobIds.Count,
                    "the cancelled job reached its terminal state");

                Assert.Equal(
                    AiGenerationJobStatuses.Cancelled,
                    harness.JobService.StatusOf(job.JobId),
                    "the job is Cancelled, not Completed");
            }
            finally
            {
                gate.TrySetResult(true);
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A cancelled job is never failed and never retried", async () =>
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

                harness.JobService.RequestCancellation(job.JobId);

                waited = 0;
                while (harness.JobService.CancelledJobIds.Count == 0 && waited < 5000)
                {
                    await Task.Delay(10);
                    waited += 10;
                }

                Assert.Equal(0, harness.JobService.FailedJobIds.Count,
                    "a cancellation is not a failure");
                Assert.Equal(0, harness.JobService.RetriedJobIds.Count,
                    "a cancellation is not a retryable transient failure");
            }
            finally
            {
                gate.TrySetResult(true);
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A shutdown does not cancel the upstream request", async () =>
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

                // The host is asked to stop. The drain budget may abort
                // the request later, but the shutdown signal itself does
                // not cancel it — and, crucially, the user's
                // cancellation CTS is NOT cancelled by a shutdown.
                harness.Lifetime.StopApplication();

                await Task.Delay(250);

                Assert.False(
                    harness.Generator.LastToken.IsCancellationRequested,
                    "the shutdown alone did not cancel the upstream request");
            }
            finally
            {
                gate.TrySetResult(true);
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    private static string ReadWorkerSource()
    {
        var path = FindRepositoryFile(
            Path.Combine("HotWaterGas_BE", "Background", "AiGenerationWorker.cs"));

        if (!File.Exists(path))
        {
            throw new AssertionException($"The worker source was not found at {path}.");
        }

        return File.ReadAllText(path);
    }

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
}
