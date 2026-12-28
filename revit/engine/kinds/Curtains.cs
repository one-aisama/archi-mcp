using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

sealed class CurtainWallKind : ElementKind
{
    static readonly CurtainGridAlignType[] From = [CurtainGridAlignType.Beginning, CurtainGridAlignType.Center, CurtainGridAlignType.End];
    static readonly string[] AlongFrom = ["start", "center", "end"], UpFrom = ["bottom", "center", "top"];

    public override string Name => "curtain_wall";
    public override string Group => "curtain walls";
    public override string Title => "curtain wall: grid, mullions, panels, doors in it; rectangular or with its own contour, e.g. under a gable";
    public override string Synonyms => "glass wall, glass partition, glazing, mullions, "
        + "curtain grid, glass panel, storefront, panoramic glazing, "
        + "office glass partition, replace curtain panel, add mullion, spandrel";
    public override bool Is(Element e) => e is Wall { WallType.Kind: WallKind.Curtain, Location: LocationCurve { Curve: Line or Arc { IsBound: true } } };
    /// <summary>There may be hundreds of them. Doors, windows and walls in the cells are named when they go.</summary>
    public override bool Owns(Element wall, Element part) => part is CurtainGridLine or Mullion or Panel;
    public override Field[] Fields =>
    [
        Field.Ref<WallType>("type", "Curtain wall type", e => e is WallType { Kind: WallKind.Curtain }), Field.Ref<Level>("level", "Level") with { Moves = true },
        new("start_mm", Kind.Point, "Start [x, y], mm") { Moves = true }, new("end_mm", Kind.Point, "End [x, y], mm") { Moves = true }, WallElementKind.Bulge,
        new("outside", Kind.Choice, "Which side is outside, looking from start to end") { Options = ["left", "right"], Moves = true },
        Field.Mm("bottom_mm", "Bottom of the curtain wall from the level; with contour_mm it is its lowest point, no need to name") with { Moves = true, Optional = true, Of = "contour_mm" },
        Field.Mm("height_mm", "Height; with contour_mm it is between its lowest and highest point, no need to name", 1, 1e6) with { Optional = true, Of = "contour_mm" },
        new("contour_mm", Kind.Contour, "Side view of the curtain wall if it is not a rectangle: gable, sloped or round top, step at the bottom. Corners in order [x from the curtain wall start, y from its level], mm. "
            + "The contour runs from the start to the end of the curtain wall. Columns and rows are counted as for the rectangle around it, edge cells are trimmed. null: rectangle. " + Figure.Arcs) { Optional = true, None = true, Arcs = true },
        new("grid", Kind.Group, "Grid lines. If not named: those the type lays out. Columns and rows are counted from them: from 1, from the curtain wall start and from the bottom")
        {
            Optional = true, Of = "type",
            Item =
            [
                Lines("verticals", "All vertical lines in order", "From the curtain wall start"), Lines("horizontals", "All horizontal lines in order", "From the curtain wall bottom"),
                new("verticals_from", Kind.Choice, "Where the type starts its spacing of vertical lines from") { Options = AlongFrom, Optional = true }, Field.Mm("verticals_shift_mm", "And how far it is shifted") with { Optional = true },
                new("horizontals_from", Kind.Choice, "Where the type starts its spacing of horizontal lines from") { Options = UpFrom, Optional = true }, Field.Mm("horizontals_shift_mm", "And how far it is shifted") with { Optional = true },
                Count("verticals_count", "vertical"), Count("horizontals_count", "horizontal"),
            ],
        },
        GridRules.Filling("What is in all cells except those named in cells. Not named: what the type places") with { Of = "type" },
        new("cells", Kind.List, "Cells that differ from the rest. The rest stay as they are")
        {
            Optional = true, Key = "cell", Of = "type grid", Sparse = true,
            Item =
            [
                new("cell", Kind.Text, "Cell 'column:row', e.g. 2:1 is the second column from the start, bottom row. For a merged one: its lower cell nearest to the start"),
                new("to", Kind.Text, "Opposite corner of a merged cell: 2:1 to 3:2 removes the lines between the four. null: not merged") { Optional = true, None = true },
                GridRules.Filling("What is in the cell"),
                new("opens_to", Kind.Choice, "For a door or window: right or left hand, looking from outside") { Options = ["left", "right"], Optional = true },
                new("faces", Kind.Choice, "For a door or window: where the face looks") { Options = ["outside", "inside"], Optional = true },
            ],
        },
        GridRules.Mullions("Mullions. The more precisely named wins: a whole edge or all lines, then one line, then its segment", GridRules.Places + "; a gable slope flatter than 45° is top, steeper is start or end; v2, h1: on the second vertical, first horizontal; "
            + "v2:3, h1:2, top:1: on the segment in that row or column; top:1/2: on the next slope segment above the same column") with { Of = "type grid", Sparse = true },
    ];

    static Field Count(string name, string which) => new(name, Kind.Number, $"Number of {which} lines if the type divides the curtain wall by count") { Optional = true, Whole = true, Min = 0, Max = 200 };
    static Field Lines(string name, string title, string from) => new(name, Kind.List, title + ". null: only those the type lays out") { Optional = true, None = true, Item = [Field.Mm("at_mm", from, 1)] };

    public override JsonObject Read(Work work, Element e)
    {
        var wall = (Wall)e;
        var (shape, level, axis, note) = (new CurtainShape(wall), (Level)work.Doc.GetElement(wall.LevelId), ((LocationCurve)wall.Location).Curve, Note.Read(wall));
        var usual = Usual(wall, shape, note);
        return new()
        {
            ["type"] = wall.WallType.UniqueId, ["level"] = level.UniqueId, ["start_mm"] = Plan.Point(axis.GetEndPoint(0)), ["end_mm"] = Plan.Point(axis.GetEndPoint(1)), ["bulge_mm"] = Bulge(axis),
            ["outside"] = wall.Flipped ? "right" : "left", ["bottom_mm"] = Wire.Tidy(shape.BottomMm - level.ProjectElevation.Mm()), ["height_mm"] = shape.HeightMm, ["contour_mm"] = shape.Outline?.Json(level.ProjectElevation),
            ["grid"] = Grid(wall, shape), ["panel"] = usual?.UniqueId, ["cells"] = Cells(wall, shape, usual, note), ["mullions"] = Mullions(wall, shape, note),
            ["columns_mm"] = Borders(shape.Verticals, shape.LengthMm), ["rows_mm"] = Borders(shape.Horizontals, shape.HeightMm),
        };
    }

    /// <summary>Where the columns or the rows begin, and where the last one ends.</summary>
    static JsonArray Borders(IEnumerable<CurtainShape.GridLine> lines, double end) => new(lines.Select(l => l.At).Prepend(0).Append(end).Select(x => (JsonNode)x).ToArray());

    static double Bulge(Curve axis)
    {
        if (axis is Line) return 0;
        XYZ from = axis.GetEndPoint(0), to = axis.GetEndPoint(1);
        return (axis.Evaluate(0.5, true) - (from + to) / 2).DotProduct(XYZ.BasisZ.CrossProduct((to - from).Normalize())).Mm();
    }

    /// <summary>How the type lays the lines of one way, empty when it does not.</summary>
    static string RuleOf(Wall wall, bool upright) => GridRules.Wall.RuleOf(wall.WallType, upright);
    static bool IsRuled(Wall wall) => RuleOf(wall, true) + RuleOf(wall, false) != "";
    static BuiltInParameter Parts(bool upright) => upright ? BuiltInParameter.SPACING_NUM_DIVISIONS_VERT : BuiltInParameter.SPACING_NUM_DIVISIONS_HORIZ;

    static JsonObject Grid(Wall wall, CurtainShape shape)
    {
        var grid = new JsonObject();
        using var inner = wall.CurtainGrid;
        foreach (var (name, upright) in new[] { ("verticals", true), ("horizontals", false) })
        {
            var (lines, rule) = (shape.Of(upright), RuleOf(wall, upright));
            grid[name] = ByRule(lines) ? null : new JsonArray(lines.Select(l => (JsonNode)new JsonObject { ["at_mm"] = l.At }).ToArray());
            if (rule == "count") grid[name + "_count"] = wall.get_Parameter(Parts(upright)).AsInteger();
            if (rule is "" or "count") continue;
            // The reference calls the first one the pattern of the U lines, but it moves the upright ones.
            grid[name + "_from"] = upright ? AlongFrom[Array.IndexOf(From, inner.Grid1Justification)] : UpFrom[Array.IndexOf(From, inner.Grid2Justification)];
            grid[name + "_shift_mm"] = (upright ? inner.Grid1Offset : inner.Grid2Offset).Mm();
        }
        return grid;
    }

    /// <summary>All lines stand as the type lays them: at equal distances. One that was moved and then locked again shows by that.</summary>
    static bool ByRule(IReadOnlyList<CurtainShape.GridLine> lines) => lines.All(l => l.ByType)
        && lines.Skip(2).Select((l, i) => l.At - 2 * lines[i + 1].At + lines[i].At).All(d => Math.Abs(d) <= Sheet.LengthTolerance);

    static Element? TypeIn(Element? fill) => fill is null ? null : fill.Document.GetElement(fill.GetTypeId());

    /// <summary>What fills the cells that nothing is said about: what was asked for, else what the type puts there, else what most of them have.</summary>
    static Element? Usual(Wall wall, CurtainShape shape, JsonObject? note)
    {
        var all = shape.Cells().Select(c => TypeIn(shape.Fill(c))).OfType<Element>().ToList();
        if (note?["panel"] is { } asked && wall.Document.GetElement(asked.ToString()) is { } own) return own;
        return all.FirstOrDefault(t => t.Id == GridRules.Put(wall.WallType, BuiltInParameter.AUTO_PANEL_WALL)?.Id) ?? all.GroupBy(t => t.Id.Value).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).FirstOrDefault()?.First();
    }

    static string NameOf(IReadOnlyCollection<(int Column, int Row)> cell) => $"{cell.Min(p => p.Column)}:{cell.Min(p => p.Row)}";

    static JsonNode? Cells(Wall wall, CurtainShape shape, Element? usual, JsonObject? note)
    {
        var asked = (note?["cells"]?.AsArray() ?? []).Select(c => c!.ToString()).ToHashSet();
        var list = new List<JsonNode>();
        foreach (var cell in shape.Cells().OrderBy(c => c.Min(p => p.Column)).ThenBy(c => c.Min(p => p.Row)))
        {
            var (name, fill, far) = (NameOf(cell), shape.Fill(cell), (Column: cell.Max(p => p.Column), Row: cell.Max(p => p.Row)));
            if (cell.Count != (far.Column - cell.Min(p => p.Column) + 1) * (far.Row - cell.Min(p => p.Row) + 1)) return $"there is a cell that is not a rectangle: {string.Join(", ", cell.Select(p => $"{p.Column}:{p.Row}"))}";
            if (cell.Count == 1 && !asked.Contains(name) && TypeIn(fill)?.Id == usual?.Id) continue;
            var o = new JsonObject { ["cell"] = name, ["to"] = cell.Count > 1 ? $"{far.Column}:{far.Row}" : null, ["panel"] = TypeIn(fill)?.UniqueId };
            if (fill is FamilyInstance and not Panel) (o["opens_to"], o["faces"]) = (InsertKind.OpensTo((FamilyInstance)fill, wall), InsertKind.Faces((FamilyInstance)fill, wall));
            list.Add(o);
        }
        return list.Count > 0 ? new JsonArray(list.ToArray()) : null;
    }

    static CurtainGridLine LineOf(string name, CurtainShape shape) => shape.Of(name[0] == 'v')[int.Parse(name[1..]) - 1].Element;

    /// <summary>The lines that a general place stands for.</summary>
    static IEnumerable<string> LinesOf(string at, CurtainShape shape) => at switch
    {
        "verticals" => shape.Verticals.Select((_, i) => $"v{i + 1}"), "horizontals" => shape.Horizontals.Select((_, i) => $"h{i + 1}"), _ => [at],
    };

    static string? On(CurtainShape shape, string piece) => TypeIn(shape.Mullions.GetValueOrDefault(piece))?.UniqueId;

    /// <summary>What stands in the general places, by permanent ids: what was asked for, else what the type puts there, else what most of the pieces have.</summary>
    static Dictionary<string, string?> Frames(Wall wall, CurtainShape shape, JsonObject? note) => GridRules.Wall.Frames.ToDictionary(f => f.At, f =>
    {
        if (note?["mullions"] is JsonObject asked && asked.ContainsKey(f.At)) return asked[f.At]?.ToString();
        var (all, by) = (LinesOf(f.At, shape).SelectMany(shape.Pieces).Select(p => On(shape, p)).ToList(), GridRules.Put(wall.WallType, f.Auto)?.UniqueId);
        return all.Count == 0 || all.Contains(by) ? by : all.GroupBy(t => t).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First().Key;
    });

    /// <summary>The general places, then the lines and pieces that differ from them or were asked for.</summary>
    static JsonArray Mullions(Wall wall, CurtainShape shape, JsonObject? note)
    {
        var (asked, list) = (note?["mullions"] as JsonObject ?? [], new List<(string At, string? Type)>());
        foreach (var (at, usual) in Frames(wall, shape, note))
        {
            list.Add((at, usual));
            foreach (var line in LinesOf(at, shape))
            {
                if (IsOwn(shape, asked, at, line, usual, out var basis)) list.Add((line, basis));
                list.AddRange(shape.Pieces(line).Where(p => On(shape, p) != basis || asked.ContainsKey(p)).Select(p => (p, On(shape, p))));
            }
        }
        return new JsonArray(list.Select(m => (JsonNode)new JsonObject { ["at"] = m.At, ["mullion"] = m.Type }).ToArray());
    }

    /// <summary>A line has something of its own, asked for or in all of its pieces, instead of what is usual.</summary>
    static bool IsOwn(CurtainShape shape, JsonObject asked, string at, string line, string? usual, out string? own)
    {
        own = usual;
        if (line == at) return false;
        if (asked.ContainsKey(line)) { own = asked[line]?.ToString(); return true; }
        var all = shape.Pieces(line).Select(p => On(shape, p)).ToList();
        if (all.Count < 2 || all[0] == usual || all.Any(t => t != all[0])) return false;
        own = all[0];
        return true;
    }

    /// <summary>The places that wanted a mullion and were too short for it.</summary>
    static HashSet<string> Short(JsonObject? note) => (note?["bare"] as JsonArray)?.Select(p => p!.ToString()).ToHashSet() ?? [];

    /// <summary>
    /// What was usual in a wall before a change, and all that stood in it: cells and lines that come new take after it. So does
    /// a piece of an old line or border that has only now got room for a mullion, but not one where none was wanted.
    /// </summary>
    sealed class Before
    {
        public readonly Element? Panel;
        public readonly Dictionary<string, string?> Mullions;
        public readonly HashSet<ElementId> Parts;
        readonly Dictionary<string, string?> usual = [];
        readonly HashSet<string> framed = [], empty = [];
        readonly List<ElementId> upright, across;

        public Before(Wall wall, CurtainShape shape, JsonObject? note)
        {
            (Panel, Mullions, Parts) = (Usual(wall, shape, note), Frames(wall, shape, note), shape.Parts);
            (upright, across) = (shape.Verticals.Select(l => l.Element.Id).ToList(), shape.Horizontals.Select(l => l.Element.Id).ToList());
            var (asked, few) = (note?["mullions"] as JsonObject ?? [], Short(note));
            foreach (var (at, general) in Mullions)
                foreach (var line in LinesOf(at, shape))
                {
                    IsOwn(shape, asked, at, line, general, out var own);
                    usual[line] = own ?? (few.Contains(line) ? general : null);
                    foreach (var piece in shape.Pieces(line)) if (shape.Mullions.ContainsKey(piece)) framed.Add(piece); else if (!few.Contains(piece)) empty.Add(piece);
                }
        }

        /// <summary>The name that a line or a border had then. Null for a new line.</summary>
        string? Named(string line, CurtainShape now) => line[0] is not ('v' or 'h') ? line
            : (line[0] == 'v' ? upright : across).IndexOf(LineOf(line, now).Id) is var i and >= 0 ? $"{line[0]}{i + 1}" : null;

        public bool Had(string line, CurtainShape now) => Named(line, now) is not null;
        /// <summary>What is usual on a line or a border, by the names of now.</summary>
        public string? On(string at, string line, CurtainShape now) => Named(line, now) is { } then ? usual[then] : Mullions[at];

        /// <summary>Whether none was wanted where this piece is now: on the same line or border, between the same of the old lines.</summary>
        public bool IsEmpty(string piece, CurtainShape now)
        {
            var (line, place) = (piece[..piece.IndexOf(':')], piece[(piece.IndexOf(':') + 1)..].Split('/'));
            var (lines, then) = line[0] == 'v' || line is "start" or "end" ? (now.Horizontals, across) : (now.Verticals, upright);
            var (index, old) = (int.Parse(place[0]), lines.Select(l => then.IndexOf(l.Element.Id)).ToList());
            int from = old.Take(index - 1).LastOrDefault(i => i >= 0, -1) + 2, to = old.Skip(index - 1).FirstOrDefault(i => i >= 0, then.Count) + 1;
            var were = Enumerable.Range(from, Math.Max(0, to - from + 1)).Select(i => $"{Named(line, now)}:{i}").ToHashSet();
            // There may be several pieces of a border over one column: the same one of them tells, or else all of them.
            bool Any(HashSet<string> of, bool same) => of.Any(p => were.Contains(p.Split('/')[0]) && (!same || p.Split('/').Skip(1).SequenceEqual(place.Skip(1))));
            return Any(empty, true) && !Any(framed, true) || Any(empty, false) && !Any(framed, false);
        }
    }

    public override Element Create(Work work, Args a)
    {
        var (type, level, place, look) = (work.Get<WallType>(a, "type"), work.Get<Level>(a, "level"), WallElementKind.Axis(a), new WallElementKind.Look(work, a));
        // Revit does not cut a grid with mullions that stands already. So the outline is drawn while the wall has a type that puts nothing into it.
        var bare = look.Drawn ? Bare(type) : null;
        var wall = work.Stage.Put(Wall.Create(work.Doc, place, (bare ?? type).Id, level.Id, look.High - look.Low, look.Low - level.ProjectElevation, a.Text("outside") == "right", false));
        if (bare is not null)
        {
            look.Draw(work, wall, a, place);
            wall.WallType = type;
            work.Doc.Delete(bare.Id);
        }
        Arrange(work, wall, a, null, false);
        return wall;
    }

    /// <summary>A copy of the type without lines and mullions.</summary>
    static WallType Bare(WallType type)
    {
        var bare = (WallType)type.Duplicate(Guid.NewGuid().ToString());
        foreach (var way in new[] { GridRules.Wall.Upright, GridRules.Wall.Across }) bare.get_Parameter(way.Rule).Set(0);
        foreach (var (_, auto) in GridRules.Wall.Frames) bare.get_Parameter(auto).Set(ElementId.InvalidElementId);
        return bare;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var (wall, note) = ((Wall)e, Note.Read(e));
        WallElementKind.FreeTop(work, wall, a);
        // Nobody has asked for none where only the room was too small: a longer piece in the same place gets its mullion.
        a.Drop("mullions", m => !m.Has("mullion") && Short(note).Contains(m.Text("at")));
        var place = a.AnyNew("start_mm", "end_mm", "bulge_mm") ? WallElementKind.Axis(a) : null;
        // A straight wall that is given an arc silently stays as it is, and so does a curved one that is given a line.
        if (place is not null && place.GetType() != ((LocationCurve)wall.Location).Curve.GetType()) return false;
        // What is drawn Revit stretches in its own way, and the mullions along it do not let it be drawn again.
        if (a.New("contour_mm") || wall.SketchId != ElementId.InvalidElementId && (place is not null || a.AnyNew("bottom_mm", "height_mm")))
        {
            _ = new WallElementKind.Look(work, a);
            Free(wall, a);
            return false;
        }
        var shape = new CurtainShape(wall);
        // Another type brings what is usual with it.
        var was = a.New("type") ? null : new Before(wall, shape, note);
        Leave(work, wall, shape, a, place);
        if (a.New("type")) Retype(work, wall, work.Get<WallType>(a, "type"));
        if (a.New("outside")) wall.Flip();
        if (place is not null) WallElementKind.Put(wall, place);
        if (a.New("level")) wall.Set(BuiltInParameter.WALL_BASE_CONSTRAINT, work.Get<Level>(a, "level").Id, a.Where("level"));
        if (a.New("bottom_mm")) wall.Set(BuiltInParameter.WALL_BASE_OFFSET, a.Number("bottom_mm").Ft(), a.Where("bottom_mm"));
        if (a.New("height_mm")) wall.Set(BuiltInParameter.WALL_USER_HEIGHT_PARAM, a.Number("height_mm").Ft(), a.Where("height_mm"));
        Arrange(work, wall, a, was, true);
        Free(wall, a);
        return true;
    }

    /// <summary>Whoever names other heights wants the wall no longer under its roof.</summary>
    static void Free(Wall wall, Args a) { if (a.AnyNew("contour_mm", "bottom_mm", "height_mm")) FitWall.Bring(wall, null); }

    public override void Tell(Work work, Element e, JsonObject values) => FitWall.Tell(work, (Wall)e, values);
    public override Action<Element>? Keeps(Element element) => FitWall.Keeps((Wall)element);

    /// <summary>Own lines that the wall will not reach any more go first: Revit does not make a wall smaller than its mullions need.</summary>
    static void Leave(Work work, Wall wall, CurtainShape shape, Args a, Curve? place)
    {
        double Along(double at)
        {
            if (place is null) return at;
            using var hit = place.Project(shape.Point(at, 0) is var p ? new(p.X, p.Y, place.GetEndPoint(0).Z) : null);
            return place.ComputeNormalizedParameter(hit.Parameter) * place.Length.Mm();
        }
        var (length, height) = (place?.Length.Mm() ?? shape.LengthMm, a.Number("height_mm"));
        Remove(work, shape.Verticals.Where(l => Along(l.At) is var at && (at < 1 || at > length - 1)).Concat(shape.Horizontals.Where(l => l.At > height - 1)));
    }

    /// <summary>Takes away those of the lines that Revit lets go, with their mullions.</summary>
    static void Remove(Work work, IEnumerable<CurtainShape.GridLine> lines)
    {
        if (lines.Where(l => !l.IsLaid).Select(l => l.Element.Id).ToList() is { Count: > 0 } own) work.Doc.Delete(own);
    }

    /// <summary>
    /// What the new type puts itself comes with it. One that lays lines begins from nothing, or what the wall had of its
    /// own would be left between them; under any other the lines and what stands on them stay.
    /// </summary>
    static void Retype(Work work, Wall wall, WallType type)
    {
        wall.WallType = type;
        work.Doc.Regenerate();
        if (!IsRuled(wall)) return;
        var shape = new CurtainShape(wall);
        if (shape.Mullions.Values.Where(m => !m.Lock).Select(m => m.Id).ToList() is { Count: > 0 } own) work.Doc.Delete(own);
        Remove(work, shape.Verticals.Concat(shape.Horizontals));
        work.Doc.Regenerate();
        if (GridRules.Put(type, BuiltInParameter.AUTO_PANEL_WALL) is not ElementType usual) return;
        shape = new CurtainShape(wall);
        using var grid = wall.CurtainGrid;
        foreach (var fill in shape.Cells().Select(shape.Fill).OfType<Element>().Where(f => f.GetTypeId() != usual.Id)) Put(grid, fill, usual);
    }

    static void Put(CurtainGrid grid, Element fill, ElementType type)
    {
        // Revit lets nothing be set to loose what already is.
        if (fill.Pinned) fill.Pinned = false;
        if (type is FamilySymbol { IsActive: false } symbol) symbol.Activate();
        grid.ChangePanelType(fill, type);
    }

    /// <summary>Brings the grid and what stands in it to the asked values, one after another, because each depends on the ones before.</summary>
    /// <param name="stood">The wall was there before the command.</param>
    static void Arrange(Work work, Wall wall, Args a, Before? was, bool stood)
    {
        work.Doc.Regenerate();
        if (a.Group("grid") is { } grid)
            foreach (var (name, upright) in new[] { ("verticals", true), ("horizontals", false) })
            {
                var (from, shift, count, rule) = (name + "_from", name + "_shift_mm", name + "_count", RuleOf(wall, upright));
                if (new[] { from, shift, count }.FirstOrDefault(f => grid.Has(f) && (rule == "" || rule == "count" != (f == count))) is { } odd)
                    throw new Refusal("bad_args", $"Type '{wall.WallType.Name}' {(rule == "" ? $"does not lay out these lines itself: name them in {name}" : rule == "count" ? "lays out these lines by count, not by spacing" : "lays out these lines by spacing, not by count")}", grid.Where(odd));
                Pattern(wall, grid, name, upright);
                work.Doc.Regenerate();
                if (grid.Has(name)) Lay(work, wall, grid, name, upright);
                else if (grid.Names(name)) Relay(work, wall, grid, name, upright);
            }
        Merge(work, wall, a);
        Fill(work, wall, a, was);
        var (shape, empty) = Frame(work, wall, a, was, stood);
        Remember(work, wall, a, was, shape, empty);
    }

    /// <summary>Tells the wall what the rule of its type leaves to it.</summary>
    static void Pattern(Wall wall, Args grid, string name, bool upright)
    {
        var (from, shift, count) = (name + "_from", name + "_shift_mm", name + "_count");
        if (grid.Has(count)) wall.Set(Parts(upright), (int)grid.Number(count), grid.Where(count));
        using var inner = wall.CurtainGrid;
        if (grid.Has(from) && From[Array.IndexOf(upright ? AlongFrom : UpFrom, grid.Text(from))] is var side) { if (upright) inner.Grid1Justification = side; else inner.Grid2Justification = side; }
        if (grid.Has(shift) && grid.Number(shift).Ft() is var by) { if (upright) inner.Grid1Offset = by; else inner.Grid2Offset = by; }
    }

    /// <summary>
    /// Notes what the wall has of its own, or it could not be told from what stands there by chance. What is the same as
    /// the type puts is left out, so that it goes on following the type. So is noted where a mullion is wanted and does not stand.
    /// </summary>
    /// <param name="empty">Where none was wanted before, by the names of now.</param>
    static void Remember(Work work, Wall wall, Args a, Before? was, CurtainShape shape, List<string> empty)
    {
        string? Put(BuiltInParameter auto) => GridRules.Put(wall.WallType, auto)?.UniqueId;
        var (panel, mullions) = (a.Has("panel") ? work.Get<ElementType>(a, "panel").UniqueId : null, new JsonObject());
        foreach (var (at, usual) in was?.Mullions ?? [])
        {
            mullions[at] = usual;
            foreach (var line in LinesOf(at, shape)) if (was!.On(at, line, shape) is var own && own != usual) mullions[line] = own;
        }
        foreach (var piece in empty) mullions[piece] = null;
        foreach (var m in a.List("mullions")) mullions[m.Text("at")] = m.Has("mullion") ? work.Get<MullionType>(m, "mullion").UniqueId : null;
        foreach (var (at, auto) in GridRules.Wall.Frames) if (mullions[at]?.ToString() == Put(auto)) mullions.Remove(at);
        var note = Note.Read(wall) ?? [];
        (note["panel"], note["mullions"]) = (panel == Put(BuiltInParameter.AUTO_PANEL_WALL) ? null : panel, mullions);
        note["cells"] = new JsonArray(a.List("cells").Select(c => (JsonNode)c.Text("cell")).ToArray());
        var bare = new JsonArray();
        foreach (var (at, auto) in GridRules.Wall.Frames)
            foreach (var line in LinesOf(at, shape))
            {
                var pieces = shape.Pieces(line).ToList();
                bool IsWanted(string piece) => (new[] { piece, line, at }.FirstOrDefault(mullions.ContainsKey) is { } named ? mullions[named]?.ToString() : Put(auto)) is not null;
                var none = pieces.Where(p => !shape.Mullions.ContainsKey(p) && IsWanted(p)).ToList();
                foreach (var name in none.Count == pieces.Count && none.Count > 1 ? none.Prepend(line) : none) bare.Add((JsonNode)name);
            }
        note["bare"] = bare.Count > 0 ? bare : null;
        Note.Write(wall, note);
    }

    static void Move(Work work, CurtainShape shape, bool upright, CurtainShape.GridLine line, double at)
    {
        // The type holds its lines where it has laid them.
        if (line.Element.Lock) line.Element.Lock = false;
        ElementTransformUtils.MoveElement(work.Doc, line.Element.Id, upright ? shape.Point(at, 0) - shape.Point(line.At, 0) : XYZ.BasisZ * (at - line.At).Ft());
    }

    /// <summary>
    /// Leaves only the lines of the type, each where it lays them. Only Revit knows these places: it does not take a moved
    /// line back by itself, but it lays them on another wall that is made for a moment.
    /// </summary>
    static void Relay(Work work, Wall wall, Args grid, string name, bool upright)
    {
        var shape = new CurtainShape(wall);
        var (lines, laid) = (shape.Of(upright), shape.Of(upright).Where(l => l.IsLaid).ToList());
        if (ByRule(lines)) return;
        Remove(work, lines);
        work.Doc.Regenerate();
        if (laid.Count == 0) return;
        var fresh = Wall.Create(work.Doc, ((LocationCurve)wall.Location).Curve, wall.WallType.Id, wall.LevelId, shape.HeightMm.Ft(), 1e6.Ft(), wall.Flipped, false);
        work.Doc.Regenerate();
        Pattern(fresh, grid, name, upright);
        work.Doc.Regenerate();
        var places = new CurtainShape(fresh).Of(upright).Select(l => l.At).ToList();
        work.Doc.Delete(fresh.Id);
        if (laid.Count != places.Count) throw new Refusal("revit_refused", $"Revit did not return the lines to where type '{wall.WallType.Name}' places them. Delete the curtain wall and build it again", grid.Where(name));
        foreach (var (line, at) in laid.Zip(places))
        {
            Move(work, shape, upright, line, at);
            line.Element.Lock = true;
        }
        work.Doc.Regenerate();
    }

    /// <summary>
    /// Brings the lines of one way to the asked places. A line that goes on stays the same element, with what stands on
    /// it. One that the type has laid can be moved but never taken away.
    /// </summary>
    static void Lay(Work work, Wall wall, Args grid, string name, bool upright)
    {
        var shape = new CurtainShape(wall);
        var (asked, most) = (grid.List(name), upright ? shape.LengthMm : shape.HeightMm);
        var places = asked.Select(l => l.Number("at_mm")).ToList();
        for (int i = 0; i < places.Count; i++)
        {
            if (places[i] > most - 1) throw new Refusal("bad_args", $"The line at {places[i]} mm does not fall inside the curtain wall: {(upright ? "its length" : "its height")} is {most} mm", asked[i].Where("at_mm"));
            if (i > 0 && places[i] - places[i - 1] < 1) throw new Refusal("bad_args", $"Name the lines in order, {(upright ? "from the curtain wall start" : "from bottom to top")}, each one once", asked[i].Where("at_mm"));
        }
        // Named, they no longer go by the rule, even where they stand in the same places.
        foreach (var l in shape.Of(upright).Where(l => l.ByType)) l.Element.Lock = false;
        var now = shape.Of(upright).ToList();
        var spare = now.Where(l => !places.Any(p => Math.Abs(p - l.At) <= Sheet.LengthTolerance)).ToList();
        var add = new List<double>();
        foreach (var at in places.Where(p => !now.Any(l => Math.Abs(p - l.At) <= Sheet.LengthTolerance)).ToList())
        {
            // The nearest line that is not needed where it is, with nothing between it and the place.
            var near = spare.Where(l => !now.Any(o => o != l && (o.At - l.At) * (o.At - at) <= 0)).OrderByDescending(l => l.IsLaid).ThenBy(l => Math.Abs(l.At - at)).FirstOrDefault();
            if (near is null) { add.Add(at); continue; }
            Move(work, shape, upright, near, at);
            spare.Remove(near);
            now[now.IndexOf(near)] = near with { At = at };
        }
        if (spare.Where(l => l.IsLaid).Select(l => l.At).ToList() is { Count: > 0 } laid)
            throw new Refusal("bad_args", $"The lines at {string.Join(", ", laid)} mm are placed by type '{wall.WallType.Name}' itself, they cannot be removed, only moved. Name them too, set null so that all lines follow the type, or take a type without spacing", grid.Where(name));
        foreach (var l in spare) work.Doc.Delete(l.Element.Id);
        work.Doc.Regenerate();
        using var inner = wall.CurtainGrid;
        foreach (var at in add) inner.AddGridLine(!upright, shape.On(upright, at) ?? throw new Refusal("bad_args", $"The line at {at} mm misses the curtain wall", grid.Where(name)), false);
        work.Doc.Regenerate();
    }

    static bool IsCell(string name, CurtainShape shape, out (int Column, int Row) cell)
    {
        var parts = Regex.Match(name, @"^(\d{1,4}):(\d{1,4})$");
        cell = parts.Success ? (int.Parse(parts.Groups[1].Value), int.Parse(parts.Groups[2].Value)) : default;
        var at = cell;
        return shape.Cells().Any(c => c.Contains(at));
    }

    static (int Column, int Row) Cell(Args at, string field, CurtainShape shape) => IsCell(at.Text(field), shape, out var cell) ? cell
        : throw new Refusal("bad_args", $"There is no cell '{at.Text(field)}'. Use 'column:row', e.g. 2:1; the curtain wall has columns: {shape.Columns}, rows: {shape.Rows}{(shape.Outline is null ? "" : ", there are no cells outside its contour")}", at.Where(field));

    /// <summary>Takes away the pieces of lines inside the united cells and gives back those around them.</summary>
    static void Merge(Work work, Wall wall, Args a)
    {
        if (!a.Has("cells")) return;
        var shape = new CurtainShape(wall);
        if (a.Drop("cells", c => !IsCell(c.Text("cell"), shape, out _) || c.Has("to") && !IsCell(c.Text("to"), shape, out _)) is { Length: > 0 } gone)
            work.Say($"Cells {string.Join(", ", gone)} do not exist in the new grid, what stood in them went with them");
        var named = a.List("cells").Where(c => c.Names("to")).ToList();
        var whole = named.Select(c => (Args: c, From: Cell(c, "cell", shape), To: c.Has("to") ? Cell(c, "to", shape) : Cell(c, "cell", shape))).ToList();
        foreach (var w in whole) if (w.To.Column < w.From.Column || w.To.Row < w.From.Row) throw new Refusal("bad_args", "Name a merged cell from the lower corner nearest to the start to the upper far one", w.Args.Where("to"));
        int Of((int Column, int Row) p) => whole.FindIndex(w => p.Column >= w.From.Column && p.Column <= w.To.Column && p.Row >= w.From.Row && p.Row <= w.To.Row);
        for (int i = 0; i < whole.Count; i++)
            for (int j = 0; j < i; j++)
                if (whole[i].From.Column <= whole[j].To.Column && whole[j].From.Column <= whole[i].To.Column && whole[i].From.Row <= whole[j].To.Row && whole[j].From.Row <= whole[i].To.Row)
                    throw new Refusal("bad_args", $"The cell already belongs to {whole[j].Args.Text("cell")}", whole[i].Args.Where("cell"));
        // All that was one with a named cell comes apart, unless it is named to be one again.
        var apart = shape.Cells().Where(c => whole.Any(w => c.Contains(w.From))).SelectMany(c => c).ToHashSet();
        var turned = shape.Between().Where(p => apart.Contains(p.A) || Of(p.A) >= 0 || Of(p.B) >= 0)
            .Select(p => (p.Piece, Goes: Of(p.A) >= 0 && Of(p.A) == Of(p.B))).Where(p => shape.IsThere(p.Piece) == p.Goes).ToList();
        // Revit does not take a piece of a line away from under a mullion.
        Free(work, turned.Where(p => p.Goes).Select(p => shape.Mullions.GetValueOrDefault(p.Piece)).OfType<Mullion>());
        foreach (var (piece, goes) in turned)
        {
            var (line, segment) = (LineOf(piece[..piece.IndexOf(':')], shape), shape.Segment(piece));
            if (goes) line.RemoveSegment(segment);
            else line.AddSegment(segment);
        }
        work.Doc.Regenerate();
    }

    /// <summary>Takes mullions away, those that the type holds too.</summary>
    static void Free(Work work, IEnumerable<Mullion> mullions)
    {
        var all = mullions.ToList();
        foreach (var m in all.Where(m => m.Lock)) m.Lock = false;
        if (all.Count > 0) work.Doc.Delete(all.Select(m => m.Id).ToList());
    }

    static void Fill(Work work, Wall wall, Args a, Before? was)
    {
        if (!a.Names("panel") && !a.Names("cells")) return;
        var shape = new CurtainShape(wall);
        var (named, cells) = (a.List("cells"), shape.Cells());
        var general = a.New("panel") ? work.Get<ElementType>(a, "panel") : null;
        foreach (var c in named)
            if (Cell(c, "cell", shape) is var at && cells.First(x => x.Contains(at)) is var cell && NameOf(cell) != c.Text("cell")) throw new Refusal("bad_args", $"Cell {c.Text("cell")} is part of merged cell {NameOf(cell)}", c.Where("cell"));
        using (var grid = wall.CurtainGrid)
            foreach (var cell in cells)
            {
                var (own, fill) = (named.FirstOrDefault(c => c.Text("cell") == NameOf(cell) && c.Has("panel")), shape.Fill(cell));
                var type = own is not null ? work.Get<ElementType>(own, "panel") : general is not null && (was is null || fill?.GetTypeId() == was.Panel?.Id) ? general
                    : was is not null && fill is not null && !was.Parts.Contains(fill.Id) ? was.Panel as ElementType : null;
                if (type is null || fill is null || fill.GetTypeId() == type.Id) continue;
                Put(grid, fill, type);
            }
        work.Doc.Regenerate();
        if (!named.Any(c => c.Has("opens_to") || c.Has("faces"))) return;
        shape = new CurtainShape(wall);
        foreach (var c in named.Where(c => c.Has("opens_to") || c.Has("faces")))
        {
            if (shape.Fill([Cell(c, "cell", shape)]) is not FamilyInstance door || door is Panel) throw new Refusal("bad_args", "This cell has no door or window", c.Where(c.Has("faces") ? "faces" : "opens_to"));
            var here = c.At != a.Where("cells");
            InsertKind.Turn(work, c, "faces", InsertKind.Faces(door, wall), door.CanFlipFacing, door.flipFacing, here);
            work.Doc.Regenerate();
            InsertKind.Turn(work, c, "opens_to", InsertKind.OpensTo(door, wall), door.CanFlipHand, door.flipHand, here);
            work.Doc.Regenerate();
        }
    }

    /// <summary>Puts the mullions in their places. Returns the wall as it stands with them, and where none was wanted before.</summary>
    static (CurtainShape Shape, List<string> Empty) Frame(Work work, Wall wall, Args a, Before? was, bool stood)
    {
        var shape = new CurtainShape(wall);
        var all = GridRules.Wall.Frames.SelectMany(f => LinesOf(f.At, shape).SelectMany(line => shape.Pieces(line).Select(piece => (f.At, Line: line, Piece: piece)))).ToList();
        bool IsPlace(string at) => all.Any(p => at == p.Line || at == p.Piece) || GridRules.Wall.Frames.Any(f => f.At == at);
        a.Drop("mullions", m => !IsPlace(m.Text("at")));
        var asked = a.List("mullions").ToDictionary(m => m.Text("at"));
        if (asked.Values.FirstOrDefault(m => !IsPlace(m.Text("at"))) is { } odd)
            throw new Refusal("bad_args", $"There is no place '{odd.Text("at")}' in the grid. Vertical lines: {shape.Verticals.Count}, horizontal: {shape.Horizontals.Count}, rows: {shape.Rows}, columns: {shape.Columns}", odd.Where("at"));
        // What is only carried over from the model is no reason to refuse the rest, nor to try again where nothing has got longer.
        bool Named(string at) => at != a.At && at != a.Where("mullions");
        var few = a.AnyNew("type", "grid", "contour_mm", "bottom_mm", "height_mm", "start_mm", "end_mm", "bulge_mm") ? [] : Short(Note.Read(wall));
        var (wanted, empty) = (new List<(string Line, string Piece, MullionType? Type, string At)>(), new List<string>());
        foreach (var (at, line, piece) in all)
        {
            if ((asked.GetValueOrDefault(piece) ?? asked.GetValueOrDefault(line) ?? asked.GetValueOrDefault(at)) is { } m)
            {
                if (Named(m.At) || !few.Contains(piece)) wanted.Add((line, piece, GridRules.Mullion(work, m, line != at), m.At));
                continue;
            }
            if (was is null) continue;
            var (had, type) = (was.Had(line, shape), was.On(at, line, shape) is { } usual ? work.Doc.GetElement(usual) as MullionType : null);
            if (!had) wanted.Add((line, piece, type, a.At));
            // An old line keeps what stands on it. Where nothing does, the piece may have come within the outline only now, or Revit has lost its mullion.
            else if (type is null || shape.Mullions.ContainsKey(piece)) continue;
            else if (was.IsEmpty(piece, shape)) empty.Add(piece);
            else if (!ByType(at, type) && (line != at || !IsRuled(wall))) wanted.Add((line, piece, type, a.At));
        }
        bool Differs((string, string Piece, MullionType? Type, string) p) => TypeIn(shape.Mullions.GetValueOrDefault(p.Piece))?.Id != p.Type?.Id;
        // Where the type itself puts the same one and there is none, the piece is too short for it.
        bool ByType(string at, MullionType type) => GridRules.Wall.Frames.Any(f => f.At == at && GridRules.Put(wall.WallType, f.Auto)?.Id == type.Id);
        bool IsBare((string Line, string Piece, MullionType? Type, string) p) => p.Line[0] is not ('v' or 'h') && p.Type is not null && !shape.Mullions.ContainsKey(p.Piece) && !ByType(p.Line, p.Type);

        Free(work, shape.Astray);
        var bare = wanted.Where(IsBare).ToList();
        if (IsRuled(wall))
        {
            if (bare.Find(p => Named(p.At)).At is { } place) throw new Refusal("not_supported", $"Here the lines are laid out by type '{wall.WallType.Name}', and only it places the edge mullions: name them in mullions of command curtain_type.change or take a type without spacing", place);
        }
        else if (bare.Count > 0)
        {
            Edge(work, wall, bare.GroupBy(p => p.Line).ToDictionary(g => g.Key, g => g.First().Type!));
            shape = new CurtainShape(wall);
            // In a new wall there is nothing to remember: there the piece is too short, and that is told below.
            if (stood && bare.Find(p => Named(p.At) && IsBare(p)) is { Piece: not null } still)
                throw new Refusal("revit_refused", $"Revit remembers that the mullion placed by the type was removed from place {still.Piece}, and no longer places it there. Delete the curtain wall and build it again", still.At);
        }
        var other = wanted.Where(Differs).ToList();
        foreach (var (_, piece, type, _) in other.Where(p => p.Type is not null && shape.Mullions.ContainsKey(p.Piece)))
        {
            var mullion = shape.Mullions[piece];
            if (mullion.Lock) mullion.Lock = false;
            mullion.MullionType = type;
        }
        Free(work, other.Where(p => p.Type is null).Select(p => shape.Mullions[p.Piece]));
        // Revit puts one where the middle of the given line is, so it is given only what the outline has left of a piece.
        foreach (var (line, piece, type, _) in other.Where(p => p.Line[0] is 'v' or 'h' && p.Type is not null && !shape.Mullions.ContainsKey(p.Piece)))
            try { using var made = LineOf(line, shape).AddMullions(shape.Within(piece), type, true); }
            // Then it is told below that there is none.
            catch (Autodesk.Revit.Exceptions.ArgumentException) when (shape.Outline is not null) { }
        work.Doc.Regenerate();
        var now = new CurtainShape(wall);
        var none = wanted.Where(p => p.Type is not null && !now.Mullions.ContainsKey(p.Piece)).Select(p => p.Piece).ToList();
        if (none.Count > 0) work.Say($"No mullion was placed at {string.Join(", ", none)}: the segment is too short for it, or a person removed there the mullion placed by the type");
        return (now, empty);
    }

    /// <summary>
    /// Only a type puts mullions on the borders, so the wall takes such a type for a moment. They stay when it goes. Not
    /// set loose before: Revit never again puts one where a loose one was taken away.
    /// </summary>
    static void Edge(Work work, Wall wall, Dictionary<string, MullionType> lines)
    {
        var own = wall.WallType;
        var helper = (WallType)own.Duplicate(Guid.NewGuid().ToString());
        foreach (var (at, auto) in GridRules.Wall.Frames) if (lines.TryGetValue(at, out var type)) helper.get_Parameter(auto).Set(type.Id);
        wall.WallType = helper;
        work.Doc.Regenerate();
        wall.WallType = own;
        work.Doc.Delete(helper.Id);
        work.Doc.Regenerate();
    }
}
