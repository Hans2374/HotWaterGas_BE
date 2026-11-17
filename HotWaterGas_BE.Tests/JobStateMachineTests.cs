using Services.DTOs;
using Services.Implementations;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Offline tests for the job lifecycle's state machine, asserted purely.
/// </summary>
/// <remarks>
/// <para>
/// <b>No database, no network, no upstream.</b> The state machine is
/// expressed by the SQL statements the job service issues, so the
/// machine is asserted by reading those statements and extracting their
/// source status, their target status and the side effects they write.
/// The assertions are therefore about the <i>rules</i>, not about a
/// particular row's fate.
/// </para>
/// <para>
/// <b>Why this file exists.</b> The individual rules were already
/// asserted piecemeal by the S1 persistence suite, the S4 lifecycle suite
/// and the S7 cleanup suite. What was missing was the <i>table</i> —
/// the complete set of legal transitions, the complete set of illegal
/// ones, and the rule that a terminal state never reactivates.
/// </para>
/// <para>
/// <b>The PostgreSQL-specific half of the machine lives in the
/// integration suite.</b> That a rejected transition affects zero rows,
/// and that a filtered unique index refuses a second active job, are
/// properties of a live PostgreSQL server. This file asserts the
/// <i>predicate</i> that produces those outcomes.
/// </para>
/// </remarks>
public static class JobStateMachineTests
{
    private const string Suite = "AI generation job state machine (S8)";

    /// <summary>
    /// One transition of the state machine, extracted from a statement.
    /// </summary>
    private sealed class Transition
    {
        public required string Name { get; init; }

        public required string Sql { get; init; }

        /// <summary>The status the transition requires the row to hold.</summary>
        public required string SourceStatus { get; init; }

        /// <summary>The status the transition writes.</summary>
        public required string TargetStatus { get; init; }

        /// <summary>Whether the transition writes the retention deadline.</summary>
        public bool WritesExpiresAt { get; init; }

        /// <summary>Whether the transition writes a retry schedule.</summary>
        public bool WritesNextAttemptAt { get; init; }

        /// <summary>Whether the transition clears the retry schedule.</summary>
        public bool ClearsNextAttemptAt { get; init; }

        /// <summary>Whether the transition writes the first-processing start.</summary>
        public bool WritesStartedAt { get; init; }
    }

    /// <summary>
    /// The complete transition table, extracted from the service's own
    /// statements.
    /// </summary>
    private static readonly IReadOnlyList<Transition> Transitions = new[]
    {
        new Transition
        {
            Name = "the claim",
            Sql = AiGenerationJobSql.ClaimUpdate,
            SourceStatus = AiGenerationJobStatuses.Queued,
            TargetStatus = AiGenerationJobStatuses.Processing,
            ClearsNextAttemptAt = true,
            WritesStartedAt = true,
        },
        new Transition
        {
            Name = "the retry scheduling",
            Sql = AiGenerationJobSql.ScheduleRetry,
            SourceStatus = AiGenerationJobStatuses.Processing,
            TargetStatus = AiGenerationJobStatuses.Queued,
            WritesNextAttemptAt = true,
        },
        new Transition
        {
            Name = "the completion",
            Sql = AiGenerationJobSql.Complete,
            SourceStatus = AiGenerationJobStatuses.Processing,
            TargetStatus = AiGenerationJobStatuses.Completed,
            WritesExpiresAt = true,
        },
        new Transition
        {
            Name = "the permanent failure",
            Sql = AiGenerationJobSql.Fail,
            SourceStatus = AiGenerationJobStatuses.Processing,
            TargetStatus = AiGenerationJobStatuses.Failed,
            WritesExpiresAt = true,
        },
        new Transition
        {
            Name = "the cancellation acknowledgement",
            Sql = AiGenerationJobSql.AcknowledgeCancellation,
            SourceStatus = AiGenerationJobStatuses.Processing,
            TargetStatus = AiGenerationJobStatuses.Cancelled,
            WritesExpiresAt = true,
        },
        new Transition
        {
            Name = "the queued cancellation",
            Sql = AiGenerationJobSql.CancelQueued,
            SourceStatus = AiGenerationJobStatuses.Queued,
            TargetStatus = AiGenerationJobStatuses.Cancelled,
            WritesExpiresAt = true,
            ClearsNextAttemptAt = true,
        },
        new Transition
        {
            Name = "the startup reconciliation",
            Sql = AiGenerationJobSql.ReconcileInterrupted,
            SourceStatus = AiGenerationJobStatuses.Processing,
            TargetStatus = AiGenerationJobStatuses.Failed,
            WritesExpiresAt = true,
        },
    };

    public static void Register()
    {
        RegisterLegalTransitions();
        RegisterIllegalTransitions();
        RegisterSideEffects();
    }

    // ---------------------------------------------------------------------
    // The legal transitions
    // ---------------------------------------------------------------------

    private static void RegisterLegalTransitions()
    {
        TestRunner.Test(Suite, "The transition table holds exactly the seven approved transitions", () =>
        {
            Assert.Equal(7, Transitions.Count, "the number of transitions");

            var pairs = Transitions
                .Select(t => $"{t.SourceStatus}->{t.TargetStatus}")
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();

            var expected = new[]
            {
                "Processing->Cancelled",
                "Processing->Completed",
                "Processing->Failed",
                "Processing->Failed",
                "Processing->Queued",
                "Queued->Cancelled",
                "Queued->Processing",
            }
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();

            Assert.Equal(
                string.Join(", ", expected),
                string.Join(", ", pairs),
                "the transition table");
        });

        TestRunner.Test(Suite, "Every legal transition writes a status the database accepts", () =>
        {
            foreach (var transition in Transitions)
            {
                Assert.True(
                    AiGenerationJobStatuses.IsActive(transition.SourceStatus)
                    || AiGenerationJobStatuses.IsTerminal(transition.SourceStatus),
                    $"{transition.Name} has a source status in the closed vocabulary");

                Assert.True(
                    AiGenerationJobStatuses.IsActive(transition.TargetStatus)
                    || AiGenerationJobStatuses.IsTerminal(transition.TargetStatus),
                    $"{transition.Name} has a target status in the closed vocabulary");
            }
        });

        TestRunner.Test(Suite, "Every transition's source status is asserted in its own statement", () =>
        {
            // The source status is what makes a transition conditional: a
            // row that does not hold it is left alone. Without the
            // predicate, an illegal transition would succeed.
            foreach (var transition in Transitions)
            {
                var expected = transition.Name == "the startup reconciliation"
                    ? $"WHERE \"Status\" = '{transition.SourceStatus}'"
                    : $"AND \"Status\" = '{transition.SourceStatus}'";

                Assert.Contains(
                    transition.Sql,
                    expected,
                    $"{transition.Name} requires the source status");
            }
        });

        TestRunner.Test(Suite, "Every transition's target status is asserted in its own statement", () =>
        {
            foreach (var transition in Transitions)
            {
                Assert.Contains(
                    transition.Sql,
                    $"\"Status\" = '{transition.TargetStatus}'",
                    $"{transition.Name} writes the target status");
            }
        });

        TestRunner.Test(Suite, "The claim's selection admits only the queued jobs", () =>
        {
            // The claim's SELECT is the eligibility half of the claim's
            // transition: it must see a queued job and nothing else.
            Assert.Contains(
                AiGenerationJobSql.ClaimSelect,
                "\"Status\" = 'Queued'",
                "only a queued job is selectable");

            Assert.DoesNotContain(
                AiGenerationJobSql.ClaimSelect,
                "'Processing'",
                "a processing job is never selectable");

            Assert.DoesNotContain(
                AiGenerationJobSql.ClaimSelect,
                "'Completed'",
                "a completed job is never selectable");

            Assert.DoesNotContain(
                AiGenerationJobSql.ClaimSelect,
                "'Failed'",
                "a failed job is never selectable");

            Assert.DoesNotContain(
                AiGenerationJobSql.ClaimSelect,
                "'Cancelled'",
                "a cancelled job is never selectable");
        });
    }

    // ---------------------------------------------------------------------
    // The illegal transitions
    // ---------------------------------------------------------------------

    private static void RegisterIllegalTransitions()
    {
        TestRunner.Test(Suite, "A terminal job can never be reactivated", () =>
        {
            // The core rule. No transition's source status may be a
            // terminal status, so no statement can move a completed, a
            // failed or a cancelled job back into the queue.
            foreach (var transition in Transitions)
            {
                Assert.False(
                    AiGenerationJobStatuses.IsTerminal(transition.SourceStatus),
                    $"{transition.Name} does not accept a terminal job as its source");

                Assert.True(
                    AiGenerationJobStatuses.IsActive(transition.SourceStatus),
                    $"{transition.Name}'s source status is active");
            }
        });

        TestRunner.Test(Suite, "A queued job can only become processing or cancelled", () =>
        {
            var fromQueued = Transitions
                .Where(t => t.SourceStatus == AiGenerationJobStatuses.Queued)
                .Select(t => t.TargetStatus)
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList();

            Assert.Equal(
                "Cancelled, Processing",
                string.Join(", ", fromQueued),
                "the queued job's outgoing transitions");
        });

        TestRunner.Test(Suite, "A processing job can only become completed, failed, cancelled or queued", () =>
        {
            var fromProcessing = Transitions
                .Where(t => t.SourceStatus == AiGenerationJobStatuses.Processing)
                .Select(t => t.TargetStatus)
                .Distinct()
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList();

            Assert.Equal(
                "Cancelled, Completed, Failed, Queued",
                string.Join(", ", fromProcessing),
                "the processing job's outgoing transitions");
        });

        TestRunner.Test(Suite, "A queued job is never completed or failed directly", () =>
        {
            // The result of a queued job cannot exist: the generation never
            // ran. Only the claim may move a queued job forward.
            foreach (var transition in Transitions.Where(
                t => t.SourceStatus == AiGenerationJobStatuses.Queued))
            {
                Assert.NotEqual(
                    AiGenerationJobStatuses.Completed,
                    transition.TargetStatus,
                    "a queued job is never completed directly");
                Assert.NotEqual(
                    AiGenerationJobStatuses.Failed,
                    transition.TargetStatus,
                    "a queued job is never failed directly");
            }
        });

        TestRunner.Test(Suite, "No transition writes a status to itself", () =>
        {
            foreach (var transition in Transitions)
            {
                Assert.NotEqual(
                    transition.SourceStatus,
                    transition.TargetStatus,
                    $"{transition.Name} is not a self-transition");
            }
        });

        TestRunner.Test(Suite, "The claim refuses a job that is no longer queued", () =>
        {
            // The claim's update is conditional on the row still being
            // queued. A job that was claimed, cancelled or deleted
            // between the selection and the update is left alone.
            Assert.Contains(
                AiGenerationJobSql.ClaimUpdate,
                "AND \"Status\" = 'Queued'",
                "the claim's update is conditional on the queued status");

            Assert.Contains(
                AiGenerationJobSql.ClaimUpdate,
                "AND \"CancelRequested\" = false",
                "the claim's update is conditional on the cancellation flag");
        });

        TestRunner.Test(Suite, "The completion and the failure refuse a job that is no longer processing", () =>
        {
            foreach (var transition in Transitions.Where(
                t => t.TargetStatus is AiGenerationJobStatuses.Completed or AiGenerationJobStatuses.Failed))
            {
                // The reconciliation is a bulk statement: it predicates on
                // the status alone, with no per-row identifier. The
                // single-row statements additionally name the job.
                if (transition.Name == "the startup reconciliation")
                {
                    Assert.Contains(
                        transition.Sql,
                        "WHERE \"Status\" = 'Processing';",
                        "the reconciliation is conditional on the processing status");

                    continue;
                }

                Assert.Contains(
                    transition.Sql,
                    "AND \"Status\" = 'Processing'",
                    $"{transition.Name} is conditional on the processing status");
            }
        });
    }

    // ---------------------------------------------------------------------
    // The side effects
    // ---------------------------------------------------------------------

    private static void RegisterSideEffects()
    {
        TestRunner.Test(Suite, "The deadline is written only by a transition into a terminal status", () =>
        {
            foreach (var transition in Transitions)
            {
                var writesExpiry = transition.Sql.Contains(
                    "\"ExpiresAt\" = now() + @p_retention", StringComparison.Ordinal);

                Assert.Equal(
                    transition.WritesExpiresAt,
                    writesExpiry,
                    $"{transition.Name}'s deadline write matches the table");

                Assert.Equal(
                    AiGenerationJobStatuses.IsTerminal(transition.TargetStatus),
                    transition.WritesExpiresAt,
                    $"{transition.Name} writes a deadline exactly when it reaches a terminal status");
            }
        });

        TestRunner.Test(Suite, "StartedAt is written only by the claim, and only on the first processing start", () =>
        {
            var writesStartedAt = Transitions
                .Where(t => t.Sql.Contains("\"StartedAt\" = COALESCE(\"StartedAt\", now())", StringComparison.Ordinal))
                .Select(t => t.Name)
                .ToList();

            Assert.Equal(
                "the claim",
                string.Join(", ", writesStartedAt),
                "the claim is the only transition that writes StartedAt");

            Assert.Contains(
                AiGenerationJobSql.ClaimUpdate,
                "\"StartedAt\" = COALESCE(\"StartedAt\", now())",
                "the claim sets StartedAt on the first processing start only");

            // A retry re-claim must not move StartedAt: the original
            // value survives.
            Assert.DoesNotContain(
                AiGenerationJobSql.ScheduleRetry,
                "\"StartedAt\"",
                "the retry scheduling never touches StartedAt");
        });

        TestRunner.Test(Suite, "The retry schedule is written by the retry and cleared by the claim and the cancellation", () =>
        {
            var writers = Transitions
                .Where(t => t.Sql.Contains("\"NextAttemptAt\" = @p_next_attempt_at", StringComparison.Ordinal))
                .Select(t => t.Name)
                .ToList();

            Assert.Equal(
                "the retry scheduling",
                string.Join(", ", writers),
                "the retry scheduling is the only transition that writes a schedule");

            var clearers = Transitions
                .Where(t => t.Sql.Contains("\"NextAttemptAt\" = NULL", StringComparison.Ordinal))
                .Select(t => t.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();

            Assert.Equal(
                "the claim, the queued cancellation",
                string.Join(", ", clearers),
                "the claim and the queued cancellation clear the schedule");
        });

        TestRunner.Test(Suite, "A delayed retry keeps its schedule across a re-claim's predecessor", () =>
        {
            // The retry scheduling writes the schedule; the claim clears
            // it. Between the two, the job is delayed. The claim's
            // SELECT admits it only once the delay has elapsed, so a
            // delayed job is invisible to the claim rather than being
            // claimed early.
            Assert.Contains(
                AiGenerationJobSql.ClaimSelect,
                "(\"NextAttemptAt\" IS NULL OR \"NextAttemptAt\" <= now())",
                "the claim admits a delayed job only once its delay has elapsed");

            Assert.Contains(
                AiGenerationJobSql.ClaimUpdate,
                "\"NextAttemptAt\" = NULL",
                "the claim clears the schedule it has just satisfied");
        });

        TestRunner.Test(Suite, "The stage is written only as FetchingData", () =>
        {
            foreach (var transition in Transitions)
            {
                Assert.DoesNotContain(
                    transition.Sql,
                    "'Generating'",
                    $"{transition.Name} never writes the Generating stage");

                Assert.DoesNotContain(
                    transition.Sql,
                    "'Regenerating'",
                    $"{transition.Name} never writes the Regenerating stage");
            }

            Assert.Contains(
                AiGenerationJobSql.ClaimUpdate,
                "\"Stage\" = 'FetchingData'",
                "the claim sets the FetchingData stage");

            Assert.Contains(
                AiGenerationJobSql.ClaimUpdate,
                "\"Stage\" = 'FetchingData'",
                "a retry re-claim sets the FetchingData stage again");

            // A terminal transition keeps the LAST stage; it does not
            // advance it.
            Assert.DoesNotContain(
                AiGenerationJobSql.Complete,
                "\"Stage\" = '",
                "the completion keeps the last stage rather than advancing it");
        });

        TestRunner.Test(Suite, "The retry attempt cap is expressed by the worker's classification, not by the rows", () =>
        {
            // The attempt cap is a worker policy: the worker compares the
            // claim's attempt count against the effective maximum and
            // chooses between a backoff and a terminal failure. The rows
            // themselves carry no cap, and the retry scheduling statement
            // does not enforce one — so the cap must live in the worker.
            var workerSource = ReadWorkerSource();

            Assert.Contains(
                workerSource,
                "EffectiveMaxAttempts",
                "the worker consults the effective attempt maximum");

            Assert.Contains(
                workerSource,
                "attemptsRemain",
                "the worker decides whether the attempts remain");
        });
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    /// <summary>
    /// Reads the worker's source, so the suite can assert where a rule
    /// lives.
    /// </summary>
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
}
