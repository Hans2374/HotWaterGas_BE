using System.ComponentModel.DataAnnotations;

namespace Services.DTOs;

/// <summary>
/// The literal status values an AI generation job can hold.
/// </summary>
/// <remarks>
/// <para>
/// Plain strings rather than C# enums, matching <see cref="AiStatuses"/>:
/// a consumer that binds an unknown value to an enum either throws or
/// silently maps to a default, and both would turn a forward-compatible
/// extension into a data-loss bug.
/// </para>
/// <para>
/// The vocabulary is closed by the database's
/// <c>CHK_AiGenerationJobs_Status_Valid</c> constraint.
/// </para>
/// </remarks>
public static class AiGenerationJobStatuses
{
    /// <summary>Created but not yet claimed by the worker.</summary>
    public const string Queued = "Queued";

    /// <summary>Claimed by the worker; the upstream request is in flight.</summary>
    public const string Processing = "Processing";

    /// <summary>The generation succeeded and the result is persisted.</summary>
    public const string Completed = "Completed";

    /// <summary>The generation failed permanently.</summary>
    public const string Failed = "Failed";

    /// <summary>The job was cancelled.</summary>
    public const string Cancelled = "Cancelled";

    /// <summary>
    /// The statuses that mean the job occupies its Admin's one-active-job
    /// slot.
    /// </summary>
    public static readonly IReadOnlyList<string> Active = new[] { Queued, Processing };

    /// <summary>
    /// The statuses that mean the job has reached a terminal state and can
    /// no longer change.
    /// </summary>
    public static readonly IReadOnlyList<string> Terminal = new[] { Completed, Failed, Cancelled };

    /// <summary>
    /// Whether the given status is one of the two active statuses.
    /// </summary>
    public static bool IsActive(string? status) =>
        string.Equals(status, Queued, StringComparison.Ordinal) ||
        string.Equals(status, Processing, StringComparison.Ordinal);

    /// <summary>
    /// Whether the given status is one of the three terminal statuses.
    /// </summary>
    public static bool IsTerminal(string? status) =>
        string.Equals(status, Completed, StringComparison.Ordinal) ||
        string.Equals(status, Failed, StringComparison.Ordinal) ||
        string.Equals(status, Cancelled, StringComparison.Ordinal);
}

/// <summary>
/// The literal stage values an AI generation job can report.
/// </summary>
/// <remarks>
/// The vocabulary is closed by the database's
/// <c>CHK_AiGenerationJobs_Stage_Valid</c> constraint. In Phase 1 the
/// worker never advances past <see cref="FetchingData"/>: the stage
/// describes the backend's own activity, and the backend holds the whole
/// upstream request in that one stage.
/// </remarks>
public static class AiGenerationJobStages
{
    /// <summary>The upstream request is in flight.</summary>
    public const string FetchingData = "FetchingData";

    /// <summary>Reserved for a later phase. No Phase 1 code path writes it.</summary>
    public const string Generating = "Generating";

    /// <summary>Reserved for a later phase. No Phase 1 code path writes it.</summary>
    public const string Regenerating = "Regenerating";
}

/// <summary>
/// The literal operation types an AI generation job can perform.
/// </summary>
/// <remarks>
/// The vocabulary is closed by the database's
/// <c>CHK_AiGenerationJobs_Operation_Valid</c> constraint.
/// </remarks>
public static class AiGenerationJobOperationTypes
{
    /// <summary>Generate a description for a product that does not exist yet.</summary>
    public const string Create = "Create";

    /// <summary>Regenerate the description of an existing product.</summary>
    public const string Edit = "Edit";
}

/// <summary>
/// The stable, safe, machine-readable error codes a job can carry.
/// </summary>
/// <remarks>
/// <para>
/// This is a job-specific vocabulary, deliberately distinct from HTTP
/// status codes, because a job has no HTTP response to carry a status.
/// </para>
/// <para>
/// A code never leaks a hostname, a port, a token, an upstream body or
/// exception text.
/// </para>
/// </remarks>
public static class AiGenerationJobErrorCodes
{
    /// <summary>The upstream service could not be reached.</summary>
    public const string UpstreamUnreachable = "upstream_unreachable";

    /// <summary>The upstream service did not answer in time.</summary>
    public const string UpstreamTimeout = "upstream_timeout";

    /// <summary>The upstream service rate-limited the request.</summary>
    public const string UpstreamRateLimited = "upstream_rate_limited";

    /// <summary>The upstream service is temporarily unavailable.</summary>
    public const string UpstreamUnavailable = "upstream_unavailable";

    /// <summary>The upstream service is not configured.</summary>
    public const string UpstreamNotConfigured = "upstream_not_configured";

    /// <summary>The upstream service returned a response the contract does not allow.</summary>
    public const string UpstreamInvalidResponse = "upstream_invalid_response";

    /// <summary>The job request was invalid.</summary>
    public const string InvalidRequest = "invalid_request";

    /// <summary>The Steam App ID does not resolve to a game.</summary>
    public const string SteamNotFound = "steam_not_found";

    /// <summary>
    /// The Steam app resolves and its identity matches, but it publishes
    /// no description that can be translated.
    /// </summary>
    /// <remarks>
    /// This is a <b>permanent</b> condition. The Steam store answered, the
    /// App ID resolved to a real app and the identity check passed — the
    /// app simply has no description text. Retrying cannot change that,
    /// so the job is never retried and this code is reported instead of
    /// <see cref="UpstreamUnavailable"/>.
    /// </remarks>
    public const string SteamNoDescription = "steam_no_description";

    /// <summary>The Steam title does not match the requested product name.</summary>
    public const string SteamIdentityMismatch = "steam_identity_mismatch";

    /// <summary>The request exceeded the upstream's size limit.</summary>
    public const string RequestTooLarge = "request_too_large";

    /// <summary>The feature was disabled while the job was pending.</summary>
    public const string FeatureDisabled = "feature_disabled";

    /// <summary>The process restarted while the job was in flight.</summary>
    public const string InterruptedByRestart = "interrupted_by_restart";

    /// <summary>The job consumed every attempt it was allowed.</summary>
    public const string MaxAttemptsExhausted = "max_attempts_exhausted";

    /// <summary>
    /// The generation was cancelled before it produced a result.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is <b>not</b> a failure. It is a cancellation, and it is
    /// never retried: retrying would start a generation nobody wants.
    /// </para>
    /// <para>
    /// It exists as its own code so a cancelled job is
    /// distinguishable from a failed one. Sharing the failure's code
    /// would make the two look identical in the job history.
    /// </para>
    /// </remarks>
    public const string GenerationCancelled = "generation_cancelled";
}

/// <summary>
/// The request that creates an AI generation job.
/// </summary>
public class AdminAiCreateGenerationJobRequest
{
    /// <summary>
    /// The product's official name. Required for a <c>Create</c> job.
    /// </summary>
    /// <remarks>
    /// For an <c>Edit</c> job the name is optional on the wire and is
    /// ignored in favour of the product row's current name: the product row
    /// is the authoritative record for an <c>Edit</c>, and the job's
    /// persisted <c>ProductName</c> is copied from it.
    /// </remarks>
    [Required(AllowEmptyStrings = false)]
    [StringLength(AiLimits.MaxProductNameLength, MinimumLength = 1)]
    public string ProductName { get; set; } = string.Empty;

    /// <summary>
    /// The Steam App ID the description is generated for. Required, and
    /// range-checked against the upstream contract's limits.
    /// </summary>
    public int? SteamAppId { get; set; }

    /// <summary>
    /// The operation the job performs: <c>Create</c> or <c>Edit</c>.
    /// </summary>
    public string OperationType { get; set; } = AiGenerationJobOperationTypes.Create;

    /// <summary>
    /// The target product. Required when
    /// <see cref="OperationType"/> is <c>Edit</c>, and rejected when it is
    /// <c>Create</c>.
    /// </summary>
    public Guid? ProductId { get; set; }
}

/// <summary>
/// The request that creates a replacement AI generation job from an
/// eligible terminal job.
/// </summary>
/// <remarks>
/// <para>
/// The body carries the Steam identity the replacement job is generated
/// <b>for</b>. It is optional: a request with no body at all is the
/// legacy behaviour and preserves the replaced job's own identity.
/// </para>
/// <para>
/// <b>The two fields are one atomic identity.</b> The Steam App ID
/// identifies the Steam app and the product name is the title context the
/// upstream service compares that app's title against. A body that carries
/// one without the other is incoherent and is rejected.
/// </para>
/// <para>
/// <b>No validation attribute is placed on this DTO on purpose.</b> The
/// model-binding pipeline cannot know whether an identity is being
/// supplied, so it cannot distinguish <i>absent</i> (legal) from
/// <i>present-but-invalid</i> (illegal). A <c>[StringLength]</c> here
/// would reject an empty name before the service could apply the
/// contract, and would make an absent identity indistinguishable from an
/// invalid one. The service is therefore the single place where the
/// distinction is made.
/// </para>
/// </remarks>
public class AdminAiRetryGenerationJobRequest
{
    /// <summary>
    /// The Steam App ID the replacement job is generated for.
    /// </summary>
    /// <remarks>
    /// <c>null</c> means <b>absent</b> — no identity was supplied. It is
    /// range-checked by the service when it is present.
    /// </remarks>
    public int? SteamAppId { get; set; }

    /// <summary>
    /// The product name the replacement job is generated for.
    /// </summary>
    /// <remarks>
    /// <c>null</c> means <b>absent</b>. An empty or whitespace-only value
    /// means <b>supplied but invalid</b>, and the two are never treated
    /// alike.
    /// </remarks>
    public string? ProductName { get; set; }
}

/// <summary>
/// The request that persists the Admin's edited draft.
/// </summary>
public class AdminAiUpdateGenerationJobDraftRequest
{
    /// <summary>
    /// The full edited draft text. The draft is a single flat text blob,
    /// so the payload is the whole text rather than a diff.
    /// </summary>
    [Required(AllowEmptyStrings = true)]
    public string EditedDraft { get; set; } = string.Empty;
}

/// <summary>
/// The Admin-facing projection of one AI generation job.
/// </summary>
/// <remarks>
/// This is a response shape, not the persistence entity. It never carries
/// the raw <c>Result</c> payload as a JSON string; the translation response
/// is exposed through <see cref="Translation"/> once it has been
/// deserialised.
/// </remarks>
public class AiGenerationJobResponse
{
    /// <summary>The job's identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The operation the job performs: <c>Create</c> or <c>Edit</c>.</summary>
    public string OperationType { get; set; } = string.Empty;

    /// <summary>The Steam App ID the description is generated for.</summary>
    public int SteamAppId { get; set; }

    /// <summary>
    /// The target product, or <c>null</c> for a <c>Create</c> job or after
    /// the product was deleted.
    /// </summary>
    public Guid? ProductId { get; set; }

    /// <summary>The product name of record for the job.</summary>
    public string ProductName { get; set; } = string.Empty;

    /// <summary>The job's current status.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>The last stage reached, or <c>null</c> while queued.</summary>
    public string? Stage { get; set; }

    /// <summary>The human-readable progress detail.</summary>
    public string? ProgressMessage { get; set; }

    /// <summary>The number of attempts started so far.</summary>
    public int AttemptCount { get; set; }

    /// <summary>Whether a cancellation has been requested.</summary>
    public bool CancelRequested { get; set; }

    /// <summary>When the job was created.</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>When processing first began.</summary>
    public DateTime? StartedAt { get; set; }

    /// <summary>When the job was last changed.</summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>When the job reached a terminal state.</summary>
    public DateTime? CompletedAt { get; set; }

    /// <summary>
    /// When a backoff-delayed job becomes eligible again, or <c>null</c> when
    /// the job is immediately eligible.
    /// </summary>
    public DateTime? NextAttemptAt { get; set; }

    /// <summary>The retention deadline for a terminal job.</summary>
    public DateTime? ExpiresAt { get; set; }

    /// <summary>The stable machine-readable error code, if the job failed.</summary>
    public string? ErrorCode { get; set; }

    /// <summary>The safe Admin-facing error message, if the job failed.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>The Admin-edited draft, if one has been persisted.</summary>
    public string? EditedDraft { get; set; }

    /// <summary>
    /// The deserialised generation result, or <c>null</c> when the job has
    /// not completed successfully.
    /// </summary>
    /// <remarks>
    /// The persisted payload is the upstream translation response, stored
    /// as <c>jsonb</c>. It is deserialised here rather than exposed as a
    /// raw string so a client never has to parse JSON itself.
    /// </remarks>
    public AiDescriptionTranslationResponse? Translation { get; set; }

    /// <summary>The job this one replaces, when it was created by a retry.</summary>
    public Guid? ReplacementJobId { get; set; }
}

/// <summary>
/// The response for the "my active and recent jobs" query.
/// </summary>
public class AdminAiGenerationJobListResponse
{
    /// <summary>The Admin's active job, if there is one.</summary>
    public AiGenerationJobResponse? ActiveJob { get; set; }

    /// <summary>The Admin's most recent jobs, newest first.</summary>
    public List<AiGenerationJobResponse> Jobs { get; set; } = new();
}

/// <summary>
/// The outcome of a cancellation request.
/// </summary>
/// <remarks>
/// The two outcomes are genuinely different. A queued job is cancelled
/// immediately and is terminal on return. A processing job is only
/// <i>cancel-requested</i>: the worker still holds the global slot until the
/// outstanding upstream request has genuinely returned, and only then does
/// the job become terminally <c>Cancelled</c>.
/// </remarks>
public class AdminAiCancelGenerationJobResponse
{
    /// <summary>The job's identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>The job's status after the request was recorded.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Whether a cancellation has been requested.</summary>
    public bool CancelRequested { get; set; }

    /// <summary>
    /// Whether the job is already terminal <c>Cancelled</c> as a result of
    /// the request.
    /// </summary>
    public bool AlreadyCancelled { get; set; }
}
