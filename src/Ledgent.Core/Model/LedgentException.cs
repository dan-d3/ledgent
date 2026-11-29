namespace Ledgent.Core.Model;

/// <summary>SPEC.md §12. Stable codes carried on every tool error.</summary>
public enum ErrorCode
{
    InvalidEntry,
    UnknownField,
    ProjectUnknown,
    ScopeViolation,
    ClassificationBlocked,
    AuthorIsApprover,
    SupersedeInvalid,
    BudgetTooSmall,
    IdentityUnverified,
    NotPermitted,
    LevelUnsupported,
    LedgerContended,
    LedgerUnwritable,
}

public static class ErrorCodes
{
    public static string ToWire(this ErrorCode code) => code switch
    {
        ErrorCode.InvalidEntry => "invalid_entry",
        ErrorCode.UnknownField => "unknown_field",
        ErrorCode.ProjectUnknown => "project_unknown",
        ErrorCode.ScopeViolation => "scope_violation",
        ErrorCode.ClassificationBlocked => "classification_blocked",
        ErrorCode.AuthorIsApprover => "author_is_approver",
        ErrorCode.SupersedeInvalid => "supersede_invalid",
        ErrorCode.BudgetTooSmall => "budget_too_small",
        ErrorCode.IdentityUnverified => "identity_unverified",
        ErrorCode.NotPermitted => "not_permitted",
        ErrorCode.LevelUnsupported => "level_unsupported",
        ErrorCode.LedgerContended => "ledger_contended",
        ErrorCode.LedgerUnwritable => "ledger_unwritable",
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, null),
    };
}

public sealed class LedgentException : Exception
{
    public LedgentException(ErrorCode code, string message, string? field = null)
        : base(message)
    {
        Code = code;
        Field = field;
    }

    public ErrorCode Code { get; }

    /// <summary>
    /// The offending field, where there is one. SPEC.md §12 requires
    /// <c>invalid_entry</c> to name it.
    /// </summary>
    public string? Field { get; }

    public string WireCode => Code.ToWire();
}
