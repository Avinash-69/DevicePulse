using System.Security.Claims;
using DevicePulse.Api.Authorization;

namespace DevicePulse.Api.Services.Security;

/// <summary>
/// Read-only view of who is making the current request. Services depend on this rather than on
/// IHttpContextAccessor directly, which keeps them unit-testable and keeps claim-parsing in one place.
/// </summary>
public interface ICurrentUser
{
    int? UserId { get; }
    string? Email { get; }
    string? Name { get; }
    bool IsAuthenticated { get; }
    IReadOnlySet<string> Permissions { get; }
    string? IpAddress { get; }
    string? CorrelationId { get; }
    bool HasPermission(string permission);
}

public sealed class CurrentUser : ICurrentUser
{
    /// <summary>
    /// The user a piece of background work is acting for. Work that outlives the request which
    /// started it (the in-process simulator) has no HttpContext, so without this everything it
    /// audits — the devices it registers — would be recorded against nobody.
    /// </summary>
    private static readonly AsyncLocal<ActingUser?> Ambient = new();

    private readonly IHttpContextAccessor _accessor;

    public CurrentUser(IHttpContextAccessor accessor) => _accessor = accessor;

    /// <summary>
    /// Attributes everything awaited inside the returned scope to the given user, wherever there
    /// is no request principal. Identity only: it grants no permissions, which were checked when
    /// the work was started.
    /// </summary>
    public static IDisposable ActAs(int userId, string? email)
    {
        var previous = Ambient.Value;
        Ambient.Value = new ActingUser(userId, email);
        return new Restore(previous);
    }

    private ClaimsPrincipal? Principal => _accessor.HttpContext?.User;

    public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated ?? false;

    public int? UserId =>
        int.TryParse(Principal?.FindFirst(AppClaimTypes.UserId)?.Value, out var id) ? id : Ambient.Value?.UserId;

    public string? Email => Principal?.FindFirst(ClaimTypes.Email)?.Value ?? Ambient.Value?.Email;

    public string? Name => Principal?.FindFirst(ClaimTypes.Name)?.Value;

    public IReadOnlySet<string> Permissions =>
        Principal?.FindAll(AppClaimTypes.Permission).Select(c => c.Value).ToHashSet(StringComparer.Ordinal)
        ?? new HashSet<string>();

    public string? IpAddress =>
        _accessor.HttpContext?.Connection.RemoteIpAddress?.ToString();

    public string? CorrelationId =>
        _accessor.HttpContext?.Items[Middleware.CorrelationIdMiddleware.ItemKey] as string;

    public bool HasPermission(string permission) => Permissions.Contains(permission);

    private sealed record ActingUser(int UserId, string? Email);

    private sealed class Restore(ActingUser? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}
