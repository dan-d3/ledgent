using Ledgent.Core;
using Ledgent.Core.Model;

namespace Ledgent.Server;

/// <summary>
/// Where the local stores live, and who the calling principal is at L1.
/// </summary>
public static class LedgentHost
{
    /// <summary>
    /// The store root. Deliberately outside any repository: the personal store must
    /// never be committed, and keeping it in a per-user directory means it cannot be
    /// swept up by a stray <c>git add</c> (SPEC.md I1, threat T6).
    /// </summary>
    public static string ResolveStoreRoot()
    {
        var configured = Environment.GetEnvironmentVariable("LEDGENT_HOME");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var baseDir = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.Create);

        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        }

        return Path.Combine(baseDir, "ledgent");
    }

    /// <summary>
    /// The L1 principal: machine-local, and explicitly unverified. SPEC.md §3.2.1 —
    /// <c>verified</c> is true only where the server authenticated the principal itself,
    /// which no L1 deployment does. Briefs therefore render this author with the
    /// <c>unverified:</c> prefix (§8.4), which is correct and should stay visible.
    /// </summary>
    public static Author ResolvePrincipal()
    {
        var id = Environment.GetEnvironmentVariable("LEDGENT_PRINCIPAL_ID");
        var display = Environment.GetEnvironmentVariable("LEDGENT_PRINCIPAL_DISPLAY");

        if (string.IsNullOrWhiteSpace(id))
        {
            var user = Environment.UserName;
            id = $"local:{(string.IsNullOrWhiteSpace(user) ? "unknown" : user)}";
        }

        if (!id.Contains(':', StringComparison.Ordinal))
        {
            id = $"local:{id}";
        }

        if (string.IsNullOrWhiteSpace(display))
        {
            display = id[(id.IndexOf(':', StringComparison.Ordinal) + 1)..];
        }

        return new Author(id, display, Idp(id), Verified: false);
    }

    private static string Idp(string principalId) =>
        principalId[..principalId.IndexOf(':', StringComparison.Ordinal)];

    /// <summary>
    /// Accepts either an already-formed project key or a git remote URL, and returns the
    /// normalized key. SPEC.md §3.3 requires two agents on the same repository to derive
    /// an identical key, so every entry point funnels through here.
    /// </summary>
    public static string ResolveProject(string input)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input);
        var value = input.Trim();

        if (value.StartsWith("git:", StringComparison.Ordinal)
            || value.StartsWith("proj:", StringComparison.Ordinal)
            || value.StartsWith("m365:", StringComparison.Ordinal))
        {
            return ProjectKey.Validate(value);
        }

        return ProjectKey.FromGitRemote(value);
    }
}
