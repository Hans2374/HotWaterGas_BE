using Microsoft.Extensions.Hosting;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// A controllable stand-in for <see cref="IHostApplicationLifetime"/>.
/// </summary>
/// <remarks>
/// <para>
/// The worker's M1 callback is registered on
/// <see cref="ApplicationStopping"/>, and the host fires that token when
/// the application is asked to stop. This double lets a test fire that
/// signal exactly when it wants to, and lets it observe that the callback
/// ran synchronously on the calling thread — which is the property the
/// worker's shutdown design depends on.
/// </para>
/// </remarks>
public sealed class FakeApplicationLifetime : IHostApplicationLifetime
{
    private readonly CancellationTokenSource _started = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenSource _stopped = new();

    /// <inheritdoc />
    public CancellationToken ApplicationStarted => _started.Token;

    /// <inheritdoc />
    public CancellationToken ApplicationStopping => _stopping.Token;

    /// <inheritdoc />
    public CancellationToken ApplicationStopped => _stopped.Token;

    /// <summary>How many times <see cref="StopApplication"/> was called.</summary>
    public int StopApplicationCallCount { get; private set; }

    /// <summary>
    /// Fires the <see cref="ApplicationStopping"/> signal.
    /// </summary>
    /// <remarks>
    /// The registered callbacks run <b>synchronously</b> on the calling
    /// thread, exactly as the real
    /// <c>ApplicationLifetime.StopApplication()</c> runs them — and that
    /// is precisely the property the worker's shutdown path is designed
    /// for.
    /// </remarks>
    public void StopApplication()
    {
        StopApplicationCallCount++;

        _stopping.Cancel();
    }

    /// <summary>Fires the <see cref="ApplicationStopped"/> signal.</summary>
    public void SignalStopped() => _stopped.Cancel();

    /// <summary>Fires the <see cref="ApplicationStarted"/> signal.</summary>
    public void SignalStarted() => _started.Cancel();
}
