using System.Text.Json;
using Jellyboost.Grab;
using Jellyboost.Services.Api;
using Jellyfin.Extensions.Json;
using Xunit;
using Xunit.Abstractions;

namespace Jellyboost.Services.Tests;

/// <summary>
/// Checks the examples of the jellyboost-grab contract (<c>contract/*.json</c> of the repository pinned in <c>jellyboost/grab.ref</c>)
/// against the models of <see cref="GrabClient"/>. A fixture is <c>{"request": {"method", "path"}, "response": {"status", "body"}}</c>.
/// Set <c>JELLYBOOST_GRAB_CONTRACT_DIR</c> to the folder; without it the test says so and does nothing.
/// </summary>
public class ContractTests
{
    public const string Variable = "JELLYBOOST_GRAB_CONTRACT_DIR";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly ITestOutputHelper _output;

    public ContractTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// The other direction: what Jellyboost's service endpoints write, serialized the way Jellyfin serializes controller
    /// results, has the same keys as the contract's examples (camelCase, not Jellyfin's PascalCase).
    /// </summary>
    [Fact]
    public void TheServiceEndpoints_WriteTheKeysOfTheExamples()
    {
        var dir = Environment.GetEnvironmentVariable(Variable);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            _output.WriteLine($"SKIPPED: {Variable} is not set to a folder.");
            return;
        }

        var checkedAny = false;
        foreach (var file in Directory.GetFiles(dir, "jellyboost-*.json").Order())
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var path = doc.RootElement.GetProperty("request").GetProperty("path").GetString()!.Split('?')[0];
            var response = doc.RootElement.GetProperty("response");
            Type? type = path switch
            {
                "/Jellyboost/Services/Library" => typeof(JellyboostLibraryPage),
                "/Jellyboost/Services/Languages" => typeof(JellyboostServiceLanguages),
                _ => null,
            };
            if (type is null || response.GetProperty("status").GetInt32() != 200)
            {
                continue;
            }

            var body = response.GetProperty("body");
            var written = JsonSerializer.SerializeToElement(body.Deserialize(type, JsonDefaults.Options), type, JsonDefaults.Options);
            AssertSameKeys(body, written, Path.GetFileName(file));
            checkedAny = true;
        }

        Assert.True(checkedAny, "no Library or Languages example in " + dir);
    }

    private static void AssertSameKeys(JsonElement expected, JsonElement actual, string where)
    {
        if (expected.ValueKind == JsonValueKind.Object)
        {
            Assert.True(actual.ValueKind == JsonValueKind.Object, $"{where}: expected an object");
            foreach (var p in expected.EnumerateObject())
            {
                // Jellyfin leaves out null values; a key the example has as null may be absent
                if (!actual.TryGetProperty(p.Name, out var value))
                {
                    Assert.True(p.Value.ValueKind == JsonValueKind.Null, $"{where}: missing key {p.Name}");
                    continue;
                }

                AssertSameKeys(p.Value, value, where + "." + p.Name);
            }
        }
        else if (expected.ValueKind == JsonValueKind.Array && expected.GetArrayLength() > 0 && actual.ValueKind == JsonValueKind.Array)
        {
            AssertSameKeys(expected[0], actual[0], where + "[0]");
        }
    }

    [Fact]
    public void TheExamplesOfJellyboostGrab_ReadIntoTheModelsOfTheClient()
    {
        var dir = Environment.GetEnvironmentVariable(Variable);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            _output.WriteLine($"SKIPPED: {Variable} is not set to a folder (the CI sets it to contract/ of jellyboost-grab at the commit of grab.ref).");
            return;
        }

        var files = Directory.GetFiles(dir, "*.json").Order().ToList();
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var request = doc.RootElement.GetProperty("request");
            var response = doc.RootElement.GetProperty("response");
            if (response.GetProperty("status").GetInt32() != 200 || !response.TryGetProperty("body", out var body))
            {
                continue;
            }

            var route = request.GetProperty("method").GetString() + " " + request.GetProperty("path").GetString()!.Split('?')[0];
            var type = TypeOf(route);
            if (type is null)
            {
                _output.WriteLine($"{Path.GetFileName(file)}: {route} is not read by Jellyboost");
                continue;
            }

            var read = body.ValueKind == JsonValueKind.Array
                ? body.EnumerateArray().Select(e => e.Deserialize(type, Web)).ToList()
                : [body.Deserialize(type, Web)];
            Assert.All(read, item => Assert.NotNull(item));
            _output.WriteLine($"{Path.GetFileName(file)}: {route} read as {type.Name}");
        }
    }

    private static Type? TypeOf(string route)
    {
        var parts = route.Split(' ', 2);
        var segments = parts[1].Trim('/').Split('/');
        return (parts[0], segments) switch
        {
            ("GET", ["health"]) => typeof(GrabHealth),
            ("GET", ["titles"]) => typeof(GrabTitleSummary),
            ("GET", ["titles", _]) or ("POST", ["titles"]) or ("PATCH", ["titles", _]) => typeof(GrabTitle),
            ("GET", ["titles", _, "files"]) => typeof(GrabFileSummary),
            ("POST", ["titles", _, "search"]) => typeof(GrabSearch),
            ("POST", ["lookup"]) => typeof(GrabLookupItem),
            ("GET", ["downloads"]) => typeof(GrabDownload),
            _ => null,
        };
    }
}
