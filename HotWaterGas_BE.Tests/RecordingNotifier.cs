using Services.DTOs;
using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// A recording stand-in for <see cref="IAiGenerationNotifier"/>.
/// </summary>
/// <remarks>
/// <para>
/// It records every notification the worker publishes, in order, and it
/// can be made to fail — so a test can assert that a failed delivery
/// leaves the persisted job state untouched.
/// </para>
/// <para>
/// It also records the <b>interleaving</b> with the job service's calls,
/// which is what proves that a notification is published only after its
/// database write has actually succeeded.
/// </para>
/// </remarks>
public sealed class RecordingNotifier : IAiGenerationNotifier
{
    /// <summary>One recorded notification.</summary>
    /// <param name="OwnerId">The owner the notification was addressed to.</param>
    /// <param name="Notification">The payload.</param>
    /// <param name="JobServiceCallCountAtDelivery">
    /// How many job-service calls had been made when the notification was
    /// published.
    /// </param>
    /// <param name="OpenScopesAtDelivery">
    /// How many database scopes were open when the notification was
    /// published.
    /// </param>
    public sealed record Delivery(
        Guid OwnerId,
        AiGenerationJobNotification Notification,
        int JobServiceCallCountAtDelivery,
        int OpenScopesAtDelivery);

    /// <summary>The notifications the worker published, in order.</summary>
    public List<Delivery> Deliveries { get; } = new();

    /// <summary>
    /// When set, every notification throws this instead of being
    /// recorded.
    /// </summary>
    public Exception? ExceptionToThrow { get; set; }

    /// <summary>
    /// The job service whose call order the deliveries are measured
    /// against.
    /// </summary>
    public InMemoryJobService? JobService { get; set; }

    /// <summary>
    /// The scope factory whose open-scope count the deliveries are
    /// measured against.
    /// </summary>
    public CountingScopeFactory? ScopeFactory { get; set; }

    /// <summary>The number of notifications the worker published.</summary>
    public int Count => Deliveries.Count;

    /// <summary>
    /// The most recent delivery, or <c>null</c> when there was none.
    /// </summary>
    public Delivery? Last => Deliveries.Count > 0 ? Deliveries[^1] : null;

    /// <summary>
    /// The notifications whose payload carries the given status.
    /// </summary>
    /// <param name="status">The status to look for.</param>
    /// <returns>The matching deliveries.</returns>
    public List<Delivery> ForStatus(string status) =>
        Deliveries.Where(d => d.Notification.Status == status).ToList();

    /// <inheritdoc />
    public Task NotifyJobChangedAsync(
        Guid ownerId,
        AiGenerationJobNotification notification,
        CancellationToken cancellationToken = default)
    {
        if (ExceptionToThrow is not null)
        {
            throw ExceptionToThrow;
        }

        Deliveries.Add(new Delivery(
            ownerId,
            notification,
            JobService?.Calls.Count ?? 0,
            ScopeFactory?.OpenScopes ?? 0));

        return Task.CompletedTask;
    }
}
