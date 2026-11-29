using System.Globalization;
using System.Text.Json;
using Ledgent.Core.Classification;
using Ledgent.Core.Model;
using Microsoft.Data.Sqlite;

namespace Ledgent.Core.Storage;

/// <summary>
/// The local ledger. SPEC.md §9.
///
/// Two physically separate databases. <c>personal</c> entries live in their own file and
/// are never written to the shared one — not a <c>scope</c> column in a shared table,
/// which §9 declares non-conformant, because a query bug in a shared table is exactly
/// how invariant I1 fails.
///
/// Append-only is enforced by SQLite triggers rather than by application code, so a
/// future code path cannot quietly mutate history.
/// </summary>
public sealed class LedgerStore : IDisposable
{
    private const string SharedFile = "shared.ledgent.db";
    private const string PersonalFile = "personal.ledgent.db";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Serializes every operation. The MCP server invokes tool handlers concurrently, and
    /// a <see cref="SqliteConnection"/> is not thread-safe, so two overlapping calls on
    /// one connection can fail or interleave. L1 traffic is a handful of calls per task,
    /// so a lock is the right trade against a connection pool. Reentrant, because some
    /// operations read before they write.
    /// </summary>
    private readonly object _gate = new();

    private readonly SqliteConnection _shared;
    private readonly SqliteConnection _personal;

    private LedgerStore(SqliteConnection shared, SqliteConnection personal)
    {
        _shared = shared;
        _personal = personal;
    }

    /// <summary>Opens (creating if needed) the two stores under <paramref name="rootDir"/>.</summary>
    public static LedgerStore Open(string rootDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDir);
        Directory.CreateDirectory(rootDir);

        var shared = Connect(Path.Combine(rootDir, SharedFile));
        var personal = Connect(Path.Combine(rootDir, PersonalFile));
        return new LedgerStore(shared, personal);
    }

    /// <summary>In-memory stores, for tests. Still two separate databases.</summary>
    public static LedgerStore OpenInMemory()
    {
        var shared = Connect($"file:shared-{Guid.NewGuid():N}?mode=memory&cache=shared");
        var personal = Connect($"file:personal-{Guid.NewGuid():N}?mode=memory&cache=shared");
        return new LedgerStore(shared, personal);
    }

    public void Add(Entry entry, ClassificationResult classification)
    {
        lock (_gate)
        {
            AddLocked(entry, classification);
        }
    }

    /// <summary>
    /// Adds a replacement and marks its target superseded as one atomic step. SPEC.md
    /// §3.7 — doing these as two calls leaves a window in which the project has two live
    /// entries saying contradictory things, which a concurrent brief can observe.
    /// </summary>
    public void AddSuperseding(
        Entry entry, ClassificationResult classification, string targetId, string principalId)
    {
        ArgumentNullException.ThrowIfNull(entry);

        lock (_gate)
        {
            var target = GetLocked(targetId, principalId)
                ?? throw new LedgentException(
                    ErrorCode.SupersedeInvalid, $"entry '{targetId}' not found", "supersedes");

            if (target.SupersededBy is { } already)
            {
                throw new LedgentException(
                    ErrorCode.SupersedeInvalid,
                    $"entry '{targetId}' is already superseded by '{already}'",
                    "supersedes");
            }

            var connection = Target(entry.Scope);
            if (connection != Target(target.Scope))
            {
                // Would cross the personal/shared boundary, which §3.5 forbids and
                // Ledger rejects earlier. Guarded here too: this is the one place that
                // writes two rows, and a cross-store supersession cannot be atomic.
                throw new LedgentException(
                    ErrorCode.ScopeViolation,
                    "a supersession cannot cross the personal/shared boundary",
                    "supersedes");
            }

            using var tx = connection.BeginTransaction();
            AddLocked(entry, classification, tx);
            MarkSupersededLocked(connection, targetId, entry.Id, tx);
            tx.Commit();
        }
    }

    private void AddLocked(
        Entry entry, ClassificationResult classification, SqliteTransaction? tx = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(classification);
        EntryValidator.Validate(entry);

        using var cmd = Target(entry.Scope).CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO entries (
                id, schema, project, kind, scope, title, body, tags, paths,
                author_id, author_display, author_idp, author_verified,
                created_at, expires_at, confidence,
                prov_session, prov_commit, prov_pr,
                supersedes, supersedes_rationale, superseded_by, classification)
            VALUES (
                $id, $schema, $project, $kind, $scope, $title, $body, $tags, $paths,
                $author_id, $author_display, $author_idp, $author_verified,
                $created_at, $expires_at, $confidence,
                $prov_session, $prov_commit, $prov_pr,
                $supersedes, $supersedes_rationale, NULL, $classification);
            """;

        cmd.Parameters.AddWithValue("$id", entry.Id);
        cmd.Parameters.AddWithValue("$schema", entry.Schema);
        cmd.Parameters.AddWithValue("$project", entry.Project);
        cmd.Parameters.AddWithValue("$kind", entry.Kind.ToWire());
        cmd.Parameters.AddWithValue("$scope", entry.Scope.ToWire());
        cmd.Parameters.AddWithValue("$title", entry.Title);
        cmd.Parameters.AddWithValue("$body", entry.Body);
        cmd.Parameters.AddWithValue("$tags", JsonSerializer.Serialize(entry.Tags, Json));
        cmd.Parameters.AddWithValue("$paths", JsonSerializer.Serialize(entry.Paths, Json));
        cmd.Parameters.AddWithValue("$author_id", entry.Author.Id);
        cmd.Parameters.AddWithValue("$author_display", entry.Author.Display);
        cmd.Parameters.AddWithValue("$author_idp", entry.Author.Idp);
        cmd.Parameters.AddWithValue("$author_verified", entry.Author.Verified ? 1 : 0);
        cmd.Parameters.AddWithValue("$created_at", Iso(entry.CreatedAt));
        cmd.Parameters.AddWithValue("$expires_at", entry.ExpiresAt is { } e ? Iso(e) : DBNull.Value);
        cmd.Parameters.AddWithValue("$confidence", entry.Confidence.ToWire());
        cmd.Parameters.AddWithValue("$prov_session", entry.Provenance.Session ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$prov_commit", entry.Provenance.Commit ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$prov_pr", entry.Provenance.Pr ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$supersedes", entry.Supersedes ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue(
            "$supersedes_rationale", entry.SupersedesRationale ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue(
            "$classification", JsonSerializer.Serialize(classification, Json));

        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Looks an entry up by id across both stores. <paramref name="principalId"/> gates
    /// access to the personal store: invariant I1 means a personal entry is readable only
    /// by its author.
    /// </summary>
    public Entry? Get(string id, string principalId)
    {
        lock (_gate)
        {
            return GetLocked(id, principalId);
        }
    }

    private Entry? GetLocked(string id, string principalId)
    {
        var fromShared = QuerySingle(_shared, id);
        if (fromShared is not null)
        {
            return fromShared;
        }

        var fromPersonal = QuerySingle(_personal, id);
        if (fromPersonal is null)
        {
            return null;
        }

        return fromPersonal.Author.Id == principalId ? fromPersonal : null;
    }

    /// <summary>
    /// Candidate set for a brief or a search. SPEC.md §8.1: shared entries, plus the
    /// calling principal's own personal entries, with expired and superseded excluded
    /// unless asked for.
    /// </summary>
    public IReadOnlyList<Entry> Query(
        string project,
        string principalId,
        DateTimeOffset now,
        bool includeExpired = false,
        bool includePersonal = true,
        IReadOnlyCollection<EntryKind>? kinds = null)
    {
        var key = ProjectKey.Validate(project);
        var results = new List<Entry>();

        lock (_gate)
        {
            results.AddRange(QueryProject(_shared, key, null));
            if (includePersonal)
            {
                results.AddRange(QueryProject(_personal, key, principalId));
            }
        }

        IEnumerable<Entry> filtered = results;

        if (!includeExpired)
        {
            filtered = filtered.Where(e => e.IsLiveAt(now));
        }

        if (kinds is { Count: > 0 })
        {
            filtered = filtered.Where(e => kinds.Contains(e.Kind));
        }

        // Deterministic order before any ranking: id descending (§8.3 tie-break).
        return filtered
            .OrderByDescending(e => e.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Records that <paramref name="targetId"/> has been replaced. SPEC.md §3.7 — the
    /// superseded entry is retained and excluded from briefs, never deleted.
    /// </summary>
    public void MarkSuperseded(string targetId, string supersedingId, string principalId)
    {
        lock (_gate)
        {
            var target = GetLocked(targetId, principalId)
                ?? throw new LedgentException(
                    ErrorCode.SupersedeInvalid, $"entry '{targetId}' not found", "target_id");

            if (target.SupersededBy is { } already)
            {
                throw new LedgentException(
                    ErrorCode.SupersedeInvalid,
                    $"entry '{targetId}' is already superseded by '{already}'",
                    "target_id");
            }

            MarkSupersededLocked(Target(target.Scope), targetId, supersedingId, tx: null);
        }
    }

    private static void MarkSupersededLocked(
        SqliteConnection connection, string targetId, string supersedingId, SqliteTransaction? tx)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE entries SET superseded_by = $by WHERE id = $id;";
        cmd.Parameters.AddWithValue("$by", supersedingId);
        cmd.Parameters.AddWithValue("$id", targetId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>SPEC.md §4.8: renewal on positive feedback. Only ever shortens or renews.</summary>
    public void SetExpiry(Entry entry, DateTimeOffset? expiresAt)
    {
        lock (_gate)
        {
            using var cmd = Target(entry.Scope).CreateCommand();
            cmd.CommandText = "UPDATE entries SET expires_at = $expires WHERE id = $id;";
            cmd.Parameters.AddWithValue("$expires", expiresAt is { } e ? Iso(e) : DBNull.Value);
            cmd.Parameters.AddWithValue("$id", entry.Id);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Withdraws an entry (§4.10). The row is retained and stays addressable; only the
    /// retraction columns are written, which the immutability trigger permits.
    /// </summary>
    public void Retract(Entry entry, Retraction retraction)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(retraction);

        lock (_gate)
        {
            using var cmd = Target(entry.Scope).CreateCommand();
            cmd.CommandText = """
                UPDATE entries
                   SET retracted_at = $at, retracted_by = $by, retraction_reason = $reason
                 WHERE id = $id AND retracted_at IS NULL;
                """;
            cmd.Parameters.AddWithValue("$at", Iso(retraction.At));
            cmd.Parameters.AddWithValue("$by", retraction.By);
            cmd.Parameters.AddWithValue("$reason", retraction.Reason);
            cmd.Parameters.AddWithValue("$id", entry.Id);

            if (cmd.ExecuteNonQuery() == 0)
            {
                throw new LedgentException(
                    ErrorCode.InvalidEntry,
                    $"entry '{entry.Id}' is already retracted",
                    "id");
            }
        }
    }

    /// <summary>
    /// Records that entries were surfaced in a brief. SPEC.md §3.8: renewable entries
    /// decay from last use, so this is what keeps a pitfall that keeps earning its place
    /// alive without anyone having to call <c>ledgent_feedback</c>.
    ///
    /// Writes only to <c>entry_usage</c>, never to <c>entries</c>, so §4.1's promise that
    /// a brief does not alter entries still holds.
    /// </summary>
    public void RecordInclusions(IEnumerable<string> entryIds, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(entryIds);
        var ids = entryIds.Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var connection in new[] { _shared, _personal })
            {
                using var tx = connection.BeginTransaction();
                foreach (var id in ids)
                {
                    using var cmd = connection.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO entry_usage (entry_id, last_included_at, inclusion_count)
                        SELECT $id, $at, 1 WHERE EXISTS (SELECT 1 FROM entries WHERE id = $id)
                        ON CONFLICT (entry_id) DO UPDATE
                           SET last_included_at = $at,
                               inclusion_count = inclusion_count + 1;
                        """;
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.Parameters.AddWithValue("$at", Iso(at));
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
            }
        }
    }

    public void AddFeedback(
        Entry entry, string verdict, string? note, string principalId, DateTimeOffset at)
    {
        lock (_gate)
        {
            using var cmd = Target(entry.Scope).CreateCommand();
            cmd.CommandText = """
                INSERT INTO feedback (entry_id, verdict, note, principal_id, at)
                VALUES ($entry_id, $verdict, $note, $principal_id, $at);
                """;
            cmd.Parameters.AddWithValue("$entry_id", entry.Id);
            cmd.Parameters.AddWithValue("$verdict", verdict);
            cmd.Parameters.AddWithValue("$note", note ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("$principal_id", principalId);
            cmd.Parameters.AddWithValue("$at", Iso(at));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Feedback tallies per entry, used by the brief's <c>w_feedback</c> weight (§8.3).
    /// </summary>
    public Dictionary<string, (int Useful, int Negative)> FeedbackTallies()
    {
        var tallies = new Dictionary<string, (int Useful, int Negative)>(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var connection in new[] { _shared, _personal })
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText =
                    "SELECT entry_id, verdict, COUNT(*) FROM feedback GROUP BY entry_id, verdict;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var id = reader.GetString(0);
                    var verdict = reader.GetString(1);
                    var count = reader.GetInt32(2);
                    (int Useful, int Negative) current =
                        tallies.TryGetValue(id, out var existing) ? existing : (0, 0);
                    tallies[id] = verdict == "useful"
                        ? (current.Useful + count, current.Negative)
                        : (current.Useful, current.Negative + count);
                }
            }
        }

        return tallies;
    }

    public void Dispose()
    {
        _shared.Dispose();
        _personal.Dispose();
    }

    private SqliteConnection Target(Scope scope) =>
        scope == Scope.Personal ? _personal : _shared;

    private static SqliteConnection Connect(string dataSource)
    {
        var connection = new SqliteConnection($"Data Source={dataSource}");
        connection.Open();
        Migrate(connection);
        return connection;
    }

    private static void Migrate(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;

            CREATE TABLE IF NOT EXISTS entries (
                id              TEXT PRIMARY KEY,
                schema          TEXT NOT NULL,
                project         TEXT NOT NULL,
                kind            TEXT NOT NULL,
                scope           TEXT NOT NULL,
                title           TEXT NOT NULL,
                body            TEXT NOT NULL,
                tags            TEXT NOT NULL,
                paths           TEXT NOT NULL,
                author_id       TEXT NOT NULL,
                author_display  TEXT NOT NULL,
                author_idp      TEXT NOT NULL,
                author_verified INTEGER NOT NULL,
                created_at      TEXT NOT NULL,
                expires_at      TEXT NULL,
                confidence      TEXT NOT NULL,
                prov_session    TEXT NULL,
                prov_commit     TEXT NULL,
                prov_pr         TEXT NULL,
                supersedes      TEXT NULL,
                supersedes_rationale TEXT NULL,
                superseded_by   TEXT NULL,
                retracted_at    TEXT NULL,
                retracted_by    TEXT NULL,
                retraction_reason TEXT NULL,
                classification  TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS entries_project ON entries (project, kind);

            -- Usage telemetry, deliberately a separate table from the append-only
            -- entries: recording that an entry was surfaced must not be a mutation of
            -- the entry itself (SPEC.md §3.8, §4.1).
            CREATE TABLE IF NOT EXISTS entry_usage (
                entry_id         TEXT PRIMARY KEY,
                last_included_at TEXT NOT NULL,
                inclusion_count  INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS feedback (
                entry_id     TEXT NOT NULL,
                verdict      TEXT NOT NULL,
                note         TEXT NULL,
                principal_id TEXT NOT NULL,
                at           TEXT NOT NULL
            );

            -- SPEC.md §9: append-only, enforced by the storage layer. Only expires_at
            -- and superseded_by may ever change; everything else is immutable, and
            -- nothing is deleted.
            --
            -- Dropped and recreated rather than CREATE IF NOT EXISTS, so that a store
            -- made by an older build picks up the current column list instead of
            -- silently leaving a newly added column mutable.
            DROP TRIGGER IF EXISTS entries_no_delete;
            DROP TRIGGER IF EXISTS entries_immutable;

            CREATE TRIGGER entries_no_delete
            BEFORE DELETE ON entries
            BEGIN
                SELECT RAISE(ABORT, 'entries are append-only (SPEC.md 9)');
            END;

            CREATE TRIGGER entries_immutable
            BEFORE UPDATE OF id, schema, project, kind, scope, title, body, tags, paths,
                             author_id, author_display, author_idp, author_verified,
                             created_at, confidence, supersedes, supersedes_rationale,
                             classification
            ON entries
            BEGIN
                SELECT RAISE(ABORT, 'entry fields are immutable; supersede instead (SPEC.md 3.7)');
            END;
            """;
        cmd.ExecuteNonQuery();

        EnsureColumn(connection, "entries", "supersedes_rationale", "TEXT NULL");
        EnsureColumn(connection, "entries", "retracted_at", "TEXT NULL");
        EnsureColumn(connection, "entries", "retracted_by", "TEXT NULL");
        EnsureColumn(connection, "entries", "retraction_reason", "TEXT NULL");
    }

    /// <summary>
    /// Adds a column to an existing store. Keeps a store created by an earlier build
    /// usable instead of failing on a missing column — relevant because the author's own
    /// dogfooding store predates this field.
    /// </summary>
    private static void EnsureColumn(
        SqliteConnection connection, string table, string column, string declaration)
    {
        using var check = connection.CreateCommand();
        check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $name;";
        check.Parameters.AddWithValue("$name", column);
        if (Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) > 0)
        {
            return;
        }

        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {declaration};";
        alter.ExecuteNonQuery();
    }

    /// <summary>
    /// The entry columns plus the last time it was surfaced, as a correlated subquery
    /// rather than a join so the unqualified column list stays usable.
    /// </summary>
    private static string Select =>
        $"SELECT {Columns}, "
        + "(SELECT last_included_at FROM entry_usage WHERE entry_id = entries.id) "
        + "FROM entries";

    private static Entry? QuerySingle(SqliteConnection connection, string id)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"{Select} WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    private static List<Entry> QueryProject(
        SqliteConnection connection, string project, string? authorId)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = authorId is null
            ? $"{Select} WHERE project = $project;"
            : $"{Select} WHERE project = $project AND author_id = $author;";
        cmd.Parameters.AddWithValue("$project", project);
        if (authorId is not null)
        {
            cmd.Parameters.AddWithValue("$author", authorId);
        }

        var entries = new List<Entry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            entries.Add(Read(reader));
        }

        return entries;
    }

    private const string Columns =
        "id, schema, project, kind, scope, title, body, tags, paths, " +
        "author_id, author_display, author_idp, author_verified, " +
        "created_at, expires_at, confidence, prov_session, prov_commit, prov_pr, " +
        "supersedes, superseded_by, supersedes_rationale, " +
        "retracted_at, retracted_by, retraction_reason";

    private static Entry Read(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        Schema = r.GetString(1),
        Project = r.GetString(2),
        Kind = Wire.ParseKind(r.GetString(3)),
        Scope = Wire.ParseScope(r.GetString(4)),
        Title = r.GetString(5),
        Body = r.GetString(6),
        Tags = JsonSerializer.Deserialize<List<string>>(r.GetString(7), Json) ?? [],
        Paths = JsonSerializer.Deserialize<List<string>>(r.GetString(8), Json) ?? [],
        Author = new Author(r.GetString(9), r.GetString(10), r.GetString(11), r.GetInt32(12) != 0),
        CreatedAt = ParseIso(r.GetString(13)),
        ExpiresAt = r.IsDBNull(14) ? null : ParseIso(r.GetString(14)),
        Confidence = Wire.ParseConfidence(r.GetString(15)),
        Provenance = new Provenance(
            r.IsDBNull(16) ? null : r.GetString(16),
            r.IsDBNull(17) ? null : r.GetString(17),
            r.IsDBNull(18) ? null : r.GetString(18)),
        Supersedes = r.IsDBNull(19) ? null : r.GetString(19),
        SupersededBy = r.IsDBNull(20) ? null : r.GetString(20),
        SupersedesRationale = r.IsDBNull(21) ? null : r.GetString(21),
        Retraction = r.IsDBNull(22)
            ? null
            : new Retraction(ParseIso(r.GetString(22)), r.GetString(23), r.GetString(24)),
        LastIncludedAt = r.IsDBNull(25) ? null : ParseIso(r.GetString(25)),
    };

    private static string Iso(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseIso(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
