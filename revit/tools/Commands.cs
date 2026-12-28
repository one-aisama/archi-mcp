using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Writes down the commands of an engine just built, a line for each. Revit is not started: to describe a command its libraries are enough.
/// What an agent could not be shown is named, and the list counts as failed. Usage: Commands [engine] [file to write] [folders with the libraries the engine needs]
/// </summary>
static class Commands
{
    /// <summary>A title is one line of a list, in characters: what does not fit into it belongs to the fields.</summary>
    const int Line = 200;
    /// <summary>What the server can show at once, in bytes: LIMIT in crates/mcp/src/reply.rs without the hints beside it.</summary>
    const int Reply = 19_000;

    static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture; // as the engine does itself in Revit
        const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        AssemblyLoadContext.Default.Resolving += (context, wanted) =>
            args[2..].Select(folder => Path.Combine(folder, wanted.Name + ".dll")).FirstOrDefault(File.Exists) is { } file ? context.LoadFromAssemblyPath(file) : null;
        var command = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(args[0])).GetType("Archi.Revit.Engine.Command", true)!;
        var describe = command.GetMethod("Describe", any)!;
        var plain = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var all = ((Array)command.GetProperty("All", any)!.GetValue(null)!).Cast<object>().Select(c => (JsonObject)describe.Invoke(c, null)!)
            .OrderBy(c => c["name"]!.ToString(), StringComparer.Ordinal).ToList();
        File.WriteAllText(args[1], "[\n" + string.Join(",\n", all.Select(c => c.ToJsonString(plain))) + "\n]\n");
        Console.WriteLine($"{all.Count} commands in {args[1]}");

        // What is common to all titles of a sort is not what its author has written.
        string Title(JsonObject c) => c["title"]!.ToString().Replace("Create: ", "").Replace("Change only what is named: ", "");
        int Bytes(string of) => Encoding.UTF8.GetByteCount(of);
        var told = all.Select(c => (Name: $"{c["name"]}", Group: $"{c["group"]}", Title: Title(c), Whole: Bytes(c["args"]!.ToJsonString(plain) + c["title"]))).ToList();
        // Making and changing are one line of a group.
        var groups = told.Where(c => !c.Name.EndsWith(".change")).GroupBy(c => c.Group).Select(g => (Name: g.Key, Whole: g.Sum(c => Bytes(c.Name + c.Title) + 60)));
        var wrong = told.Where(c => c.Title.Length > Line).Select(c => $"{c.Name}: a title of {c.Title.Length} characters, a line has {Line}")
            .Concat(told.Where(c => c.Whole > Reply).Select(c => $"{c.Name}: its fields take {c.Whole} bytes, a reply has {Reply}"))
            .Concat(groups.Where(g => g.Whole > Reply).Select(g => $"'{g.Name}': the list of the group takes {g.Whole} bytes, a reply has {Reply}")).ToList();
        foreach (var line in wrong) Console.WriteLine("too long  " + line);
        return wrong.Count == 0 ? 0 : 1;
    }
}
