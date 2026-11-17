using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Services.Implementations;

namespace HotWaterGas_BE.Hubs;

/// <summary>
/// The SignalR hub that carries AI-generation job notifications to the
/// Admin who owns the job.
/// </summary>
/// <remarks>
/// <para>
/// <b>The hub is a receiver, not an API.</b> It exposes no client-callable
/// method at all. A client cannot subscribe to a job, cannot choose a
/// group, and cannot ask the server for a job's details. Everything the
/// client learns over this channel arrives as a server-initiated
/// notification, and the payload carries metadata only (§7.12).
/// </para>
/// <para>
/// <b>The group is derived from the authenticated identity.</b> The
/// connection joins exactly one group — <c>admin:{UserId}</c> — and the
/// user id comes from the server-side authenticated principal. It is
/// never taken from the client, so a connection can only ever receive
/// notifications for its own Admin.
/// </para>
/// <para>
/// <b>REST remains authoritative.</b> The payload is a hint that
/// something changed. The client re-fetches the full job — including the
/// draft — through REST after every notification, on reconnect and after
/// a browser refresh. No state is trusted from this channel.
/// </para>
/// </remarks>
[Authorize(Roles = "Admin")]
public sealed class AiGenerationHub : Hub
{
    /// <summary>
    /// The hub's route. The query-token extraction in
    /// <c>JwtSetupExtensions</c> is restricted to exactly this path.
    /// </summary>
    public const string RoutePath = "/hubs/ai-generation";

    /// <summary>The prefix of the per-Admin group name.</summary>
    public const string GroupNamePrefix = "admin:";

    /// <summary>
    /// The client method the notifications are sent through.
    /// </summary>
    public const string NotificationMethod = "AiJobChanged";

    /// <summary>
    /// The group name for one Admin.
    /// </summary>
    /// <param name="userId">The Admin's user id.</param>
    /// <returns>The group name, <c>admin:{UserId}</c>.</returns>
    public static string GroupNameFor(Guid userId) => $"{GroupNamePrefix}{userId}";

    /// <summary>
    /// Joins the connection to its own Admin's group.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The user id is resolved from <see cref="HubCallerContext.User"/> —
    /// the principal the JWT bearer handler produced — using the
    /// repository's established claim convention
    /// (<see cref="ClaimTypes.NameIdentifier"/>, then <c>"UserId"</c>, then
    /// <c>"sub"</c>). A client cannot influence it.
    /// </para>
    /// <para>
    /// If the principal carries no usable Admin id, the connection is
    /// aborted. It is <b>not</b> joined to a fallback or shared group: a
    /// connection that cannot be attributed to exactly one Admin receives
    /// nothing at all, rather than everything.
    /// </para>
    /// </remarks>
    public override async Task OnConnectedAsync()
    {
        var userId = ResolveOwnerId(Context.User);

        if (userId is null)
        {
            // Fail the connection safely. No group is joined, so the
            // connection can receive nothing.
            //
            // HubCallerContext.Abort() is the supported .NET 8 API for
            // terminating a connection from the server. It returns void:
            // the abort is applied to the transport, and the connection
            // ends.
            Context.Abort();
            return;
        }

        await Groups.AddToGroupAsync(
            Context.ConnectionId,
            GroupNameFor(userId.Value),
            Context.ConnectionAborted);

        await base.OnConnectedAsync();
    }

    /// <summary>
    /// Resolves the Admin's user id from the authenticated principal.
    /// </summary>
    /// <param name="principal">The authenticated principal.</param>
    /// <returns>The Admin's user id, or <c>null</c> when the principal
    /// carries none.</returns>
    private static Guid? ResolveOwnerId(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        // The same claim-resolution order the rest of the backend uses.
        return CurrentUserService.ResolveUserId(principal);
    }
}
