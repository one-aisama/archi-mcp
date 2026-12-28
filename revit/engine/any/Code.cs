using System;
using System.Collections;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>For what no command does yet: the agent writes the code, and it runs under the same rules as any other command.</summary>
sealed class RunCode : EditCommand
{
    const double Usual = 60;
    const int MostItems = 500, Deepest = 6;

    public override string Name => "code.run";
    public override string Title => "Run your own C# code for Revit when there is no ready command";
    public override string Synonyms => "script, macro, program, C# code, custom code, own code";
    public override Field[] Fields =>
    [
        new("code", Kind.Text, "Body of a C# method. Given: doc — the document, view — the view on screen or null, say(\"…\") — report. The transaction is already open. Lengths inside Revit are in feet: 100.0.Ft() from millimeters, x.Mm() back. "
            + "return gives back an element, a number, text, a point (arrives in mm) or a list of them. Files, network and windows are not available"),
        new("seconds", Kind.Number, $"After how many seconds to stop. Not named: {Usual}") { Optional = true, Min = 1, Max = 600 },
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var limit = a.Has("seconds") ? a.Number("seconds") : Usual;
        // As it was written: lines are counted from its beginning.
        var code = new AgentCode(a.Json["code"]!.GetValue<string>(), a.Where("code"));
        var clock = Stopwatch.StartNew();
        JsonNode? returned = null;
        edit.Do(Title, () =>
        {
            try
            {
                returned = code.Run(doc, work.Say, () =>
                {
                    RuntimeHelpers.EnsureSufficientExecutionStack();
                    if (clock.Elapsed.TotalSeconds > limit) throw new TimeoutException($"more than {limit} s passed");
                }, value => Plain(work, value, 0));
            }
            catch (Exception e) when (e is not Refusal)
            {
                throw new Refusal("bad_args", $"The code stopped{(AgentCode.LineOf(e) is { } line ? $" at line {line}" : "")}: {e.GetType().Name}, {e.Message}", a.Where("code"));
            }
        });
        var things = new Things(work);
        Permit(work, things, a);
        if (returned is not null) edit.Row(new JsonObject { ["returned"] = returned });
        foreach (var e in work.Watch.Added.OrderBy(i => i.Value).Select(doc.GetElement).Where(e => e is not null && things.Has(e)).ToList())
        {
            var kind = ElementKind.For(e);
            work.Saw(e, null, kind, kind?.TryRead(work, e));
            edit.Outcome.Own.Add(e.Id);
            edit.Row(new JsonObject { ["made"] = work.Words(e), ["element"] = work.NameOf(e) });
        }
    }

    /// <summary>What the code changed is known only after it ran, so the work of people is guarded then.</summary>
    static void Permit(Work work, Things things, Args a)
    {
        if (a.Flag("over_hand_changes")) return;
        var theirs = Batch.Touched(work.Doc, work.Watch.Changed).Where(e => things.Has(e) && (work.Seen(e.Id) is { } known ? !known.Ours || known.ByHand is not null : Mark.KindOf(e) is null) && IsReally(work, e)).ToList();
        if (theirs.Count > 0)
            throw new Refusal("changed_by_hand", $"The code changes what a person made or edited by hand ({theirs.Count}): {string.Join("; ", theirs.Take(5).Select(work.Words))}. It may be changed only with their permission (over_hand_changes)", a.At);
    }

    /// <summary>Revit calls views changed after almost anything, so a view counts only when its values are not the same.</summary>
    static bool IsReally(Work work, Element e) => e is not View || work.Seen(e.Id) is { Kind: { } kind, State: { } before } && !Sheet.Compare(work, kind.Fields, before, kind.TryRead(work, e) ?? []).Ok;

    /// <summary>The result as plain data: it has to outlive the code.</summary>
    static JsonNode? Plain(Work work, object? value, int depth) => value switch
    {
        null => null,
        string s => s,
        bool b => b,
        byte or short or int or long => Convert.ToInt64(value),
        float or double or decimal => Convert.ToDouble(value) is var d && double.IsFinite(d) ? Wire.Tidy(d) : value.ToString(),
        ElementId id => Plain(work, work.Doc.GetElement(id), depth),
        Element { IsValidObject: true } e => work.NameOf(e) is var name && name == e.UniqueId ? new JsonObject { ["uid"] = name, ["name"] = work.Words(e) } : name,
        XYZ p => Facts.Mm(p),
        _ when depth == Deepest => value.ToString(),
        IDictionary map => new JsonObject(map.Keys.Cast<object>().Take(MostItems).Select(k => System.Collections.Generic.KeyValuePair.Create(k is Element e ? work.Words(e) : k.ToString()!, Plain(work, map[k], depth + 1)))),
        IEnumerable many => new JsonArray(many.Cast<object?>().Take(MostItems).Select(v => Plain(work, v, depth + 1)).ToArray()),
        _ when value.GetType() is { IsPublic: false } or { Namespace: null } => new JsonObject(value.GetType().GetProperties().Select(p => System.Collections.Generic.KeyValuePair.Create(p.Name, Plain(work, p.GetValue(value), depth + 1)))),
        _ => value.ToString(),
    };
}
