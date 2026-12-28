using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Steel;
using CA = Autodesk.AdvanceSteel.CADAccess;
using CT = Autodesk.AdvanceSteel.ConstructionTypes;
using G = Autodesk.AdvanceSteel.Geometry;
using M = Autodesk.AdvanceSteel.Modelling;

namespace Archi.Revit.Engine;

/// <summary>
/// Bolts, anchors or studs in straight rows. Three of their centres tell all of it: a corner one, the last one of its row
/// and the last one of its column.
/// </summary>
sealed record SteelGrid(XYZ First, XYZ X, XYZ Y, int InRow, int InColumn, double StepX, double StepY)
{
    public XYZ RowEnd => First + X * StepX * (InRow - 1);
    public XYZ ColumnEnd => First + Y * StepY * (InColumn - 1);
    public XYZ Middle => (RowEnd + ColumnEnd) / 2;
    public XYZ Normal => X.CrossProduct(Y).Normalize();
    public IEnumerable<XYZ> Centres => Enumerable.Range(0, InRow).SelectMany(i => Enumerable.Range(0, InColumn).Select(j => First + X * StepX * i + Y * StepY * j));

    public static Field[] Fields(string one, string many) =>
    [
        Field.Numbers("first_mm", 3, $"Center of the {one} in the corner of the group [x, y, z], mm") with { Moves = true },
        Field.Numbers("row_end_mm", 3, $"Center of the last one in its row, mm. Not needed when there is one in a row") with { Optional = true, None = true, Moves = true },
        Field.Numbers("column_end_mm", 3, "Center of the last one in the cross row from the same corner, mm. Not needed when there is one row") with { Optional = true, None = true, Moves = true },
        new("in_row", Kind.Number, $"Number of {many} in a row") { Whole = true, Min = 1, Max = 200, Optional = true, Otherwise = 1 },
        new("rows", Kind.Number, "Number of rows") { Whole = true, Min = 1, Max = 200, Optional = true, Otherwise = 1 },
    ];
    public static readonly string[] Names = ["first_mm", "row_end_mm", "column_end_mm", "in_row", "rows"];

    /// <param name="across">Where the bolts look when one row does not tell that: across the first plate.</param>
    public static SteelGrid Asked(Args a, XYZ? across)
    {
        var (first, row, column) = (a.Point3("first_mm"), a.Whole("in_row", 1), a.Whole("rows", 1));
        (XYZ? Way, double Step) Side(int count, string end, string number)
        {
            if (count == 1)
            {
                if (!a.Has(end) || a.Point3(end).DistanceTo(first).Mm() <= Sheet.LengthTolerance) return (null, 0);
                if (a.Named(end)) throw new Refusal("bad_args", $"The end of a row is given, but {number} is 1", a.Where(number));
                // The row was longer before, and its end goes with it.
                a.Yield(end, null);
                return (null, 0);
            }
            if (!a.Has(end)) throw new Refusal("bad_args", $"Missing: {a.Spec(end).Title}", a.Where(end));
            var way = a.Point3(end) - first;
            return way.GetLength().Mm() < count ? throw new Refusal("bad_args", "Less than a millimeter between centers", a.Where(end)) : (way.Normalize(), way.GetLength() / (count - 1));
        }
        var (x, stepX) = Side(row, "row_end_mm", "in_row");
        var (y, stepY) = Side(column, "column_end_mm", "rows");
        if (x is not null && y is not null && Math.Abs(x.DotProduct(y)) > 1e-4) throw new Refusal("bad_args", "The rows are not at a right angle", a.Where("column_end_mm"));
        if (x is null || y is null)
        {
            var normal = across ?? throw new Refusal("bad_args", "One row does not tell which way the bolts face: give a plate in parts", a.Where("rows"));
            if ((x ?? y) is { } way && Math.Abs(way.DotProduct(normal)) > 1e-4) throw new Refusal("bad_args", "The row does not run along the plate, flange or web", a.Where(x is null ? "column_end_mm" : "row_end_mm"));
            x ??= y is not null ? y.CrossProduct(normal).Normalize() : Facing(normal);
            y ??= normal.CrossProduct(x).Normalize();
        }
        return new(first, x, y, row, column, stepX, stepY);
    }

    /// <summary>Some direction across the given one, level where that is possible.</summary>
    public static XYZ Facing(XYZ normal) => (Math.Abs(normal.Z) > 0.99 ? XYZ.BasisX - normal * normal.X : XYZ.BasisZ.CrossProduct(normal)).Normalize();

    /// <summary>
    /// The same grid seen from the corner that was asked for: it has four of them and two ways to go from each. The height of
    /// the centres along the bolts is taken from the request too, because the library sets it to the face of the plates.
    /// </summary>
    public static SteelGrid Told(IReadOnlyList<XYZ> centres, XYZ x, XYZ y, JsonObject? note)
    {
        XYZ? Said(string name) => note?[name] is JsonArray p ? new(p[0]!.GetValue<double>().Ft(), p[1]!.GetValue<double>().Ft(), p[2]!.GetValue<double>().Ft()) : null;
        var normal = x.CrossProduct(y).Normalize();
        var asked = Said("first_mm");
        var corner = asked is null ? centres.OrderBy(p => p.DotProduct(x) + p.DotProduct(y)).First() : centres.MinBy(p => Across(p - asked, normal).GetLength())!;
        if (asked is not null && Across(corner - asked, normal).GetLength().Mm() > Sheet.LengthTolerance) (asked, corner) = (null, centres.OrderBy(p => p.DotProduct(x) + p.DotProduct(y)).First());
        (int Count, double Step, XYZ Way) Along(XYZ way)
        {
            var at = centres.Select(p => (p - corner).DotProduct(way)).OrderBy(Math.Abs).ToList();
            var far = at[^1];
            var count = 1 + Enumerable.Range(1, at.Count - 1).Count(i => (Math.Abs(at[i]) - Math.Abs(at[i - 1])).Mm() > 0.5);
            return (count, count > 1 ? Math.Abs(far) / (count - 1) : 0, far < 0 ? -way : way);
        }
        var (row, column) = (Along(x), Along(y));
        var swap = asked is not null && (Said("row_end_mm") is { } end ? row.Count == 1 || Math.Abs((end - asked).DotProduct(column.Way)) > Math.Abs((end - asked).DotProduct(row.Way))
            : row.Count > 1);
        if (swap) (row, column) = (column, row);
        var first = asked is null ? corner : corner + normal * (asked - corner).DotProduct(normal);
        return new(first, row.Way, column.Way, row.Count, column.Count, row.Step, column.Step);
    }
    static XYZ Across(XYZ v, XYZ normal) => v - normal * v.DotProduct(normal);

    public void Tell(JsonObject o)
    {
        o["first_mm"] = Facts.Mm(First);
        o["row_end_mm"] = InRow > 1 ? Facts.Mm(RowEnd) : null;
        o["column_end_mm"] = InColumn > 1 ? Facts.Mm(ColumnEnd) : null;
        (o["in_row"], o["rows"]) = (InRow, InColumn);
    }
}

/// <summary>What bolts and anchors have in common.</summary>
abstract class SteelScrewKind : ElementKind
{
    public override string Group => "steel";
    protected abstract GeomObjectType Type { get; }
    protected abstract (SteelElementParamType Standard, SteelElementParamType Grade, SteelElementParamType Diameter, SteelElementParamType Set) Words { get; }
    public override bool Is(Element e) => Steel.Is(e, Type);

    protected static Field Parts(string title) => new("parts", Kind.List, title) { AnyOrder = true, Item = [Field.Ref<Element>("part", "Plate, beam, column or brace", Steel.IsPart)] };
    protected static Field Diameter => new("diameter_mm", Kind.Number, "Diameter, mm: from those this standard has") { Min = 1, Max = 200 };
    protected static Field[] Catalogue(string of) =>
    [
        new("standard", Kind.Text, $"Standard of the {of}, as in Revit. If not given, the usual one for this Revit") { Optional = true, Alike = Alike },
        new("grade", Kind.Text, "Property class or steel grade") { Optional = true, Alike = Alike },
        new("set", Kind.Text, "Set of nuts and washers") { Optional = true, Alike = Alike },
    ];
    /// <summary>The library knows a word of its own and another one for people.</summary>
    static bool Alike(Work work, string asked, JsonNode got) => got.ToString().Split(" = ").Append(got.ToString()).Any(w => Work.Same(w, asked));
    protected static Field Where => new("where", Kind.Choice, "Where it is installed: site: in the field, shop: in the shop, drilled: drilled on site") { Options = Places, Optional = true,
        Otherwise = "site" };
    static readonly string[] Places = ["site", "drilled", "shop"]; // in the order of the library
    protected static Field Gap => new("hole_gap_mm", Kind.Number, "How much larger the hole is than the bolt, mm") { Min = 0, Max = 100, Optional = true };

    public override Element? Twin(Work work, Args asked)
    {
        XYZ first = asked.Point3("first_mm"), row = asked.Has("row_end_mm") ? asked.Point3("row_end_mm") : first, column = asked.Has("column_end_mm") ? asked.Point3("column_end_mm") : first;
        var middle = (row + column) / 2;
        // Along the bolts the library sets the group to the face of the plates.
        return Steel.Twin(work, this, Type == GeomObjectType.Bolt ? BuiltInCategory.OST_StructConnectionBolts : BuiltInCategory.OST_StructConnectionAnchors, asked, o =>
            o is M.ScrewBoltPattern b && Steel.Ft(b.Center) - middle is var off && (off - Steel.Way(b.Normal) * off.DotProduct(Steel.Way(b.Normal))).GetLength().Mm() < 1 && off.GetLength().Mm() < 1000);
    }

    protected static M.ScrewBoltPattern Its(Work work, Element e) => Steel.Of<M.ScrewBoltPattern>(e) ?? throw new Refusal("not_supported", $"'{work.Words(e)}' is not found in the steel library");

    protected string Said(Document doc, SteelElementParamType type, CA.FilerObject of, string key) => Steel.Both((key, Steel.Keys(doc, type, of).FirstOrDefault(k => k.Key == key).Said));

    protected JsonObject Common(Work work, Element e, M.ScrewBoltPattern b)
    {
        b.GetMidpoints(out G.Point3d[] centres);
        var o = new JsonObject
        {
            ["parts"] = new JsonArray(Held(work, b).Select(p => (JsonNode)new JsonObject { ["part"] = p.UniqueId }).ToArray()),
            ["diameter_mm"] = Wire.Tidy(b.ScrewDiameter), ["standard"] = Said(work.Doc, Words.Standard, b, b.Standard), ["grade"] = Said(work.Doc, Words.Grade, b, b.Grade),
                ["set"] = Said(work.Doc, Words.Set, b, b.BoltAssembly),
            ["hole_gap_mm"] = Wire.Tidy(b.HoleTolerance), ["where"] = Places[(int)b.AssemblyLocation],
        };
        SteelGrid.Told(centres.Select(Steel.Ft).ToList(), Steel.Way(b.XDirection), Steel.Way(b.YDirection), Note.Read(e)).Tell(o);
        return o;
    }

    protected static List<Element> Held(Work work, CT.AtomicElement b) => Steel.Held(b).Where(o => o is M.Plate or M.Beam).Select(o => Steel.Shown(work.Doc, o)).OfType<Element>().DistinctBy(x =>
        x.Id).ToList();

    protected static List<Element> Asked(Work work, Args a)
    {
        var parts = a.List("parts").Select(p => work.Get<Element>(p, "part")).DistinctBy(p => p.Id).ToList();
        Steel.Enter(work, parts, a.Where("parts"));
        return parts;
    }

    /// <summary>Across the first plate among the parts.</summary>
    protected static XYZ? Across(IEnumerable<Element> parts) => parts.Select(p => Steel.Of<M.Plate>(p)).FirstOrDefault(p => p is not null) is { } plate ? Steel.Way(plate.PlateNormal) : null;

    /// <summary>One after another: which grades there are depends on the standard, and so on.</summary>
    protected void Dress(Work work, M.ScrewBoltPattern b, Args a)
    {
        var doc = work.Doc;
        if (a.New("standard")) b.Standard = Steel.Key(doc, Words.Standard, b, a.Text("standard"), "Standard", a.Where("standard"));
        if (a.New("grade")) b.Grade = Steel.Key(doc, Words.Grade, b, a.Text("grade"), "Class", a.Where("grade"));
        else if (a.New("standard") && Steel.Keys(doc, Words.Grade, b) is { Count: > 0 } grades && grades.All(k => k.Key != b.Grade)) b.Grade = grades[0].Key;
        if (a.AnyNew("diameter_mm", "standard"))
        {
            var all = Steel.Keys(doc, Words.Diameter, b).Select(k => double.TryParse(k.Key, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0).Where(d => d > 0).Order().ToList();
            var d = a.Number("diameter_mm");
            if (all.Count > 0 && all.All(x => Math.Abs(x - d) > 1e-6)) throw new Refusal("not_found", $"This standard and class have no diameter {d} mm. There are: {string.Join(", ", all)}",
                a.Where("diameter_mm"));
            b.ScrewDiameter = d;
        }
        if (a.New("set")) b.BoltAssembly = Steel.Key(doc, Words.Set, b, a.Text("set"), "Assembly", a.Where("set"));
        else if (a.AnyNew("standard", "grade", "diameter_mm") && Steel.Keys(doc, Words.Set, b) is { Count: > 0 } sets && sets.All(k => k.Key != b.BoltAssembly)) b.BoltAssembly = sets[0].Key;
        if (a.New("hole_gap_mm")) b.setHoleTolerance(a.Number("hole_gap_mm"), true);
        if (a.New("where")) b.AssemblyLocation = (CT.AtomicElement.eAssemblyLocation)Array.IndexOf(Places, a.Text("where"));
    }

    /// <summary>Every bolt has to go through every part, otherwise it holds nothing.</summary>
    protected static void Through(Work work, M.ScrewBoltPattern b, IEnumerable<Element> parts, int all, string at)
    {
        foreach (var part in parts)
        {
            b.GetUsedMidpoints([Steel.Of<CA.FilerObject>(part)!], out G.Point3d[] used);
            if (used.Length < all) throw new Refusal("bad_args", $"Through '{work.Words(part)}' pass {used.Length} of {all}: check the centers", at);
        }
    }

    protected static void Remember(Element e, Args a) => Note.Write(e, new JsonObject(SteelGrid.Names[..3].Where(a.Has).Select(n => KeyValuePair.Create(n, (JsonNode?)a.Json[n]!.DeepClone()))));

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var (count, centres, length, grip) = Steel.Look(work.Doc, () => { var b = Its(work, e); b.GetMidpoints(out G.Point3d[] p); return (b.NumberOfScrews, p.Length, b.ScrewLength,
            b.BindingLength); });
        var due = a.Whole("in_row", 1) * a.Whole("rows", 1);
        s.Add("count", due, count, count == due && centres == due);
        s.Add("length_mm", null, Wire.Tidy(length), true);
        s.Add("grip_mm", null, Wire.Tidy(grip), true);
    }
}

sealed class SteelBoltsKind : SteelScrewKind
{
    public override string Name => "steel_bolts";
    public override string Title => "bolts in rows through plates and rolled sections; Revit makes the holes itself";
    public override string Synonyms => "bolt, bolted connection, connect with bolts, place bolts, bolt holes, bolt pattern";
    protected override GeomObjectType Type => GeomObjectType.Bolt;
    protected override (SteelElementParamType, SteelElementParamType, SteelElementParamType, SteelElementParamType) Words =>
        (SteelElementParamType.ParamBoltStandard, SteelElementParamType.ParamBoltGrade, SteelElementParamType.ParamBoltDiameter, SteelElementParamType.ParamBoltAssembly);

    public override Field[] Fields =>
    [
        Parts("What is clamped: all the parts of the stack"), .. SteelGrid.Fields("bolt", "bolts"), Diameter, .. Catalogue("bolt"), Gap, Where,
        new("turned_over", Kind.Bool, "Heads on the other side of the stack") { Optional = true, Otherwise = false },
    ];

    public override JsonObject Read(Work work, Element e) => Steel.Look(work.Doc, () =>
    {
        var b = Its(work, e);
        if (b is M.CircleScrewBoltPattern) throw new Refusal("not_supported", $"'{work.Words(e)}' is bolts in a circle, and only rows are described here");
        var o = Common(work, e, b);
        o["turned_over"] = b.IsInverted;
        return o;
    });

    public override Element Create(Work work, Args a)
    {
        var parts = Asked(work, a);
        var id = Steel.Do(work, a.At, () =>
        {
            var grid = SteelGrid.Asked(a, Across(parts));
            var b = new M.InfinitMidScrewBoltPattern(Steel.Mm(grid.Middle), Steel.Way(grid.X), Steel.Way(grid.Y)) { Nx = grid.InRow, Ny = grid.InColumn };
            if (grid.InRow > 1) b.Dx = grid.StepX.Mm();
            if (grid.InColumn > 1) b.Dy = grid.StepY.Mm();
            b.WriteToDb();
            b.Connect(parts.Select(p => Steel.Of<CA.FilerObject>(p)!).ToArray(), CT.AtomicElement.eAssemblyLocation.kOnSite);
            return b.GetUniqueId();
        });
        var made = work.Stage.Put(Steel.Made(work.Doc, id, a.At));
        // Which grades and diameters there are, the library tells only of bolts that Revit has already.
        Steel.Do(work, a.At, () =>
        {
            var b = Its(work, made);
            Dress(work, b, a);
            if (a.Flag("turned_over")) b.IsInverted = !b.IsInverted;
            Through(work, b, parts, a.Whole("in_row", 1) * a.Whole("rows", 1), a.Where("parts"));
        });
        Remember(made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        // The place and what is held are given when the bolts are made.
        if (a.AnyNew([.. SteelGrid.Names, "parts"])) return false;
        Steel.Do(work, a.At, () =>
        {
            var b = Its(work, e);
            Dress(work, b, a);
            if (a.New("turned_over")) b.IsInverted = a.Flag("turned_over");
        });
        return true;
    }
}

sealed class SteelAnchorsKind : SteelScrewKind
{
    public override string Name => "steel_anchors";
    public override string Title => "anchor bolts in rows in a base plate";
    public override string Synonyms => "anchor, foundation bolts, column anchors, holding down bolts, anchor bolts, anchors";
    protected override GeomObjectType Type => GeomObjectType.Anchor;
    protected override (SteelElementParamType, SteelElementParamType, SteelElementParamType, SteelElementParamType) Words =>
        (SteelElementParamType.ParamAnchorStandard, SteelElementParamType.ParamAnchorGrade, SteelElementParamType.ParamAnchorDiameter, SteelElementParamType.ParamAnchorAssembly);

    public override Field[] Fields =>
    [
        Parts("The plate held by the anchors"), .. SteelGrid.Fields("anchor", "anchors"), Diameter,
        Field.Mm("length_mm", "Anchor length from those this standard has", 1, 10000), .. Catalogue("anchor"), Gap, Where,
        new("turned_over", Kind.Bool, "The anchors go the opposite way. Without this, downward, and for an upright plate, where its back face looks") { Optional = true, Otherwise = false },
    ];

    static M.AnchorPattern Anchors(Work work, Element e) => (M.AnchorPattern)Its(work, e);

    public override JsonObject Read(Work work, Element e) => Steel.Look(work.Doc, () =>
    {
        var b = Anchors(work, e);
        var o = Common(work, e, b);
        (o["length_mm"], o["turned_over"]) = (Wire.Tidy(b.ScrewLength), b.IsInverted);
        return o;
    });

    public override Element Create(Work work, Args a)
    {
        var parts = Asked(work, a);
        var id = Steel.Do(work, a.At, () =>
        {
            var across = Across(parts);
            var grid = SteelGrid.Asked(a, across);
            // Up is where the nuts are: an anchor goes the other way.
            var y = grid.Normal.Z < -1e-6 ? -grid.Y : grid.Y;
            var b = new M.AnchorPattern(Steel.Mm(grid.Middle), Steel.Way(grid.X), Steel.Way(y)) { ArrangerType = Autodesk.AdvanceSteel.Arrangement.Arranger.eArrangerType.kRectangular };
            (b.Nx, b.Ny) = (grid.InRow, grid.InColumn);
            if (grid.InRow > 1) b.Dx = grid.StepX.Mm();
            if (grid.InColumn > 1) b.Dy = grid.StepY.Mm();
            b.WriteToDb();
            b.Connect(parts.Select(p => Steel.Of<CA.FilerObject>(p)!).ToArray(), CT.AtomicElement.eAssemblyLocation.kOnSite);
            return b.GetUniqueId();
        });
        var made = work.Stage.Put(Steel.Made(work.Doc, id, a.At));
        Steel.Do(work, a.At, () =>
        {
            var b = Anchors(work, made);
            Dress(work, b, a);
            Long(work, b, a);
            if (a.Flag("turned_over")) b.IsInverted = !b.IsInverted;
            Through(work, b, parts, a.Whole("in_row", 1) * a.Whole("rows", 1), a.Where("parts"));
        });
        Remember(made, a);
        return made;
    }

    static void Long(Work work, M.AnchorPattern b, Args a)
    {
        if (!a.AnyNew("length_mm", "standard", "diameter_mm")) return;
        var length = a.Number("length_mm");
        var all = Steel.Keys(work.Doc, SteelElementParamType.ParamAnchorLength,
            b).Select(k => double.TryParse(k.Key, System.Globalization.CultureInfo.InvariantCulture, out var l) ? l : 0).Where(l => l > 0).Order().ToList();
        if (all.Count > 0 && all.All(l => Math.Abs(l - length) > 1e-6)) throw new Refusal("not_found", $"There is no anchor of length {length} mm with this diameter. There are: {string.Join(", ", all)}",
            a.Where("length_mm"));
        b.ScrewLength = length;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew([.. SteelGrid.Names, "parts"])) return false;
        Steel.Do(work, a.At, () =>
        {
            var b = Anchors(work, e);
            Dress(work, b, a);
            Long(work, b, a);
            if (a.New("turned_over")) b.IsInverted = a.Flag("turned_over");
        });
        return true;
    }
}
