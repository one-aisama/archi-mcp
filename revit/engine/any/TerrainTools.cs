using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A terrain from what surveyors give: a table of points, contour lines or a drawing that is in the project.</summary>
sealed class ImportTerrain : EditCommand
{
    public override string Name => "terrain.import";
    public override string Group => Land.Group;
    public override string Title => "Build terrain from a table of points, contour lines or a DWG underlay";
    public override string Synonyms => "terrain from points, geodetic survey, topographic survey, ground elevations, topography from points, terrain from contours, surveyor elevations, "
        + "site from survey, terrain from file, points from CSV, survey points, points from csv";
    public override Field[] Fields =>
    [
        Id,
        Field.Ref<Level>("level", "Level"),
        Field.Ref<ToposolidType>("type", "Toposolid type, without it the first in the project") with { Optional = true },
        new("table", Kind.Text, "Full path of a text file (csv, txt): x, y, z in a line. Between them a semicolon, tab, spaces or comma; the fraction after a point or comma. A column with the point number before x is named by skip_columns") { Optional = true },
        new("skip_columns", Kind.Number, "How many columns before x to skip") { Optional = true, Whole = true, Min = 0, Max = 10 },
        new("unit", Kind.Choice, "Unit of the numbers in the table, without it m") { Optional = true, Options = ["m", "mm"] },
        new("swap_xy", Kind.Bool, "The table has y first (easting second), as with surveyors whose X points north") { Optional = true },
        new("contours", Kind.List, "Contour lines: polylines at one elevation") { Optional = true, Item = [Field.Mm("elevation_mm", "Elevation"), new("points_mm", Kind.Contour, "Vertices [x, y] in order, mm") { Open = true }] },
        new("drawing", Kind.Text, "DWG underlay or link in the project: heights are taken from the lines and points of the drawing themselves") { Optional = true },
        new("layers", Kind.Texts, "Only these layers of the drawing") { Optional = true },
        new("step_mm", Kind.Number, "How often to put points on contour lines and long lines; without it 5000") { Optional = true, Min = 100, Max = 1000000 },
        new("contour_mm", Kind.Contour, "Site boundary [x, y]. Points outside it are discarded, corners without a point of their own are lifted by nearby points; both are reported") { Optional = true },
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work) = (edit.Args, edit.Work);
        var (name, level) = (a.Text("id"), work.Get<Level>(a, "level"));
        if (new[] { "table", "contours", "drawing" }.Count(a.Has) != 1) throw new Refusal("bad_args", "Exactly one source is needed: table, contours or drawing", a.At);
        var step = (a.Has("step_mm") ? a.Number("step_mm") : 5000).Ft();
        var found = a.Has("table") ? Table(work, a) : a.Has("contours") ? Contours(a, step) : Drawing(work, a, step);
        // Points closer than a centimetre are one point to Revit, and it refuses the second.
        var points = found.GroupBy(p => (Math.Round(p.X.Mm() / 10), Math.Round(p.Y.Mm() / 10))).Select(g => g.First()).ToList();
        var same = found.Count - points.Count;
        var (beyond, lifted) = (0, new JsonArray());
        XYZ[]? outline = null;
        List<CurveLoop>? rim = null;
        if (a.Has("contour_mm"))
        {
            rim = [Plan.Loop(outline = Plan.Outline(a))];
            var all = points.ToList();
            beyond = points.RemoveAll(p => !Land.Inside(outline, p));
            if (points.Count > 0) Lift(outline, points, all, lifted);
        }
        if (points.Count - lifted.Count < 3) throw new Refusal("bad_args", $"Points collected for the terrain: {points.Count - lifted.Count}, three or more are needed", a.At);
        if (work.ById(name) is { } old)
        {
            Present(work, a, old, level, outline, points);
            edit.Row(new JsonObject { ["id"] = name, ["already"] = true });
            return;
        }
        var spread = points.Max(p => p.Z) - points.Min(p => p.Z);
        if (spread <= 0) work.Say("All points are at one height: if the terrain is not flat, check the source; the lines may have no elevations set");
        if (points.Max(p => Plan.Down(p).GetLength()).Mm() / 1e6 is var away and > 10)
            work.Say($"The terrain lies {Math.Round(away)} km from the project origin: this happens when the source has national or local coordinates. A model is usually kept near the origin, and such coordinates are set as shared ones: subtract the origin coordinates from them and name it in coordinates.at_point");
        Toposolid? made = null;
        edit.Do(Title, () =>
        {
            // Points far below the level would leave no thickness under them: the whole surface is let down to the lowest one.
            var offset = Math.Min(0, points.Min(p => p.Z) - level.ProjectElevation);
            made = Land.Make(work, Land.Type(work, a), level.Id, rim, points.Select(p => p - XYZ.BasisZ * offset).ToList(), a.At);
            if (offset != 0) made.get_Parameter(BuiltInParameter.TOPOSOLID_HEIGHTABOVELEVEL_PARAM).Set(offset);
            work.Stage.Put(made);
        });
        edit.Adopt(made!, name);
        var id = made!.Id;
        double low = points.Min(p => p.Z).Mm(), high = points.Max(p => p.Z).Mm();
        var row = new JsonObject { ["id"] = name, ["points"] = points.Count - lifted.Count, ["lowest_mm"] = Math.Round(low), ["highest_mm"] = Math.Round(high), ["same_place_dropped"] = same, ["outside_dropped"] = beyond };
        if (lifted.Count > 0) row["corners_by_nearest_points"] = lifted;
        edit.Row(row);
        edit.Prove(id, "terrain from points", e =>
        {
            if (e is not Toposolid land) throw Mismatch("The terrain is gone", a.At, name, null);
            var there = Land.Points(land).Select(p => p.At).ToList();
            if (Missing(points, there) is not { Count: > 0 } lost) return;
            var bodies = Plan.Bodies(land).ToList();
            foreach (var p in lost.Take(200))
                if (!(Land.Top(bodies, p) is { } top && Math.Abs(top - p.Z).Mm() <= 1))
                    throw Mismatch("The terrain does not pass through a point", a.At, Facts.Mm(p), there.FirstOrDefault(q => Plan.Near(p, q)) is { } q ? Facts.Mm(q) : null);
        });
    }

    /// <summary>These points that the others do not have at the same place and height.</summary>
    static List<XYZ> Missing(IEnumerable<XYZ> these, IEnumerable<XYZ> others)
    {
        static (double, double) Cell(XYZ p, int i, int j) => (Math.Floor(p.X.Mm() / 10) + i, Math.Floor(p.Y.Mm() / 10) + j);
        var cells = others.ToLookup(p => Cell(p, 0, 0));
        return these.Where(p => !Enumerable.Range(0, 9).Any(n => cells[Cell(p, n / 3 - 1, n % 3 - 1)].Any(q => Plan.Near(p, q) && Math.Abs(p.Z - q.Z).Mm() <= Sheet.LengthTolerance))).ToList();
    }

    /// <summary>What is already there counts as made only when it goes through the same points.</summary>
    static void Present(Work work, Args a, Element old, Level level, XYZ[]? outline, List<XYZ> points)
    {
        var name = a.Text("id");
        if (!Land.Main(old)) throw new Refusal("exists_different", $"'{name}' is already another element", a.Where("id"));
        var land = (Toposolid)old;
        var there = Land.Points(land);
        var (gone, more) = (Missing(points, there.Select(p => p.At)).Count, Missing(there.Where(p => !p.Corner).Select(p => p.At), points).Count);
        var differs = new List<string>();
        if (gone > 0) differs.Add($"it does not pass through {gone} of the named points ({points.Count})");
        if (more > 0) differs.Add($"it has other points ({more})");
        if (land.LevelId != level.Id) differs.Add($"it is on level '{work.Doc.GetElement(land.LevelId)?.Name}'");
        if (a.Has("type") && land.GetTypeId() != work.Get<ToposolidType>(a, "type").Id) differs.Add($"its type is '{work.Doc.GetElement(land.GetTypeId())?.Name}'");
        if (outline is not null && !Plan.Same(Land.Outlines(land)[0], outline)) differs.Add("its boundary is different");
        if (differs.Count > 0)
            throw new Refusal("exists_different", $"Terrain '{name}' already exists but differs: {string.Join("; ", differs)}. To change its points, boundary and type: terrain.change, the road and cuts on it stay; a new terrain goes under another id", a.Where("id"));
    }

    /// <summary>
    /// A corner of the outline without a point of its own would stay on the level, a pit or a peak beside the ground. It gets
    /// the height that the points nearest to it tell, those beyond the outline too.
    /// </summary>
    static void Lift(XYZ[] outline, List<XYZ> points, List<XYZ> all, JsonArray told)
    {
        double Far(XYZ p, XYZ corner) => Plan.Down(p).DistanceTo(Plan.Down(corner));
        foreach (var corner in outline)
        {
            var near = all.OrderBy(p => Far(p, corner)).Take(4).Select(p => (p.Z, Far: Far(p, corner))).ToList();
            // To Revit a point so close to a corner is that corner.
            if (near[0].Far.Mm() < 10)
            {
                points.RemoveAll(p => Far(p, corner).Mm() < 10);
                points.Add(new(corner.X, corner.Y, near[0].Z));
                continue;
            }
            var height = near.Sum(p => p.Z / (p.Far * p.Far)) / near.Sum(p => 1 / (p.Far * p.Far));
            points.Add(new(corner.X, corner.Y, height));
            told.Add((JsonNode)new JsonObject { ["at_mm"] = Facts.Mm(points[^1]), ["nearest_point_mm"] = Math.Round(near[0].Far.Mm()) });
        }
    }

    static readonly Func<string, string[]> BySpaces = l => l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(p => p.TrimEnd(',')).ToArray(), ByCommas = l => l.Split(',', StringSplitOptions.TrimEntries);
    /// <summary>Spreadsheets put spaces between thousands.</summary>
    static Func<string, string[]> By(char sign) => l => l.Split(sign).Select(p => string.Concat(p.Where(c => !char.IsWhiteSpace(c)))).ToArray();

    static List<XYZ> Table(Work work, Args a)
    {
        var path = a.Text("table");
        if (!File.Exists(path)) throw new Refusal("not_found", $"There is no file {path}", a.Where("table"));
        if (new FileInfo(path).Length > 20_000_000) throw new Refusal("bad_args", "The file is larger than 20 MB: thin out the points", a.Where("table"));
        var lines = File.ReadAllLines(path).Select((l, i) => (Text: l.Trim(), Number: i + 1)).Where(l => l.Text.Length > 0).ToList();
        var skip = a.Whole("skip_columns", 0);
        double Number(string part, bool commas) => double.TryParse(commas ? part : part.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : double.NaN;
        (List<double[]> Rows, List<int> Bad, List<string> Heading) Read(Func<string, string[]> columns, int first)
        {
            var (rows, bad, heading) = (new List<double[]>(), new List<int>(), new List<string>());
            foreach (var (text, number) in lines)
            {
                var row = columns(text).Select(p => Number(p, columns == ByCommas)).ToArray();
                if (row.Length >= first + 3 && row.Skip(first).Take(3).All(double.IsFinite)) rows.Add(row);
                // A heading has no numbers at all: a row with only one of them spoilt is a mistake to be told, not passed over.
                else if (rows.Count + bad.Count == 0 && row.All(double.IsNaN)) heading.Add(text);
                else bad.Add(number);
            }
            return (rows, bad, heading);
        }
        // What stands between the columns is seen from the whole file. Where it is not a comma, a comma is the decimal mark.
        bool Any(char sign) => lines.Any(l => l.Text.Contains(sign));
        Func<string, string[]>[] ways = Any(';') ? [By(';')] : Any('\t') ? [By('\t'), BySpaces] : [BySpaces, ByCommas];
        var (way, read) = ways.Select(w => (Way: w, Read: Read(w, skip))).MinBy(x => x.Read.Rows.Count > 0 ? x.Read.Bad.Count : int.MaxValue);
        if (read.Bad.Count > 0 || read.Rows.Count == 0)
        {
            var numbered = !a.Has("skip_columns") && Read(way, 1) is { Bad.Count: 0, Rows.Count: > 0 };
            throw new Refusal("bad_args", (read.Rows.Count == 0 && read.Bad.Count == 0 ? "The table has no row with numbers" : $"Unreadable lines: {string.Join(", ", read.Bad.Take(10))}{(read.Bad.Count > 10 ? " and others" : "")}")
                + (numbered ? ". There is a point number or name before x: give skip_columns: 1" : ": x, y, z as numbers are needed"), a.Where(numbered ? "skip_columns" : "table"));
        }
        if (!a.Has("skip_columns") && read.Rows.Count > 2 && read.Rows.Select((r, i) => r.Length > 3 && double.IsFinite(r[3]) && r[0] == read.Rows[0][0] + i && r[0] % 1 == 0).All(x => x))
            throw new Refusal("bad_args", "The first column runs in order, like point numbers, and after it come three more numbers. Give skip_columns: 1 to skip it, 0 if it is x", a.Where("skip_columns"));
        if (read.Heading.Count > 0) work.Say($"Taken as the table heading: {string.Join(" / ", read.Heading.Take(3))}");
        var unit = a.TextOr("unit") == "mm" ? 1.0 : 1000.0;
        var (x, y) = a.Flag("swap_xy") ? (1, 0) : (0, 1);
        var (wide, high) = (Enumerable.Range(0, 2).Max(c => read.Rows.Max(r => r[skip + c]) - read.Rows.Min(r => r[skip + c])), read.Rows.Max(r => Math.Abs(r[skip + 2])));
        // No plot is that wide and no place on earth that high: these are millimetres that nobody has called so.
        if (!a.Has("unit") && (wide > 20000 || high > 9000))
            throw new Refusal("bad_args", $"The unit is not named, and in meters the site comes out {Math.Round(wide / 1000, 1)} km across with elevations up to {Math.Round(high)} m. If the numbers are in millimeters, give unit: mm; if really in meters, unit: m", a.Where("unit"));
        return read.Rows.Select(r => new XYZ((r[skip + x] * unit).Ft(), (r[skip + y] * unit).Ft(), (r[skip + 2] * unit).Ft())).ToList();
    }

    static IEnumerable<XYZ> Along(IReadOnlyList<XYZ> line, double step)
    {
        for (int i = 0; i + 1 < line.Count; i++)
        {
            var parts = Math.Max(1, (int)Math.Ceiling(line[i].DistanceTo(line[i + 1]) / step));
            for (int j = 0; j < parts; j++) yield return line[i] + (line[i + 1] - line[i]) * ((double)j / parts);
        }
        if (line.Count > 0) yield return line[^1];
    }

    static List<XYZ> Contours(Args a, double step) =>
        a.List("contours").SelectMany(c => Along(c.Corners("points_mm", c.Number("elevation_mm").Ft()), step)).ToList();

    static List<XYZ> Drawing(Work work, Args a, double step)
    {
        var drawing = work.Find(a.Text("drawing"), typeof(ImportInstance)) as ImportInstance
            ?? new FilteredElementCollector(work.Doc).OfClass(typeof(ImportInstance)).Cast<ImportInstance>().FirstOrDefault(i => Links.SameFile(work.Doc.GetElement(i.GetTypeId()).Name, a.Text("drawing")))
            ?? throw new Refusal("not_found", $"There is no DWG underlay or link '{a.Text("drawing")}' in the project: first link_cad.create", a.Where("drawing"));
        var layers = a.Texts("layers").ToList();
        var (points, met) = (new List<XYZ>(), new HashSet<string>(StringComparer.CurrentCultureIgnoreCase));
        void Walk(GeometryElement geometry)
        {
            foreach (var g in geometry)
            {
                if (g is GeometryInstance inner) { Walk(inner.GetInstanceGeometry()); continue; }
                var layer = (work.Doc.GetElement(g.GraphicsStyleId) as GraphicsStyle)?.GraphicsStyleCategory?.Name ?? "";
                met.Add(layer);
                if (layers.Count > 0 && !layers.Any(l => Work.Same(l, layer))) continue;
                if (g is Point point) points.Add(point.Coord);
                else if (g is PolyLine poly) points.AddRange(Along(poly.GetCoordinates().ToList(), step));
                else if (g is Curve { IsBound: true } curve) points.AddRange(Along(curve.Tessellate().ToList(), step));
                else if (g is Mesh mesh) points.AddRange(mesh.Vertices);
                else if (g is Solid solid) foreach (Face face in solid.Faces) points.AddRange(face.Triangulate().Vertices);
            }
        }
        Walk(drawing.get_Geometry(new Options()));
        if (points.Count == 0) throw new Refusal("not_found", $"The drawing has no lines or points{(layers.Count > 0 ? $" on the named layers. Layers: {string.Join(", ", met.Where(m => m.Length > 0))}" : "")}", a.Where(layers.Count > 0 ? "layers" : "drawing"));
        return points;
    }
}

sealed class PadTerrain : EditCommand
{
    public override string Name => "terrain.pad";
    public override string Group => Land.Group;
    public override string Title => "A flat pad on the terrain by contour and at an elevation; slopes run to the neighboring points";
    public override string Synonyms => "level the ground, site grading, flat area, grade a pad, flat pad, grade pad, level a plot for a house, level the site";
    public override Field[] Fields =>
    [
        new("terrain", Kind.Text, "Terrain: id, uid or element id"),
        new("contour_mm", Kind.Contour, "Corners of the flat pad [x, y] in order, mm"),
        Field.Mm("elevation_mm", "Elevation of the flat pad"),
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var land = Land.Asked(work, a);
        Guard(work, land, a, a.Where("terrain"));
        edit.Outcome.Own.Add(land.Id);
        var z = a.Number("elevation_mm").Ft();
        var pad = Plan.Outline(a, z);
        var rim = Land.Outlines(land)[0];
        if (pad.Any(p => !Land.Inside(rim, p))) throw new Refusal("bad_args", "The pad goes beyond the terrain boundary", a.Where("contour_mm"));
        var bodies = Plan.Bodies(land).ToList();
        var centre = pad.Aggregate(XYZ.Zero, (s, p) => s + p) / pad.Length;
        var samples = pad.SelectMany((p, i) => new[] { p + (centre - p) * 0.02, (p + pad[(i + 1) % pad.Length]) / 2 + (centre - (p + pad[(i + 1) % pad.Length]) / 2) * 0.02 })
            .Append(centre).Where(p => Land.Inside(pad, p)).ToList();
        bool Flat(IReadOnlyList<Solid> of) => samples.All(p => Land.Top(of, p) is { } top && Math.Abs(top - z).Mm() <= 1);
        if (Flat(bodies)) { edit.Row(new JsonObject { ["already"] = true }); return; }
        var before = Volume(land);
        edit.Do(Title, () =>
        {
            using var editor = land.GetSlabShapeEditor();
            editor.Enable();
            doc.Regenerate();
            foreach (var v in editor.SlabShapeVertices.Cast<SlabShapeVertex>().Where(v => v.VertexType == SlabShapeVertexType.Interior && Land.Inside(pad, v.Position)).ToList())
                editor.DeletePoint(v);
            doc.Regenerate();
            SlabShapeVertex Vertex(XYZ p)
            {
                var there = editor.SlabShapeVertices.Cast<SlabShapeVertex>().FirstOrDefault(v => Plan.Near(v.Position, p));
                if (there is null) editor.AddPoint(p);
                else editor.ModifySubElement(there, z - Land.Base(land));
                doc.Regenerate();
                return editor.SlabShapeVertices.Cast<SlabShapeVertex>().FirstOrDefault(v => Plan.Near(v.Position, p))
                    ?? throw new Refusal("revit_refused", "Revit did not place a point at a pad corner", a.Where("contour_mm"));
            }
            foreach (var p in pad) Vertex(p);
            for (int i = 0; i < pad.Length; i++)
            {
                // A side that lies on the rim of the terrain is its edge already.
                try { editor.AddSplitLine(Vertex(pad[i]), Vertex(pad[(i + 1) % pad.Length])); }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                doc.Regenerate();
            }
        });
        edit.Prove(land.Id, "flat pad", e =>
        {
            if (e is not Toposolid now || !Flat(Plan.Bodies(now).ToList())) throw Mismatch("The pad came out not flat or not at the requested elevation", a.At, a.Number("elevation_mm"), null);
        });
        edit.Row(new JsonObject { ["volume_change_m3"] = Math.Round(Volume(land) - before, 3), ["note"] = "plus: soil added (fill), minus: removed (cut), in total over the whole pad and slopes" });
    }

    static double Volume(Element e) => UnitUtils.ConvertFromInternalUnits(e.get_Parameter(BuiltInParameter.HOST_VOLUME_COMPUTED).AsDouble(), UnitTypeId.CubicMeters);
}

sealed class ExcavateTerrain : EditCommand
{
    public override string Name => "terrain.excavate";
    public override string Group => Land.Group;
    public override string Title => "Cut the volume of elements (house floor, road) out of the terrain and report the excavation volume; remove: restore";
    public override string Synonyms => "foundation pit, excavate, excavation under a building, trench, excavation, cut a pit, basement pit, cut terrain, foundation hole, "
        + "basement in ground, dig";
    public override Field[] Fields =>
    [
        new("terrain", Kind.Text, "Terrain: id, uid or element id"), Many,
        new("remove", Kind.Bool, "Remove the cuts by these elements") { Optional = true }, OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var land = Land.Asked(work, a);
        Guard(work, land, a, a.Where("terrain"));
        edit.Outcome.Own.Add(land.Id);
        var remove = a.Flag("remove");
        if (Land.Pits(land) is null)
            throw new Refusal("not_supported", $"Revit cannot read the cuts of this terrain: a slab that cuts it is joined to it, as walls are ({string.Join(", ", JoinGeometryUtils.GetJoinedElements(doc, land).Select(doc.GetElement).Select(work.Words).Take(5))}). Separate them with element.unjoin and repeat", a.Where("terrain"));
        double Volume() => UnitUtils.ConvertFromInternalUnits(land.get_Parameter(BuiltInParameter.HOST_VOLUME_COMPUTED).AsDouble(), UnitTypeId.CubicMeters);
        foreach (var one in a.List("elements"))
        {
            var e = Any(edit, one);
            var before = Volume();
            var cuts = Land.Diggers(land).Contains(e.Id);
            if (cuts != remove) { edit.Row(new JsonObject { ["element"] = work.Words(e), ["already"] = true }); continue; }
            if (!remove && !land.CanBeExcavatedBy(e.Id)) throw new Refusal("not_supported", $"Revit does not accept '{work.Words(e)}' for a cut in the terrain: floors, roofs and toposolids will do", one.Where("element"));
            var through = !remove && Through(land, e);
            edit.Do(Title, () => { if (remove) land.RemoveExcavationBy(e.Id); else land.ExcavateBy(e.Id); });
            var change = Volume() - before;
            if (!remove && change >= -1e-6) throw new Refusal("mismatch", $"'{work.Words(e)}' cut nothing from the terrain: it does not intersect its thickness", one.Where("element"));
            if (through) work.Say($"'{work.Words(e)}' reaches below the body of the terrain: the pit goes right through it, there is no ground under it, and the volume is only of what there was to cut. A terrain of a thicker type leaves a bottom");
            edit.Row(new JsonObject { ["element"] = work.Words(e), [remove ? "returned_m3" : "excavated_m3"] = Math.Round(Math.Abs(change), 3) });
        }
    }

    /// <summary>Somewhere under it nothing of the terrain is left.</summary>
    static bool Through(Toposolid land, Element e)
    {
        if (Surface.Of(land) is not { } body || e.get_BoundingBox(null) is not { } box) return false;
        return new[] { (0.5, 0.5), (0.25, 0.25), (0.75, 0.25), (0.25, 0.75), (0.75, 0.75) }.Select(p => (X: box.Min.X + (box.Max.X - box.Min.X) * p.Item1, Y: box.Min.Y + (box.Max.Y - box.Min.Y) * p.Item2))
            .Any(p => body.Heights(p.X, p.Y).DefaultIfEmpty(double.MinValue).Min() is var low && low > double.MinValue && box.Min.Z < low - 1.0.Ft());
    }
}

sealed class TerrainVolumes : EditCommand
{
    const int MostCells = 1_000_000;

    public override string Name => "terrain.volumes";
    public override string Group => Land.Group;
    public override string Title => "Cut and fill volumes between two terrains (existing and design), on a grid. Changes nothing";
    public override string Synonyms => "earthwork, cut and fill map, soil volume, cut and fill, earthwork volume, pit volume, how much soil to haul away, earth mass balance, excavation volume";
    public override Field[] Fields =>
    [
        new("existing", Kind.Text, "Existing terrain: id, uid or element id"),
        new("design", Kind.Text, "Design terrain: id, uid or element id"),
        new("step_mm", Kind.Number, "Grid cell, mm; without it 1000. Smaller is more accurate and slower") { Optional = true, Min = 100, Max = 20000 },
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work) = (edit.Args, edit.Work);
        var (old, new_) = (Land.Asked(work, a, "existing"), Land.Asked(work, a, "design"));
        if (old.Id == new_.Id) throw new Refusal("bad_args", "Two different terrains are needed", a.Where("design"));
        var (one, two) = (old.get_BoundingBox(null), new_.get_BoundingBox(null));
        double x0 = Math.Max(one.Min.X, two.Min.X), x1 = Math.Min(one.Max.X, two.Max.X), y0 = Math.Max(one.Min.Y, two.Min.Y), y1 = Math.Min(one.Max.Y, two.Max.Y);
        var step = (a.Has("step_mm") ? a.Number("step_mm") : 1000).Ft();
        int across = (int)Math.Ceiling((x1 - x0) / step), along = (int)Math.Ceiling((y1 - y0) / step);
        if (across <= 0 || along <= 0) throw new Refusal("bad_args", "These terrains do not overlap in plan", a.At);
        if ((long)across * along > MostCells) throw new Refusal("bad_args", $"That makes {(long)across * along} cells, which takes too long: take a larger step_mm", a.Where("step_mm"));
        double cut = 0, fill = 0, area = 0;
        double sizeX = (x1 - x0) / across, sizeY = (y1 - y0) / along;
        var (was, now) = (Heights(old, x0, y0, sizeX, sizeY, across, along), Heights(new_, x0, y0, sizeX, sizeY, across, along));
        for (int i = 0; i < across; i++)
            for (int j = 0; j < along; j++)
            {
                var rise = now[i, j] - was[i, j];
                if (double.IsNaN(rise)) continue;
                area += sizeX * sizeY;
                if (rise > 0) fill += rise * sizeX * sizeY; else cut -= rise * sizeX * sizeY;
            }
        double Cubic(double v) => Math.Round(UnitUtils.ConvertFromInternalUnits(v, UnitTypeId.CubicMeters), 2);
        edit.Row(new JsonObject
        {
            ["cut_m3"] = Cubic(cut), ["fill_m3"] = Cubic(fill), ["compared_area_m2"] = Math.Round(UnitUtils.ConvertFromInternalUnits(area, UnitTypeId.SquareMeters), 2),
            ["how"] = $"by the top heights at the middle of {across}×{along} cells, where both terrains exist; this is a grid calculation and not an exact volume of bodies",
        });
    }

    /// <summary>
    /// Heights of the upper surface in the middles of the cells, not a number beside the terrain. Each triangle of the body
    /// tells the cells that lie on it: asking every face about every cell takes minutes.
    /// </summary>
    static double[,] Heights(Toposolid land, double x0, double y0, double sizeX, double sizeY, int across, int along)
    {
        var top = new double[across, along];
        for (int i = 0; i < across; i++) for (int j = 0; j < along; j++) top[i, j] = double.NaN;
        // Of some faces Revit gives triangles only when they are asked for as fine as can be.
        foreach (var mesh in Plan.Bodies(land).SelectMany(s => s.Faces.Cast<Face>()).Select(f => f.Triangulate() ?? f.Triangulate(1)).OfType<Mesh>())
            for (int t = 0; t < mesh.NumTriangles; t++)
            {
                var triangle = mesh.get_Triangle(t);
                XYZ a = triangle.get_Vertex(0), b = triangle.get_Vertex(1), c = triangle.get_Vertex(2);
                double Turn(double x1, double y1, double x2, double y2) => x1 * y2 - x2 * y1;
                var whole = Turn(b.X - a.X, b.Y - a.Y, c.X - a.X, c.Y - a.Y);
                if (Math.Abs(whole) < 1e-9) continue;
                int First(double from, double start, double size) => Math.Max(0, (int)Math.Ceiling((from - start) / size - 0.5 - 1e-6));
                int Last(double to, double start, double size, int count) => Math.Min(count - 1, (int)Math.Floor((to - start) / size - 0.5 + 1e-6));
                for (int i = First(Math.Min(a.X, Math.Min(b.X, c.X)), x0, sizeX), lastX = Last(Math.Max(a.X, Math.Max(b.X, c.X)), x0, sizeX, across); i <= lastX; i++)
                    for (int j = First(Math.Min(a.Y, Math.Min(b.Y, c.Y)), y0, sizeY), lastY = Last(Math.Max(a.Y, Math.Max(b.Y, c.Y)), y0, sizeY, along); j <= lastY; j++)
                    {
                        double x = x0 + (i + 0.5) * sizeX, y = y0 + (j + 0.5) * sizeY;
                        double u = Turn(b.X - x, b.Y - y, c.X - x, c.Y - y) / whole, v = Turn(c.X - x, c.Y - y, a.X - x, a.Y - y) / whole, w = 1 - u - v;
                        if (u < -1e-9 || v < -1e-9 || w < -1e-9) continue;
                        var z = u * a.Z + v * b.Z + w * c.Z;
                        if (!(top[i, j] >= z)) top[i, j] = z;
                    }
            }
        return top;
    }
}
