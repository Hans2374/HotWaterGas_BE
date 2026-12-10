using Services.DTOs;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Tests for the canonical options model
/// <see cref="ProductAiDescriptionOptions"/> and its transitional
/// section-name aliases.
/// </summary>
public static class OptionsTests
{
    private const string Suite = "Options (ProductAiDescriptionOptions)";

    public static void Register()
    {
        RegisterCanonicalDefaults();
        RegisterBoundedTimeout();
        RegisterTransitionalAliases();
    }

    private static void RegisterCanonicalDefaults()
    {
        TestRunner.Test(Suite, "Feature is disabled by default", () =>
        {
            var options = new ProductAiDescriptionOptions();
            Assert.False(options.Enabled,
                "the feature must be off until it is explicitly configured");
        });

        TestRunner.Test(Suite, "BaseUrl and InternalToken are empty by default", () =>
        {
            var options = new ProductAiDescriptionOptions();
            Assert.Equal(string.Empty, options.BaseUrl, "no default upstream URL");
            Assert.Equal(string.Empty, options.InternalToken, "no default token");
        });

        TestRunner.Test(Suite, "The canonical section name is stable", () =>
        {
            Assert.Equal("Ai:Service", ProductAiDescriptionOptions.SectionName,
                "the canonical configuration section name must not drift");
        });
    }

    private static void RegisterBoundedTimeout()
    {
        TestRunner.Test(Suite, "Timeout defaults to the documented value", () =>
        {
            var options = new ProductAiDescriptionOptions();
            Assert.Equal(ProductAiDescriptionOptions.DefaultTimeoutSeconds, options.TimeoutSeconds,
                "the documented default timeout");
            Assert.Equal(ProductAiDescriptionOptions.DefaultTimeoutSeconds, options.EffectiveTimeoutSeconds,
                "the effective timeout matches the default when nothing was overridden");
        });

        TestRunner.Test(Suite, "A valid timeout is used as-is", () =>
        {
            var options = new ProductAiDescriptionOptions { TimeoutSeconds = 45 };
            Assert.Equal(45, options.EffectiveTimeoutSeconds, "a valid timeout is not modified");
        });

        TestRunner.Test(Suite, "A zero timeout falls back to the default", () =>
        {
            var options = new ProductAiDescriptionOptions { TimeoutSeconds = 0 };
            Assert.Equal(ProductAiDescriptionOptions.DefaultTimeoutSeconds, options.EffectiveTimeoutSeconds,
                "zero would be an invalid HttpClient.Timeout, so the default is used");
        });

        TestRunner.Test(Suite, "A negative timeout falls back to the default", () =>
        {
            var options = new ProductAiDescriptionOptions { TimeoutSeconds = -10 };
            Assert.Equal(ProductAiDescriptionOptions.DefaultTimeoutSeconds, options.EffectiveTimeoutSeconds,
                "a negative timeout is not a valid HttpClient.Timeout");
        });

        TestRunner.Test(Suite, "A timeout above the maximum is clamped", () =>
        {
            var options = new ProductAiDescriptionOptions { TimeoutSeconds = 100_000 };
            Assert.Equal(ProductAiDescriptionOptions.MaximumTimeoutSeconds, options.EffectiveTimeoutSeconds,
                "an absurd timeout is a configuration mistake and is clamped");
        });
    }

    private static void RegisterTransitionalAliases()
    {
        // The two aliases are transitional: they exist only so that the
        // legacy configuration sections keep a single authoritative name
        // while a deployment migration is in progress. They are not a
        // second configuration model, so they inherit every setting and
        // every default unchanged.
        TestRunner.Test(Suite, "The transitional aliases inherit the neutral settings", () =>
        {
            foreach (var options in new ProductAiDescriptionOptions[]
                     {
                         new ProductAiDescriptionV3Options(),
                         new ProductAiDescriptionV2Options(),
                     })
            {
                Assert.False(options.Enabled, "the feature is off by default");
                Assert.Equal(string.Empty, options.BaseUrl, "no default upstream URL");
                Assert.Equal(string.Empty, options.InternalToken, "no default token");
                Assert.Equal(
                    ProductAiDescriptionOptions.DefaultTimeoutSeconds,
                    options.TimeoutSeconds,
                    "the documented default timeout is inherited unchanged");
                Assert.Equal(
                    ProductAiDescriptionOptions.DefaultTimeoutSeconds,
                    options.EffectiveTimeoutSeconds,
                    "the bounded effective timeout is inherited unchanged");
            }
        });

        TestRunner.Test(Suite, "The transitional section names are stable", () =>
        {
            Assert.Equal("Ai:DescriptionV3", ProductAiDescriptionV3Options.SectionName,
                "the legacy section name must not drift");
            Assert.Equal("Ai:DescriptionV2", ProductAiDescriptionV2Options.SectionName,
                "the legacy section name must not drift");
        });

        TestRunner.Test(Suite, "The transitional aliases are not a second options model", () =>
        {
            // Each alias must derive from the canonical model, so it can
            // never carry a setting the canonical model does not have.
            Assert.True(
                typeof(ProductAiDescriptionOptions).IsAssignableFrom(typeof(ProductAiDescriptionV3Options)),
                "the v3 alias derives from the canonical options model");
            Assert.True(
                typeof(ProductAiDescriptionOptions).IsAssignableFrom(typeof(ProductAiDescriptionV2Options)),
                "the v2 alias derives from the canonical options model");

            // The canonical section name must win over the alias names:
            // a caller that binds the canonical type must never be
            // redirected to a legacy section by the alias.
            Assert.NotEqual(
                ProductAiDescriptionOptions.SectionName,
                ProductAiDescriptionV3Options.SectionName,
                "the v3 alias must not shadow the canonical section");
            Assert.NotEqual(
                ProductAiDescriptionOptions.SectionName,
                ProductAiDescriptionV2Options.SectionName,
                "the v2 alias must not shadow the canonical section");
        });
    }
}
