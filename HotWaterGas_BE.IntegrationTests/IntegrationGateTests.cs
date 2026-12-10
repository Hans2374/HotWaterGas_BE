using HotWaterGas_BE.Tests;

namespace HotWaterGas_BE.IntegrationTests;

/// <summary>
/// The self-tests for the opt-in gate and the connection-safety checks.
/// </summary>
/// <remarks>
/// <para>
/// <b>These run even when the suite is skipped.</b> They assert the
/// property that matters most — that the suite refuses to connect to
/// anything it was not explicitly told to — and they need no database at
/// all, because every check in the gate is textual.
/// </para>
/// <para>
/// <b>Nothing here can leak a credential.</b> The tests use synthetic
/// connection strings, and no assertion prints one.
/// </para>
/// </remarks>
public static class IntegrationGateTests
{
    private const string Suite = "Integration suite — opt-in gate and connection safety";

    /// <summary>
    /// Registers the suite.
    /// </summary>
    public static void Register()
    {
        RegisterTheOptIn();
        RegisterTheProductionHostRefusal();
        RegisterTheFailClosedBehaviour();
        RegisterTheSchemaIsolation();
    }

    // ---------------------------------------------------------------------
    // The opt-in
    // ---------------------------------------------------------------------

    private static void RegisterTheOptIn()
    {
        TestRunner.Test(Suite, "The suite refuses to run when the opt-in flag is absent", () =>
        {
            var result = IntegrationGate.Evaluate(_ => null);

            Assert.Equal(
                IntegrationGateOutcome.NotOptedIn,
                result.Outcome,
                "the outcome");
            Assert.False(result.IsAllowed, "the suite is not allowed to run");
            Assert.Null(result.ConnectionString, "no connection string was produced");
            Assert.True(
                result.Reason.Contains("HWG_RUN_INTEGRATION_TESTS", StringComparison.Ordinal),
                "the reason names the opt-in variable");
        });

        TestRunner.Test(Suite, "The suite refuses to run when the opt-in flag is not \"1\"", () =>
        {
            foreach (var value in new[] { "0", "true", "yes", "2", "" })
            {
                var result = IntegrationGate.Evaluate(name =>
                    name == IntegrationGate.OptInVariable ? value : null);

                Assert.False(result.IsAllowed, $"the suite is refused for the opt-in value \"{value}\"");
            }
        });

        TestRunner.Test(Suite, "The suite refuses to run when the connection string is absent or blank", () =>
        {
            foreach (var value in new string?[] { null, "", "   ", "\t" })
            {
                var result = IntegrationGate.Evaluate(name =>
                    name == IntegrationGate.OptInVariable ? "1" : value);

                Assert.Equal(
                    IntegrationGateOutcome.NotOptedIn,
                    result.Outcome,
                    "the outcome for a blank connection string");
                Assert.False(result.IsAllowed, "the suite is not allowed to run");
                Assert.Null(result.ConnectionString, "no connection string was produced");
            }
        });

        TestRunner.Test(Suite, "The suite accepts an explicit opt-in to a dedicated test database", () =>
        {
            var result = IntegrationGate.Evaluate(name => name switch
            {
                IntegrationGate.OptInVariable => "1",
                IntegrationGate.ConnectionVariable =>
                    "Host=127.0.0.1;Port=55432;Database=hwg_integration_test;Username=postgres",
                _ => null,
            });

            Assert.True(result.IsAllowed, "the suite is allowed to run");
            Assert.NotNull(result.ConnectionString, "a connection string was produced");
        });
    }

    // ---------------------------------------------------------------------
    // The production-host refusal
    // ---------------------------------------------------------------------

    private static void RegisterTheProductionHostRefusal()
    {
        TestRunner.Test(Suite, "The suite refuses a Neon production host", () =>
        {
            var result = EvaluateAgainst("ep-mighty-river-123456.us-east-2.aws.neon.tech", "hwg_test");

            Assert.Equal(
                IntegrationGateOutcome.RefusedTarget,
                result.Outcome,
                "the Neon production host is refused");
            Assert.False(result.IsAllowed, "the suite is not allowed to run");
            Assert.Null(result.ConnectionString, "no connection string was produced");
            Assert.True(
                result.Reason.Contains("neon.tech", StringComparison.Ordinal),
                $"the reason names the refused pattern ({result.Reason})");
        });

        TestRunner.Test(Suite, "The suite refuses the known managed production hosts", () =>
        {
            var hosts = new[]
            {
                "ep-abc123.eu-west-1.aws.neon.tech",
                "mydb.abc123.us-east-1.rds.amazonaws.com",
                "myserver.database.windows.com",
                "myinstance.cloudsql.example.com",
                "myproject.supabase.co",
                "myapp.onrender.com",
                "myapp.railway.app",
                "db.abc123.elephantsql.com",
            };

            foreach (var host in hosts)
            {
                var result = EvaluateAgainst(host, "hwg_test");

                Assert.Equal(
                    IntegrationGateOutcome.RefusedTarget,
                    result.Outcome,
                    $"the host \"{host}\" is refused");
            }
        });

        TestRunner.Test(Suite, "The suite refuses a production database name", () =>
        {
            foreach (var database in new[] { "HotWaterGasDB", "hotwatergas_prod", "hotwatergas_production" })
            {
                var result = EvaluateAgainst("127.0.0.1", database);

                Assert.Equal(
                    IntegrationGateOutcome.RefusedTarget,
                    result.Outcome,
                    $"the database \"{database}\" is refused");
            }
        });

        TestRunner.Test(Suite, "The suite refuses a target whose database is not recognisably a test database", () =>
        {
            var result = EvaluateAgainst("127.0.0.1", "some_database");

            Assert.Equal(
                IntegrationGateOutcome.RefusedTarget,
                result.Outcome,
                "an unrecognisable database name is refused");
            Assert.True(
                result.Reason.Contains("dedicated", StringComparison.OrdinalIgnoreCase),
                $"the reason explains the requirement ({result.Reason})");
        });
    }

    // ---------------------------------------------------------------------
    // Failing closed
    // ---------------------------------------------------------------------

    private static void RegisterTheFailClosedBehaviour()
    {
        TestRunner.Test(Suite, "The suite refuses a connection string that names no host", () =>
        {
            var result = IntegrationGate.Evaluate(name => name switch
            {
                IntegrationGate.OptInVariable => "1",
                IntegrationGate.ConnectionVariable => "Database=hwg_test;Username=postgres",
                _ => null,
            });

            Assert.Equal(
                IntegrationGateOutcome.RefusedTarget,
                result.Outcome,
                "a hostless connection string is refused");
        });

        TestRunner.Test(Suite, "The suite refuses a connection string that names no database", () =>
        {
            var result = IntegrationGate.Evaluate(name => name switch
            {
                IntegrationGate.OptInVariable => "1",
                IntegrationGate.ConnectionVariable => "Host=127.0.0.1;Username=postgres",
                _ => null,
            });

            Assert.Equal(
                IntegrationGateOutcome.RefusedTarget,
                result.Outcome,
                "a databaseless connection string is refused");
        });

        TestRunner.Test(Suite, "The suite refuses a malformed connection string", () =>
        {
            var result = IntegrationGate.Evaluate(name => name switch
            {
                IntegrationGate.OptInVariable => "1",
                IntegrationGate.ConnectionVariable => "this is not a connection string at all",
                _ => null,
            });

            Assert.Equal(
                IntegrationGateOutcome.RefusedTarget,
                result.Outcome,
                "a malformed connection string is refused");
            Assert.Null(result.ConnectionString, "no connection string was produced");
        });

        TestRunner.Test(Suite, "The refusal messages never carry the connection string", () =>
        {
            var secret = "s3cr3t-password-value";

            var refused = IntegrationGate.Evaluate(name => name switch
            {
                IntegrationGate.OptInVariable => "1",
                IntegrationGate.ConnectionVariable =>
                    $"Host=ep-abc.us-east-2.aws.neon.tech;Database=hwg_test;Password={secret}",
                _ => null,
            });

            Assert.True(
                !refused.Reason.Contains(secret, StringComparison.Ordinal),
                "the refusal reason carries no password");

            Assert.True(
                !refused.TargetDescription.Contains(secret, StringComparison.Ordinal),
                "the target description carries no password");

            // The description identifies the target to a human without
            // exposing a credential.
            Assert.True(
                refused.TargetDescription.Contains("neon.tech", StringComparison.Ordinal),
                $"the target description names the host ({refused.TargetDescription})");

            Assert.False(
                refused.TargetDescription.Contains("Username", StringComparison.OrdinalIgnoreCase),
                "the target description names no username");

            Assert.False(
                refused.TargetDescription.Contains("Password", StringComparison.OrdinalIgnoreCase),
                "the target description names no password");
        });

        TestRunner.Test(Suite, "The gate never reads a connection string from anywhere but the one variable", () =>
        {
            // The gate asks the environment for values BY NAME. It must
            // only ever ask for the two variables it is documented to
            // read, and it must never fall back to a configuration
            // source such as appsettings*.json.
            //
            // Note the short-circuit: when the opt-in flag is absent the
            // gate returns immediately and never even looks for a
            // connection string. That is deliberate — there is no reason
            // to touch the connection variable when the suite will not
            // run.
            var askedWithoutOptIn = new List<string>();

            IntegrationGate.Evaluate(name =>
            {
                askedWithoutOptIn.Add(name);
                return null;
            });

            Assert.Equal(
                1,
                askedWithoutOptIn.Distinct().Count(),
                $"without the opt-in, the gate reads one variable (it read: {string.Join(", ", askedWithoutOptIn.Distinct())})");

            Assert.True(
                askedWithoutOptIn.Contains(IntegrationGate.OptInVariable),
                "the variable it reads is the opt-in variable");

            var askedWithOptIn = new List<string>();

            IntegrationGate.Evaluate(name =>
            {
                askedWithOptIn.Add(name);
                return name == IntegrationGate.OptInVariable ? "1" : null;
            });

            Assert.True(
                askedWithOptIn.Contains(IntegrationGate.OptInVariable),
                "the gate reads the opt-in variable");

            Assert.True(
                askedWithOptIn.Contains(IntegrationGate.ConnectionVariable),
                "the gate reads the connection variable");

            Assert.Equal(
                2,
                askedWithOptIn.Distinct().Count(),
                $"the gate reads exactly two variables (it read: {string.Join(", ", askedWithOptIn.Distinct())})");

            foreach (var name in askedWithOptIn.Distinct())
            {
                Assert.True(
                    name.StartsWith("HWG_", StringComparison.Ordinal),
                    $"the gate reads only HWG_-prefixed variables (it read \"{name}\")");
            }
        });
    }

    // ---------------------------------------------------------------------
    // The schema isolation
    // ---------------------------------------------------------------------

    private static void RegisterTheSchemaIsolation()
    {
        TestRunner.Test(Suite, "The suite's schema is a dedicated, disposable namespace", () =>
        {
            Assert.Equal(
                "h_wg_integration",
                IntegrationGate.TestSchema,
                "the dedicated schema name");

            Assert.NotEqual(
                "public",
                IntegrationGate.TestSchema,
                "the suite never works in the application's schema");
        });

        TestRunner.Test(Suite, "An allowed target is pinned to the dedicated schema", () =>
        {
            var result = EvaluateAgainst("127.0.0.1", "hwg_integration_test");

            Assert.True(result.IsAllowed, "the target is allowed");

            // The search path is applied on EVERY connection, so the
            // production service's unqualified table references resolve
            // inside the dedicated schema.
            Assert.True(
                result.ConnectionString!.Contains(
                    IntegrationGate.TestSchema,
                    StringComparison.Ordinal),
                $"the connection string pins the search path to the dedicated schema ({result.ConnectionString})");
        });
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    /// <summary>
    /// Evaluates the gate against a synthetic target.
    /// </summary>
    /// <param name="host">The synthetic host.</param>
    /// <param name="database">The synthetic database name.</param>
    /// <returns>The gate's outcome.</returns>
    private static IntegrationGate.GateResult EvaluateAgainst(string host, string database)
    {
        return IntegrationGate.Evaluate(name => name switch
        {
            IntegrationGate.OptInVariable => "1",
            IntegrationGate.ConnectionVariable =>
                $"Host={host};Database={database};Username=tester;Password=not-a-real-secret",
            _ => null,
        });
    }
}
