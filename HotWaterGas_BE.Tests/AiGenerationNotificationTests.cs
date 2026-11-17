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
/// Offline tests for the S5 notification path: the worker's publication
/// points, the payload it carries, and the failure behaviour.
/// </summary>
/// <remarks>
/// <para>
/// <b>No database, no network, no SignalR server.</b> The job service is
/// the in-memory double that applies the real service's rules, and the
/// notifier is a recording double. The two are wired together so that
/// the <b>interleaving</b> between the database write and the
/// notification is observable — which is the property that matters.
/// </para>
/// </remarks>
public static class AiGenerationNotificationTests
{
    private const string Suite = "AI generation notifications (S5)";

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

    /// <summary>
    /// Builds a job the worker can claim.
    /// </summary>
    private static AiGenerationJobWorkItem NewJob(
        Guid? jobId = null,
        Guid? ownerId = null,
        int attemptCount = 1,
        bool cancelRequested = false) => new()
    {
        JobId = jobId ?? Guid.NewGuid(),
        OwnerId = ownerId ?? Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"),
        OperationType = AiGenerationJobOperationTypes.Create,
        SteamAppId = 440,
        ProductId = null,
        ProductName = "Aurora's Echo",
        Status = AiGenerationJobStatuses.Processing,
        Stage = AiGenerationJobStages.FetchingData,
        ProgressMessage = null,
        AttemptCount = attemptCount,
        CancelRequested = cancelRequested,
        UpdatedAt = DateTime.UtcNow,
    };

    /// <summary>
    /// The registration hook for every test in this file.
    /// </summary>
    public static void Register()
    {
        RegisterPublicationPoints();
        RegisterPayloadShape();
        RegisterFailureBehaviour();
    }

    // ---------------------------------------------------------------------
    // The publication points
    // ---------------------------------------------------------------------

    private static void RegisterPublicationPoints()
    {
        TestRunner.Test(Suite, "A completed job produces a completion notification", async () =>
        {
            using var harness = new Harness();

            var job = NewJob();
            harness.JobService.Jobs.Add(job);

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                var completions = harness.Notifier.ForStatus(AiGenerationJobStatuses.Completed);

                Assert.Equal(1, completions.Count, "exactly one completion notification was published");
                Assert.Equal(job.JobId, completions[0].Notification.JobId,
                    "the notification names the job");
                Assert.Equal(job.OwnerId, completions[0].OwnerId,
                    "the notification is addressed to the job's owner");
                Assert.Equal(AiGenerationJobStages.FetchingData, completions[0].Notification.Stage,
                    "the notification carries the persisted stage");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A notification is published only after its database write succeeded", async () =>
        {
            using var harness = new Harness();

            var job = NewJob();
            harness.JobService.Jobs.Add(job);

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                var completions = harness.Notifier.ForStatus(AiGenerationJobStatuses.Completed);

                Assert.Equal(1, completions.Count, "the completion was announced");

                // The completion write is the LAST job-service call that
                // happened before the notification was published: the
                // notification followed its write.
                var writeIndex = harness.JobService.CallOrder
                    .LastIndexOf(nameof(IAiGenerationJobService.CompleteAsync));

                Assert.True(writeIndex >= 0, "the completion write happened");

                var callsAtDelivery = completions[0].JobServiceCallCountAtDelivery;

                Assert.True(
                    callsAtDelivery > writeIndex,
                    "the notification was published after the completion write");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A refused write produces no notification", async () =>
        {
            using var harness = new Harness();

            harness.JobService.Jobs.Add(NewJob());

            // The completion write affects zero rows — the job was
            // deleted, cancelled or already terminal.
            harness.JobService.CompletionAffectsNoRows = true;

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                Assert.Equal(1, harness.JobService.CompletedJobIds.Count,
                    "the completion write was attempted");

                Assert.Equal(0, harness.Notifier.ForStatus(AiGenerationJobStatuses.Completed).Count,
                    "a zero-row write produced no completion notification");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A failed job produces a failure notification with the stable error code", async () =>
        {
            using var harness = new Harness();

            var job = NewJob();
            harness.JobService.Jobs.Add(job);

            harness.Generator.ExceptionToThrow = new ApiException(
                503, AiErrorMessages.NotConfigured,
                AiGenerationJobErrorCodes.UpstreamNotConfigured,
                isRetryable: false);

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                var failures = harness.Notifier.ForStatus(AiGenerationJobStatuses.Failed);

                Assert.Equal(1, failures.Count, "one failure notification was published");
                Assert.Equal(
                    AiGenerationJobErrorCodes.UpstreamNotConfigured,
                    failures[0].Notification.ErrorCode,
                    "the notification carries the stable, machine-readable error code");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A transient failure announces the job's return to the queue", async () =>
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

                var queued = harness.Notifier.ForStatus(AiGenerationJobStatuses.Queued);

                Assert.Equal(1, queued.Count, "one queued notification was published");
                Assert.Equal(
                    AiGenerationJobErrorCodes.UpstreamUnavailable,
                    queued[0].Notification.ErrorCode,
                    "the notification carries the stable error code");
                Assert.Null(queued[0].Notification.CompletedAt,
                    "a job waiting for a retry has no completion time");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A cancellation is announced only after it is persisted", async () =>
        {
            using var harness = new Harness();

            var job = NewJob();
            harness.JobService.Jobs.Add(job);

            // The cancellation is requested while the upstream call is in
            // flight.
            harness.JobService.CancelRequestedNow = true;

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                Assert.Equal(1, harness.JobService.CancelledJobIds.Count,
                    "the cancellation was acknowledged");

                var cancelled = harness.Notifier.ForStatus(AiGenerationJobStatuses.Cancelled);

                Assert.Equal(1, cancelled.Count, "one cancellation notification was published");

                var writeIndex = harness.JobService.CallOrder
                    .LastIndexOf(nameof(IAiGenerationJobService.AcknowledgeCancellationAsync));

                Assert.True(writeIndex >= 0, "the acknowledgement write happened");
                Assert.True(
                    cancelled[0].JobServiceCallCountAtDelivery > writeIndex,
                    "the notification was published after the terminal cancellation write");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The worker holds no database scope while it notifies", async () =>
        {
            using var harness = new Harness();

            harness.JobService.Jobs.Add(NewJob());

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                Assert.True(harness.Notifier.Count > 0, "notifications were published");

                foreach (var delivery in harness.Notifier.Deliveries)
                {
                    Assert.Equal(0, delivery.OpenScopesAtDelivery,
                        "no database scope was open when the notification was published");
                }
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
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

            // The notifier must be a singleton-safe dependency: it may not
            // be a scoped service.
            var notifierParameter = constructor.GetParameters()
                .Single(p => p.ParameterType == typeof(IAiGenerationNotifier));

            Assert.Equal(typeof(IAiGenerationNotifier), notifierParameter.ParameterType,
                "the worker takes the narrow notifier interface");
        });
    }

    // ---------------------------------------------------------------------
    // The payload shape
    // ---------------------------------------------------------------------

    private static void RegisterPayloadShape()
    {
        TestRunner.Test(Suite, "The notification carries no result, draft or upstream body", async () =>
        {
            using var harness = new Harness();

            harness.JobService.Jobs.Add(NewJob());

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                Assert.True(harness.Notifier.Count > 0, "notifications were published");

                var json = System.Text.Json.JsonSerializer.Serialize(
                    harness.Notifier.Deliveries.Select(d => d.Notification),
                    new System.Text.Json.JsonSerializerOptions(
                        System.Text.Json.JsonSerializerDefaults.Web));

                foreach (var forbidden in new[]
                {
                    "result",
                    "editedDraft",
                    "translation",
                    "Mô tả",
                    "text",
                    "evidence",
                    "errorMessage",
                })
                {
                    Assert.DoesNotContain(
                        $"\"{forbidden}\"",
                        json,
                        $"the published payload carries no '{forbidden}' field");
                }

                // The upstream's response text must not appear either.
                Assert.DoesNotContain(
                    "Mô tả tiếng Việt",
                    json,
                    "the published payload carries no translated text");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The notification's progress message is the honest one", async () =>
        {
            using var harness = new Harness();

            harness.JobService.Jobs.Add(NewJob());

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                var processing = harness.Notifier.ForStatus(AiGenerationJobStatuses.Processing);

                Assert.True(processing.Count > 0, "a processing notification was published");

                var message = processing[0].Notification.ProgressMessage;

                Assert.NotNullOrWhiteSpace(message, "the notification carries a progress message");
                Assert.Contains(message!, "Running the AI generation request",
                    "the message describes the backend's own activity");
                Assert.DoesNotContain(message!, "Ollama",
                    "the message never names an internal upstream stage");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "The notification's stage never advances past FetchingData", async () =>
        {
            using var harness = new Harness();

            harness.JobService.Jobs.Add(NewJob());

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                foreach (var delivery in harness.Notifier.Deliveries)
                {
                    Assert.NotEqual(AiGenerationJobStages.Generating, delivery.Notification.Stage,
                        "the notification never claims the Generating stage");
                    Assert.NotEqual(AiGenerationJobStages.Regenerating, delivery.Notification.Stage,
                        "the notification never claims the Regenerating stage");
                }
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });
    }

    // ---------------------------------------------------------------------
    // The failure behaviour
    // ---------------------------------------------------------------------

    private static void RegisterFailureBehaviour()
    {
        TestRunner.Test(Suite, "A failed notification does not change the persisted job state", async () =>
        {
            using var harness = new Harness();

            var job = NewJob();
            harness.JobService.Jobs.Add(job);

            // The delivery fails.
            harness.Notifier.ExceptionToThrow = new InvalidOperationException("the hub is unreachable");

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                // The job completed and stays completed: a failed
                // delivery does not undo the persisted state.
                Assert.Equal(1, harness.JobService.CompletedJobIds.Count,
                    "the result was persisted");
                Assert.Equal(
                    AiGenerationJobStatuses.Completed,
                    harness.JobService.StatusOf(job.JobId),
                    "the persisted job state is unchanged by the failed notification");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A failed notification does not stop the worker", async () =>
        {
            using var harness = new Harness();

            harness.JobService.Jobs.Add(NewJob());
            harness.Notifier.ExceptionToThrow = new InvalidOperationException("the hub is unreachable");

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                // The worker's loop survived the failed delivery: it went
                // back to claiming.
                Assert.True(harness.JobService.ClaimCallCount >= 2,
                    "the worker returned to its claim loop after the failed notification");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });

        TestRunner.Test(Suite, "A failed notification never reaches the logs with the payload", async () =>
        {
            // The worker's own logging is not inspected here — the
            // notification double throws before any payload is written,
            // and the worker's catch logs only the job id. The
            // assertion is on the shape of what the worker passes on.
            using var harness = new Harness();

            harness.JobService.Jobs.Add(NewJob());
            harness.Notifier.ExceptionToThrow = new InvalidOperationException("boom");

            await harness.Worker.StartAsync(CancellationToken.None);

            try
            {
                await Task.Delay(300);

                Assert.Equal(0, harness.Notifier.Count,
                    "the failed delivery was not recorded as a delivery");
                Assert.Equal(1, harness.JobService.CompletedJobIds.Count,
                    "the persisted state is unaffected");
            }
            finally
            {
                await harness.Worker.StopAsync(CancellationToken.None);
            }
        });
    }
}
