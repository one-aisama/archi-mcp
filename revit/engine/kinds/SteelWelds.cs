using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Steel;
using Autodesk.AdvanceSteel.Arrangement;
using CA = Autodesk.AdvanceSteel.CADAccess;
using CT = Autodesk.AdvanceSteel.ConstructionTypes;
using G = Autodesk.AdvanceSteel.Geometry;
using M = Autodesk.AdvanceSteel.Modelling;

namespace Archi.Revit.Engine;

/// <summary>A weld along a line between steel parts.</summary>
sealed class SteelWeldKind : ElementKind
{
    public override string Name => "steel_weld";
    public override string Group => "steel";
    public override string Title => "weld along a line between steel parts";
    public override string Synonyms => "welding, weld on, weld together, weld leg size, fillet weld, welded connection, weld";
    public override bool Is(Element e) => Steel.Is(e, GeomObjectType.Weld);

    static readonly string[] Places = ["site", "drilled", "shop"]; // in the order of the library
    const M.WeldPattern.eSeamPosition Main = M.WeldPattern.eSeamPosition.kUpper, Back = M.WeldPattern.eSeamPosition.kLower;

    static Field Type(string name, string title) => new(name, Kind.Text, title) { Optional = true, Alike = (_, asked, got) => Work.Same(asked, got.ToString()) };

    public override Field[] Fields =>
    [
        new("parts", Kind.List, "What is welded, two parts or more") { AnyOrder = true, Item = [Field.Ref<Element>("part", "Plate, beam, column or brace", Steel.IsPart)] },
        new("line_mm", Kind.Contour, "Weld line by points [x, y, z], mm") { Open = true, Dims = 3, Moves = true },
        new("size_mm", Kind.Number, "Leg size, and for a butt weld the thickness, mm") { Min = 0.5, Max = 100 },
        Type("type", "Weld type, as Revit calls it. If not given, the usual one for this Revit. A refusal on a wrong word lists all the types"),
        Type("back_type", "Weld type on the back side. null: no weld there") with { None = true },
        new("back_size_mm", Kind.Number, "Its leg size, mm") { Min = 0.5, Max = 100, Optional = true, None = true },
        new("where", Kind.Choice, "Where it is welded: shop: in the shop, site: in the field") { Options = ["shop", "site"], Optional = true, Otherwise = "shop" },
    ];

    public override Element? Twin(Work work, Args asked)
    {
        var start = asked.Rows("line_mm")[0];
        return Steel.Twin(work, this, BuiltInCategory.OST_StructConnectionWelds, asked, o =>
        {
            if (o is not M.WeldLine w) return false;
            w.GetWeldPoints(out G.Point3d[] points, Main);
            return points.Any(p => Math.Abs(p.x - start[0]) < 1 && Math.Abs(p.y - start[1]) < 1 && Math.Abs(p.z - start[2]) < 1);
        });
    }

    static M.WeldLine Its(Work work, Element e) => Steel.Of<M.WeldPattern>(e) is M.WeldLine line ? line
        : throw new Refusal("not_supported", $"'{work.Words(e)}' is a weld at a point, and only lines are described here");

    static List<(int Key, string Said)> Types(Document doc, SteelElementParamType which, CA.FilerObject of)
    {
        var library = SteelModelManager.GetInstance().GetExtModelLibrary();
        return library.GetIntKeys(which, doc, [of.GetUniqueId()]).Select(k => (k, (library.GetParamDescription(which, k) ?? "").Trim())).ToList();
    }
    static string? Said(Document doc, SteelElementParamType which, M.WeldPattern w, M.WeldPattern.eSeamPosition side) =>
        (int)w.GetWeldType(side) is var type && type == 0 ? null : Types(doc, which, w).FirstOrDefault(t => t.Key == type).Said is { Length: > 0 } said ? said : type.ToString();

    static bool HasBack(M.WeldPattern w) => (int)w.GetWeldType(Back) != 0;

    public override JsonObject Read(Work work, Element e) => Steel.Look(work.Doc, () =>
    {
        var w = Its(work, e);
        w.GetWeldPoints(out G.Point3d[] points, Main);
        return new JsonObject
        {
            ["parts"] = new JsonArray(Steel.Held(w).Where(o => o is M.Plate or M.Beam).Select(o => Steel.Shown(work.Doc, o)).OfType<Element>().DistinctBy(x => x.Id).Select(p =>
                (JsonNode)new JsonObject { ["part"] = p.UniqueId }).ToArray()),
            // The library tells both ends of each piece of the line.
            ["line_mm"] = new JsonArray(points.Where((p, i) => i == 0 || p.DistanceTo(points[i - 1]) > 1e-6).Select(p => (JsonNode)Facts.Mm(Steel.Ft(p))).ToArray()), ["size_mm"] = Wire.Tidy(w.GetSeamThickness(Main)),
            ["type"] = Said(work.Doc, SteelElementParamType.ParamMainWeldType, w, Main), ["back_type"] = Said(work.Doc, SteelElementParamType.ParamDoubleWeldType, w, Back),
            ["back_size_mm"] = HasBack(w) ? Wire.Tidy(w.GetSeamThickness(Back)) : null, ["where"] = Places[(int)w.AssemblyLocation],
        };
    });

    public override Element Create(Work work, Args a)
    {
        var parts = a.List("parts").Select(p => work.Get<Element>(p, "part")).DistinctBy(p => p.Id).ToList();
        if (parts.Count < 2) throw new Refusal("bad_args", "A weld connects at least two parts", a.Where("parts"));
        Steel.Enter(work, parts, a.Where("parts"));
        var line = a.Rows("line_mm").Select(p => new XYZ(p[0].Ft(), p[1].Ft(), p[2].Ft())).ToList();
        for (int i = 1; i < line.Count; i++) if (line[i].DistanceTo(line[i - 1]).Mm() < 1) throw new Refusal("bad_args", $"Line points {i} and {i + 1} coincide", a.Where("line_mm"));
        var id = Steel.Do(work, a.At, () =>
        {
            var way = (line[1] - line[0]).Normalize();
            var w = new M.WeldLine(line.Select(Steel.Mm).ToArray(), Steel.Way(way), Steel.Way(SteelGrid.Facing(way)));
            w.WriteToDb();
            w.Connect(parts.Select(p => Steel.Of<CA.FilerObject>(p)!).ToArray(), CT.AtomicElement.eAssemblyLocation.kInShop);
            return w.GetUniqueId();
        });
        var made = work.Stage.Put(Steel.Made(work.Doc, id, a.At));
        Steel.Do(work, a.At, () => Dress(work, Its(work, made), a));
        return made;
    }

    static void Dress(Work work, M.WeldLine w, Args a)
    {
        void Set(string field, SteelElementParamType which, M.WeldPattern.eSeamPosition side)
        {
            var all = Types(work.Doc, which, w);
            var found = all.Where(t => Work.Same(t.Said, a.Text(field)) || t.Key.ToString() == a.Text(field)).ToList();
            if (found.Count == 0) throw new Refusal("not_found", $"There is no weld type '{a.Text(field)}' in Revit. There are: {string.Join("; ", all.Select(t => t.Said))}", a.Where(field));
            w.SetWeldType(side, (M.WeldPattern.eWeldType)found[0].Key);
        }
        if (a.New("type")) Set("type", SteelElementParamType.ParamMainWeldType, Main);
        if (a.AnyNew("size_mm", "type")) w.SetSeamThickness(Main, a.Number("size_mm"));
        if (a.New("back_type"))
            if (a.Has("back_type")) Set("back_type", SteelElementParamType.ParamDoubleWeldType, Back);
            else w.SetWeldType(Back, 0);
        if (a.Has("back_size_mm") && a.AnyNew("back_size_mm", "back_type"))
        {
            if (!HasBack(w)) throw new Refusal("bad_args", "There is no weld on the back side: give back_type", a.Where("back_size_mm"));
            w.SetSeamThickness(Back, a.Number("back_size_mm"));
        }
        if (a.New("where")) w.AssemblyLocation = (CT.AtomicElement.eAssemblyLocation)Array.IndexOf(Places, a.Text("where"));
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("parts", "line_mm")) return false;
        Steel.Do(work, a.At, () => Dress(work, Its(work, e), a));
        return true;
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var line = a.Rows("line_mm");
        var due = Enumerable.Range(1, line.Length - 1).Sum(i => Math.Sqrt(Enumerable.Range(0, 3).Sum(k => Math.Pow(line[i][k] - line[i - 1][k], 2))));
        var (length, back) = Steel.Look(work.Doc, () => { var w = Its(work, e); return (w.Length, HasBack(w)); });
        // The library counts both seams of a double weld.
        s.Add("length_mm", Wire.Tidy(due), Wire.Tidy(length), Math.Abs(length - due) <= Sheet.LengthTolerance || Math.Abs(length - 2 * due) <= Sheet.LengthTolerance);
    }
}

/// <summary>Studs welded to a flange or a plate, that hold the concrete poured over it.</summary>
sealed class SteelStudsKind : ElementKind
{
    public override string Name => "steel_studs";
    public override string Group => "steel";
    public override string Title => "shear studs in rows on a beam flange or on a plate";
    public override string Synonyms => "composite shear connectors, anchor studs, studs on beam, composite slab, shear studs, nelson studs, headed studs";
    public override bool Is(Element e) => Steel.Is(e, GeomObjectType.ShearStud);

    public override Field[] Fields =>
    [
        Field.Ref<Element>("on", "Beam or plate they are welded to", Steel.IsPart), .. SteelGrid.Fields("stud", "studs"),
        new("diameter_mm", Kind.Number, "Shank diameter, mm") { Min = 1, Max = 100 }, new("length_mm", Kind.Number, "Length, mm") { Min = 5, Max = 1000 },
        new("standard", Kind.Text, "Standard, as in Revit") { Optional = true }, new("grade", Kind.Text, "Grade") { Optional = true },
    ];

    static M.Connector Its(Work work, Element e) => Steel.Of<M.Connector>(e) ?? throw new Refusal("not_supported", $"'{work.Words(e)}' is not found in the steel library");

    public override JsonObject Read(Work work, Element e) => Steel.Look(work.Doc, () =>
    {
        var c = Its(work, e);
        var at = c.GetElementOrigins().Select(Steel.Ft).ToList();
        c.CS.GetCoordSystem(out _, out var x, out var y, out _);
        var o = new JsonObject
        {
            ["on"] = On(work, c)?.UniqueId, ["diameter_mm"] = Wire.Tidy(c.Diameter), ["length_mm"] = Wire.Tidy(c.Length),
            ["standard"] = c.Standard is { Length: > 0 } standard ? standard : null, ["grade"] = c.Grade is { Length: > 0 } grade ? grade : null,
        };
        SteelGrid.Told(at, Steel.Way(x), Steel.Way(y), Note.Read(e)).Tell(o);
        return o;
    });

    static Element? On(Work work, M.Connector c) => Steel.Held(c).Where(o => o is M.Plate or M.Beam).Select(o => Steel.Shown(work.Doc, o)).FirstOrDefault(x => x is not null)
        ?? Steel.Held(c).OfType<M.WeldPattern>().SelectMany(Steel.Held).Where(o => o is M.Plate or M.Beam).Select(o => Steel.Shown(work.Doc, o)).FirstOrDefault(x => x is not null);

    public override Element Create(Work work, Args a)
    {
        var on = work.Get<Element>(a, "on");
        Steel.Enter(work, [on], a.Where("on"));
        var across = Steel.IsMember(on) ? new SteelSection(work, on, a.Where("on")).Facing(a.Point3("first_mm")) : null;
        var id = Steel.Do(work, a.At, () =>
        {
            var part = Steel.Of<CT.AtomicElement>(on)!;
            var grid = SteelGrid.Asked(a, part is M.Plate plate ? Steel.Way(plate.PlateNormal) : across);
            // They stand away from what they are welded to.
            part.GetBalancepoint(out var middle, out _);
            var up = grid.Normal * ((grid.Middle - Steel.Ft(middle)).DotProduct(grid.Normal) < 0 ? -1 : 1);
            var place = new G.Matrix3d();
            place.SetCoordSystem(Steel.Mm(grid.Middle), Steel.Way(grid.X), Steel.Way(up.CrossProduct(grid.X)), Steel.Way(up));
            var c = new M.Connector();
            c.WriteToDb();
            c.Arranger = SteelCuts.Rows(grid);
            c.SetCS(place);
            c.Connect(part, place);
            return c.GetUniqueId();
        });
        var made = work.Stage.Put(Steel.Made(work.Doc, id, a.At));
        Steel.Do(work, a.At, () => Dress(work, Its(work, made), a));
        Note.Write(made, new JsonObject(SteelGrid.Names[..3].Where(a.Has).Select(n => KeyValuePair.Create(n, (JsonNode?)a.Json[n]!.DeepClone()))));
        return made;
    }

    static void Dress(Work work, M.Connector c, Args a)
    {
        if (a.New("standard")) c.Standard = Steel.Key(work.Doc, SteelElementParamType.ParamShearStudStandard, c, a.Text("standard"), "Standard", a.Where("standard"));
        if (a.New("grade")) c.Grade = Steel.Key(work.Doc, SteelElementParamType.ParamShearStudGrade, c, a.Text("grade"), "Grade", a.Where("grade"));
        if (a.AnyNew("diameter_mm", "standard")) c.Diameter = a.Number("diameter_mm");
        if (a.AnyNew("length_mm", "standard", "diameter_mm")) c.Length = a.Number("length_mm");
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew([.. SteelGrid.Names, "on"])) return false;
        Steel.Do(work, a.At, () => Dress(work, Its(work, e), a));
        return true;
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var (due, count) = (a.Whole("in_row", 1) * a.Whole("rows", 1), Steel.Look(work.Doc, () => Its(work, e).GetElementOrigins().Length));
        s.Add("count", due, count, count == due);
    }
}
