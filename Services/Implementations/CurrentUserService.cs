using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Services.Interfaces;

namespace Services.Implementations;

/// <summary>
/// Scoped service that reads and caches authenticated user identity from the
/// current HttpContext.User principal.
///
/// Claim resolution order (stops at first non-null value):
///   1. ClaimTypes.NameIdentifier  — standard "nameidentifier" URI; used by new tokens
///   2. "UserId"                  — legacy literal from older token versions
///   3. "sub"                     — plain "sub" string used by some JWT libraries
///
/// Role resolution order:
///   1. ClaimTypes.Role            — standard role claim
///
/// Email resolution:
///   1. ClaimTypes.Email          — standard email claim
/// </summary>
public class CurrentUserService : ICurrentUserService
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<CurrentUserService> _logger;

    private readonly Guid? _userId;
    private readonly string? _email;
    private readonly string? _role;

    public CurrentUserService(
        IHttpContextAccessor httpContextAccessor,
        ILogger<CurrentUserService> logger)
    {
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;

        var principal = _httpContextAccessor.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true)
        {
            _userId = null;
            _email = null;
            _role = null;
            return;
        }

        _userId = ExtractUserId(principal);
        _email = principal.FindFirstValue(ClaimTypes.Email);
        _role = principal.FindFirstValue(ClaimTypes.Role);

        LogResolvedIdentity();
    }

    public Guid? UserId => _userId;
    public string? Email => _email;
    public string? Role => _role;
    public bool IsAuthenticated => _userId.HasValue;

    private static Guid? ExtractUserId(ClaimsPrincipal principal)
    {
        return ResolveUserId(principal);
    }

    /// <summary>
    /// Resolves a user id from an authenticated principal.
    /// </summary>
    /// <param name="principal">The authenticated principal.</param>
    /// <returns>The user id, or <c>null</c> when the principal carries no
    /// resolvable id claim.</returns>
    /// <remarks>
    /// <para>
    /// This is the repository's <b>single</b> claim-resolution convention.
    /// It is public so that the components that read an identity outside
    /// an HTTP request — the SignalR hub, which resolves its group from
    /// <c>Context.User</c> — resolve the id exactly the way this service
    /// does, rather than growing a second, subtly different order.
    /// </para>
    /// <para>
    /// Resolution order (stops at the first non-null value):
    /// </para>
    /// <list type="number">
    ///   <item><description>
    ///   <see cref="ClaimTypes.NameIdentifier"/> — the standard
    ///   <c>nameidentifier</c> URI; used by new tokens.
    ///   </description></item>
    ///   <item><description>
    ///   <c>"UserId"</c> — the legacy literal from older token versions.
    ///   </description></item>
    ///   <item><description>
    ///   <c>"sub"</c> — the plain <c>sub</c> string used by some JWT
    ///   libraries.
    ///   </description></item>
    /// </list>
    /// </remarks>
    public static Guid? ResolveUserId(ClaimsPrincipal? principal)
    {
        if (principal is null)
        {
            return null;
        }

        // Priority 1: standard NameIdentifier claim
        // JwtSecurityTokenHandler serialises ClaimTypes.NameIdentifier to this URI
        var value = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!string.IsNullOrWhiteSpace(value) && Guid.TryParse(value.Trim(), out var id))
            return id;

        // Priority 2: legacy "UserId" string literal (pre-fix token versions)
        value = principal.FindFirstValue("UserId");
        if (!string.IsNullOrWhiteSpace(value) && Guid.TryParse(value.Trim(), out id))
            return id;

        // Priority 3: plain "sub" string claim
        value = principal.FindFirstValue("sub");
        if (!string.IsNullOrWhiteSpace(value) && Guid.TryParse(value.Trim(), out id))
            return id;

        return null;
    }

    private void LogResolvedIdentity()
    {
        // Log only when the resolved identity is valid — avoids noisy logs for every request
        if (_userId.HasValue)
        {
            _logger.LogDebug(
                "[CurrentUser] Resolved UserId={UserId} Email={Email} Role={Role}",
                _userId.Value, _email ?? "(null)", _role ?? "(null)");
        }
        else
        {
            _logger.LogWarning(
                "[CurrentUser] Authenticated principal but no resolvable user ID claim. " +
                "Ensure tokens are issued with ClaimTypes.NameIdentifier. " +
                "Set 'Microsoft.AspNetCore': 'Debug' in Logging to see all claim types.");
        }
    }
}
