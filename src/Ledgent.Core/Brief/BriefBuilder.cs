using System.Globalization;
using System.Text;
using Ledgent.Core.Model;

namespace Ledgent.Core.Brief;

public sealed record BriefRequest
{
    public required string Project { get; init; }
    public required string PrincipalId { get; init; }
    public required int TokenBudget { get; init; }
    public string? TaskHint { get; init; }
    public IReadOnlyCollection<EntryKind>? Kinds { get; init; }
    public bool IncludeUnverified { get; init; } = true;
}

public sealed record OmittedGroup(int Count, string Reason);

public sealed record BriefResult(
    string Markdown,
    IReadOnlyList<string> EntryIds,
    int TokensEstimated,
    IReadOnlyList<OmittedGroup> Omitted,
    int LedgerAgeSeconds);

/// <summary>
/// Brief assembly. SPEC.md §8.
///
/// Normative and deterministic: given identical inputs and store state this produces
/// byte-identical markdown. No model is consulted — a brief is an assembly of stored
/// text, never a generation (§8.5), because the moment it is rewritten the citations
/// stop meaning anything.
/// </summary>
public sealed class BriefBuilder
{
    public const int MinBudget = 256;
    public const int MaxBudget = 8000;

    /// <summary>§8.2: 5% of the budget is held back for headers and citations.</summary>
    private const double Overhead = 0.05;

    private static readonly (string Header, double Share, EntryKind[] Kinds, bool OthersOnly)[] Sections =
    [
        ("## Conventions", 0.35, [EntryKind.Convention], false),
        ("## Decisions", 0.25, [EntryKind.Decision], false),
        ("## Pitfalls", 0.25, [EntryKind.Pitfall], false),
        ("## Live work — others", 0.15, [EntryKind.State, EntryKind.Handoff], true),
    ];

    public BriefResult Build(
        BriefRequest request,
        IReadOnlyList<Entry> candidates,
        IReadOnlyDictionary<string, (int Useful, int Negative)> feedback,
        DateTimeOffset now,
        int ledgerAgeSeconds = 0)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(candidates);

        if (request.TokenBudget < MinBudget)
        {
            throw new LedgentException(
                ErrorCode.BudgetTooSmall,
                $"token_budget must be at least {MinBudget}, got {request.TokenBudget}",
                "token_budget");
        }

        var budget = Math.Min(request.TokenBudget, MaxBudget);
        var usable = budget - (int)Math.Ceiling(budget * Overhead);
        var hintTokens = Tokenize(request.TaskHint);

        var omitted = new List<OmittedGroup>();
        var pool = candidates.ToList();

        if (!request.IncludeUnverified)
        {
            var before = pool.Count;
            pool = pool.Where(e => e.Author.Verified).ToList();
            if (before != pool.Count)
            {
                omitted.Add(new OmittedGroup(before - pool.Count, "unverified authorship excluded"));
            }
        }

        if (request.Kinds is { Count: > 0 })
        {
            pool = pool.Where(e => request.Kinds.Contains(e.Kind)).ToList();
        }

        // Rank every section up front so budget roll-down (§8.2) can be a single pass.
        var ranked = new List<Entry>[Sections.Length];
        for (var i = 0; i < Sections.Length; i++)
        {
            var (_, _, kinds, othersOnly) = Sections[i];
            ranked[i] = pool
                .Where(e => kinds.Contains(e.Kind))
                .Where(e => !othersOnly || e.Author.Id != request.PrincipalId)
                .Select(e => (Entry: e, Score: Score(e, hintTokens, feedback, now)))
                .OrderByDescending(x => x.Score)
                .ThenByDescending(x => x.Entry.Id, StringComparer.Ordinal)
                .Select(x => x.Entry)
                .ToList();
        }

        var allowance = new int[Sections.Length];
        for (var i = 0; i < Sections.Length; i++)
        {
            allowance[i] = (int)Math.Floor(usable * Sections[i].Share);
        }

        var selected = new List<Entry>[Sections.Length];
        for (var i = 0; i < Sections.Length; i++)
        {
            selected[i] = [];
        }

        var skipped = 0;

        // Two passes: the first spends each section's own share and rolls the remainder
        // down; the second wraps the leftover back to the start (§8.2).
        var carry = 0;
        for (var pass = 0; pass < 2; pass++)
        {
            for (var i = 0; i < Sections.Length; i++)
            {
                var available = (pass == 0 ? allowance[i] : 0) + carry;
                carry = 0;

                foreach (var entry in ranked[i])
                {
                    if (selected[i].Contains(entry))
                    {
                        continue;
                    }

                    var cost = TokenEstimator.Estimate(RenderLine(entry, now));
                    if (cost <= available)
                    {
                        selected[i].Add(entry);
                        available -= cost;
                    }
                    else if (pass == 1)
                    {
                        skipped++;
                    }
                }

                carry = available;
            }
        }

        if (skipped > 0)
        {
            omitted.Add(new OmittedGroup(skipped, "token budget"));
        }

        var markdown = Render(selected, now);
        var ids = selected.SelectMany(s => s).Select(e => e.Id).ToList();

        return new BriefResult(
            markdown, ids, TokenEstimator.Estimate(markdown), omitted, ledgerAgeSeconds);
    }

    /// <summary>§8.3. score = w_scope × w_relevance × w_recency × w_feedback.</summary>
    internal static double Score(
        Entry entry,
        IReadOnlySet<string> hintTokens,
        IReadOnlyDictionary<string, (int Useful, int Negative)> feedback,
        DateTimeOffset now)
    {
        var scope = entry.Scope switch
        {
            Scope.Canon => 1.0,
            Scope.Personal => 0.8,
            Scope.Proposed => 0.6,
            _ => 0.6,
        };

        var relevance = 1.0
            + (0.5 * Overlap(entry.Tags, hintTokens))
            + (0.5 * PathOverlap(entry.Paths, hintTokens));

        var recency = entry.ExpiresAt is { } expires && entry.Kind is not (EntryKind.Convention or EntryKind.Decision)
            ? Lerp(entry.CreatedAt, expires, now)
            : 1.0;

        var tally = feedback.TryGetValue(entry.Id, out var f) ? f : (Useful: 0, Negative: 0);
        var feedbackWeight = Math.Min(1.5, Math.Pow(1.25, tally.Useful));
        if (tally.Negative > 0)
        {
            feedbackWeight *= 0.4;
        }

        return scope * relevance * recency * feedbackWeight;
    }

    /// <summary>
    /// Fraction of an entry's tags that appear in the task hint. Defined here because
    /// §8.3 says "tag overlap" without fixing a formula, and determinism needs one.
    /// </summary>
    private static double Overlap(IReadOnlyList<string> tags, IReadOnlySet<string> hintTokens)
    {
        if (tags.Count == 0 || hintTokens.Count == 0)
        {
            return 0;
        }

        var hits = tags.Count(t => hintTokens.Contains(t));
        return (double)hits / tags.Count;
    }

    private static double PathOverlap(IReadOnlyList<string> paths, IReadOnlySet<string> hintTokens)
    {
        if (paths.Count == 0 || hintTokens.Count == 0)
        {
            return 0;
        }

        var hits = paths.Count(p => p
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(StripExtension)
            .Any(hintTokens.Contains));
        return (double)hits / paths.Count;
    }

    private static string StripExtension(string segment)
    {
        var dot = segment.IndexOf('.', StringComparison.Ordinal);
        return (dot > 0 ? segment[..dot] : segment).ToLowerInvariant();
    }

    private static double Lerp(DateTimeOffset from, DateTimeOffset to, DateTimeOffset now)
    {
        var span = (to - from).TotalSeconds;
        if (span <= 0)
        {
            return 0.5;
        }

        var elapsed = Math.Clamp((now - from).TotalSeconds / span, 0, 1);
        return 1.0 - (0.5 * elapsed);
    }

    private static IReadOnlySet<string> Tokenize(string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        var tokens = hint
            .ToLowerInvariant()
            .Split(
                [' ', '\t', '\n', ',', '.', ';', ':', '/', '\\', '(', ')', '[', ']', '"', '\'', '_'],
                StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length > 1);

        return new HashSet<string>(tokens, StringComparer.Ordinal);
    }

    private static string Render(List<Entry>[] selected, DateTimeOffset now)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < Sections.Length; i++)
        {
            if (selected[i].Count == 0)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(Sections[i].Header).Append('\n');
            foreach (var entry in selected[i])
            {
                sb.Append(RenderLine(entry, now));
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// §8.4. Every line carries a short id, author and age. Two independent markers:
    /// <c>unreviewed</c> when the entry has passed no promotion gate, and
    /// <c>unverified:</c> when authorship itself is not verified.
    /// </summary>
    internal static string RenderLine(Entry entry, DateTimeOffset now)
    {
        var meta = new List<string>(3);

        if (entry.Scope == Scope.Proposed)
        {
            meta.Add("unreviewed");
        }

        meta.Add(entry.Author.Verified
            ? entry.Author.Display
            : $"unverified: {entry.Author.Display}");

        meta.Add(Age(entry.CreatedAt, now));

        if (entry.Kind == EntryKind.State && entry.Paths.Count > 0)
        {
            meta.Add($"holds {string.Join(", ", entry.Paths)}");
        }

        var body = entry.Body.ReplaceLineEndings(" ").Trim();
        return $"- `[{Short(entry.Id)}]` ({string.Join(" · ", meta)}) {body}\n";
    }

    /// <summary>
    /// §8.4: the last six characters of the ULID. The leading characters are a
    /// millisecond timestamp, so entries written in one burst would all cite the same
    /// prefix; the tail is random, unique and stable.
    /// </summary>
    private static string Short(string id) => id.Length <= 6 ? id : id[^6..];

    private static string Age(DateTimeOffset created, DateTimeOffset now)
    {
        var elapsed = now - created;
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        if (elapsed.TotalHours < 1)
        {
            return $"{(int)elapsed.TotalMinutes}m";
        }

        if (elapsed.TotalHours < 48)
        {
            return $"{(int)elapsed.TotalHours}h";
        }

        return string.Create(
            CultureInfo.InvariantCulture, $"{(int)elapsed.TotalDays}d");
    }
}
