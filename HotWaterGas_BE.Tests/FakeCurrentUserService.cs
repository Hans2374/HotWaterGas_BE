using Services.Interfaces;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// A stand-in for <see cref="ICurrentUserService"/> with a fixed identity.
/// </summary>
/// <remarks>
/// It resolves nothing from a real HTTP context: the identity is
/// supplied by the test. That makes the ownership assertions in the job
/// controller tests exact — the test knows which owner id the controller
/// passed to the service, and it can assert that it is the one it
/// staged.
/// </remarks>
public sealed class FakeCurrentUserService : ICurrentUserService
{
    private readonly Guid? _userId;
    private readonly string? _role;

    /// <summary>
    /// Construct a fake for the given owner.
    /// </summary>
    /// <param name="userId">The owner's identifier.</param>
    /// <param name="role">The owner's role. Defaults to <c>Admin</c>.</param>
    public FakeCurrentUserService(Guid userId, string role = "Admin")
    {
        _userId = userId;
        _role = role;
    }

    /// <summary>
    /// Construct a fake with no resolvable identity.
    /// </summary>
    public FakeCurrentUserService()
    {
        _userId = null;
        _role = null;
    }

    public Guid? UserId => _userId;

    public string? Email => "admin@test.invalid";

    public string? Role => _role;

    public bool IsAuthenticated => _userId.HasValue;
}
