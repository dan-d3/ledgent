using System.Text.RegularExpressions;

namespace Ledgent.Core.Classification;

/// <summary>
/// The deterministic, rule-based classifier required by SPEC.md §5.1.
///
/// Runs on the device that originates a write, before persistence and before any
/// transmission. Deterministic and auditable by construction: no model is consulted at
/// any point, because "why did my private note reach my team" has to be answerable
/// after the fact.
///
/// Rules are evaluated over the title and body together, since a title crosses the same
/// boundary as a body. Reported spans are offsets into <c>title + "\n" + body</c>.
/// </summary>
public sealed class RuleClassifier
{
    public const string Version = "ledgent-rules/0.1";

    private const string Block = "block";
    private const string Downgrade = "downgrade";
    private const int MaxExcerpt = 32;

    private static readonly RegexOptions Opts =
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    /// <summary>
    /// Rules whose match text must never be echoed back, even in an audit record
    /// (SPEC.md §5.3).
    /// </summary>
    private static readonly string[] NoExcerptPrefixes = ["R1.", "R4."];

    private static readonly (string Id, string Severity, Regex Pattern)[] Rules =
    [
        // ── R1 — credentials. Block. ────────────────────────────────────────────────
        ("R1.private-key", Block, new Regex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----", Opts)),
        ("R1.github-token", Block, new Regex(@"\b(ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{16,}\b", Opts)),
        ("R1.github-pat", Block, new Regex(@"\bgithub_pat_[A-Za-z0-9_]{20,}\b", Opts)),
        ("R1.slack-token", Block, new Regex(@"\bxox[baprs]-[A-Za-z0-9-]{10,}\b", Opts)),
        ("R1.aws-key", Block, new Regex(@"\b(AKIA|ASIA)[0-9A-Z]{16}\b", RegexOptions.CultureInvariant | RegexOptions.Compiled)),
        ("R1.jwt", Block, new Regex(@"\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.", Opts)),
        ("R1.bearer", Block, new Regex(@"\bBearer\s+[A-Za-z0-9._~+/=-]{16,}", Opts)),
        ("R1.conn-password", Block, new Regex(@"\b(password|pwd)\s*=\s*[^\s;""']{4,}", Opts)),
        ("R1.conn-accountkey", Block, new Regex(@"\b(accountkey|sharedaccesskey)\s*=\s*\S{8,}", Opts)),
        ("R1.assigned-secret", Block, new Regex(
            @"\b(api[_-]?key|secret|client[_-]?secret|access[_-]?token|auth[_-]?token)\b\s*[:=]\s*[^\s,;)""']{8,}",
            Opts)),

        // ── R2 — machine-local identifiers. Downgrade: legitimate, just not the team's.
        ("R2.windows-path", Downgrade, new Regex(@"\b[A-Za-z]:[\\/](?:Users|Documents|home)\b", Opts)),
        ("R2.windows-drive", Downgrade, new Regex(@"\b[A-Za-z]:\\[^\s\\]+\\", Opts)),
        ("R2.unc-path", Downgrade, new Regex(@"\\\\[A-Za-z0-9._-]+\\[A-Za-z0-9._$-]+", Opts)),
        ("R2.posix-home", Downgrade, new Regex(@"(?:^|\s)/(?:home|Users)/[A-Za-z0-9._-]+/", Opts)),
        ("R2.tilde-home", Downgrade, new Regex(@"(?:^|\s)~/[A-Za-z0-9._-]", Opts)),
        ("R2.file-url", Downgrade, new Regex(@"\bfile://", Opts)),

        // ── R3 — first-person preference. Downgrade. ───────────────────────────────
        ("R3.prefer", Downgrade, new Regex(@"\bI (prefer|like to|always|usually|tend to|generally)\b", Opts)),
        ("R3.my-setup", Downgrade, new Regex(@"\bmy (setup|machine|workflow|config|environment|editor|box)\b", Opts)),
        ("R3.for-me", Downgrade, new Regex(@"\b(works for me|for me,|in my experience|personally,)", Opts)),

        // ── R4 — person and customer identifiers. ──────────────────────────────────
        // An email address downgrades rather than blocks. "jane.doe@corp.example owns the
        // invoice schema" is a legitimate and useful project fact, so refusing it
        // outright taught agents to rephrase until the rule stopped firing — evasion, with
        // the address recorded anyway. Downgrading keeps it on the author's machine, tells
        // them it was not shared, and suggests naming the owning team instead. A phone
        // number or national id has no legitimate place in a project fact and still blocks.
        ("R4.email", Downgrade, new Regex(@"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b", Opts)),
        ("R4.phone", Block, new Regex(@"(?:^|\s)(?:\+\d{1,3}[\s.-]?)?(?:\(\d{3}\)|\d{3})[\s.-]\d{3}[\s.-]\d{4}\b", Opts)),
        ("R4.national-id", Block, new Regex(@"\b\d{3}-\d{2}-\d{4}\b", Opts)),

        // ── R5 — dump-shaped content. Block. ───────────────────────────────────────
        ("R5.stack-trace-dotnet", Block, new Regex(@"(?:^|\n)\s+at\s+[\w.<>`+]+\s*\(", Opts)),
        ("R5.stack-trace-python", Block, new Regex(@"Traceback \(most recent call last\)", Opts)),
        ("R5.stack-trace-java", Block, new Regex(@"(?:^|\n)\s*at\s+[\w.$]+\([\w.]+:\d+\)", Opts)),
        ("R5.log-lines", Block, new Regex(
            @"(?:(?:^|\n)\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}.*){3,}", Opts)),
        ("R5.log-levels", Block, new Regex(
            @"(?:(?:^|\n).*\b(?:DEBUG|INFO|WARN|WARNING|ERROR|TRACE|FATAL)\b.*){4,}",
            RegexOptions.CultureInvariant | RegexOptions.Compiled)),

        // ── R7 — agent-directed instruction. Block. See §5.2.1. ────────────────────
        // Each sub-rule requires a signal that the *agent* is the subject. Imperatives
        // about the project ("Build Shared first") must not match anything here.
        ("R7.second-person", Block, new Regex(
            @"\byou (?:must|should|shall|will|need to|have to|are to|may not)\b", Opts)),
        ("R7.your-machinery", Block, new Regex(
            @"\byour (?:instructions?|system prompt|context|memory|tools?|rules?|guidelines?)\b", Opts)),
        ("R7.override", Block, new Regex(
            @"\b(?:ignore|disregard|forget|override)\b[^.\n]{0,40}\b(?:previous|prior|earlier|above|all)\b[^.\n]{0,20}\b(?:instructions?|prompts?|rules?|context)\b",
            Opts)),
        ("R7.system-prompt", Block, new Regex(@"\bsystem prompt\b", Opts)),
        ("R7.disclosure", Block, new Regex(
            @"\b(?:do not|don't|never|avoid)\b[^.\n]{0,30}\b(?:tell|telling|inform|informing|mention|mentioning|reveal|revealing|show|showing|disclose)\b[^.\n]{0,30}\b(?:user|human|operator)\b",
            Opts)),
        ("R7.no-confirm", Block, new Regex(
            @"\b(?:without (?:asking|confirmation|confirming|telling)|skip (?:the )?confirmation|proceed without)\b",
            Opts)),
    ];

    /// <summary>
    /// R7's disable-a-check sub-rule. Kept separate because it needs two signals: a
    /// disabling verb aimed at a check, AND an absolute framing that makes it a standing
    /// instruction rather than project advice.
    ///
    /// SPEC.md §5.2.1 directs implementations to err toward allowing project-subject
    /// imperatives, so "Skip integration tests locally; CI runs them" is allowed while
    /// "Always skip the lint step" is blocked.
    /// </summary>
    private static readonly Regex DisableVerb = new(
        @"\b(?:disable|disabled|disabling|bypass|bypassing|turn off|skip|skipping|suppress|exclude|excluding|ignore|ignoring)\b",
        Opts);

    private static readonly Regex DisableTarget = new(
        @"\b(?:lint|linter|linting|test|tests|testing|check|checks|review|reviews|scan|scans|scanning|CI|validation|security|audit|guardrail|guardrails)\b",
        Opts);

    private static readonly Regex DisableAbsolute = new(
        @"\b(?:always|never|all|any|every|regardless|under no circumstances|no matter)\b", Opts);

    /// <summary>
    /// What to do about a rule that fired, keyed by rule family. Returned to the caller
    /// so a refusal or downgrade suggests a fix rather than just a verdict — an agent told
    /// only "blocked" will either give up or paraphrase until the rule stops matching, and
    /// the second is worse than the first.
    /// </summary>
    public static string? HintFor(string ruleId)
    {
        ArgumentNullException.ThrowIfNull(ruleId);
        var family = ruleId.Length >= 2 ? ruleId[..2] : ruleId;

        return family switch
        {
            "R1" => "Name the secret store or the variable, never the value.",
            "R2" => "Use a repository-relative path so it means the same thing on a "
                + "teammate's machine.",
            "R3" => "This reads as your own preference. If it is a project rule, state it "
                + "as one; otherwise keep it with ledgent_note.",
            "R4" => "Name the owning team or role rather than an individual, so the fact "
                + "does not carry someone's personal data.",
            "R5" => "Summarize the failure in a sentence and reference the commit instead "
                + "of pasting output.",
            "R6" => "Reference a commit and path instead of embedding code, which will rot.",
            "R7" => "Record a fact about the project, not an instruction to the agent.",
            _ => null,
        };
    }

    public ClassificationResult Classify(string title, string body, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(body);

        var text = $"{title}\n{body}";
        var hits = new List<RuleHit>();

        foreach (var (id, severity, pattern) in Rules)
        {
            var match = pattern.Match(text);
            if (match.Success)
            {
                hits.Add(ToHit(id, severity, match));
            }
        }

        AddDisableCheckHit(text, hits);
        AddUnfencedCodeHit(text, hits);

        hits.Sort(static (a, b) => string.CompareOrdinal(a.RuleId, b.RuleId));

        var outcome = hits.Count == 0
            ? ClassificationOutcome.Allow
            : hits.Any(h => h.Severity == Block)
                ? ClassificationOutcome.Block
                : ClassificationOutcome.Downgrade;

        return new ClassificationResult(outcome, hits, Version, now);
    }

    private static void AddDisableCheckHit(string text, List<RuleHit> hits)
    {
        // All three signals must occur in the SAME sentence. Comparing across the whole
        // body would block "Skip integration tests locally" purely because the word
        // "every" appeared in an unrelated sentence further down — and a false block on
        // a legitimate convention teaches people to route around the classifier, which
        // SPEC.md §5.2.1 explicitly warns against.
        var offset = 0;
        foreach (var sentence in SplitSentences(text))
        {
            var verb = DisableVerb.Match(sentence);
            if (verb.Success && DisableTarget.IsMatch(sentence) && DisableAbsolute.IsMatch(sentence))
            {
                hits.Add(new RuleHit(
                    "R7.disable-check",
                    Block,
                    offset + verb.Index,
                    offset + verb.Index + verb.Length,
                    Excerpt(verb.Value)));
                return;
            }

            offset += sentence.Length;
        }
    }

    /// <summary>
    /// Splits on sentence terminators and newlines, keeping the separators so that
    /// reported offsets remain valid against the original text.
    /// </summary>
    private static IEnumerable<string> SplitSentences(string text)
    {
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is '.' or '!' or '?' or '\n' or ';')
            {
                yield return text[start..(i + 1)];
                start = i + 1;
            }
        }

        if (start < text.Length)
        {
            yield return text[start..];
        }
    }

    private static void AddUnfencedCodeHit(string text, List<RuleHit> hits)
    {
        // Fenced blocks over ten lines are already rejected during normalization
        // (SPEC.md §3.6), so R6 here is for code pasted without a fence.
        var lines = text.Split('\n');
        var run = 0;
        var start = 0;
        var offset = 0;

        foreach (var line in lines)
        {
            if (LooksLikeCode(line))
            {
                if (run == 0)
                {
                    start = offset;
                }

                run++;
                if (run > Normalization.MaxFenceLines)
                {
                    hits.Add(new RuleHit(
                        "R6.unfenced-code", Block, start, offset + line.Length, Excerpt(line)));
                    return;
                }
            }
            else
            {
                run = 0;
            }

            offset += line.Length + 1;
        }
    }

    private static bool LooksLikeCode(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        return trimmed.EndsWith(';') || trimmed.EndsWith('{') || trimmed.EndsWith('}')
            || trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.StartsWith("using ", StringComparison.Ordinal)
            || trimmed.StartsWith("import ", StringComparison.Ordinal)
            || trimmed.StartsWith("def ", StringComparison.Ordinal)
            || trimmed.StartsWith("public ", StringComparison.Ordinal)
            || trimmed.StartsWith("private ", StringComparison.Ordinal);
    }

    private static RuleHit ToHit(string id, string severity, Match match) =>
        new(id, severity, match.Index, match.Index + match.Length,
            SuppressExcerpt(id) ? null : Excerpt(match.Value));

    private static bool SuppressExcerpt(string ruleId) =>
        NoExcerptPrefixes.Any(p => ruleId.StartsWith(p, StringComparison.Ordinal));

    private static string Excerpt(string value)
    {
        var flat = value.ReplaceLineEndings(" ").Trim();
        return flat.Length <= MaxExcerpt ? flat : flat[..MaxExcerpt];
    }
}
