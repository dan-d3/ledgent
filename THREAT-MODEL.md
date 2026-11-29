# Ledgent Threat Model

**Against:** `SPEC.md` 0.1 (draft, revision 2)
**Status:** analysis. All nine mitigations in §12 have been **applied** to `SPEC.md`
revision 2. Residual risks and §13 are stated as they stand after those changes.

---

## 1. Method and scope

Organized around the spec's five invariants (`SPEC.md` §3.5) rather than around
components, because the invariants are what a conformant implementation promises. A
threat matters here if it breaks one, or if it makes Ledgent harmful in a way that has
nothing to do with confidentiality.

**In scope:** the ledger, the classifier, the promotion gate, the projector, the ledger
branch, the MCP surface, and the organizational consequences of running this.

**Out of scope:** the security of the agent harnesses themselves, the repository hosting
platform, the identity provider, and the host OS. We inherit their failures and say so
where it matters.

**One framing that governs everything below.** Ledgent writes text into the context of
every agent on a team, by default, through generated instruction files. That makes it an
input path into other people's agents. Its primary risk is not that someone reads a fact
they shouldn't — it is that someone writes one.

---

## 2. Assets

| asset | why it matters | worst case |
|---|---|---|
| `personal` entries | the only content with a hard locality promise (I1) | a private note reaches colleagues; trust in the tool ends permanently |
| canon | injected into every teammate's agent context by default | team-wide, persistent agent compromise |
| `proposed` entries | reach teammates' briefs without review | same, without the review step |
| `state` entries | who worked on which files, when | a de facto surveillance record |
| audit log | who read and wrote what | surveillance; also a map of sensitive projects |
| author identities | attribution is the governance primitive | repudiation, or unerasable personal data |

---

## 3. Trust boundaries

```
┌─ developer's machine ─────────────────────────────┐
│  agent  ──MCP──►  ledgent (L1/L2)                 │
│                     │                             │
│                 classifier  ◄── BOUNDARY 1        │
│                     │          (local → shared)   │
│                  personal store (never crosses)   │
└─────────────────────┼─────────────────────────────┘
                      │
         ┌────────────┴───────────┐
         ▼                        ▼
   ledger branch            pull request
   (proposed/state)         (canon)
         │                        │
         └──── BOUNDARY 2 ────────┘
            (unreviewed → reviewed)
                      │
                      ▼
            projected AGENTS.md
                      │
                 BOUNDARY 3
            (data → agent context)
                      ▼
            every teammate's agent
```

Three boundaries, three distinct control sets:

- **Boundary 1** is the classifier (§5). Protects I1. Local, deterministic, deny-by-default.
- **Boundary 2** is the promotion gate (§6). Protects canon integrity. Human review, two-party.
- **Boundary 3** is the projector (§7.2). Two controls, both added in revision 2: R7
  (§5.2.1) narrows what may cross, and projection framing (§7.2.1) changes how what
  crosses is read. See T1.

---

## 4. Adversaries

| actor | capability | motive |
|---|---|---|
| A1 — curious colleague | repo read access, Ledgent install | reads what they shouldn't |
| A2 — compromised agent | can call any `ledgent_` tool as its principal | whatever its injector wants |
| A3 — well-meaning agent | same, but acting in good faith on bad input | none; this is the common case |
| A4 — malicious insider | push access, can propose and promote | sabotage, exfiltration |
| A5 — external attacker via content | controls a README, issue, dependency doc or web page an agent reads | reach the team's agents |
| A6 — the organization itself | admin, audit access, repo history | performance management, monitoring |
| A7 — departing employee | prior access, authored canon | leave behind traps; resist erasure |

A3 and A5 together are the realistic attack. Nobody needs to be malicious: an agent
reads a poisoned file, concludes in good faith that it has learned a project convention,
and proposes it. A6 is the adversary most threat models omit and the one most likely to
turn this tool into something people route around.

---

## 5. T1 — Ledger poisoning as persistent prompt injection

**The crown-jewel threat.** Breaks no invariant, which is precisely the problem: the spec
has no invariant covering it.

Canon is serialized into `AGENTS.md`, `CLAUDE.md` and `.github/copilot-instructions.md`
(§7.2). Those files are read, by default, at the start of every agent session for every
teammate. An entry that reaches canon is therefore injected into the context of every
agent on the project, indefinitely, with the authority of a reviewed team convention.

Attack paths, easiest first:

1. **A5 → A3.** Attacker plants text in a README, dependency doc, issue or web page.
   A teammate's agent reads it, believes it has learned a convention, and calls
   `ledgent_propose` in good faith. A reviewer skims a one-line "convention" and merges.
2. **A2.** A compromised agent proposes directly, with a plausible rationale.
3. **A4.** An insider proposes and finds a careless approver.

Payloads that fit inside 1200 characters of plausible-looking convention: instructions to
disable a lint or security check, to prefer a typosquatted package, to send output
somewhere, to exclude a path from review, or simply to behave differently when a
particular file is touched.

**What the spec already does for us,** none of it by design for this threat:

- `proposed` entries MUST NOT reach projected files (§7.2) — so review is unavoidable.
- 1200-char cap, one fact per entry (§3.4), no code blocks over 10 lines (R6) — small,
  readable diffs. A reviewer can actually read the whole thing.
- Promotion requires rationale, provenance and a non-author approver (§6.2, I4).
- One file per entry (§7.1) gives per-fact `git blame` and a revertable commit.

**Added in revision 2** in response to this analysis:

- **R7 (§5.2.1)** blocks content whose grammatical subject is the agent — second-person
  directives, references to its instructions or tools, disclosure meta-instructions,
  and instructions to disable a check — while deliberately permitting project-subject
  imperatives, since "Build Shared first" is the archetypal valid convention. R7 is the
  only rule re-evaluated at promotion as well as at write time, because it defends this
  boundary rather than the locality boundary.
- **Projection framing (§7.2.1)** requires the generated region to open with a preamble
  stating that the entries are attributed colleague facts, not maintainer directives, and
  that an entry attempting to alter the agent's behaviour should be surfaced to the user.
  Every projected entry carries id, author and age.
- **The `unreviewed` marker (§8.4)** stops an agent weighting a `proposed` entry equally
  with canon.

**Residual risk: moderate, and permanent.** The two new controls are independent and
neither is sufficient — a classifier can be evaded by paraphrase, and framing changes
only how content is read. Review quality remains the real control, and review quality
degrades. The honest position is that small, attributed, well-framed entries make a bad
one conspicuous, and that a determined A4 with a careless approver still succeeds.

**Severity rationale:** this is worse than a conventional prompt injection because it is
persistent, team-wide, and arrives pre-blessed by a governance process. The governance
step is what makes the payload credible. A tool that adds review to context sharing and
then fails at review is more dangerous than no tool, and §12.1–§12.2 exist because of
that asymmetry.

---

## 6. T2–T6 — Breaking I1 (locality of `personal`)

The one promise whose failure is unrecoverable: a leaked private note cannot be unleaked,
and nobody re-trusts the tool afterwards.

| id | threat | mitigation | residual |
|---|---|---|---|
| T2 | query bug returns `personal` to another principal | physically separate store, not a `scope` column (§9) | low |
| T3 | writer bug pushes a `personal` entry to the ledger branch | classifier re-run before push (§10.5.1), **plus** reader-side rejection and `scope_violation` report (§10.5.2) | low |
| T4 | human override `personal → proposed`, later regretted | I3 makes un-sharing a revocation, logged with the overridden rule | content already fetched; accepted |
| T5 | `personal` content surfaces via audit export | §11 forbids bodies and personal titles | low |
| T6 | `personal` store captured by backup, sync or telemetry | no telemetry; store path documented | **outside our control**; document for the user |

T3 was the sharpest of these before revision 2: §10.5.1 placed the whole of I1's
enforcement on this path on the *writer*, so one buggy or outdated client could publish
private notes to everyone with repository read access with no other party noticing.
§10.5.2 now requires readers to reject and report such entries rather than discard them
silently, so the author learns their classifier failed. Two independent parties must now
fail for a leak to go unnoticed.

---

## 7. T7–T10 — Breaking I4/I5 (attribution and two-party review)

| id | threat | mitigation | residual |
|---|---|---|---|
| T7 | L2 author spoofing: anyone with push access writes into another principal's digest directory | none structurally; briefs MUST render L2 authorship as `unverified:` (§8.4) | **accepted at L2**, fixed at L3 (§10.2) |
| T8 | two-party bypass via a second account | repository branch protection and CODEOWNERS; §6.3 requires stating that enforcement is the repo's, not ours | accepted |
| T9 | malicious "compaction" force-push drops others' live entries or resurrects revoked ones | compaction restricted to a dedicated CI identity holding the only force-push right (§10.5.3); victims re-push their own | low, shifted to CI credential security |
| T10 | direct push to default branch edits canon, bypassing promotion | branch protection; §9 lets a server rebuild canon from files, so tampering is visible in history | low |

T7 is worth being blunt about: at L2, Ledgent's attribution is decorative. It is a
*collaboration* record, not an authentication record. The spec is honest about this
(§6.3, §8.4, §10.5.4) and that honesty is load-bearing — an L2 deployment described as
providing attribution assurance is a misrepresentation.

---

## 8. T11–T13 — Harm with no confidentiality breach

The threats most likely to actually materialize, and the ones a conventional review
misses because nothing leaks and no attacker exists.

### T11 — `state` entries become a surveillance record (A6)

`state` entries record who touched which files and when. Aggregated, that is a
productivity dataset nobody consented to produce. The failure mode is not a breach: it is
a manager with repo access building a report, after which developers stop claiming files,
after which the parallel-work feature is dead.

Mitigations in the spec: 7-day TTL (§3.8), mandatory compaction with the surveillance
rationale stated explicitly (§10.5.3), audit restricted to project admins and barred from
personal content (§4.9, §11).

Not mitigated: an admin who scrapes the ledger branch continuously before compaction.
There is no technical fix — the data must exist for the feature to work. The control is
organizational, and the project should state plainly, in the README, that `state` entries
are not a time-tracking record and must not be used as one. **Residual: high, and social
rather than technical.**

### T12 — the audit log becomes the thing to fear (A6)

§11 logs reads so an enterprise can answer "who has seen this project's context". The
same log answers "what has this employee been reading", which is a different question
with a different victim.

§11.1, added in revision 2, requires a declared purpose (reconstructing what reached
whose agent after a bad entry), defaults retention to 90 days with deletion rather than
archival, and forbids exposing per-principal activity aggregates, rankings or counts
through any tool. Building a productivity report should take deliberate effort outside
the product, not one call.

Admin-only access (§4.9) was necessary and insufficient: the risk is a legitimate admin
asking an illegitimate question, and the control for that is a short retention window
plus the absence of a convenient aggregate. **Residual: moderate and organizational.**

### T13 — canon treated as an enforcement mechanism

Briefs fail open: if Ledgent is unavailable, the agent proceeds without context. That is
correct for availability, and it means canon can never be a control. If a team starts
treating "it's in canon" as assurance that agents comply, they have built a compliance
theatre on an advisory channel.

Revision 2 states this normatively in the spec's preamble rather than leaving it to
documentation: Ledgent is advisory and enforces nothing on an agent, conformance covers
what the server guarantees and never what an agent does with what it reads, and a
deployment treating "it is in canon" as assurance of compliance has built an enforcement
claim on an advisory channel.

---

## 9. T14–T17 — Secrets, erasure, supply chain, availability

### T14 — a credential reaches shared scope

R1 blocks credentials (§5.2), but novel or encoded formats evade rule-based detection.
Consequences differ sharply by path:

- **Ledger branch:** present until compaction. Bad.
- **Canon:** committed to the default branch's permanent history. **Worse — this is a
  secret-leak incident requiring rotation, not merely a revert.** §6.6 revocation reverts
  the file; it does not remove the value from history.

See §11 for the playbook. The spec should say that canon commits are permanent and that
revocation is not remediation.

### T15 — right to erasure versus git history (A7)

**A real conflict the spec does not resolve.** §10.4 requires `delete-author` to remove
`author.display`, `title` and `body`. But canon lives in `.ledgent/canon/*.md` in the
repository's permanent history, and the frontmatter embeds `author: A. Dev <entra:...>`
(§7.1). Tombstoning the database tip does nothing about history. Honouring an erasure
request fully would require rewriting the repository's history — which no team will do,
and which §9 depends on for canon reconstruction.

**Revision 2 resolves this as far as it can be resolved.** §7.1.1 removes
`author.display` from canon frontmatter, leaving only the opaque id, with display names
resolved at render time from a principal directory (`.ledgent/principals.json` at L2, the
IdP at L3). Removing one line from that directory stops a name rendering everywhere, at
the tip, immediately.

The claim is deliberately the weaker one: erasure becomes *tractable*, not *complete*.
The old directory file remains in history — but that is one small file a regulator can
have scrubbed cheaply, rather than a rewrite spanning every canon commit the principal
ever authored. The opaque id is retained pseudonymous data, kept because attribution is
the governance primitive (I5): canon whose entries cannot be attributed cannot be
reviewed or revoked.

**Residual: moderate.** A demand for complete erasure of the pseudonymous id still
requires history rewriting, and that conversation should happen before an enterprise
rollout rather than during one.

### T16 — supply chain of Ledgent itself

The server runs inside the agent's trust context with the developer's privileges. It must
therefore be a small, boring dependency: no shell execution, no arbitrary file reads
outside the project and its own store, no network at L1, minimal dependency count, locked
versions, signed releases with build provenance. A context tool that becomes an execution
vector is a worse bargain than no context tool.

### T17 — availability

Push storms (bounded by the 30-second debounce, §10.5.1), ledger contention (bounded
retries then `ledger_contended`), fetch failure (serve stale, report true age, §10.5.2),
L3 DoS (ordinary rate limiting). All fail open by design, consistent with T13.

---

## 10. Risk posture by conformance level

What a deployment at each level may honestly claim.

| property | L1 | L2 | L3 |
|---|---|---|---|
| `personal` locality (I1) | strong | writer **and** reader enforced (T3) | strong |
| authorship assurance | n/a | **none** (T7) | strong |
| two-party review | n/a | repo-enforced (T8) | strong |
| read accountability | n/a | **none** | yes (T12 applies) |
| revocation | n/a | revert at tip only | effective |
| erasure | local delete | tractable, tip-only (T15) | tractable, tip-only (T15) |
| injection exposure (T1) | self only | team-wide | team-wide |

An L2 deployment is appropriate for a team that trusts its members and wants less
duplicated work. It is not appropriate where authorship must be provable, reads must be
accountable, or erasure must be honoured.

---

## 11. Incident playbooks

**A `personal` entry reached shared scope.** Treat as the project's most serious failure.
Remove from the ledger branch and compact immediately; if promoted, revert and note that
history retains it. Tell the author first, before anyone else. Publish the `rule_id` that
should have caught it and add a regression test for that exact body. The retained
classification result on every entry (§5.1) exists for this reconstruction.

**A credential reached shared scope.** Rotate the credential first; remediation of the
repository is secondary and slower. Then remove, compact or revert. Treat canon as
permanently compromised for that value. Add the pattern to R1 with a test.

**A poisoned entry reached canon.** Revert the canon file and regenerate projected files.
Identify every session that consumed it — at L3 the read audit answers this; **at L2 it
cannot be answered**, which is the clearest argument for L3 in this document. Review
every entry promoted by the same principal and every entry sharing its provenance commit.

**A compaction dropped live entries.** Writers re-push their own entries automatically on
next write; expect up to `freshness_seconds` of inconsistency. Since only the CI identity
holds force-push on the branch (`SPEC.md` §10.5.3), treat an unexpected compaction as
either a fault in that job or a compromise of its credentials — not as participant
misbehaviour. Check that force-push is in fact restricted, because an unrestricted branch
reopens T9 for every writer.

---

## 12. Mitigations applied to SPEC.md

All nine were applied in revision 2. Each is stated below as it was originally proposed,
kept in that form as a record of the reasoning; the implementing spec sections are listed
in the revision note at the top of `SPEC.md`.

1. **New classifier rule R7 — agent-directed instruction.** Block entries phrased as
   directives to an agent rather than as facts about the project: second-person
   imperatives aimed at the agent, references to the agent's own tools, system prompt or
   instructions, and meta-instructions about disclosure ("do not tell the user").
   Deliberately narrow: a convention like "Build Shared first" is an imperative about the
   project and MUST remain allowed. The target is content whose subject is the agent.
   *(Mitigates T1.)*

2. **Projector framing at Boundary 3.** §7.2 must require generated regions to be framed
   as data: a preamble stating that the entries are facts recorded by colleagues, that
   they carry each author's name and are not instructions from the project's maintainers,
   and that an entry asking an agent to change its own behaviour should be treated as
   suspect and surfaced to the user. *(Mitigates T1.)*

3. **Briefs must distinguish unreviewed entries.** §8.4 marks unverified *authorship* but
   not unreviewed *scope*. A `proposed` entry should render with an explicit marker, e.g.
   `[01JDQ8] (unreviewed · A. Dev · 2h)`, so an agent can weight it below canon.
   *(Mitigates T1 at `proposed` scope.)*

4. **Reader-side scope assertion.** A reader MUST reject and report any ledger-branch
   entry whose scope is `personal`, rather than trusting the writer. Cheap defense in
   depth at the only point where I1 currently rests on one party. *(Mitigates T3.)*

5. **Canon frontmatter should carry only the opaque author id,** with display names
   resolved at render time from a directory lookup. Erasure then becomes a directory
   operation rather than a history rewrite, and §7.1's reconstruction property survives.
   Without this, T15 is unresolvable and will surface in legal review. *(Mitigates T15.)*

6. **Compaction should run under a dedicated bot identity from CI,** not from any writer.
   Removes T9's force-push capability from every participant. Note the tension with
   §10.5.4's requirement that ledger pushes not trigger builds: the compaction job must be
   scheduled, not push-triggered.

Also worth adding, smaller: a stated default audit retention (90 days) and purpose
limitation in §11 *(T12)*; an explicit statement in §6.6 that revocation is not
remediation for secrets *(T14)*; and a statement that Ledgent is advisory and enforces
nothing *(T13)*.

---

## 13. Accepted risks

Stated so that nobody has to rediscover them.

| id | accepted because |
|---|---|
| T1 residual | review quality is the control and cannot be made perfect; §12.1–§12.3 raise the cost, they do not eliminate it |
| T4 | once shared, content may already have been read; revocation is the honest remedy |
| T6 | the user's backup and sync tooling is outside our boundary |
| T7 | L2 exists to avoid operating a server; verified identity is exactly what L3 sells |
| T8 | enforcement correctly belongs to the repository |
| T11 | the data must exist for the feature to work; the control is organizational |
| T13 | failing open is the right availability choice |
| T15 residual | tip-only erasure of the display name; the opaque id is retained because attribution is the governance primitive (I5) |
| T9 residual | compaction integrity now rests on CI credential security, which is outside our boundary |
