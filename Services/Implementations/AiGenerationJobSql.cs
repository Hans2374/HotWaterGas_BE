namespace Services.Implementations;

/// <summary>
/// The exact SQL the job service issues for the worker's two
/// multi-statement operations: the atomic FIFO claim and the startup
/// reconciliation.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why the SQL lives here.</b> The claim and the reconciliation are
/// specified statement-by-statement, including the <i>order</i> of the
/// clauses. PostgreSQL's <c>SELECT</c> grammar places the locking clause
/// <b>last</b>, after <c>LIMIT</c>:
/// </para>
/// <code>
/// [ ORDER BY ... ] [ LIMIT ... ] [ OFFSET ... ] [ FETCH ... ]
/// [ FOR { UPDATE | ... } [ OF ... ] [ NOWAIT | SKIP LOCKED ] [...] ]
/// </code>
/// <para>
/// Writing <c>FOR UPDATE SKIP LOCKED LIMIT 1</c> therefore does not
/// merely look wrong — it does not parse. The constants below are the
/// literal, reviewed text, so the ordering cannot drift and the offline
/// suite can assert it.
/// </para>
/// <para>
/// <b>What the claim guarantees, and what it does not.</b>
/// <c>FOR UPDATE SKIP LOCKED</c> guarantees that two concurrent
/// claimants never claim the <i>same</i> row: the loser's select skips
/// the locked row. It does <b>not</b> prevent two claimants from
/// claiming two <i>different</i> rows and running them concurrently. The
/// "one global generation at a time" invariant is provided by the
/// single-backend-instance deployment constraint, not by this statement.
/// </para>
/// </remarks>
public static class AiGenerationJobSql
{
    /// <summary>
    /// The FIFO head selection. Runs inside the claim transaction.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The eligibility predicate is the whole of the retry-eligibility
    /// rule: a job whose backoff has not elapsed is <b>invisible</b> to
    /// this query — it is neither selected nor locked, and it therefore
    /// does not delay the selection of a later job.
    /// </para>
    /// <para>
    /// <c>now()</c> is the <b>transaction</b> start time, which is the
    /// correct comparison for a transaction-scoped predicate: the whole
    /// claim sees one consistent timestamp.
    /// </para>
    /// <para>
    /// The ordering is <c>"CreatedAt" ASC, "Id" ASC</c>. The
    /// <c>Id</c> tie-breaker is deterministic but <b>not time-ordered</b>
    /// — <c>Guid.NewGuid()</c> is not monotonic — so it only breaks
    /// ties arbitrarily but consistently.
    /// </para>
    /// </remarks>
    public const string ClaimSelect = """
        SELECT "Id"
        FROM "AiGenerationJobs"
        WHERE "Status" = 'Queued'
          AND "CancelRequested" = false
          AND ("NextAttemptAt" IS NULL OR "NextAttemptAt" <= now())
        ORDER BY "CreatedAt" ASC, "Id" ASC
        LIMIT 1
        FOR UPDATE SKIP LOCKED;
        """;

    /// <summary>
    /// The conditional claim update. Runs inside the same transaction as
    /// <see cref="ClaimSelect"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The <c>WHERE "Status" = 'Queued' AND "CancelRequested" = false</c>
    /// predicate makes the update conditional: it affects one row only if
    /// the job is still claimable, so a job cancelled between the select
    /// and the update yields zero rows and the worker abandons it.
    /// </para>
    /// <para>
    /// <c>COALESCE("StartedAt", now())</c> sets <c>StartedAt</c> on the
    /// <b>first</b> processing start only; a retry re-claim leaves the
    /// original value intact. The attempt increment and the
    /// <c>NextAttemptAt</c> reset are part of the same atomic write as the
    /// status change, so the attempt bookkeeping and the status can never
    /// disagree.
    /// </para>
    /// <para>
    /// The stage is set to <c>FetchingData</c> — never
    /// <c>Generating</c> and never <c>Regenerating</c>. A retry re-claim
    /// resets the stage to <c>FetchingData</c> for the same reason: a
    /// transient-failure retry recovers the same attempt, it is not a
    /// second generation pass over the same job.
    /// </para>
    /// </remarks>
    public const string ClaimUpdate = """
        UPDATE "AiGenerationJobs"
        SET "Status" = 'Processing',
            "Stage" = 'FetchingData',
            "StartedAt" = COALESCE("StartedAt", now()),
            "AttemptCount" = "AttemptCount" + 1,
            "NextAttemptAt" = NULL,
            "UpdatedAt" = now()
        WHERE "Id" = @p_id
          AND "Status" = 'Queued'
          AND "CancelRequested" = false;
        """;

    /// <summary>
    /// The startup reconciliation. One statement, one predicate.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The predicate is <c>"Status" = 'Processing'</c> only. A
    /// <c>Queued</c> job — including a job waiting for a retry — is not
    /// touched, so its <c>NextAttemptAt</c> survives the restart and it
    /// remains claimable.
    /// </para>
    /// <para>
    /// The stage is deliberately <b>not</b> written: a terminal job
    /// retains its last stage.
    /// </para>
    /// <para>
    /// <b>This statement is only safe under the single-backend-instance
    /// constraint.</b> The predicate has no instance discriminator: it
    /// assumes that any <c>Processing</c> row found at startup belongs to
    /// an interrupted job of this deployment. With two instances, one
    /// instance's startup would falsely fail the other instance's live
    /// job.
    /// </para>
    /// </remarks>
    public const string ReconcileInterrupted = """
        UPDATE "AiGenerationJobs"
        SET "Status" = 'Failed',
            "ErrorCode" = 'interrupted_by_restart',
            "ErrorMessage" = @p_error_message,
            "CompletedAt" = now(),
            "UpdatedAt" = now(),
            "ExpiresAt" = now() + @p_retention
        WHERE "Status" = 'Processing';
        """;

    /// <summary>
    /// The stable, sanitised message an interrupted job carries.
    /// </summary>
    /// <remarks>
    /// It carries no hostname, no port, no token, no upstream body and no
    /// exception text.
    /// </remarks>
    public const string InterruptedByRestartMessage =
        "The generation was interrupted by a backend restart and was not resumed.";

    // ---------------------------------------------------------------------
    // The terminal transitions (S7 — the expiry assignment)
    // ---------------------------------------------------------------------

    /// <summary>
    /// The successful completion. Writes the retention deadline.
    /// </summary>
    /// <remarks>
    /// The deadline is <c>now() + @p_retention</c>, computed by the
    /// database from the instant of the transition. The write is
    /// conditional on the job still being <c>Processing</c>, so a job
    /// that was cancelled or deleted while the upstream call was in
    /// flight is never completed and never receives a deadline.
    /// <para>
    /// The <c>"CancelRequested" = false</c> predicate closes the
    /// <b>last</b> race in the cancellation lifecycle. The worker
    /// re-reads the job before it writes, and it discards the result
    /// when the durable cancellation flag is already set — but that
    /// re-read and the write are two separate statements, so a
    /// cancellation that arrives between them would otherwise let a
    /// <b>cancelled</b> job be written as <c>Completed</c>.
    /// </para>
    /// <para>
    /// The predicate closes that window at the storage layer, where it
    /// is atomic. A refused completion affects zero rows, and the
    /// worker's existing "refused write" resolution then acknowledges
    /// the cancellation instead — so the job still reaches its terminal
    /// state, and it reaches it as <c>Cancelled</c> rather than as
    /// <c>Completed</c>.
    /// </para>
    /// </remarks>
    public const string Complete = """
        UPDATE "AiGenerationJobs"
        SET "Status" = 'Completed',
            "Result" = @p_result,
            "Stage" = @p_stage,
            "CompletedAt" = now(),
            "UpdatedAt" = now(),
            "ExpiresAt" = now() + @p_retention
        WHERE "Id" = @p_id
          AND "Status" = 'Processing'
          AND "CancelRequested" = false;
        """;

    /// <summary>
    /// The permanent failure. Writes the retention deadline.
    /// </summary>
    /// <remarks>
    /// As with the completion, the deadline is written by the same
    /// statement that makes the job terminal, so a job can never be
    /// terminal without a deadline.
    /// <para>
    /// The <c>"CancelRequested" = false</c> predicate is the same
    /// storage-layer race guard the completion carries. A failure that
    /// races a cancellation must not overwrite the cancellation's
    /// meaning: the job was cancelled, and it must be reported as
    /// cancelled. A refused failure affects zero rows, and the
    /// worker's refused-write resolution acknowledges the
    /// cancellation instead.
    /// </para>
    /// </remarks>
    public const string Fail = """
        UPDATE "AiGenerationJobs"
        SET "Status" = 'Failed',
            "ErrorCode" = @p_error_code,
            "ErrorMessage" = @p_error_message,
            "Stage" = @p_stage,
            "CompletedAt" = now(),
            "UpdatedAt" = now(),
            "ExpiresAt" = now() + @p_retention
        WHERE "Id" = @p_id
          AND "Status" = 'Processing'
          AND "CancelRequested" = false;
        """;

    /// <summary>
    /// The cancellation acknowledgement for a processing job. Writes the
    /// retention deadline.
    /// </summary>
    /// <remarks>
    /// This statement is issued by the worker only once the outstanding
    /// upstream request has genuinely returned. It is the moment the job
    /// actually becomes terminal, so it is the moment the retention
    /// window starts.
    /// </remarks>
    public const string AcknowledgeCancellation = """
        UPDATE "AiGenerationJobs"
        SET "Status" = 'Cancelled',
            "CompletedAt" = now(),
            "UpdatedAt" = now(),
            "ExpiresAt" = now() + @p_retention
        WHERE "Id" = @p_id
          AND "Status" = 'Processing';
        """;

    /// <summary>
    /// The immediate cancellation of a queued job. Writes the retention
    /// deadline.
    /// </summary>
    /// <remarks>
    /// The <c>NextAttemptAt</c> reset is part of the same statement as
    /// the status change, so a cancelled job carries no retry schedule
    /// and cannot be mistaken for a job that is still waiting for one.
    /// </remarks>
    public const string CancelQueued = """
        UPDATE "AiGenerationJobs"
        SET "Status" = 'Cancelled',
            "NextAttemptAt" = NULL,
            "CompletedAt" = now(),
            "UpdatedAt" = now(),
            "ExpiresAt" = now() + @p_retention
        WHERE "Id" = @p_id
          AND "UserId" = @p_owner
          AND "Status" = 'Queued';
        """;

    /// <summary>
    /// The retry scheduling. Writes <b>no</b> retention deadline.
    /// </summary>
    /// <remarks>
    /// A job waiting for a scheduled retry is <b>active</b>, not
    /// terminal: it still occupies its Admin's one-active-job slot, it
    /// still appears in the active endpoint, and the retention sweep must
    /// not touch it. Writing <c>ExpiresAt</c> here would let the cleanup
    /// service delete an active job — which is exactly why the sweep's
    /// predicate also requires <c>NextAttemptAt IS NULL</c>.
    /// <para>
    /// The <c>"CancelRequested" = false</c> predicate is the same
    /// storage-layer race guard the completion and the failure carry. A
    /// retry that races a cancellation must not put the job back into
    /// the claimable queue: the job was cancelled, and re-queueing it
    /// would make a cancelled job start generating again. A refused
    /// retry affects zero rows, and the worker's refused-write
    /// resolution acknowledges the cancellation instead.
    /// </para>
    /// </remarks>
    public const string ScheduleRetry = """
        UPDATE "AiGenerationJobs"
        SET "Status" = 'Queued',
            "NextAttemptAt" = @p_next_attempt_at,
            "ErrorCode" = @p_error_code,
            "ErrorMessage" = @p_error_message,
            "Stage" = @p_stage,
            "UpdatedAt" = now()
        WHERE "Id" = @p_id
          AND "Status" = 'Processing'
          AND "CancelRequested" = false;
        """;

    // ---------------------------------------------------------------------
    // The permanent draft discard
    // ---------------------------------------------------------------------

    /// <summary>
    /// The permanent discard of a job's persisted draft.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>What it clears.</b> Both <c>"Result"</c> (the generated
    /// translation payload) and <c>"EditedDraft"</c> (the Admin's edited
    /// text) are cleared. <b>Both are necessary.</b> The frontend restores
    /// a <c>Completed</c> job on page load, and it derives the working
    /// copy from the <c>EditedDraft</c> when one exists and from the
    /// generated <c>Result</c> otherwise. Clearing only the draft would
    /// therefore let the discarded translation reappear on the next
    /// refresh.
    /// </para>
    /// <para>
    /// <b>What it preserves.</b> The row itself, its identifier, its
    /// owner, its status, its stage, its attempt count, its creation,
    /// start, completion and retention timestamps, its error code and
    /// message, and its <c>ReplacementJobId</c> link are all left
    /// untouched. The historical job record stays readable and stays
    /// linked to its successor. Only the <i>content</i> is discarded.
    /// </para>
    /// <para>
    /// <b>Its eligibility predicate.</b> The job must belong to the
    /// calling owner and must be <c>Completed</c> — the same eligibility
    /// rule the draft save uses, so a job that cannot accept a draft
    /// cannot have one discarded either. An active job is never touched:
    /// its <c>Result</c> is written by the completion transition, and a
    /// discard racing a completion must not remove the result the worker
    /// just wrote. The predicate is re-asserted here, at the storage
    /// layer, so a concurrent state change makes the statement affect
    /// zero rows and the row survives.
    /// </para>
    /// <para>
    /// <b>Its idempotency.</b> A repeated discard is a no-op: the second
    /// call clears an already-empty pair of columns and still succeeds.
    /// </para>
    /// </remarks>
    public const string DiscardDraft = """
        UPDATE "AiGenerationJobs"
        SET "Result" = NULL,
            "EditedDraft" = NULL,
            "UpdatedAt" = now()
        WHERE "Id" = @p_id
          AND "UserId" = @p_owner
          AND "Status" = 'Completed';
        """;

    // ---------------------------------------------------------------------
    // The retention sweep (S7)
    // ---------------------------------------------------------------------

    /// <summary>
    /// The retention sweep's <b>conditional delete</b> — safety boundary 3.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The predicate is asserted <b>again</b>, here, at the storage layer.
    /// This is what makes the sweep safe under a concurrent state change:
    /// if the row's status, its expiry or its retry schedule changed
    /// between the candidate selection and this statement, the
    /// <c>WHERE</c> clause no longer matches and the statement affects
    /// <b>zero</b> rows. The row survives.
    /// </para>
    /// <para>
    /// Every clause of the eligibility predicate is repeated here, so the
    /// statement is safe on its own:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <c>"Status" IN ('Completed','Failed','Cancelled')</c> — a
    /// <c>Queued</c> or <c>Processing</c> job is excluded by the status
    /// list itself.
    /// </description></item>
    /// <item><description>
    /// <c>"ExpiresAt" IS NOT NULL AND "ExpiresAt" &lt;= @p_now_utc</c> —
    /// the deadline must exist and must have passed.
    /// </description></item>
    /// <item><description>
    /// <c>"NextAttemptAt" IS NULL</c> — a job that is still waiting for a
    /// scheduled retry is excluded, even if a stale <c>ExpiresAt</c>
    /// somehow survived on it.
    /// </description></item>
    /// </list>
    /// <para>
    /// The statement is a single-row delete, so the sweep deletes only the
    /// rows it explicitly named and re-asserted.
    /// </para>
    /// <para>
    /// <b>The candidate selection — safety boundary 1 — is expressed as a
    /// LINQ query</b> in the service, not as a literal statement here,
    /// because it is a <i>read</i>: the codebase expresses every read
    /// through the provider's query pipeline and every write through
    /// literal SQL. The generated SQL of that query is asserted offline
    /// by the S7 test suite, so the predicate cannot drift silently.
    /// </para>
    /// </remarks>
    public const string CleanupDeleteOne = """
        DELETE FROM "AiGenerationJobs"
        WHERE "Id" = @p_id
          AND "Status" IN ('Completed','Failed','Cancelled')
          AND "ExpiresAt" IS NOT NULL
          AND "ExpiresAt" <= @p_now_utc
          AND "NextAttemptAt" IS NULL;
        """;
}
