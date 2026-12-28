using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.UI;

namespace Archi.Revit.Engine;

public static class Entry
{
    sealed record Operation(string Name, Field[] Fields, Func<UIApplication, Args, JsonNode> Do);

    /// <summary>What every request carries besides the fields of its operation.</summary>
    static readonly Field[] Envelope = [new("op", Kind.Text, "Action"), new("id", Kind.Any, "Request number") { Optional = true, None = true }, new("wait_ms", Kind.Any, "How long to wait") { Optional = true, None = true }];
    /// <summary>Asked for by <see cref="Project.Named"/>, which also tells what files there are to choose from.</summary>
    static readonly Field Document = new("document", Kind.Text, "File: name or path") { Optional = true };
    static readonly Field Path = new("path", Kind.Text, "Full path to the file");

    static readonly Operation[] Operations =
    [
        new("status", [], (app, a) => Project.Status(app)),
        new("commands", [], (app, a) => new JsonArray(Command.All.Select(c => (JsonNode)c.Describe()).ToArray())),
        new("run", [Document, .. Batch.Fields], (app, a) => Screen.Keep(app, () => Batch.Run(Project.Named(app, a), a))),
        new("survey", [Document], (app, a) => Survey.Take(Project.Named(app, a))),
        new("find", [Document, new("request", Kind.Any, "What to search for") { Optional = true }], (app, a) => Query.Find(Project.Named(app, a), a.Json["request"])),
        new("read", [Document, new("ids", Kind.Texts, "Wall ids") { Optional = true }], (app, a) => Reader.Read(Project.Named(app, a), a)),
        new("table", [Document, new("schedule", Kind.Text, "Schedule"), new("offset", Kind.Number, "How many rows to skip") { Optional = true, Whole = true, Min = 0, Max = int.MaxValue },
            new("limit", Kind.Number, "How many to return, 200 without it") { Optional = true, Whole = true, Min = 1, Max = 2000 }], (app, a) => ScheduleKind.Table(Project.Named(app, a), a)),
        new("view", [Document, .. Picture.Fields], (app, a) => Screen.Keep(app, () => Picture.Take(Project.Named(app, a), a))),
        new("file.new", [Path, new("template", Kind.Text, ".rte template") { Optional = true }, new("show", Kind.Bool, "Show on screen") { Optional = true }], Project.New),
        new("file.open", [Path], Project.Open),
        new("file.save", [Document], Project.Save),
        new("file.close", [Document, new("discard", Kind.Bool, "Without saving") { Optional = true }], Project.Close),
    ];

    public static string Handle(UIApplication app, string request)
    {
        var r = JsonNode.Parse(request)!.AsObject();
        var reply = new JsonObject { ["id"] = r["id"]?.ToString() };
        var asked = new List<string>();
        // Numbers are written with a point on every computer, whatever its regional settings are.
        var regional = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            var op = r["op"]?.ToString();
            var operation = Operations.FirstOrDefault(o => o.Name == op) ?? throw new Refusal("bad_request", $"There is no action '{op}'", "op");
            var args = Args.Check(r, [.. Envelope, .. operation.Fields], "");
            Journal.Watch(app.Application);
            Screen.Unattended(app, asked);
            Journal.Inside = true;
            try { reply["result"] = Screen.Answering(app, asked, () => operation.Do(app, args)); }
            finally
            {
                Journal.Inside = false;
                Screen.Worked();
            }
            reply["ok"] = true;
        }
        catch (Refusal e) { reply["ok"] = false; reply["error"] = e.ToJson(); }
        catch (Autodesk.Revit.Exceptions.ApplicationException e) { reply["ok"] = false; reply["error"] = new Refusal("revit_refused", e.Message).ToJson(); }
        finally { CultureInfo.CurrentCulture = regional; }
        if (asked.Count > 0) reply["asked_by_revit"] = new JsonArray(asked.Select(a => (JsonNode)a).ToArray());
        return reply.Text();
    }
}
