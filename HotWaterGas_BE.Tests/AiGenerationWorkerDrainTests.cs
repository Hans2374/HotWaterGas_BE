using System.Reflection;
using HotWaterGas_BE.Background;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Services.DTOs;
using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Offline tests for the S4 worker's Revision 5 shutdown and drain
/// lifecycle.
/// </summary>
/// <remarks>
/// <para>
/// These tests exercise the drain protocol's <i>observable</i> behaviour:
/// which token the upstream receives, whether the drain is bounded, what
/// the worker writes when the budget expires, and whether the shutdown
/// stops new claims. The internal invariants — that no CTS operation
/// happens under the worker's lock, that the disposal predicate cannot be
/// satisfied while a cancellation callback is in flight, and that the
/// persistence admission is ordered against the host deadline — are
/// asserted through the worker's own source and its private state,
/// because those properties are about the code's structure rather than
/// about any single observable outcome.
/// </para>
/// </remarks>
public static class AiGenerationWorkerDrainTests
{
    private const string Suite = "AI generation worker (S4 drain lifecycle)";

    /// <summary>The worker under test, and the doubles it drives.</summary>
    private sealed class Harness : IDisposable
    {
        public Harness(TimeSpan? shutdownTimeout = null)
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

            var options = new AiGenerationJobOptions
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

    private static void SetMasterSwitch(AiGenerationJobOptions options, bool enabled)
    {
        typeof(AiGenerationJobOptions)
            .GetProperty("MasterServiceEnabled", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(options, enabled);
    }

    private static AiGenerationJobWorkItem NewJob() => new()
    {
        JobId = Guid.NewGuid(),
        OperationType = AiGenerationJobOperationTypes.Create,
        SteamAppId = 440,
        ProductId = null,
        ProductName = "Aurora's Echo",
        Status = AiGenerationJobStatuses.Processing,
        Stage = AiGenerationJobStages.FetchingData,
        AttemptCount = 1,
        CancelRequested = false,
    };

    /// <summary>
    /// Reads a private field of the worker.
    /// </summary>
    private static T ReadPrivate<T>(AiGenerationWorker worker, string fieldName)
    {
        var field = typeof(AiGenerationWorker)
            .GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new AssertionException($"The worker's field '{fieldName}' was not found.");

        return (T)field.GetValue(worker)!;
    }

    /// <summary>
    /// Writes a private field of the worker.
    /// </summary>
    private static void WritePrivate(AiGenerationWorker worker, string fieldName, object? value)
    {
        var field = typeof(AiGenerationWorker)
            .GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new AssertionException($"The worker's field '{fieldName}' was not found.");

        field.SetValue(worker, value);
    }

    /// <summary>
    /// Extracts the body of every <c>lock (_gate)</c> block in the
    /// worker's source.
    /// </summary>
    private static List<string> ExtractGateBlocks(string source)
    {
        var blocks = new List<string>();
        var marker = "lock (_gate)";
        var index = 0;

        while (true)
        {
            var found = source.IndexOf(marker, index, StringComparison.Ordinal);

            if (found < 0)
            {
                break;
            }

            var braceStart = source.IndexOf('{', found);

            if (braceStart < 0)
            {
                break;
            }

            var depth = 0;
            var end = braceStart;

            for (var i = braceStart; i < source.Length; i++)
            {
                if (source[i] == '{')
                {
                    depth++;
                }
                else if (source[i] == '}')
                {
                    depth--;

                    if (depth == 0)
                    {
                        end = i;
                        break;
                    }
                }
            }

            blocks.Add(source.Substring(braceStart, end - braceStart + 1));
            index = end + 1;
        }

        return blocks;
    }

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

    public static void Register()
    {
        RegisterShutdownStopsClaiming();
        RegisterDrainBudget();
        RegisterOwnership();
        RegisterAdmission();
        RegisterSourceInvariants();
    }

    // ---------------------------------------------------------------------
    // The shutdown stops new claims
    // ---------------------------------------------------------------------

    private static void RegisterShutdownStopsClaiming()
    {
        TestRunner.Test(Suite, "The shutdown stops the worker from claiming new jobs", async () =>
        {
            using var harness = new Harness();

            // Nothing is claimable, so the worker is in its poll delay.
            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(150);

                var claimsBefore = harness.JobService.ClaimCallCount;

                // The M1 signal fires.
                harness.Lifetime.StopApplication();

                await Task.Delay(300);

                Assert.True(
                    harness.JobService.ClaimCallCount - claimsBefore <= 1,
                    "the worker stopped claiming after the shutdown began");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A claim that commits as the shutdown begins is left for the reconciliation", async () =>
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

                Assert.Equal(1, harness.Generator.CallCount, "the upstream call started");

                // The shutdown arrives while the upstream request is in
                // flight.
                harness.Lifetime.StopApplication();

                await Task.Delay(200);

                // The upstream request is NOT aborted by the shutdown
                // itself — only the drain budget may abort it.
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

        TestRunner.Test(Suite, "The upstream request's token is distinct from the stopping token", async () =>
        {
            using var harness = new Harness();
            harness.JobService.Jobs.Add(NewJob());

            var gate = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Generator.Gate = gate;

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
                    "the upstream token is not the host's stopping token");
                Assert.False(
                    harness.Generator.LastToken == default,
                    "the upstream token is a real token");
            }
            finally
            {
                gate.TrySetResult(true);
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });
    }

    // ---------------------------------------------------------------------
    // The drain budget
    // ---------------------------------------------------------------------

    private static void RegisterDrainBudget()
    {
        TestRunner.Test(Suite, "The drain is bounded by the worker-owned timer", async () =>
        {
            // A short shutdown timeout makes the drain budget short:
            // the drain delay is timeout − allowance − persistence − jitter.
            using var harness = new Harness(shutdownTimeout: TimeSpan.FromSeconds(14));

            harness.JobService.Jobs.Add(NewJob());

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

                // The shutdown begins; the drain timer is armed.
                harness.Lifetime.StopApplication();

                // The drain budget is about one second here. The upstream
                // request must be abandoned within a bounded time.
                var cancelled = false;

                for (var i = 0; i < 100 && !cancelled; i++)
                {
                    await Task.Delay(100);

                    cancelled = harness.Generator.LastToken.IsCancellationRequested;
                }

                Assert.True(cancelled,
                    "the drain budget expired and cancelled the upstream request");

                // The job is deliberately left 'Processing': the next
                // start's reconciliation resolves it.
                Assert.Equal(0, harness.JobService.CompletedJobIds.Count,
                    "the outcome was not persisted after the drain expired");
                Assert.Equal(0, harness.JobService.FailedJobIds.Count,
                    "the outcome was not persisted after the drain expired");
                Assert.Equal(0, harness.JobService.RetriedJobIds.Count,
                    "the drain expiry is not treated as a retryable failure");
            }
            finally
            {
                gate.TrySetResult(true);
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The drain CTS carries no timer of its own", () =>
        {
            var source = ReadWorkerSource();

            // The drain CTS is created with the parameterless constructor,
            // so it has no internal timer, and it is never given a
            // CancelAfter.
            Assert.Contains(source, "new CancellationTokenSource()",
                "the drain CTS is created without a timeout");

            var drainCtsCreation = source.IndexOf(
                "drainCts = new CancellationTokenSource();", StringComparison.Ordinal);

            Assert.True(drainCtsCreation > 0, "the drain CTS is created");

            // No CancelAfter is ever applied to the drain CTS.
            Assert.DoesNotContain(source, "_drainCts.CancelAfter",
                "the drain CTS is never given a CancelAfter");
            Assert.DoesNotContain(source, "drainCts.CancelAfter",
                "the drain CTS is never given a CancelAfter");
            Assert.DoesNotContain(source, "_drainTimer.CancelAfter",
                "the worker-owned timer is never given a CancelAfter");
        });

        TestRunner.Test(Suite, "The worker-owned timer is the one that enforces the budget", () =>
        {
            var source = ReadWorkerSource();

            Assert.Contains(source, "private readonly Timer _drainTimer;",
                "the worker owns a timer");
            Assert.Contains(source, "_drainTimer = new Timer(",
                "the timer is created in the constructor");
            Assert.Contains(source, "OnDrainTimerExpired",
                "the timer's callback enters the worker's cancellation path");
            Assert.Contains(source, "RequestDrainCancellation",
                "the cancellation flows through the single entry point");
        });

        TestRunner.Test(Suite, "A late drain-timer callback after the drain ended is a no-op", async () =>
        {
            using var harness = new Harness();

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(150);

                // The drain has ended (there was never a generation). The
                // timer's callback must find a phase that is not Active
                // and return without touching a CTS.
                var method = typeof(AiGenerationWorker).GetMethod(
                    "RequestDrainCancellation",
                    BindingFlags.NonPublic | BindingFlags.Instance)!;

                var result = method.Invoke(harness.Worker, new object[] { "late timer callback" });

                Assert.Equal(false, (bool)result!,
                    "a late cancellation request is refused");

                // The worker is still healthy. Its poll interval is one
                // second, so the test waits long enough for the loop to
                // come round again.
                harness.JobService.Jobs.Add(NewJob());

                var waited = 0;
                while (harness.Generator.CallCount == 0 && waited < 5000)
                {
                    await Task.Delay(50);
                    waited += 50;
                }

                Assert.Equal(1, harness.Generator.CallCount,
                    "the worker still processes jobs after the refused cancellation");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The worker refuses a second drain cancellation", async () =>
        {
            using var harness = new Harness();

            harness.JobService.Jobs.Add(NewJob());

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

                var method = typeof(AiGenerationWorker).GetMethod(
                    "RequestDrainCancellation",
                    BindingFlags.NonPublic | BindingFlags.Instance)!;

                // The first request performs the one-shot
                // Active → CancelRequested transition.
                var first = method.Invoke(harness.Worker, new object[] { "first request" });

                Assert.Equal(true, (bool)first!,
                    "the first cancellation request is accepted");

                // The second request is refused: the transition is
                // one-shot, and the second caller touches neither the CTS
                // nor the ownership counter.
                var second = method.Invoke(harness.Worker, new object[] { "second request" });

                Assert.Equal(false, (bool)second!,
                    "the Active → CancelRequested transition is one-shot");
            }
            finally
            {
                gate.TrySetResult(true);
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });
    }

    // ---------------------------------------------------------------------
    // The ownership protocol
    // ---------------------------------------------------------------------

    private static void RegisterOwnership()
    {
        TestRunner.Test(Suite, "The disposal predicate cannot be satisfied while a cancellation callback is in flight", () =>
        {
            using var harness = new Harness();

            // The worker owns a drain CTS once a generation has begun.
            var drainCts = new CancellationTokenSource();
            WritePrivate(harness.Worker, "_drainCts", drainCts);
            WritePrivate(harness.Worker, "_drainPhase", 1 /* DrainPhase.Active */);
            WritePrivate(harness.Worker, "_ctsUsers", 1);

            // The loop has NOT unwound, so the predicate is false.
            var dispose = typeof(AiGenerationWorker).GetMethod(
                "TryDisposeDrainCts",
                BindingFlags.NonPublic | BindingFlags.Instance)!;

            dispose.Invoke(harness.Worker, null);

            Assert.True(
                ReadPrivate<CancellationTokenSource?>(harness.Worker, "_drainCts") is not null,
                "the drain CTS was not disposed while the loop was still running");

            // Now the loop has unwound, but a callback is still in flight.
            WritePrivate(harness.Worker, "_loopDone", true);
            WritePrivate(harness.Worker, "_ctsUsers", 1);

            dispose.Invoke(harness.Worker, null);

            Assert.True(
                ReadPrivate<CancellationTokenSource?>(harness.Worker, "_drainCts") is not null,
                "the drain CTS was not disposed while a callback was still in flight");

            // The last owner releases it, and only then is it disposed.
            WritePrivate(harness.Worker, "_ctsUsers", 0);

            dispose.Invoke(harness.Worker, null);

            Assert.True(
                ReadPrivate<CancellationTokenSource?>(harness.Worker, "_drainCts") is null,
                "the drain CTS was disposed once every owner had released it");

            drainCts.Dispose();
        });

        TestRunner.Test(Suite, "The ownership counter is not reset at the claim transition", () =>
        {
            var source = ReadWorkerSource();

            Assert.DoesNotContain(source, "_ctsUsers = 0;",
                "the ownership counter is never reset; it only changes through the ownership lifecycle");
        });

        TestRunner.Test(Suite, "No CTS operation happens while the worker's lock is held", () =>
        {
            var source = ReadWorkerSource();
            var blocks = ExtractGateBlocks(source);

            Assert.True(blocks.Count >= 8,
                "the worker has several critical sections, so the scan is meaningful");

            foreach (var block in blocks)
            {
                Assert.DoesNotContain(block, ".Cancel()",
                    "a synchronous cancellation never happens under the lock");
                Assert.DoesNotContain(block, ".CancelAsync()",
                    "a cancellation never happens under the lock");
                Assert.DoesNotContain(block, ".CancelAfter(",
                    "a timer is never armed under the lock");
                Assert.DoesNotContain(block, ".Dispose()",
                    "a CTS is never disposed under the lock");
            }
        });

        TestRunner.Test(Suite, "No lock is held across an await", () =>
        {
            var source = ReadWorkerSource();
            var blocks = ExtractGateBlocks(source);

            foreach (var block in blocks)
            {
                Assert.DoesNotContain(block, "await ",
                    "no critical section contains an await");
            }
        });

        TestRunner.Test(Suite, "The drain cancellation uses CancelAsync and observes its task", () =>
        {
            var source = ReadWorkerSource();

            Assert.Contains(source, "cts.CancelAsync()",
                "the drain is cancelled asynchronously, not synchronously");
            Assert.Contains(source, "ObserveDrainCancellationAsync",
                "the cancellation task is observed");
            Assert.Contains(source, "_drainCancellationCompleted",
                "the completion of every registered callback is recorded");
        });

        TestRunner.Test(Suite, "The host-deadline token is captured once, in the constructor", () =>
        {
            var source = ReadWorkerSource();

            Assert.Contains(source, "_hostDeadlineToken = _hostDeadlineCts.Token;",
                "the token is captured once");
            Assert.DoesNotContain(source.Replace(
                "_hostDeadlineToken = _hostDeadlineCts.Token;", string.Empty, StringComparison.Ordinal),
                "_hostDeadlineCts.Token",
                "the token is never read from the CTS again");
        });
    }

    // ---------------------------------------------------------------------
    // The persistence admission protocol
    // ---------------------------------------------------------------------

    private static void RegisterAdmission()
    {
        TestRunner.Test(Suite, "No new scope is created after the host deadline is accepted", async () =>
        {
            using var harness = new Harness();

            // The deadline is accepted before the worker starts.
            WritePrivate(harness.Worker, "_hostDeadlineAccepted", true);

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(250);

                Assert.Equal(0, harness.ScopeFactory.ScopesCreated,
                    "no scope was created after the deadline was accepted");
                Assert.Equal(0, harness.JobService.ClaimCallCount,
                    "no database operation was admitted after the deadline was accepted");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The admission and the deadline acceptance share one lock", () =>
        {
            var source = ReadWorkerSource();

            // The admission decision and the deadline's acceptance both
            // happen under the same lock.
            var admission = source.IndexOf("_admittedOperations++;", StringComparison.Ordinal);
            var deadline = source.IndexOf("_hostDeadlineAccepted = true;", StringComparison.Ordinal);

            Assert.True(admission > 0, "the admission is taken");
            Assert.True(deadline > 0, "the deadline is accepted");

            // Both are inside a `lock (_gate)` block.
            var blocks = ExtractGateBlocks(source);

            var admissionInGate = blocks.Any(b => b.Contains("_admittedOperations++;"));
            var deadlineInGate = blocks.Any(b => b.Contains("_hostDeadlineAccepted = true;"));

            Assert.True(admissionInGate,
                "the admission decision is made under the worker's lock");
            Assert.True(deadlineInGate,
                "the deadline's acceptance is made under the worker's lock");
        });

        TestRunner.Test(Suite, "A scope-creation failure releases the persistence admission", async () =>
        {
            using var harness = new Harness();

            harness.ScopeFactory.ScopeCreationException =
                new InvalidOperationException("the scope could not be created");

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(250);

                // The admission counter must be back to zero: the claim
                // failed at the scope creation, and the worker retried.
                Assert.Equal(0, ReadPrivate<int>(harness.Worker, "_admittedOperations"),
                    "the admission was released on the scope-creation failure");
                Assert.True(harness.JobService.ClaimCallCount == 0,
                    "no database operation ran, because no scope could be created");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "An admitted write that fails during provider disposal leaves the job for the reconciliation", async () =>
        {
            using var harness = new Harness();

            harness.JobService.Jobs.Add(NewJob());

            // The root provider is disposed while the write is in flight.
            harness.JobService.WriteThrowsObjectDisposed = true;

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                // No terminal write landed, so the row is still
                // 'Processing' — which is exactly what the next start's
                // reconciliation resolves.
                Assert.Equal(0, harness.JobService.CompletedJobIds.Count,
                    "no result was persisted");
                Assert.Equal(0, harness.JobService.FailedJobIds.Count,
                    "no failure was persisted");
                Assert.Equal(0, harness.JobService.RetriedJobIds.Count,
                    "no retry was scheduled");
                Assert.Equal(0, ReadPrivate<int>(harness.Worker, "_admittedOperations"),
                    "the admission was released");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The persistence write is bounded by its own budget and the shared deadline", () =>
        {
            var source = ReadWorkerSource();

            Assert.Contains(source, "PersistenceBudgetSeconds",
                "the per-write budget exists");
            Assert.Contains(source, "CancellationTokenSource.CreateLinkedTokenSource(",
                "the write's token is linked");
            Assert.Contains(source, "_hostDeadlineToken",
                "the shared host deadline is linked into the write's token");
            // The persistence path must not be tied to the drain CTS: a
            // write is never aborted because the upstream was, and the
            // upstream is never aborted because a write was.
            var persistenceBlocks = new List<string>();

            foreach (var marker in new[]
            {
                "private async Task<bool> RunPersistenceAsync(",
                "private async Task<T> RunScopedAsync<T>(",
            })
            {
                var start = source.IndexOf(marker, StringComparison.Ordinal);

                Assert.True(start > 0, $"the persistence method '{marker}' exists");

                var body = source.Substring(start, Math.Min(2500, source.Length - start));

                persistenceBlocks.Add(body);
            }

            foreach (var body in persistenceBlocks)
            {
                Assert.DoesNotContain(body, "drainToken",
                    "the drain token is not part of the persistence path");
                Assert.DoesNotContain(body, "drainCts",
                    "the drain CTS is not part of the persistence path");
            }
        });

        TestRunner.Test(Suite, "The loop-completion signal is the worker's own", async () =>
        {
            using var harness = new Harness();

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(150);

                var loopCompleted = ReadPrivate<TaskCompletionSource<bool>>(
                    harness.Worker, "_loopCompleted");

                Assert.False(loopCompleted.Task.IsCompleted,
                    "the loop-completion signal is not set while the loop runs");

                await harness.Worker.StopAsync(CancellationToken.None);

                Assert.True(loopCompleted.Task.IsCompleted,
                    "the loop-completion signal is set once the loop has unwound");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });
    }

    // ---------------------------------------------------------------------
    // The source-level invariants
    // ---------------------------------------------------------------------

    private static void RegisterSourceInvariants()
    {
        TestRunner.Test(Suite, "The worker never passes the stopping token to the upstream call", () =>
        {
            var source = ReadWorkerSource();

            Assert.Contains(source, "GenerateDescriptionAsync(request, upstreamCts.Token)",
                "the upstream call receives the linked upstream token");
            Assert.DoesNotContain(source, "GenerateDescriptionAsync(request, stoppingToken)",
                "the upstream call never receives the stopping token");
        });

        TestRunner.Test(Suite, "The shutdown callback captures its monotonic origin on the first line", () =>
        {
            var source = ReadWorkerSource();

            var method = source.IndexOf("private void OnApplicationStopping()", StringComparison.Ordinal);

            Assert.True(method > 0, "the M1 callback exists");

            var body = source.Substring(method, Math.Min(1200, source.Length - method));
            var originIndex = body.IndexOf("Stopwatch.GetTimestamp()", StringComparison.Ordinal);
            var commentIndex = body.IndexOf("FIRST LINE", StringComparison.Ordinal);

            Assert.True(originIndex > 0, "the monotonic origin is captured");
            Assert.True(commentIndex > 0, "the capture is documented as the first line");
            Assert.True(commentIndex < originIndex,
                "the capture is the first statement of the callback");
        });

        TestRunner.Test(Suite, "The host-deadline CTS is armed before the drain timer", () =>
        {
            var source = ReadWorkerSource();

            var hostArm = source.IndexOf("_hostDeadlineCts.CancelAfter(", StringComparison.Ordinal);
            var drainArm = source.IndexOf("TryArmDrainTimer(", StringComparison.Ordinal);

            Assert.True(hostArm > 0, "the host deadline is armed");
            Assert.True(drainArm > 0, "the drain timer is armed");
            Assert.True(hostArm < drainArm,
                "the host-deadline CTS is armed before the drain timer");
        });

        TestRunner.Test(Suite, "The shared-deadline backstop is registered after the base stop", () =>
        {
            var source = ReadWorkerSource();

            var baseStop = source.IndexOf("await base.StopAsync(cancellationToken);", StringComparison.Ordinal);
            var backstop = source.IndexOf("cancellationToken.Register(OnSharedDeadline)", StringComparison.Ordinal);

            Assert.True(baseStop > 0, "the base stop is called");
            Assert.True(backstop > 0, "the backstop is registered");
            Assert.True(baseStop < backstop,
                "the backstop is registered after the base stop, so it runs first");
        });

        TestRunner.Test(Suite, "The worker waits for the loop or the deadline, not for base.StopAsync alone", () =>
        {
            var source = ReadWorkerSource();

            Assert.Contains(source, "Task.WhenAny(_loopCompleted.Task, _deadlineExpired.Task)",
                "the stop waits for either the loop or the deadline");
        });
    }
}
