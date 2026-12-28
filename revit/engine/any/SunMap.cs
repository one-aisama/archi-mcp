using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Analysis;

namespace Archi.Revit.Engine;

/// <summary>Minutes of sun put on a view: in the middle of every room on a plan, before every window on a facade or in 3D.</summary>
sealed class SunMap : Job
{
    const string Usual = "Insolation, minutes";
    /// <summary>What was not looked at by then is told and not shown.</summary>
    const int Seconds = 60;

    public override string Name => "job.sun_map";
    public override string Title => "Show insolation in a view with color and numbers: in plan at the middle of rooms, on an elevation and in 3D at the windows. The display lives only while the file is open";
    public override string Synonyms => "insolation map, show insolation in color, color windows by sun, insolation on elevation, insolation on plan, insolation picture, "
        + "visualize sun in apartments, sunlight map, insolation map";
    public override Field[] Fields =>
    [
        Field.Ref<View>("view", "Plan, elevation, section or 3D"),
        new("at", Kind.Choice, "Where the number goes: rooms: at the room, windows: at each window. Not named: at rooms in plan, at windows in other views")
        {
            Options = ["rooms", "windows"], Optional = true,
        },
        new("name", Kind.Text, "Name of the display: an earlier one with the same name in this view is replaced, analysis.clear removes it") { Optional = true, Otherwise = "Insolation" },
        Field.Ref<AnalysisDisplayStyle>("style", $"Display style (analysis_style). Not named: '{Usual}': points with numbers, from blue to yellow") with { Optional = true },
        .. SunStudy.Fields,
    ];

    public override IEnumerable<JobStep> Steps(Work work, Args a, List<string> also)
    {
        var (view, clock, told, points) = (work.Get<View>(a, "view"), Stopwatch.StartNew(), new JsonObject(), new List<(XYZ At, int Minutes)>());
        var rooms = a.TextOr("at") is { } at ? at == "rooms" : view is ViewPlan;
        // A plan shows its own floor: the others would put their numbers over it.
        if (view is ViewPlan { GenLevel: { } level } && !a.Has("level") && !a.Has("elements"))
        {
            var more = (JsonObject)a.Json.DeepClone();
            more["level"] = level.UniqueId;
            a = a.With(more);
        }
        var study = new SunStudy(work, a, told, also);
        var all = study.Units.SelectMany(u => u.Rooms).ToList();
        var looked = 0;
        foreach (var one in all)
        {
            if (clock.Elapsed.TotalSeconds > Seconds) break;
            var room = rooms ? one.Room : null;
            study.Follow(one, room is null);
            looked++;
            if (one.Lights.Count == 0) continue;
            if (room is null) points.AddRange(one.Lights.Select((l, i) => (l.Middle + l.Out * (l.Depth + 50.0.Ft()), SunStudy.Longest(one.Each[i]).Min())));
            else if ((Heart.Of(room) ?? ((LocationPoint)room.Location).Point) is var p) points.Add((new(p.X, p.Y, room.Level.ProjectElevation + 1000.0.Ft()), one.Longest.Min()));
        }
        if (looked < all.Count) also.Add($"In {Seconds} s checked {looked} of {all.Count}: the rest are not in the view. Name level or elements");
        if (points.Count == 0) throw new Refusal("not_found", "Nothing to show: the selected rooms have no exterior windows", a.At);
        var style = a.TextOr("style") ?? Usual;
        if (!a.Has("style") && work.Find(Usual, typeof(AnalysisDisplayStyle)) is null)
            yield return new("analysis_style.create", new()
            {
                ["name"] = Usual, ["way"] = "markers", ["low_color"] = "#2F5DA8", ["high_color"] = "#F2B200", ["labels"] = "all", ["rounding"] = 1, ["legend"] = true,
            });
        told["shown"] = points.Count;
        (told["least_min"], told["most_min"]) = (points.Min(p => p.Minutes), points.Max(p => p.Minutes));
        yield return new(told);
        yield return new("analysis.show", new()
        {
            ["view"] = view.UniqueId, ["name"] = a.Text("name"), ["units"] = "min", ["style"] = style,
            ["about"] = $"Longest continuous sun on the worst of the days: {string.Join(", ", a.Texts("days"))}",
            ["values"] = new JsonArray(points.Select(p => (JsonNode)new JsonObject { ["at_mm"] = new JsonArray(p.At.X.Mm(), p.At.Y.Mm(), p.At.Z.Mm()), ["value"] = p.Minutes }).ToArray()),
        });
    }
}
