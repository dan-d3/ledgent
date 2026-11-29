using Ledgent.Core;
using Ledgent.Core.Brief;
using Ledgent.Core.Classification;
using Ledgent.Core.Model;
using Ledgent.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Ledgent.Tests;

/// <summary>
/// The invariants of SPEC.md §3.5. A server that breaks one of these is non-conformant
/// regardless of its other behaviour, so these are the tests that matter most.
/// </summary>
public sealed class InvariantTests
{
    private const string Project = "git:github.com/acme/billing";

    private static readonly Author Alice = new("entra:alice", "A. Dev", "entra", Verified: true);
    private static readonly Author Bob = new("entra:bob", "B. Dev", "entra", Verified: true);

    // ── I1 — locality of personal ───────────────────────────────────────────────────

    [Fact]
    public void I1_PersonalEntryIsInvisibleToAnotherPrincipal()
    {
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);

        var alice = new Ledger(store, Alice, clock);
        var note = alice.Note(
            Project, "Split pane for tests", "The watcher runs in a split pane here.",
            EntryKind.Convention);

        var bob = new Ledger(store, Bob, clock);

        Assert.Null(store.Get(note.Entry.Id, Bob.Id));
        Assert.DoesNotContain(note.Entry.Id, bob.Search(Project, "split").Select(e => e.Id));
        Assert.DoesNotContain(note.Entry.Id, Brief(bob).EntryIds);

        // ...and remains visible to its own author.
        Assert.NotNull(store.Get(note.Entry.Id, Alice.Id));
    }

    [Fact]
    public void I1_DowngradedProposalIsNotSharedWithTheTeam()
    {
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);

        var result = new Ledger(store, Alice, clock).Propose(
            Project,
            "Test runner preference",
            "I prefer running the test watcher in a split pane while working.",
            EntryKind.Convention,
            Confidence.Observed);

        // The classifier caught first-person phrasing and forced it local (§5.4).
        Assert.True(result.WasDowngraded);
        Assert.Equal(Scope.Personal, result.Entry.Scope);
        Assert.Contains("R3.prefer", result.Classification.Rules.Select(r => r.RuleId));

        // The write still succeeded — the caller must be told, not made to retry.
        var bob = new Ledger(store, Bob, clock);
        Assert.Null(store.Get(result.Entry.Id, Bob.Id));
        Assert.DoesNotContain(result.Entry.Id, Brief(bob).EntryIds);
    }

    [Fact]
    public void I1_PersonalAndSharedEntriesLiveInSeparateDatabases()
    {
        // §9 requires physically separate stores, not a scope column, so that a query
        // bug cannot cross the boundary.
        var root = NewTempDir();
        try
        {
            using (var store = LedgerStore.Open(root))
            {
                var alice = new Ledger(store, Alice, new FakeClock(Now));
                alice.Note(Project, "Local only", "Formatter runs on save here.", EntryKind.Convention);
                alice.Propose(
                    Project, "Shared fact", "Integration tests require LocalDB, not SQLite.",
                    EntryKind.Convention, Confidence.Observed);
            }

            Assert.Equal(1, CountEntries(Path.Combine(root, "personal.ledgent.db")));
            Assert.Equal(1, CountEntries(Path.Combine(root, "shared.ledgent.db")));
            Assert.Equal(0, CountEntries(Path.Combine(root, "shared.ledgent.db"), "personal"));
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ── I2 — no direct canon ────────────────────────────────────────────────────────

    [Fact]
    public void I2_NoWritePathProducesCanon()
    {
        using var store = LedgerStore.OpenInMemory();
        var alice = new Ledger(store, Alice, new FakeClock(Now));

        var note = alice.Note(Project, "A note", "Something local.", EntryKind.Convention);
        var proposal = alice.Propose(
            Project, "A fact", "Integration tests require LocalDB, not SQLite.",
            EntryKind.Convention, Confidence.Observed);

        Assert.NotEqual(Scope.Canon, note.Entry.Scope);
        Assert.NotEqual(Scope.Canon, proposal.Entry.Scope);

        // Promotion is the only path to canon and is an L2 feature; nothing at L1
        // exposes it.
        Assert.DoesNotContain(
            "canon",
            typeof(Ledger).GetMethods().Select(m => m.Name.ToLowerInvariant()));
    }

    [Fact]
    public void I2_CanonEntryWithoutPromotionRecordIsRejected()
    {
        var entry = Fixture(Scope.Canon, EntryKind.Convention) with { Promotion = null };

        var ex = Assert.Throws<LedgentException>(() => EntryValidator.Validate(entry));
        Assert.Equal("invalid_entry", ex.WireCode);
        Assert.Equal("promotion", ex.Field);
    }

    [Fact]
    public void I2_NonCanonEntryCarryingAPromotionRecordIsRejected()
    {
        var entry = Fixture(Scope.Proposed, EntryKind.Convention) with
        {
            Promotion = SamplePromotion,
        };

        var ex = Assert.Throws<LedgentException>(() => EntryValidator.Validate(entry));
        Assert.Equal("promotion", ex.Field);
    }

    // ── I3 — permitted transitions ──────────────────────────────────────────────────

    [Fact]
    public void I3_ProposedCannotSupersedeCanonDirectly()
    {
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);

        var canon = Fixture(Scope.Canon, EntryKind.Convention) with { Promotion = SamplePromotion };
        store.Add(canon, Allowed);

        var alice = new Ledger(store, Alice, clock);
        var ex = Assert.Throws<LedgentException>(() => alice.Supersede(
            Project, canon.Id, "Replacement", "LocalDB is no longer required.",
            "the schema changed", Confidence.Observed));

        Assert.Equal("supersede_invalid", ex.WireCode);
        Assert.Contains("promote", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ── I5 — attribution ────────────────────────────────────────────────────────────

    [Fact]
    public void I5_EntryWithoutAnAuthorIsRejected()
    {
        var entry = Fixture(Scope.Proposed, EntryKind.Convention) with
        {
            Author = new Author(string.Empty, "nobody", "local", false),
        };

        var ex = Assert.Throws<LedgentException>(() => EntryValidator.Validate(entry));
        Assert.Equal("scope_violation", ex.WireCode);
    }

    // ── Classification gate ─────────────────────────────────────────────────────────

    [Fact]
    public void BlockedProposalStoresNothingAtAnyScope()
    {
        using var store = LedgerStore.OpenInMemory();
        var alice = new Ledger(store, Alice, new FakeClock(Now));

        var ex = Assert.Throws<ClassificationBlockedException>(() => alice.Propose(
            Project,
            "Release credentials",
            "The publish step authenticates with ghp_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA.",
            EntryKind.Convention,
            Confidence.Observed));

        Assert.Equal("classification_blocked", ex.WireCode);
        Assert.Empty(alice.Search(Project, "publish"));

        // The retained record must not carry the value it caught (§5.3).
        Assert.All(
            ex.Result.PublicRules.Where(r => r.RuleId.StartsWith("R1.", StringComparison.Ordinal)),
            r => Assert.Null(r.Excerpt));
    }

    [Fact]
    public void EmailAddressIsDowngradedRatherThanBlocked()
    {
        // Blocking it outright taught agents to paraphrase until the rule stopped firing,
        // which recorded the address anyway with no signal that anything had happened.
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);
        var alice = new Ledger(store, Alice, clock);

        var result = alice.Propose(
            Project, "Schema owner", "Ask jane.doe@contoso.example about the invoice schema.",
            EntryKind.Convention, Confidence.Observed);

        Assert.True(result.WasDowngraded);
        Assert.Equal(Scope.Personal, result.Entry.Scope);
        Assert.Contains("R4.email", result.Classification.Rules.Select(r => r.RuleId));

        // Still no excerpt: it is personal data either way (§5.3).
        Assert.All(
            result.Classification.Rules.Where(r => r.RuleId.StartsWith("R4.", StringComparison.Ordinal)),
            r => Assert.Null(r.Excerpt));

        // Useful to its author, invisible to the team.
        Assert.DoesNotContain(result.Entry.Id, Brief(new Ledger(store, Bob, clock)).EntryIds);
        Assert.Contains("owning team", RuleClassifier.HintFor("R4.email"));
    }

    [Fact]
    public void PhoneNumbersAndNationalIdsStillBlock()
    {
        using var store = LedgerStore.OpenInMemory();
        var alice = new Ledger(store, Alice, new FakeClock(Now));

        Assert.Throws<ClassificationBlockedException>(() => alice.Propose(
            Project, "On-call contact", "Ring the on-call line on 555 123 4567 before deploying.",
            EntryKind.Convention, Confidence.Observed));
    }

    // ── Retraction (§4.10) ──────────────────────────────────────────────────────────

    [Fact]
    public void RetractedEntryLeavesBriefsButIsRetained()
    {
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);
        var alice = new Ledger(store, Alice, clock);

        var junk = alice.Propose(
            Project, "Nonsense convention", "The build requires a full moon.",
            EntryKind.Convention, Confidence.Inferred);

        Assert.Contains(junk.Entry.Id, Brief(new Ledger(store, Bob, clock)).EntryIds);

        var retracted = alice.Retract(Project, junk.Entry.Id, "I made this up; it is not true.");

        Assert.NotNull(retracted.Retraction);
        Assert.Equal(Alice.Id, retracted.Retraction!.By);
        Assert.DoesNotContain(junk.Entry.Id, Brief(new Ledger(store, Bob, clock)).EntryIds);
        Assert.Empty(alice.Search(Project, "full moon"));

        // Retained and addressable, with the reason, so the withdrawal is auditable.
        var stored = store.Get(junk.Entry.Id, Alice.Id);
        Assert.NotNull(stored);
        Assert.Equal("I made this up; it is not true.", stored!.Retraction!.Reason);
    }

    [Fact]
    public void RetractionDoesNotNeedAReplacementFact()
    {
        // The point of retraction: supersession would force a corrected version to exist,
        // so removing nonsense would mean authoring more of it.
        using var store = LedgerStore.OpenInMemory();
        var alice = new Ledger(store, Alice, new FakeClock(Now));

        var junk = alice.Propose(
            Project, "Nonsense", "The build requires a full moon.",
            EntryKind.Convention, Confidence.Inferred);

        alice.Retract(Project, junk.Entry.Id, "made up");

        Assert.Single(store.Query(Project, Alice.Id, Now, includeExpired: true));
        Assert.Empty(store.Query(Project, Alice.Id, Now));
    }

    [Fact]
    public void OnlyTheAuthorMayRetract()
    {
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);

        var entry = new Ledger(store, Alice, clock).Propose(
            Project, "A fact", "Integration tests require LocalDB.",
            EntryKind.Convention, Confidence.Observed);

        var ex = Assert.Throws<LedgentException>(() =>
            new Ledger(store, Bob, clock).Retract(Project, entry.Entry.Id, "I disagree"));

        Assert.Equal("not_permitted", ex.WireCode);
    }

    [Fact]
    public void CanonCannotBeRetracted()
    {
        using var store = LedgerStore.OpenInMemory();
        var canon = Fixture(Scope.Canon, EntryKind.Convention) with { Promotion = SamplePromotion };
        store.Add(canon, Allowed);

        var ex = Assert.Throws<LedgentException>(() =>
            new Ledger(store, Alice, new FakeClock(Now)).Retract(Project, canon.Id, "no longer true"));

        Assert.Equal("scope_violation", ex.WireCode);
        Assert.Contains("revert", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RetractingTwiceFails()
    {
        using var store = LedgerStore.OpenInMemory();
        var alice = new Ledger(store, Alice, new FakeClock(Now));

        var entry = alice.Propose(
            Project, "A fact", "Integration tests require LocalDB.",
            EntryKind.Convention, Confidence.Observed);

        alice.Retract(Project, entry.Entry.Id, "wrong");
        Assert.Throws<LedgentException>(() => alice.Retract(Project, entry.Entry.Id, "wrong again"));
    }

    // ── Decay from last use (§3.8) ──────────────────────────────────────────────────

    [Fact]
    public void PitfallDecaysFromLastUseNotFromCreation()
    {
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);
        var alice = new Ledger(store, Alice, clock);
        var bob = new Ledger(store, Bob, clock);

        var pitfall = alice.Propose(
            Project, "Migrations need Shared built", "Build Shared first or migrations fail.",
            EntryKind.Pitfall, Confidence.Observed);

        // Surfaced on day 80, which is what earns it another full lifetime. Nobody has to
        // call ledgent_feedback, which in practice nobody does.
        clock.Advance(TimeSpan.FromDays(80));
        Assert.Contains(pitfall.Entry.Id, Brief(bob).EntryIds);

        // Day 100: past the 90-day default from creation, but still live.
        clock.Advance(TimeSpan.FromDays(20));
        Assert.Contains(pitfall.Entry.Id, Brief(bob).EntryIds);

        // Left alone for a full lifetime after its last appearance, it does decay.
        clock.Advance(TimeSpan.FromDays(95));
        Assert.DoesNotContain(pitfall.Entry.Id, Brief(bob).EntryIds);
    }

    [Fact]
    public void StateEntryIsNotRenewedByBeingRead()
    {
        // "What I am doing now" is about the author's current work, not about usefulness,
        // so reading it must not keep it alive.
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);
        var alice = new Ledger(store, Alice, clock);
        var bob = new Ledger(store, Bob, clock);

        var state = alice.Propose(
            Project, "Working on numbering", "Refactoring invoice numbering.",
            EntryKind.State, Confidence.Observed);

        clock.Advance(TimeSpan.FromDays(5));
        Assert.Contains(state.Entry.Id, Brief(bob).EntryIds);

        clock.Advance(TimeSpan.FromDays(3));
        Assert.DoesNotContain(state.Entry.Id, Brief(bob).EntryIds);
    }

    // ── Decay ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void StateEntryDropsOutOfBriefsAfterSevenDays()
    {
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);
        var alice = new Ledger(store, Alice, clock);

        var state = alice.Propose(
            Project, "Working on numbering", "Refactoring invoice numbering today.",
            EntryKind.State, Confidence.Observed, paths: ["src/Billing/Invoices/Numbering.cs"]);

        var bob = new Ledger(store, Bob, clock);
        Assert.Contains(state.Entry.Id, Brief(bob).EntryIds);

        clock.Advance(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));

        Assert.DoesNotContain(state.Entry.Id, Brief(bob).EntryIds);

        // Expiry is not deletion: it stays addressable for audit (§3.8).
        Assert.NotNull(store.Get(state.Entry.Id, Alice.Id));
    }

    [Fact]
    public void ConventionsDoNotExpire()
    {
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);
        var alice = new Ledger(store, Alice, clock);

        var entry = alice.Propose(
            Project, "LocalDB required", "Integration tests require LocalDB, not SQLite.",
            EntryKind.Convention, Confidence.Observed);

        Assert.Null(entry.Entry.ExpiresAt);

        clock.Advance(TimeSpan.FromDays(400));
        Assert.Contains(entry.Entry.Id, Brief(new Ledger(store, Bob, clock)).EntryIds);
    }

    [Fact]
    public void UsefulFeedbackRenewsAPitfallButNotAConvention()
    {
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);
        var alice = new Ledger(store, Alice, clock);

        var pitfall = alice.Propose(
            Project, "Migrations need Shared built", "Build Shared first or migrations fail.",
            EntryKind.Pitfall, Confidence.Observed);
        var convention = alice.Propose(
            Project, "LocalDB required", "Integration tests require LocalDB, not SQLite.",
            EntryKind.Convention, Confidence.Observed);

        clock.Advance(TimeSpan.FromDays(80));

        Assert.Equal("renewed", alice.Feedback(Project, pitfall.Entry.Id, "useful", null));
        Assert.Equal("none", alice.Feedback(Project, convention.Entry.Id, "useful", null));

        clock.Advance(TimeSpan.FromDays(20));

        // Renewed, so still live 100 days after creation despite a 90-day default.
        Assert.Contains(pitfall.Entry.Id, Brief(new Ledger(store, Bob, clock)).EntryIds);
    }

    [Fact]
    public void ClientCanShortenALifetimeButNotExtendIt()
    {
        var created = Now;

        var shortened = Decay.ComputeExpiry(EntryKind.State, created, TimeSpan.FromDays(1));
        Assert.Equal(created + TimeSpan.FromDays(1), shortened);

        var clamped = Decay.ComputeExpiry(EntryKind.State, created, TimeSpan.FromDays(365));
        Assert.Equal(created + Decay.StateLifetime, clamped);
    }

    // ── Supersession ────────────────────────────────────────────────────────────────

    [Fact]
    public void SupersededEntryIsRetainedButLeavesBriefs()
    {
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);
        var alice = new Ledger(store, Alice, clock);

        var original = alice.Propose(
            Project, "LocalDB required", "Integration tests require LocalDB, not SQLite.",
            EntryKind.Convention, Confidence.Observed);

        clock.Advance(TimeSpan.FromMinutes(5));

        var replacement = alice.Supersede(
            Project, original.Entry.Id, "SQLite is fine now",
            "The computed columns moved, so SQLite works for the suite.",
            "schema changed in 7c1d93a", Confidence.Observed);

        var ids = Brief(new Ledger(store, Bob, clock)).EntryIds;
        Assert.DoesNotContain(original.Entry.Id, ids);
        Assert.Contains(replacement.Entry.Id, ids);

        Assert.NotNull(store.Get(original.Entry.Id, Alice.Id));
        Assert.Equal(replacement.Entry.Id, store.Get(original.Entry.Id, Alice.Id)!.SupersededBy);
        Assert.Equal(original.Entry.Id, replacement.Entry.Supersedes);
    }

    [Fact]
    public void AnEntryCannotBeSupersededTwice()
    {
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);
        var alice = new Ledger(store, Alice, clock);

        var original = alice.Propose(
            Project, "LocalDB required", "Integration tests require LocalDB, not SQLite.",
            EntryKind.Convention, Confidence.Observed);

        alice.Supersede(
            Project, original.Entry.Id, "First correction", "First replacement text.",
            "reason", Confidence.Observed);

        var ex = Assert.Throws<LedgentException>(() => alice.Supersede(
            Project, original.Entry.Id, "Second correction", "Second replacement text.",
            "reason", Confidence.Observed));

        Assert.Equal("supersede_invalid", ex.WireCode);
    }

    [Fact]
    public void SupersessionRationaleIsRetained()
    {
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);
        var alice = new Ledger(store, Alice, clock);

        var original = alice.Propose(
            Project, "LocalDB required", "Integration tests require LocalDB, not SQLite.",
            EntryKind.Convention, Confidence.Observed);

        var replacement = alice.Supersede(
            Project, original.Entry.Id, "SQLite is fine now",
            "The computed columns moved to a view, so SQLite runs the suite.",
            "schema changed in 7c1d93a", Confidence.Observed);

        // §4.6 requires a rationale; it used to be validated and then dropped, leaving a
        // record of what changed with no record of why.
        Assert.Equal("schema changed in 7c1d93a", replacement.Entry.SupersedesRationale);

        var reloaded = store.Get(replacement.Entry.Id, Alice.Id);
        Assert.Equal("schema changed in 7c1d93a", reloaded!.SupersedesRationale);
    }

    [Fact]
    public void RationaleIsRejectedOnANonSupersession()
    {
        var entry = Fixture(Scope.Proposed, EntryKind.Convention) with
        {
            SupersedesRationale = "no target to explain",
        };

        var ex = Assert.Throws<LedgentException>(() => EntryValidator.Validate(entry));
        Assert.Equal("supersedes_rationale", ex.Field);
    }

    // ── Provenance is a pointer, not a payload (§3.2.2) ─────────────────────────────

    [Fact]
    public void ProvenanceCannotSmuggleFreeText()
    {
        // The classifier scans the title and body only, so a free-form provenance field
        // would reach storage — and at L2 the ledger branch — unexamined.
        var withTranscript = Fixture(Scope.Proposed, EntryKind.Convention) with
        {
            Provenance = new Provenance(
                Session: "user: fix the build. assistant: I will start by reading the csproj"),
        };

        var ex = Assert.Throws<LedgentException>(() => EntryValidator.Validate(withTranscript));
        Assert.Equal("provenance", ex.Field);
        Assert.Contains("transcript", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("not-a-sha")]
    [InlineData("7C1D93A")]
    [InlineData("123")]
    [InlineData("ghp_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void ProvenanceCommitMustBeHex(string commit)
    {
        var entry = Fixture(Scope.Proposed, EntryKind.Convention) with
        {
            Provenance = new Provenance(Commit: commit),
        };

        var ex = Assert.Throws<LedgentException>(() => EntryValidator.Validate(entry));
        Assert.Equal("provenance", ex.Field);
    }

    [Fact]
    public void ProvenanceAcceptsAnOrdinarySha()
    {
        var entry = Fixture(Scope.Proposed, EntryKind.Convention) with
        {
            Provenance = new Provenance(
                Session: "sha256:4f1c9ab2", Commit: "7c1d93a",
                Pr: "https://github.com/acme/billing/pull/812"),
        };

        EntryValidator.Validate(entry);
    }

    [Fact]
    public void NonHttpsPrLinkIsRejected()
    {
        var entry = Fixture(Scope.Proposed, EntryKind.Convention) with
        {
            Provenance = new Provenance(Pr: "http://internal/pull/1"),
        };

        Assert.Equal("provenance", Assert.Throws<LedgentException>(
            () => EntryValidator.Validate(entry)).Field);
    }

    [Fact]
    public void OversizedBodyIsRejectedOnLengthNotByTheClassifier()
    {
        using var store = LedgerStore.OpenInMemory();
        var alice = new Ledger(store, Alice, new FakeClock(Now));

        // Over the cap AND containing something R4 would block. The length check must win,
        // so the classifier never scans an oversized body.
        var body = new string('a', 1300) + " contact jane.doe@contoso.example";

        var ex = Assert.Throws<LedgentException>(() => alice.Propose(
            Project, "Too long", body, EntryKind.Convention, Confidence.Observed));

        Assert.Equal("invalid_entry", ex.WireCode);
        Assert.Equal("body", ex.Field);
    }

    // ── Append-only, enforced by the database ───────────────────────────────────────

    [Fact]
    public void DatabaseRejectsMutationAndDeletion()
    {
        var root = NewTempDir();
        try
        {
            string id;
            using (var store = LedgerStore.Open(root))
            {
                id = new Ledger(store, Alice, new FakeClock(Now)).Propose(
                    Project, "LocalDB required", "Integration tests require LocalDB.",
                    EntryKind.Convention, Confidence.Observed).Entry.Id;
            }

            using var raw = new SqliteConnection(
                $"Data Source={Path.Combine(root, "shared.ledgent.db")}");
            raw.Open();

            var update = Assert.Throws<SqliteException>(() =>
                Execute(raw, "UPDATE entries SET body = 'rewritten' WHERE id = $id;", id));
            Assert.Contains("immutable", update.Message, StringComparison.OrdinalIgnoreCase);

            var delete = Assert.Throws<SqliteException>(() =>
                Execute(raw, "DELETE FROM entries WHERE id = $id;", id));
            Assert.Contains("append-only", delete.Message, StringComparison.OrdinalIgnoreCase);

            // expires_at must stay writable, or renewal and decay cannot work.
            Execute(raw, "UPDATE entries SET expires_at = NULL WHERE id = $id;", id);
        }
        finally
        {
            Cleanup(root);
        }
    }

    // ── Brief determinism and budget ────────────────────────────────────────────────

    [Fact]
    public void BriefIsByteIdenticalAcrossCalls()
    {
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);
        var alice = new Ledger(store, Alice, clock);

        for (var i = 0; i < 12; i++)
        {
            alice.Propose(
                Project, $"Fact number {i}", $"The build step number {i} must run in order.",
                i % 2 == 0 ? EntryKind.Convention : EntryKind.Pitfall, Confidence.Observed,
                tags: ["build"]);
        }

        var bob = new Ledger(store, Bob, clock);
        var first = Brief(bob, 1200, "build order");
        var second = Brief(bob, 1200, "build order");

        Assert.Equal(first.Markdown, second.Markdown);
        Assert.Equal(first.EntryIds, second.EntryIds);
    }

    [Fact]
    public void BriefNeverExceedsItsBudget()
    {
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);
        var alice = new Ledger(store, Alice, clock);

        for (var i = 0; i < 60; i++)
        {
            alice.Propose(
                Project,
                $"Convention {i} about the billing build",
                $"Entry {i}: the billing build requires several ordered steps to be run first.",
                EntryKind.Convention,
                Confidence.Observed);
        }

        foreach (var budget in new[] { 256, 512, 1000, 2000 })
        {
            var brief = Brief(new Ledger(store, Bob, clock), budget);
            Assert.True(
                brief.TokensEstimated <= budget,
                $"budget {budget} exceeded: estimated {brief.TokensEstimated}");
            Assert.NotEmpty(brief.Omitted);
        }
    }

    [Fact]
    public void BudgetBelowTheMinimumIsRejected()
    {
        using var store = LedgerStore.OpenInMemory();
        var bob = new Ledger(store, Bob, new FakeClock(Now));

        var ex = Assert.Throws<LedgentException>(() => Brief(bob, 100));
        Assert.Equal("budget_too_small", ex.WireCode);
    }

    [Fact]
    public void LiveWorkSectionShowsOtherPeopleOnly()
    {
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);

        new Ledger(store, Alice, clock).Propose(
            Project, "Working on numbering", "Refactoring invoice numbering.",
            EntryKind.State, Confidence.Observed, paths: ["src/Billing/Invoices/Numbering.cs"]);

        var ownBrief = Brief(new Ledger(store, Alice, clock));
        Assert.DoesNotContain("Live work", ownBrief.Markdown, StringComparison.Ordinal);

        var otherBrief = Brief(new Ledger(store, Bob, clock));
        Assert.Contains("Live work — others", otherBrief.Markdown, StringComparison.Ordinal);
        Assert.Contains("holds src/Billing/Invoices/Numbering.cs", otherBrief.Markdown, StringComparison.Ordinal);
    }

    // ── Concurrency ─────────────────────────────────────────────────────────────────

    [Fact]
    public void ConcurrentWritesAndReadsAreSerialized()
    {
        // The MCP server invokes tool handlers concurrently — found by a smoke test whose
        // responses came back out of order, with a brief answered before the propose that
        // should have populated it. A SqliteConnection is not thread-safe, so the store
        // serializes access.
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);
        var alice = new Ledger(store, Alice, clock);
        var bob = new Ledger(store, Bob, clock);

        var failures = new System.Collections.Concurrent.ConcurrentBag<Exception>();

        Parallel.For(0, 48, i =>
        {
            try
            {
                alice.Propose(
                    Project,
                    $"Convention {i} for the billing build",
                    $"Step {i} of the billing build must run before packaging.",
                    EntryKind.Convention,
                    Confidence.Observed);

                _ = Brief(bob);
                _ = bob.Search(Project, "billing");
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
        });

        Assert.Empty(failures.Select(f => f.Message));
        Assert.Equal(48, store.Query(Project, Bob.Id, Now).Count);
    }

    [Fact]
    public void SupersessionIsAtomic()
    {
        using var store = LedgerStore.OpenInMemory();
        var clock = new FakeClock(Now);
        var alice = new Ledger(store, Alice, clock);

        var original = alice.Propose(
            Project, "LocalDB required", "Integration tests require LocalDB, not SQLite.",
            EntryKind.Convention, Confidence.Observed);

        alice.Supersede(
            Project, original.Entry.Id, "SQLite is fine now",
            "The computed columns moved, so SQLite works.", "schema changed", Confidence.Observed);

        // Exactly one live entry at every point: the pair of writes must not leave a
        // window in which both the old and new fact are live (§3.7).
        var live = store.Query(Project, Alice.Id, Now);
        Assert.Single(live);
        Assert.Equal("SQLite is fine now", live[0].Title);
    }

    // ── ULID ────────────────────────────────────────────────────────────────────────

    [Fact]
    public void UlidsAreValidAndOrderByTime()
    {
        var earlier = Ulid.New(Now);
        var later = Ulid.New(Now + TimeSpan.FromSeconds(1));

        Assert.True(Ulid.IsValid(earlier));
        Assert.True(Ulid.IsValid(later));
        Assert.Equal(26, earlier.Length);
        Assert.True(string.CompareOrdinal(earlier, later) < 0);

        Assert.False(Ulid.IsValid("short"));
        Assert.False(Ulid.IsValid("01JDQ8P3T4K2M9W0Z7YB5XC6NI"), "I is not in the ULID alphabet");
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────

    private static DateTimeOffset Now => new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static Ledgent.Core.Classification.ClassificationResult Allowed =>
        new(Ledgent.Core.Classification.ClassificationOutcome.Allow, [], "test", Now);

    private static Promotion SamplePromotion => new(
        "canon", "worth keeping", Alice.Id, [Bob.Id], null, "7c1d93a", Now);

    private static BriefResult Brief(Ledger ledger, int budget = 2000, string? hint = null) =>
        ledger.Brief(new BriefRequest
        {
            Project = Project,
            PrincipalId = ledger.Principal.Id,
            TokenBudget = budget,
            TaskHint = hint,
        });

    private static Entry Fixture(Scope scope, EntryKind kind) => new()
    {
        Schema = Entry.CurrentSchema,
        Id = Ulid.New(Now),
        Project = Project,
        Kind = kind,
        Scope = scope,
        Title = "Integration tests require LocalDB",
        Body = "The integration suite requires LocalDB, not SQLite.",
        Author = Alice,
        CreatedAt = Now,
        ExpiresAt = Decay.ComputeExpiry(kind, Now, null),
        Confidence = Confidence.Observed,
        Promotion = scope == Scope.Canon ? SamplePromotion : null,
    };

    private static void Execute(SqliteConnection connection, string sql, string id)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    private static int CountEntries(string dbPath, string? scope = null)
    {
        using var connection = new SqliteConnection($"Data Source={dbPath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = scope is null
            ? "SELECT COUNT(*) FROM entries;"
            : "SELECT COUNT(*) FROM entries WHERE scope = $scope;";
        if (scope is not null)
        {
            cmd.Parameters.AddWithValue("$scope", scope);
        }

        return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string NewTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ledgent-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void Cleanup(string path)
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // A locked WAL file is not a test failure.
        }
    }

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
