namespace Services.DTOs;

/// <summary>
/// The single, neutral configuration model for the shared HotWaterGas_AI
/// Python service connection.
/// Bound from the <c>Ai:Service</c> section of <c>appsettings.json</c>
/// or the <c>AI__Service__*</c> environment variables
/// (<c>__</c> is the standard ASP.NET Core configuration delimiter).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this type exists.</b> The AI description generation and the
/// Steam Store Search integrations talk to the <b>same</b> Python
/// service and therefore to the same credential. Before this type they
/// each reached for a different configuration section, which produced
/// several places to rotate the token, several places to leak it, and a
/// way for the two integrations to disagree about which Python instance
/// they reach. This type is the single source of truth for that shared
/// connection.
/// </para>
/// <para>
/// <b>What is shared and what is not.</b> The connection itself —
/// <see cref="Enabled"/>, <see cref="BaseUrl"/>,
/// <see cref="InternalToken"/> and <see cref="TimeoutSeconds"/> — lives
/// here. Feature-specific settings stay with their feature. In
/// particular, the Steam Store Search keeps its own
/// <see cref="ProductSteamSearchOptions"/>, because its enable switch and
/// its bounded timeout are properties of <i>that</i> feature, not of the
/// connection.
/// </para>
/// <para>
/// <b>Disabled by default.</b> <see cref="Enabled"/> defaults to
/// <see langword="false"/>, so a backend that has never been configured
/// for the AI integration starts normally and refuses generation
/// requests with a controlled HTTP 503 without contacting the Python
/// service. This preserves the behaviour the v3 implementation already
/// had.
/// </para>
/// <para>
/// <b>Precedence.</b> When a legacy section is also configured, the
/// precedence is deterministic and resolved <b>per setting</b>, never
/// by mixing values from two sections at random:
/// </para>
/// <list type="number">
///   <item><description><see cref="Enabled"/>, <see cref="BaseUrl"/>,
///   <see cref="InternalToken"/> and <see cref="TimeoutSeconds"/> are
///   taken from <c>Ai:Service</c> whenever that section supplies a
///   non-empty value.</description></item>
///   <item><description>When <c>Ai:Service</c> leaves a value empty, the
///   legacy section that previously supplied it is consulted as a
///   fallback. This is what keeps an existing deployment working
///   unchanged during the migration.</description></item>
/// </list>
/// <para>
/// <b>The token is never exposed.</b> <see cref="InternalToken"/> is
/// written only to the <c>X-Internal-Token</c> request header. It is
/// never logged, never included in an error message, and never returned
/// in any API response. No public DTO carries it.
/// </para>
/// </remarks>
public class ProductAiDescriptionOptions
{
    /// <summary>
    /// Configuration section name used in <c>appsettings.json</c>. This is
    /// the canonical section for the shared AI service connection.
    /// </summary>
    public const string SectionName = "Ai:Service";

    /// <summary>
    /// Lowest accepted timeout, in seconds. A value at or below zero
    /// would make <c>HttpClient.Timeout</c> invalid, so it is never
    /// passed through.
    /// </summary>
    public const int MinimumTimeoutSeconds = 1;

    /// <summary>
    /// Highest accepted timeout, in seconds. Local CPU inference with
    /// <c>qwen3:8b</c> is slow, but a timeout beyond ten minutes is
    /// treated as a configuration mistake and clamped.
    /// </summary>
    public const int MaximumTimeoutSeconds = 600;

    /// <summary>
    /// Default timeout, in seconds. Deliberately larger than the original
    /// 30-second default: the current path runs against a local
    /// Ollama server on CPU, where translating a long store description
    /// routinely takes well over a minute. A 30-second outer bound would
    /// surface as a spurious HTTP 504 long before the upstream had
    /// finished.
    /// </summary>
    public const int DefaultTimeoutSeconds = 300;

    /// <summary>
    /// Master switch for the shared AI service connection. When
    /// <c>false</c>, the AI endpoints return HTTP 503 without attempting
    /// to contact the Python service. Defaults to <c>false</c> so the
    /// admin API starts safely without any AI configuration.
    /// </summary>
    /// <remarks>
    /// This switch governs only whether the .NET side is willing to make
    /// the call. It does not enable any feature in the Python service.
    /// </remarks>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// Base URL of the Python AI service. Must include the scheme
    /// (e.g. <c>http://127.0.0.1:8000</c>) and must be an absolute
    /// HTTP or HTTPS URI. No default — when empty, the endpoints fail
    /// closed with HTTP 503 at request time.
    /// </summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Shared secret presented to the Python service via the
    /// <c>X-Internal-Token</c> header. Must match the Python service's
    /// <c>INTERNAL_SERVICE_TOKEN</c>. Never logged, never returned in
    /// API responses.
    /// </summary>
    public string InternalToken { get; set; } = string.Empty;

    /// <summary>
    /// Total HTTP timeout for the upstream call, in seconds. This is a
    /// hard outer bound that also covers connection establishment.
    /// </summary>
    /// <remarks>
    /// The value is never passed through unvalidated. A non-positive
    /// value falls back to <see cref="DefaultTimeoutSeconds"/>; a value
    /// above <see cref="MaximumTimeoutSeconds"/> is clamped to it. The
    /// effective value is always available through
    /// <see cref="EffectiveTimeoutSeconds"/>.
    /// </remarks>
    public int TimeoutSeconds { get; set; } = DefaultTimeoutSeconds;

    /// <summary>
    /// The timeout actually applied to the upstream call, in seconds.
    /// Always a valid, bounded value; never zero and never negative.
    /// </summary>
    public int EffectiveTimeoutSeconds
    {
        get
        {
            if (TimeoutSeconds <= 0)
            {
                return DefaultTimeoutSeconds;
            }

            if (TimeoutSeconds > MaximumTimeoutSeconds)
            {
                return MaximumTimeoutSeconds;
            }

            return TimeoutSeconds < MinimumTimeoutSeconds
                ? MinimumTimeoutSeconds
                : TimeoutSeconds;
        }
    }
}
