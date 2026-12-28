using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A section that is led along a wall or the edge of a slab. It lives in a family of its own, and Revit lets it be drawn only in the file of that family.</summary>
sealed class ProfileKind : ElementKind
{
    public override string Name => "profile";
    public override string Group => "walls";
    public override string Title => "profile: your own cross section for a cornice, belt course, baseboard, rustication groove, slab edge, fascia, gutter";
    public override string Synonyms => "own cross section, cross section, cornice profile";
    public override Type UniqueByName => typeof(FamilySymbol);
    public override bool Is(Element e) => e is FamilySymbol { Category.BuiltInCategory: BuiltInCategory.OST_ProfileFamilies };
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Profile name"),
        new("contour_mm", Kind.Contour, "Section corners [x, y] in order, mm: x goes outward from the wall face, and for a groove into the wall, y goes up, point [0, 0] sits on the face at the height where the profile is. "
            + Figure.Arcs) { Arcs = true },
    ];

    public override JsonObject Read(Work work, Element e) => new() { ["name"] = e.Name, ["contour_mm"] = Drawn(work, (FamilySymbol)e) };

    /// <summary>How long the files of families have been opened for one request.</summary>
    static readonly ConditionalWeakTable<Work, Stopwatch> opened = [];
    const int Patience = 25_000;

    /// <summary>The outline as it is drawn, X out of the wall and Y up. The project does not show it, only the file of the family does, and to open that takes a moment.</summary>
    static JsonNode Drawn(Work work, FamilySymbol profile)
    {
        var clock = opened.GetOrCreateValue(work);
        if (clock.ElapsedMilliseconds > Patience) return "not read: there are too many profiles, ask about this one separately";
        Document? file = null;
        clock.Start();
        try
        {
            file = profile.Document.EditFamily(profile.Family);
            var types = file.FamilyManager;
            if (types.Types.Size > 1)
            {
                using var choose = new Transaction(file, "Archi");
                choose.Start();
                types.CurrentType = types.Types.Cast<FamilyType>().First(t => t.Name == profile.Name);
                choose.Commit();
            }
            return Figure.Drawn(Lines(file).Select(l => l.GeometryCurve).ToList(), Transform.Identity) is [var only] ? only.Json(0) : "the section is not a single contour";
        }
        catch (Exception e) when (e is Refusal or Autodesk.Revit.Exceptions.ApplicationException) { return $"the section cannot be read: {e.Message}"; }
        finally
        {
            file?.Close(false);
            clock.Stop();
        }
    }

    static IEnumerable<DetailCurve> Lines(Document file) => new FilteredElementCollector(file).OfClass(typeof(CurveElement)).OfType<DetailCurve>();

    public override Element? Begin(Work work, Element? element, Args a, Transactor transact)
    {
        if (element is not null && !a.New("contour_mm")) return null;
        var shape = Figure.Asked(a, 0);
        var old = (element as FamilySymbol)?.Family;
        if (old?.GetFamilySymbolIds().Count > 1) throw new Refusal("not_supported", $"Family '{old.Name}' has several types, and dimensions set their sections: family_type.change", a.Where("contour_mm"));
        var file = old is null ? work.Doc.Application.NewFamilyDocument(Template(work.Doc, a)) : work.Doc.EditFamily(old);
        try
        {
            using var draw = new Transaction(file, Title);
            draw.Start();
            file.Delete(Lines(file).Select(l => l.Id).ToList());
            var plan = new FilteredElementCollector(file).OfClass(typeof(ViewPlan)).Cast<View>().First(v => !v.IsTemplate);
            foreach (var side in shape.Sides) file.FamilyCreate.NewDetailCurve(plan, side);
            if (draw.Commit() != TransactionStatus.Committed) throw new Refusal("revit_refused", "Revit did not accept this section", a.Where("contour_mm"));
            var family = file.LoadFamily(work.Doc, new Over());
            return family is null ? null : work.Doc.GetElement(family.GetFamilySymbolIds().Single());
        }
        finally { file.Close(false); }
    }

    /// <summary>Any language will do: the file has nothing but two planes in it.</summary>
    static string Template(Document doc, Args a)
    {
        var path = doc.Application.FamilyTemplatePath;
        string[] names = ["Metric Profile.rft", Localized.Metric + Localized.Profile + ".rft", "Profile.rft"];
        foreach (var folder in new[] { path, Path.GetDirectoryName(path?.TrimEnd('\\', '/')) }.Where(Directory.Exists))
            foreach (var name in names)
                if (Directory.EnumerateFiles(folder!, name, new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).FirstOrDefault() is { } found) return found;
        throw new Refusal("not_found", $"Family template '{names[0]}', from which a profile is made, was not found. Looked in the Revit template folder: {path}. Load a ready profile from a file", a.At);
    }

    sealed class Over : IFamilyLoadOptions
    {
        public bool OnFamilyFound(bool inUse, out bool values) => values = true;
        public bool OnSharedFamilyFound(Family shared, bool inUse, out FamilySource source, out bool values) { source = FamilySource.Family; return values = true; }
    }

    public override Element Create(Work work, Args a)
    {
        var made = (FamilySymbol?)work.Begun ?? throw new Refusal("revit_refused", "Revit did not load the profile family", a.At);
        Call(made, a);
        made.Activate();
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("name")) Call((FamilySymbol)e, a);
        return true;
    }

    /// <summary>The family is shown first in the lists of Revit, so it bears the same name.</summary>
    static void Call(FamilySymbol profile, Args a)
    {
        Rename(profile, a);
        if (profile.Family.GetFamilySymbolIds().Count == 1) profile.Family.Name = a.Text("name");
    }
}

sealed class WallSweepTypeKind : ElementKind
{
    public override string Name => "wall_sweep_type";
    public override string Group => "walls";
    public override string Title => "cornice, belt course, baseboard or rustication type: profile, material, how it behaves at openings";
    public override string Synonyms => "baseboard type, cornice type";
    public override Type UniqueByName => typeof(ElementType);
    public override bool Is(Element e) => e is ElementType { Category.BuiltInCategory: BuiltInCategory.OST_Cornices or BuiltInCategory.OST_Reveals } and not FamilySymbol;
    public static bool Groove(Element type) => type.Category.BuiltInCategory == BuiltInCategory.OST_Reveals;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Type name"),
        new("groove", Kind.Bool, "true: cut into the wall (groove, joint); false: stands out from it (cornice, belt course, baseboard)") { Optional = true, Otherwise = false },
        Field.Ref<FamilySymbol>("profile", "Profile, from profile.create or a loaded one", ElementKind.Of("profile").Is),
        Field.Ref<Material>("material", "Cornice material; a groove has no material of its own") with { Optional = true, None = true },
        Field.Mm("gap_mm", "At doors, windows and openings the profile stops this far short of them; null means it is cut exactly to the opening, a groove cannot do that", 0) with { Optional = true, None = true, Otherwise = 0 },
    ];

    public static FamilySymbol? Profile(Element type) => type.Document.GetElement(type.get_Parameter(Section(type)).AsElementId()) as FamilySymbol;
    static BuiltInParameter Section(Element type) => Groove(type) ? BuiltInParameter.REVEAL_PROFILE_PARAM : BuiltInParameter.WALL_SWEEP_PROFILE_PARAM;

    public override JsonObject Read(Work work, Element e) => new()
    {
        ["name"] = e.Name, ["groove"] = Groove(e), ["profile"] = Profile(e)?.UniqueId ?? "Revit's plain square 152.4 × 152.4 mm",
        ["material"] = work.Doc.GetElement(e.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.AsElementId() ?? ElementId.InvalidElementId)?.UniqueId,
        ["gap_mm"] = e.get_Parameter(BuiltInParameter.WALL_SWEEP_CUT_BY_INSERTS_PARAM)?.AsInteger() == 1 ? null : e.get_Parameter(BuiltInParameter.WALL_SWEEP_DEFAULT_SETBACK_PARAM).AsDouble().Mm(),
    };

    public override Element Create(Work work, Args a)
    {
        var name = a.Text("name");
        if (!NamingUtils.IsValidName(name)) throw new Refusal("bad_args", $"The name '{name}' has characters that Revit does not accept", a.Where("name"));
        var sort = a.Flag("groove") ? BuiltInCategory.OST_Reveals : BuiltInCategory.OST_Cornices;
        var pattern = new FilteredElementCollector(work.Doc).OfCategory(sort).WhereElementIsElementType().OfType<ElementType>().FirstOrDefault(Is)
            ?? throw new Refusal("not_found", $"The project has no {(a.Flag("groove") ? "cut-in" : "protruding")} profile type to use as a model for a new one", a.Where("groove"));
        var type = pattern.Duplicate(name);
        Change(work, type, a);
        return type;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.Flag("groove") != Groove(e)) throw new Refusal("not_supported", "A cornice does not turn into a groove: create another type and assign it", a.Where("groove"));
        Rename(e, a);
        bool all = a.ForNew;
        if (all || a.New("profile")) e.Set(Section(e), work.Get<FamilySymbol>(a, "profile").Id, a.Where("profile"));
        if (Groove(e) && a.Has("material")) throw new Refusal("bad_args", "A groove has no material of its own: it only cuts the wall", a.Where("material"));
        if (!Groove(e) && (all || a.New("material"))) e.Set(BuiltInParameter.MATERIAL_ID_PARAM, a.Has("material") ? work.Get<Material>(a, "material").Id : ElementId.InvalidElementId, a.Where("material"));
        if (!all && !a.New("gap_mm")) return true;
        if (Groove(e) && !a.Has("gap_mm")) throw new Refusal("bad_args", "A groove always stops at an opening: give a number, at least 0", a.Where("gap_mm"));
        if (!Groove(e)) e.Set(BuiltInParameter.WALL_SWEEP_CUT_BY_INSERTS_PARAM, a.Has("gap_mm") ? 0 : 1, a.Where("gap_mm"));
        if (a.Has("gap_mm")) e.Set(BuiltInParameter.WALL_SWEEP_DEFAULT_SETBACK_PARAM, a.Number("gap_mm").Ft(), a.Where("gap_mm"));
        return true;
    }
}

/// <summary>A profile along a wall: a cornice, a belt, a plinth, a groove. One goes level at some height, another upright at some place.</summary>
sealed class WallSweepKind : ElementKind
{
    public override string Name => "wall_sweep";
    public override string Group => "walls";
    public override string Title => "cornice, belt course, baseboard or rustication groove: a profile along the whole wall at a height or up it. At a corner two adjacent ones join by themselves";
    public override string Synonyms => "molding, trim band, rustication, cornice, baseboard, skirting, reveal, casing, fascia band, "
        + "facade decor, crown molding, chair rail, wall base";
    public override bool Is(Element e) => e is WallSweep;
    public override Field[] Fields =>
    [
        Field.Ref<ElementType>("type", "Type, from wall_sweep_type.create or a ready one", ElementKind.Of("wall_sweep_type").Is),
        Field.Ref<Wall>("wall", "Wall") with { Moves = true },
        new("side", Kind.Choice, "Which side of the wall: outside is the street side, inside the interior side") { Options = ["outside", "inside"], Moves = true },
        Field.Mm("height_mm", "Runs along the wall at this height above its level: point [0, 0] of the profile is here") with { Optional = true, None = true, Moves = true, Of = "left_mm" },
        Field.Mm("left_mm", "Runs up the wall at this place from its start. Given instead of height_mm. On a stacked wall, wall is the part it runs on") with { Optional = true, None = true, Moves = true, Of = "height_mm" },
        Field.Mm("out_mm", "How far the profile is moved outward from the wall face; minus means sunk into the wall, which is cut out under it") with { Optional = true, Otherwise = 0, Moves = true },
        new("flip_up", Kind.Bool, "The profile is mirrored: what went up goes down. On one running up the wall the top of the profile lies to the left, looking at this side of the wall, and on a mirrored one to the right") { Optional = true, Otherwise = false },
    ];

    static Wall Host(WallSweep sweep) => sweep.GetHostIds().Select(sweep.Document.GetElement).OfType<Wall>().First();

    public override JsonObject Read(Work work, Element e)
    {
        var sweep = (WallSweep)e;
        using var info = sweep.GetWallSweepInfo();
        var hosts = sweep.GetHostIds();
        double at = info.IsVertical ? new WallShape(Host(sweep)).Along(At(Middle(sweep), info.Distance)).Left : Height(sweep, info).Mm();
        // One that goes upright stays within one part of a stacked wall.
        string Called(Wall wall) => (info.IsVertical ? wall : Stack.Of(wall).Whole).UniqueId;
        return new()
        {
            ["type"] = work.Doc.GetElement(e.GetTypeId()).UniqueId, ["wall"] = hosts.Count == 1 ? Called(Host(sweep)) : $"one for several walls: {string.Join(", ", hosts.Select(h => work.NameOf(work.Doc.GetElement(h))))}",
            ["side"] = SideOf(sweep), ["height_mm"] = info.IsVertical ? null : at, ["left_mm"] = info.IsVertical ? at : null,
            ["out_mm"] = Outwards(sweep, info.WallOffset).Mm(), ["flip_up"] = info.IsProfileFlipped,
        };
    }

    /// <summary>Revit moves a groove into the wall by the same number that moves a cornice out of it.</summary>
    static double Outwards(Element sort, double shift) => WallSweepTypeKind.Groove(sort) ? 0 - shift : shift;

    /// <summary>The height from the level of the wall, feet. A person may count it from another level.</summary>
    static double Height(WallSweep sweep, WallSweepInfo info) => sweep.Document.GetElement(sweep.get_Parameter(BuiltInParameter.WALL_SWEEP_LEVEL_PARAM)?.AsElementId() ?? ElementId.InvalidElementId) is not Level from ? info.Distance
        : from.ProjectElevation + sweep.get_Parameter(BuiltInParameter.WALL_SWEEP_OFFSET_PARAM).AsDouble() - ((Level)sweep.Document.GetElement(Host(sweep).LevelId)).ProjectElevation;

    // Revit tells the place of an upright one by its own number on the line in the middle of the wall: feet along a straight
    // one, though not always from where it begins now, and the angle on an arc.
    static Curve Middle(Wall wall) => ((LocationCurve)wall.Location).Curve;
    static Curve Middle(WallSweep sweep) => Middle(Host(sweep));

    static XYZ At(Curve line, double number) => line is Arc arc ? arc.Center + (arc.XDirection * Math.Cos(number) + arc.YDirection * Math.Sin(number)) * arc.Radius
        : line.GetEndPoint(0) + ((Line)line).Direction * (number - line.GetEndParameter(0));

    /// <summary>What Revit is to be given for the asked place.</summary>
    static double Distance(Wall wall, Args a)
    {
        if (!a.Has("left_mm")) return a.Number("height_mm").Ft();
        var (line, at) = (Middle(wall), new WallShape(wall).OnFace(a.Number("left_mm"), 0));
        if (line is not Arc arc) return line.GetEndParameter(0) + (at - line.GetEndPoint(0)).DotProduct(((Line)line).Direction);
        double angle = Math.Atan2((at - arc.Center).DotProduct(arc.YDirection), (at - arc.Center).DotProduct(arc.XDirection));
        return angle < -1e-9 ? angle + 2 * Math.PI : angle;
    }

    /// <summary>
    /// Revit keeps the side by the way the wall stood when the profile was made: after the wall is turned over it still says
    /// the same, though the street is on the other side now. So this is seen from where the profile really is.
    /// </summary>
    public static string SideOf(WallSweep sweep)
    {
        var shape = new WallShape(Host(sweep));
        // One that goes along several walls lies near this one only by a part of it.
        var middles = Marks(sweep, shape).Select(m => m.Select(shape.DeepMm).ToList()).Select(d => (d.Min() + d.Max()) / 2 - shape.ThicknessMm / 2).ToList();
        return middles.Count == 0 ? "the profile is not visible" : middles.MinBy(Math.Abs) < 0 ? "outside" : "inside";
    }

    /// <summary>Points of every body it has, or of every face that a groove has left in its wall.</summary>
    static List<List<XYZ>> Marks(WallSweep sweep, WallShape shape)
    {
        static List<XYZ> Of(IEnumerable<Curve> lines) => lines.SelectMany(c => c.Tessellate()).ToList();
        if (!WallSweepTypeKind.Groove(sweep)) return Plan.Solids(sweep).SelectMany(SolidUtils.SplitVolumes).Select(b => Of(b.Edges.Cast<Edge>().Select(x => x.AsCurve()))).ToList();
        // Where two grooves cross, their bottoms are one face. The others tell all that the bottom does.
        bool Bottom(List<XYZ> face) => face.Select(shape.DeepMm).ToList() is var deep && deep.Max() - deep.Min() < Sheet.LengthTolerance;
        return sweep.GetHostIds().Select(sweep.Document.GetElement).SelectMany(w => Plan.Bodies(w).SelectMany(b => b.Faces.Cast<Face>()).Where(f => w.GetGeneratingElementIds(f).Contains(sweep.Id)))
            .SelectMany(f => f.GetEdgesAsCurveLoops()).Select(Of).Where(f => !Bottom(f)).ToList();
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        var sweep = (WallSweep)e;
        values["length_mm"] = e.get_Parameter(BuiltInParameter.CURVE_ELEM_LENGTH).AsDouble().Mm();
        // Places along several walls have no common start.
        if (sweep.GetHostIds().Count > 1) return;
        var wall = Host(sweep);
        var (shape, zero, upright) = (new WallShape(wall), ((Level)work.Doc.GetElement(wall.LevelId)).ProjectElevation.Mm(), values["left_mm"] is not null);
        bool inside = values["side"]?.ToString() == "inside";
        var pieces = new List<(double From, double To, double Low, double High, double In, double Out)>();
        foreach (var mark in Marks(sweep, shape))
        {
            var (at, deep) = (mark.Select(shape.Along).ToList(), mark.Select(p => inside ? shape.DeepMm(p) - shape.ThicknessMm : -shape.DeepMm(p)).ToList());
            pieces.Add((at.Min(p => p.Left), at.Max(p => p.Left), at.Min(p => p.Height) - zero, at.Max(p => p.Height) - zero, deep.Min(), deep.Max()));
        }
        // Faces of one groove belong together where they lie side by side.
        for (int i = 0; i < pieces.Count; i++)
            for (int j = i + 1; j < pieces.Count; j++)
            {
                var (a, b) = (pieces[i], pieces[j]);
                if (upright ? a.Low > b.High + 1 || b.Low > a.High + 1 : a.From > b.To + 1 || b.From > a.To + 1) continue;
                pieces[i] = (Math.Min(a.From, b.From), Math.Max(a.To, b.To), Math.Min(a.Low, b.Low), Math.Max(a.High, b.High), Math.Min(a.In, b.In), Math.Max(a.Out, b.Out));
                pieces.RemoveAt(j);
                j = i;
            }
        values["pieces"] = new JsonArray(pieces.OrderBy(p => upright ? p.Low : p.From).Select(p => (JsonNode)new JsonObject
        {
            ["from_mm"] = Wire.Tidy(p.From), ["to_mm"] = Wire.Tidy(p.To), ["bottom_mm"] = Wire.Tidy(p.Low), ["top_mm"] = Wire.Tidy(p.High), ["reaches_out_mm"] = new JsonArray(Wire.Tidy(p.In), Wire.Tidy(p.Out)),
        }).ToArray());
    }

    public override BuiltInParameter[] Covers => [.. TypeOf, BuiltInParameter.WALL_SWEEP_LEVEL_PARAM, BuiltInParameter.WALL_SWEEP_OFFSET_PARAM, BuiltInParameter.WALL_SWEEP_WALL_OFFSET_PARAM];

    /// <summary>One that goes along a wall of several parts is led by the part at its height, one that goes upright by the named part.</summary>
    static Wall Bearer(Work work, Args a)
    {
        if (a.Has("left_mm")) return work.Get<Wall>(a, "wall");
        var stack = Stack.Called(work, a);
        return stack.At(stack.Zero + a.Number("height_mm"));
    }

    public override Element Create(Work work, Args a)
    {
        var (type, upright) = (work.Get<ElementType>(a, "type"), a.Has("left_mm"));
        if (a.Has("height_mm") == upright) throw new Refusal("bad_args", "Give one of the two: height_mm, the profile runs along the wall, or left_mm, up it", a.At);
        var wall = Bearer(work, a);
        // A wall just made or changed takes no profile until it is worked out.
        work.Doc.Regenerate();
        if (!WallSweep.WallAllowsWallSweep(wall)) throw new Refusal("not_supported", "Revit does not run a profile on this wall. A curtain wall gets mullions, and on a stacked wall it runs up one of its parts: name that part", a.Where("wall"));
        using var info = new WallSweepInfo(WallSweepTypeKind.Groove(type) ? WallSweepType.Reveal : WallSweepType.Sweep, upright)
        {
            Distance = Distance(wall, a), WallSide = a.Text("side") == "outside" ? WallSide.Exterior : WallSide.Interior, WallOffset = Outwards(type, a.Number("out_mm").Ft()), IsProfileFlipped = a.Flag("flip_up"),
        };
        return work.Stage.Put(WallSweep.Create(wall, type.Id, info));
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var (sweep, type) = ((WallSweep)e, work.Get<ElementType>(a, "type"));
        using var info = sweep.GetWallSweepInfo();
        if (info.IsFixed) throw new Refusal("nested_part", "This profile is part of the wall type, it is not changed on its own", a.At);
        bool aside = info.IsVertical && a.New("left_mm") && Middle(sweep) is Arc;
        if (aside || a.AnyNew("wall", "side", "flip_up") || info.IsVertical != a.Has("left_mm") || WallSweepTypeKind.Groove(type) != WallSweepTypeKind.Groove(sweep) || a.New("height_mm") && a.Has("height_mm") && Bearer(work, a).Id != Host(sweep).Id) return false;
        if (a.New("type")) e.ChangeTypeId(type.Id);
        var place = info.IsVertical ? "left_mm" : "height_mm";
        if (a.New(place)) e.Set(BuiltInParameter.WALL_SWEEP_OFFSET_PARAM, e.get_Parameter(BuiltInParameter.WALL_SWEEP_OFFSET_PARAM).AsDouble() + Distance(Host(sweep), a) - (info.IsVertical ? info.Distance : Height(sweep, info)), a.Where(place));
        if (a.New("out_mm")) e.Set(BuiltInParameter.WALL_SWEEP_WALL_OFFSET_PARAM, Outwards(sweep, a.Number("out_mm").Ft()), a.Where("out_mm"));
        return true;
    }

    /// <summary>When a wall no longer reaches its profile, Revit only warns and leaves the body hanging where it was.</summary>
    protected override bool Cuts(Work work, Element e) => ((WallSweep)e).GetHostIds().Select(e.Document.GetElement).OfType<Wall>().Select(w => new WallShape(w)).Any(shape => Marks((WallSweep)e, shape).Any(mark =>
    {
        var at = mark.Select(shape.Along).ToList();
        return at.Max(p => p.Height) >= shape.BottomMm - Sheet.LengthTolerance && at.Min(p => p.Height) <= shape.TopMm + Sheet.LengthTolerance
            && at.Max(p => p.Left) >= -Sheet.LengthTolerance && at.Min(p => p.Left) <= shape.LengthMm + Sheet.LengthTolerance;
    }));

    /// <summary>The body against the drawing of its profile: how far it reaches from the asked height and from the face of the wall.</summary>
    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        bool stands = Works(work, e);
        s.Add("has_body", true, stands ? true : $"there is no profile on the wall: {(a.Has("left_mm") ? "this place is past its end" : "this height is above or below it")} or openings have taken up all of it", stands);
        if (!stands) return;
        var told = a.Json.DeepClone().AsObject();
        Tell(work, e, told);
        foreach (var name in new[] { "length_mm", "pieces" }) if (told[name] is { } value) s.Add(name, null, value.DeepClone(), true);
    }
}
