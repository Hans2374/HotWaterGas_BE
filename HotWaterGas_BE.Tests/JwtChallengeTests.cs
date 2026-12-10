using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using HotWaterGas_BE.Config;
using HotWaterGas_BE.Hubs;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// End-to-end regression tests for the JWT bearer challenge pipeline.
/// </summary>
/// <remarks>
/// <para>
/// These tests boot a <em>real</em> in-process Kestrel host that uses the production
/// <c>JwtSetupExtensions.AddJwtAuthentication</c> wiring — the very same
/// <c>OnAuthenticationFailed</c> and <c>OnChallenge</c> handlers that run in the
/// deployed application — and then talk to it over real HTTP on the loopback
/// interface.
/// </para>
/// <para>
/// A real host is used deliberately. The regression being locked down is a
/// <em>transport-level</em> symptom, not just a wrong status code: when an expired
/// token reaches <c>OnAuthenticationFailed</c>, that handler writes the JSON error body,
/// which starts the response. The challenge that follows must therefore be marked as
/// <em>handled</em>. Otherwise the default challenge handler tries to assign
/// <c>Response.StatusCode</c> on a response that has already started, Kestrel throws
/// "StatusCode cannot be set because the response has already started.", and the client
/// observes a dropped connection instead of the 401 that was already written.
/// </para>
/// <para>
/// Driving the real server reproduces both halves of that behaviour: the status code
/// and the JSON body. A stubbed HTTP context could only ever assert the status code.
/// </para>
/// <para>
/// The host binds an ephemeral port on 127.0.0.1 only. No external network, no
/// database, and no other service is contacted.
/// </para>
/// </remarks>
public static class JwtChallengeTests
{
    private const string JwtKey = "stage-f-jwt-regression-test-signing-key-0123456789abcdefghijklmnop";
    private const string Issuer = "HotWaterGas";
    private const string Audience = "HotWaterGasClient";

    /// <summary>
    /// The registration hook for every test in this file.
    /// </summary>
    public static void Register()
    {
        TestRunner.Test(
            "JWT challenge",
            "an expired token yields a 401 JSON body and the connection is not dropped",
            async () =>
            {
                await using var server = await JwtServer.StartAsync();
                using var client = server.CreateClient();

                client.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", server.CreateExpiredToken());

                using var response = await client.GetAsync("/api/protected");
                string body = await response.Content.ReadAsStringAsync();

                // The client must receive the 401 that was written before the
                // challenge — not a dropped connection and not a 500.
                Assert.Equal(401, (int)response.StatusCode, "the response is a clean 401");
                Assert.Contains(body, "TOKEN_EXPIRED", "the expired-token error code is returned");
                Assert.Contains(body, "Session expired", "the human-readable message is returned");
            });

        TestRunner.Test(
            "JWT challenge",
            "a tampered token yields INVALID_TOKEN and the connection is not dropped",
            async () =>
            {
                await using var server = await JwtServer.StartAsync();
                using var client = server.CreateClient();

                client.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", server.CreateTamperedToken());

                using var response = await client.GetAsync("/api/protected");
                string body = await response.Content.ReadAsStringAsync();

                Assert.Equal(401, (int)response.StatusCode, "the response is a clean 401");
                Assert.Contains(body, "INVALID_TOKEN", "the invalid-token error code is returned");
            });

        TestRunner.Test(
            "JWT challenge",
            "a request without an Authorization header yields AUTH_REQUIRED",
            async () =>
            {
                await using var server = await JwtServer.StartAsync();
                using var client = server.CreateClient();

                using var response = await client.GetAsync("/api/protected");
                string body = await response.Content.ReadAsStringAsync();

                Assert.Equal(401, (int)response.StatusCode, "the response is a clean 401");
                Assert.Contains(body, "AUTH_REQUIRED", "the missing-credentials error code is returned");
            });

        TestRunner.Test(
            "JWT challenge",
            "a valid token reaches the protected endpoint",
            async () =>
            {
                await using var server = await JwtServer.StartAsync();
                using var client = server.CreateClient();

                client.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", server.CreateValidToken());

                using var response = await client.GetAsync("/api/protected");
                string body = await response.Content.ReadAsStringAsync();

                Assert.Equal(200, (int)response.StatusCode, "the request is authorized");
                Assert.Contains(body, "protected-endpoint-reached", "the endpoint was reached");
            });

        RegisterHubQueryTokenTests();
        RegisterDeferredFailureTests();
    }

    // ---------------------------------------------------------------------
    // The T-1 .. T-6 regressions for the single-response-owner invariant.
    // ---------------------------------------------------------------------

    /// <summary>
    /// The regressions that lock down the invariant introduced by the JWT
    /// challenge fix: the 401 response is written exactly once, by exactly
    /// one component, and a failed token never prevents an anonymous endpoint
    /// from serving its normal response.
    /// </summary>
    private static void RegisterDeferredFailureTests()
    {
        // ── T-1 ───────────────────────────────────────────────────────
        // An expired token on an ANONYMOUS endpoint must not fault the
        // response. The endpoint permits anonymous access, so the request
        // is authorized and the endpoint must serve its normal response.
        //
        // Before the fix, OnAuthenticationFailed wrote the 401 body eagerly,
        // which started the response; the framework then failed to assign the
        // status code and the connection was dropped — even though the
        // endpoint never required authentication in the first place.
        TestRunner.Test(
            "JWT challenge",
            "an expired token on a public endpoint does not fault the response",
            async () =>
            {
                await using var server = await JwtServer.StartAsync();
                using var client = server.CreateClient();

                client.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", server.CreateExpiredToken());

                using var response = await client.GetAsync("/api/public");
                string body = await response.Content.ReadAsStringAsync();

                // The endpoint's NORMAL successful response — not merely the
                // absence of a transport exception.
                Assert.Equal(200, (int)response.StatusCode,
                    "the public endpoint served its normal response");
                Assert.Contains(body, "public-endpoint-reached",
                    "the public endpoint's own body was returned");

                // The response must not have been turned into a 401 by the
                // failed token.
                Assert.DoesNotContain(body, "TOKEN_EXPIRED",
                    "the failed token did not force a challenge");
            });

        // ── T-2 ───────────────────────────────────────────────────────
        // A malformed token must produce a clean 401 with INVALID_TOKEN,
        // not a dropped connection.
        //
        // Two shapes are covered, because they fail validation differently:
        //   * a token with JWT segment structure but invalid content — the
        //     handler reads it and the parse throws, so OnAuthenticationFailed
        //     classifies it;
        //   * a string with no JWT structure at all — no validator can read
        //     it, so the challenge classifies it.
        // Both must yield the same stable error code.
        TestRunner.Test(
            "JWT challenge",
            "a malformed token yields INVALID_TOKEN and the connection is not dropped",
            async () =>
            {
                await using var server = await JwtServer.StartAsync();
                using var client = server.CreateClient();

                foreach (string malformed in new[] { "aaa.bbb.ccc", "not-a-jwt-at-all" })
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, "/api/protected");
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + malformed);

                    using var response = await client.SendAsync(request);
                    string body = await response.Content.ReadAsStringAsync();

                    Assert.Equal(401, (int)response.StatusCode,
                        $"the response is a clean 401 for '{malformed}'");
                    Assert.Contains(body, "INVALID_TOKEN",
                        $"the invalid-token error code is returned for '{malformed}'");
                }
            });

        // ── T-3 ───────────────────────────────────────────────────────
        // A bearer token that is present but carries no token value must
        // produce a clean 401 with INVALID_TOKEN.
        TestRunner.Test(
            "JWT challenge",
            "a whitespace-only bearer token yields INVALID_TOKEN",
            async () =>
            {
                await using var server = await JwtServer.StartAsync();
                using var client = server.CreateClient();

                // TryAddWithoutValidation so the whitespace reaches the
                // server exactly as written.
                using var request = new HttpRequestMessage(HttpMethod.Get, "/api/protected");
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer    ");

                using var response = await client.SendAsync(request);
                string body = await response.Content.ReadAsStringAsync();

                Assert.Equal(401, (int)response.StatusCode, "the response is a clean 401");
                Assert.Contains(body, "INVALID_TOKEN",
                    "the invalid-token error code is returned");
            });

        // ── T-4 ───────────────────────────────────────────────────────
        // An authenticated caller WITHOUT the required role receives a 403
        // with a JSON body.
        //
        // The role requirement is enforced by the authorization policy; the
        // test proves the policy still denies the request. The handler only
        // DESCRIBES the denial — it does not weaken it, and the status code
        // stays 403 because the caller is authenticated.
        TestRunner.Test(
            "JWT challenge",
            "an authenticated non-admin receives a 403 JSON body",
            async () =>
            {
                await using var server = await JwtServer.StartAsync();
                using var client = server.CreateClient();

                client.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", server.CreateTokenWithRole("User"));

                using var response = await client.GetAsync("/api/admin-only");
                string body = await response.Content.ReadAsStringAsync();

                Assert.Equal(403, (int)response.StatusCode,
                    "the role policy denied the request with 403");
                Assert.Contains(body, "INSUFFICIENT_PERMISSIONS",
                    "the insufficient-permissions error code is returned");
                Assert.Contains(body, "message",
                    "the 403 body carries the standard message/code JSON shape");
            });

        // ── T-5 ───────────────────────────────────────────────────────
        // A 401 response carries the RFC 6750 challenge header.
        TestRunner.Test(
            "JWT challenge",
            "a 401 response carries the WWW-Authenticate: Bearer header",
            async () =>
            {
                await using var server = await JwtServer.StartAsync();
                using var client = server.CreateClient();

                client.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", server.CreateExpiredToken());

                using var response = await client.GetAsync("/api/protected");
                await response.Content.ReadAsStringAsync();

                Assert.True(response.Headers.WwwAuthenticate.Count > 0,
                    "the 401 response carries a WWW-Authenticate header");

                string scheme = response.Headers.WwwAuthenticate.First().Scheme;

                Assert.Equal("Bearer", scheme,
                    "the WWW-Authenticate scheme is Bearer");
            });

        // ── T-6 ───────────────────────────────────────────────────────
        // The challenge response body is written EXACTLY ONCE.
        //
        // This is observed by INSTRUMENTATION, not by inspecting the body:
        // the test host wraps the response body stream in a counting stream,
        // so the number of write operations is measured directly. A body
        // written twice would be counted twice.
        TestRunner.Test(
            "JWT challenge",
            "the challenge response body is written exactly once",
            async () =>
            {
                await using var server = await JwtServer.StartAsync();
                using var client = server.CreateClient();

                client.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", server.CreateExpiredToken());

                using var response = await client.GetAsync("/api/protected");
                string body = await response.Content.ReadAsStringAsync();

                var counter = server.GetResponseWriteCounter("/api/protected");

                Assert.Equal(1, counter.WriteCount,
                    "the response body was written exactly once");

                // The single write carried the whole payload, so the body is
                // exactly one JSON object and not two concatenated ones.
                Assert.Equal(1, CountOccurrences(body, "{\"message\""),
                    "the body contains exactly one JSON payload");

                Assert.Contains(body, "TOKEN_EXPIRED",
                    "the single write carried the expected error code");
            });
    }

    /// <summary>
    /// Count how many times a marker appears in a string.
    /// </summary>
    private static int CountOccurrences(string haystack, string marker)
    {
        int count = 0;
        int index = 0;

        while ((index = haystack.IndexOf(marker, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += marker.Length;
        }

        return count;
    }

    // ---------------------------------------------------------------------
    // The instrumentation that makes T-6 observable.
    // ---------------------------------------------------------------------

    /// <summary>
    /// The number of write operations performed against one request's
    /// response body.
    /// </summary>
    public sealed class ResponseWriteCounter
    {
        private int _writeCount;

        /// <summary>The request path this counter belongs to.</summary>
        public string Path { get; }

        internal ResponseWriteCounter(string path) => Path = path;

        /// <summary>
        /// How many times the response body was written.
        /// </summary>
        public int WriteCount => Volatile.Read(ref _writeCount);

        internal void Increment() => Interlocked.Increment(ref _writeCount);
    }

    /// <summary>
    /// A write-counting wrapper around the real response body stream.
    /// </summary>
    /// <remarks>
    /// Every write that reaches the response body is counted, so a body
    /// written twice by two different components is counted twice. This is
    /// what lets T-6 assert "written exactly once" rather than "the body
    /// is not empty".
    /// </remarks>
    private sealed class CountingWriteStream : Stream
    {
        private readonly Stream _inner;
        private readonly ResponseWriteCounter _counter;

        internal CountingWriteStream(Stream inner, ResponseWriteCounter counter)
        {
            _inner = inner;
            _counter = counter;
        }

        public override bool CanRead => _inner.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => _inner.CanWrite;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            _inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) =>
            _inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            _counter.Increment();
            _inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _counter.Increment();
            _inner.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken)
        {
            _counter.Increment();
            return _inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            _counter.Increment();
            return _inner.WriteAsync(buffer, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    // ---------------------------------------------------------------------
    // D8 — the hub-path-restricted query token
    // ---------------------------------------------------------------------

    /// <summary>
    /// The D8 regression tests: the query token is accepted on the hub
    /// path and nowhere else, and it never appears in a response or a
    /// log.
    /// </summary>
    private static void RegisterHubQueryTokenTests()
    {
        TestRunner.Test(
            "JWT challenge",
            "a valid query token authenticates on the hub path",
            async () =>
            {
                await using var server = await JwtServer.StartAsync();
                using var client = server.CreateClient();

                string token = server.CreateValidToken();

                // No Authorization header at all: the ONLY credential on
                // the request is the query parameter.
                using var response = await client.GetAsync(
                    $"{AiGenerationHub.RoutePath}?access_token={Uri.EscapeDataString(token)}");

                // The hub's WebSocket endpoint rejects a plain HTTP GET
                // with "the request is not a WebSocket upgrade" — but it
                // does so only AFTER authentication has succeeded. A 401
                // here would mean the query token was not accepted.
                Assert.NotEqual(401, (int)response.StatusCode,
                    "the query token authenticated the request");
            });

        TestRunner.Test(
            "JWT challenge",
            "an invalid query token on the hub path yields a clean 401",
            async () =>
            {
                await using var server = await JwtServer.StartAsync();
                using var client = server.CreateClient();

                string token = server.CreateTamperedToken();

                using var response = await client.GetAsync(
                    $"{AiGenerationHub.RoutePath}?access_token={Uri.EscapeDataString(token)}");
                string body = await response.Content.ReadAsStringAsync();

                // A clean 401 with the JSON body — not a dropped
                // connection, and not a 500.
                Assert.Equal(401, (int)response.StatusCode, "the response is a clean 401");
                Assert.Contains(body, "INVALID_TOKEN", "the invalid-token error code is returned");
                Assert.DoesNotContain(token, body, "the response body carries no token");
            });

        TestRunner.Test(
            "JWT challenge",
            "an expired query token on the hub path yields a clean 401",
            async () =>
            {
                await using var server = await JwtServer.StartAsync();
                using var client = server.CreateClient();

                string token = server.CreateExpiredToken();

                using var response = await client.GetAsync(
                    $"{AiGenerationHub.RoutePath}?access_token={Uri.EscapeDataString(token)}");
                string body = await response.Content.ReadAsStringAsync();

                Assert.Equal(401, (int)response.StatusCode, "the response is a clean 401");
                Assert.Contains(body, "TOKEN_EXPIRED", "the expired-token error code is returned");
            });

        TestRunner.Test(
            "JWT challenge",
            "a query token on a non-hub path is ignored",
            async () =>
            {
                await using var server = await JwtServer.StartAsync();
                using var client = server.CreateClient();

                string token = server.CreateValidToken();

                // The same query parameter, on a route that is not the
                // hub. It must be ignored completely.
                using var response = await client.GetAsync(
                    $"/api/protected?access_token={Uri.EscapeDataString(token)}");
                string body = await response.Content.ReadAsStringAsync();

                Assert.Equal(401, (int)response.StatusCode, "the query token did not authenticate");
                Assert.Contains(body, "AUTH_REQUIRED",
                    "the missing-credentials error code is returned, so the query token was ignored");
            });

        TestRunner.Test(
            "JWT challenge",
            "the header path is unchanged on a non-hub route that also carries a query token",
            async () =>
            {
                await using var server = await JwtServer.StartAsync();
                using var client = server.CreateClient();

                string valid = server.CreateValidToken();
                string tampered = server.CreateTamperedToken();

                // A valid header and a tampered query token. The header
                // path is authoritative, and the query token is ignored.
                client.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", valid);

                using var response = await client.GetAsync(
                    $"/api/protected?access_token={Uri.EscapeDataString(tampered)}");
                string body = await response.Content.ReadAsStringAsync();

                Assert.Equal(200, (int)response.StatusCode, "the header path still authenticates");
                Assert.Contains(body, "protected-endpoint-reached", "the endpoint was reached");
            });

        TestRunner.Test(
            "JWT challenge",
            "a query token never appears in the response body",
            async () =>
            {
                await using var server = await JwtServer.StartAsync();
                using var client = server.CreateClient();

                string token = server.CreateValidToken();

                using var response = await client.GetAsync(
                    $"{AiGenerationHub.RoutePath}?access_token={Uri.EscapeDataString(token)}");
                string body = await response.Content.ReadAsStringAsync();

                Assert.DoesNotContain(token, body, "the response body carries no token");
            });

        TestRunner.Test(
            "JWT challenge",
            "a query token never appears in the application logs",
            async () =>
            {
                var logs = new List<string>();
                var logLock = new object();

                await using var server = await JwtServer.StartAsync(logs, logLock);
                using var client = server.CreateClient();

                string token = server.CreateValidToken();

                using var response = await client.GetAsync(
                    $"{AiGenerationHub.RoutePath}?access_token={Uri.EscapeDataString(token)}");

                // Give any buffered log writes a moment to land.
                await Task.Delay(250);

                string[] captured;
                lock (logLock)
                {
                    captured = logs.ToArray();
                }

                Assert.True(captured.Length > 0,
                    "the test host actually produced log output to inspect");

                foreach (string line in captured)
                {
                    Assert.DoesNotContain(token, line,
                        "no log line carries the token");
                }

                // The URL is not in the logs either — the guard removes
                // the URL-bearing hosting diagnostics entirely.
                Assert.False(
                    captured.Any(line => line.Contains("Request starting", StringComparison.Ordinal)),
                    "the URL-bearing hosting diagnostics are suppressed");
            });

        TestRunner.Test(
            "JWT challenge",
            "the query token is removed from the request's query string",
            async () =>
            {
                await using var server = await JwtServer.StartAsync();
                using var client = server.CreateClient();

                string token = server.CreateValidToken();

                // The endpoint echoes the query string it observed. The
                // token must not be in it any more.
                using var response = await client.GetAsync(
                    $"/api/echo-query?access_token={Uri.EscapeDataString(token)}&keep=me");
                string body = await response.Content.ReadAsStringAsync();

                Assert.DoesNotContain(token, body, "the token was removed from the query string");
            });
    }

    /// <summary>
    /// A minimal host that wires the production JWT authentication and exposes one
    /// protected endpoint.
    /// </summary>
    private sealed class JwtServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly ConcurrentDictionary<string, ResponseWriteCounter> _writeCounters;

        private JwtServer(
            WebApplication app,
            string baseAddress,
            ConcurrentDictionary<string, ResponseWriteCounter> writeCounters)
        {
            _app = app;
            BaseAddress = baseAddress;
            _writeCounters = writeCounters;
        }

        /// <summary>The root address of the running host.</summary>
        public string BaseAddress { get; }

        /// <summary>
        /// The write counter recorded for the given request path.
        /// </summary>
        /// <remarks>
        /// The counter is installed by a middleware that runs BEFORE the
        /// authentication middleware, so it wraps the response body stream
        /// for the whole request — including the write performed by the
        /// challenge handler.
        /// </remarks>
        /// <param name="path">The request path to look up.</param>
        public ResponseWriteCounter GetResponseWriteCounter(string path) =>
            _writeCounters.TryGetValue(path, out var counter)
                ? counter
                : new ResponseWriteCounter(path);

        /// <summary>Boot the host on an ephemeral loopback port.</summary>
        public static async Task<JwtServer> StartAsync() =>
            await StartAsync(capturedLogs: null, logLock: null);

        /// <summary>
        /// Boot the host, capturing every log line it produces.
        /// </summary>
        /// <param name="capturedLogs">The list the log lines are written to.</param>
        /// <param name="logLock">The lock that guards the list.</param>
        public static async Task<JwtServer> StartAsync(
            List<string>? capturedLogs,
            object? logLock)
        {
            // ── Explicit test-only configuration ─────────────────────────────────
            //
            // The host must never see the real production configuration.
            //
            // There are two distinct configuration containers in ASP.NET Core,
            // and they must not be conflated:
            //
            //   * APPLICATION configuration — builder.Configuration (and, after
            //     Build(), app.Configuration; they are the same instance). This
            //     is where ConnectionStrings, Cloudinary and Jwt:* live.
            //     WebApplication.CreateBuilder() populates it with JSON config
            //     files, user secrets (development only), environment variables
            //     and command-line arguments. Below, all of those sources are
            //     cleared and exactly one in-memory source is installed, so the
            //     application configuration contains nothing but the test-only
            //     Jwt:* settings.
            //
            //   * HOST configuration — the separate IHost.Configuration
            //     container. It is populated from ASPNETCORE_-prefixed and
            //     DOTNET_-prefixed environment variables and from the command
            //     line. builder.Configuration.Sources.Clear() does NOT clear it.
            //
            // The host container is not cleared, and that is safe: it carries
            // host plumbing (Kestrel, logging, diagnostics), not application
            // settings. It cannot introduce a connection string, a credential
            // or a signing key into the application configuration, and it cannot
            // override the explicit environment name or the test signing key
            // below. Both facts are verified by the environment-variable
            // injection experiments recorded in README.md.
            //
            // Together with the test project's build (which does not copy the
            // web project's appsettings*.json into this output directory), the
            // host cannot read a database connection string, a Cloudinary
            // credential, or the live JWT signing key.
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Testing",
                ContentRootPath = AppContext.BaseDirectory,
            });

            // Silence the host's own logging so the test output stays readable,
            // but keep the authentication events available at warning level.
            builder.Logging.ClearProviders();

            if (capturedLogs is not null && logLock is not null)
            {
                // The test host captures the log lines so that the token
                // confidentiality regression is observable.
                builder.Logging.AddProvider(new CapturingLoggerProvider(capturedLogs, logLock));
            }

            builder.Logging.SetMinimumLevel(LogLevel.Debug);

            // The same guard the deployed application applies: the
            // hosting diagnostics' URL-bearing lines are suppressed, so
            // the hub's access token can never reach the logs.
            RequestUrlLoggingGuard.SuppressRequestUrlLogging(builder.Logging);

            builder.WebHost.ConfigureKestrel(options =>
            {
                // Port 0 lets the OS pick a free port; loopback only.
                options.Listen(IPAddress.Loopback, 0);
            });

            // Clear the APPLICATION configuration sources that
            // WebApplication.CreateBuilder() installed (JSON files, user
            // secrets, environment variables, command line) and install the
            // test-only source as the only one.
            //
            // This clears the application configuration container only. The
            // separate host configuration container is not touched — see the
            // comment above.
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = JwtKey,
                ["Jwt:Issuer"] = Issuer,
                ["Jwt:Audience"] = Audience,
                ["Jwt:AccessTokenExpiryMinutes"] = "60",
            });

            // The production wiring — this is where OnMessageReceived and
            // OnAuthenticationFailed and OnChallenge are installed. Nothing
            // is re-implemented here.
            builder.Services.AddJwtAuthentication(builder.Configuration);
            builder.Services.AddSignalR();

            var app = builder.Build();

            // ── Isolation guard ──────────────────────────────────────────────────
            // If a future change lets real configuration reach the host again,
            // this fails loudly instead of silently testing against production
            // credentials.
            Assert.Equal(
                "Testing",
                app.Environment.EnvironmentName,
                "the test host runs in the Testing environment, never in Development");

            AssertNoProductionConfiguration(app.Configuration);

            // ── The T-6 write-counting instrumentation ──────────────────────
            // This middleware runs BEFORE the authentication middleware, so
            // it wraps the response body stream for the entire request and
            // counts every write — including the one performed by the
            // challenge handler. The counter is keyed by request path.
            var writeCounters = new ConcurrentDictionary<string, ResponseWriteCounter>();

            app.Use(async (context, next) =>
            {
                string path = context.Request.Path.Value ?? string.Empty;

                var counter = writeCounters.GetOrAdd(path, p => new ResponseWriteCounter(p));

                context.Response.Body = new CountingWriteStream(context.Response.Body, counter);

                await next(context);
            });

            app.UseAuthentication();
            app.UseAuthorization();

            app.MapGet("/api/protected", () => "protected-endpoint-reached")
               .RequireAuthorization();
            // ── The anonymous endpoint (T-1) ──────────────────────────
            // An endpoint that permits anonymous access. A failed token on
            // this route must NOT prevent it from serving its normal
            // response: the request is authorized, so there is nothing to
            // challenge.
            app.MapGet("/api/public", () => "public-endpoint-reached");

            // ── The role-restricted endpoint (T-4) ───────────────────
            // An endpoint that requires the Admin role. A caller who
            // authenticates successfully but holds a different role is
            // denied by the authorization policy with 403.
            app.MapGet("/api/admin-only", () => "admin-endpoint-reached")
               .RequireAuthorization(policy => policy.RequireRole("Admin"));

            // The hub's route, so the query-token behaviour can be
            // observed on it. It is mapped after the authentication and
            // authorization middleware, exactly as in Program.cs.
            app.MapHub<AiGenerationHub>(AiGenerationHub.RoutePath);

            // An endpoint that echoes the query string it observed, so
            // the redaction of the access_token can be asserted.
            app.MapGet("/api/echo-query", (HttpContext context) =>
                context.Request.QueryString.HasValue
                    ? context.Request.QueryString.Value!
                    : string.Empty);

            await app.StartAsync();

            var addresses = app.Services.GetRequiredService<IServer>()
                                 .Features.Get<IServerAddressesFeature>()?.Addresses
                             ?? Array.Empty<string>();

            if (addresses.Count == 0)
            {
                throw new InvalidOperationException("The test host did not report a bound address.");
            }

            string bound = addresses.First();

            return new JwtServer(app, bound.TrimEnd('/'), writeCounters);
        }

        /// <summary>Create an HTTP client bound to the running host.</summary>
        public HttpClient CreateClient() => new()
        {
            BaseAddress = new Uri(BaseAddress),
            Timeout = TimeSpan.FromSeconds(30)
        };

        /// <summary>Create a token that expired well beyond the configured clock skew.</summary>
        public string CreateExpiredToken() =>
            CreateToken(notBefore: DateTime.UtcNow.AddHours(-3), expires: DateTime.UtcNow.AddHours(-2));

        /// <summary>Create a token that is currently valid.</summary>
        public string CreateValidToken() =>
            CreateToken(notBefore: DateTime.UtcNow.AddMinutes(-5), expires: DateTime.UtcNow.AddHours(1));

        /// <summary>
        /// Create a currently valid token that carries the given role.
        /// </summary>
        /// <param name="role">The role name to place in the role claim.</param>
        public string CreateTokenWithRole(string role) =>
            CreateTokenWithRoleAndClaims(role, Array.Empty<Claim>());

        /// <summary>
        /// Create a currently valid token that carries the given role and extra claims.
        /// </summary>
        private string CreateTokenWithRoleAndClaims(string role, IEnumerable<Claim> extraClaims)
        {
            var handler = new JwtSecurityTokenHandler();
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtKey));

            var claims = new List<Claim>
            {
                new Claim(ClaimTypes.NameIdentifier, "jwt-challenge-regression-user"),
                new Claim(ClaimTypes.Role, role)
            };

            claims.AddRange(extraClaims);

            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(claims),
                Issuer = Issuer,
                Audience = Audience,
                Expires = DateTime.UtcNow.AddHours(1),
                NotBefore = DateTime.UtcNow.AddMinutes(-1),
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256)
            };

            return handler.WriteToken(handler.CreateToken(descriptor));
        }

        /// <summary>
        /// Create a structurally valid token whose signature does not match the
        /// configured key.
        /// </summary>
        public string CreateTamperedToken()
        {
            var handler = new JwtSecurityTokenHandler();
            var readToken = handler.ReadJwtToken(CreateValidToken());

            var foreignKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes("a-completely-different-signing-key-0123456789abcdefghijkl"));
            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(readToken.Claims),
                Issuer = Issuer,
                Audience = Audience,
                Expires = DateTime.UtcNow.AddHours(1),
                NotBefore = DateTime.UtcNow.AddMinutes(-1),
                SigningCredentials = new SigningCredentials(foreignKey, SecurityAlgorithms.HmacSha256)
            };

            return handler.WriteToken(handler.CreateToken(descriptor));
        }

        private static string CreateToken(DateTime notBefore, DateTime expires)
        {
            var handler = new JwtSecurityTokenHandler();
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtKey));

            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, "jwt-challenge-regression-user"),
                    new Claim(ClaimTypes.Role, "Admin"),
                }),
                Issuer = Issuer,
                Audience = Audience,
                Expires = expires,
                NotBefore = notBefore,
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256)
            };

            return handler.WriteToken(handler.CreateToken(descriptor));
        }

        /// <summary>
        /// Fail loudly if the test host can see any real operational configuration.
        /// </summary>
        /// <remarks>
        /// The host is meant to run on a single in-memory source that holds nothing
        /// but the test JWT settings. If a database connection string, a Cloudinary
        /// credential, or anything else operational shows up here, the isolation has
        /// regressed — and the tests must not silently pass against production
        /// credentials.
        ///
        /// Only the *keys* are reported, never the values, so nothing sensitive can
        /// leak into the test output through this assertion.
        /// </remarks>
        private static void AssertNoProductionConfiguration(IConfiguration configuration)
        {
            var keys = configuration.AsEnumerable()
                .Select(entry => entry.Key)
                .Where(key => !string.IsNullOrEmpty(key))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(key => key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            Assert.True(
                keys.All(key => !key.StartsWith("ConnectionStrings", StringComparison.OrdinalIgnoreCase)),
                "the test host must not see a database connection string");

            Assert.True(
                keys.All(key => !key.StartsWith("Cloudinary", StringComparison.OrdinalIgnoreCase)),
                "the test host must not see Cloudinary credentials");

            Assert.True(
                keys.All(key => !key.StartsWith("Authentication:Google", StringComparison.OrdinalIgnoreCase)),
                "the test host must not see the Google OAuth credentials");

            // A negative-only check would pass vacuously if the configuration were
            // empty. These positive assertions prove the enumeration actually sees
            // the test-only source — so the negative checks above are meaningful.
            Assert.True(
                keys.Contains("Jwt:Key"),
                "the test-only JWT configuration is present (the key enumeration works)");
            Assert.True(
                keys.Contains("Jwt:Issuer"),
                "the test-only JWT configuration is present (the key enumeration works)");

            // The JWT signing key must be the dedicated test key.
            Assert.Equal(
                JwtKey,
                configuration["Jwt:Key"],
                "the test host signs and validates with the dedicated test key");

            // The strictest form of the check: the APPLICATION configuration
            // must contain nothing beyond the test-only JWT settings. Anything
            // else — a connection string, a Cloudinary credential, a
            // configuration file section, an application-level environment
            // variable that leaked in — is rejected outright.
            //
            // Scope: this asserts on app.Configuration, i.e. the application
            // configuration container. It says nothing about the separate host
            // configuration container, which is not enumerated here; the
            // host container cannot contribute application settings anyway.
            //
            // The bare "Jwt" key is the section node itself; it carries no
            // value of its own, so it is allowed alongside "Jwt:*".
            //
            // Only the offending KEY names are reported, never their values.
            var unexpected = keys
                .Where(key => !key.StartsWith("Jwt:", StringComparison.OrdinalIgnoreCase))
                .Where(key => !string.Equals(key, "Jwt", StringComparison.OrdinalIgnoreCase))
                .ToList();

            Assert.Equal(
                0,
                unexpected.Count,
                "the test host must see only the test-only Jwt:* settings; unexpected keys: "
                    + string.Join(", ", unexpected));
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    /// <summary>
    /// A logger provider that records every line the test host writes.
    /// </summary>
    /// <remarks>
    /// It exists so that the token-confidentiality regression is
    /// observable: the test can assert that the access token never
    /// reaches a log line.
    /// </remarks>
    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly List<string> _lines;
        private readonly object _gate;

        public CapturingLoggerProvider(List<string> lines, object gate)
        {
            _lines = lines;
            _gate = gate;
        }

        public ILogger CreateLogger(string categoryName) =>
            new CapturingLogger(categoryName, _lines, _gate);

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// A logger that records its formatted lines.
    /// </summary>
    private sealed class CapturingLogger : ILogger
    {
        private readonly string _category;
        private readonly List<string> _lines;
        private readonly object _gate;

        public CapturingLogger(string category, List<string> lines, object gate)
        {
            _category = category;
            _lines = lines;
            _gate = gate;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var line = $"[{_category}] {formatter(state, exception)}";

            if (exception is not null)
            {
                line = $"{line} | {exception.GetType().Name}";
            }

            lock (_gate)
            {
                _lines.Add(line);
            }
        }
    }
}
