namespace Services.DTOs;

/// <summary>
/// The minimal state the retention sweep re-reads for one candidate row
/// before it deletes it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this shape exists.</b> The sweep needs three fields to decide
/// whether a row is still eligible, and nothing else. It must never
/// load the result payload, the draft, the error message or the product
/// name: the sweep's memory footprint must be bounded by the number of
/// candidate rows, not by the size of the content being deleted.
/// </para>
/// <para>
/// <b>The eligibility rule lives here, once.</b>
/// <see cref="IsEligibleAt"/> is the in-memory form of the deletion
/// predicate. The same three clauses are asserted by the candidate
/// query and by the conditional delete, so all three boundaries agree on
/// what "eligible" means.
/// </para>
/// </remarks>
public sealed class AiGenerationJobCleanupCandidate
{
    /// <summary>The candidate row's identifier.</summary>
    public Guid JobId { get; init; }

    /// <summary>The row's status at the moment it was re-read.</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>The row's retention deadline, if it has one.</summary>
    public DateTime? ExpiresAt { get; init; }

    /// <summary>
    /// The earliest time the job may be re-claimed, if it is waiting for a
    /// scheduled retry.
    /// </summary>
    public DateTime? NextAttemptAt { get; init; }

    /// <summary>
    /// Whether this row still satisfies the deletion predicate at the given
    /// instant.
    /// </summary>
    /// <param name="nowUtc">The instant to compare the deadline against,
    /// in UTC.</param>
    /// <returns>True when the row is still eligible for deletion.</returns>
    /// <remarks>
    /// <para>
    /// All four clauses of the predicate are checked here, and each one
    /// excludes an active or retryable row:
    /// </para>
    /// <list type="number">
    /// <item><description>
    /// The status must be one of the three terminal statuses. A
    /// <c>Queued</c> or <c>Processing</c> job is excluded.
    /// </description></item>
    /// <item><description>
    /// The retention deadline must exist. A terminal job whose expiry was
    /// never written is retained.
    /// </description></item>
    /// <item><description>
    /// The deadline must be at or before the given instant.
    /// </description></item>
    /// <item><description>
    /// The job must not be waiting for a scheduled retry. A
    /// <c>NextAttemptAt</c> of any value — past, present or future —
    /// excludes the row.
    /// </description></item>
    /// </list>
    /// </remarks>
    public bool IsEligibleAt(DateTime nowUtc) =>
        AiGenerationJobStatuses.IsTerminal(Status)
        && ExpiresAt.HasValue
        && ExpiresAt.Value <= nowUtc
        && !NextAttemptAt.HasValue;
}
