using System.Text.Json;

namespace Ledgent.Tests;

/// <summary>
/// Loads the language-agnostic vectors in <c>conformance/</c>. These are the shared
/// contract: a second implementation in another language must pass the same files.
/// </summary>
public static class Vectors
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static JsonElement Load(string fileName)
    {
        var path = Path.Combine(Root(), fileName);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"conformance vector '{fileName}' not found", path);
        }

        using var stream = File.OpenRead(path);
        return JsonDocument.Parse(stream).RootElement.Clone();
    }

    public static IEnumerable<object[]> Cases(string fileName, string arrayProperty = "cases")
    {
        var root = Load(fileName);
        var index = 0;
        foreach (var element in root.GetProperty(arrayProperty).EnumerateArray())
        {
            var name = element.TryGetProperty("name", out var n)
                ? n.GetString()!
                : $"{arrayProperty}[{index}]";
            yield return [new Case(name, element)];
            index++;
        }
    }

    public static string? Str(this JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetString()
            : null;

    public static bool Flag(this JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.True;

    public static string[] Strings(this JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Select(e => e.GetString()!).ToArray()
            : [];

    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir, "conformance");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
        }

        throw new DirectoryNotFoundException(
            $"could not locate the conformance directory from {AppContext.BaseDirectory}");
    }

    /// <summary>
    /// A single vector case. xUnit prints <see cref="ToString"/> for the test name, so a
    /// failure names the case rather than an index.
    /// </summary>
    public sealed record Case(string Name, JsonElement Data)
    {
        public override string ToString() => Name;
    }
}
