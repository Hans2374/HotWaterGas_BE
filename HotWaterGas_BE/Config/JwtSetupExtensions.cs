using System.Security.Claims;
using System.Text;
using System.Text.Json;
using HotWaterGas_BE.Hubs;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Services.DTOs;

namespace HotWaterGas_BE.Config;

public static class JwtSetupExtensions
{
    /// <summary>
    /// The <see cref="HttpContext.Items"/> key under which the authentication
    /// failure that was detected during token validation is parked, so that the
    /// challenge can report it with a single response write.
    /// </summary>
    private const string DeferredAuthErrorKey = "HotWaterGas.Jwt.DeferredAuthError";

    /// <summary>
    /// Adds the authentication setup to the service collection.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The configuration.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddJwtAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        var jwtOptions = configuration.GetSection(JwtTokenOptions.SectionName).Get<JwtTokenOptions>()
            ?? throw new InvalidOperationException("Jwt configuration is missing.");

        if (string.IsNullOrEmpty(jwtOptions.Key))
        {
            throw new InvalidOperationException("Jwt:Key is not configured.");
        }

        var googleClientId = configuration["Authentication:Google:ClientId"];
        var googleEnabled = !string.IsNullOrEmpty(googleClientId);

        // Build the authentication builder - this must only be called once
        var authBuilder = services
            .AddAuthentication(options =>
            {
                // JWT is primary for API authentication/authorization
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultSignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                // Explicitly set forbid/challenge defaults to JWT so that role-based
                // authorization failures (e.g., non-admin accessing admin endpoints)
                // produce a proper 403 JSON response instead of crashing with
                // "No authenticationScheme was specified, and there was no DefaultForbidScheme found."
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultForbidScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
            {
                // Using framework defaults for cookie configuration
                // Secure=Always is required for OAuth in production
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            })
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = jwtOptions.Issuer,
                    ValidAudience = jwtOptions.Audience,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.Key)),
                    ClockSkew = TimeSpan.FromMinutes(1)
                };

                options.Events = new JwtBearerEvents
                {
                    // ── OnMessageReceived ────────────────────────────────────────────────
                // The browser's WebSocket API cannot set an Authorization
                // header, so the SignalR client sends the access token as
                // the "access_token" QUERY parameter on the hub's WebSocket
                // URL. This handler moves that token into the Authorization
                // bearer header so the EXISTING validation path stays
                // authoritative — no signature, issuer, audience or expiry
                // logic is duplicated here.
                //
                // The extraction is restricted to EXACTLY the hub path. On
                // every other route the query parameter is ignored
                // completely and the header path is untouched.
                OnMessageReceived = context =>
                {
                    var request = context.HttpContext.Request;

                    // ── The path gate ───────────────────────────────────────
                    // Only the hub's own path may carry a query token. The
                    // SignalR negotiation endpoint
                    // (/hubs/ai-generation/negotiate) is NOT included: the
                    // SignalR client sends the Authorization header on that
                    // request, and the query parameter is ignored there.
                    if (!IsHubPath(request.Path.Value))
                    {
                        return Task.CompletedTask;
                    }

                    var values = request.Query["access_token"];
                    var queryToken = values.Count > 0 ? values[0] : null;

                    if (string.IsNullOrWhiteSpace(queryToken))
                    {
                        return Task.CompletedTask;
                    }

                    // ── Transfer the token to the bearer header ─────────────
                    // The JWT bearer handler reads the header first, so the
                    // existing validation — signature, issuer, audience,
                    // lifetime — applies unchanged to the query token.
                    request.Headers["Authorization"] = "Bearer " + queryToken;

                    // ── Remove the token from the query string ───────────────
                    // The URL is no longer needed by anything downstream, and
                    // leaving the token in it would expose it to every
                    // later logging path. The other query parameters — the
                    // SignalR connection id — are preserved exactly.
                    RedactAccessTokenFromQueryString(request);

                    // The token is NEVER logged here: not the token, not
                    // the query string, not a length, not a prefix.
                    return Task.CompletedTask;
                },

                // ── OnAuthenticationFailed ────────────────────────────────────────────
                // Fires when token parsing or validation throws. Covers expired,
                // malformed, and tampered tokens before the challenge is sent.
                OnAuthenticationFailed = context =>
                {
                    var logger = context.HttpContext.RequestServices
                        .GetRequiredService<ILogger<JwtBearerEvents>>();

                    var exceptionType = context.Exception.GetType().Name;
                    var path = context.HttpContext.Request.Path.Value;
                    var method = context.HttpContext.Request.Method;

                    // ── The hub path writes its error exactly once ────────
                    //
                    // On the hub path the response must be written ONCE.
                    // Writing it here AND letting the challenge write it
                    // again would start the response twice: the second
                    // write is followed by the framework's attempt to
                    // assign Response.StatusCode on a response that has
                    // already started, which Kestrel rejects — the client
                    // then observes a dropped connection instead of the
                    // 401.
                    //
                    // The error is therefore parked in HttpContext.Items
                    // and written by OnChallenge, which performs the
                    // single write for the whole request. Every other
                    // path keeps its existing behaviour untouched.
                    if (IsHubPath(path))
                    {
                        logger.LogWarning(
                            "JWT token rejected on the hub path. Path={Path} Method={Method} ExceptionType={ExceptionType}",
                            path, method, exceptionType);

                        context.HttpContext.Items[DeferredAuthErrorKey] = DescribeFailure(context.Exception);
                        context.NoResult();
                        return Task.CompletedTask;
                    }

                    // SecurityTokenExpiredException — structurally valid but past expiry
                    if (context.Exception is SecurityTokenExpiredException expired)
                    {
                        logger.LogWarning(
                            "JWT token expired. Path={Path} Method={Method} ExpiredAt={ExpiredAt}",
                            path, method, expired.Expires);

                        WriteAuthErrorAsync(
                            context,
                            StatusCodes.Status401Unauthorized,
                            "Session expired. Please log in again.",
                            "TOKEN_EXPIRED").Wait();

                        context.NoResult();
                        return Task.CompletedTask;
                    }

                    // Malformed / tampered token (invalid base64, wrong segment count,
                    // signature mismatch, unknown signing key)
                    if (context.Exception is SecurityTokenSignatureKeyNotFoundException
                        || context.Exception is SecurityTokenInvalidSignatureException
                        || context.Exception is SecurityTokenInvalidSigningKeyException
                        || context.Exception is SecurityTokenException
                        || context.Exception is ArgumentException)
                    {
                        logger.LogWarning(
                            "JWT token invalid. Path={Path} Method={Method} ExceptionType={ExceptionType}",
                            path, method, exceptionType);

                        WriteAuthErrorAsync(
                            context,
                            StatusCodes.Status401Unauthorized,
                            "Invalid authentication token.",
                            "INVALID_TOKEN").Wait();

                        context.NoResult();
                        return Task.CompletedTask;
                    }

                    // Catch-all for any unexpected auth exception
                    logger.LogWarning(
                        "JWT authentication failed. Path={Path} Method={Method} ExceptionType={ExceptionType}",
                        path, method, exceptionType);

                    WriteAuthErrorAsync(
                        context,
                        StatusCodes.Status401Unauthorized,
                        "Authentication failed.",
                        "AUTH_FAILED").Wait();

                    context.NoResult();
                    return Task.CompletedTask;
                },

                // ── OnChallenge ──────────────────────────────────────────────────
                // Fires when the auth middleware issues a 401 challenge.
                // Handles missing token, wrong scheme, and any case that bypassed
                // OnAuthenticationFailed. Prevents raw HTML / default payloads leaking.
                OnChallenge = context =>
                {
                    var logger = context.HttpContext.RequestServices
                        .GetRequiredService<ILogger<JwtBearerEvents>>();

                    // CRITICAL: Skip if this challenge is NOT for JWT Bearer
                    // This allows other auth schemes (like Google OAuth) to work
                    if (context.Scheme.Name != JwtBearerDefaults.AuthenticationScheme)
                    {
                        // This is NOT a JWT challenge - let it pass through to the correct handler
                        logger.LogInformation(
                            "[JWT.OnChallenge] Skipping - not a JWT challenge. Scheme={Scheme}",
                            context.Scheme?.Name ?? "unknown");
                        return Task.CompletedTask;
                    }

                    // Skip if already handled (e.g., OnAuthenticationFailed suppressed it)
                    if (context.Handled)
                    {
                        return Task.CompletedTask;
                    }

                    var path = context.HttpContext.Request.Path.Value;
                    var method = context.HttpContext.Request.Method;

                    // ── The deferred failure from OnAuthenticationFailed ────
                    //
                    // On the hub path the failure detected during token
                    // validation was parked instead of written, so that
                    // the response is written exactly once. Writing it
                    // here completes that single write and keeps the
                    // error code precise (TOKEN_EXPIRED vs
                    // INVALID_TOKEN).
                    if (context.HttpContext.Items.TryGetValue(DeferredAuthErrorKey, out var deferred)
                        && deferred is DeferredAuthError deferredError)
                    {
                        logger.LogWarning(
                            "Authentication challenge issued on the hub path. Path={Path} Method={Method} Code={Code}",
                            path, method, deferredError.Code);

                        return WriteChallengeErrorAsync(
                            context,
                            deferredError.Message,
                            deferredError.Code);
                    }

                    // OnChallenge fires when no valid bearer token reached the validation pipeline.
                    // Classify the failure into precise categories to return the correct error code.
                    var authHeader = context.HttpContext.Request.Headers.Authorization.ToString();

                    // Case A: Authorization header is entirely absent
                    if (string.IsNullOrEmpty(authHeader))
                    {
                        logger.LogWarning(
                            "Authentication required — no Authorization header provided. Path={Path} Method={Method}",
                            path, method);

                        return WriteChallengeErrorAsync(
                            context,
                            "Authentication required.",
                            "AUTH_REQUIRED");
                    }

                    // Token must start with "Bearer " (case-insensitive)
                    var bearerPrefix = "Bearer ";
                    if (!authHeader.StartsWith(bearerPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        logger.LogWarning(
                            "Invalid authorization scheme. Path={Path} Method={Method}",
                            path, method);

                        return WriteChallengeErrorAsync(
                            context,
                            "Invalid authorization scheme.",
                            "INVALID_TOKEN");
                    }

                    // Cases B & C: "Bearer" with no token OR whitespace-only token
                    var token = authHeader.Length > bearerPrefix.Length
                        ? authHeader.Substring(bearerPrefix.Length)
                        : string.Empty;

                    if (string.IsNullOrWhiteSpace(token))
                    {
                        logger.LogWarning(
                            "Bearer token missing or whitespace-only. Path={Path} Method={Method}",
                            path, method);

                        return WriteChallengeErrorAsync(
                            context,
                            "Invalid authentication token.",
                            "INVALID_TOKEN");
                    }

                    // Case D/E (defensive): Token was provided but still triggered OnChallenge.
                    // This means it was structurally present but failed deeper validation.
                    // If we reach here, OnAuthenticationFailed either didn't fire or
                    // the token bypassed the validation path entirely.
                    logger.LogWarning(
                        "Authentication challenge issued — token present but invalid. Path={Path} Method={Method}",
                        path, method);

                    return WriteChallengeErrorAsync(
                        context,
                        "Invalid authentication token.",
                        "INVALID_TOKEN");
                }
            };
            });
        // Add Google authentication if configured
        if (googleEnabled)
        {
            authBuilder.AddGoogle(options =>
            {
                options.ClientId = googleClientId!;
                options.ClientSecret = configuration["Authentication:Google:ClientSecret"] ?? string.Empty;
                // IMPORTANT: Use /signin-google as middleware callback path
                // This separates middleware handling from MVC callback
                options.CallbackPath = "/signin-google";
                options.SaveTokens = false;
                // SignInScheme must be the cookie scheme for external auth
                options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            });
        }

        services.AddAuthorization();

        return services;
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// The sanitized description of an authentication failure. It carries the
    /// message and the stable error code only — never anything that came out of
    /// the token itself.
    /// </summary>
    /// <param name="Message">The human-readable message.</param>
    /// <param name="Code">The stable error code.</param>
    private sealed record DeferredAuthError(string Message, string Code);

    /// <summary>
    /// Whether the request targets the SignalR hub's own path.
    /// </summary>
    /// <param name="path">The request path.</param>
    /// <returns>True when the path is the hub's path.</returns>
    private static bool IsHubPath(string? path) =>
        string.Equals(path, AiGenerationHub.RoutePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Describe an authentication failure with the same sanitized message and
    /// stable error code the non-hub path uses.
    /// </summary>
    /// <param name="exception">The exception the validation threw.</param>
    /// <returns>The sanitized description.</returns>
    private static DeferredAuthError DescribeFailure(Exception exception)
    {
        if (exception is SecurityTokenExpiredException)
        {
            return new DeferredAuthError("Session expired. Please log in again.", "TOKEN_EXPIRED");
        }

        if (exception is SecurityTokenSignatureKeyNotFoundException
            || exception is SecurityTokenInvalidSignatureException
            || exception is SecurityTokenInvalidSigningKeyException
            || exception is SecurityTokenException
            || exception is ArgumentException)
        {
            return new DeferredAuthError("Invalid authentication token.", "INVALID_TOKEN");
        }

        return new DeferredAuthError("Authentication failed.", "AUTH_FAILED");
    }

    /// <summary>
    /// Removes the <c>access_token</c> parameter from a request's query
    /// string, preserving every other parameter exactly.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <remarks>
    /// <para>
    /// The SignalR WebSocket URL carries the connection id as the
    /// <c>id</c> parameter, so every other parameter must survive. The
    /// query string is replaced wholesale rather than edited in place,
    /// because the token must not remain reachable through
    /// <see cref="Microsoft.AspNetCore.Http.HttpRequest.Query"/> either.
    /// </para>
    /// <para>
    /// The parameter name is matched case-insensitively: a client that
    /// spelled it differently would otherwise keep the token in the URL.
    /// </para>
    /// </remarks>
    private static void RedactAccessTokenFromQueryString(HttpRequest request)
    {
        if (!request.QueryString.HasValue)
        {
            return;
        }

        if (!request.Query.ContainsKey("access_token"))
        {
            return;
        }

        var preserved = request.Query
            .Where(pair => !string.Equals(pair.Key, "access_token", StringComparison.OrdinalIgnoreCase))
            .SelectMany(pair => pair.Value.Select(value => new KeyValuePair<string, string?>(pair.Key, value)))
            .ToArray();

        request.QueryString = preserved.Length == 0
            ? QueryString.Empty
            : QueryString.Create(preserved);
    }

    /// <summary>
    /// Writes a JSON auth error response inside OnAuthenticationFailed and suppresses
    /// further challenge processing by calling context.NoResult().
    /// Includes Response.HasStarted guard to prevent double-write in edge cases.
    /// </summary>
    private static Task WriteAuthErrorAsync(
        AuthenticationFailedContext context,
        int statusCode,
        string message,
        string code)
    {
        if (context.Response.HasStarted)
        {
            return Task.CompletedTask;
        }

        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.StatusCode = statusCode;

        var payload = new Services.DTOs.AuthErrorResponse
        {
            Message = message,
            Code = code
        };

        string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

        return context.Response.WriteAsync(json, default);
    }

    /// <summary>
    /// Writes a JSON auth error response inside OnChallenge and suppresses the default
    /// challenge response by calling context.HandleResponse().
    /// Includes Response.HasStarted guard to prevent double-write in edge cases.
    /// </summary>
    private static Task WriteChallengeErrorAsync(
        JwtBearerChallengeContext context,
        string message,
        string code)
    {
        if (context.Response.HasStarted)
        {
            return Task.CompletedTask;
        }

        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;

        var payload = new Services.DTOs.AuthErrorResponse
        {
            Message = message,
            Code = code
        };

        string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

        context.Response.WriteAsync(json, default).Wait();
        context.HandleResponse();
        return Task.CompletedTask;
    }
}
