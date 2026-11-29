using Ledgent.Core;
using Ledgent.Core.Brief;
using Ledgent.Core.Model;
using Ledgent.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Ledgent.Tests;

/// <summary>
/// Round-trips through a file-backed store, which is what the server actually runs.
/// The in-memory tests elsewhere do not exercise the same connection setup.
/// </summary>
public sealed class FileStoreTests : IDisposable
{
    private const string Project = "git:github.com/acme/billing";
    private static readonly Author Alice = new("local:alice", "A. Dev", "local", false);
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"ledgent-file-{Guid.NewGuid():N}");

    [Fact]
    public void WriteThenReadBackInTheSameProcess()
    {
        using var store = LedgerStore.Open(_root);
        var ledger = new Ledger(store, Alice);

        var written = ledger.Propose(
            Project, "Migrations need Shared built", "Build Shared before running migrations.",
            EntryKind.Pitfall, Confidence.Observed);

        Assert.Equal(Scope.Proposed, written.Entry.Scope);

        // The read paths the server exposes.
        Assert.NotNull(store.Get(written.Entry.Id, Alice.Id));
        Assert.NotEmpty(store.Query(Project, Alice.Id, DateTimeOffset.UtcNow));
        Assert.NotEmpty(ledger.Search(Project, "Shared"));

        var brief = ledger.Brief(new BriefRequest
        {
            Project = Project,
            PrincipalId = Alice.Id,
            TokenBudget = 2000,
        });

        Assert.Contains(written.Entry.Id, brief.EntryIds);
        Assert.Contains("Pitfalls", brief.Markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void SchemaIsActuallyCreatedByMigrate()
    {
        using (var store = LedgerStore.Open(_root))
        {
            new Ledger(store, Alice).Propose(
                Project, "A fact", "Build Shared before running migrations.",
                EntryKind.Pitfall, Confidence.Observed);
        }

        SqliteConnection.ClearAllPools();
        using var raw = new SqliteConnection($"Data Source={Path.Combine(_root, "shared.ledgent.db")}");
        raw.Open();

        using var tables = raw.CreateCommand();
        tables.CommandText =
            "SELECT name FROM sqlite_master WHERE type IN ('table','trigger') ORDER BY name;";
        var names = new List<string>();
        using (var reader = tables.ExecuteReader())
        {
            while (reader.Read())
            {
                names.Add(reader.GetString(0));
            }
        }

        Assert.Contains("entries", names);
        Assert.Contains("feedback", names);
        Assert.Contains("entries_no_delete", names);
        Assert.Contains("entries_immutable", names);

        using var count = raw.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM entries;";
        Assert.Equal(1L, Convert.ToInt64(count.ExecuteScalar(), provider: null));
    }

    [Fact]
    public void ReopeningTheStoreSeesEarlierEntries()
    {
        string id;
        using (var store = LedgerStore.Open(_root))
        {
            id = new Ledger(store, Alice).Propose(
                Project, "A fact", "Build Shared before running migrations.",
                EntryKind.Pitfall, Confidence.Observed).Entry.Id;
        }

        SqliteConnection.ClearAllPools();

        using (var reopened = LedgerStore.Open(_root))
        {
            Assert.NotNull(reopened.Get(id, Alice.Id));
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
