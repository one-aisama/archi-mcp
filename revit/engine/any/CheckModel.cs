using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>Looks for what is usually wrong in a model. Changes nothing.</summary>
sealed class CheckModel : EditCommand
{
    const string Duplicates = "duplicates", Hosts = "doors_and_windows", Rooms = "rooms", Tops = "walls_to_slab", Mirrored = "mirrored";
    static readonly string[] Checks = [Duplicates, Hosts, Rooms, Tops, Mirrored];

    public override string Name => "check.model";
    public override string Group => "checks";
    public override string Title => "Model health: duplicates, doors and windows outside walls, rooms not enclosed, walls not reaching the slab, mirrored families. Changes nothing";
    public override string Synonyms => "identical elements stacked on top of each other, why does the window not cut the wall, "
        + "check model, model errors, duplicates, elements on top of each other, "
        + "room not enclosed, warnings, model health, window does not cut the wall, "
        + "windows float in the air, walls do not reach the slab, quality check, window outside wall";
    public override Field[] Fields =>
    [
        new("checks", Kind.Texts, "What to check: duplicates, doors_and_windows, rooms, walls_to_slab, mirrored. Not named: everything") { Optional = true },
        new("gap_mm", Kind.Number, "walls_to_slab: gap to the slab above from which to report, mm; 10 without it") { Optional = true, Min = 1, Max = 100000 },
        new("limit", Kind.Number, "How many elements to name in each line, 20 without it") { Optional = true, Whole = true, Min = 1, Max = 1000 },
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var asked = a.Has("checks") ? a.Texts("checks").ToArray() : Checks;
        if (asked.FirstOrDefault(c => !Checks.Contains(c)) is { } unknown) throw new Refusal("bad_args", $"There is no check '{unknown}'. Available: {string.Join(", ", Checks)}", a.Where("checks"));
        int limit = a.Has("limit") ? (int)a.Number("limit") : 20;
        void Report(string check, string what, IReadOnlyList<(Element Element, string Note)> found)
        {
            var row = new JsonObject
            {
                ["check"] = check, ["what"] = what, ["count"] = found.Count,
                ["elements"] = new JsonArray(found.Take(limit).Select(f => (JsonNode)(f.Note.Length == 0 ? $"{work.Words(f.Element)} ({f.Element.UniqueId})" : $"{work.Words(f.Element)} ({f.Element.UniqueId}): {f.Note}")).ToArray()),
            };
            if (found.Count > limit) row["more"] = found.Count - limit;
            edit.Row(row);
        }
        IEnumerable<T> All<T>() where T : Element => new FilteredElementCollector(doc).OfClass(typeof(T)).Cast<T>();
        var instances = All<FamilyInstance>().Where(f => f.SuperComponent is null).ToList();

        if (asked.Contains(Duplicates))
        {
            // Everything that stands in the model by itself. What fills a curtain wall and what covers a pipe goes with its owner; rooms have a check of their own.
            // Sheets, views and schedules are of a category of the model for Revit, and all sheets of one size fill the same box.
            static bool Apart(Element e) => e is View or CurveElement or DatumPlane or SpatialElement or SpatialElementTag or Autodesk.Revit.DB.Group or AssemblyInstance or Opening or Panel or Mullion or CurtainGridLine or InsulationLiningBase
                or FamilyInstance { SuperComponent: not null } or FamilyInstance { Host: Wall { WallType.Kind: WallKind.Curtain } } || e.Category is not { CategoryType: CategoryType.Model };
            var copies = new FilteredElementCollector(doc).WhereElementIsNotElementType().Where(e => !e.ViewSpecific && !Apart(e) && work.Things.Has(e)).Select(e => (Element: e, Key: Sign(e))).Where(x => x.Key is not null).GroupBy(x => x.Key!)
                .Where(g => g.Count() > 1).SelectMany(g => g.Skip(1).Select(x => (x.Element, $"repeats {work.Words(g.First().Element)} ({g.First().Element.UniqueId})"))).ToList();
            Report(Duplicates, "Of the same type in the same place: any model elements except rooms, lines, curtain panels and mullions", copies);
        }
        if (asked.Contains(Hosts))
        {
            var openings = instances.Where(f => f.Category?.BuiltInCategory is BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows).ToList();
            Report(Hosts, "Doors and windows without the wall or roof in which they stand", openings.Where(f => f.Host is not (Wall or RoofBase)).Select(f => ((Element)f, f.Host is null ? "is not hosted by anything" : $"is hosted by '{f.Host.Name}'")).ToList());
            Report(Hosts, "Stand in a wall but do not cut it", openings.Where(f => f.Host is Wall { WallType.Kind: not WallKind.Curtain } && ElementKind.For(f) is { } kind && !kind.Works(work, f)).Select(f => ((Element)f, "")).ToList());
        }
        if (asked.Contains(Rooms))
        {
            var rooms = All<SpatialElement>().Where(r => r is Room or Area or Autodesk.Revit.DB.Mechanical.Space).ToList();
            Report(Rooms, "Not placed (exist only in the table)", rooms.Where(r => r.Location is null).Select(r => ((Element)r, "")).ToList());
            Report(Rooms, "Placed but without area: not enclosed or a second one in the same boundary", rooms.Where(r => r.Location is not null && r.Area <= 0).Select(r => ((Element)r, r.Level?.Name ?? "")).ToList());
        }
        if (asked.Contains(Tops)) Report(Tops, "Walls whose top is below the floor or roof above them", Short(doc, a.Has("gap_mm") ? a.Number("gap_mm") : 10));
        if (asked.Contains(Mirrored))
            Report(Mirrored, "Mirrored families: in schedules and at the factory this is a different product", instances.Where(f => f.Mirrored).OrderBy(f => f.Symbol.FamilyName, StringComparer.CurrentCulture).Select(f => ((Element)f, f.Symbol.FamilyName)).ToList());
    }

    /// <summary>Type, place and size to a millimetre. Two elements with the same are one laid over the other.</summary>
    static string? Sign(Element e)
    {
        if (e.get_BoundingBox(null) is not { } box) return null;
        string At(XYZ p) => $"{Math.Round(p.X.Mm())},{Math.Round(p.Y.Mm())},{Math.Round(p.Z.Mm())}";
        var place = e.Location switch
        {
            LocationPoint p => At(p.Point),
            LocationCurve { Curve.IsBound: true } c => string.Join(";", new[] { At(c.Curve.GetEndPoint(0)), At(c.Curve.GetEndPoint(1)) }.Order(StringComparer.Ordinal)) + ";" + At(c.Curve.Evaluate(0.5, true)),
            _ => "",
        };
        // Two floors of different outlines may fill the same box.
        var area = Math.Round(UnitUtils.ConvertFromInternalUnits(e.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED)?.AsDouble() ?? 0, UnitTypeId.SquareMeters), 2);
        return $"{e.Category.Id.Value}|{e.GetTypeId().Value}|{e.DesignOption?.Id.Value}|{place}|{At(box.Min)}|{At(box.Max)}|{area}";
    }

    /// <summary>Walls with a floor or a roof over their middle that they do not reach. A wall that ends inside a slab or at its top has reached it: what is over the slab is not its business.</summary>
    static List<(Element, string)> Short(Document doc, double gap)
    {
        var slabs = new FilteredElementCollector(doc).OfClass(typeof(Floor)).Cast<Element>().Concat(new FilteredElementCollector(doc).OfClass(typeof(RoofBase)))
            .Select(e => (Element: e, Box: e.get_BoundingBox(null), Bodies: new Lazy<List<Solid>>(() => Plan.Bodies(e).ToList()))).Where(s => s.Box is not null).ToList();
        var found = new List<(Element, string, double)>();
        foreach (var wall in new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>())
        {
            if (wall.WallType.Kind == WallKind.Curtain || wall.StackedWallOwnerId != ElementId.InvalidElementId) continue;
            if (wall.Location is not LocationCurve { Curve.IsBound: true } place || wall.get_BoundingBox(null) is not { } box) continue;
            var (middle, top) = (place.Curve.Evaluate(0.5, true), box.Max.Z);
            double nearest = double.MaxValue;
            foreach (var s in slabs)
            {
                if (middle.X < s.Box!.Min.X || middle.X > s.Box.Max.X || middle.Y < s.Box.Min.Y || middle.Y > s.Box.Max.Y || s.Box.Max.Z < top - gap.Ft()) continue;
                // Vertical lines through the body come in pairs: where the slab begins and where it ends.
                var heights = Plan.Heights(s.Bodies.Value, middle).Order().ToList();
                for (int i = 0; i + 1 < heights.Count; i += 2)
                    if (heights[i + 1] >= top - gap.Ft()) nearest = Math.Min(nearest, heights[i]);
            }
            if (nearest < double.MaxValue && (nearest - top).Mm() > gap) found.Add((wall, $"{Math.Round((nearest - top).Mm())} mm short", nearest - top));
        }
        return found.OrderByDescending(f => f.Item3).Select(f => (f.Item1, f.Item2)).ToList();
    }
}
