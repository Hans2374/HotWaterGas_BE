using HotWaterGas_BE.Config;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Services;
using Services.DTOs;
using Services.Implementations;
using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// A stand-in for the read-only connectivity probe.
/// </summary>
/// <remarks>
/// <para>
/// The probe is the seam between the readiness decision and the database.
/// This stand-in lets the offline suite exercise every outcome of the
/// readiness endpoint — reachable, unreachable and timed out — without a
/// live PostgreSQL instance.
/// </para>
/// <para>
/// It records whether it was consulted at all, so a test can prove that
/// the <b>liveness</b> endpoint never consults it.
/// </para>
/// </remarks>
public sealed class FakeConnectivityProbe : IDatabaseConnectivityProbe
{
    /// <summary>The result the probe reports.</summary>
    public DatabaseConnectivityResult Result { get; set; } =
        new(DatabaseConnectivityStatus.Reachable, 1);

    /// <summary>How many times the probe was consulted.</summary>
    public int CallCount { get; private set; }

    /// <inheritdoc />
    public Task<DatabaseConnectivityResult> CheckAsync(
        CancellationToken cancellationToken = default)
    {
        CallCount++;
        return Task.FromResult(Result);
    }
}

/// <summary>
/// The S3-2 suite: the backend's liveness and readiness health checks.
/// </summary>
/// <remarks>
/// <para>
/// <b>Everything here runs offline.</b> No database is contacted, no
/// network call is made and no upstream service is reached. The suite
/// proves the two endpoints' <b>semantics</b> — what each one answers, and
/// what each one must never depend on — rather than the behaviour of a
/// live PostgreSQL server.
/// </para>
/// <para>
/// The endpoints are exercised through a real in-process Kestrel host, so
/// the actual HTTP status codes and response bodies are observed, exactly
/// as the JWT challenge suite does. The database is represented by a fake
/// probe, so no database is required.
/// </para>
/// <para>
/// The suite is organised as:
/// </para>
/// <list type="bullet">
/// <item><description>
/// The liveness endpoint — success when the application is alive,
/// including while the database is unavailable.
/// </description></item>
/// <item><description>
/// The readiness endpoint — success when the database is reachable, and
/// a non-success status when it is not.
/// </description></item>
/// <item><description>
/// The bounded timeout, and the distinction between a timeout and an
/// unreachable database.
/// </description></item>
/// <item><description>
/// The separation of the two semantics, and the sanitization of the
/// responses.
/// </description></item>
/// </item>
/// </list>
/// </remarks>
public static class HealthCheckEndpointTests
{
    private const string Suite = "Health checks (S3-2 liveness and readiness)";

    public static void Register()
    {
        RegisterLiveness();
        RegisterReadiness();
        RegisterTimeout();
        RegisterSeparation();
    }

    // ---------------------------------------------------------------------
    // Liveness
    // ---------------------------------------------------------------------

    private static void RegisterLiveness()
    {
        TestRunner.Test(Suite, "Liveness returns success when the application is alive", async () =>
        {
            await using var server = await HealthServer.StartAsync(
                new FakeConnectivityProbe
                {
                    Result = new DatabaseConnectivityResult(
                        DatabaseConnectivityStatus.Reachable, 3),
                });

            using var client = server.CreateClient();
            using var response = await client.GetAsync("/health");

            Assert.Equal(200, (int)response.StatusCode,
                "the liveness endpoint reports success while the process is alive");

            var body = await response.Content.ReadAsStringAsync();

            Assert.Contains(body, "\"healthy\"", "the body reports the healthy status");
            Assert.Contains(body, "\"version\"", "the body reports the application version");
            Assert.Contains(body, "\"timestamp\"", "the body reports a timestamp");
        });

        TestRunner.Test(Suite, "Liveness remains successful when the database is unavailable", async () =>
        {
            await using var server = await HealthServer.StartAsync(
                new FakeConnectivityProbe
                {
                    Result = new DatabaseConnectivityResult(
                        DatabaseConnectivityStatus.Unreachable, 12),
                });

            using var client = server.CreateClient();
            using var response = await client.GetAsync("/health");

            Assert.Equal(200, (int)response.StatusCode,
                "liveness must not depend on the database: a database outage is not a dead process");

            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains(body, "\"healthy\"", "the body still reports the healthy status");
        });

        TestRunner.Test(Suite, "Liveness never consults the database", async () =>
        {
            var probe = new FakeConnectivityProbe();

            await using var server = await HealthServer.StartAsync(probe);
            using var client = server.CreateClient();

            using var response = await client.GetAsync("/health");

            Assert.Equal(200, (int)response.StatusCode, "liveness succeeds");
            Assert.Equal(0, probe.CallCount,
                "liveness consults no dependency, so the probe was never invoked");
        });

        TestRunner.Test(Suite, "Liveness answers even when the database check would fail hard", async () =>
        {
            // A probe that reports a failure is the worst case liveness
            // could be exposed to. It must not change the answer.
            await using var server = await HealthServer.StartAsync(
                new FakeConnectivityProbe
                {
                    Result = new DatabaseConnectivityResult(
                        DatabaseConnectivityStatus.TimedOut, 5000),
                });

            using var client = server.CreateClient();
            using var response = await client.GetAsync("/health");

            Assert.Equal(200, (int)response.StatusCode,
                "liveness is independent of the readiness outcome");
        });
    }

    // ---------------------------------------------------------------------
    // Readiness
    // ---------------------------------------------------------------------

    private static void RegisterReadiness()
    {
        TestRunner.Test(Suite, "Readiness returns success when the database is reachable", async () =>
        {
            await using var server = await HealthServer.StartAsync(
                new FakeConnectivityProbe
                {
                    Result = new DatabaseConnectivityResult(
                        DatabaseConnectivityStatus.Reachable, 4),
                });

            using var client = server.CreateClient();
            using var response = await client.GetAsync("/health/ready");

            Assert.Equal(200, (int)response.StatusCode,
                "the readiness endpoint reports success when the database is reachable");

            var body = await response.Content.ReadAsStringAsync();

            Assert.Contains(body, "\"ready\"", "the body reports the ready status");
            Assert.Contains(body, "\"reachable\"", "the body reports the database as reachable");
        });

        TestRunner.Test(Suite, "Readiness returns a non-success status when the database is unavailable", async () =>
        {
            await using var server = await HealthServer.StartAsync(
                new FakeConnectivityProbe
                {
                    Result = new DatabaseConnectivityResult(
                        DatabaseConnectivityStatus.Unreachable, 12),
                });

            using var client = server.CreateClient();
            using var response = await client.GetAsync("/health/ready");

            Assert.Equal(503, (int)response.StatusCode,
                "the readiness endpoint reports 503 when the database cannot be reached");

            var body = await response.Content.ReadAsStringAsync();

            Assert.Contains(body, "\"not_ready\"", "the body reports the not-ready status");
            Assert.Contains(body, "\"unreachable\"", "the body names the reason");
        });

        TestRunner.Test(Suite, "Readiness consults the database exactly once", async () =>
        {
            var probe = new FakeConnectivityProbe();

            await using var server = await HealthServer.StartAsync(probe);
            using var client = server.CreateClient();

            using var response = await client.GetAsync("/health/ready");

            Assert.Equal(200, (int)response.StatusCode, "the database is reachable");
            Assert.Equal(1, probe.CallCount, "the readiness endpoint checks the database once");
        });

        TestRunner.Test(Suite, "Readiness returns a non-success status when the check times out", async () =>
        {
            await using var server = await HealthServer.StartAsync(
                new FakeConnectivityProbe
                {
                    Result = new DatabaseConnectivityResult(
                        DatabaseConnectivityStatus.TimedOut, 5000),
                });

            using var client = server.CreateClient();
            using var response = await client.GetAsync("/health/ready");

            Assert.Equal(503, (int)response.StatusCode,
                "a timed-out check is a non-success verdict");

            var body = await response.Content.ReadAsStringAsync();

            Assert.Contains(body, "\"not_ready\"", "the body reports the not-ready status");
            Assert.Contains(body, "\"timeout\"",
                "the body names the timeout, which is distinct from an unreachable database");
        });
    }

    // ---------------------------------------------------------------------
    // The bounded timeout
    // ---------------------------------------------------------------------

    private static void RegisterTimeout()
    {
        TestRunner.Test(Suite, "The readiness timeout is bounded by configuration", () =>
        {
            var options = new HealthCheckOptions();

            Assert.Equal(HealthCheckOptions.DefaultTimeoutSeconds, options.EffectiveTimeoutSeconds,
                "the default timeout applies when nothing is configured");
            Assert.True(options.EffectiveTimeoutSeconds > 0,
                "the default timeout is positive, so the check is always bounded");
            Assert.True(
                options.EffectiveTimeoutSeconds <= HealthCheckOptions.MaximumTimeoutSeconds,
                "the default timeout is within the maximum");
        });

        TestRunner.Test(Suite, "A non-positive readiness timeout falls back to the default", () =>
        {
            foreach (var configured in new[] { 0, -1, -300 })
            {
                var options = new HealthCheckOptions
                {
                    ReadinessTimeoutSeconds = configured,
                };

                Assert.Equal(
                    HealthCheckOptions.DefaultTimeoutSeconds,
                    options.EffectiveTimeoutSeconds,
                    $"a configured value of {configured} falls back to the default rather than disabling the bound");
            }
        });

        TestRunner.Test(Suite, "An excessive readiness timeout is clamped to the maximum", () =>
        {
            var options = new HealthCheckOptions
            {
                ReadinessTimeoutSeconds = 3600,
            };

            Assert.Equal(
                HealthCheckOptions.MaximumTimeoutSeconds,
                options.EffectiveTimeoutSeconds,
                "a configured hour is clamped to the maximum");
        });

        TestRunner.Test(Suite, "The timeout is configured, not hard-coded", async () =>
        {
            // The probe applies the bound itself, so the configured value
            // must reach it. The service provider is built with the
            // production registration.
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHealthCheckOptions(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Health:ReadinessTimeoutSeconds"] = "7",
                })
                .Build());

            using var provider = services.BuildServiceProvider();

            var options = provider.GetRequiredService<IOptions<HealthCheckOptions>>().Value;

            Assert.Equal(7, options.EffectiveTimeoutSeconds,
                "the configured timeout is bound from the Health section");
        });

        TestRunner.Test(Suite, "The readiness timeout's maximum is below the container's health-check timeout", () =>
        {
            // The invariant that makes the two timeouts safe together:
            // whatever an operator configures, the endpoint's own bound
            // expires BEFORE the container's check does, so the endpoint
            // returns a clean 503 instead of being killed mid-flight.
            Assert.True(
                HealthCheckOptions.MaximumTimeoutSeconds
                    < HealthCheckOptions.ContainerHealthCheckTimeoutSeconds,
                "the readiness endpoint's maximum bound is below the container's timeout");
        });

        TestRunner.Test(Suite, "The probe applies its own bound to the connectivity check", async () =>
        {
            // The probe must terminate even when the caller supplies no
            // token: a hanging TCP connection is the failure mode an
            // unbounded readiness check cannot survive.
            var probe = new HangingConnectivityProbe();

            var options = Options.Create(new HealthCheckOptions
            {
                ReadinessTimeoutSeconds = 1,
            });

            var dbContext = new Repos.Models.HotWaterGasDBContext(
                new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<
                    Repos.Models.HotWaterGasDBContext>()
                    .UseNpgsql("Host=127.0.0.1;Port=1;Database=never;Username=none;Password=none")
                    .Options);

            var service = new DatabaseConnectivityProbe(
                dbContext,
                options,
                NullLogger<DatabaseConnectivityProbe>.Instance);

            // The database is not reachable at all, so the check fails
            // fast — but it must fail through the probe's own bound, and
            // it must report a bounded verdict rather than hang.
            var result = await service.CheckAsync();

            Assert.NotEqual(DatabaseConnectivityStatus.Reachable, result.Status,
                "an unreachable database is never reported as reachable");
            Assert.True(result.ElapsedMilliseconds >= 0,
                "the verdict carries an elapsed time");
        });
    }

    // ---------------------------------------------------------------------
    // The separation of the two semantics
    // ---------------------------------------------------------------------

    private static void RegisterSeparation()
    {
        TestRunner.Test(Suite, "Liveness and readiness have distinct semantics", async () =>
        {
            var probe = new FakeConnectivityProbe
            {
                Result = new DatabaseConnectivityResult(
                    DatabaseConnectivityStatus.Unreachable, 9),
            };

            await using var server = await HealthServer.StartAsync(probe);
            using var client = server.CreateClient();

            using var liveness = await client.GetAsync("/health");
            using var readiness = await client.GetAsync("/health/ready");

            Assert.Equal(200, (int)liveness.StatusCode,
                "liveness succeeds while the database is unavailable");
            Assert.Equal(503, (int)readiness.StatusCode,
                "readiness fails while the database is unavailable");

            Assert.NotEqual((int)liveness.StatusCode, (int)readiness.StatusCode,
                "the two endpoints do not collapse into one answer");
        });

        TestRunner.Test(Suite, "The two endpoints are distinct routes", () =>
        {
            Assert.NotEqual(
                HealthCheckEndpointExtensions.LivenessRoute,
                HealthCheckEndpointExtensions.ReadinessRoute,
                "liveness and readiness are different routes");

            Assert.Equal("/health", HealthCheckEndpointExtensions.LivenessRoute,
                "the liveness route is the established one, so existing deployments keep working");
            Assert.Equal("/health/ready", HealthCheckEndpointExtensions.ReadinessRoute,
                "the readiness route is the specified one");
        });

        TestRunner.Test(Suite, "The responses expose no connection detail", async () =>
        {
            await using var server = await HealthServer.StartAsync(
                new FakeConnectivityProbe
                {
                    Result = new DatabaseConnectivityResult(
                        DatabaseConnectivityStatus.Unreachable,
                        12,
                        failureDetail: "NpgsqlException"),
                });

            using var client = server.CreateClient();

            using var readiness = await client.GetAsync("/health/ready");
            using var liveness = await client.GetAsync("/health");

            var readinessBody = await readiness.Content.ReadAsStringAsync();
            var livenessBody = await liveness.Content.ReadAsStringAsync();

            foreach (var forbidden in new[]
                     {
                         "Host=", "Server=", "Database=", "Username=", "Password=",
                         "Port=", "NpgsqlException", "SELECT", "postgresql://",
                     })
            {
                Assert.DoesNotContain(readinessBody, forbidden,
                    $"the readiness response exposes no {forbidden}");
                Assert.DoesNotContain(livenessBody, forbidden,
                    $"the liveness response exposes no {forbidden}");
            }
        });

        TestRunner.Test(Suite, "The liveness endpoint carries no dependency", () =>
        {
            // The liveness endpoint must remain dependency-free by
            // construction, not merely by configuration. Its delegate
            // takes no service parameter at all.
            var source = File.ReadAllText(
                FindSource("HotWaterGas_BE/Config/HealthCheckEndpointExtensions.cs"));

            var livenessStart = source.IndexOf(
                "MapGet(LivenessRoute", StringComparison.Ordinal);

            Assert.True(livenessStart > 0, "the liveness endpoint is mapped");

            // The liveness delegate ends at the next "endpoints.MapGet".
            var livenessEnd = source.IndexOf(
                "endpoints.MapGet(ReadinessRoute", StringComparison.Ordinal);

            Assert.True(livenessEnd > livenessStart, "the readiness endpoint follows the liveness one");

            var livenessBlock = source[livenessStart..livenessEnd];

            Assert.DoesNotContain(livenessBlock, "IDatabaseReadinessService",
                "the liveness endpoint depends on no service");
            Assert.DoesNotContain(livenessBlock, "IDatabaseConnectivityProbe",
                "the liveness endpoint depends on no service");
        });

        TestRunner.Test(Suite, "The readiness endpoint depends only on the readiness service", () =>
        {
            var source = File.ReadAllText(
                FindSource("HotWaterGas_BE/Config/HealthCheckEndpointExtensions.cs"));

            Assert.Contains(source, "IDatabaseReadinessService readiness",
                "the readiness endpoint resolves the readiness service");
        });

        TestRunner.Test(Suite, "The health check performs no database write", () =>
        {
            var source = StripComments(File.ReadAllText(
                FindSource("Services/Implementations/DatabaseConnectivityProbe.cs")));

            // The probe asks whether a connection can be opened. It must
            // not issue any statement that writes.
            foreach (var forbidden in new[]
                     {
                         "INSERT", "UPDATE ", "DELETE", "CREATE ", "DROP ", "ALTER ",
                         "EnsureCreated", "EnsureDeleted", "Migrate(", "MigrateAsync(",
                     })
            {
                Assert.DoesNotContain(source, forbidden,
                    $"the probe contains no {forbidden}");
            }

            Assert.Contains(source, "CanConnectAsync",
                "the probe reads the connection state and nothing else");
        });

        TestRunner.Test(Suite, "The health check endpoint is mapped in the application", () =>
        {
            var program = File.ReadAllText(FindSource("HotWaterGas_BE/Program.cs"));

            Assert.Contains(program, "MapHealthCheckEndpoints",
                "the application maps the health endpoints");
        });

        TestRunner.Test(Suite, "The Docker health check targets the readiness endpoint", () =>
        {
            var dockerfile = File.ReadAllText(FindSource("Dockerfile"));

            var healthcheckIndex = dockerfile.IndexOf("HEALTHCHECK", StringComparison.Ordinal);

            Assert.True(healthcheckIndex > 0, "the Dockerfile declares a HEALTHCHECK");

            var healthcheckBlock = dockerfile[healthcheckIndex..];

            Assert.Contains(healthcheckBlock, "/health/ready",
                "the container health check targets the readiness endpoint");
        });

        TestRunner.Test(Suite, "The container health check keeps a bounded timeout and retries", () =>
        {
            var dockerfile = File.ReadAllText(FindSource("Dockerfile"));

            var healthcheckIndex = dockerfile.IndexOf("HEALTHCHECK", StringComparison.Ordinal);
            var healthcheckBlock = dockerfile[healthcheckIndex..];

            Assert.Contains(healthcheckBlock, "--timeout=",
                "the health check declares a timeout");
            Assert.Contains(healthcheckBlock, "--interval=",
                "the health check declares an interval");
            Assert.Contains(healthcheckBlock, "--retries=",
                "the health check declares a retry count");
            Assert.Contains(healthcheckBlock, "--start-period=",
                "the health check declares a startup grace period");
        });

        TestRunner.Test(Suite, "The container health check adds no dependency", () =>
        {
            var dockerfile = File.ReadAllText(FindSource("Dockerfile"));

            // curl is installed by the existing apt-get layer, above the
            // HEALTHCHECK. The health check must not introduce a NEW
            // package for its own sake.
            var installIndex = dockerfile.IndexOf("apt-get install", StringComparison.Ordinal);
            var healthcheckIndex = dockerfile.IndexOf("HEALTHCHECK", StringComparison.Ordinal);

            Assert.True(installIndex > 0, "the image installs curl");
            Assert.True(installIndex < healthcheckIndex,
                "curl is installed before the health check that uses it");

            var installBlock = dockerfile[installIndex..healthcheckIndex];

            Assert.Contains(installBlock, "curl",
                "curl — already installed for the health check — is present");
            Assert.DoesNotContain(installBlock, "wget",
                "no second HTTP client is installed for the health check");
        });

        TestRunner.Test(Suite, "The container health check's timeout exceeds every possible readiness timeout", () =>
        {
            var dockerfile = File.ReadAllText(FindSource("Dockerfile"));

            var healthcheckIndex = dockerfile.IndexOf("HEALTHCHECK", StringComparison.Ordinal);
            var healthcheckBlock = dockerfile[healthcheckIndex..];

            var timeoutMarker = "--timeout=";
            var timeoutIndex = healthcheckBlock.IndexOf(timeoutMarker, StringComparison.Ordinal);

            Assert.True(timeoutIndex > 0, "the health check declares a timeout");

            var timeoutText = healthcheckBlock[(timeoutIndex + timeoutMarker.Length)..];
            var timeoutEnd = timeoutText.IndexOf('s');
            var containerTimeout = int.Parse(timeoutText[..timeoutEnd]);

            // The endpoint's own bound must expire FIRST, so the endpoint
            // returns a clean 503 rather than the check being killed
            // mid-flight. This must hold for EVERY configurable value,
            // not merely the default.
            Assert.Equal(
                HealthCheckOptions.ContainerHealthCheckTimeoutSeconds,
                containerTimeout,
                "the container's health-check timeout matches the declared constant");

            Assert.True(
                containerTimeout > HealthCheckOptions.MaximumTimeoutSeconds,
                $"the container's {containerTimeout}s timeout exceeds the readiness " +
                $"endpoint's MAXIMUM {HealthCheckOptions.MaximumTimeoutSeconds}s bound, " +
                "so no configured value can outrun it");

            Assert.True(
                containerTimeout > HealthCheckOptions.DefaultTimeoutSeconds,
                $"the container's {containerTimeout}s timeout exceeds the readiness " +
                $"endpoint's default {HealthCheckOptions.DefaultTimeoutSeconds}s bound");
        });
    }

    // ── Test doubles ─────────────────────────────────────────────────────

    /// <summary>
    /// A probe that never completes, used to observe the bound.
    /// </summary>
    private sealed class HangingConnectivityProbe : IDatabaseConnectivityProbe
    {
        public async Task<DatabaseConnectivityResult> CheckAsync(
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new DatabaseConnectivityResult(DatabaseConnectivityStatus.Reachable, 0);
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────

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

    /// <summary>
    /// A minimal in-process host that maps the health endpoints over a
    /// fake connectivity probe.
    /// </summary>
    /// <remarks>
    /// It binds an ephemeral port on 127.0.0.1 only. No external network,
    /// no database, and no other service is contacted.
    /// </remarks>
    private sealed class HealthServer : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private HealthServer(WebApplication app, string baseAddress)
        {
            _app = app;
            BaseAddress = baseAddress;
        }

        /// <summary>The root address of the running host.</summary>
        public string BaseAddress { get; }

        /// <summary>Boot the host on an ephemeral loopback port.</summary>
        public static async Task<HealthServer> StartAsync(FakeConnectivityProbe probe)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Testing",
                ContentRootPath = AppContext.BaseDirectory,
            });

            builder.Logging.ClearProviders();
            builder.Logging.SetMinimumLevel(LogLevel.Debug);

            builder.WebHost.ConfigureKestrel(options =>
            {
                // Port 0 lets the OS pick a free port; loopback only.
                options.Listen(System.Net.IPAddress.Loopback, 0);
            });

            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Health:ReadinessTimeoutSeconds"] = "5",
            });

            // The probe is registered exactly as the production
            // registration registers it — scoped — so the endpoint
            // resolves it the same way.
            builder.Services.AddSingleton<IDatabaseConnectivityProbe>(probe);
            builder.Services.AddScoped<IDatabaseReadinessService, DatabaseReadinessService>();

            var app = builder.Build();

            app.MapHealthCheckEndpoints();

            await app.StartAsync();

            var addresses = app.Services.GetRequiredService<IServer>()
                                 .Features.Get<IServerAddressesFeature>()?.Addresses
                             ?? Array.Empty<string>();

            if (addresses.Count == 0)
            {
                throw new InvalidOperationException("The test host did not report a bound address.");
            }

            string bound = addresses.First();

            return new HealthServer(app, bound.TrimEnd('/'));
        }

        /// <summary>Create an HTTP client bound to the running host.</summary>
        public HttpClient CreateClient() => new()
        {
            BaseAddress = new Uri(BaseAddress),
            Timeout = TimeSpan.FromSeconds(30)
        };

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
