# Ledgent

**A governed project context ledger for AI agents.**

Agents read and write attributed, expiring facts about a project over MCP. Personal notes
stay on your machine. Team-wide facts get there through an explicit, reviewed, attributed
promotion — and land in your repository, where your existing review process already
governs them.

> **Status: L1 (local, single user) works. Nothing is published yet.**
> The spec, threat model and plan came first on purpose — a wrong design is much cheaper
> to find in Markdown. There is now a working MCP server for conformance level **L1**:
> six tools, local SQLite, the full R1–R7 classifier, decay and deterministic briefs,
> covered by 82 tests and an end-to-end stdio check. Build it yourself ([Try it](#try-it));
> there is no package on NuGet.
>
> **L2 (teams) and L3 (governed) are not implemented.** There is no promotion, no
> `AGENTS.md` projection and no sharing of any kind yet — so the team-facing half of this
> README describes the design, not shipped behaviour. Treat it as a design document with
> a working core underneath.

---

## The problem

Two things happen constantly on a team that works with AI agents, and neither has a good
answer today.

**Work finishes and its context evaporates.** You spend a session getting an agent
oriented in a project — how it builds, which traps are where, why a past decision went
the way it did. A colleague picks up a task in the same project two weeks later and their
agent starts from nothing, rediscovering all of it and paying for the privilege. You can
export a handover by hand, but it is a chore, and by the time anyone needs it the session
is usually gone.

**Parallel work duplicates itself.** Two people work the same project at the same time
with separate agents. Both agents research the same code, build the same context, and
neither knows what the other is touching until something collides.

The obvious fix is a shared memory store, and plenty exist. The reason none has caught on
is not the plumbing — it is that cross-user context sharing is a permission problem
wearing a storage problem's clothes. Vendors know this: agent memory is deliberately kept
personal almost everywhere, because sharing it safely is the hard part.

Ledgent is a bet that the permission model *is* the product.

---

## How it works

### Three scopes

```
┌─ your machine ──────────────────────────────────────┐
│                                                     │
│   personal   ── never leaves this device            │
│      │          workstyle, scratch notes            │
│      │                                              │
│      │  explicit human action + reclassification    │
│      ▼                                              │
│   proposed   ── visible to the team, marked         │
│      │          unreviewed, decays fast             │
└──────┼──────────────────────────────────────────────┘
       │
       │  promotion: a pull request, reviewed by
       │  someone who is not the author
       ▼
    canon      ── reviewed, attributed, in your repo
                  read by every agent, by default
```

An agent can write `personal` and `proposed`. **No tool can write `canon`** — that
absence is the design. Scope is enforced by the server, and the boundary between
`personal` and everything else is enforced locally, before anything is transmitted, by a
deterministic rule-based classifier.

### Promotion is a pull request

```
agent proposes  ──►  ledgent promote  ──►  PR  ──►  merge  ──►  canon
                                            │
                                            └──►  .ledgent/canon/<kind>/<id>.md
                                                  + regenerated AGENTS.md
```

This is the part that makes Ledgent deployable somewhere real. Promotion opens a pull
request carrying the fact, its author, its rationale and its provenance. Review, blame,
revert, retention and access control all come from git — a system your organization has
already approved. Up to Phase 3 there is **no server to operate**.

### It generates `AGENTS.md` rather than competing with it

The honest competitor to any context hub is a `CLAUDE.md` or `AGENTS.md` committed to the
repo: free, versioned, reviewed, already read by every major agent. So Ledgent writes
that file. Canon is projected into `AGENTS.md`, `CLAUDE.md` and
`.github/copilot-instructions.md`, between markers that preserve whatever a human wrote
around them.

Two consequences worth noting. Teammates who never install Ledgent still get the
benefit — they just read the repo. And the generated region opens with a preamble framing
the entries as attributed colleague facts rather than maintainer instructions, because a
file every agent reads by default is an injection path and has to be treated as one.

### Everything expires

| kind | lifetime |
|---|---|
| `state` — what someone is doing now | 7 days |
| `handoff` | 30 days |
| `pitfall` | 90 days, renewed when someone marks it useful |
| `decision`, `convention` | no expiry; replaced only by supersession |

Shared context going stale is the standard failure of tools like this. Decay is the
answer: a `state` entry nobody read within a week was noise, and reviewed facts earn a
longer life. Nothing is ever edited in place — corrections supersede, so the history of
what the team believed stays intact.

### Briefs are assembled, not generated

An agent calls `ledgent_brief` with a token budget and gets back cited markdown within
it, ordered conventions → decisions → pitfalls → other people's live work. Every line
carries its author and age, unreviewed entries are marked `unreviewed`, and unverified
authorship is marked `unverified:`.

Brief assembly is required to be deterministic, and model-based summarization inside it is
prohibited. A brief is an assembly of stored text, never a generation — otherwise the
citations stop meaning anything.

---

## What this is not

- **Not an enforcement mechanism.** Ledgent is advisory. Briefs fail open: if it is
  unavailable the agent proceeds without that context. Canon is reference material agents
  read, not policy agents obey. A team treating "it is in canon" as assurance of
  compliance has built an enforcement claim on an advisory channel.
- **Not a time-tracking or productivity record.** `state` entries exist so two people do
  not collide on the same files. They are short-lived, and the ledger branch is compacted
  on a schedule precisely so they cannot accumulate into an activity log of every
  developer on the project. Using them to measure people would be a misuse, and it would
  also kill the feature — people simply stop claiming files.
- **Not an org-knowledge layer.** Several well-funded companies are compressing durable
  organizational knowledge into models. That is a different problem with a different shelf
  life. Ledgent handles work-in-flight project context.
- **Not a session transfer tool.** Transcripts are the wrong unit: too large, too stale,
  too leaky. Other projects do that well (see [Prior art](#prior-art)).
- **Not a code search or RAG index.** Entries reference a commit and path rather than
  embedding code, which would rot silently.

---

## How this differs from existing tools

Several projects already share context between agents, and the plumbing is largely a
solved problem — encrypted relays, shared rooms, MCP memory servers. The table compares
on the axes this design is actually betting on, not on quality or maturity.

| | typical shared-memory / room MCP server | repo instruction files (`AGENTS.md`) | Ledgent |
|---|---|---|---|
| personal vs team boundary | usually none — one store | n/a, everything is public to the repo | enforced, locally, before transmission |
| review before team-wide | no | yes — pull request | yes — promotion *is* a pull request |
| identity on each write | often a shared token, self-reported agent id | git author | verified at L3; marked `unverified:` below it |
| audit of reads | no | no | yes, at L3, with 90-day retention and a declared purpose |
| expiry | rarely | manual curation | mandatory, per kind |
| revocation | varies | git revert | git revert, plus marked `revoked` |
| works for teammates who install nothing | no | yes | yes — canon is in the repo |
| parallel-work collision detection | some | no | yes, with the staleness window reported |
| infrastructure needed | a server or relay | none | none until L3 |

Where existing tools are stronger today: they exist and work, several support live
real-time channels that Ledgent defers to last, and the hosted ones need no git access at
all. If a shared room is what you want, use one — this is a different bet.

---

## Try it

Needs the .NET 10 SDK. No other prerequisites.

```
dotnet build
dotnet test
pwsh scripts/smoke.ps1
```

The smoke script drives the server over stdio the way a client does and prints the brief
it produces, including the two-principal check that one person's personal entries are
unreachable by another.

To wire it into an MCP client, point the client at the built executable:

```json
{
  "mcpServers": {
    "ledgent": {
      "command": "D:\\path\\to\\src\\Ledgent.Server\\bin\\Debug\\net10.0\\Ledgent.Server.exe"
    }
  }
}
```

| variable | default | purpose |
|---|---|---|
| `LEDGENT_HOME` | `%LOCALAPPDATA%\ledgent` | store location. Deliberately outside any repo |
| `LEDGENT_PRINCIPAL_ID` | `local:<username>` | who entries are attributed to |
| `LEDGENT_PRINCIPAL_DISPLAY` | the username | the name shown in briefs |

At L1 every entry is attributed to an **unverified** local principal, and briefs say so
with the `unverified:` prefix. That is correct and should stay visible: verified identity
is exactly what L3 adds.

## Conformance levels

A deployment declares a level, and may only claim what that level provides.

| | L1 — local | L2 — git-team | L3 — governed |
|---|---|---|---|
| for | one person | a team that trusts its members | an org that needs assurance |
| infrastructure | none | none | a server |
| sharing | — | canon by PR, ephemeral by ledger branch | server |
| identity | machine-local | git-derived, **spoofable** | verified (OIDC / Entra ID) |
| read audit | — | **none** | yes |

L1 is a complete, useful product on its own. That is deliberate: a context tool that is
worthless until your colleagues adopt it never gets adopted.

---

## Documentation

| | |
|---|---|
| [SPEC.md](SPEC.md) | the protocol: data model, invariants, nine MCP tools, promotion, canon format, brief assembly |
| [THREAT-MODEL.md](THREAT-MODEL.md) | 17 threats, three trust boundaries, risk posture per level, incident playbooks, accepted risks |
| [PLAN.md](PLAN.md) | phases, validation criteria, kill criteria, non-goals |
| [conformance/](conformance/README.md) | language-agnostic test vectors, and the R7 cases that pin its boundary |

## Security and privacy posture

Read [THREAT-MODEL.md](THREAT-MODEL.md) before deploying anything. In summary:

- **The worst risk is a write, not a read.** Canon is injected into every teammate's agent
  context by default, so a poisoned entry is a persistent, team-wide prompt injection that
  arrives pre-blessed by a review process. The realistic version needs no attacker: an
  agent reads a poisoned README, concludes in good faith that it learned a convention, and
  proposes it. Mitigations are a narrow classifier rule, projection framing, small
  attributed entries and two-party review — none of which is sufficient alone, and the
  residual risk is permanent.
- **A leaked personal note is unrecoverable**, so that boundary gets physically separate
  storage, a local deny-by-default classifier, and reader-side rejection as defense in
  depth.
- **At L2, attribution is a collaboration record, not an authentication record.** Identity
  is git-derived and spoofable, and the two-party promotion rule is enforced by your
  repository's branch protection, not by Ledgent. The spec requires implementations to say
  so rather than imply otherwise.
- **Revocation is not remediation.** A promoted entry is a commit; reverting it removes it
  from the tip, not from history. A credential that reached canon must be rotated.

## Roadmap

Phases, with their validation criteria, are in [PLAN.md](PLAN.md). In short: spec (here)
→ local single-user ledger → promotion gate and git-backed team sync → governed server
with verified identity and audit → Copilot Studio / M365 → real-time channel, last and
only on demand.

Each phase has to be useful on its own, and each has a stated kill criterion. Live
bidirectional sync is deliberately last: it is the flashiest part, the least valuable, and
already well served elsewhere.

## Contributing

The core works but the design is still young, so arguments are worth more than pull
requests:

- **Attack the invariants.** `SPEC.md` §3.5 lists five. A concrete way to break one, or an
  argument that one is unnecessary, is the most valuable thing you can send.
- **Break the classifier.** A body that should be blocked and is not, or a legitimate
  convention that is wrongly blocked, is a bug with a home: add it to
  `conformance/classifier.json`. False blocks matter as much as misses, because they teach
  people to route around the gate.
- **Port it.** The vectors in `conformance/` are language-agnostic on purpose. An
  implementation in another language that passes them would prove the spec is real.
- **Tell us where it fails in your org.** Particularly if your organization blocks
  force-push globally, forbids external MCP servers, or would refuse the ledger branch.
  The spec already has to handle the first of those; there are certainly more.
- **The deferred decisions** in `SPEC.md` Appendix B are open: canon storage with no
  repository, who may promote, classifier attestation, and token estimation.
- **Prior-art corrections.** If the table above misrepresents your project, that is a bug
  and we will fix it.

## Prior art

This design owes a lot to projects that got there first, and the comparison above is not
a claim to have done anything better than they did:

- [share-context-mcp](https://github.com/holny/share-context-mcp) — real-time shared
  context between teammates' agents over an end-to-end encrypted relay
- [agent-room](https://github.com/robinAKL/agent-room) — multiple agents and humans in one
  shared room over MCP
- [agent-context](https://github.com/suyashB45/agent-context) — shared project memory and
  task handoffs, with expiring task leases
- [openonion/handoff](https://github.com/openonion/handoff) — redacted, encrypted session
  handoff between harnesses
- [agent-session-bridge](https://github.com/connectwithprakash/agent-session-bridge) —
  cross-harness session portability
- [OpenMemory MCP](https://mem0.ai/blog/introducing-openmemory-mcp) — local-first shared
  memory across MCP clients
- The [MCP memory portability RFC](https://github.com/modelcontextprotocol/modelcontextprotocol/discussions/2216)
  for framing memory export/import as a protocol concern

The `AGENTS.md` convention, and git itself, are doing most of the heavy lifting in this
design.

## License

Apache-2.0 (intended; the `LICENSE` file is not yet added). Apache over MIT because
enterprises read it more comfortably for infrastructure, and this project's whole premise
is being deployable inside one.
