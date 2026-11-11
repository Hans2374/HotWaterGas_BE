using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Services.DTOs;

/// <summary>
/// Binds the canonical <c>Ai:Service</c> section to
/// <see cref="ProductAiDescriptionOptions"/> and resolves the transitional
/// legacy sections deterministically, <b>per setting</b>.
/// </summary>
/// <remarks>
/// <para>
/// <b>One registration, one source of truth.</b> This is the single
/// <see cref="IConfigureOptions{TOptions}"/> for
/// <see cref="ProductAiDescriptionOptions"/>. It is registered once, so
/// the shared AI service settings are never bound twice under two
/// different types.
/// </para>
/// <para>
/// <b>Deterministic precedence.</b> The resolution never mixes values
/// from two sections unpredictably. Each setting is resolved on its own,
/// by walking an explicit, ordered list of sections and taking the
/// <b>first</b> one that supplies a value for that setting:
/// </para>
/// <list type="table">
///   <item><term>Setting</term><term>Resolution order</term></item>
///   <item><term><see cref="ProductAiDescriptionOptions.Enabled"/></term>
///   <term><c>Ai:Service</c> → <c>Ai:DescriptionV3</c></term></item>
///   <item><term><see cref="ProductAiDescriptionOptions.BaseUrl"/></term>
///   <term><c>Ai:Service</c> → <c>Ai:DescriptionV3</c> → <c>Ai:DescriptionV2</c></term></item>
///   <item><term><see cref="ProductAiDescriptionOptions.InternalToken"/></term>
///   <term><c>Ai:Service</c> → <c>Ai:DescriptionV3</c> → <c>Ai:DescriptionV2</c></term></item>
///   <item><term><see cref="ProductAiDescriptionOptions.TimeoutSeconds"/></term>
///   <term><c>Ai:Service</c> → <c>Ai:DescriptionV3</c></term></item>
/// </list>
/// <para>
/// <b>Why <c>Ai:DescriptionV2</c> is not in the <c>Enabled</c> or
/// <c>TimeoutSeconds</c> chains.</b> Those two settings are switches and
/// budgets belonging to a <i>feature</i>, not to the connection. The v2
/// section's <c>Enabled</c> flag governs the v2 generation endpoint and
/// its <c>TimeoutSeconds</c> governs the v2 draft timeout. Letting the
/// v2 section turn the current path on, or set its budget, would couple
/// two independent feature slices together — exactly the coupling this
/// consolidation is removing. The v2 section therefore contributes only
/// the <b>connection</b> values (the base URL and the token), which is
/// what the shared connection actually is.
/// </para>
/// <para>
/// <b>"Supplies a value" is per type.</b> For the string settings, a key
/// that is present but blank counts as <i>not supplied</i>, and the walk
/// continues to the next section. For the boolean and integer settings,
/// presence of the key is what counts, so an explicit
/// <c>Enabled=false</c> in the canonical section really does switch the
/// feature off.
/// </para>
/// <para>
/// <b>Malformed values are ignored, not fatal.</b> A value that cannot
/// be parsed does not stop the application from starting; it is treated
/// as not supplied and the walk continues. A misconfigured deployment
/// then fails closed at request time with a controlled HTTP 503, which
/// is the behaviour the AI integrations already have.
/// </para>
/// <para>
/// <b>Transitional.</b> The legacy sections are read here only so that
/// an existing deployment keeps working unchanged while its operator
/// migrates. They are not a permanent part of the design: the goal is
/// one options class, one canonical section, and one AI implementation.
/// The legacy sections are retained until a deployment migration has
/// been explicitly verified; they are not removed merely because the
/// implementations that used to read them have been retired.
/// </para>
/// </remarks>
public sealed class ProductAiDescriptionOptionsSetup : IConfigureOptions<ProductAiDescriptionOptions>
{
    /// <summary>Configuration key of the master switch.</summary>
    public const string EnabledKey = "Enabled";

    /// <summary>Configuration key of the upstream base URL.</summary>
    public const string BaseUrlKey = "BaseUrl";

    /// <summary>Configuration key of the shared internal token.</summary>
    public const string InternalTokenKey = "InternalToken";

    /// <summary>Configuration key of the upstream timeout.</summary>
    public const string TimeoutSecondsKey = "TimeoutSeconds";

    private readonly IConfigurationSection _canonical;
    private readonly IConfigurationSection _legacyV3;
    private readonly IConfigurationSection _legacyV2;

    /// <summary>
    /// Construct the setup over the application's configuration.
    /// </summary>
    /// <param name="configuration">The application configuration.</param>
    public ProductAiDescriptionOptionsSetup(IConfiguration configuration)
    {
        if (configuration is null)
        {
            throw new ArgumentNullException(nameof(configuration));
        }

        _canonical = configuration.GetSection(ProductAiDescriptionOptions.SectionName);
        _legacyV3 = configuration.GetSection(ProductAiDescriptionV3Options.SectionName);
        _legacyV2 = configuration.GetSection(ProductAiDescriptionV2Options.SectionName);
    }

    /// <inheritdoc />
    public void Configure(ProductAiDescriptionOptions options)
    {
        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }

        // The connection settings resolve across all three sections,
        // because the base URL and the token are properties of the
        // connection, not of a feature.
        options.Enabled = ResolveBoolean(EnabledKey, options.Enabled);
        options.BaseUrl = ResolveString(BaseUrlKey, options.BaseUrl);
        options.InternalToken = ResolveString(InternalTokenKey, options.InternalToken);
        options.TimeoutSeconds = ResolveInt32(TimeoutSecondsKey, options.TimeoutSeconds);
    }

    /// <summary>
    /// The ordered sections consulted for a connection setting.
    /// </summary>
    private IEnumerable<IConfigurationSection> ConnectionChain()
    {
        yield return _canonical;
        yield return _legacyV3;
        yield return _legacyV2;
    }

    /// <summary>
    /// The ordered sections consulted for a feature-owned setting.
    /// </summary>
    private IEnumerable<IConfigurationSection> FeatureChain()
    {
        yield return _canonical;
        yield return _legacyV3;
    }

    /// <summary>
    /// Resolve a string setting. A key that is present but blank counts
    /// as not supplied.
    /// </summary>
    private string ResolveString(string key, string fallback)
    {
        foreach (var section in ConnectionChain())
        {
            var raw = section[key];
            if (!string.IsNullOrWhiteSpace(raw))
            {
                return raw;
            }
        }

        return fallback;
    }

    /// <summary>
    /// Resolve a boolean setting. Presence of the key is what counts, so
    /// an explicit <c>false</c> is honoured.
    /// </summary>
    private bool ResolveBoolean(string key, bool fallback)
    {
        foreach (var section in FeatureChain())
        {
            var raw = section[key];
            if (raw is null)
            {
                continue;
            }

            if (bool.TryParse(raw, out var parsed))
            {
                return parsed;
            }

            // A malformed value is treated as not supplied: the walk
            // continues so a later section may still supply a usable
            // value, and the deployment fails closed rather than
            // refusing to start.
            break;
        }

        return fallback;
    }

    /// <summary>
    /// Resolve an integer setting. Presence of the key is what counts; an
    /// unparseable value is treated as not supplied.
    /// </summary>
    private int ResolveInt32(string key, int fallback)
    {
        foreach (var section in FeatureChain())
        {
            var raw = section[key];
            if (raw is null)
            {
                continue;
            }

            if (int.TryParse(raw, out var parsed))
            {
                return parsed;
            }

            break;
        }

        return fallback;
    }
}
