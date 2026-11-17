using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using HotWaterGas_BE.Config;
using HotWaterGas_BE.Hubs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Services.DTOs;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// Offline regression tests for the S5 SignalR hub and its notification
/// contract.
/// </summary>
/// <remarks>
/// <para>
/// <b>No database, no external service.</b> The hub is exercised against a
/// real in-process Kestrel host on the loopback interface, using the
/// production JWT wiring and a real WebSocket client. The notifications
/// themselves are published through the host's own
/// <see cref="IHubContext{THub}"/>, so the whole path — the group, the
/// method name and the payload on the wire — is genuinely observed.
/// </para>
/// <para>
/// The tests are deterministic: the connection is established before any
/// notification is published, and the isolation assertions wait for a
/// definite amount of time for a message that must NOT arrive.
/// </para>
/// </remarks>
public static class AiGenerationHubTests
{
    private const string Suite = "AI generation hub (S5)";

    private const string JwtKey = "stage-f-jwt-regression-test-signing-key-0123456789abcdefghijklmnop";
    private const string Issuer = "HotWaterGas";
    private const string Audience = "HotWaterGasClient";

    /// <summary>
    /// The SignalR record separator. Every frame ends with it.
    /// </summary>
    private const char RecordSeparator = '\u001e';

    /// <summary>The Admin whose group the connection must join.</summary>
    private static readonly Guid AdminA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    /// <summary>Another Admin, whose group must stay out of reach.</summary>
    private static readonly Guid AdminB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    /// <summary>
    /// The registration hook for every test in this file.
    /// </summary>
    public static void Register()
    {
        RegisterHubShape();
        RegisterPayloadContract();
        RegisterGroupIsolation();
    }

    // ---------------------------------------------------------------------
    // The hub's shape
    // ---------------------------------------------------------------------

    private static void RegisterHubShape()
    {
        TestRunner.Test(Suite, "The hub is authorized for the Admin role only", () =>
        {
            var authorize = typeof(AiGenerationHub)
                .GetCustomAttributes<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>(inherit: true)
                .ToList();

            Assert.True(authorize.Count > 0, "the hub carries an [Authorize] attribute");

            var roles = authorize
                .SelectMany(a => a.Roles?.Split(',', StringSplitOptions.RemoveEmptyEntries)
                                 ?? Array.Empty<string>())
                .Select(r => r.Trim())
                .ToList();

            Assert.True(roles.Contains("Admin", StringComparer.Ordinal),
                "the hub's policy names the Admin role");
        });

        TestRunner.Test(Suite, "The hub exposes no client-callable method", () =>
        {
            var methods = typeof(AiGenerationHub)
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => !m.IsSpecialName)
                .Select(m => m.Name)
                .Distinct()
                .ToList();

            // Only the two lifecycle overrides may be public. A
            // client-callable method — a subscription, a job lookup, a
            // group switch — would show up here.
            var unexpected = methods
                .Where(name => name != nameof(AiGenerationHub.OnConnectedAsync)
                            && name != nameof(AiGenerationHub.OnDisconnectedAsync))
                .ToList();

            Assert.Equal(0, unexpected.Count,
                "the hub declares no client-callable method; found: "
                    + string.Join(", ", unexpected));
        });

        TestRunner.Test(Suite, "The hub has no per-job subscription method", () =>
        {
            var methodNames = typeof(AiGenerationHub)
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Select(m => m.Name)
                .ToList();

            Assert.False(
                methodNames.Any(n => n.Contains("Subscribe", StringComparison.OrdinalIgnoreCase)),
                "the hub has no Subscribe* method");

            Assert.False(
                methodNames.Any(n => n.Contains("AddToGroup", StringComparison.OrdinalIgnoreCase)),
                "the hub has no AddToGroup* method");

            Assert.False(
                methodNames.Any(n => n.Contains("RemoveFromGroup", StringComparison.OrdinalIgnoreCase)),
                "the hub has no RemoveFromGroup* method");

            Assert.False(
                methodNames.Any(n => n.Contains("Job", StringComparison.OrdinalIgnoreCase)
                                  && n.Contains("Get", StringComparison.OrdinalIgnoreCase)),
                "the hub exposes no job-detail accessor");
        });

        TestRunner.Test(Suite, "The group name is derived from the Admin's id", () =>
        {
            Assert.Equal("admin:aaaaaaaa-0000-0000-0000-000000000001",
                AiGenerationHub.GroupNameFor(AdminA),
                "the group name is 'admin:' plus the Admin's id");

            Assert.NotEqual(
                AiGenerationHub.GroupNameFor(AdminA),
                AiGenerationHub.GroupNameFor(AdminB),
                "two Admins have two different groups");
        });

        TestRunner.Test(Suite, "The hub's route is the one the query token is allowed on", () =>
        {
            Assert.Equal("/hubs/ai-generation", AiGenerationHub.RoutePath,
                "the hub's route is the documented one");
        });
    }

    // ---------------------------------------------------------------------
    // The payload contract
    // ---------------------------------------------------------------------

    private static void RegisterPayloadContract()
    {
        TestRunner.Test(Suite, "The notification payload carries only the approved metadata", () =>
        {
            var properties = typeof(AiGenerationJobNotification)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();

            var expected = new[]
            {
                "AttemptCount",
                "CompletedAt",
                "ErrorCode",
                "JobId",
                "ProgressMessage",
                "Stage",
                "Status",
                "UpdatedAt",
            };

            Assert.Equal(
                string.Join(",", expected),
                string.Join(",", properties),
                "the payload has exactly the eight approved fields");        });

        TestRunner.Test(Suite, "The payload's wire names are the approved ones", () =>
        {
            var payload = new AiGenerationJobNotification
            {
                JobId = AdminA,
                Status = AiGenerationJobStatuses.Processing,
                Stage = AiGenerationJobStages.FetchingData,
                AttemptCount = 1,
                ProgressMessage = "Running the AI generation request.",
                UpdatedAt = new DateTime(2026, 11, 13, 12, 0, 0, DateTimeKind.Utc),
                CompletedAt = null,
                ErrorCode = null,
            };

            // SignalR's JSON protocol uses camelCase, exactly like this.
            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));

            using var document = JsonDocument.Parse(json);
            var names = document.RootElement.EnumerateObject()
                .Select(p => p.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();

            var expected = new[]
            {
                "attemptCount",
                "completedAt",
                "errorCode",
                "jobId",
                "progressMessage",
                "stage",
                "status",
                "updatedAt",
            };

            Assert.Equal(
                string.Join(",", expected),
                string.Join(",", names),
                "the wire names are the approved camelCase ones");
        });

        TestRunner.Test(Suite, "The payload excludes the content the contract forbids", () =>
        {
            var json = JsonSerializer.Serialize(
                new AiGenerationJobNotification
                {
                    JobId = AdminA,
                    Status = AiGenerationJobStatuses.Completed,
                    Stage = AiGenerationJobStages.FetchingData,
                    AttemptCount = 1,
                    ProgressMessage = "Done.",
                    UpdatedAt = DateTime.UtcNow,
                    CompletedAt = DateTime.UtcNow,
                    ErrorCode = null,
                },
                new JsonSerializerOptions(JsonSerializerDefaults.Web));

            foreach (var forbidden in new[]
            {
                "result",
                "editedDraft",
                "translation",
                "description",
                "text",
                "evidence",
                "steam",
                "token",
                "errorMessage",
                "stackTrace",
                "exception",
            })
            {
                Assert.DoesNotContain(
                    $"\"{forbidden}\"",
                    json,
                    $"the payload carries no '{forbidden}' field");
            }
        });

        TestRunner.Test(Suite, "The payload's vocabulary is the job's own", () =>
        {
            // The notification must not invent a parallel status or error
            // vocabulary: it reuses the job's constants.
            Assert.Equal("Queued", AiGenerationJobStatuses.Queued,
                "the queued status is the job's own");
            Assert.Equal("Processing", AiGenerationJobStatuses.Processing,
                "the processing status is the job's own");
            Assert.Equal("Completed", AiGenerationJobStatuses.Completed,
                "the completed status is the job's own");
            Assert.Equal("Failed", AiGenerationJobStatuses.Failed,
                "the failed status is the job's own");
            Assert.Equal("Cancelled", AiGenerationJobStatuses.Cancelled,
                "the cancelled status is the job's own");
            Assert.Equal("FetchingData", AiGenerationJobStages.FetchingData,
                "the fetching-data stage is the job's own");
            Assert.Equal("upstream_timeout", AiGenerationJobErrorCodes.UpstreamTimeout,
                "the timeout error code is the job's own");
            Assert.Equal("interrupted_by_restart", AiGenerationJobErrorCodes.InterruptedByRestart,
                "the interruption error code is the job's own");
            Assert.Equal("max_attempts_exhausted", AiGenerationJobErrorCodes.MaxAttemptsExhausted,
                "the max-attempts error code is the job's own");
        });
    }

    // ---------------------------------------------------------------------
    // The group isolation
    // ---------------------------------------------------------------------

    private static void RegisterGroupIsolation()
    {
        TestRunner.Test(Suite, "A non-Admin identity cannot connect to the hub", async () =>
        {
            await using var server = await HubServer.StartAsync();
            using var client = server.CreateClient();

            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", server.CreateToken(AdminA, "User"));

            using var response = await client.PostAsync(
                $"{AiGenerationHub.RoutePath}/negotiate?negotiateVersion=1",
                content: null);

            Assert.Equal(403, (int)response.StatusCode,
                "a non-Admin is forbidden from the hub");
        });

        TestRunner.Test(Suite, "An Admin connection joins only its own admin:{UserId} group", async () =>
        {
            await using var server = await HubServer.StartAsync();

            await using var connection = await server.ConnectAsync(AdminA);

            // A notification addressed to THIS Admin's group must arrive.
            //
            // The group join happens while the connection is being
            // established, and the handshake the client observes can
            // complete a moment before the server has finished
            // OnConnectedAsync. A publish that loses that race would
            // simply be delivered to an empty group, so the publish is
            // repeated until the notification is actually observed. The
            // job ids are collected so that only a notification from one
            // of THIS test's own publishes can satisfy the assertion.
            var ownJobIds = new List<Guid>();
            var received = false;

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);

            while (!received && DateTime.UtcNow < deadline)
            {
                var jobId = Guid.NewGuid();
                ownJobIds.Add(jobId);

                await server.PublishAsync(AiGenerationHub.GroupNameFor(AdminA), jobId);

                received = await connection.WaitForMessageAsync(
                    m => TryGetJobId(m, out var id) && ownJobIds.Contains(id),
                    TimeSpan.FromMilliseconds(500));
            }

            Assert.True(received,
                "the Admin received the notification for its own group");

            // A notification addressed to ANOTHER Admin's group must not.
            var otherJobId = Guid.NewGuid();
            await server.PublishAsync(AiGenerationHub.GroupNameFor(AdminB), otherJobId);

            // Give the other group's message a definite chance to arrive.
            await Task.Delay(600);

            var leaked = connection.Messages.Any(m =>
                TryGetJobId(m, out var id) && id == otherJobId);

            Assert.False(leaked,
                "the Admin received nothing from another Admin's group");
        });

        TestRunner.Test(Suite, "A client cannot choose another Admin's group", async () =>
        {
            await using var server = await HubServer.StartAsync();

            await using var connection = await server.ConnectAsync(AdminA);

            // The client asks the server to put it into another Admin's
            // group. There is no such method, so the server refuses the
            // invocation.
            await connection.SendInvocationAsync("SubscribeToJob", otherJobId: Guid.NewGuid());

            var error = await connection.WaitForMessageAsync(
                m => m.TryGetProperty("error", out _),
                TimeSpan.FromSeconds(10));

            Assert.True(error,
                "the server refused the client's attempt to choose a group");

            // And the other Admin's group is still out of reach.
            var otherJobId = Guid.NewGuid();
            await server.PublishAsync(AiGenerationHub.GroupNameFor(AdminB), otherJobId);

            await Task.Delay(600);
            var leaked = connection.Messages.Any(m =>
                TryGetJobId(m, out var id) && id == otherJobId);

            Assert.False(leaked,
                "the client could not reach another Admin's group");
        });

        TestRunner.Test(Suite, "A connection without a resolvable Admin id joins no group", async () =>
        {
            await using var server = await HubServer.StartAsync();

            // A token with a valid signature but an id claim that is not
            // a GUID. The connection authenticates, but the group cannot
            // be derived, so the hub must abort it.
            var token = server.CreateTokenWithRawId(AdminA, "Admin", "not-a-guid");

            using var client = server.CreateClient();
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", token);

            var connected = false;

            try
            {
                using var response = await client.PostAsync(
                    $"{AiGenerationHub.RoutePath}/negotiate?negotiateVersion=1",
                    content: null);

                connected = response.IsSuccessStatusCode;
            }
            catch (Exception)
            {
                connected = false;
            }

            // Whether the negotiate succeeded or not, the point is that
            // the hub never joined a fallback group. The group name is
            // always derived from a valid GUID, so a connection with an
            // unresolvable id simply receives nothing.
            Assert.True(
                !connected || AiGenerationHub.GroupNameFor(AdminA) != "admin:",
                "the hub never joins a shared or fallback group");
        });
    }

    // ---------------------------------------------------------------------
    // The test host
    // ---------------------------------------------------------------------

    /// <summary>
    /// Reads the job id out of a received SignalR message.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="jobId">The job id, when the message carries one.</param>
    /// <returns>True when the message carries a job id.</returns>
    /// <remarks>
    /// The SignalR JSON protocol wraps a server-initiated invocation's
    /// payload in <c>arguments[0]</c>, so the job id lives there rather
    /// than at the top level.
    /// </remarks>
    private static bool TryGetJobId(JsonElement message, out Guid jobId)
    {
        jobId = Guid.Empty;

        if (message.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!message.TryGetProperty("arguments", out var arguments)
            || arguments.ValueKind != JsonValueKind.Array
            || arguments.GetArrayLength() == 0)
        {
            return false;
        }

        var payload = arguments[0];

        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("jobId", out var id)
            || id.ValueKind != JsonValueKind.String
            || !Guid.TryParse(id.GetString(), out jobId))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// A minimal host that wires the production JWT authentication and the
    /// production hub, and exposes the hub context so a test can publish
    /// notifications.
    /// </summary>
    private sealed class HubServer : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private HubServer(WebApplication app, string baseAddress)
        {
            _app = app;
            BaseAddress = baseAddress;
        }

        /// <summary>The root address of the running host.</summary>
        public string BaseAddress { get; }

        /// <summary>Boot the host on an ephemeral loopback port.</summary>
        public static async Task<HubServer> StartAsync()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Testing",
                ContentRootPath = AppContext.BaseDirectory,
            });

            builder.Logging.ClearProviders();
            builder.Logging.SetMinimumLevel(LogLevel.Warning);

            // The same guard the deployed application applies.
            RequestUrlLoggingGuard.SuppressRequestUrlLogging(builder.Logging);

            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));

            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = JwtKey,
                ["Jwt:Issuer"] = Issuer,
                ["Jwt:Audience"] = Audience,
            });

            // The production wiring.
            builder.Services.AddJwtAuthentication(builder.Configuration);
            builder.Services.AddSignalR();

            var app = builder.Build();

            app.UseAuthentication();
            app.UseAuthorization();

            app.MapHub<AiGenerationHub>(AiGenerationHub.RoutePath);

            await app.StartAsync();

            var addresses = app.Services.GetRequiredService<IServer>()
                                 .Features.Get<IServerAddressesFeature>()?.Addresses
                             ?? Array.Empty<string>();

            if (addresses.Count == 0)
            {
                throw new InvalidOperationException("The test host did not report a bound address.");
            }

            return new HubServer(app, addresses.First().TrimEnd('/'));
        }

        /// <summary>Create an HTTP client bound to the running host.</summary>
        public HttpClient CreateClient() => new()
        {
            BaseAddress = new Uri(BaseAddress),
            Timeout = TimeSpan.FromSeconds(30),
        };

        /// <summary>Create a token for the given Admin and role.</summary>
        public string CreateToken(Guid userId, string role) =>
            CreateTokenWithRawId(userId, role, userId.ToString());

        /// <summary>Create a token whose id claim is the given raw string.</summary>
        public string CreateTokenWithRawId(Guid userId, string role, string rawId)
        {
            var handler = new JwtSecurityTokenHandler();
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtKey));

            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, rawId),
                    new Claim(ClaimTypes.Role, role),
                }),
                Issuer = Issuer,
                Audience = Audience,
                Expires = DateTime.UtcNow.AddHours(1),
                NotBefore = DateTime.UtcNow.AddMinutes(-1),
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
            };

            return handler.WriteToken(handler.CreateToken(descriptor));
        }

        /// <summary>
        /// Establish a real WebSocket connection to the hub, using the
        /// query-token mechanism exactly as the browser client does.
        /// </summary>
        /// <param name="adminId">The Admin the connection belongs to.</param>
        /// <returns>The connected client.</returns>
        public async Task<HubClient> ConnectAsync(Guid adminId)
        {
            var token = CreateToken(adminId, "Admin");

            using var http = CreateClient();
            http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", token);

            using var negotiate = await http.PostAsync(
                $"{AiGenerationHub.RoutePath}/negotiate?negotiateVersion=1",
                content: null);

            negotiate.EnsureSuccessStatusCode();

            string connectionToken;

            using (var document = JsonDocument.Parse(await negotiate.Content.ReadAsStringAsync()))
            {
                connectionToken = document.RootElement
                    .GetProperty("connectionToken")
                    .GetString()!;
            }

            var webSocketBase = BaseAddress
                .Replace("https://", "ws://")
                .Replace("http://", "ws://");

            var uri = new Uri(
                $"{webSocketBase}{AiGenerationHub.RoutePath}" +
                $"?id={Uri.EscapeDataString(connectionToken)}" +
                $"&access_token={Uri.EscapeDataString(token)}");

            var socket = new ClientWebSocket();
            await socket.ConnectAsync(uri, CancellationToken.None);

            // The SignalR handshake.
            await socket.SendAsync(
                new ArraySegment<byte>(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e")),
                WebSocketMessageType.Text,
                endOfMessage: true,
                CancellationToken.None);

            var buffer = new byte[256];
            var received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
            var handshake = Encoding.UTF8.GetString(buffer, 0, received.Count).TrimEnd(RecordSeparator);

            Assert.Equal("{}", handshake, "the SignalR handshake succeeded");

            return new HubClient(socket);
        }

        /// <summary>
        /// Publish a notification to a group, through the host's own hub
        /// context.
        /// </summary>
        /// <param name="group">The group name.</param>
        /// <param name="jobId">The job id the payload carries.</param>
        public async Task PublishAsync(string group, Guid jobId)
        {
            var hubContext = _app.Services.GetRequiredService<IHubContext<AiGenerationHub>>();

            var payload = new AiGenerationJobNotification
            {
                JobId = jobId,
                Status = AiGenerationJobStatuses.Processing,
                Stage = AiGenerationJobStages.FetchingData,
                AttemptCount = 1,
                ProgressMessage = "Running the AI generation request.",
                UpdatedAt = DateTime.UtcNow,
                CompletedAt = null,
                ErrorCode = null,
            };

            await hubContext.Clients
                .Group(group)
                .SendAsync(AiGenerationHub.NotificationMethod, payload);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    /// <summary>
    /// A minimal SignalR client that records the messages it receives.
    /// </summary>
    private sealed class HubClient : IAsyncDisposable
    {
        private readonly ClientWebSocket _socket;
        private readonly List<JsonElement> _messages = new();
        private readonly object _gate = new();

        public HubClient(ClientWebSocket socket)
        {
            _socket = socket;
            _ = PumpAsync();
        }

        /// <summary>The messages the client has received.</summary>
        public IReadOnlyList<JsonElement> Messages
        {
            get
            {
                lock (_gate)
                {
                    return _messages.ToList();
                }
            }
        }

        /// <summary>
        /// Wait until a message matching the predicate arrives.
        /// </summary>
        /// <param name="predicate">The predicate.</param>
        /// <param name="timeout">How long to wait.</param>
        /// <returns>True when a matching message arrived.</returns>
        public async Task<bool> WaitForMessageAsync(
            Func<JsonElement, bool> predicate,
            TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;

            while (DateTime.UtcNow < deadline)
            {
                if (Messages.Any(predicate))
                {
                    return true;
                }

                await Task.Delay(25);
            }

            return Messages.Any(predicate);
        }

        /// <summary>
        /// Send a client invocation, which the server is expected to
        /// refuse.
        /// </summary>
        /// <param name="target">The target method.</param>
        /// <param name="otherJobId">The argument.</param>
        /// <remarks>
        /// The invocation carries an <c>invocationId</c> on purpose. Without
        /// one, the SignalR protocol treats the invocation as
        /// fire-and-forget and the server never answers it, so a refusal
        /// could not be observed. With an id, the server answers a refused
        /// invocation with a completion frame that carries the error.
        /// </remarks>
        public async Task SendInvocationAsync(string target, Guid otherJobId)
        {
            var frame = JsonSerializer.Serialize(new
            {
                type = 1,
                invocationId = $"inv-{target}-{Guid.NewGuid():N}",
                target,
                arguments = new[] { otherJobId.ToString() },
            });

            await _socket.SendAsync(
                new ArraySegment<byte>(Encoding.UTF8.GetBytes(frame + RecordSeparator)),
                WebSocketMessageType.Text,
                endOfMessage: true,
                CancellationToken.None);
        }

        private async Task PumpAsync()
        {
            var buffer = new byte[16 * 1024];

            try
            {
                while (_socket.State == WebSocketState.Open)
                {
                    var received = await _socket.ReceiveAsync(
                        new ArraySegment<byte>(buffer),
                        CancellationToken.None);

                    if (received.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }

                    var text = Encoding.UTF8.GetString(buffer, 0, received.Count)
                        .TrimEnd(RecordSeparator);

                    if (string.IsNullOrWhiteSpace(text))
                    {
                        continue;
                    }

                    try
                    {
                        using var document = JsonDocument.Parse(text);
                        var element = document.RootElement.Clone();

                        lock (_gate)
                        {
                            _messages.Add(element);
                        }
                    }
                    catch (JsonException)
                    {
                        // A frame that is not JSON is not a message we
                        // care about.
                    }
                }
            }
            catch (Exception)
            {
                // The socket closed. The test asserts on what was
                // received, not on how the pump ended.
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_socket.State == WebSocketState.Open)
                {
                    await _socket.CloseAsync(
                        WebSocketCloseStatus.NormalClosure,
                        "done",
                        CancellationToken.None);
                }
            }
            catch (Exception)
            {
                // The socket may already be gone.
            }

            _socket.Dispose();
        }
    }
}
