using System.Text.Json.Serialization;

namespace Services.DTOs;

/// <summary>
/// The minimal, metadata-only payload the AI-generation hub notifies with.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is a notification, not a state snapshot.</b> REST remains
/// authoritative: the client re-fetches the full job — including the
/// draft — after every notification, on reconnect, and after a browser
/// refresh. Nothing in this payload is trusted as the source of truth.
/// </para>
/// <para>
/// <b>The field set is closed and deliberate.</b> It is exactly the eight
/// fields of Revision 5 §7.12. The payload never carries the translated
/// description, the edited draft, the evidence excerpts, the persisted
/// <c>Result</c> JSON, the Steam payload, a raw provider response, a
/// Python error body, a token, a credential, a connection detail, an
/// exception message or a stack trace.
/// </para>
/// <para>
/// <b>The vocabulary is the job's own.</b> <see cref="Status"/>,
/// <see cref="Stage"/> and <see cref="ErrorCode"/> reuse the existing
/// <see cref="AiGenerationJobStatuses"/>, <see cref="AiGenerationJobStages"/>
/// and <see cref="AiGenerationJobErrorCodes"/> vocabularies. No parallel
/// status or error vocabulary is introduced.
/// </para>
/// <para>
/// <b>The wire names are pinned explicitly.</b> The
/// <see cref="JsonPropertyNameAttribute"/> annotations make the contract
/// independent of whatever naming policy the SignalR JSON protocol happens
/// to be configured with, so the frontend's field names cannot drift.
/// </para>
/// </remarks>
public sealed class AiGenerationJobNotification
{
    /// <summary>The job's identifier.</summary>
    [JsonPropertyName("jobId")]
    public Guid JobId { get; init; }

    /// <summary>
    /// The job's lifecycle status, from
    /// <see cref="AiGenerationJobStatuses"/>.
    /// </summary>
    [JsonPropertyName("status")]
    public string Status { get; init; } = string.Empty;

    /// <summary>
    /// The job's last stage, from <see cref="AiGenerationJobStages"/>.
    /// </summary>
    [JsonPropertyName("stage")]
    public string? Stage { get; init; }

    /// <summary>The number of attempts started so far.</summary>
    [JsonPropertyName("attemptCount")]
    public int AttemptCount { get; init; }

    /// <summary>
    /// The job's human-readable progress detail.
    /// </summary>
    /// <remarks>
    /// It describes the backend's own activity and never claims that the
    /// model has begun inferring.
    /// </remarks>
    [JsonPropertyName("progressMessage")]
    public string? ProgressMessage { get; init; }

    /// <summary>When the job was last changed.</summary>
    [JsonPropertyName("updatedAt")]
    public DateTime UpdatedAt { get; init; }

    /// <summary>When the job reached a terminal state, if it has.</summary>
    [JsonPropertyName("completedAt")]
    public DateTime? CompletedAt { get; init; }

    /// <summary>
    /// The stable, machine-readable error code, from
    /// <see cref="AiGenerationJobErrorCodes"/>.
    /// </summary>
    /// <remarks>
    /// It never carries a hostname, a port, a token, an upstream body or
    /// exception text.
    /// </remarks>
    [JsonPropertyName("errorCode")]
    public string? ErrorCode { get; init; }
}
