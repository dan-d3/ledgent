using System.Text.RegularExpressions;
using Ledgent.Core.Model;

namespace Ledgent.Core;

/// <summary>
/// Project key normalization. SPEC.md §3.3.
///
/// Two agents on the same repository must derive an identical key, so every comparison
/// and every stored key goes through here.
/// </summary>
public static partial class ProjectKey
{
    [GeneratedRegex(@"^[a-z0-9-]{1,48}$", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern { get; }

    [GeneratedRegex(@"^[a-z0-9.-]{1,253}$", RegexOptions.CultureInvariant)]
    private static partial Regex AuthorityPattern { get; }

    [GeneratedRegex(@"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex GuidPattern { get; }

    /// <summary>
    /// Normalizes a git remote URL to <c>git:host/owner/repo</c>.
    /// Scheme, credentials and port are discarded; a <c>.git</c> suffix is removed;
    /// host, owner and repo are lowercased.
    /// </summary>
    public static string FromGitRemote(string remoteUrl)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl))
        {
            throw new LedgentException(
                ErrorCode.ProjectUnknown, "git remote URL is empty", "project");
        }

        var (host, path) = SplitRemote(remoteUrl.Trim());

        host = StripPort(host).ToLowerInvariant();
        if (host.Length == 0)
        {
            throw new LedgentException(
                ErrorCode.ProjectUnknown, $"no host in git remote '{remoteUrl}'", "project");
        }

        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4];
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
        {
            throw new LedgentException(
                ErrorCode.ProjectUnknown,
                $"git remote '{remoteUrl}' has no owner/repo path",
                "project");
        }

        if (segments.Length > 2)
        {
            // SPEC.md §3.3 defines exactly host/owner/repo. Nested groups (GitLab
            // subgroups, Azure DevOps project paths) do not fit, and silently dropping
            // or joining segments would let two agents on the same repository derive
            // different keys — the one failure §3.3 exists to prevent. Rejecting is the
            // honest behaviour until the spec says what to do. Tracked as a spec gap in
            // conformance/project-keys.json.
            throw new LedgentException(
                ErrorCode.ProjectUnknown,
                $"git remote '{remoteUrl}' has {segments.Length} path segments; "
                    + "SPEC.md 0.1 defines only host/owner/repo. Configure an explicit "
                    + "proj: key for this repository.",
                "project");
        }

        var owner = segments[0].ToLowerInvariant();
        var repo = segments[1].ToLowerInvariant();
        return $"git:{host}/{owner}/{repo}";
    }

    /// <summary>
    /// Validates an already-formed project key, returning it unchanged. Accepts
    /// <c>git:</c> and <c>proj:</c> keys; <c>m365:</c> is an alias that must be resolved
    /// to a <c>proj:</c> key by configuration before storage (§3.3).
    /// </summary>
    public static string Validate(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new LedgentException(ErrorCode.ProjectUnknown, "project key is empty", "project");
        }

        key = key.Trim();

        if (key.StartsWith("git:", StringComparison.Ordinal))
        {
            var segments = key[4..].Split('/', StringSplitOptions.None);
            if (segments.Length != 3 || segments.Any(s => s.Length == 0))
            {
                throw new LedgentException(
                    ErrorCode.ProjectUnknown,
                    $"git key must be git:host/owner/repo, got '{key}'",
                    "project");
            }

            if (key != key.ToLowerInvariant())
            {
                throw new LedgentException(
                    ErrorCode.ProjectUnknown, $"git key must be lowercase, got '{key}'", "project");
            }

            return key;
        }

        if (key.StartsWith("proj:", StringComparison.Ordinal))
        {
            var segments = key[5..].Split('/', StringSplitOptions.None);
            if (segments.Length != 2)
            {
                throw new LedgentException(
                    ErrorCode.ProjectUnknown,
                    $"proj key must be proj:authority/slug, got '{key}'",
                    "project");
            }

            if (!AuthorityPattern.IsMatch(segments[0]))
            {
                throw new LedgentException(
                    ErrorCode.ProjectUnknown,
                    $"'{segments[0]}' is not a DNS-style authority (lowercase)",
                    "project");
            }

            if (!SlugPattern.IsMatch(segments[1]))
            {
                throw new LedgentException(
                    ErrorCode.ProjectUnknown,
                    $"'{segments[1]}' is not a valid slug ([a-z0-9-], 1-48 chars)",
                    "project");
            }

            return key;
        }

        if (key.StartsWith("m365:", StringComparison.Ordinal))
        {
            if (!GuidPattern.IsMatch(key[5..]))
            {
                throw new LedgentException(
                    ErrorCode.ProjectUnknown, $"m365 alias must carry a GUID, got '{key}'", "project");
            }

            // §3.3: the alias is accepted at the edge but is not canonical in storage.
            // A tenant-scoped opaque id would make canon unportable if the group were
            // ever recreated, so configuration must map it to a proj: key first.
            throw new LedgentException(
                ErrorCode.ProjectUnknown,
                $"'{key}' is an alias and is not canonical in storage; map it to a "
                    + "proj:authority/slug key in .ledgent/config.json",
                "project");
        }

        throw new LedgentException(
            ErrorCode.ProjectUnknown,
            $"project key must start with 'git:' or 'proj:', got '{key}'",
            "project");
    }

    private static (string Host, string Path) SplitRemote(string remote)
    {
        // scp-like syntax: [user@]host:path
        if (!remote.Contains("://", StringComparison.Ordinal))
        {
            var colon = remote.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0)
            {
                throw new LedgentException(
                    ErrorCode.ProjectUnknown,
                    $"'{remote}' is not a recognizable git remote",
                    "project");
            }

            return (StripCredentials(remote[..colon]), remote[(colon + 1)..]);
        }

        var schemeEnd = remote.IndexOf("://", StringComparison.Ordinal) + 3;
        var rest = remote[schemeEnd..];
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        if (slash < 0)
        {
            throw new LedgentException(
                ErrorCode.ProjectUnknown, $"git remote '{remote}' has no path", "project");
        }

        return (StripCredentials(rest[..slash]), rest[slash..]);
    }

    private static string StripCredentials(string authority)
    {
        var at = authority.LastIndexOf('@');
        return at >= 0 ? authority[(at + 1)..] : authority;
    }

    private static string StripPort(string host)
    {
        var colon = host.LastIndexOf(':');
        return colon >= 0 ? host[..colon] : host;
    }
}
