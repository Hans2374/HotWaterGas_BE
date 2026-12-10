using HotWaterGas_BE.Tests;

namespace HotWaterGas_BE.IntegrationTests;

/// <summary>
/// The entry point of the opt-in PostgreSQL integration suite.
/// </summary>
/// <remarks>
/// <para>
/// <b>The suite is opt-in, and the default is "do not run".</b> It runs
/// only when <c>HWG_RUN_INTEGRATION_TESTS=1</c> is set AND
/// <c>HWG_INTEGRATION_TEST_CONNECTION</c> names a dedicated, disposable
/// test database. When either is missing the suite prints a clear
/// "skipped — not opted in" message, makes <b>no</b> network or database
/// connection attempt, and exits with code <c>0</c>.
/// </para>
/// <para>
/// <b>No new package.</b> The suite references only the production
/// <c>Services</c> and <c>Repos</c> projects, which already carry
/// Microsoft.EntityFrameworkCore and
/// Npgsql.EntityFrameworkCore.PostgreSQL at 8.0.8. The runner and the
/// assertions are linked from the offline harness rather than
/// reimplemented, so there is exactly one runner in the repository.
/// </para>
/// <para>
/// <b>Nothing sensitive is ever printed.</b> The connection string is
/// read from one environment variable, is never logged, and never
/// appears in a failure message. Only a redacted
/// <c>host/database</c> description is shown.
/// </para>
/// <para>
/// <b>The gate's own self-tests always run.</b> They need no database,
/// and they are what proves that a skipped suite is still a safe one.
/// </para>
/// </remarks>
public static class Program
{
    /// <summary>
    /// The process entry point.
    /// </summary>
    /// <param name="args">The command-line arguments. They are ignored.</param>
    /// <returns>
    /// 0 when every test that ran passed — including the case where the
    /// suite was skipped and only the gate's self-tests ran. 1 when a
    /// test failed or when the configured target was refused.
    /// </returns>
    public static async Task<int> Main(string[] args)
    {
        Console.WriteLine("HotWaterGas — PostgreSQL integration suite (S8)");
        Console.WriteLine(new string('═', 66));

        // ── The opt-in gate ────────────────────────────────────────────
        //
        // The gate is evaluated BEFORE anything else. Nothing below this
        // point opens a connection, and the gate itself is purely
        // textual: it parses and inspects a string, and it never dials.
        var gate = IntegrationGate.Evaluate(Environment.GetEnvironmentVariable);

        var refused = gate.Outcome == IntegrationGateOutcome.RefusedTarget;

        if (!gate.IsAllowed)
        {
            Console.WriteLine();
            Console.WriteLine(refused
                ? "REFUSED — the configured integration-test target was rejected."
                : "SKIPPED — the PostgreSQL integration suite is not opted in.");
            Console.WriteLine();
            Console.WriteLine($"  {gate.Reason}");
            Console.WriteLine();
            Console.WriteLine("  No database connection was attempted.");
        }
        else
        {
            Console.WriteLine($"  Target: {gate.TargetDescription}");
            Console.WriteLine(
                $"  Schema: {IntegrationGate.TestSchema} "
                + "(the application's public schema is never touched)");
        }

        Console.WriteLine(new string('═', 66));

        // ── The gate's own self-tests ───────────────────────────────────
        //
        // These always run. They need no database, and they are what
        // proves that a skipped suite is still a safe one.
        IntegrationGateTests.Register();

        // ── The database suites ─────────────────────────────────────────
        IntegrationSchema? schema = null;

        try
        {
            if (gate.IsAllowed)
            {
                schema = await IntegrationSchema.CreateAsync(gate.ConnectionString!);

                Console.WriteLine($"  The \"{schema.SchemaName}\" schema is installed.");

                JobClaimingTests.Register(schema);
                OneActiveJobPerAdminTests.Register(schema);
                JobLifecycleTests.Register(schema);
            }
            else
            {
                Console.WriteLine("  The PostgreSQL scenarios were NOT executed.");
            }

            Console.WriteLine(new string('═', 66));

            var exitCode = await TestRunner.RunAsync();

            if (schema is not null)
            {
                Console.WriteLine();
                Console.WriteLine($"  The \"{schema.SchemaName}\" schema is dropped.");
            }

            // A refusal is NOT a skip — the operator asked for the suite
            // to run and the configuration was rejected. It exits
            // non-zero so it can never be mistaken for a success.
            return refused || exitCode != 0 ? 1 : exitCode;
        }
        catch (Exception ex)
        {
            // The connection string is never part of the message. Npgsql
            // exception messages can carry the host and the database
            // name, both of which the gate already reported, and never a
            // credential.
            Console.WriteLine();
            Console.WriteLine("The integration suite could not run.");
            Console.WriteLine($"  {ex.GetType().Name}: {ex.Message}");
            Console.WriteLine();
            Console.WriteLine("  The suite failed closed. No application migration was applied.");
            Console.WriteLine(new string('═', 66));
            return 1;
        }
        finally
        {
            if (schema is not null)
            {
                // The cleanup runs after a failure too. It drops ONLY the
                // schema the suite created.
                await schema.DisposeAsync();
            }
        }
    }
}
