namespace Services.DTOs;

/// <summary>
/// The worker-facing view of one AI generation job row.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a dedicated shape exists.</b> The worker needs a small, explicit
/// set of fields — enough to run the upstream call and to decide the
/// outcome — and it must not receive the whole entity. The entity carries
/// navigation properties and the persisted result payload, and the worker
/// has no business holding either. Returning a small immutable record
/// also keeps the worker's read independent of the entity's shape, so a
/// later column cannot leak into the worker by accident.
/// </para>
/// <para>
/// <b>The worker reads without an owner predicate.</b> The worker is not
/// an Admin; it owns a job by virtue of having claimed it, and the claim
/// transaction is the ownership check. The owner predicate belongs to the
/// Admin-facing API paths, which are the ones that must not leak another
/// Admin's job.
/// </para>
/// <para>
/// <b>A null <see cref="ProductId"/> is normal.</b> The foreign key uses
/// <c>ON DELETE SET NULL</c>, so a product deleted mid-flight leaves the
/// job with no product link. That must never abort the generation: the
/// job's persisted <see cref="ProductName"/> and
/// <see cref="SteamAppId"/> remain the authoritative inputs.
/// </para>
/// </remarks>
public sealed class AiGenerationJobWorkItem
{
    /// <summary>The job's identifier.</summary>
    public Guid JobId { get; init; }

    /// <summary>
    /// The Admin who owns the job.
    /// </summary>
    /// <remarks>
    /// The worker needs it to address the owner's notification group. It
    /// is read from the row, never from a client, and it is not a filter:
    /// the worker reads the job it has claimed.
    /// </remarks>
    public Guid OwnerId { get; init; }

    /// <summary>The operation the job performs: <c>Create</c> or <c>Edit</c>.</summary>
    public string OperationType { get; init; } = string.Empty;

    /// <summary>The Steam App ID the description is generated for.</summary>
    public int SteamAppId { get; init; }

    /// <summary>
    /// The target product, when the job still has one. May be
    /// <see langword="null"/> — a deleted product must not abort the
    /// generation.
    /// </summary>
    public Guid? ProductId { get; init; }

    /// <summary>
    /// The product name of record. Persisted on the job, so it survives a
    /// product rename or deletion.
    /// </summary>
    public string ProductName { get; init; } = string.Empty;

    /// <summary>The job's current lifecycle status.</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>The job's last stage reached.</summary>
    public string? Stage { get; init; }

    /// <summary>
    /// The job's persisted progress detail.
    /// </summary>
    /// <remarks>
    /// It is carried so that the worker can report the progress the row
    /// actually holds, rather than a value it remembers.
    /// </remarks>
    public string? ProgressMessage { get; init; }

    /// <summary>The number of attempts started, including the current one. The
    /// claim increments it, so this value is the current attempt number.</summary>
    public int AttemptCount { get; init; }

    /// <summary>
    /// Whether a cancellation has been requested. This is the durable
    /// source of truth for a user-requested cancellation.
    /// </summary>
    public bool CancelRequested { get; init; }

    /// <summary>When the job was last changed.</summary>
    public DateTime UpdatedAt { get; init; }

    /// <summary>When the job reached a terminal state, if it has.</summary>
    public DateTime? CompletedAt { get; init; }

    /// <summary>The stable, machine-readable error code, if the job failed.</summary>
    public string? ErrorCode { get; init; }
}
