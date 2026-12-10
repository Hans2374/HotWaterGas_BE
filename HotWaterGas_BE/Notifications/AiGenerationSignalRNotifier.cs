using HotWaterGas_BE.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Services.DTOs;
using Services.Interfaces;

namespace HotWaterGas_BE.Notifications;

/// <summary>
/// Publishes AI-generation job notifications through SignalR.
/// </summary>
/// <remarks>
/// <para>
/// <b>The notifier is a singleton.</b> It depends only on
/// <see cref="IHubContext{THub}"/>, which ASP.NET Core registers as a
/// singleton, so the singleton
/// <see cref="Background.AiGenerationWorker"/> can take it without any
/// scoped service entering its constructor.
/// </para>
/// <para>
/// <b>A delivery failure is not an outcome.</b> The notification is
/// metadata about a state change that has <b>already been persisted</b>.
/// If the delivery fails, the job state stands, the failure is logged as
/// metadata only, and REST remains the recovery path: the client
/// re-fetches the job and sees the truth.
/// </para>
/// </remarks>
public sealed class AiGenerationSignalRNotifier : IAiGenerationNotifier
{
    private readonly IHubContext<AiGenerationHub> _hubContext;
    private readonly ILogger<AiGenerationSignalRNotifier> _logger;

    /// <summary>
    /// Constructs the notifier.
    /// </summary>
    /// <param name="hubContext">The hub context.</param>
    /// <param name="logger">The logger.</param>
    public AiGenerationSignalRNotifier(
        IHubContext<AiGenerationHub> hubContext,
        ILogger<AiGenerationSignalRNotifier> logger)
    {
        _hubContext = hubContext ?? throw new ArgumentNullException(nameof(hubContext));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task NotifyJobChangedAsync(
        Guid ownerId,
        AiGenerationJobNotification notification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);

        var group = AiGenerationHub.GroupNameFor(ownerId);

        try
        {
            await _hubContext.Clients
                .Group(group)
                .SendAsync(
                    AiGenerationHub.NotificationMethod,
                    notification,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The persisted job state is NOT affected by a failed
            // notification. Only safe metadata is logged: the job id and
            // the group — never the payload, never the token, never the
            // connection details.
            _logger.LogWarning(
                ex,
                "[AiNotifier] The notification for job {JobId} could not be delivered to its owner's group. The persisted job state is unchanged; REST remains the recovery path.",
                notification.JobId);
        }
        catch (OperationCanceledException)
        {
            // The delivery was cancelled — for example because the host
            // is shutting down. The persisted job state stands.
            _logger.LogWarning(
                "[AiNotifier] The notification for job {JobId} was cancelled before it was delivered. The persisted job state is unchanged.",
                notification.JobId);
        }
    }
}
