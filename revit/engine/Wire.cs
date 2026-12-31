using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Archi.Revit.Engine;

/// <summary>A refusal the agent can act on: a stable code, plain words and the exact place in the request.</summary>
sealed class Refusal(string code, string message, string? where = null, JsonNode? details = null) : Exception(message)
{
    public string Code => code;
    public string? At => where;
    /// <summary>What else in the same request was refused. It may follow from this one.</summary>
    public IReadOnlyList<Refusal> Others { get; init; } = [];
    /// <summary>The first of them with the rest: whoever asks should not learn of them one by one.</summary>
    public static Refusal Together(IReadOnlyList<Refusal> all) => all.Count == 1 ? all[0] : new(all[0].Code, all[0].Message, all[0].At, all[0].ToJson()["details"]?.DeepClone()) { Others = all.Skip(1).ToList() };
    /// <summary>The same about an element that the request did not name itself.</summary>
    public Refusal About(string element, string at) => new(code, $"'{element}', built anew along with what is being changed: {Message}", at, details?.DeepClone());
    /// <summary>The same with a place in the request, when it was refused deep inside, where the place is not known.</summary>
    public Refusal Within(string at) => where is not null ? this : new(code, Message, at, details?.DeepClone());
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["code"] = code, ["message"] = Message };
        if (where is not null) o["where"] = where;
        if (details is not null) o["details"] = details.DeepClone();
        if (Others.Count > 0) o["also_refused"] = new JsonArray(Others.Select(r => (JsonNode)r.ToJson()).ToArray());
        return o;
    }
}

static class Wire
{
    static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public static string Text(this JsonNode node) => node.ToJsonString(Plain);
    /// <summary>Readable numbers in replies; comparisons use the raw ones.</summary>
    public static double Tidy(double x) => Math.Round(x, 4) + 0.0;
}
