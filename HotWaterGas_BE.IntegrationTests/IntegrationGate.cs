using Npgsql;
using NpgsqlTypes;

namespace HotWaterGas_BE.IntegrationTests;

/// <summary>
/// The outcome of the opt-in gate and the connection-safety checks.
/// </summary>
public enum IntegrationGateOutcome
{
    /// <summary>The suite may run: it is opted in and the target passed the safety checks.</summary>
    Allowed,

    /// <summary>The suite is not opted in. No connection was attempted.</summary>
    NotOptedIn,

    /// <summary>The suite is opted in but the target was refused. No connection was attempted.</summary>
    RefusedTarget,
}

/// <summary>
/// The opt-in gate and the connection-safety checks for the integration
/// suite.
/// </summary>
/// <remarks>
/// <para>
/// <b>This type is the only place the suite's connection string comes
/// from.</b> It reads exactly one environment variable —
/// <c>HWG_INTEGRATION_TEST_CONNECTION</c> — and it never reads
/// <c>appsettings*.json</c>, <c>ConnectionStrings:DefaultConnection</c>,
/// <c>ProductionConnection</c>, or any other configuration source. The
/// suite therefore cannot drift onto the application's own database.
/// </para>
/// <para>
/// <b>Fail closed.</b> If the opt-in is present but the target cannot be
/// established as a dedicated test database, the suite refuses to run and
/// reports the reason. It never substitutes another connection string, and
/// it never falls back to a default.
/// </para>
/// <para>
/// <b>Nothing is logged.</b> The connection string is never written to
/// the console, to an exception message, or to a report. Only a
/// redacted description of the target — its host and its database name,
/// never its credentials — is ever shown.
/// </para>
/// </remarks>
public static class IntegrationGate
{
    /// <summary>The environment variable that opts the suite in.</summary>
    public const string OptInVariable = "HWG_RUN_INTEGRATION_TESTS";

    /// <summary>The environment variable that carries the connection string.</summary>
    public const string ConnectionVariable = "HWG_INTEGRATION_TEST_CONNECTION";

    /// <summary>The schema the suite creates and owns.</summary>
    public const string TestSchema = "h_wg_integration";

    /// <summary>
    /// The host fragments that identify a production target. A host that
    /// matches any of them is refused outright.
    /// </summary>
    /// <remarks>
    /// The Neon production endpoint is named explicitly. The others are
    /// the managed PostgreSQL providers whose production tiers are
    /// routinely mistaken for a disposable test instance.
    /// </remarks>
    private static readonly string[] ProductionHostMarkers =
    {
        "neon.tech",
        "aws.neon.tech",
        "-neon.",
        ".neon.tech",
        "rds.amazonaws.com",
        "rds.amazonaws.com.cn",
        "azure.com",
        "database.windows.com",
        "cloudsql",
        "digitaloceanspaces",
        "onrender.com",
        "railway.app",
        "supabase.co",
        "supabase.com",
        "elephantsql.com",
        "cockroachlabs.io",
    };

    /// <summary>
    /// The database-name fragments that identify a production target.
    /// </summary>
    private static readonly string[] ProductionDatabaseMarkers =
    {
        "hotwatergas",
        "hot_water_gas",
        "hotwatergasdb",
        "hotwatergasdb-prod",
        "production",
        "prod",
    };

    /// <summary>
    /// The outcome of the gate.
    /// </summary>
    public sealed class GateResult
    {
        /// <summary>Whether the suite may run.</summary>
        public required IntegrationGateOutcome Outcome { get; init; }

        /// <summary>The reason, safe to print. It never contains the connection string.</summary>
        public required string Reason { get; init; }

        /// <summary>
        /// The validated connection string. It is <c>null</c> unless the
        /// outcome is <see cref="IntegrationGateOutcome.Allowed"/>.
        /// </summary>
        public string? ConnectionString { get; init; }

        /// <summary>A redacted description of the target. Never carries a credential.</summary>
        public string TargetDescription { get; init; } = "none";

        /// <summary>Whether the suite may run.</summary>
        public bool IsAllowed => Outcome == IntegrationGateOutcome.Allowed;
    }

    /// <summary>
    /// Evaluates the opt-in gate and the connection-safety checks.
    /// </summary>
    /// <param name="environment">The environment reader. Injected so the checks are testable.</param>
    /// <returns>The gate's outcome.</returns>
    /// <remarks>
    /// No connection is attempted anywhere in this method. The checks are
    /// purely textual.
    /// </remarks>
    public static GateResult Evaluate(Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);

        // ── 1. The opt-in flag ────────────────────────────────────────
        var optIn = environment(OptInVariable);

        if (!string.Equals(optIn?.Trim(), "1", StringComparison.Ordinal))
        {
            return new GateResult
            {
                Outcome = IntegrationGateOutcome.NotOptedIn,
                Reason =
                    $"{OptInVariable} is not set to \"1\". "
                    + $"Set {OptInVariable}=1 AND {ConnectionVariable} to a dedicated, "
                    + "disposable test database to run the PostgreSQL integration suite.",
            };
        }

        // ── 2. The connection string ───────────────────────────────────
        var connectionString = environment(ConnectionVariable);

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return new GateResult
            {
                Outcome = IntegrationGateOutcome.NotOptedIn,
                Reason =
                    $"{ConnectionVariable} is missing or blank. "
                    + $"Set {OptInVariable}=1 AND {ConnectionVariable} to a dedicated, "
                    + "disposable test database to run the PostgreSQL integration suite.",
            };
        }

        // ── 3. Parse it ────────────────────────────────────────────────
        NpgsqlConnectionStringBuilder builder;

        try
        {
            builder = new NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (Exception ex)
        {
            return new GateResult
            {
                Outcome = IntegrationGateOutcome.RefusedTarget,
                Reason =
                    $"The value of {ConnectionVariable} is not a valid PostgreSQL "
                    + $"connection string ({ex.GetType().Name}). Refusing to run.",
            };
        }

        if (string.IsNullOrWhiteSpace(builder.Host))
        {
            return new GateResult
            {
                Outcome = IntegrationGateOutcome.RefusedTarget,
                Reason =
                    $"The value of {ConnectionVariable} names no host. "
                    + "Refusing to run against an unidentified target.",
            };
        }

        if (string.IsNullOrWhiteSpace(builder.Database))
        {
            return new GateResult
            {
                Outcome = IntegrationGateOutcome.RefusedTarget,
                Reason =
                    $"The value of {ConnectionVariable} names no database. "
                    + "Refusing to run against an unidentified target.",
            };
        }

        // The redacted description. It carries the host and the database
        // name — enough to identify the target to a human — and never the
        // username, the password, or any part of the connection string.
        var description = $"{builder.Host}/{builder.Database}";

        // ── 4. Refuse a known production host ──────────────────────────
        var host = builder.Host.ToLowerInvariant();

        foreach (var marker in ProductionHostMarkers)
        {
            if (host.Contains(marker, StringComparison.Ordinal))
            {
                return new GateResult
                {
                    Outcome = IntegrationGateOutcome.RefusedTarget,
                    Reason =
                        $"The configured target ({description}) matches a known production "
                        + $"host pattern (\"{marker}\"). Refusing to run: the integration suite "
                        + "must never touch a production database.",
                    TargetDescription = description,
                };
            }
        }

        // ── 5. Refuse a production-looking database name ───────────────
        var database = builder.Database.ToLowerInvariant();

        foreach (var marker in ProductionDatabaseMarkers)
        {
            if (database.Contains(marker, StringComparison.Ordinal))
            {
                return new GateResult
                {
                    Outcome = IntegrationGateOutcome.RefusedTarget,
                    Reason =
                        $"The configured target ({description}) has a database name that "
                        + $"matches a production pattern (\"{marker}\"). Refusing to run: the "
                        + "integration suite must never touch a production database.",
                    TargetDescription = description,
                };
            }
        }

        // ── 6. Require a dedicated, disposable database name ───────────
        //
        // The schema isolation already guarantees that the suite cannot
        // touch the application's own tables. This check adds the
        // complementary guarantee: that the DATABASE itself is one that
        // exists to be thrown away. A database whose name does not say it
        // is a test database is refused, because a mistyped variable must
        // not be able to point the suite at a real one.
        if (!LooksLikeADedicatedTestDatabase(builder.Database))
        {
            return new GateResult
            {
                Outcome = IntegrationGateOutcome.RefusedTarget,
                Reason =
                    $"The configured target ({description}) is not recognisable as a dedicated, "
                    + "disposable test database. The database name must contain \"test\" or "
                    + "\"integration\". Refusing to run.",
                TargetDescription = description,
            };
        }

        // ── 7. Pin the search path to the suite's own schema ───────────
        //
        // The search path is applied on EVERY connection, so every
        // statement the suite issues — including the ones the production
        // service issues, which name their tables without a schema
        // qualifier — resolves inside the dedicated schema and never
        // inside the application's `public` schema.
        builder.SearchPath = TestSchema;

        return new GateResult
        {
            Outcome = IntegrationGateOutcome.Allowed,
            Reason =
                $"The suite is opted in and the target ({description}) passed the "
                + "dedicated-test-database checks. All work happens inside the "
                + $"\"{TestSchema}\" schema.",
            ConnectionString = builder.ConnectionString,
            TargetDescription = description,
        };
    }

    /// <summary>
    /// Whether a database name is recognisable as a dedicated test
    /// database.
    /// </summary>
    /// <param name="databaseName">The configured database name.</param>
    /// <returns>True when the name identifies a disposable test database.</returns>
    private static bool LooksLikeADedicatedTestDatabase(string databaseName)
    {
        var name = databaseName.ToLowerInvariant();

        return name.Contains("test", StringComparison.Ordinal)
            || name.Contains("integration", StringComparison.Ordinal)
            || name.Contains("spec", StringComparison.Ordinal)
            || name.Contains("harness", StringComparison.Ordinal);
    }
}
