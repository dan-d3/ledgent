namespace Ledgent.Core.Classification;

/// <summary>SPEC.md §5.4.</summary>
public enum ClassificationOutcome
{
    /// <summary>Write proceeds at the requested scope.</summary>
    Allow,

    /// <summary>Write proceeds, forced to <c>personal</c>. The caller is told.</summary>
    Downgrade,

    /// <summary>Nothing is persisted at any scope.</summary>
    Block,
}

/// <summary>
/// One rule match. SPEC.md §5.3.
/// <paramref name="Excerpt"/> is at most 32 characters and is omitted entirely for R1
/// and R4 matches, so that the retained classification record does not itself carry the
/// secret or the personal identifier it caught.
/// </summary>
public sealed record RuleHit(
    string RuleId,
    string Severity,
    int Start,
    int End,
    string? Excerpt);

/// <summary>SPEC.md §5.3. Retained with the entry (§5.1) so an incident can be reconstructed.</summary>
public sealed record ClassificationResult(
    ClassificationOutcome Outcome,
    IReadOnlyList<RuleHit> Rules,
    string Classifier,
    DateTimeOffset EvaluatedAt)
{
    public bool Blocked => Outcome == ClassificationOutcome.Block;

    /// <summary>
    /// The hits, with R1 and R4 excerpts already absent, suitable for returning to a
    /// caller in a <c>classification_blocked</c> error (§5.4).
    /// </summary>
    public IReadOnlyList<RuleHit> PublicRules => Rules;
}
