using Ledgent.Core.Brief;
using Ledgent.Core.Classification;
using Ledgent.Core.Model;
using Ledgent.Core.Storage;

namespace Ledgent.Core;

public sealed record WriteResult(Entry Entry, ClassificationResult Classification)
{
    /// <summary>
    /// True when the classifier forced the entry to <c>personal</c> (§5.4). The caller
    /// must be able to tell that the team did not receive it, and must not retry.
    /// </summary>
    public bool WasDowngraded => Classification.Outcome == ClassificationOutcome.Downgrade;
}

/// <summary>
/// L1 ledger operations: the six tools of Phase 1, with classification, decay and
/// supersession applied. SPEC.md §2 conformance level L1.
/// </summary>
public sealed class Ledger
{
    private readonly LedgerStore _store;
    private readonly RuleClassifier _classifier;
    private readonly BriefBuilder _briefs = new();
    private readonly TimeProvider _clock;

    public Ledger(LedgerStore store, Author principal, TimeProvider? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        Principal = principal ?? throw new ArgumentNullException(nameof(principal));
        _classifier = new RuleClassifier();
        _clock = clock ?? TimeProvider.System;
    }

    public Author Principal { get; }

    private DateTimeOffset Now => _clock.GetUtcNow();

    public BriefResult Brief(BriefRequest request)
    {
        var now = Now;
        var candidates = _store.Query(request.Project, request.PrincipalId, now, kinds: request.Kinds);
        var result = _briefs.Build(request, candidates, _store.FeedbackTallies(), now);

        // Decay from last use (§3.8). Writes usage telemetry only, never the entries, so
        // §4.1 still holds: a brief does not create, alter or retire anything. Ranking
        // reads the stored expiry rather than the effective one, so recording this cannot
        // change the content of the next identical brief (§8.5).
        _store.RecordInclusions(result.EntryIds, now);

        return result;
    }

    public IReadOnlyList<Entry> Search(
        string project,
        string query,
        IReadOnlyCollection<EntryKind>? kinds = null,
        IReadOnlyCollection<Scope>? scopes = null,
        bool includeExpired = false,
        int limit = 20)
    {
        var now = Now;
        var candidates = _store.Query(project, Principal.Id, now, includeExpired, kinds: kinds);

        IEnumerable<Entry> filtered = candidates;

        if (scopes is { Count: > 0 })
        {
            filtered = filtered.Where(e => scopes.Contains(e.Scope));
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            filtered = filtered.Where(e =>
                e.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || e.Body.Contains(query, StringComparison.OrdinalIgnoreCase)
                || e.Tags.Any(t => t.Contains(query, StringComparison.OrdinalIgnoreCase)));
        }

        return filtered.Take(Math.Clamp(limit, 1, 200)).ToList();
    }

    /// <summary>
    /// <c>ledgent_note</c> — writes <c>personal</c>, which never leaves this device (I1).
    ///
    /// SPEC.md §5.1 lists the operations that require classification and this is not one
    /// of them: the content is already staying put, so there is nothing to gate. The
    /// classifier still runs and its result is retained, because if the note is ever
    /// promoted to <c>proposed</c> (I3) that history is what explains the decision.
    /// </summary>
    public WriteResult Note(
        string project,
        string title,
        string body,
        EntryKind kind,
        IReadOnlyList<string>? tags = null,
        IReadOnlyList<string>? paths = null)
    {
        var now = Now;
        var normalized = Normalization.NormalizeBody(body);
        EntryValidator.ValidateBodyText(normalized);
        var classification = _classifier.Classify(title, normalized, now);

        var entry = Compose(
            project, title, normalized, kind, Scope.Personal, Confidence.Observed,
            tags, paths, Provenance.Empty, supersedes: null, now);

        _store.Add(entry, classification);
        return new WriteResult(entry, classification);
    }

    /// <summary>
    /// <c>ledgent_propose</c> — the normal agent write. Classification gates it (§5.1):
    /// a block persists nothing, a downgrade persists as <c>personal</c> and says so.
    /// </summary>
    public WriteResult Propose(
        string project,
        string title,
        string body,
        EntryKind kind,
        Confidence confidence,
        IReadOnlyList<string>? tags = null,
        IReadOnlyList<string>? paths = null,
        Provenance? provenance = null,
        string? supersedes = null,
        TimeSpan? lifetime = null,
        string? supersedesRationale = null)
    {
        var now = Now;
        var normalized = Normalization.NormalizeBody(body);

        // Length and shape before classification: the classifier runs ~35 regexes, and an
        // oversized body should be refused on a cheap check rather than scanned first.
        EntryValidator.ValidateBodyText(normalized);

        var classification = _classifier.Classify(title, normalized, now);

        if (classification.Blocked)
        {
            throw new ClassificationBlockedException(classification);
        }

        var scope = classification.Outcome == ClassificationOutcome.Downgrade
            ? Scope.Personal
            : Scope.Proposed;

        var entry = Compose(
            project, title, normalized, kind, scope, confidence,
            tags, paths, provenance ?? Provenance.Empty, supersedes, now, lifetime,
            supersedesRationale);

        if (supersedes is null)
        {
            _store.Add(entry, classification);
        }
        else
        {
            ValidateSupersession(entry, supersedes, scope);

            // One atomic step: adding the replacement and retiring the original as two
            // calls leaves a window in which a concurrent brief sees both (§3.7). Tool
            // handlers do run concurrently.
            _store.AddSuperseding(entry, classification, supersedes, Principal.Id);
        }

        return new WriteResult(entry, classification);
    }

    /// <summary>
    /// <c>ledgent_supersede</c> — a correction. SPEC.md §3.7: the target is retained and
    /// excluded from briefs; nothing is edited in place.
    /// </summary>
    public WriteResult Supersede(
        string project,
        string targetId,
        string title,
        string body,
        string rationale,
        Confidence confidence)
    {
        if (string.IsNullOrWhiteSpace(rationale))
        {
            throw new LedgentException(
                ErrorCode.InvalidEntry, "a supersession must carry a rationale", "rationale");
        }

        var target = _store.Get(targetId, Principal.Id)
            ?? throw new LedgentException(
                ErrorCode.SupersedeInvalid, $"entry '{targetId}' not found", "target_id");

        return Propose(
            project, title, body, target.Kind, confidence,
            tags: target.Tags, paths: target.Paths,
            provenance: Provenance.Empty, supersedes: targetId,
            supersedesRationale: rationale.Trim());
    }

    /// <summary>
    /// <c>ledgent_retract</c> — SPEC.md §4.10. Withdraws an entry that was wrong or
    /// noise, without inventing a replacement fact.
    ///
    /// Supersession is the wrong tool for this: it demands a corrected version, so using
    /// it to remove nonsense means writing more nonsense. Canon is out of scope — that is
    /// revocation (§6.6) and goes through review.
    /// </summary>
    public Entry Retract(string project, string id, string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new LedgentException(
                ErrorCode.InvalidEntry, "a retraction must record why", "reason");
        }

        var now = Now;
        var entry = _store.Get(id, Principal.Id)
            ?? throw new LedgentException(ErrorCode.InvalidEntry, $"entry '{id}' not found", "id");

        if (entry.Project != ProjectKey.Validate(project))
        {
            throw new LedgentException(
                ErrorCode.InvalidEntry, $"entry '{id}' belongs to another project", "project");
        }

        if (entry.Scope == Scope.Canon)
        {
            throw new LedgentException(
                ErrorCode.ScopeViolation,
                "canon cannot be retracted; revoke it by reverting the canon file so the "
                    + "withdrawal is reviewed like the promotion was (SPEC.md §6.6)",
                "id");
        }

        if (entry.Author.Id != Principal.Id)
        {
            // Only the author withdraws their own unreviewed entry. Letting anyone retract
            // anyone's would hand every participant a delete button on shared context,
            // with none of the review that promotion requires.
            throw new LedgentException(
                ErrorCode.NotPermitted,
                "only the author of an entry may retract it; supersede it instead if the "
                    + "fact has changed",
                "id");
        }

        var retraction = new Retraction(now, Principal.Id, reason.Trim());
        _store.Retract(entry, retraction);
        return entry with { Retraction = retraction };
    }

    /// <summary>
    /// <c>ledgent_feedback</c> — SPEC.md §4.8. Never deletes or alters the entry: a
    /// positive verdict renews a pitfall, a negative one is recorded and demotes the
    /// entry's brief ranking (§8.3).
    /// </summary>
    public string Feedback(string project, string id, string verdict, string? note)
    {
        if (verdict is not ("useful" or "wrong" or "stale"))
        {
            throw new LedgentException(
                ErrorCode.InvalidEntry,
                $"verdict must be useful, wrong or stale; got '{verdict}'",
                "verdict");
        }

        var now = Now;
        var entry = _store.Get(id, Principal.Id)
            ?? throw new LedgentException(ErrorCode.InvalidEntry, $"entry '{id}' not found", "id");

        if (entry.Project != ProjectKey.Validate(project))
        {
            throw new LedgentException(
                ErrorCode.InvalidEntry, $"entry '{id}' belongs to another project", "project");
        }

        _store.AddFeedback(entry, verdict, note, Principal.Id, now);

        if (verdict == "useful" && Decay.IsRenewable(entry.Kind))
        {
            _store.SetExpiry(entry, Decay.Renew(entry.Kind, now));
            return "renewed";
        }

        return verdict == "useful" ? "none" : "flagged";
    }

    private void ValidateSupersession(Entry replacement, string targetId, Scope newScope)
    {
        var target = _store.Get(targetId, Principal.Id)
            ?? throw new LedgentException(
                ErrorCode.SupersedeInvalid, $"entry '{targetId}' not found", "supersedes");

        if (target.Project != replacement.Project)
        {
            throw new LedgentException(
                ErrorCode.SupersedeInvalid,
                "a supersession must stay within one project",
                "supersedes");
        }

        if (target.Kind != replacement.Kind)
        {
            throw new LedgentException(
                ErrorCode.SupersedeInvalid,
                $"cannot supersede a {target.Kind.ToWire()} entry with a {replacement.Kind.ToWire()} one",
                "supersedes");
        }

        if (target.Scope == Scope.Canon)
        {
            // §3.7: overturning reviewed team canon must itself be reviewed, so it goes
            // through promotion rather than a direct supersession.
            throw new LedgentException(
                ErrorCode.SupersedeInvalid,
                "a proposed entry cannot supersede canon directly; promote the replacement "
                    + "so that overturning reviewed canon is itself reviewed (SPEC.md §3.7)",
                "supersedes");
        }

        if (newScope == Scope.Personal && target.Scope != Scope.Personal)
        {
            // The replacement was downgraded by the classifier, so it cannot stand in for
            // a shared entry — that would silently remove a shared fact and replace it
            // with one nobody else can see.
            throw new LedgentException(
                ErrorCode.ScopeViolation,
                "the replacement was downgraded to personal and cannot supersede a shared "
                    + "entry; revise it so it passes classification",
                "supersedes");
        }
    }

    private Entry Compose(
        string project,
        string title,
        string body,
        EntryKind kind,
        Scope scope,
        Confidence confidence,
        IReadOnlyList<string>? tags,
        IReadOnlyList<string>? paths,
        Provenance provenance,
        string? supersedes,
        DateTimeOffset now,
        TimeSpan? lifetime = null,
        string? supersedesRationale = null)
    {
        var entry = new Entry
        {
            Schema = Entry.CurrentSchema,
            Id = Ulid.New(now),
            Project = ProjectKey.Validate(project),
            Kind = kind,
            Scope = scope,
            Title = title.Trim(),
            Body = body,
            Tags = tags ?? [],
            Paths = paths ?? [],
            Author = Principal,
            CreatedAt = now,
            ExpiresAt = Decay.ComputeExpiry(kind, now, lifetime),
            Confidence = confidence,
            Provenance = provenance,
            Supersedes = supersedes,
            SupersedesRationale = supersedesRationale,
        };

        EntryValidator.Validate(entry);
        return entry;
    }
}

/// <summary>SPEC.md §5.4: a block carries the rules, minus excerpts for R1 and R4.</summary>
public sealed class ClassificationBlockedException : Exception
{
    public ClassificationBlockedException(ClassificationResult result)
        : base(BuildMessage(result))
    {
        Result = result;
    }

    public ClassificationResult Result { get; }

    public string WireCode => ErrorCode.ClassificationBlocked.ToWire();

    private static string BuildMessage(ClassificationResult result)
    {
        var rules = string.Join(", ", result.Rules.Select(r => r.RuleId));
        return $"classification blocked this write ({rules}); nothing was stored at any scope";
    }
}
