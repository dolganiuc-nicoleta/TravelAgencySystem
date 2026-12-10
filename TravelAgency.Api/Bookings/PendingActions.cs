using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using TravelAgency.Api.Auth;

namespace TravelAgency.Api.Bookings;

public enum PendingActionKind { SubmitBooking, CancelBooking, ApproveBooking, RejectBooking, PayBooking, RefundBooking }

/// <summary>
/// An action the assistant prepared but nobody has carried out yet. It belongs to one user, holds the
/// role they had when it was prepared, and expires after a few minutes.
/// </summary>
public sealed record PendingAction(
    string Id,
    int UserId,
    string Username,
    string Role,
    PendingActionKind Kind,
    int TargetId,
    IReadOnlyList<string> Extras,
    string Summary,
    DateTimeOffset ExpiresAt)
{
    internal long Sequence { get; init; }
}

/// <summary>
/// Actions the assistant proposes wait here until the user confirms them in the app. The model can only
/// add proposals; carrying one out needs the user's own confirm request, made with the same account, and
/// each proposal can be used once.
/// </summary>
public sealed class PendingActions(TimeProvider clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private const int MaxPerUser = 10;

    private readonly ConcurrentDictionary<string, PendingAction> _actions = new();
    private long _sequence;

    public PendingAction Add(ClaimsPrincipal user, PendingActionKind kind, int targetId, IReadOnlyList<string>? extras, string summary)
    {
        RemoveExpired();
        var userId = user.GetUserId();

        // A user never needs many open proposals; drop the oldest instead of growing without bound.
        foreach (var old in _actions.Values.Where(a => a.UserId == userId).OrderBy(a => a.Sequence).SkipLast(MaxPerUser - 1))
            _actions.TryRemove(old.Id, out _);

        var action = new PendingAction(
            Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
            userId, user.GetUsername(), user.GetRole(), kind, targetId, extras ?? [], summary,
            clock.GetUtcNow() + Lifetime)
        {
            Sequence = Interlocked.Increment(ref _sequence)
        };
        _actions[action.Id] = action;
        return action;
    }

    /// <summary>The proposal, if it exists, has not expired and belongs to this user; otherwise null.</summary>
    public PendingAction? Find(ClaimsPrincipal user, string id) =>
        _actions.TryGetValue(id, out var action) && IsUsableBy(action, user) ? action : null;

    /// <summary>Removes and returns the proposal so it can be carried out exactly once.</summary>
    public PendingAction? Take(ClaimsPrincipal user, string id)
    {
        if (!_actions.TryGetValue(id, out var action) || action.UserId != user.GetUserId())
            return null;
        if (!_actions.TryRemove(new KeyValuePair<string, PendingAction>(id, action)))
            return null; // another request took it first
        return IsUsableBy(action, user) ? action : null;
    }

    private bool IsUsableBy(PendingAction action, ClaimsPrincipal user) =>
        action.UserId == user.GetUserId() &&
        action.Role == user.GetRole() &&
        action.ExpiresAt > clock.GetUtcNow();

    private void RemoveExpired()
    {
        var now = clock.GetUtcNow();
        foreach (var (id, action) in _actions)
            if (action.ExpiresAt <= now)
                _actions.TryRemove(id, out _);
    }
}
