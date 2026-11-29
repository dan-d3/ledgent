using System.Text.RegularExpressions;
using Ledgent.Core.Model;

namespace Ledgent.Core;

/// <summary>
/// Field constraints from SPEC.md §3.2, plus the invariants of §3.5 that can be checked
/// on a single entry in isolation.
/// </summary>
public static class EntryValidator
{
    public const int MaxTitle = 80;
    public const int MaxBody = 1200;
    public const int MaxTags = 8;
    public const int MaxTagLength = 24;
    public const int MaxPaths = 16;

    private static readonly Regex TagPattern =
        new(@"^[a-z0-9-]{1,24}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex MarkdownBlockStart =
        new(@"^\s*(?:[#>*+-]|\d+\.)\s", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex BulletLine =
        new(@"(?:^|\n)\s*(?:[*+-]|\d+\.)\s+\S", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>A git object name: hex, 7 to 64 characters.</summary>
    private static readonly Regex CommitPattern =
        new(@"^[0-9a-f]{7,64}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// An opaque session handle. Bounded and alphabet-restricted so prose cannot fit:
    /// §3.2.2 forbids provenance from carrying transcripts, and a shape constraint
    /// enforces that where a content scan would not, since the classifier runs over the
    /// title and body only.
    /// </summary>
    private static readonly Regex SessionPattern =
        new(@"^[A-Za-z0-9:_.\-]{1,128}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public const int MaxRationale = 500;

    /// <summary>Validates an entry, throwing <see cref="LedgentException"/> on the first problem.</summary>
    public static void Validate(Entry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (entry.Schema != Entry.CurrentSchema)
        {
            throw Invalid($"schema must be '{Entry.CurrentSchema}', got '{entry.Schema}'", "schema");
        }

        if (!Ulid.IsValid(entry.Id))
        {
            throw Invalid($"id must be a ULID, got '{entry.Id}'", "id");
        }

        ProjectKey.Validate(entry.Project);
        ValidateTitle(entry.Title);
        ValidateBody(entry.Body);
        ValidateTags(entry.Tags);
        ValidatePaths(entry.Paths);
        ValidateAuthor(entry.Author);
        ValidateExpiry(entry);
        ValidateSupersedes(entry);
        ValidatePromotion(entry);
        ValidateRetraction(entry);
        ValidateProvenance(entry.Provenance);
    }

    private static void ValidateTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw Invalid("title is required", "title");
        }

        if (title.Length > MaxTitle)
        {
            throw Invalid($"title is {title.Length} chars; the limit is {MaxTitle}", "title");
        }

        if (title.Contains('\n') || title.Contains('\r'))
        {
            throw Invalid("title must be a single line", "title");
        }

        // §3.2: "no markdown". Enforced narrowly — structural markdown only, so that a
        // title like "Use dotnet ef carefully" is unaffected while a heading, list item
        // or link is rejected.
        if (MarkdownBlockStart.IsMatch(title) || title.Contains('`') || title.Contains("](", StringComparison.Ordinal))
        {
            throw Invalid("title must not contain markdown structure", "title");
        }
    }

    /// <summary>
    /// The body constraints, callable before classification. The classifier runs ~35
    /// regexes, so an oversized body should be rejected on length first rather than
    /// scanned and then rejected.
    /// </summary>
    public static void ValidateBodyText(string body) => ValidateBody(body);

    private static void ValidateBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw Invalid("body is required", "body");
        }

        if (body.Length > MaxBody)
        {
            throw Invalid(
                $"body is {body.Length} chars after normalization; the limit is {MaxBody}. "
                    + "One fact per entry (SPEC.md §3.4)",
                "body");
        }

        // §3.4: one fact per entry, rejected where detectable cheaply. A list of three
        // or more items is the clearest such signal.
        if (BulletLine.Matches(body).Count >= 3)
        {
            throw Invalid(
                "body looks like a list of several facts; record one fact per entry so each "
                    + "can be reviewed, superseded and expired on its own (SPEC.md §3.4)",
                "body");
        }
    }

    private static void ValidateTags(IReadOnlyList<string> tags)
    {
        if (tags.Count > MaxTags)
        {
            throw Invalid($"{tags.Count} tags; the limit is {MaxTags}", "tags");
        }

        foreach (var tag in tags)
        {
            if (!TagPattern.IsMatch(tag))
            {
                throw Invalid($"tag '{tag}' must match [a-z0-9-] and be 1-{MaxTagLength} chars", "tags");
            }
        }

        if (tags.Distinct(StringComparer.Ordinal).Count() != tags.Count)
        {
            throw Invalid("tags must be distinct", "tags");
        }
    }

    private static void ValidatePaths(IReadOnlyList<string> paths)
    {
        if (paths.Count > MaxPaths)
        {
            throw Invalid($"{paths.Count} paths; the limit is {MaxPaths}", "paths");
        }

        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw Invalid("path must not be empty", "paths");
            }

            // §3.2: repo-relative POSIX paths, never absolute. An absolute path is both
            // meaningless to a teammate and a machine-local identifier (rule R2).
            if (path.StartsWith('/') || path.Contains('\\') || path.Contains(':'))
            {
                throw Invalid(
                    $"path '{path}' must be repo-relative and POSIX-style, never absolute", "paths");
            }

            if (path.Split('/').Any(s => s == ".."))
            {
                throw Invalid($"path '{path}' must not escape the repository", "paths");
            }
        }
    }

    private static void ValidateAuthor(Author author)
    {
        if (string.IsNullOrWhiteSpace(author.Id))
        {
            // I5: a server must not store an entry whose author it cannot name.
            throw new LedgentException(
                ErrorCode.ScopeViolation, "entry has no author (invariant I5)", "author");
        }

        if (!author.Id.Contains(':', StringComparison.Ordinal))
        {
            throw Invalid($"author id must be '<idp>:<subject>', got '{author.Id}'", "author");
        }

        if (string.IsNullOrWhiteSpace(author.Display))
        {
            throw Invalid("author display is required", "author");
        }
    }

    private static void ValidateExpiry(Entry entry)
    {
        var expires = entry.ExpiresAt;

        if (expires is null)
        {
            if (Decay.DefaultLifetime(entry.Kind) is not null)
            {
                throw Invalid(
                    $"{entry.Kind.ToWire()} entries must expire; only convention and decision may have "
                        + "a null expires_at (SPEC.md §3.8)",
                    "expires_at");
            }

            return;
        }

        if (expires <= entry.CreatedAt)
        {
            throw Invalid("expires_at must be after created_at", "expires_at");
        }
    }

    private static void ValidateSupersedes(Entry entry)
    {
        if (entry.Supersedes is { } target && !Ulid.IsValid(target))
        {
            throw Invalid($"supersedes must be a ULID, got '{target}'", "supersedes");
        }

        if (entry.Supersedes is not null && entry.Supersedes == entry.Id)
        {
            throw new LedgentException(
                ErrorCode.SupersedeInvalid, "an entry cannot supersede itself", "supersedes");
        }

        // §4.6: a supersession carries a rationale, and it must be kept.
        if (entry.Supersedes is null && entry.SupersedesRationale is not null)
        {
            throw Invalid(
                "supersedes_rationale is only meaningful on a supersession", "supersedes_rationale");
        }

        if (entry.Supersedes is not null)
        {
            if (string.IsNullOrWhiteSpace(entry.SupersedesRationale))
            {
                throw Invalid(
                    "a supersession must record why the original was wrong", "supersedes_rationale");
            }

            if (entry.SupersedesRationale.Length > MaxRationale)
            {
                throw Invalid(
                    $"supersedes_rationale is {entry.SupersedesRationale.Length} chars; "
                        + $"the limit is {MaxRationale}",
                    "supersedes_rationale");
            }
        }
    }

    private static void ValidatePromotion(Entry entry)
    {
        // §3.2: promotion is non-null exactly when scope is canon.
        var isCanon = entry.Scope == Scope.Canon;
        if (isCanon && entry.Promotion is null)
        {
            throw Invalid("a canon entry must carry a promotion record", "promotion");
        }

        if (!isCanon && entry.Promotion is not null)
        {
            throw Invalid(
                $"a {entry.Scope.ToWire()} entry must not carry a promotion record", "promotion");
        }
    }

    private static void ValidateRetraction(Entry entry)
    {
        if (entry.Retraction is not { } retraction)
        {
            return;
        }

        if (entry.Scope == Scope.Canon)
        {
            // §6.6: withdrawing canon is a reviewed git revert, not a local retraction.
            // Allowing both would give one principal a way to remove reviewed team canon
            // without review.
            throw new LedgentException(
                ErrorCode.ScopeViolation,
                "canon cannot be retracted; revoke it by reverting the canon file so the "
                    + "withdrawal is reviewed like the promotion was (SPEC.md §6.6)",
                "retraction");
        }

        if (string.IsNullOrWhiteSpace(retraction.Reason))
        {
            throw Invalid("a retraction must record why the entry was withdrawn", "retraction");
        }

        if (retraction.Reason.Length > MaxRationale)
        {
            throw Invalid(
                $"retraction reason is {retraction.Reason.Length} chars; the limit is {MaxRationale}",
                "retraction");
        }

        if (string.IsNullOrWhiteSpace(retraction.By))
        {
            throw Invalid("a retraction must name who withdrew the entry", "retraction");
        }
    }

    /// <summary>
    /// §3.2.2. Provenance is a pointer, not a payload.
    ///
    /// These used to be almost unconstrained, which left a hole: the classifier scans the
    /// title and body, so arbitrary text in <c>commit</c> or <c>session</c> reached
    /// storage — and, at L2, the ledger branch — without ever being examined. A
    /// transcript, a prompt or a secret could ride along in a field nobody inspects.
    /// Tight shapes close it deterministically, which a content scan on a free-form field
    /// could not do reliably.
    /// </summary>
    private static void ValidateProvenance(Provenance provenance)
    {
        if (provenance.Commit is { } commit && commit.Length > 0)
        {
            if (!CommitPattern.IsMatch(commit))
            {
                throw Invalid(
                    $"provenance.commit must be 7-64 lowercase hex characters, got '{Clip(commit)}'",
                    "provenance");
            }
        }

        if (provenance.Session is { } session && session.Length > 0
            && !SessionPattern.IsMatch(session))
        {
            throw Invalid(
                "provenance.session must be an opaque handle of at most 128 characters "
                    + "([A-Za-z0-9:_.-]); it must never carry a transcript or prompt text",
                "provenance");
        }

        if (provenance.Pr is { } pr && pr.Length > 0)
        {
            if (pr.Length > 2048
                || !Uri.TryCreate(pr, UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttps)
            {
                throw Invalid(
                    $"provenance.pr must be an https URL, got '{Clip(pr)}'", "provenance");
            }
        }
    }

    /// <summary>Truncates a rejected value so an error message cannot echo a payload.</summary>
    private static string Clip(string value) =>
        value.Length <= 24 ? value : value[..24] + "...";

    private static LedgentException Invalid(string message, string field) =>
        new(ErrorCode.InvalidEntry, message, field);
}
