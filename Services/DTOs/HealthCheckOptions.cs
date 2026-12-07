namespace Services.DTOs;

/// <summary>
/// Configuration for the backend's liveness and readiness health checks.
/// </summary>
/// <remarks>
/// <para>
/// Bound from the <c>Health</c> section of <c>appsettings.json</c> or the
/// <c>HEALTH__*</c> environment variables.
/// </para>
/// <para>
/// <b>Why this type exists.</b> The readiness check's timeout must be
/// <b>bounded</b>, and the bound is an operational property of the
/// deployment, not a constant buried in the endpoint. It therefore lives
/// in configuration, following the same convention as every other bounded
/// setting in this codebase: a raw configured value, an
/// <c>Effective*</c> accessor that clamps it, and a documented default.
/// </para>
/// <para>
/// <b>This type holds no credential.</b> It carries only a timeout.
/// </para>
/// </remarks>
public class HealthCheckOptions
{
    /// <summary>
    /// Configuration section name used in <c>appsettings.json</c> and by
    /// the <c>HEALTH__*</c> environment variables.
    /// </summary>
    public const string SectionName = "Health";

    /// <summary>
    /// Lowest accepted readiness timeout, in seconds.
    /// </summary>
    /// <remarks>
    /// A value at or below zero would disable the bound entirely — the
    /// endpoint could then hang on a half-open connection — so it is never
    /// passed through.
    /// </remarks>
    public const int MinimumTimeoutSeconds = 1;

    /// <summary>
    /// Highest accepted readiness timeout, in seconds. Ten.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The bound exists to stop the endpoint hanging on a half-open
    /// connection, and the container's own <c>HEALTHCHECK</c> timeout is
    /// fifteen seconds. This maximum is therefore kept <b>below</b> that
    /// value, so the readiness endpoint always reaches its own verdict and
    /// returns a clean HTTP 503 <i>before</i> the container's check is
    /// killed mid-flight — whatever the operator configures.
    /// </para>
    /// <para>
    /// A readiness probe that waits longer than this is not a probe any
    /// more: the orchestrator's own timeout would fire first, and the extra
    /// wait would only delay the verdict.
    /// </para>
    /// </remarks>
    public const int MaximumTimeoutSeconds = 10;

    /// <summary>
    /// The container's <c>HEALTHCHECK</c> timeout, in seconds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The Dockerfile's <c>HEALTHCHECK</c> uses this value. It is declared
    /// here so the relationship between the two timeouts is expressed in
    /// code, where a test can assert it, rather than only in a comment.
    /// </para>
    /// <para>
    /// The invariant is:
    /// <c>MaximumTimeoutSeconds &lt; ContainerHealthCheckTimeoutSeconds</c>.
    /// The readiness endpoint's own bound must always expire first, so the
    /// endpoint returns a clean HTTP 503 rather than the container's check
    /// being killed mid-flight.
    /// </para>
    /// </remarks>
    public const int ContainerHealthCheckTimeoutSeconds = 15;

    /// <summary>
    /// Default readiness timeout, in seconds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Five seconds is comfortably above a healthy PostgreSQL connection
    /// establishment on a local or same-region network (typically tens of
    /// milliseconds), and comfortably below the Docker
    /// <c>HEALTHCHECK</c> timeout of fifteen seconds — so the container's own
    /// verdict is reached before the health endpoint's bound expires, and
    /// the endpoint's bound is what the orchestrator sees when the
    /// database hangs rather than refuses.
    /// </para>
    /// </remarks>
    public const int DefaultTimeoutSeconds = 5;

    /// <summary>
    /// The readiness connectivity check's timeout, in seconds.
    /// </summary>
    /// <remarks>
    /// The value is never passed through unvalidated. A non-positive value
    /// falls back to <see cref="DefaultTimeoutSeconds"/>; a value above
    /// <see cref="MaximumTimeoutSeconds"/> is clamped to it. The effective
    /// value is always available through
    /// <see cref="EffectiveTimeoutSeconds"/>.
    /// </remarks>
    public int ReadinessTimeoutSeconds { get; set; } = DefaultTimeoutSeconds;

    /// <summary>
    /// The timeout actually applied to the readiness check, in seconds.
    /// Always a valid, bounded value; never zero and never negative.
    /// </summary>
    public int EffectiveTimeoutSeconds
    {
        get
        {
            if (ReadinessTimeoutSeconds <= 0)
            {
                return DefaultTimeoutSeconds;
            }

            return ReadinessTimeoutSeconds > MaximumTimeoutSeconds
                ? MaximumTimeoutSeconds
                : ReadinessTimeoutSeconds;
        }
    }
}
