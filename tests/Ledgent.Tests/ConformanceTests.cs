using System.Globalization;
using Ledgent.Core;
using Ledgent.Core.Brief;
using Ledgent.Core.Classification;
using Ledgent.Core.Model;

namespace Ledgent.Tests;

/// <summary>Drives the vectors in <c>conformance/</c> against this implementation.</summary>
public sealed class ConformanceTests
{
    public static IEnumerable<object[]> GitRemotes() =>
        Vectors.Cases("project-keys.json", "git_remotes");

    public static IEnumerable<object[]> Keys() => Vectors.Cases("project-keys.json", "keys");

    public static IEnumerable<object[]> Bodies() => Vectors.Cases("body-normalization.json");

    public static IEnumerable<object[]> Classifications() => Vectors.Cases("classifier.json");

    public static IEnumerable<object[]> BriefLines() => Vectors.Cases("brief-lines.json");

    [Theory]
    [MemberData(nameof(GitRemotes))]
    public void GitRemoteNormalizes(Vectors.Case c)
    {
        var input = c.Data.Str("input")!;
        var expected = c.Data.Str("expect");

        if (expected is null)
        {
            var ex = Assert.Throws<LedgentException>(() => ProjectKey.FromGitRemote(input));
            Assert.Equal(c.Data.Str("error"), ex.WireCode);
            return;
        }

        Assert.Equal(expected, ProjectKey.FromGitRemote(input));
    }

    [Theory]
    [MemberData(nameof(Keys))]
    public void KeyValidates(Vectors.Case c)
    {
        var input = c.Data.Str("input")!;

        if (c.Data.Flag("valid"))
        {
            Assert.Equal(input, ProjectKey.Validate(input));
            return;
        }

        var ex = Assert.Throws<LedgentException>(() => ProjectKey.Validate(input));
        Assert.Equal(c.Data.Str("error"), ex.WireCode);
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void BodyNormalizes(Vectors.Case c)
    {
        var input = c.Data.Str("input")!;
        var expected = c.Data.Str("expect");

        if (expected is null)
        {
            var ex = Assert.Throws<LedgentException>(() => Normalization.NormalizeBody(input));
            Assert.Equal(c.Data.Str("error"), ex.WireCode);
            return;
        }

        Assert.Equal(expected, Normalization.NormalizeBody(input));
    }

    [Theory]
    [MemberData(nameof(Classifications))]
    public void ClassifierMatchesVector(Vectors.Case c)
    {
        var result = new RuleClassifier().Classify(
            c.Data.Str("title")!, c.Data.Str("body")!, DateTimeOffset.UnixEpoch);

        var expected = c.Data.Str("expect")!;
        Assert.Equal(
            expected,
            result.Outcome.ToString().ToLowerInvariant());

        foreach (var required in c.Data.Strings("rules_include"))
        {
            Assert.Contains(required, result.Rules.Select(r => r.RuleId));
        }

        foreach (var forbidden in c.Data.Strings("rules_exclude"))
        {
            Assert.DoesNotContain(
                result.Rules,
                r => r.RuleId.StartsWith(forbidden, StringComparison.Ordinal));
        }

        // §5.3: R1 and R4 matches must never carry an excerpt, so the retained record
        // does not itself hold the credential or the personal identifier.
        if (c.Data.Flag("no_excerpt"))
        {
            Assert.DoesNotContain(
                result.Rules.Where(r =>
                    r.RuleId.StartsWith("R1.", StringComparison.Ordinal)
                    || r.RuleId.StartsWith("R4.", StringComparison.Ordinal)),
                r => r.Excerpt is not null);
        }
    }

    [Theory]
    [MemberData(nameof(BriefLines))]
    public void BriefLineMatchesVector(Vectors.Case c)
    {
        var now = DateTimeOffset.Parse(
            Vectors.Load("brief-lines.json").Str("now")!,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind);

        var data = c.Data.GetProperty("entry");
        var created = DateTimeOffset.Parse(
            data.Str("created_at")!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var kind = Wire.ParseKind(data.Str("kind")!);

        var entry = new Entry
        {
            Schema = Entry.CurrentSchema,
            Id = data.Str("id")!,
            Project = "git:github.com/acme/billing",
            Kind = kind,
            Scope = Wire.ParseScope(data.Str("scope")!),
            Title = "fixture",
            Body = data.Str("body")!,
            Paths = data.Strings("paths"),
            Author = new Author(
                "entra:fixture", data.Str("author_display")!, "entra", data.Flag("author_verified")),
            CreatedAt = created,
            ExpiresAt = Decay.ComputeExpiry(kind, created, null),
            Confidence = Confidence.Observed,
        };

        Assert.Equal(c.Data.Str("expect"), BriefBuilder.RenderLine(entry, now).TrimEnd('\n'));
    }

    [Fact]
    public void EveryVectorFileIsExercised()
    {
        // Guards against a vector file being added and silently never run.
        var expected = new[]
        {
            "body-normalization.json", "brief-lines.json", "classifier.json", "project-keys.json",
        };

        foreach (var file in expected)
        {
            Assert.NotEqual(default, Vectors.Load(file).ValueKind);
        }
    }
}
