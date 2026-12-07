using HotWaterGas_BE.Config;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Services;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// A stand-in for the read-only schema probe.
/// </summary>
/// <remarks>
/// <para>
/// The probe is the seam between the startup decision and the database.
/// This stand-in lets the offline suite exercise every outcome of the
/// decision — present, missing, and unreachable — without a live
/// PostgreSQL instance.
/// </para>
/// <para>
/// It records whether it was asked to resolve at all, so a test can prove
/// that the check is <b>skipped</b> rather than merely returning a
/// benign answer when the AI job subsystem is disabled.
/// </para>
/// </remarks>
public sealed class FakeSchemaProbe : IAiGenerationJobSchemaProbe
{
    /// <summary>
    /// The fully qualified name the probe reports when it resolves the
    /// table.
    /// </summary>
    public string? ResolvedName { get; set; } = "public.\"AiGenerationJobs\"";

    /// <summary>
    /// When set, the probe throws this instead of resolving.
    /// </summary>
    public Exception? ExceptionToThrow { get; set; }

    /// <summary>How many times the probe was asked to resolve.</summary>
    public int CallCount { get; private set; }

    /// <inheritdoc />
    public Task<string?> ResolveAsync(CancellationToken cancellationToken = default)
    {
        CallCount++;

        if (ExceptionToThrow is not null)
        {
            throw ExceptionToThrow;
        }

        return Task.FromResult(ResolvedName);
    }
}

/// <summary>
/// The S3-1 suite: the startup schema check for the AI generation job
/// table.
/// </summary>
/// <remarks>
/// <para>
/// <b>Everything here runs offline.</b> No database is contacted, no
/// network call is made and no upstream service is reached. The suite
/// proves the startup DECISION — the four required outcomes and the
/// diagnostics they produce — rather than the behaviour of a live
/// PostgreSQL server. The database-specific part of the guarantee is
/// PostgreSQL's own <c>to_regclass</c> resolution semantics, which the
/// suite asserts as a property of the emitted statement rather than by
/// executing it.
/// </para>
/// <para>
/// The suite is organised as:
/// </para>
/// <list type="bullet">
/// <item><description>
/// The four required scenarios — present, missing, disabled, and an
/// unreachable database.
/// </description></item>
/// <item><description>
/// The gate's mapping of each outcome onto a startup decision, and the
/// distinctness of the two blocking diagnostics.
/// </description></item>
/// <item><description>
/// The read-only guarantee of the emitted statement, and the
/// search_path-respecting shape of it.
/// </description></item>
/// <item><description>
/// The wiring — the registration, the enabled/disabled switch, and the
/// absence of any write.
/// </description></item>
/// </list>
/// </remarks>
public static class AiGenerationJobSchemaCheckTests
{
    private const string Suite = "AI generation job schema check (S3-1 startup)";

    public static void Register()
    {
        RegisterRequiredScenarios();
        RegisterOutcomeMapping();
        RegisterReadOnlyGuarantee();
        RegisterWiring();
    }

    // ---------------------------------------------------------------------
    // 1-4. The four required scenarios
    // ---------------------------------------------------------------------

    private static void RegisterRequiredScenarios()
    {
        // ── Scenario 1: AI enabled + table exists → validation succeeds ──
        TestRunner.Test(Suite, "AI enabled and the table exists → the validation succeeds", async () =>
        {
            var probe = new FakeSchemaProbe
            {
                ResolvedName = "public.\"AiGenerationJobs\"",
            };

            var result = await CreateValidator(probe).CheckAsync();

            Assert.Equal(AiGenerationJobSchemaStatus.Present, result.Status,
                "the table resolved, so the check succeeded");
            Assert.True(result.IsPresent, "the result reports the table as present");
            Assert.Equal("public.\"AiGenerationJobs\"", result.ResolvedName,
                "the resolved name is reported back, so the operator can see which schema was used");
            Assert.Null(result.FailureDetail, "a successful check carries no failure detail");
        });

        // ── Scenario 2: AI enabled + table missing → clear failure ──
        TestRunner.Test(Suite, "AI enabled and the table is missing → the validation fails", async () =>
        {
            var probe = new FakeSchemaProbe
            {
                ResolvedName = null,
            };

            var result = await CreateValidator(probe).CheckAsync();

            Assert.Equal(AiGenerationJobSchemaStatus.Missing, result.Status,
                "the identifier did not resolve, so the table is reported missing");
            Assert.False(result.IsPresent, "the result does not report the table as present");
        });

        // ── Scenario 3: AI disabled + table missing → skipped ──
        TestRunner.Test(Suite, "AI disabled and the table is missing → the validation is skipped", async () =>
        {
            var probe = new FakeSchemaProbe
            {
                // The table is missing — but it must not matter, because
                // the check must not even run.
                ResolvedName = null,
            };

            var gate = CreateGate(probe, jobEnabled: false);

            var result = await gate.RunAsync();

            Assert.Equal(AiGenerationJobStartupOutcome.Skipped, result.Outcome,
                "the AI job subsystem is disabled, so the prerequisite does not apply");
            Assert.Equal(0, probe.CallCount,
                "the probe was never invoked: the check was skipped, not merely satisfied");
            Assert.False(result.IsBlocking, "a skipped check does not block startup");
            Assert.Null(
                AiGenerationJobStartupGate.CreateBlockingException(result),
                "a skipped check produces no startup exception");
        });

        // ── Scenario 4: database connection failure → distinct diagnostic ──
        TestRunner.Test(Suite, "The database is unreachable → the failure is not reported as a missing table", async () =>
        {
            var probe = new FakeSchemaProbe
            {
                ExceptionToThrow = new InvalidOperationException(
                    "Connection refused — the database is not listening."),
            };

            var result = await CreateValidator(probe).CheckAsync();

            Assert.Equal(AiGenerationJobSchemaStatus.Unreachable, result.Status,
                "a failed probe is a connection failure, not a missing table");
            Assert.NotEqual(AiGenerationJobSchemaStatus.Missing, result.Status,
                "the connection failure is not misclassified as a missing table");
            Assert.False(result.IsPresent, "the result does not report the table as present");
            Assert.Equal("InvalidOperationException", result.FailureDetail,
                "the failure detail names the exception type and carries no connection detail");
        });

        // The same scenario, one level up: the gate's blocking exception.
        TestRunner.Test(Suite, "The database is unreachable → the startup exception says so distinctly", async () =>
        {
            var probe = new FakeSchemaProbe
            {
                ExceptionToThrow = new InvalidOperationException(
                    "Connection refused — the database is not listening."),
            };

            var gate = CreateGate(probe, jobEnabled: true);

            var result = await gate.RunAsync();

            Assert.Equal(AiGenerationJobStartupOutcome.DatabaseUnreachable, result.Outcome,
                "the gate distinguishes an unreachable database from a missing table");
            Assert.True(result.IsBlocking, "an unreachable database blocks startup");

            var exception = AiGenerationJobStartupGate.CreateBlockingException(result);
            Assert.NotNull(exception, "the gate produces a startup exception");

            Assert.Contains(exception!.Message, "CONNECTION failure",
                "the diagnostic states that this is a connection failure, not a missing table");
            Assert.Contains(exception.Message, "not a missing table",
                "the diagnostic explicitly rules out the missing-table reading");
            Assert.DoesNotContain(exception.Message, "does not exist or does not resolve",
                "the diagnostic does not reuse the missing-table wording");
        });

        // The counterpart: the missing table's diagnostic must NOT claim to
        // be a connection failure.
        TestRunner.Test(Suite, "The table is missing → the startup exception does not claim a connection failure", async () =>
        {
            var probe = new FakeSchemaProbe
            {
                ResolvedName = null,
            };

            var gate = CreateGate(probe, jobEnabled: true);

            var result = await gate.RunAsync();

            Assert.Equal(AiGenerationJobStartupOutcome.MissingTable, result.Outcome,
                "the gate reports the missing table");
            Assert.True(result.IsBlocking, "a missing table blocks startup");

            var exception = AiGenerationJobStartupGate.CreateBlockingException(result);
            Assert.NotNull(exception, "the gate produces a startup exception");

            Assert.Contains(exception!.Message, "\"AiGenerationJobs\"",
                "the diagnostic identifies the missing prerequisite by name");
            Assert.Contains(exception.Message, "migration",
                "the diagnostic names the remedy, because the remedy is what the operator needs");
            Assert.DoesNotContain(exception.Message, "CONNECTION failure",
                "the missing-table diagnostic does not misreport itself as a connection failure");
        });
    }

    // ---------------------------------------------------------------------
    // The outcome mapping
    // ---------------------------------------------------------------------

    private static void RegisterOutcomeMapping()
    {
        TestRunner.Test(Suite, "The gate passes when the table resolves", async () =>
        {
            var probe = new FakeSchemaProbe
            {
                ResolvedName = "public.\"AiGenerationJobs\"",
            };

            var result = await CreateGate(probe, jobEnabled: true).RunAsync();

            Assert.Equal(AiGenerationJobStartupOutcome.Passed, result.Outcome,
                "the table resolved, so the gate passes");
            Assert.False(result.IsBlocking, "a passing gate does not block startup");
            Assert.Null(
                AiGenerationJobStartupGate.CreateBlockingException(result),
                "a passing gate produces no startup exception");
            Assert.Equal(1, probe.CallCount, "the probe was consulted exactly once");
        });

        TestRunner.Test(Suite, "A non-blocking outcome produces no startup exception", () =>
        {
            foreach (var outcome in new[]
                     {
                         AiGenerationJobStartupOutcome.Skipped,
                         AiGenerationJobStartupOutcome.Passed,
                     })
            {
                var exception = AiGenerationJobStartupGate.CreateBlockingException(
                    new AiGenerationJobStartupResult(outcome));

                Assert.Null(exception,
                    $"{outcome} must not produce a startup exception");
            }
        });

        TestRunner.Test(Suite, "Every blocking outcome produces a startup exception", () =>
        {
            foreach (var outcome in new[]
                     {
                         AiGenerationJobStartupOutcome.MissingTable,
                         AiGenerationJobStartupOutcome.DatabaseUnreachable,
                     })
            {
                var exception = AiGenerationJobStartupGate.CreateBlockingException(
                    new AiGenerationJobStartupResult(outcome));

                Assert.NotNull(exception,
                    $"{outcome} must produce a startup exception");
            }
        });

        TestRunner.Test(Suite, "The two blocking outcomes are distinguishable from one another", async () =>
        {
            var missing = await CreateGate(
                new FakeSchemaProbe { ResolvedName = null },
                jobEnabled: true).RunAsync();

            var unreachable = await CreateGate(
                new FakeSchemaProbe
                {
                    ExceptionToThrow = new InvalidOperationException("no route to host"),
                },
                jobEnabled: true).RunAsync();

            Assert.NotEqual(missing.Outcome, unreachable.Outcome,
                "the two blocking outcomes are distinct");

            var missingMessage =
                AiGenerationJobStartupGate.CreateBlockingException(missing)!.Message;
            var unreachableMessage =
                AiGenerationJobStartupGate.CreateBlockingException(unreachable)!.Message;

            Assert.NotEqual(missingMessage, unreachableMessage,
                "the two blocking outcomes produce different diagnostics");
        });

        TestRunner.Test(Suite, "The startup diagnostic carries no credential", async () =>
        {
            var probe = new FakeSchemaProbe
            {
                ExceptionToThrow = new InvalidOperationException(
                    "Failed to connect to 10.0.0.5:5432 — password authentication failed."),
            };

            var result = await CreateGate(probe, jobEnabled: true).RunAsync();

            var exception = AiGenerationJobStartupGate.CreateBlockingException(result);
            Assert.NotNull(exception, "the gate produces a startup exception");

            // The exception's own message must not reach the diagnostic.
            // The diagnostic names the exception TYPE only.
            Assert.DoesNotContain(exception!.Message, "10.0.0.5",
                "the diagnostic does not carry the host");
            Assert.DoesNotContain(exception.Message, "5432",
                "the diagnostic does not carry the port");
            Assert.DoesNotContain(exception.Message, "password",
                "the diagnostic does not carry the credential detail");
            Assert.Contains(exception.Message, "InvalidOperationException",
                "the diagnostic names the exception type instead");
        });

        TestRunner.Test(Suite, "A cancelled check propagates rather than becoming a schema failure", async () =>
        {
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            var probe = new CancellingProbe(cancellation.Token);

            await Assert.ThrowsAsync<OperationCanceledException>(
                () => CreateValidator(probe).CheckAsync(cancellation.Token),
                "a cancelled check is not a missing table and not a connection failure");
        });
    }

    // ---------------------------------------------------------------------
    // The read-only guarantee
    // ---------------------------------------------------------------------

    private static void RegisterReadOnlyGuarantee()
    {
        TestRunner.Test(Suite, "The emitted statement is a read-only catalog query", () =>
        {
            var sql = AiGenerationJobSchemaProbe.ResolutionSql;

            Assert.Contains(sql, "SELECT",
                "the statement is a SELECT");
            Assert.Contains(sql, "to_regclass",
                "the statement resolves the identifier through the catalog");

            foreach (var forbidden in new[] { "INSERT", "UPDATE", "DELETE", "CREATE", "DROP", "ALTER" })
            {
                Assert.DoesNotContain(sql, forbidden,
                    $"the statement contains no {forbidden}");
            }
        });

        TestRunner.Test(Suite, "The statement resolves the identifier through the search path", () =>
        {
            var sql = AiGenerationJobSchemaProbe.ResolutionSql;

            // The identifier is quoted, so PostgreSQL matches the exact
            // PascalCase name the application maps.
            Assert.Contains(sql, "'\"AiGenerationJobs\"'",
                "the statement resolves the exact quoted PascalCase identifier");
        });

        TestRunner.Test(Suite, "The statement hard-codes no schema", () =>
        {
            var sql = AiGenerationJobSchemaProbe.ResolutionSql;

            Assert.DoesNotContain(sql, "public",
                "the statement names no schema: the schema is discovered, not assumed");
            Assert.DoesNotContain(sql, "search_path",
                "the statement does not set the search_path: it uses the session's effective one");
        });

        TestRunner.Test(Suite, "The probe checks the very identifier the application maps", () =>
        {
            Assert.Equal("AiGenerationJobs", AiGenerationJobSchemaProbe.TableIdentifier,
                "the probe's identifier matches the EF Core mapping");

            // The application's own raw SQL refers to the same quoted
            // identifier, unqualified — so the probe checks the same thing
            // the job service resolves.
            var jobSql = File.ReadAllText(
                FindSource("Services/Implementations/AiGenerationJobSql.cs"));
            Assert.Contains(jobSql, "\"AiGenerationJobs\"",
                "the application's own SQL refers to the same quoted identifier");
        });

        TestRunner.Test(Suite, "The probe never calls a migration or a creator", () =>
        {
            var probeSource = StripComments(File.ReadAllText(
                FindSource("Services/Implementations/AiGenerationJobSchemaProbe.cs")));

            foreach (var forbidden in new[]
                     {
                         "Migrate(", "MigrateAsync(", "EnsureCreated", "EnsureDeleted",
                     })
            {
                Assert.DoesNotContain(probeSource, forbidden,
                    $"the probe never calls {forbidden}");
            }
        });

        TestRunner.Test(Suite, "The probe resolves the identifier twice and reads it once", () =>
        {
            var sql = AiGenerationJobSchemaProbe.ResolutionSql;

            // to_regclass appears twice: once for the name, once inside the
            // relation-kind predicate. Both are catalog reads.
            var occurrences = sql.Split("to_regclass").Length - 1;
            Assert.Equal(2, occurrences,
                "the statement resolves the identifier twice, both times as a catalog read");
        });

        TestRunner.Test(Suite, "The result row is materialisable by EF Core", () =>
        {
            // EF Core materialises the raw query into this type through a
            // compiled expression, which requires an accessible constructor
            // and accessible setters. A non-public type compiles and then
            // fails at the FIRST execution of the query — that is, at
            // startup, in production.
            var type = typeof(AiGenerationJobSchemaResolution);

            Assert.True(type.IsPublic, "the result row type is public");

            var constructor = type.GetConstructor(Type.EmptyTypes);
            Assert.NotNull(constructor, "the result row type has a parameterless constructor");

            foreach (var propertyName in new[] { "ResolvedName", "IsTable" })
            {
                var property = type.GetProperty(propertyName);
                Assert.NotNull(property, $"the result row type exposes {propertyName}");
                Assert.NotNull(property!.GetSetMethod(),
                    $"{propertyName} has an accessible setter");
            }
        });

        TestRunner.Test(Suite, "The result row's column aliases match its properties", () =>
        {
            // The raw query is not a LINQ query, so EF Core maps the result
            // by column name and the aliases must match the property names
            // exactly.
            var sql = AiGenerationJobSchemaProbe.ResolutionSql;

            Assert.Contains(sql, "\"ResolvedName\"", "the statement aliases the resolved name column");
            Assert.Contains(sql, "\"IsTable\"", "the statement aliases the relation-kind column");
        });
    }

    // ---------------------------------------------------------------------
    // The wiring
    // ---------------------------------------------------------------------

    private static void RegisterWiring()
    {
        TestRunner.Test(Suite, "The probe and the validator are registered as scoped", () =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddServs();

            var probes = services
                .Where(d => d.ServiceType == typeof(IAiGenerationJobSchemaProbe))
                .ToList();

            var validators = services
                .Where(d => d.ServiceType == typeof(IAiGenerationJobSchemaValidator))
                .ToList();

            Assert.Equal(1, probes.Count, "the probe is registered exactly once");
            Assert.Equal(1, validators.Count, "the validator is registered exactly once");

            Assert.Equal(ServiceLifetime.Scoped, probes[0].Lifetime,
                "the probe is scoped, because it depends on the scoped DbContext");
            Assert.Equal(ServiceLifetime.Scoped, validators[0].Lifetime,
                "the validator is scoped, for the same reason");
        });

        TestRunner.Test(Suite, "The gate reads the effective job switch", async () =>
        {
            // The master switch off must disable the gate even when the
            // job switch itself is on, because the gate reads the one
            // effective property the worker reads.
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAiServices(Build(new Dictionary<string, string?>
            {
                ["Ai:Service:Enabled"] = "false",
                ["Ai:Job:Enabled"] = "true",
            }));
            services.AddAiJobOptions(Build(new Dictionary<string, string?>
            {
                ["Ai:Service:Enabled"] = "false",
                ["Ai:Job:Enabled"] = "true",
            }));

            using var provider = services.BuildServiceProvider();

            var options = provider.GetRequiredService<IOptions<AiGenerationJobOptions>>().Value;

            Assert.False(options.EffectiveJobEnabled,
                "the effective switch is off because the master switch is off");
        });

        TestRunner.Test(Suite, "The gate and the worker agree on the effective switch", () =>
        {
            // The gate must not introduce a second rule. It reads
            // EffectiveJobEnabled, which is the same property the worker
            // reads at AiGenerationWorker.cs.
            var workerSource = File.ReadAllText(
                FindSource("HotWaterGas_BE/Background/AiGenerationWorker.cs"));

            Assert.Contains(workerSource, "EffectiveJobEnabled",
                "the worker reads the effective switch");
            Assert.Contains(
                File.ReadAllText(
                    FindSource("HotWaterGas_BE/Config/AiGenerationJobStartupGate.cs")),
                "EffectiveJobEnabled",
                "the gate reads the same effective switch");
        });

        TestRunner.Test(Suite, "The startup gate runs before the host serves", () =>
        {
            var program = File.ReadAllText(FindSource("HotWaterGas_BE/Program.cs"));

            var gateIndex = program.IndexOf("AiGenerationJobStartupGate", StringComparison.Ordinal);
            var runIndex = program.IndexOf("app.Run()", StringComparison.Ordinal);

            Assert.True(gateIndex > 0, "the program wires the startup gate");
            Assert.True(runIndex > 0, "the program runs the host");
            Assert.True(gateIndex < runIndex,
                "the gate is wired before app.Run(), so the check precedes the host serving");
        });
    }

    // ── Test doubles ─────────────────────────────────────────────────────

    /// <summary>
    /// A probe that always cancels, so the cancellation path can be
    /// exercised.
    /// </summary>
    private sealed class CancellingProbe : IAiGenerationJobSchemaProbe
    {
        private readonly CancellationToken _token;

        public CancellingProbe(CancellationToken token)
        {
            _token = token;
        }

        public Task<string?> ResolveAsync(CancellationToken cancellationToken = default)
        {
            _token.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<string?>(null);
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static AiGenerationJobSchemaValidator CreateValidator(IAiGenerationJobSchemaProbe probe) =>
        new(probe, NullLogger<AiGenerationJobSchemaValidator>.Instance);

    /// <summary>
    /// Builds a gate over a fake probe, with the effective job switch
    /// either on or off.
    /// </summary>
    /// <remarks>
    /// The effective switch is produced by the <b>production</b>
    /// registration — <c>AddAiServices</c> plus <c>AddAiJobOptions</c> —
    /// rather than by setting the internal master switch by hand, so the
    /// suite exercises the same resolution the application uses.
    /// </remarks>
    private static AiGenerationJobStartupGate CreateGate(
        IAiGenerationJobSchemaProbe probe,
        bool jobEnabled)
    {
        var configuration = Build(new Dictionary<string, string?>
        {
            ["Ai:Service:Enabled"] = jobEnabled ? "true" : "false",
            ["Ai:Job:Enabled"] = "true",
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAiServices(configuration);
        services.AddAiJobOptions(configuration);
        services.AddSingleton<IAiGenerationJobSchemaProbe>(probe);
        services.AddScoped<IAiGenerationJobSchemaValidator, AiGenerationJobSchemaValidator>();

        var provider = services.BuildServiceProvider();

        var gate = new AiGenerationJobStartupGate(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<AiGenerationJobOptions>>(),
            NullLogger<AiGenerationJobStartupGate>.Instance);

        return gate;
    }

    private static IConfiguration Build(Dictionary<string, string?> values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

    /// <summary>
    /// Strips the comments out of a source file, so an assertion about
    /// what the code <b>does</b> is not satisfied by a comment that
    /// merely mentions it.
    /// </summary>
    private static string StripComments(string source)
    {
        var withoutBlockComments = System.Text.RegularExpressions.Regex.Replace(
            source, @"/\*.*?\*/", string.Empty, System.Text.RegularExpressions.RegexOptions.Singleline);

        return System.Text.RegularExpressions.Regex.Replace(
            withoutBlockComments, @"//.*?$", string.Empty,
            System.Text.RegularExpressions.RegexOptions.Multiline);
    }

    /// <summary>
    /// Finds a source file in the backend repository.
    /// </summary>
    /// <param name="relativePath">
    /// The file's path relative to the repository root, for example
    /// <c>Services/Implementations/AiGenerationJobSql.cs</c>.
    /// </param>
    /// <remarks>
    /// The repository root is located by its solution file, so the lookup
    /// is unambiguous: the files under assertion live in different
    /// projects, and several of them share a file name with a file in the
    /// test project itself.
    /// </remarks>
    private static string FindSource(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "HotWaterGas_BE.sln")))
            {
                var candidate = Path.Combine(
                    directory.FullName,
                    relativePath.Replace('/', Path.DirectorySeparatorChar));

                if (File.Exists(candidate))
                {
                    return candidate;
                }

                throw new FileNotFoundException(
                    $"Could not locate {relativePath} under " + directory.FullName);
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException(
            $"Could not locate the repository root from " + AppContext.BaseDirectory);
    }
}
