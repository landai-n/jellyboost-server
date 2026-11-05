using System.Text.Json;
using Jellyboost.Grab;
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
