using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ledgent.Core;
using Ledgent.Core.Brief;
using Ledgent.Core.Model;
using ModelContextProtocol.Server;

namespace Ledgent.Server;

/// <summary>
/// The L1 tool surface: six of the nine tools in SPEC.md §4. <c>promote</c> and
/// <c>claim</c> require L2, and <c>audit</c> requires L3; neither is exposed here,
/// because a tool that silently does less than the spec says is worse than an absent one.
///
/// There is deliberately no tool that writes <c>canon</c> (invariant I2).
///
/// Errors are returned as a JSON object carrying the stable code from §12 rather than
/// thrown, so that an agent can tell a blocked write from a transport failure and act on
/// the reason instead of retrying.
/// </summary>
[McpServerToolType]
public sealed class LedgentTools(Ledger ledger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    [McpServerTool(Name = "ledgent_brief")]
    [Description(
        "Assemble a token-budgeted, cited brief of what is known about a project: "
        + "conventions, decisions, live pitfalls, and other people's current work. "
        + "Call this at the start of a task. Every line carries its author and age; "
        + "lines marked 'unreviewed' have passed no review, and 'unverified:' means the "
        + "authorship itself is not proven.")]
    public string Brief(
        [Description("Project key (git:host/owner/repo or proj:authority/slug), or a git remote URL.")]
        string project,
        [Description("Token budget for the brief, 256-8000. The result will not exceed it.")]
        int tokenBudget = 2000,
        [Description("What the task is about. Steers ranking; does not filter.")]
        string? taskHint = null)
        => Guard(() =>
        {
            var result = ledger.Brief(new BriefRequest
            {
                Project = LedgentHost.ResolveProject(project),
                PrincipalId = ledger.Principal.Id,
                TokenBudget = tokenBudget,
                TaskHint = taskHint,
            });

            return new
            {
                ok = true,
                markdown = result.Markdown,
                entry_ids = result.EntryIds,
                tokens_estimated = result.TokensEstimated,
                token_estimator = TokenEstimator.Name,
                omitted = result.Omitted.Select(o => new { count = o.Count, reason = o.Reason }),
                // L1 has no remote ledger, so the data is always current. The field is
                // reported anyway because §4.1 requires it and a caller should not have
                // to special-case conformance levels.
                ledger_age_seconds = result.LedgerAgeSeconds,
            };
        });

    [McpServerTool(Name = "ledgent_search")]
    [Description(
        "Search this project's entries by text when the brief is not enough. "
        + "Never returns another principal's personal entries.")]
    public string Search(
        [Description("Project key or git remote URL.")] string project,
        [Description("Substring to match against title, body and tags.")] string query,
        [Description("Optional kinds: convention, decision, pitfall, state, handoff.")]
        string[]? kinds = null,
        [Description("Include expired entries. Default false.")] bool includeExpired = false,
        [Description("Maximum entries to return, 1-200.")] int limit = 20)
        => Guard(() =>
        {
            var entries = ledger.Search(
                LedgentHost.ResolveProject(project),
                query,
                ParseKinds(kinds),
                scopes: null,
                includeExpired,
                limit);

            return new { ok = true, entries = entries.Select(Summarize), truncated = entries.Count >= limit };
        });

    [McpServerTool(Name = "ledgent_note")]
    [Description(
        "Record something for yourself only. This never leaves this machine and no "
        + "teammate can ever read it. Use it for workstyle preferences, local setup and "
        + "scratch notes — anything that is true for you rather than for the project.")]
    public string Note(
        [Description("Project key or git remote URL.")] string project,
        [Description("One line, at most 80 characters, no markdown.")] string title,
        [Description("The note. One fact, at most 1200 characters.")] string body,
        [Description("convention, decision, pitfall, state or handoff.")] string kind,
        [Description("Up to 8 lowercase tags.")] string[]? tags = null,
        [Description("Up to 16 repo-relative POSIX paths.")] string[]? paths = null)
        => Guard(() =>
        {
            var result = ledger.Note(
                LedgentHost.ResolveProject(project),
                title,
                body,
                Wire.ParseKind(kind),
                tags,
                paths);

            return new
            {
                ok = true,
                id = result.Entry.Id,
                scope = result.Entry.Scope.ToWire(),
                expires_at = result.Entry.ExpiresAt,
            };
        });

    [McpServerTool(Name = "ledgent_propose")]
    [Description(
        "Record a fact about this project for the team. The write is checked locally "
        + "first: if it looks personal or machine-specific it is stored as personal "
        + "instead and the response says so, and if it contains a credential or personal "
        + "data it is refused outright. A proposed entry is visible but unreviewed; "
        + "becoming team canon requires a reviewed promotion, which is not available at "
        + "this conformance level.")]
    public string Propose(
        [Description("Project key or git remote URL.")] string project,
        [Description("One line, at most 80 characters, no markdown.")] string title,
        [Description("One fact about the project, at most 1200 characters. Reference a commit and path rather than pasting code.")]
        string body,
        [Description("convention, decision, pitfall, state or handoff.")] string kind,
        [Description("'observed' if you saw it yourself, 'inferred' if you concluded it.")]
        string confidence = "observed",
        [Description("Up to 8 lowercase tags.")] string[]? tags = null,
        [Description("Up to 16 repo-relative POSIX paths this fact concerns.")] string[]? paths = null,
        [Description("Git commit sha this was observed at.")] string? commit = null,
        [Description("Opaque session handle. Never a transcript.")] string? session = null)
        => Guard(() =>
        {
            var result = ledger.Propose(
                LedgentHost.ResolveProject(project),
                title,
                body,
                Wire.ParseKind(kind),
                Wire.ParseConfidence(confidence),
                tags,
                paths,
                new Provenance(session, commit));

            return new
            {
                ok = true,
                id = result.Entry.Id,
                scope = result.Entry.Scope.ToWire(),
                expires_at = result.Entry.ExpiresAt,
                downgraded = result.WasDowngraded,
                // When downgraded, the team did not receive this. Say so plainly so the
                // caller does not retry in a loop (SPEC.md §4.4).
                note = result.WasDowngraded
                    ? "Stored as personal, NOT shared with the team ("
                        + string.Join(", ", result.Classification.Rules.Select(r => r.RuleId))
                        + "). " + Hints(result.Classification)
                    : null,
                classification = Describe(result.Classification),
            };
        });

    [McpServerTool(Name = "ledgent_supersede")]
    [Description(
        "Correct an existing entry. The original is kept and excluded from briefs; "
        + "nothing is edited in place, so the history of what the team believed survives.")]
    public string Supersede(
        [Description("Project key or git remote URL.")] string project,
        [Description("Id of the entry being replaced.")] string targetId,
        [Description("One line, at most 80 characters.")] string title,
        [Description("The corrected fact.")] string body,
        [Description("Why the original was wrong.")] string rationale,
        [Description("'observed' or 'inferred'.")] string confidence = "observed")
        => Guard(() =>
        {
            var result = ledger.Supersede(
                LedgentHost.ResolveProject(project),
                targetId,
                title,
                body,
                rationale,
                Wire.ParseConfidence(confidence));

            return new
            {
                ok = true,
                id = result.Entry.Id,
                scope = result.Entry.Scope.ToWire(),
                supersedes = targetId,
            };
        });

    [McpServerTool(Name = "ledgent_retract")]
    [Description(
        "Withdraw an entry you wrote that was wrong or noise. Use this instead of "
        + "supersede when there is no corrected version to record — superseding would "
        + "force you to invent a replacement fact. The entry stops appearing in briefs "
        + "and searches but is kept, with your reason, so the withdrawal is auditable. "
        + "Only the author can retract, and team canon cannot be retracted this way.")]
    public string Retract(
        [Description("Project key or git remote URL.")] string project,
        [Description("Entry id to withdraw.")] string id,
        [Description("Why it is being withdrawn. Kept with the entry.")] string reason)
        => Guard(() =>
        {
            var entry = ledger.Retract(LedgentHost.ResolveProject(project), id, reason);
            return new
            {
                ok = true,
                id = entry.Id,
                retracted_at = entry.Retraction!.At,
                note = "Withdrawn. It is excluded from briefs and searches but retained for audit.",
            };
        });

    [McpServerTool(Name = "ledgent_feedback")]
    [Description(
        "Mark an entry useful, wrong or stale. 'useful' renews a pitfall's lifetime; "
        + "'wrong' and 'stale' demote it in future briefs. Never deletes or edits it.")]
    public string Feedback(
        [Description("Project key or git remote URL.")] string project,
        [Description("Entry id.")] string id,
        [Description("useful, wrong or stale.")] string verdict,
        [Description("Optional short explanation.")] string? note = null)
        => Guard(() =>
        {
            var effect = ledger.Feedback(LedgentHost.ResolveProject(project), id, verdict, note);
            return new { ok = true, effect };
        });

    private static IReadOnlyCollection<EntryKind>? ParseKinds(string[]? kinds) =>
        kinds is { Length: > 0 } ? kinds.Select(Wire.ParseKind).ToArray() : null;

    private static object Summarize(Entry entry) => new
    {
        id = entry.Id,
        kind = entry.Kind.ToWire(),
        scope = entry.Scope.ToWire(),
        title = entry.Title,
        body = entry.Body,
        author = entry.Author.Display,
        author_verified = entry.Author.Verified,
        created_at = entry.CreatedAt,
        expires_at = entry.ExpiresAt,
        confidence = entry.Confidence.ToWire(),
        tags = entry.Tags,
        paths = entry.Paths,
        supersedes = entry.Supersedes,
        supersedes_rationale = entry.SupersedesRationale,
        superseded_by = entry.SupersededBy,
    };

    /// <summary>
    /// Remediation hints for whichever rules fired, de-duplicated by family so a body
    /// tripping three R2 patterns gets one suggestion rather than three.
    /// </summary>
    private static string Hints(Ledgent.Core.Classification.ClassificationResult result) =>
        string.Join(
            " ",
            result.Rules
                .Select(r => Ledgent.Core.Classification.RuleClassifier.HintFor(r.RuleId))
                .Where(h => h is not null)
                .Distinct(StringComparer.Ordinal));

    private static object Describe(Ledgent.Core.Classification.ClassificationResult result) => new
    {
        outcome = result.Outcome.ToString().ToLowerInvariant(),
        classifier = result.Classifier,
        rules = result.PublicRules.Select(r => new
        {
            rule_id = r.RuleId,
            severity = r.Severity,
            span = new[] { r.Start, r.End },
            excerpt = r.Excerpt,
        }),
    };

    private static string Guard(Func<object> action)
    {
        try
        {
            return JsonSerializer.Serialize(action(), Json);
        }
        catch (ClassificationBlockedException ex)
        {
            return JsonSerializer.Serialize(
                new
                {
                    ok = false,
                    code = ex.WireCode,
                    message = ex.Message,
                    hint = Hints(ex.Result),
                    rules = ex.Result.PublicRules.Select(r => new
                    {
                        rule_id = r.RuleId,
                        severity = r.Severity,
                    }),
                },
                Json);
        }
        catch (LedgentException ex)
        {
            return JsonSerializer.Serialize(
                new { ok = false, code = ex.WireCode, message = ex.Message, field = ex.Field },
                Json);
        }
        catch (ArgumentException ex)
        {
            return JsonSerializer.Serialize(
                new { ok = false, code = ErrorCode.InvalidEntry.ToWire(), message = ex.Message },
                Json);
        }
    }
}
