using Microsoft.Extensions.Options;

namespace Services.DTOs;

/// <summary>
/// Configuration for the asynchronous AI description-generation job
/// subsystem.
/// Bound from the <c>Ai:Job</c> section of <c>appsettings.json</c> or the
/// <c>AI__Job__*</c> environment variables (<c>__</c> is the standard
/// ASP.NET Core configuration delimiter).
/// </summary>
/// <remarks>
/// <para>
/// <b>One section, singular.</b> The section name is <c>Ai:Job</c> — never
/// <c>Ai:Jobs</c>. There is exactly one configuration hierarchy for this
/// feature and no transitional alias, so there is nothing to reconcile and
/// no second place for a value to live.
/// </para>
/// <para>
/// <b>The job switch is subordinate, not independent.</b> The effective
/// switch is a conjunction:
///
/// <code>
/// effectiveJobEnabled = AI__Service__Enabled AND AI__Job__Enabled
/// </code>
///
/// The master switch stays default-disabled, so an unconfigured backend
/// starts cleanly and creates no job. The job switch defaults to
/// <see langword="true"/> — but it is <b>subordinate</b>, not
/// default-off: it can never enable anything the master has disabled, and
/// it does not have to be set explicitly for jobs to work once the master
/// is on. The resolution lives in exactly one place,
/// <see cref="EffectiveJobEnabled"/>, so the create path and the execute
/// path cannot drift apart.
/// </para>
/// <para>
/// <b>Steam search is unaffected.</b> The Steam Store Search keeps its own
/// <see cref="ProductSteamSearchOptions"/> and its own
/// <c>AI__SteamSearch__Enabled</c> switch. Turning the job switch off
/// cannot disable it, and the job path never reads the Steam options.
/// </para>
/// <para>
/// <b>No credential here.</b> This type holds no token and no base URL. The
/// shared credential lives in <see cref="ProductAiDescriptionOptions"/>,
/// which is the single source of truth for it.
/// </para>
/// <para>
/// <b>Bounded values.</b> Every numeric setting has a clamped
/// <c>Effective*</c> accessor, following the same convention as
/// <see cref="ProductAiDescriptionOptions"/> and
/// <see cref="ProductSteamSearchOptions"/>: a value at or below zero falls
/// back to the documented default, a value above the maximum is clamped to
/// it, and the effective value is always valid. The raw configured value is
/// never passed through unvalidated.
/// </para>
/// </remarks>
public class AiGenerationJobOptions
{
    /// <summary>
    /// Configuration section name used in <c>appsettings.json</c> and by
    /// the <c>AI__Job__*</c> environment variables.
    /// </summary>
    /// <remarks>
    /// The name is <b>singular</b>: <c>Ai:Job</c>, never <c>Ai:Jobs</c>. It
    /// is exactly parallel to the existing <c>Ai:Service</c> and
    /// <c>Ai:SteamSearch</c> sections. There is no transitional alias for
    /// this feature, so there is nothing to reconcile.
    /// </remarks>
    public const string SectionName = "Ai:Job";

    // ── The job subsystem's own switch ────────────────────────────────────

    /// <summary>
    /// The job subsystem's enable switch. Defaults to
    /// <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// This switch is <b>subordinate</b> to the shared master switch
    /// (<see cref="ProductAiDescriptionOptions.Enabled"/>). It is an
    /// operational throttle, not an independent safety boundary: it can
    /// stop job processing without touching Steam search, but it can never
    /// start job processing while the master switch is off. See
    /// <see cref="EffectiveJobEnabled"/>.
    /// </remarks>
    public bool Enabled { get; set; } = true;

    // ── The retry policy ─────────────────────────────────────────────────

    /// <summary>
    /// Lowest accepted attempt count.
    /// </summary>
    /// <remarks>
    /// At least one attempt is required: a count of zero would mean the job
    /// is never claimed and therefore never completes.
    /// </remarks>
    public const int MinimumMaxAttempts = 1;

    /// <summary>
    /// Highest accepted attempt count. A count beyond this is a
    /// configuration mistake and is clamped.
    /// </summary>
    /// <remarks>
    /// Each retry beyond the first adds an exponential backoff, so a very
    /// large attempt count would keep a job alive for hours.
    /// </remarks>
    public const int MaximumMaxAttempts = 10;

    /// <summary>
    /// Default attempt count. Three attempts <b>total</b>, including the
    /// initial attempt.
    /// </summary>
    public const int DefaultMaxAttempts = 3;

    /// <summary>
    /// Total number of attempts allowed for one job, <b>including</b> the
    /// initial attempt.
    /// </summary>
    /// <remarks>
    /// The attempt counter is incremented by the claim, so attempt 1 is the
    /// first claim. With the default of 3, a job is tried at most three
    /// times before it is failed with the
    /// <c>max_attempts_exhausted</c> error code.
    /// </remarks>
    public int MaxAttempts { get; set; } = DefaultMaxAttempts;

    /// <summary>
    /// Lowest accepted retry delay, in seconds.
    /// </summary>
    /// <remarks>
    /// A zero delay would defeat the purpose of the backoff: the job would
    /// be re-claimed immediately and would hold the global worker slot
    /// through a rapid retry cycle.
    /// </remarks>
    public const int MinimumRetryDelaySeconds = 1;

    /// <summary>
    /// Highest accepted <b>base</b> retry delay, in seconds. The base is
    /// multiplied by a power of two per attempt, so a large base would
    /// produce very long waits.
    /// </summary>
    public const int MaximumRetryBaseDelaySeconds = 600;

    /// <summary>
    /// Highest accepted retry <b>ceiling</b>, in seconds. The ceiling is
    /// the bound that matters when the attempt count is raised.
    /// </summary>
    public const int MaximumRetryMaxDelaySeconds = 3600;

    /// <summary>
    /// Default retry base delay, in seconds.
    /// </summary>
    public const int DefaultRetryBaseDelaySeconds = 5;

    /// <summary>
    /// Default retry ceiling, in seconds.
    /// </summary>
    public const int DefaultRetryMaxDelaySeconds = 60;

    /// <summary>
    /// The base of the exponential backoff, in seconds.
    /// </summary>
    /// <remarks>
    /// The backoff for a given attempt is
    /// <c>min(RetryBaseDelaySeconds × 2^(attempt-1), RetryMaxDelaySeconds)</c>.
    /// </remarks>
    public int RetryBaseDelaySeconds { get; set; } = DefaultRetryBaseDelaySeconds;

    /// <summary>
    /// The ceiling of the exponential backoff, in seconds.
    /// </summary>
    public int RetryMaxDelaySeconds { get; set; } = DefaultRetryMaxDelaySeconds;

    // ── The worker's poll interval ───────────────────────────────────────

    /// <summary>
    /// Lowest accepted poll interval, in seconds.
    /// </summary>
    public const int MinimumPollIntervalSeconds = 1;

    /// <summary>
    /// Highest accepted poll interval, in seconds. A longer interval would
    /// make a newly queued job wait needlessly before it is claimed.
    /// </summary>
    public const int MaximumPollIntervalSeconds = 300;

    /// <summary>
    /// Default poll interval, in seconds.
    /// </summary>
    public const int DefaultPollIntervalSeconds = 2;

    /// <summary>
    /// How long the worker waits before it polls the queue again when no
    /// job is claimable, in seconds.
    /// </summary>
    public int PollIntervalSeconds { get; set; } = DefaultPollIntervalSeconds;

    // ── Retention ────────────────────────────────────────────────────────

    /// <summary>
    /// Lowest accepted retention window, in hours.
    /// </summary>
    public const int MinimumRetentionHours = 1;

    /// <summary>
    /// Highest accepted retention window, in hours. Thirty days.
    /// </summary>
    public const int MaximumRetentionHours = 720;

    /// <summary>
    /// Default retention window, in hours.
    /// </summary>
    public const int DefaultRetentionHours = 24;

    /// <summary>
    /// How long a terminal job and its draft are kept before the cleanup
    /// sweep removes them, in hours.
    /// </summary>
    /// <remarks>
    /// The retention deadline is written onto the job row on every terminal
    /// transition. Active jobs have no deadline and are never swept.
    /// </remarks>
    public int RetentionHours { get; set; } = DefaultRetentionHours;

    // ── The cleanup sweep ────────────────────────────────────────────────

    /// <summary>
    /// Lowest accepted cleanup interval, in seconds.
    /// </summary>
    public const int MinimumCleanupIntervalSeconds = 5;

    /// <summary>
    /// Highest accepted cleanup interval, in seconds. One day.
    /// </summary>
    public const int MaximumCleanupIntervalSeconds = 86400;

    /// <summary>
    /// Default cleanup interval, in seconds.
    /// </summary>
    public const int DefaultCleanupIntervalSeconds = 300;

    /// <summary>
    /// How often the retention sweep runs, in seconds.
    /// </summary>
    /// <remarks>
    /// The sweep is <b>not</b> gated by the job switch: retention must keep
    /// running even when job processing is off, or terminal rows would
    /// accumulate indefinitely.
    /// </remarks>
    public int CleanupIntervalSeconds { get; set; } = DefaultCleanupIntervalSeconds;

    // ── The effective switch ─────────────────────────────────────────────

    /// <summary>
    /// The shared master switch, resolved from
    /// <see cref="ProductAiDescriptionOptions.Enabled"/>.
    /// </summary>
    /// <remarks>
    /// This property is <b>not</b> bound from configuration. It is
    /// populated by <see cref="AiGenerationJobOptionsSetup"/>, which reads
    /// <see cref="IOptions{TOptions}"/> of
    /// <see cref="ProductAiDescriptionOptions"/>. Making it non-public
    /// keeps the master value structurally out of reach of the
    /// configuration binder, so the only possible source of this value is
    /// the master options object.
    /// </remarks>
    internal bool MasterServiceEnabled { get; set; } = false;

    /// <summary>
    /// Whether job processing is actually enabled.
    /// </summary>
    /// <remarks>
    /// The resolution is a conjunction, never an <c>OR</c>, and never "the
    /// job switch overrides the master":
    ///
    /// <code>
    /// effectiveJobEnabled = MasterServiceEnabled AND Enabled
    /// </code>
    ///
    /// The four cases:
    /// <list type="table">
    ///   <item><term>Master</term><term>Job</term><term>Effective</term></item>
    ///   <item><term><c>false</c></term><term><c>true</c></term><term><c>false</c></term></item>
    ///   <item><term><c>false</c></term><term><c>false</c></term><term><c>false</c></term></item>
    ///   <item><term><c>true</c></term><term><c>true</c></term><term><c>true</c></term></item>
    ///   <item><term><c>true</c></term><term><c>false</c></term><term><c>false</c></term></item>
    /// </list>
    ///
    /// This property is the single place the rule exists, so the job
    /// creation path and the job execution path cannot drift apart.
    /// </remarks>
    public bool EffectiveJobEnabled => MasterServiceEnabled && Enabled;

    // ── The effective numeric values ─────────────────────────────────────

    /// <summary>
    /// The attempt count actually used. Never below
    /// <see cref="MinimumMaxAttempts"/> and never above
    /// <see cref="MaximumMaxAttempts"/>.
    /// </summary>
    /// <remarks>
    /// A value at or below zero falls back to
    /// <see cref="DefaultMaxAttempts"/>: zero would mean the job is never
    /// claimed.
    /// </remarks>
    public int EffectiveMaxAttempts
    {
        get
        {
            if (MaxAttempts <= 0)
            {
                return DefaultMaxAttempts;
            }

            if (MaxAttempts > MaximumMaxAttempts)
            {
                return MaximumMaxAttempts;
            }

            return MaxAttempts < MinimumMaxAttempts
                ? MinimumMaxAttempts
                : MaxAttempts;
        }
    }

    /// <summary>
    /// The retry base delay actually used, in seconds.
    /// </summary>
    /// <remarks>
    /// A value at or below zero falls back to
    /// <see cref="DefaultRetryBaseDelaySeconds"/>; a value above
    /// <see cref="MaximumRetryBaseDelaySeconds"/> is clamped to it.
    /// </remarks>
    public int EffectiveRetryBaseDelaySeconds
    {
        get
        {
            if (RetryBaseDelaySeconds <= 0)
            {
                return DefaultRetryBaseDelaySeconds;
            }

            if (RetryBaseDelaySeconds > MaximumRetryBaseDelaySeconds)
            {
                return MaximumRetryBaseDelaySeconds;
            }

            return RetryBaseDelaySeconds < MinimumRetryDelaySeconds
                ? MinimumRetryDelaySeconds
                : RetryBaseDelaySeconds;
        }
    }

    /// <summary>
    /// The retry ceiling actually used, in seconds.
    /// </summary>
    /// <remarks>
    /// A value at or below zero falls back to
    /// <see cref="DefaultRetryMaxDelaySeconds"/>; a value above
    /// <see cref="MaximumRetryMaxDelaySeconds"/> is clamped to it.
    /// <para>
    /// The ceiling is additionally never allowed to fall below
    /// <see cref="EffectiveRetryBaseDelaySeconds"/>. The backoff formula is
    /// <c>min(base × 2^(attempt-1), ceiling)</c>; a ceiling below the base
    /// would collapse the first delay to the ceiling and make the formula
    /// degenerate.
    /// </para>
    /// </remarks>
    public int EffectiveRetryMaxDelaySeconds
    {
        get
        {
            if (RetryMaxDelaySeconds <= 0)
            {
                return DefaultRetryMaxDelaySeconds;
            }

            if (RetryMaxDelaySeconds > MaximumRetryMaxDelaySeconds)
            {
                return MaximumRetryMaxDelaySeconds;
            }

            var effective = RetryMaxDelaySeconds < MinimumRetryDelaySeconds
                ? MinimumRetryDelaySeconds
                : RetryMaxDelaySeconds;

            var baseDelay = EffectiveRetryBaseDelaySeconds;

            return effective < baseDelay ? baseDelay : effective;
        }
    }

    /// <summary>
    /// The poll interval actually used, in seconds.
    /// </summary>
    /// <remarks>
    /// A value at or below zero falls back to
    /// <see cref="DefaultPollIntervalSeconds"/>; a value above
    /// <see cref="MaximumPollIntervalSeconds"/> is clamped to it.
    /// </remarks>
    public int EffectivePollIntervalSeconds
    {
        get
        {
            if (PollIntervalSeconds <= 0)
            {
                return DefaultPollIntervalSeconds;
            }

            if (PollIntervalSeconds > MaximumPollIntervalSeconds)
            {
                return MaximumPollIntervalSeconds;
            }

            return PollIntervalSeconds < MinimumPollIntervalSeconds
                ? MinimumPollIntervalSeconds
                : PollIntervalSeconds;
        }
    }

    /// <summary>
    /// The retention window actually used, in hours.
    /// </summary>
    /// <remarks>
    /// A value at or below zero falls back to
    /// <see cref="DefaultRetentionHours"/>; a value above
    /// <see cref="MaximumRetentionHours"/> is clamped to it.
    /// </remarks>
    public int EffectiveRetentionHours
    {
        get
        {
            if (RetentionHours <= 0)
            {
                return DefaultRetentionHours;
            }

            if (RetentionHours > MaximumRetentionHours)
            {
                return MaximumRetentionHours;
            }

            return RetentionHours < MinimumRetentionHours
                ? MinimumRetentionHours
                : RetentionHours;
        }
    }

    /// <summary>
    /// The cleanup interval actually used, in seconds.
    /// </summary>
    /// <remarks>
    /// A value at or below zero falls back to
    /// <see cref="DefaultCleanupIntervalSeconds"/>; a value above
    /// <see cref="MaximumCleanupIntervalSeconds"/> is clamped to it.
    /// </remarks>
    public int EffectiveCleanupIntervalSeconds
    {
        get
        {
            if (CleanupIntervalSeconds <= 0)
            {
                return DefaultCleanupIntervalSeconds;
            }

            if (CleanupIntervalSeconds > MaximumCleanupIntervalSeconds)
            {
                return MaximumCleanupIntervalSeconds;
            }

            return CleanupIntervalSeconds < MinimumCleanupIntervalSeconds
                ? MinimumCleanupIntervalSeconds
                : CleanupIntervalSeconds;
        }
    }
}

/// <summary>
/// Populates <see cref="AiGenerationJobOptions.MasterServiceEnabled"/> from
/// the shared master options object.
/// </summary>
/// <remarks>
/// <para>
/// This is the <b>only</b> mechanism by which the master switch reaches the
/// job options. It reads
/// <see cref="IOptions{TOptions}"/> of
/// <see cref="ProductAiDescriptionOptions"/> — the fully resolved master
/// options, including the deterministic legacy-section fallback that
/// <see cref="ProductAiDescriptionOptionsSetup"/> applies — so the job
/// subsystem sees the same effective master switch that the AI endpoints
/// see.
/// </para>
/// <para>
/// It touches no other setting. The job section's own values are bound by
/// the ordinary <c>services.Configure&lt;AiGenerationJobOptions&gt;(...)</c>
/// registration, and this setup never reads or rewrites them.
/// </para>
/// <para>
/// There is no dependency cycle: the master options object does not depend
/// on the job options.
/// </para>
/// </remarks>
public sealed class AiGenerationJobOptionsSetup : IConfigureOptions<AiGenerationJobOptions>
{
    private readonly IOptions<ProductAiDescriptionOptions> _masterOptions;

    /// <summary>
    /// Construct the setup over the shared master options.
    /// </summary>
    /// <param name="masterOptions">The shared AI service options.</param>
    public AiGenerationJobOptionsSetup(IOptions<ProductAiDescriptionOptions> masterOptions)
    {
        _masterOptions = masterOptions
            ?? throw new ArgumentNullException(nameof(masterOptions));
    }

    /// <inheritdoc />
    public void Configure(AiGenerationJobOptions options)
    {
        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }

        options.MasterServiceEnabled = _masterOptions.Value.Enabled;
    }
}
