namespace Services.DTOs;

/// <summary>
/// Configuration for the Steam Store Search service.
/// Bound from the <c>Ai:SteamSearch</c> section of <c>appsettings.json</c>
/// or the <c>AI__SteamSearch__*</c> environment variables
/// (<c>__</c> is the standard ASP.NET Core configuration delimiter).
/// </summary>
/// <remarks>
/// <para>
/// This type deliberately holds <b>no credential</b>. The upstream base
/// URL and the shared <c>X-Internal-Token</c> are read from the canonical
/// <see cref="ProductAiDescriptionOptions"/> model, bound to the
/// <c>Ai:Service</c> section, because the Steam search and the AI
/// description generation talk to the <b>same</b> Python service and
/// therefore to the same credential.
/// </para>
/// <para>
/// Duplicating the token into a second section would create a second
/// place to rotate, a second place to leak, and a way for the two
/// integrations to disagree about which Python instance they reach. The
/// shared section is the single source of truth.
/// </para>
/// <para>
/// <b>Two independent switches.</b> This <see cref="Enabled"/> flag governs
/// only whether the .NET side is willing to make the call. The Python
/// service's own <c>steam_retrieval_enabled</c> switch governs whether
/// Steam is actually queried. They are deliberately not the same switch:
/// turning the .NET flag on does not and cannot turn the Steam feature on
/// upstream, and the Python service remains the sole authority on that.
/// </para>
/// <para>
/// <b>Disabled by default.</b> <see cref="Enabled"/> defaults to
/// <see langword="false"/>, so a backend that has never been configured
/// for this integration starts normally and refuses search requests with
/// a controlled HTTP 503 without contacting the Python service.
/// </para>
/// </remarks>
public class ProductSteamSearchOptions
{
    /// <summary>
    /// Configuration section name used in <c>appsettings.json</c>.
    /// </summary>
    public const string SectionName = "Ai:SteamSearch";

    /// <summary>
    /// Lowest accepted timeout, in seconds. A value at or below zero
    /// would make <c>HttpClient.Timeout</c> invalid, so it is never
    /// passed through.
    /// </summary>
    public const int MinimumTimeoutSeconds = 1;

    /// <summary>
    /// Highest accepted timeout, in seconds. A Steam search is a single
    /// lookup against a public storefront; a timeout beyond two minutes is
    /// treated as a configuration mistake and clamped.
    /// </summary>
    public const int MaximumTimeoutSeconds = 120;

    /// <summary>
    /// Default timeout, in seconds. A Steam search is a fast, bounded
    /// lookup — the upstream itself caps its own Steam call at ten
    /// seconds — so this is comfortably above the upstream budget without
    /// holding a connection open for minutes.
    /// </summary>
    public const int DefaultTimeoutSeconds = 30;

    /// <summary>
    /// Master switch for the .NET-side Steam search endpoint. When
    /// <c>false</c>, the endpoint returns HTTP 503 without attempting to
    /// contact the Python service. Defaults to <c>false</c>.
    /// </summary>
    /// <remarks>
    /// This switch does not enable the Steam feature in the Python
    /// service. That service checks its own <c>steam_retrieval_enabled</c>
    /// flag and answers HTTP 503 when it is off, so the .NET endpoint can
    /// never bypass it.
    /// </remarks>
    public bool Enabled { get; set; } = false;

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
