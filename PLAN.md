# Ledgent — Work Plan

**A governed project context ledger for AI agents.**

Agents read and write attributed, expiring facts about a project over MCP.
Personal notes stay local. Team-wide facts ("canon") only get there through an
explicit, reviewed, attributed promotion. The permission model is the product.

---

## 1. Thesis

Three claims this project is betting on. If one collapses, see §6 kill criteria.

1. **Permission is the product, not plumbing.** Shared-context MCP servers already
   exist (`share-context-mcp`, `agent-room`, `agent-context`) and none has traction
   (2, 117 and 0 GitHub stars respectively). They share a token, self-report agent
   identity, and have no audit, review or revocation. No enterprise can deploy that.
   Vendors don't ship cross-user memory either — Microsoft's Work IQ MCP is read-only
   and explicitly cannot read a colleague's memory; Cursor removed auto-Memories;
   Copilot ranks org instructions *below* personal. That is a deliberate privacy
   boundary, not a missing feature. Crossing it safely is the defensible work.

2. **Canon belongs in the repo, not in a database.** The honest competitor to any
   context hub is `AGENTS.md` committed to git: free, versioned, reviewed, already
   read by every major agent. So don't compete with it — **generate it.** Promotion
   to canon *is* a pull request. Git becomes the governance engine: review, blame,
   revert, retention and access control all come free and are already approved by IT.
   The ledger owns the write path, the query path and the decay. The repo owns truth.

3. **Reach beyond coding agents is the open flank.** Every existing project targets
   Claude Code / Cursor / Codex. Copilot Studio consumes remote MCP servers (GA) and
   can expose agents as MCP/A2A with Entra ID auth, and that world has no `AGENTS.md`
   equivalent — no fallback at all. That is the underserved user, and we have one
   in-house.

**Non-goal:** competing with the org-knowledge layer (Engram, $98M; Graphon, $35M;
Mem0, $24M). They compress durable org knowledge into models. Ledgent handles
*work-in-flight* project context, which is a different shelf life and a different
buyer.

---

## 2. Core design

### 2.1 The entry

Append-only. Nothing is ever mutated; corrections supersede.

| field | notes |
|---|---|
| `id` | ULID |
| `project` | scope key: repo remote URL, or an explicit project id for non-code work |
| `kind` | `convention` \| `decision` \| `pitfall` \| `state` \| `handoff` |
| `scope` | `personal` \| `proposed` \| `canon` |
| `body` | the fact. Hard cap ~1200 chars — forces one fact per entry |
| `author` | real verified identity, never self-reported (see §2.6) |
| `created_at` / `expires_at` | see §2.4 |
| `provenance` | session id, file paths, commit sha, PR link |
| `supersedes` | nullable entry id |
| `confidence` | `observed` \| `inferred` — agents must say which |

The body cap and one-fact-per-entry rule are deliberate: they keep entries reviewable
and make the brief (§2.5) composable. Prose dumps are what makes existing tools useless.

### 2.2 The three scopes

- **`personal`** — never leaves the machine. Stored in a local DB, never synced,
  never readable by another identity. Workstyle preferences, scratch state.
- **`proposed`** — visible to the project's members, explicitly marked unreviewed.
  This is where an agent writes what it learned. Decays fast.
- **`canon`** — reviewed, attributed, serialized into the repo. Read by default.

Scope is enforced server-side. An agent cannot write `canon` directly; the tool does
not exist (§3).

### 2.3 The promotion gate

The central mechanism.

```
agent writes            human or agent         PR review               canon
  proposed      ──►      ledgent promote  ──►   (git)       ──►   .ledgent/canon/*.md
                                                                   └─► generated AGENTS.md
```

`ledgent promote` opens a PR that adds the entry to `.ledgent/canon/` and regenerates
the agent-readable file. Rules:

- Promotion requires a reviewer who is **not** the author.
- The PR body carries provenance: which session, which files, which commit.
- Rejecting the PR demotes the entry and records why — a rejection is itself a fact
  worth keeping ("we considered X, no").
- Canon is therefore reviewable, revertible, blameable and auditable with zero new
  infrastructure, and the output works even for teammates who never install Ledgent.

### 2.4 Decay

Every entry expires by default. This is what answers "shared context goes stale."

| kind | default TTL |
|---|---|
| `state` (what I'm doing now) | 7 days |
| `handoff` | 30 days |
| `pitfall` | 90 days, renewed on read-with-useful |
| `decision` | no expiry; supersede only |
| `convention` | no expiry; supersede only |

Expired entries are excluded from briefs but retained for audit. A `state` entry that
nobody read in 7 days was noise.

### 2.5 Read path — a budgeted brief, not a dump

`ledgent_brief(project, task_hint, token_budget)` returns assembled markdown under a
caller-declared budget, ordered: canon conventions → relevant decisions → live
pitfalls → fresh state/handoffs from others. Every line carries author and age.

Hard rule: **the brief must fit a budget and must cite.** An agent that cannot see who
said something and when cannot judge it.

### 2.6 Identity and audit

The thing no competitor has.

- Local/solo: machine-local identity, no server.
- Team: OIDC. Entra ID first (matches the target environment), GitHub OAuth second.
- Every write and **every read** is logged with identity, timestamp and entry ids.
- Revocation: removing a member stops reads immediately; their authored canon stays
  (it is in git) but is marked orphaned.
- `ledgent export --author <id>` and `--delete-author <id>` for GDPR requests.

### 2.7 Classification and redaction

Runs locally, **before** anything leaves the machine. Deny-by-default.

- Tier 1 (ship in Phase 1): deterministic rules. Secret/credential patterns, absolute
  home paths, personal preference phrasing ("I prefer", "my setup"), customer/PII-shaped
  strings. A hit downgrades to `personal` or blocks with a stated reason.
- Tier 2 (Phase 3, only if Tier 1 proves insufficient): local model classification.

Do not start with an LLM classifier. It is unauditable, and "why did my private note
leak" is the one bug that kills adoption permanently.

---

## 3. MCP surface

Deliberately small. Nine tools.

| tool | scope written | notes |
|---|---|---|
| `ledgent_brief` | — | budgeted read, the hot path |
| `ledgent_search` | — | targeted query when the brief is not enough |
| `ledgent_note` | `personal` | local only, cannot sync |
| `ledgent_propose` | `proposed` | the normal agent write |
| `ledgent_promote` | opens PR | requires non-author reviewer |
| `ledgent_supersede` | matches target | correction path |
| `ledgent_claim` | `state` | "I am working on X" — collision avoidance, scenario 2 |
| `ledgent_feedback` | — | mark an entry useful/wrong; drives decay and ranking |
| `ledgent_audit` | — | who read/wrote what. Admin-gated |

There is no `ledgent_write_canon`. That is the point.

---

## 4. Architecture

```
agent (Claude Code / Cursor / Copilot Studio)
   │  MCP (stdio local, or streamable HTTP remote)
   ▼
ledgent server
   ├─ classifier (local, pre-write, deny-by-default)
   ├─ ledger store      SQLite (solo/self-host) → Postgres (team)
   ├─ canon projector   → .ledgent/canon/*.md + generated AGENTS.md, via PR
   ├─ ledger branch     → proposed/state/handoff via refs/heads/ledgent/ledger (L2)
   ├─ identity          OIDC (Entra ID / GitHub)
   └─ audit log         append-only, exportable
```

**Stack: C# on .NET 10.** Revised from TypeScript at the start of Phase 1.

The original choice was made on distribution grounds — `npx` is how most agent clients
install an MCP server. Three things changed the balance:

1. **No Node toolchain on the development machine, but .NET 10 already present.** A
   stack that needs installing before the first line of code is a tax on every
   contributor who is in the same position.
2. **The official C# SDK is mature** — `ModelContextProtocol` 2.4.0, tens of millions of
   downloads — so this is not a second-class path.
3. **It is the author's working language, and the Phase 4 flank is Microsoft.** Copilot
   Studio, Entra ID and M365 are where this project's differentiation lives, and .NET is
   first-class there. A governance tool nobody can confidently maintain is worse than one
   in a slightly less fashionable language.

What this gives up, stated plainly: `dotnet tool install --global ledgent` is less
familiar to agent-client users than `npx`, and the MCP contributor pool skews TypeScript.
Single-file AOT publishing mitigates the first. If adoption stalls on installation
friction specifically, that is a signal worth acting on — but it is not a reason to have
started in a language the author would maintain less well.

Dependencies are deliberately few (threat T16): the SDK, `Microsoft.Data.Sqlite`, and the
hosting libraries. ULID generation is 40 lines in-tree rather than a package.

**Transports:** stdio for local/solo (zero infra, works day one). Streamable HTTP for
team and for Copilot Studio — note SSE is deprecated there, so do not build on it.

---

## 5. Phases

Each phase must be independently useful. Nothing ships that only pays off later.

### Phase 0 — Spec first (~1–2 weeks)

Publish the spec before the code. If the design is right it can become the convention
others implement; if it is wrong, better to learn that in markdown.

- [x] `SPEC.md` — entry schema, scope semantics, promotion rules, decay table, tool
      surface. Now at revision 2, incorporating the threat model's mitigations
- [x] `THREAT-MODEL.md` — 17 threats, three trust boundaries, posture per level,
      incident playbooks, accepted risks
- [x] `README.md` — three-scope diagram, comparison on the axes this design bets on,
      prior art, and an explicit "no implementation yet" status
- [ ] `docs/adr/` — decision records. **Outstanding.** The decisions made in revisions 1
      and 2 are currently recorded only as prose inside the spec, which is the thing ADRs
      exist to avoid
- [x] `LICENSE` — Apache-2.0, canonical text from apache.org

**Done when:** a competent stranger could implement a compatible server from the spec.

### Phase 1 — Local ledger, single user (~2–3 weeks)

Must be valuable with **zero teammates**, or it never gets adopted.

- [x] stdio MCP server exposing seven tools: `brief`, `search`, `note`, `propose`,
      `supersede`, `retract`, `feedback`. `promote`/`claim`/`audit` are absent rather
      than stubbed
- [x] SQLite store, personal and shared in physically separate databases (§9), with
      append-only enforced by triggers rather than application code
- [x] Tier-1 classifier, rules R1–R7, R7 scoped per sentence to avoid false blocks
- [x] Decay and expiry per kind, renewal on positive feedback
- [x] Deterministic, budget-respecting brief assembly with both §8.4 markers
- [x] Conformance vectors in `conformance/`, driven by the test suite
- [x] `scripts/smoke.ps1`: end-to-end over stdio, including a two-principal check that
      one principal's personal entry is unreachable by another
- [ ] Dogfood on real work daily ← **the actual gate**

**Done when:** you reach for `ledgent_brief` without being prompted, for two weeks.
Code complete is not the same as done; §6's kill criterion applies to the dogfooding, not
to the build.

Found by building it, and worth recording:

- **Tool handlers run concurrently.** A smoke test returned responses out of order, with
  a brief answered before the propose that should have populated it. `SqliteConnection` is
  not thread-safe, so the store now serializes access and supersession is one atomic
  transaction.
- **§8.4's six-character short id was ambiguous.** It took the ULID's leading characters,
  which are a millisecond timestamp, so facts recorded in one burst all cited identically.
  Now the trailing six. Spec and vectors updated.
- **§3.6's rejection order mattered.** Control characters were being rejected before
  trailing whitespace was stripped, so a trailing tab failed instead of being trimmed. A
  conformance vector caught it.
- **GitLab subgroups have no valid project key** (§3.3 defines exactly host/owner/repo).
  Rejected rather than truncated, because two agents on one repository deriving different
  keys is the failure §3.3 exists to prevent. Still open in Appendix B.
- **Two channels nothing inspected.** The supersession rationale was validated and then
  discarded, and `provenance` was almost unconstrained — so free text, including a
  transcript or a credential, could reach storage (and at L2 the ledger branch) without
  ever passing the classifier, which reads only the title and body.
- **Three things would not have survived a week of real use**, so they were fixed before
  dogfooding rather than after: nothing could withdraw a bad entry without inventing a
  replacement fact (§4.10 retraction); renewal depended on a `ledgent_feedback` call that
  nobody makes, so useful pitfalls expired on a schedule unrelated to their usefulness
  (§3.8.1, decay from last use); and R4 blocking email addresses outright taught callers
  to paraphrase until the rule stopped firing, recording the address anyway with no signal
  (§5.2, downgrade plus a remediation hint).

### Phase 2 — Promotion gate + git-backed team sync (~4–5 weeks)

The differentiating phase. Still no server to operate. Two data paths, deliberately
different (`SPEC.md` §10.1).

Durable path — canon:

- `ledgent_promote` → PR adding to `.ledgent/canon/`, provenance in the PR body
- Canon projector generates `AGENTS.md` / `CLAUDE.md` / `.github/copilot-instructions.md`
- Teammates read canon through git with no install; full experience with install

Ephemeral path — the ledger branch (`SPEC.md` §10.5):

- `refs/heads/ledgent/ledger`, orphan, one file per entry under a per-author digest
  directory so concurrent pushes cannot conflict
- `ledgent_claim` collision detection reading from it, with `ledger_age_seconds` reported
- Mandatory compaction (§10.5.3) — without it the branch becomes a permanent activity
  log of every developer, which is a liability, not a feature
- CI configuration that excludes the branch from workflow triggers

**Done when:** one real teammate promotes one entry and a third person benefits without
installing anything; **and** two people working the same project at the same time each
see the other's claim before starting.

### Phase 3 — Hosted team server, real identity (~4–6 weeks)

Only build this once Phase 2 has real users. Phase 2 now covers both scenarios, so this
phase is no longer about making sharing work — it is about the five things git cannot
do (`SPEC.md` §10.5.4), each of which is a specific reason an adopter asks for it:

- **Read audit.** Git records no fetches, so "who has seen this project's context" is
  unanswerable at L2. This is usually the question that forces L3.
- **Verified identity.** L2 identity is git-derived and spoofable; the two-party
  promotion rule rests on branch protection, not on us.
- **Separately grantable audience.** At L2, repository read access *is* the audience.
- **Sub-minute freshness**, versus the bounded fetch window.
- **Durable history** of ephemeral entries, which compaction deliberately destroys.

Build:

- Streamable HTTP server, Postgres, OIDC (Entra ID), per-project membership
- Read and write audit log, revocation, author export/delete
- Self-host first (Docker + compose). Hosted convenience after.

Sell L3 on those five, never on "sharing works now" — at L2 it already does.

### Phase 4 — Copilot Studio / M365 (~2–3 weeks)

The underserved flank, and the credibility play.

- Remote MCP endpoint registered as a Copilot Studio tool, Entra ID auth
- Project scoping for non-code work (no git remote to key on)
- Write up the integration — it is the most searchable thing this project will publish

### Phase 5 — Live channel (optional, only on demand)

Real-time `proposed` push. Deliberately last: flashiest, least valuable, most prone to
conflicts, and `agent-room` already does it.

---

## 6. Validation and kill criteria

Stated now, while it is cheap to walk away.

- **End of Phase 1:** if you are not voluntarily reading briefs daily after two weeks of
  dogfooding, the read path is not valuable. Stop or redesign the brief.
- **End of Phase 2:** if no teammate promotes an entry within three weeks of it working,
  the promotion gate is too much friction. Make promotion automatic-with-review-after,
  or stop.
- **Any phase:** if a vendor ships attributed cross-user team memory with governance
  (watch Anthropic — request #38536 has been open since March 2026 and leaked code
  suggests team memory sync for Team/Enterprise), reposition to cross-vendor plus
  Copilot Studio immediately, or wind down. Do not try to out-ship a lab on its own
  platform.
- **Adoption floor:** 117 stars is the current category leader. That is the bar to beat,
  and it is low. If a well-specified, governed implementation cannot pass it in six
  months, the demand is not there yet.

---

## 7. What we deliberately do not build

- Live bidirectional context mirroring (Phase 5 at best)
- A vector store / RAG over the codebase — that is Augment/Sourcegraph territory
- Full session transcript transfer — `agent-session-bridge` and `handoff` do that, and
  transcripts are the wrong unit: too big, too stale, too leaky
- Token-cost savings as the headline claim — weak trigger, and it is Engram's $98M pitch
- An org-knowledge graph
- Any feature that requires trusting a shared token

---

## 8. Risks

| risk | mitigation |
|---|---|
| Platform convergence (Anthropic/Microsoft ship it) | cross-vendor + governance + Copilot Studio; never single-platform |
| "Just use AGENTS.md" | we *generate* AGENTS.md; we are upstream of it, not a rival |
| Enterprise will not trust a side project | self-host first, Docker, no telemetry, public spec, their tenant and their git |
| Promotion friction kills writes | agents propose freely; only promotion is gated; measure propose→promote rate |
| Stale context | decay by kind, feedback-driven renewal, age shown on every brief line |
| Privacy incident | deny-by-default deterministic classifier, local pre-write, no LLM in Tier 1 |
| Scope creep into memory-layer land | kill criteria in §6, non-goals in §7 |

---

## 9. Execution vehicle

**Recommendation: solo, with Claude Code, spec-first. Not a managed agent team.**

An agent team multiplies code output. This project's risk is not code volume — Phase 1
is a few thousand lines. The risk is design, trust and adoption, and a team of agents
makes those worse by generating more surface area to defend. Parallel sessions become
useful at Phase 2–3, once `SPEC.md` is frozen and the work splits cleanly (projector,
server, classifier, docs).

**Vehicle: a public GitHub repo from day one**, public before Phase 1 is complete. The
spec is the artifact that attracts the first contributor, and a governance project that
develops in private is a contradiction.

Open core if it goes anywhere: ledger, classifier, projector and self-host under
Apache-2.0; audit/SSO/multi-tenant governance as the paid edge. Apache-2.0 over MIT —
enterprises read it more comfortably for infrastructure.

---

## 10. Repo layout

As built in Phase 1:

```
ledgent/
  SPEC.md                      protocol + schema
  THREAT-MODEL.md
  README.md
  Ledgent.slnx
  Directory.Build.props        nullable, warnings-as-errors, invariant globalization
  conformance/                 language-agnostic vectors (any implementation, any language)
  scripts/smoke.ps1            end-to-end MCP check over stdio
  src/
    Ledgent.Core/              model, normalization, classifier, decay, brief, storage
    Ledgent.Server/            MCP stdio host + the six L1 tools
  tests/
    Ledgent.Tests/             invariant tests + the conformance vectors
```

Deferred until there is something to put in them: `Ledgent.Projector` (Phase 2),
`docs/adr/`, `docs/copilot-studio.md` (Phase 4), and a `.NET` consumer example. A single
`Core` assembly rather than four packages while the whole thing is a few thousand lines —
the namespaces already mark the seams (`Classification`, `Brief`, `Storage`), so splitting
later is mechanical.

---

## 11. Open decisions

1. **Project scope key for non-code work.** A git remote works for `.csproj` work;
   Copilot Studio business agents have no repo. Explicit project ids, or derive from an
   M365 group?
2. **Canon storage when there is no repo.** Phase 4 needs a non-git canon home.
   Dataverse? A dedicated repo acting purely as a ledger store?
3. **Who may promote.** Any member with a non-author reviewer, or a declared maintainer
   set per project?
4. ~~**Does `proposed` sync before Phase 3?**~~ Resolved: yes, on an orphan ledger
   branch with mandatory compaction (`SPEC.md` §10.5). Phase 2 therefore serves both
   originating scenarios, and Phase 3 is justified by audit and identity rather than by
   sharing.
5. **Can your org actually install an external MCP server?** This gates Phase 4 hard,
   and MCP tool calls consume Copilot Credits — worth confirming the spend policy early.
