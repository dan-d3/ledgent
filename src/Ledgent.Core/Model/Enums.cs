namespace Ledgent.Core.Model;

/// <summary>Visibility class of an entry. SPEC.md §3.5.</summary>
public enum Scope
{
    /// <summary>Never leaves the originating device (invariant I1).</summary>
    Personal,

    /// <summary>Visible to the project's members, explicitly unreviewed.</summary>
    Proposed,

    /// <summary>Reviewed, attributed, serialized into the repository.</summary>
    Canon,
}

/// <summary>SPEC.md §3.4.</summary>
public enum EntryKind
{
    Convention,
    Decision,
    Pitfall,
    State,
    Handoff,
}

/// <summary>SPEC.md §3.2. An agent must say which it is.</summary>
public enum Confidence
{
    Observed,
    Inferred,
}

/// <summary>
/// Wire names for the enums above. Written out explicitly rather than derived from a
/// JSON naming policy: these strings are the on-disk and on-the-wire contract, and a
/// policy change elsewhere must not be able to alter them.
/// </summary>
public static class Wire
{
    public static string ToWire(this Scope scope) => scope switch
    {
        Scope.Personal => "personal",
        Scope.Proposed => "proposed",
        Scope.Canon => "canon",
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, null),
    };

    public static string ToWire(this EntryKind kind) => kind switch
    {
        EntryKind.Convention => "convention",
        EntryKind.Decision => "decision",
        EntryKind.Pitfall => "pitfall",
        EntryKind.State => "state",
        EntryKind.Handoff => "handoff",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    public static string ToWire(this Confidence confidence) => confidence switch
    {
        Confidence.Observed => "observed",
        Confidence.Inferred => "inferred",
        _ => throw new ArgumentOutOfRangeException(nameof(confidence), confidence, null),
    };

    public static Scope ParseScope(string value) => value switch
    {
        "personal" => Scope.Personal,
        "proposed" => Scope.Proposed,
        "canon" => Scope.Canon,
        _ => throw new LedgentException(ErrorCode.InvalidEntry, $"unknown scope '{value}'", "scope"),
    };

    public static EntryKind ParseKind(string value) => value switch
    {
        "convention" => EntryKind.Convention,
        "decision" => EntryKind.Decision,
        "pitfall" => EntryKind.Pitfall,
        "state" => EntryKind.State,
        "handoff" => EntryKind.Handoff,
        _ => throw new LedgentException(ErrorCode.InvalidEntry, $"unknown kind '{value}'", "kind"),
    };

    public static Confidence ParseConfidence(string value) => value switch
    {
        "observed" => Confidence.Observed,
        "inferred" => Confidence.Inferred,
        _ => throw new LedgentException(
            ErrorCode.InvalidEntry, $"unknown confidence '{value}'", "confidence"),
    };
}
