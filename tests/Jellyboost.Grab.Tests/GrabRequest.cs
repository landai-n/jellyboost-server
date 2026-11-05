using System.Text.Json.Nodes;

namespace Jellyboost.Grab.Tests;

/// <summary>One request the fake received.</summary>
/// <param name="Method">GET, POST, PATCH, DELETE.</param>
/// <param name="Path">The path.</param>
/// <param name="Query">The query without the question mark.</param>
/// <param name="Auth">The Authorization header.</param>
/// <param name="Body">The body.</param>
public sealed record GrabRequest(string Method, string Path, string Query, string? Auth, string Body)
{
    /// <summary>Gets the route, for example <c>POST /titles/3/search</c>.</summary>
    public string Route => Method + " " + Path;

    /// <summary>Gets the body as JSON.</summary>
    public JsonNode? Json => string.IsNullOrEmpty(Body) ? null : JsonNode.Parse(Body);
}
