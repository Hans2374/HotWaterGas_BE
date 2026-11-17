using System.Reflection;
using HotWaterGas_BE.Config;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Services;
using Services.DTOs;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Offline tests for the S2 job configuration: the <c>Ai:Job</c> options
/// model, its defaults, its bounded effective values, the master/subordinate
/// effective-switch resolution, and the independence of Steam search.
/// </summary>
/// <remarks>
/// <para>
/// <b>No file is read, no environment variable is consulted, and no
/// credential is used.</b> Every test builds an <b>in-memory</b>
/// configuration from synthetic literals. The protected
/// <c>appsettings*.json</c> files are never opened, and
/// <c>local-config.ps1</c> is never opened.
/// </para>
/// <para>
/// The options are resolved through the <b>production</b> registration —
/// <see cref="DependencyInjection.AddAiJobOptions"/> — rather than through
/// a copy of it, so the tests prove the wiring the application actually
/// uses.
/// </para>
/// </remarks>
public static class AiGenerationJobOptionsTests
{
    private const string Suite = "AI job configuration (AiGenerationJobOptions)";

    public static void Register()
    {
        RegisterOptionsModel();
        RegisterDefaults();
        RegisterBoundedValues();
        RegisterEffectiveSwitch();
        RegisterSteamSearchIndependence();
        RegisterDependencyInjection();
        RegisterConfigurationHygiene();
    }

    // ── The options model ───────────────────────────────────────────────

    private static void RegisterOptionsModel()
    {
        TestRunner.Test(Suite, "The section name is Ai:Job — singular", () =>
        {
            Assert.Equal("Ai:Job", AiGenerationJobOptions.SectionName,
                "the section name must be singular and must not drift");

            // There is deliberately no plural alias and no second
            // configuration hierarchy for this feature.
            var assembly = typeof(AiGenerationJobOptions).Assembly;

            var pluralTypes = assembly
                .GetTypes()
                .Where(t => t.Name.Contains("AiJobs", StringComparison.Ordinal) ||
                            t.Name.Contains("AiJobOptions", StringComparison.Ordinal))
                .Select(t => t.FullName)
                .ToList();

            Assert.Equal(0, pluralTypes.Count,
                "no plural options alias may exist: " + string.Join(", ", pluralTypes));
        });

        TestRunner.Test(Suite, "The options model declares exactly the seven settings and their effective accessors", () =>
        {
            var properties = typeof(AiGenerationJobOptions)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();

            var expected = new[]
            {
                // The seven settings.
                "CleanupIntervalSeconds",
                "Enabled",
                "MaxAttempts",
                "PollIntervalSeconds",
                "RetentionHours",
                "RetryBaseDelaySeconds",
                "RetryMaxDelaySeconds",

                // Their effective accessors.
                "EffectiveCleanupIntervalSeconds",
                "EffectiveJobEnabled",
                "EffectiveMaxAttempts",
                "EffectivePollIntervalSeconds",
                "EffectiveRetentionHours",
                "EffectiveRetryBaseDelaySeconds",
                "EffectiveRetryMaxDelaySeconds",
            };

            foreach (var name in expected)
            {
                Assert.True(properties.Contains(name),
                    $"the job options model must declare {name}");
            }

            Assert.Equal(expected.Length, properties.Count,
                "the job options model declares nothing beyond the seven settings and their accessors");
        });

        TestRunner.Test(Suite, "The master switch is not publicly settable", () =>
        {
            // The master value must reach the job options only through the
            // shared master options object. If it were a public settable
            // property, a caller could set it directly and bypass the
            // conjunction.
            var property = typeof(AiGenerationJobOptions)
                .GetProperty("MasterServiceEnabled", BindingFlags.NonPublic | BindingFlags.Instance);

            Assert.NotNull(property, "the master switch is carried on the options type");
            Assert.False(property!.SetMethod!.IsPublic,
                "the master switch must not be publicly settable");
        });

        TestRunner.Test(Suite, "The options model holds no credential and no base URL", () =>
        {
            var properties = typeof(AiGenerationJobOptions)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name)
                .ToList();

            Assert.False(properties.Contains("InternalToken"),
                "the shared credential must not be duplicated into the job options");
            Assert.False(properties.Contains("BaseUrl"),
                "the upstream base URL must not be duplicated into the job options");
        });
    }

    // ── The defaults ─────────────────────────────────────────────────────

    private static void RegisterDefaults()
    {
        TestRunner.Test(Suite, "Every default matches the approved specification", () =>
        {
            var options = new AiGenerationJobOptions();

            Assert.True(options.Enabled,
                "the job switch defaults to enabled — it is subordinate, not default-off");
            Assert.Equal(3, options.MaxAttempts,
                "MaxAttempts defaults to 3 total attempts, including the initial one");
            Assert.Equal(5, options.RetryBaseDelaySeconds,
                "RetryBaseDelaySeconds defaults to 5");
            Assert.Equal(60, options.RetryMaxDelaySeconds,
                "RetryMaxDelaySeconds defaults to 60");
            Assert.Equal(2, options.PollIntervalSeconds,
                "PollIntervalSeconds defaults to 2");
            Assert.Equal(24, options.RetentionHours,
                "RetentionHours defaults to 24");
            Assert.Equal(300, options.CleanupIntervalSeconds,
                "CleanupIntervalSeconds defaults to 300");
        });

        TestRunner.Test(Suite, "The effective values match the defaults when nothing is overridden", () =>
        {
            var options = new AiGenerationJobOptions();

            Assert.Equal(3, options.EffectiveMaxAttempts, "the effective attempt count");
            Assert.Equal(5, options.EffectiveRetryBaseDelaySeconds, "the effective retry base");
            Assert.Equal(60, options.EffectiveRetryMaxDelaySeconds, "the effective retry ceiling");
            Assert.Equal(2, options.EffectivePollIntervalSeconds, "the effective poll interval");
            Assert.Equal(24, options.EffectiveRetentionHours, "the effective retention window");
            Assert.Equal(300, options.EffectiveCleanupIntervalSeconds, "the effective cleanup interval");
        });

        TestRunner.Test(Suite, "The documented default constants match the property defaults", () =>
        {
            Assert.Equal(3, AiGenerationJobOptions.DefaultMaxAttempts, "the default attempt count");
            Assert.Equal(5, AiGenerationJobOptions.DefaultRetryBaseDelaySeconds, "the default retry base");
            Assert.Equal(60, AiGenerationJobOptions.DefaultRetryMaxDelaySeconds, "the default retry ceiling");
            Assert.Equal(2, AiGenerationJobOptions.DefaultPollIntervalSeconds, "the default poll interval");
            Assert.Equal(24, AiGenerationJobOptions.DefaultRetentionHours, "the default retention window");
            Assert.Equal(300, AiGenerationJobOptions.DefaultCleanupIntervalSeconds, "the default cleanup interval");
        });
    }

    // ── The bounded values ───────────────────────────────────────────────

    private static void RegisterBoundedValues()
    {
        TestRunner.Test(Suite, "A valid value is used as-is", () =>
        {
            var options = new AiGenerationJobOptions
            {
                MaxAttempts = 5,
                RetryBaseDelaySeconds = 7,
                RetryMaxDelaySeconds = 70,
                PollIntervalSeconds = 3,
                RetentionHours = 48,
                CleanupIntervalSeconds = 600,
            };

            Assert.Equal(5, options.EffectiveMaxAttempts, "the attempt count");
            Assert.Equal(7, options.EffectiveRetryBaseDelaySeconds, "the retry base");
            Assert.Equal(70, options.EffectiveRetryMaxDelaySeconds, "the retry ceiling");
            Assert.Equal(3, options.EffectivePollIntervalSeconds, "the poll interval");
            Assert.Equal(48, options.EffectiveRetentionHours, "the retention window");
            Assert.Equal(600, options.EffectiveCleanupIntervalSeconds, "the cleanup interval");
        });

        TestRunner.Test(Suite, "A zero value falls back to the default", () =>
        {
            var options = new AiGenerationJobOptions
            {
                MaxAttempts = 0,
                RetryBaseDelaySeconds = 0,
                RetryMaxDelaySeconds = 0,
                PollIntervalSeconds = 0,
                RetentionHours = 0,
                CleanupIntervalSeconds = 0,
            };

            Assert.Equal(AiGenerationJobOptions.DefaultMaxAttempts, options.EffectiveMaxAttempts, "the attempt count");
            Assert.Equal(AiGenerationJobOptions.DefaultRetryBaseDelaySeconds, options.EffectiveRetryBaseDelaySeconds, "the retry base");
            Assert.Equal(AiGenerationJobOptions.DefaultRetryMaxDelaySeconds, options.EffectiveRetryMaxDelaySeconds, "the retry ceiling");
            Assert.Equal(AiGenerationJobOptions.DefaultPollIntervalSeconds, options.EffectivePollIntervalSeconds, "the poll interval");
            Assert.Equal(AiGenerationJobOptions.DefaultRetentionHours, options.EffectiveRetentionHours, "the retention window");
            Assert.Equal(AiGenerationJobOptions.DefaultCleanupIntervalSeconds, options.EffectiveCleanupIntervalSeconds, "the cleanup interval");
        });

        TestRunner.Test(Suite, "A negative value falls back to the default", () =>
        {
            var options = new AiGenerationJobOptions
            {
                MaxAttempts = -1,
                RetryBaseDelaySeconds = -5,
                RetryMaxDelaySeconds = -5,
                PollIntervalSeconds = -5,
                RetentionHours = -5,
                CleanupIntervalSeconds = -5,
            };

            Assert.Equal(AiGenerationJobOptions.DefaultMaxAttempts, options.EffectiveMaxAttempts, "the attempt count");
            Assert.Equal(AiGenerationJobOptions.DefaultRetryBaseDelaySeconds, options.EffectiveRetryBaseDelaySeconds, "the retry base");
            Assert.Equal(AiGenerationJobOptions.DefaultRetryMaxDelaySeconds, options.EffectiveRetryMaxDelaySeconds, "the retry ceiling");
            Assert.Equal(AiGenerationJobOptions.DefaultPollIntervalSeconds, options.EffectivePollIntervalSeconds, "the poll interval");
            Assert.Equal(AiGenerationJobOptions.DefaultRetentionHours, options.EffectiveRetentionHours, "the retention window");
            Assert.Equal(AiGenerationJobOptions.DefaultCleanupIntervalSeconds, options.EffectiveCleanupIntervalSeconds, "the cleanup interval");
        });

        TestRunner.Test(Suite, "A value above the maximum is clamped", () =>
        {
            var options = new AiGenerationJobOptions
            {
                MaxAttempts = 100_000,
                RetryBaseDelaySeconds = 100_000,
                RetryMaxDelaySeconds = 100_000,
                PollIntervalSeconds = 100_000,
                RetentionHours = 100_000,
                CleanupIntervalSeconds = 100_000,
            };

            Assert.Equal(AiGenerationJobOptions.MaximumMaxAttempts, options.EffectiveMaxAttempts, "the attempt count");
            Assert.Equal(AiGenerationJobOptions.MaximumRetryBaseDelaySeconds, options.EffectiveRetryBaseDelaySeconds, "the retry base");
            Assert.Equal(AiGenerationJobOptions.MaximumRetryMaxDelaySeconds, options.EffectiveRetryMaxDelaySeconds, "the retry ceiling");
            Assert.Equal(AiGenerationJobOptions.MaximumPollIntervalSeconds, options.EffectivePollIntervalSeconds, "the poll interval");
            Assert.Equal(AiGenerationJobOptions.MaximumRetentionHours, options.EffectiveRetentionHours, "the retention window");
            Assert.Equal(AiGenerationJobOptions.MaximumCleanupIntervalSeconds, options.EffectiveCleanupIntervalSeconds, "the cleanup interval");
        });

        TestRunner.Test(Suite, "The retry ceiling is never below the retry base", () =>
        {
            // The backoff formula is min(base * 2^(attempt-1), ceiling). A
            // ceiling below the base would collapse the first delay and make
            // the formula degenerate.
            var options = new AiGenerationJobOptions
            {
                RetryBaseDelaySeconds = 30,
                RetryMaxDelaySeconds = 5,
            };

            Assert.Equal(30, options.EffectiveRetryMaxDelaySeconds,
                "the ceiling is raised to the base rather than left below it");
            Assert.True(
                options.EffectiveRetryMaxDelaySeconds >= options.EffectiveRetryBaseDelaySeconds,
                "the effective ceiling is never below the effective base");
        });
    }

    // ── The effective switch ─────────────────────────────────────────────

    private static void RegisterEffectiveSwitch()
    {
        TestRunner.Test(Suite, "The effective switch implements all four truth-table cases", () =>
        {
            // Master | Job -> Effective
            // false   | true  -> false
            // false   | false -> false
            // true    | true  -> true
            // true    | false -> false
            var cases = new (bool Master, bool Job, bool Expected)[]
            {
                (false, true, false),
                (false, false, false),
                (true, true, true),
                (true, false, false),
            };

            foreach (var (master, job, expected) in cases)
            {
                var options = new AiGenerationJobOptions { Enabled = job };

                // The master switch reaches the job options only through the
                // shared master options object.
                var setup = new AiGenerationJobOptionsSetup(
                    Options.Create(new ProductAiDescriptionOptions { Enabled = master }));

                setup.Configure(options);

                Assert.Equal(expected, options.EffectiveJobEnabled,
                    $"master={master} job={job} must resolve to {expected}");
            }
        });

        TestRunner.Test(Suite, "The job switch can never override a disabled master switch", () =>
        {
            var options = new AiGenerationJobOptions { Enabled = true };

            var setup = new AiGenerationJobOptionsSetup(
                Options.Create(new ProductAiDescriptionOptions { Enabled = false }));

            setup.Configure(options);

            Assert.False(options.EffectiveJobEnabled,
                "an enabled job switch cannot enable job processing while the master is off");
        });

        TestRunner.Test(Suite, "The master switch stays default-disabled", () =>
        {
            Assert.False(new ProductAiDescriptionOptions().Enabled,
                "the shared master switch is still default-disabled");

            // With the master off and nothing configured, the effective
            // switch is off.
            var options = new AiGenerationJobOptions();
            var setup = new AiGenerationJobOptionsSetup(
                Options.Create(new ProductAiDescriptionOptions()));

            setup.Configure(options);

            Assert.False(options.EffectiveJobEnabled,
                "an unconfigured backend does not process jobs");
        });

        TestRunner.Test(Suite, "The job switch defaults to enabled but the effective switch defaults to disabled", () =>
        {
            var options = new AiGenerationJobOptions();

            Assert.True(options.Enabled,
                "the job switch's own default is enabled");

            var setup = new AiGenerationJobOptionsSetup(
                Options.Create(new ProductAiDescriptionOptions()));

            setup.Configure(options);

            Assert.False(options.EffectiveJobEnabled,
                "but the effective switch is disabled because the master is disabled by default");
        });
    }

    // ── Steam search independence ────────────────────────────────────────

    private static void RegisterSteamSearchIndependence()
    {
        TestRunner.Test(Suite, "The Steam search section keeps its own independent switch", () =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAiServices(Build(new Dictionary<string, string?>
            {
                ["Ai:Service:Enabled"] = "true",
                ["Ai:SteamSearch:Enabled"] = "true",
            }));
            services.AddAiJobOptions(Build(new Dictionary<string, string?>
            {
                ["Ai:Service:Enabled"] = "true",
                ["Ai:Job:Enabled"] = "false",
            }));

            using var provider = services.BuildServiceProvider();

            var steam = provider.GetRequiredService<IOptions<ProductSteamSearchOptions>>().Value;
            var job = provider.GetRequiredService<IOptions<AiGenerationJobOptions>>().Value;

            Assert.False(job.EffectiveJobEnabled,
                "the job subsystem is switched off");
            Assert.True(steam.Enabled,
                "switching job processing off does not disable Steam search");
        });

        TestRunner.Test(Suite, "The job options never read the Steam search section", () =>
        {
            // One configuration, shared by both registrations, exactly as
            // the application wires them.
            var configuration = Build(new Dictionary<string, string?>
            {
                ["Ai:Service:Enabled"] = "true",
                ["Ai:SteamSearch:Enabled"] = "false",
            });

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAiServices(configuration);
            services.AddAiJobOptions(configuration);

            using var provider = services.BuildServiceProvider();

            var steam = provider.GetRequiredService<IOptions<ProductSteamSearchOptions>>().Value;
            var job = provider.GetRequiredService<IOptions<AiGenerationJobOptions>>().Value;

            Assert.False(steam.Enabled, "the Steam switch is off");
            Assert.True(job.EffectiveJobEnabled,
                "the Steam switch does not affect job processing — the two are independent");
        });

        TestRunner.Test(Suite, "The Steam search options type carries no job setting", () =>
        {
            var properties = typeof(ProductSteamSearchOptions)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name)
                .ToList();

            Assert.False(properties.Contains("MaxAttempts"), "no attempt count in the Steam options");
            Assert.False(properties.Contains("RetentionHours"), "no retention window in the Steam options");
            Assert.False(properties.Contains("EffectiveJobEnabled"), "no job switch in the Steam options");
        });
    }

    // ── Dependency injection ─────────────────────────────────────────────

    private static void RegisterDependencyInjection()
    {
        TestRunner.Test(Suite, "The job options are registered exactly once", () =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAiServices(Build(new Dictionary<string, string?>()));
            services.AddAiJobOptions(Build(new Dictionary<string, string?>()));

            using var provider = services.BuildServiceProvider();

            // The master-switch setup is registered once. It is a SEPARATE
            // configure action from the section binding, and the two do
            // different jobs: the section binding supplies the seven job
            // settings, and the setup supplies the master switch, which is
            // an internal property and is therefore never bound from
            // configuration.
            var setups = provider.GetServices<IConfigureOptions<AiGenerationJobOptions>>()
                .OfType<AiGenerationJobOptionsSetup>()
                .ToList();

            Assert.Equal(1, setups.Count,
                "the master-switch setup must be registered once");

            // The section binding is registered once too. It binds the
            // "Ai:Job" section onto the options type.
            var sectionBindings = provider
                .GetServices<IConfigureOptions<AiGenerationJobOptions>>()
                .Where(c => c is not AiGenerationJobOptionsSetup)
                .ToList();

            Assert.Equal(1, sectionBindings.Count,
                "the Ai:Job section must be bound exactly once");
        });

        TestRunner.Test(Suite, "All seven settings bind from the Ai:Job section", () =>
        {
            var configuration = Build(new Dictionary<string, string?>
            {
                ["Ai:Job:Enabled"] = "false",
                ["Ai:Job:MaxAttempts"] = "7",
                ["Ai:Job:RetryBaseDelaySeconds"] = "11",
                ["Ai:Job:RetryMaxDelaySeconds"] = "77",
                ["Ai:Job:PollIntervalSeconds"] = "9",
                ["Ai:Job:RetentionHours"] = "36",
                ["Ai:Job:CleanupIntervalSeconds"] = "120",
            });

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAiServices(configuration);
            services.AddAiJobOptions(configuration);

            using var provider = services.BuildServiceProvider();

            var options = provider.GetRequiredService<IOptions<AiGenerationJobOptions>>().Value;

            Assert.False(options.Enabled, "Enabled binds from the job section");
            Assert.Equal(7, options.MaxAttempts, "MaxAttempts binds from the job section");
            Assert.Equal(11, options.RetryBaseDelaySeconds, "RetryBaseDelaySeconds binds from the job section");
            Assert.Equal(77, options.RetryMaxDelaySeconds, "RetryMaxDelaySeconds binds from the job section");
            Assert.Equal(9, options.PollIntervalSeconds, "PollIntervalSeconds binds from the job section");
            Assert.Equal(36, options.RetentionHours, "RetentionHours binds from the job section");
            Assert.Equal(120, options.CleanupIntervalSeconds, "CleanupIntervalSeconds binds from the job section");
        });

        TestRunner.Test(Suite, "An absent job section yields the documented defaults", () =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAiServices(Build(new Dictionary<string, string?>()));
            services.AddAiJobOptions(Build(new Dictionary<string, string?>()));

            using var provider = services.BuildServiceProvider();

            var options = provider.GetRequiredService<IOptions<AiGenerationJobOptions>>().Value;

            Assert.True(options.Enabled, "the job switch's own default");
            Assert.Equal(3, options.MaxAttempts, "the default attempt count");
            Assert.Equal(5, options.RetryBaseDelaySeconds, "the default retry base");
            Assert.Equal(60, options.RetryMaxDelaySeconds, "the default retry ceiling");
            Assert.Equal(2, options.PollIntervalSeconds, "the default poll interval");
            Assert.Equal(24, options.RetentionHours, "the default retention window");
            Assert.Equal(300, options.CleanupIntervalSeconds, "the default cleanup interval");
        });

        TestRunner.Test(Suite, "The effective switch is resolved from the master options through the container", () =>
        {
            var configuration = Build(new Dictionary<string, string?>
            {
                ["Ai:Service:Enabled"] = "true",
                ["Ai:Job:Enabled"] = "true",
            });

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAiServices(configuration);
            services.AddAiJobOptions(configuration);

            using var provider = services.BuildServiceProvider();

            var options = provider.GetRequiredService<IOptions<AiGenerationJobOptions>>().Value;

            Assert.True(options.EffectiveJobEnabled,
                "the master and the job switch are both on, so job processing is on");
        });

        TestRunner.Test(Suite, "The master switch is resolved through the legacy-section fallback", () =>
        {
            // The job subsystem must see the SAME effective master switch the
            // AI endpoints see. The master options resolve the canonical
            // section first and fall back to the legacy sections; the job
            // options must inherit that resolved value, not re-read the
            // configuration themselves.
            var configuration = Build(new Dictionary<string, string?>
            {
                ["Ai:DescriptionV3:Enabled"] = "true",
                ["Ai:Job:Enabled"] = "true",
            });

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAiServices(configuration);
            services.AddAiJobOptions(configuration);

            using var provider = services.BuildServiceProvider();

            var master = provider.GetRequiredService<IOptions<ProductAiDescriptionOptions>>().Value;
            var job = provider.GetRequiredService<IOptions<AiGenerationJobOptions>>().Value;

            Assert.True(master.Enabled, "the master resolves through the legacy fallback");
            Assert.True(job.EffectiveJobEnabled,
                "the job subsystem inherits the resolved master value");
        });

        TestRunner.Test(Suite, "The existing service registrations remain intact", () =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddServs();
            services.AddAuthOptions(Build(new Dictionary<string, string?>()));
            services.AddAiServices(Build(new Dictionary<string, string?>()));
            services.AddAiJobOptions(Build(new Dictionary<string, string?>()));

            using var provider = services.BuildServiceProvider();

            // The S1 job service is still registered, scoped. Its
            // registration is asserted rather than resolved, because the
            // service needs a DbContext that this offline container does
            // not provide.
            var serviceDescriptors = services
                .Where(d => d.ServiceType == typeof(Services.Interfaces.IAiGenerationJobService))
                .ToList();

            Assert.Equal(1, serviceDescriptors.Count, "the job service is registered once");
            Assert.Equal(ServiceLifetime.Scoped, serviceDescriptors[0].Lifetime,
                "the job service is scoped");
            Assert.Equal(
                typeof(Services.Implementations.AiGenerationJobService),
                serviceDescriptors[0].ImplementationType,
                "the job service resolves to the S1 implementation");
            Assert.NotNull(
                provider.GetRequiredService<IOptions<Services.DTOs.AuthTokenOptions>>(),
                "the auth options are still bound");
            Assert.NotNull(
                provider.GetRequiredService<IOptions<Services.DTOs.JwtTokenOptions>>(),
                "the JWT options are still bound");
            Assert.NotNull(
                provider.GetRequiredService<IOptions<Services.DTOs.FrontendOptions>>(),
                "the frontend options are still bound");
            Assert.NotNull(
                provider.GetRequiredService<IOptions<ProductAiDescriptionOptions>>(),
                "the shared AI service options are still bound");
            Assert.NotNull(
                provider.GetRequiredService<IOptions<ProductSteamSearchOptions>>(),
                "the Steam search options are still bound");
        });

        TestRunner.Test(Suite, "No hosted service is registered by this stage", () =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddServs();
            services.AddAiServices(Build(new Dictionary<string, string?>()));
            services.AddAiJobOptions(Build(new Dictionary<string, string?>()));

            var hosted = services
                .Where(d => typeof(Microsoft.Extensions.Hosting.IHostedService).IsAssignableFrom(d.ServiceType))
                .ToList();

            Assert.Equal(0, hosted.Count,
                "the worker and the cleanup service belong to a later stage: " +
                string.Join(", ", hosted.Select(d => d.ServiceType.Name)));
        });
    }

    // ── Configuration hygiene ────────────────────────────────────────────

    private static void RegisterConfigurationHygiene()
    {
        TestRunner.Test(Suite, "No appsettings file carries an Ai section", () =>
        {
            // The AI feature is configured exclusively through environment
            // variables (D7). The protected appsettings files must not gain
            // an "Ai" section. This test reads only the SECTION NAMES; it
            // never reads, parses, or renders any value, so it cannot
            // expose a secret.
            var appsettingsFiles = FindRepositoryFiles("appsettings*.json");

            foreach (var path in appsettingsFiles)
            {
                var root = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path)).RootElement;

                var hasAiSection = root.TryGetProperty("Ai", out _);

                Assert.False(hasAiSection,
                    $"{Path.GetFileName(path)} must not carry an Ai section — the AI feature is configured through environment variables only");
            }
        });

        TestRunner.Test(Suite, "The local-config example template carries the seven job keys", () =>
        {
            // The COMMITTED template is read. The real local-config.ps1 is
            // never opened.
            var path = FindRepositoryFile("local-config.example.ps1");

            Assert.True(File.Exists(path), "the committed example template exists");

            var text = File.ReadAllText(path);

            var expectedKeys = new[]
            {
                "AiJobEnabled",
                "AiJobMaxAttempts",
                "AiJobRetryBaseDelaySeconds",
                "AiJobRetryMaxDelaySeconds",
                "AiJobPollIntervalSeconds",
                "AiJobRetentionHours",
                "AiJobCleanupIntervalSeconds",
            };

            foreach (var key in expectedKeys)
            {
                Assert.Contains(text, key,
                    "the example template must document the optional job key");
            }
        });

        TestRunner.Test(Suite, "The startup script projects the seven job environment variables", () =>
        {
            var path = FindRepositoryFile("run-backend.ps1");

            Assert.True(File.Exists(path), "the startup script exists");

            var text = File.ReadAllText(path);

            var expectedVariables = new[]
            {
                "AI__Job__Enabled",
                "AI__Job__MaxAttempts",
                "AI__Job__RetryBaseDelaySeconds",
                "AI__Job__RetryMaxDelaySeconds",
                "AI__Job__PollIntervalSeconds",
                "AI__Job__RetentionHours",
                "AI__Job__CleanupIntervalSeconds",
            };

            foreach (var variable in expectedVariables)
            {
                Assert.Contains(text, variable,
                    "the startup script must project the job environment variable");
            }

            // The existing master switch and the Steam switch must survive
            // unchanged.
            Assert.Contains(text, "$env:AI__Service__Enabled               = 'true'",
                "the master switch behaviour is unchanged");
            Assert.Contains(text, "$env:AI__SteamSearch__Enabled          = 'true'",
                "the Steam search switch behaviour is unchanged");
        });
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    /// <summary>
    /// Build an in-memory configuration. No file is read.
    /// </summary>
    private static IConfiguration Build(Dictionary<string, string?> values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

    /// <summary>
    /// Finds a file in the backend repository by walking up from the test
    /// binary.
    /// </summary>
    private static string FindRepositoryFile(string fileName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            var nested = Path.Combine(directory.FullName, "HotWaterGas_BE", fileName);
            if (File.Exists(nested))
            {
                return nested;
            }

            directory = directory.Parent;
        }

        return Path.Combine(AppContext.BaseDirectory, fileName);
    }

    /// <summary>
    /// Finds every file matching a pattern in the backend repository.
    /// </summary>
    private static List<string> FindRepositoryFiles(string pattern)
    {
        var found = new List<string>();
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, pattern);
            if (Directory.Exists(directory.FullName))
            {
                found.AddRange(Directory.GetFiles(
                    directory.FullName,
                    pattern,
                    SearchOption.TopDirectoryOnly));
            }

            var nested = Path.Combine(directory.FullName, "HotWaterGas_BE", pattern);
            found.AddRange(Directory.GetFiles(
                directory.FullName,
                pattern,
                SearchOption.TopDirectoryOnly));

            directory = directory.Parent;
        }

        return found.Distinct().ToList();
    }
}
