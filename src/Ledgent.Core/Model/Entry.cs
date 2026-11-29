namespace Ledgent.Core.Model;

/// <summary>SPEC.md §3.2.1. An agent is never a principal; every entry is attributed.</summary>
public sealed record Author(string Id, string Display, string Idp, bool Verified);

/// <summary>
/// SPEC.md §3.2.2. A pointer, not a payload: must never carry file contents,
/// transcript excerpts, prompts or model output.
/// </summary>
public sealed record Provenance(string? Session = null, string? Commit = null, string? Pr = null)
{
    public static readonly Provenance Empty = new();
}

/// <summary>SPEC.md §6.4. Non-null exactly when scope is canon. Written at L2+.</summary>
public sealed record Promotion(
    string State,
    string Rationale,
    string ProposedBy,
    IReadOnlyList<string> ApprovedBy,
    string? Pr,
    string? MergedCommit,
    DateTimeOffset PromotedAt);

/// <summary>
/// One immutable fact about one project. SPEC.md §3.1.
/// Never mutated once persisted; corrections supersede (§3.7).
/// </summary>
public sealed record Entry
{
    public const string CurrentSchema = "ledgent/0.1";

    public required string Schema { get; init; }
    public required string Id { get; init; }
    public required string Project { get; init; }
    public required EntryKind Kind { get; init; }
    public required Scope Scope { get; init; }
    public required string Title { get; init; }
    public required string Body { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public IReadOnlyList<string> Paths { get; init; } = [];
    public required Author Author { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public required Confidence Confidence { get; init; }
    public Provenance Provenance { get; init; } = Provenance.Empty;
    public string? Supersedes { get; init; }

    /// <summary>
    /// Why the superseded entry was wrong. Non-null exactly when <see cref="Supersedes"/>
    /// is non-null.
    ///
    /// §4.6 requires a rationale on every supersession but §3.1 originally gave it
    /// nowhere to live, so it was validated and then discarded — the project kept a
    /// record of *what* the team used to believe with no record of *why* it changed,
    /// which is the half that matters when someone later asks whether the correction was
    /// sound.
    /// </summary>
    public string? SupersedesRationale { get; init; }

    public Promotion? Promotion { get; init; }

    /// <summary>
    /// Local-only bookkeeping, not part of the wire schema: set when this entry has
    /// been replaced via §3.7, so it can be excluded from briefs without mutating it.
    /// </summary>
    public string? SupersededBy { get; init; }

    public bool IsExpiredAt(DateTimeOffset now) => ExpiresAt is { } e && e <= now;

    public bool IsLiveAt(DateTimeOffset now) => SupersededBy is null && !IsExpiredAt(now);
}
