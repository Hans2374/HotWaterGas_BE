using Services.DTOs;

namespace Services.Interfaces;

/// <summary>
/// Verifies that the AI generation job table exists and is reachable
/// through the application's effective PostgreSQL schema resolution.
/// </summary>
/// <remarks>
/// <para>
/// <b>The check is read-only.</b> An implementation must never create,
/// alter, repair or delete a database object, never write a row, and
/// never run a migration. It asks PostgreSQL's catalog a question and
/// reports the answer.
/// </para>
/// <para>
/// <b>The check must distinguish three outcomes.</b> "The table resolves",
/// "the table does not resolve" and "the database could not be reached"
/// are three different facts with three different remedies, so they are
/// three different statuses.
/// </para>
/// <para>
/// <b>The check must not throw for an ordinary negative outcome.</b> A
/// missing table and an unreachable database are both reported as a
/// result value, so the caller decides what to do with them. Only a
/// programming error — a null argument — throws.
/// </para>
/// </remarks>
public interface IAiGenerationJobSchemaValidator
{
    /// <summary>
    /// Performs the read-only existence check for the AI generation job
    /// table.
    /// </summary>
    /// <param name="cancellationToken">
    /// A token that cancels the check.
    /// </param>
    /// <returns>
    /// The outcome of the check. The status is
    /// <see cref="AiGenerationJobSchemaStatus.Present"/> when the table
    /// resolves, <see cref="AiGenerationJobSchemaStatus.Missing"/> when
    /// it does not, and
    /// <see cref="AiGenerationJobSchemaStatus.Unreachable"/> when the
    /// check could not be completed.
    /// </returns>
    Task<AiGenerationJobSchemaResult> CheckAsync(
        CancellationToken cancellationToken = default);
}
