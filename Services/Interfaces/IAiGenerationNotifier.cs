using Services.DTOs;

namespace Services.Interfaces;

/// <summary>
/// Publishes AI-generation job change notifications to the owning Admin.
/// </summary>
/// <remarks>
/// <para>
/// The interface is deliberately narrow so that the singleton
/// <see cref="Background.AiGenerationWorker"/> can depend on it without
/// pulling in a scoped service, and so that the notification path can be
/// tested offline without a real SignalR server.
/// </para>
/// <para>
/// Implementations must be safe to call from a singleton and must never
/// throw for an ordinary delivery failure: a notification that could not be
/// delivered must not undo or misrepresent the already-persisted job state.
/// </para>
/// </remarks>
public interface IAiGenerationNotifier
{
    /// <summary>
    /// Notifies the Admin who owns the job that the job's state changed.
    /// </summary>
    /// <param name="ownerId">The owning Admin's user id.</param>
    /// <param name="notification">The minimal metadata-only payload.</param>
    /// <param name="cancellationToken">
    /// A token that cancels the delivery attempt.
    /// </param>
    Task NotifyJobChangedAsync(
        Guid ownerId,
        AiGenerationJobNotification notification,
        CancellationToken cancellationToken = default);
}
