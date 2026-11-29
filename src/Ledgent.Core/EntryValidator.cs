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

    private static void ValidateProvenance(Provenance provenance)
    {
        if (provenance.Commit is { } commit && commit.Length is > 0 and < 7)
        {
            throw Invalid($"provenance.commit '{commit}' is shorter than 7 characters", "provenance");
        }
    }

    private static LedgentException Invalid(string message, string field) =>
        new(ErrorCode.InvalidEntry, message, field);
}
