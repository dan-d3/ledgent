using Ledgent.Core.Model;

namespace Ledgent.Core;

/// <summary>
/// Expiry defaults and renewal. SPEC.md §3.8.
///
/// Every entry expires by default. This is the answer to the standard failure of shared
/// context tools: a <c>state</c> entry nobody read within a week was noise, and a
/// reviewed fact earns a longer life.
/// </summary>
public static class Decay
{
    public static readonly TimeSpan StateLifetime = TimeSpan.FromDays(7);
    public static readonly TimeSpan HandoffLifetime = TimeSpan.FromDays(30);
    public static readonly TimeSpan PitfallLifetime = TimeSpan.FromDays(90);

    /// <summary>SPEC.md §3.8: promotion extends a pitfall. Used at L2+.</summary>
    public static readonly TimeSpan PromotedPitfallLifetime = TimeSpan.FromDays(180);

    /// <summary>Default lifetime for a kind, or null where entries do not expire.</summary>
    public static TimeSpan? DefaultLifetime(EntryKind kind) => kind switch
    {
        EntryKind.State => StateLifetime,
        EntryKind.Handoff => HandoffLifetime,
        EntryKind.Pitfall => PitfallLifetime,
        EntryKind.Convention => null,
        EntryKind.Decision => null,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>
    /// Computes <c>expires_at</c>. A client may ask for a shorter lifetime but never a
    /// longer one (§3.8), so a request that exceeds the default is clamped rather than
    /// rejected — the agent asking for too long is not an error, it just does not get it.
    /// </summary>
    public static DateTimeOffset? ComputeExpiry(
        EntryKind kind, DateTimeOffset createdAt, TimeSpan? requestedLifetime)
    {
        var @default = DefaultLifetime(kind);

        if (requestedLifetime is not { } requested)
        {
            return @default is { } d ? createdAt + d : null;
        }

        if (requested <= TimeSpan.Zero)
        {
            throw new LedgentException(
                ErrorCode.InvalidEntry, "requested lifetime must be positive", "expires_at");
        }

        var effective = @default is { } limit && requested > limit ? limit : requested;
        return createdAt + effective;
    }

    /// <summary>
    /// SPEC.md §4.8: marking a pitfall useful renews it to a full lifetime. Any other
    /// kind is unaffected, and the caller is told the effect was <c>none</c>.
    /// </summary>
    public static DateTimeOffset? Renew(EntryKind kind, DateTimeOffset now) =>
        kind == EntryKind.Pitfall ? now + PitfallLifetime : null;

    public static bool IsRenewable(EntryKind kind) => kind == EntryKind.Pitfall;
}
