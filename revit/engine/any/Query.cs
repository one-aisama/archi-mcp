using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Finds elements of any category and tells what is asked about them.</summary>
static class Query
{
    static readonly Field[] Fields =
    [
        new("categories", Kind.Texts, "Categories") { Optional = true }, new("kinds", Kind.Texts, "Kinds by command names: line_style, fill_pattern") { Optional = true }, new("types", Kind.Bool, "The types themselves, not elements") { Optional = true },
        new("link", Kind.Text, "Search inside a Revit link: file name, id or uid. The location and box are in that file's coordinates, the command fields in the link's coordinates") { Optional = true },
        new("type", Kind.Text, "Type") { Optional = true }, new("level", Kind.Text, "Level") { Optional = true }, Field.Box("box_mm", "What touches the box") with { Optional = true },
        new("where", Kind.List, "Conditions, all at once")
        {
            Optional = true,
            Item =
            [
                new("param", Kind.Text, "Parameter"), new("op", Kind.Choice, "Comparison") { Options = Compare.Ops },
                new("value", Kind.Any, "Value") { Optional = true }, new("unit", Kind.Text, "Unit of the number") { Optional = true },
            ],
        },
        new("return", Kind.Group, "What to return about each")
        {
            Optional = true,
            Item =
            [
                new("params", Kind.Texts, "These parameters") { Optional = true }, new("all", Kind.Bool, "All parameters") { Optional = true },
                new("geometry", Kind.Bool, "Location and sizes") { Optional = true }, new("values", Kind.Bool, "Command fields") { Optional = true },
            ],
        },
        new("limit", Kind.Number, "How many to return") { Optional = true, Whole = true, Min = 0, Max = 1000 }, new("offset", Kind.Number, "How many to skip") { Optional = true, Whole = true, Min = 0, Max = int.MaxValue },
        new("group_by", Kind.Text, "Group by: category, type, level or a parameter") { Optional = true }, new("sum", Kind.Text, "Sum a parameter by groups") { Optional = true },
    ];

    sealed record Condition(string Param, string Op, JsonNode? Value, string? Unit, string At);

    public static JsonObject Find(Document doc, JsonNode? asked)
    {
        var clock = Stopwatch.StartNew();
        var request = Args.Check(asked ?? new JsonObject(), Fields, "");
        int limit = request.Whole("limit", 100), offset = request.Whole("offset", 0);
        var types = new Dictionary<ElementId, Element?>();
        var conditions = request.List("where").Select(Read).ToList();
        var (linked, toHost) = (request.TextOr("link"), (Transform?)null);
        if (linked is not null)
        {
            var link = Links.Instance(new Work(doc), linked) ?? throw new Refusal("not_found", $"There is no link '{linked}'. There are: {Links.Names(doc)}", "link");
            (toHost, linked) = (link.GetTotalTransform(), link.Name);
            doc = link.GetLinkDocument() ?? throw new Refusal("not_supported", $"Link '{linked}' is unloaded, link.reload first", "link");
        }
        var found = Filter(doc, request, toHost).ToList();
        var seen = new bool[conditions.Count];
        var lacking = new int[conditions.Count];
        if (conditions.Count > 0)
        {
            var candidates = found.Count;
            found = found.Where(e =>
            {
                var pass = true;
                for (int i = 0; i < conditions.Count; i++)
                {
                    if (Parameter(doc, types, e, conditions[i].Param, conditions[i].At) is not { } p) { lacking[i]++; pass = false; continue; }
                    seen[i] = true;
                    pass &= Holds(p, conditions[i]);
                }
                return pass;
            }).ToList();
            for (int i = 0; i < conditions.Count; i++)
                if (candidates > 0 && !seen[i]) throw new Refusal("not_found", $"None of the selected elements has a parameter '{conditions[i].Param}'", conditions[i].At + ".param");
        }
        var reply = new JsonObject { ["total"] = found.Count };
        if (linked is not null) reply["link"] = linked;
        if (lacking.Any(n => n > 0))
            reply["without_parameter"] = new JsonObject(conditions.Select((c, i) => (c.Param, lacking[i])).Where(x => x.Item2 > 0).DistinctBy(x => x.Param).Select(x => KeyValuePair.Create(x.Param, (JsonNode?)x.Item2)));
        if (request.TextOr("group_by") is { } group) Group(doc, types, found, group, request.TextOr("sum"), limit, offset, reply);
        else
        {
            if (request.Has("sum")) throw new Refusal("bad_args", "sum is calculated only together with group_by", "sum");
            var want = request.Group("return");
            string[] names = want?.Texts("params") ?? [];
            bool Wants(string what) => want?.Flag(what) == true;
            var work = Wants("values") ? new Work(doc) : null;
            var page = found.OrderBy(e => e.Id.Value).Skip(offset).Take(limit).ToList();
            reply["offset"] = offset;
            reply["elements"] = new JsonArray(page.Select(e => (JsonNode)Describe(doc, types, e, names, Wants("all"), Wants("geometry"), work, toHost)).ToArray());
        }
        reply["ms"] = clock.ElapsedMilliseconds;
        return reply;
    }

    static Condition Read(Args c)
    {
        var (op, value) = (c.Text("op"), c.Json["value"]);
        if (op is not ("empty" or "not_empty") && value is not JsonValue) throw new Refusal("bad_args", "No value is given", c.Where("value"));
        return new Condition(c.Text("param"), op, value, c.TextOr("unit"), c.At);
    }

    /// <summary>Quick filters first: category and box are answered by Revit's index, type and level need the element itself.</summary>
    /// <param name="toHost">For a linked file: where it stands, so that the box is taken as one of the host.</param>
    public static IEnumerable<Element> Filter(Document doc, Args request, Transform? toHost = null)
    {
        // A kind tells by itself whether its elements are types, and some of them, like patterns, have no category.
        var kinds = request.Texts("kinds").Select((k, i) => ElementKind.Named(k) ?? throw new Refusal("not_found", $"There is no kind '{k}'. There are: {string.Join(", ", ElementKind.All.Select(x => x.Name))}", $"kinds[{i}]")).ToList();
        var collector = new FilteredElementCollector(doc);
        collector = kinds.Count > 0 ? collector.WherePasses(new LogicalOrFilter(new ElementIsElementTypeFilter(), new ElementIsElementTypeFilter(true)))
            : request.Flag("types") ? collector.WhereElementIsElementType() : collector.WhereElementIsNotElementType();
        if (request.Texts("categories") is { Length: > 0 } categories)
            collector.WherePasses(new ElementMulticategoryFilter(categories.SelectMany((c, i) => Terms.Categories(doc, c, request.Where($"categories[{i}]"))).ToList()));
        var box = request.Box("box_mm");
        if (box is var (min, max))
        {
            var (low, high) = toHost is null ? (min, max) : Around(toHost.Inverse, min, max);
            collector.WherePasses(new BoundingBoxIntersectsFilter(new Outline(low, high)));
        }
        IEnumerable<Element> found = kinds.Count > 0 ? collector.Where(e => kinds.Any(k => k.Is(e))) : collector.Where(e => e.Category is not null);
        if (request.TextOr("type") is { } type)
        {
            var ids = new FilteredElementCollector(doc).WhereElementIsElementType().Where(t => Called(t, type)).Select(t => t.Id).ToHashSet();
            if (ids.Count == 0) throw new Refusal("not_found", $"There is no type '{type}' in the model", request.Where("type"));
            found = found.Where(e => ids.Contains(e.GetTypeId()));
        }
        if (request.TextOr("level") is { } name)
        {
            var level = new FilteredElementCollector(doc).OfClass(typeof(Level)).FirstOrDefault(l => Called(l, name)) ?? throw new Refusal("not_found", $"There is no level '{name}' in the model", request.Where("level"));
            found = found.Where(e => Facts.LevelOf(e)?.Id == level.Id);
        }
        // The box turned into a turned link is bigger than asked, so what it caught is looked at once more.
        if (toHost is not null && box is var (from, to))
            found = found.Where(e => e.get_BoundingBox(null) is { } own && Around(toHost, own.Min, own.Max) is var (low, high)
                && low.X <= to.X && high.X >= from.X && low.Y <= to.Y && high.Y >= from.Y && low.Z <= to.Z && high.Z >= from.Z);
        return found;
    }

    /// <summary>The box along the axes around a box carried by the transform.</summary>
    public static (XYZ Min, XYZ Max) Around(Transform t, XYZ min, XYZ max)
    {
        var corners = Enumerable.Range(0, 8).Select(i => t.OfPoint(new XYZ((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z))).ToList();
        return (new XYZ(corners.Min(c => c.X), corners.Min(c => c.Y), corners.Min(c => c.Z)), new XYZ(corners.Max(c => c.X), corners.Max(c => c.Y), corners.Max(c => c.Z)));
    }

    /// <summary>By its name, its permanent id or its number in the project.</summary>
    static bool Called(Element e, string name) => Work.IsCalled(e, name) || e.UniqueId == name || Mark.IdOf(e) == name;

    /// <summary>A parameter of the element or, when it has none under that name, of its type.</summary>
    static Parameter? Parameter(Document doc, Dictionary<ElementId, Element?> types, Element e, string name, string at)
    {
        var own = Measure.Find(e, name);
        if (own.Count == 0 && TypeOf(doc, types, e) is { } type) own = Measure.Find(type, name);
        // Several under one name are fine only when they all say the same.
        if (own.Count > 1 && own.Select(p => Measure.Read(p)).Distinct().Count() > 1)
            throw new Refusal("ambiguous", $"There are several different parameters named '{name}', name the built-in name: {string.Join(", ", own.Select(BuiltInName))}", at);
        return own.Count > 0 ? own[0] : null;
    }

    static string BuiltInName(Parameter p) => p.Definition is InternalDefinition { BuiltInParameter: var b } && b != BuiltInParameter.INVALID ? b.ToString() : p.Definition.Name;

    static Element? TypeOf(Document doc, Dictionary<ElementId, Element?> types, Element e)
    {
        var id = e.GetTypeId();
        if (id == ElementId.InvalidElementId) return null;
        if (!types.TryGetValue(id, out var type)) types[id] = type = doc.GetElement(id);
        return type;
    }

    static bool Holds(Parameter p, Condition c)
    {
        var v = Measure.Read(p);
        if (c.Op == "empty") return v.Empty;
        if (c.Op == "not_empty") return !v.Empty;
        var kind = c.Value!.GetValueKind();
        if (Compare.IsText(c.Op))
        {
            if (kind != JsonValueKind.String) throw new Refusal("bad_args", $"{c.Op} searches for text", c.At + ".value");
            return Compare.Text(c.Op, v.Is as string ?? v.Shown ?? "", c.Value.GetValue<string>());
        }
        if (kind == JsonValueKind.Number)
        {
            if (p.StorageType is not (StorageType.Double or StorageType.Integer)) throw new Refusal("bad_args", $"'{p.Definition.Name}' is not a number", c.At + ".value");
            var asked = c.Value.GetValue<double>();
            if (p.StorageType == StorageType.Double) asked = Measure.Number(p, asked, c.Unit, c.At + ".unit").Read;
            if (v.Is is not (double or int)) return false;
            var got = Convert.ToDouble(v.Is);
            return Compare.Number(c.Op, got, asked, Measure.Close(asked, got, v.Unit));
        }
        if (Compare.IsOrder(c.Op)) throw new Refusal("bad_args", "Greater and less compare numbers only", c.At + ".value");
        bool same = kind is JsonValueKind.True or JsonValueKind.False ? v.Is is bool b && b == c.Value.GetValue<bool>()
            : Same(v.Is as string ?? v.Shown ?? "", c.Value.GetValue<string>());
        return c.Op == "eq" ? same : !same;
    }

    static void Group(Document doc, Dictionary<ElementId, Element?> types, List<Element> found, string by, string? sum, int limit, int offset, JsonObject reply)
    {
        bool sawKey = by is "category" or "type" or "level", sawSum = sum is null;
        string? unit = null;
        var rows = new Dictionary<string, (int Count, double Sum, int Without)>();
        foreach (var e in found)
        {
            string key;
            if (by == "category") key = e.Category.Name;
            else if (by == "type") key = TypeOf(doc, types, e) is ElementType t ? Facts.TypeName(t) : "";
            else if (by == "level") key = Facts.LevelOf(e)?.Name ?? "";
            else if (Parameter(doc, types, e, by, "group_by") is { } p)
            {
                sawKey = true;
                var v = Measure.Read(p);
                key = v.Is is bool b ? (b ? "true" : "false") : v.Shown ?? v.Is?.ToString() ?? "";
            }
            else key = "";
            var row = rows.GetValueOrDefault(key);
            row.Count++;
            if (sum is not null)
            {
                var p = Parameter(doc, types, e, sum, "sum");
                if (p is not null)
                {
                    sawSum = true;
                    if (p.StorageType is not (StorageType.Double or StorageType.Integer)) throw new Refusal("bad_args", $"'{sum}' is not a number, there is nothing to sum", "sum");
                }
                if (p is not null && Measure.Read(p) is { Is: double or int } v) { row.Sum += Convert.ToDouble(v.Is); unit = v.Unit; }
                else row.Without++;
            }
            rows[key] = row;
        }
        if (found.Count > 0 && !sawKey) throw new Refusal("not_found", $"None of the selected elements has a parameter '{by}'", "group_by");
        if (found.Count > 0 && !sawSum) throw new Refusal("not_found", $"None of the selected elements has a parameter '{sum}'", "sum");
        reply["groups_total"] = rows.Count;
        if (!string.IsNullOrEmpty(unit)) reply["unit"] = unit;
        reply["groups"] = new JsonArray(rows.OrderByDescending(r => r.Value.Count).ThenBy(r => r.Key, StringComparer.Ordinal).Skip(offset).Take(limit).Select(r =>
        {
            var o = new JsonObject { ["key"] = r.Key.Length > 0 ? r.Key : null, ["count"] = r.Value.Count };
            if (sum is not null) { o["sum"] = r.Value.Without == r.Value.Count ? null : Wire.Tidy(r.Value.Sum); o["without_value"] = r.Value.Without; }
            return (JsonNode)o;
        }).ToArray());
    }

    static JsonObject Describe(Document doc, Dictionary<ElementId, Element?> types, Element e, string[] names, bool all, bool geometry, Work? work, Transform? toHost)
    {
        var type = TypeOf(doc, types, e) as ElementType;
        var o = new JsonObject { ["uid"] = e.UniqueId, ["element_id"] = e.Id.Value, ["id"] = Mark.IdOf(e), ["category"] = e.Category?.Name, ["name"] = e.Name };
        // The name Revit gives a room is its name and its number in one.
        if (e is SpatialElement space) o["number"] = space.Number;
        if (e is ElementType own) o["family"] = own.FamilyName;
        else
        {
            o["type"] = type is null ? null : Facts.TypeName(type);
            o["level"] = Facts.LevelOf(e)?.Name;
        }
        if (names.Length > 0)
            o["params"] = new JsonObject(names.Distinct().Select(n =>
            {
                var p = Parameter(doc, types, e, n, "return.params");
                if (p is null) return KeyValuePair.Create(n, (JsonNode?)null);
                var j = Measure.Read(p).ToJson(p);
                if (p.Element.Id != e.Id) j["of_type"] = true;
                return KeyValuePair.Create(n, (JsonNode?)j);
            }));
        if (all)
            o["all"] = new JsonArray(e.Parameters.Cast<Parameter>().OrderBy(p => p.Definition.Name, StringComparer.Ordinal).Select(p =>
            {
                var j = Measure.Read(p).ToJson(p);
                if (BuiltInName(p) is var b && b != p.Definition.Name) j["built_in"] = b;
                if (p.IsReadOnly) j["read_only"] = true;
                return (JsonNode)j;
            }).ToArray());
        if (geometry) o["geometry"] = Geometry(e, toHost ?? Transform.Identity);
        if ((geometry || work is not null) && Surfaces.Told(e) is { } paint) o["paint"] = paint;
        if (geometry && toHost is null && Form.Told(e) is { } faces) o["faces"] = faces;
        // The same names and values that the commands take, so what is read here can be changed right away.
        if (work is not null && ElementKind.For(e) is { } kind)
        {
            o["kind"] = kind.Name;
            o["values"] = kind.TryRead(work, e, told: true) is { } values ? work.Show(kind.Fields, values) : null;
        }
        return o;
    }

    static JsonObject Geometry(Element e, Transform t)
    {
        // What is drawn on one view has a box only there, and what belongs to a template of views has none.
        (XYZ Min, XYZ Max)? box = (e.get_BoundingBox(null) ?? (e.Document.GetElement(e.OwnerViewId) is View { IsTemplate: false } on ? e.get_BoundingBox(on) : null)) is { } own ? Around(t, own.Min, own.Max) : null;
        var position = Facts.Position(e);
        double? Computed(params BuiltInParameter[] which)
        {
            foreach (var b in which)
                if (e.get_Parameter(b) is { HasValue: true, StorageType: StorageType.Double } p) return p.AsDouble();
            return null;
        }
        var volume = Computed(BuiltInParameter.HOST_VOLUME_COMPUTED, BuiltInParameter.ROOM_VOLUME) ?? Solids(e);
        var area = Computed(BuiltInParameter.HOST_AREA_COMPUTED, BuiltInParameter.ROOM_AREA);
        var length = e.Location is LocationCurve c ? c.Curve.Length : Computed(BuiltInParameter.CURVE_ELEM_LENGTH);
        return new()
        {
            ["bbox_mm"] = box is { } b ? new JsonObject { ["min"] = Facts.Mm(b.Min), ["max"] = Facts.Mm(b.Max) } : null,
            ["position_mm"] = position is { } at ? Facts.Mm(t.OfPoint(at.At)) : null, ["position_of"] = position?.Of,
            ["end_mm"] = e.Location is LocationCurve { Curve.IsBound: true } line ? Facts.Mm(t.OfPoint(line.Curve.GetEndPoint(1))) : null,
            ["angle_deg"] = Facts.Angle(e) is { } a ? Wire.Tidy(t.IsTranslation ? a : (a + Math.Atan2(t.BasisX.Y, t.BasisX.X) * 180 / Math.PI + 360) % 360) : null,
            ["volume_m3"] = volume is { } v ? Wire.Tidy(UnitUtils.ConvertFromInternalUnits(v, UnitTypeId.CubicMeters)) : null,
            ["area_m2"] = area is { } s ? Wire.Tidy(UnitUtils.ConvertFromInternalUnits(s, UnitTypeId.SquareMeters)) : null,
            ["length_mm"] = length?.Mm(),
        };
    }

    /// <summary>Volume of the solid bodies, for elements where Revit does not compute it itself.</summary>
    static double? Solids(Element e) => Plan.Bodies(e).Sum(s => s.Volume) is var volume and > 0 ? volume : null;

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.CurrentCultureIgnoreCase);
}
