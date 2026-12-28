using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>How a type lays the lines of one way.</summary>
sealed record Laying(BuiltInParameter Rule, BuiltInParameter Step, BuiltInParameter Even);

/// <summary>What a type with a grid does by itself. Revit keeps it in other parameters for a wall than for a roof.</summary>
sealed record GridRules(Laying Upright, Laying Across, BuiltInParameter Panel, BuiltInParameter Joints, (string At, BuiltInParameter Auto)[] Frames)
{
    /// <summary>The frames: where mullions stand in general, on the inner lines of both ways and on the four borders.</summary>
    public static readonly GridRules Wall = new(
        new(BuiltInParameter.SPACING_LAYOUT_VERT, BuiltInParameter.SPACING_LENGTH_VERT, BuiltInParameter.CURTAINGRID_ADJUST_BORDER_VERT),
        new(BuiltInParameter.SPACING_LAYOUT_HORIZ, BuiltInParameter.SPACING_LENGTH_HORIZ, BuiltInParameter.CURTAINGRID_ADJUST_BORDER_HORIZ),
        BuiltInParameter.AUTO_PANEL_WALL, BuiltInParameter.AUTO_JOIN_CONDITION_WALL,
        [
            ("verticals", BuiltInParameter.AUTO_MULLION_INTERIOR_VERT), ("horizontals", BuiltInParameter.AUTO_MULLION_INTERIOR_HORIZ),
            ("start", BuiltInParameter.AUTO_MULLION_BORDER1_VERT), ("end", BuiltInParameter.AUTO_MULLION_BORDER2_VERT),
            ("bottom", BuiltInParameter.AUTO_MULLION_BORDER1_HORIZ), ("top", BuiltInParameter.AUTO_MULLION_BORDER2_HORIZ),
        ]);

    /// <summary>The second borders of a slope are its lower edge and the one to the left of whoever looks up it.</summary>
    public static readonly GridRules Roof = new(
        new(BuiltInParameter.SPACING_LAYOUT_1, BuiltInParameter.SPACING_LENGTH_1, BuiltInParameter.CURTAINGRID_ADJUST_BORDER_1),
        new(BuiltInParameter.SPACING_LAYOUT_2, BuiltInParameter.SPACING_LENGTH_2, BuiltInParameter.CURTAINGRID_ADJUST_BORDER_2),
        BuiltInParameter.AUTO_PANEL, BuiltInParameter.AUTO_JOIN_CONDITION,
        [
            ("verticals", BuiltInParameter.AUTO_MULLION_INTERIOR_GRID1), ("horizontals", BuiltInParameter.AUTO_MULLION_INTERIOR_GRID2),
            ("left", BuiltInParameter.AUTO_MULLION_BORDER2_GRID1), ("right", BuiltInParameter.AUTO_MULLION_BORDER1_GRID1),
            ("bottom", BuiltInParameter.AUTO_MULLION_BORDER2_GRID2), ("top", BuiltInParameter.AUTO_MULLION_BORDER1_GRID2),
        ]);

    /// <summary>From which border the lines are laid out Revit decides for every face of a form by itself, and that border is the first one.</summary>
    public static readonly GridRules Faces = new(
        Roof.Upright, Roof.Across, Roof.Panel, Roof.Joints,
        [
            ("verticals", BuiltInParameter.AUTO_MULLION_INTERIOR_GRID1), ("horizontals", BuiltInParameter.AUTO_MULLION_INTERIOR_GRID2),
            ("first_vertical", BuiltInParameter.AUTO_MULLION_BORDER1_GRID1), ("last_vertical", BuiltInParameter.AUTO_MULLION_BORDER2_GRID1),
            ("first_horizontal", BuiltInParameter.AUTO_MULLION_BORDER1_GRID2), ("last_horizontal", BuiltInParameter.AUTO_MULLION_BORDER2_GRID2),
        ]);

    /// <summary>The numbers that Revit has for the rules; 0 is not at all, 4 means nothing.</summary>
    static readonly string[] Rules = ["", "fixed", "count", "max", "", "min"];
    public static int Number(string rule) => Array.IndexOf(Rules, rule);

    /// <summary>How the type lays the lines of one way, empty when it does not.</summary>
    public string RuleOf(Element type, bool upright) => Rules[type.get_Parameter((upright ? Upright : Across).Rule).AsInteger()];

    /// <summary>What the type puts into a place: a panel or a mullion. Null when it puts nothing.</summary>
    public static Element? Put(Element type, BuiltInParameter place) => type.get_Parameter(place)?.AsElementId() is { } id ? type.Document.GetElement(id) : null;

    /// <summary>What may fill a cell: a panel, a wall, a door or a window whose family needs no wall of its own.</summary>
    static bool Fills(Element e) => e is PanelType or WallType or FamilySymbol
    {
        Family.FamilyPlacementType: FamilyPlacementType.OneLevelBased, Category.BuiltInCategory: BuiltInCategory.OST_CurtainWallPanels or BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows,
    };

    public static Field Filling(string title) => Field.Ref<ElementType>("panel", title + ": type of panel, wall, or door or window for curtain walls. An empty cell comes from the empty system panel, which is also a type", Fills) with { Optional = true };
    public static Field Mullions(string title, string at) => new("mullions", Kind.List, title)
    {
        Optional = true, Key = "at", Item = [new("at", Kind.Text, at), Field.Ref<MullionType>("mullion", "Mullion type, null: no mullion") with { None = true }],
    };
    /// <summary>The asked type of a mullion, null for none. One made for corners stands only where no other panel goes on.</summary>
    public static MullionType? Mullion(Work work, Args at, bool inside)
    {
        if (!at.Has("mullion")) return null;
        var type = work.Get<MullionType>(at, "mullion");
        return !inside || type.get_Parameter(BuiltInParameter.MULLION_CORNER_TYPE)?.AsInteger() != 1 ? type
            : throw new Refusal("bad_args", $"'{type.Name}' is a corner mullion: it goes only on the border where two curtain walls meet, not on interior lines", at.Where("mullion"));
    }

    /// <summary>Lines and mullions of these grids that no type holds. Every grid is let go.</summary>
    public static IEnumerable<ElementId> Loose(Document doc, IEnumerable<CurtainGrid?> grids)
    {
        foreach (var grid in grids)
            using (grid)
                if (grid is not null)
                    foreach (var id in grid.GetMullionIds().Concat(grid.GetUGridLineIds()).Concat(grid.GetVGridLineIds()))
                        if (doc.GetElement(id) is Mullion { Lock: false } or CurtainGridLine { Lock: false }) yield return id;
    }

    /// <summary>Gives an element with grids another type. What that one does not put anew stays of the old one and belongs to nobody, so it goes.</summary>
    public static void Retype(Document doc, Element e, ElementType type, Func<Element, IEnumerable<CurtainGrid?>> grids)
    {
        doc.Regenerate();
        var own = Loose(doc, grids(e)).ToHashSet();
        e.ChangeTypeId(type.Id);
        doc.Regenerate();
        if (Loose(doc, grids(e)).Where(i => !own.Contains(i)).ToList() is not { Count: > 0 } left) return;
        doc.Delete(left);
        doc.Regenerate();
    }
    public const string Places = "Where: verticals and horizontals are on all interior lines, start, end, bottom, top are on the borders";
}

/// <summary>A type that lays a grid by itself: of curtain walls, or of the slopes of glazed roofs.</summary>
abstract class GridTypeKind<T> : ElementKind where T : HostObjAttributes
{
    static readonly string[] Joints = ["free", "verticals", "horizontals", "border_verticals", "border_horizontals"];

    protected abstract GridRules Rules { get; }
    protected virtual Field[] Own => [];
    protected abstract Field Verticals { get; }
    protected abstract Field Horizontals { get; }
    protected abstract string Places { get; }
    protected abstract string Nothing { get; }
    /// <summary>The grids of everything of this type.</summary>
    protected abstract IEnumerable<CurtainGrid?> Grids(Element type);
    public override Type UniqueByName => typeof(T);

    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Type name"), .. Own, Verticals, Horizontals,
        GridRules.Filling("What to put in each cell, null: nothing of its own, then Revit takes the default panel of the file") with { None = true },
        GridRules.Mullions("Mullions", Places),
        new("joints", Kind.Choice, "Which mullions run unbroken at intersections. free: as it happens") { Options = Joints, Optional = true, Otherwise = "free" },
    ];

    protected static Field Lines(string name, string title, params (string Name, string Title)[] rules) => new(name, Kind.Group, title)
    {
        Optional = true, None = true,
        Item =
        [
            new("rule", Kind.Choice, string.Join("; ", rules.Select(r => $"{r.Name} — {r.Title}"))) { Options = rules.Select(r => r.Name).ToArray() },
            Field.Mm("step_mm", rules.Any(r => r.Name == "count") ? "Spacing, except with count" : "Spacing", 1) with { Optional = true, Of = "rule" },
            new("even_panels", Kind.Bool, "Account for mullion thickness so that the panels come out equal") { Optional = true, Otherwise = false },
        ],
    };
    protected static readonly (string, string)[] BySteps = [("fixed", "every step_mm, the remainder stays at the edge"), ("max", "equally, no farther than step_mm apart"), ("min", "equally, no closer")];

    public override JsonObject Read(Work work, Element e)
    {
        return new()
        {
            ["name"] = e.Name, ["verticals"] = Rule(e, true), ["horizontals"] = Rule(e, false), ["panel"] = GridRules.Put(e, Rules.Panel)?.UniqueId,
            ["mullions"] = new JsonArray(Rules.Frames.Select(f => (JsonNode)new JsonObject { ["at"] = f.At, ["mullion"] = GridRules.Put(e, f.Auto)?.UniqueId }).ToArray()),
            ["joints"] = Joints[e.get_Parameter(Rules.Joints).AsInteger()],
        };
    }

    JsonObject? Rule(Element type, bool upright) => (Rules.RuleOf(type, upright), upright ? Rules.Upright : Rules.Across) is var (rule, way) && rule != "" ? new JsonObject
    {
        ["rule"] = rule, ["step_mm"] = rule == "count" ? null : type.get_Parameter(way.Step).AsDouble().Mm(), ["even_panels"] = type.get_Parameter(way.Even).AsInteger() == 1,
    } : null;

    public override Element Create(Work work, Args a)
    {
        var name = a.Text("name");
        if (!NamingUtils.IsValidName(name)) throw new Refusal("bad_args", $"The name '{name}' has characters that Revit does not accept", a.Where("name"));
        var pattern = new FilteredElementCollector(work.Doc).OfClass(typeof(T)).FirstOrDefault(Is) ?? throw new Refusal("not_found", Nothing);
        var type = ((T)pattern).Duplicate(name);
        Change(work, type, a);
        return type;
    }

    /// <summary>Nothing of the pattern goes over to a new type: what is not named is not there.</summary>
    protected static bool Sets(Args a, string field) => a.ForNew || a.New(field);

    /// <summary>
    /// Whatever the type lets go of would stay where it is and belong to nobody, and a mullion without a master does not
    /// let Revit take the line away from under it. So it goes at once, and the mullions go before the lines.
    /// </summary>
    public override bool Change(Work work, Element e, Args a)
    {
        Rename(e, a);
        var own = a.ForNew ? null : GridRules.Loose(work.Doc, Grids(e)).ToHashSet();
        void LetGo()
        {
            if (own is null) return;
            work.Doc.Regenerate();
            if (GridRules.Loose(work.Doc, Grids(e)).Where(i => !own.Contains(i)).ToList() is { Count: > 0 } left) work.Doc.Delete(left);
        }
        if (Sets(a, "panel")) e.Set(Rules.Panel, a.Has("panel") ? work.Get<ElementType>(a, "panel").Id : ElementId.InvalidElementId, a.Where("panel"));
        if (Sets(a, "mullions"))
        {
            var asked = a.List("mullions").ToDictionary(m => m.Text("at"));
            if (asked.Values.FirstOrDefault(m => Rules.Frames.All(f => f.At != m.Text("at"))) is { } odd) throw new Refusal("bad_args", "A type places mullions only on all lines at once or along a border: " + string.Join(", ", Rules.Frames.Select(f => f.At)), odd.Where("at"));
            foreach (var (at, auto) in Rules.Frames)
                if (a.ForNew || asked.ContainsKey(at)) e.Set(auto, (asked.TryGetValue(at, out var m) ? GridRules.Mullion(work, m, at is "verticals" or "horizontals") : null)?.Id ?? ElementId.InvalidElementId, m?.At ?? a.At);
            LetGo();
        }
        foreach (var (field, way) in new[] { ("verticals", Rules.Upright), ("horizontals", Rules.Across) })
            if (Sets(a, field))
            {
                Lay(e, way, a.Group(field), a.Where(field));
                LetGo();
            }
        if (Sets(a, "joints")) e.Set(Rules.Joints, Array.IndexOf(Joints, a.Text("joints")), a.Where("joints"));
        return true;
    }

    static void Lay(Element type, Laying way, Args? rule, string at)
    {
        if (rule is not null && rule.Text("rule") == "count" == rule.Has("step_mm"))
            throw new Refusal("bad_args", rule.Has("step_mm") ? "With count there is no spacing: the curtain wall itself says how many lines, field grid" : "Spacing is needed", rule.Where("step_mm"));
        type.Set(way.Rule, GridRules.Number(rule?.Text("rule") ?? ""), at);
        if (rule is null) return;
        if (rule.Has("step_mm")) type.Set(way.Step, rule.Number("step_mm").Ft(), rule.Where("step_mm"));
        type.Set(way.Even, rule.Flag("even_panels") ? 1 : 0, rule.Where("even_panels"));
    }
}

sealed class CurtainTypeKind : GridTypeKind<WallType>
{
    public override string Name => "curtain_type";
    public override string Group => "curtain walls";
    public override string Title => "curtain wall type: which lines, mullions and panels it places by itself";
    public override string Synonyms => "curtain wall layout, mullion spacing, curtain wall type";
    public override bool Is(Element e) => e is WallType { Kind: WallKind.Curtain };
    protected override GridRules Rules => GridRules.Wall;
    protected override string Places => GridRules.Places;
    protected override string Nothing => "The file has no curtain wall type at all, there is nothing to start from";
    protected override IEnumerable<CurtainGrid?> Grids(Element type) => new FilteredElementCollector(type.Document).OfClass(typeof(Wall)).Cast<Wall>().Where(w => w.GetTypeId() == type.Id).ToList().Select(w => w.CurtainGrid);
    protected override Field Verticals => Lines("verticals", "Vertical grid lines that the type lays out by itself; null: none, each curtain wall has its own", [.. BySteps, Count]);
    protected override Field Horizontals => Lines("horizontals", "Horizontal grid lines that the type lays out by itself; null: none, each curtain wall has its own", [.. BySteps, Count]);
    static readonly (string, string) Count = ("count", "equally, and the curtain wall itself says how many lines");
    protected override Field[] Own =>
    [
        new("external", Kind.Bool, "Outer") { Optional = true, Otherwise = true },
        new("embeds", Kind.Bool, "The curtain wall cuts its own opening in the wall it stands inside. Revit does this on commit, in a trial run the wall is still whole") { Optional = true, Otherwise = false },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var o = base.Read(work, e);
        (o["external"], o["embeds"]) = (((WallType)e).Function == WallFunction.Exterior, e.get_Parameter(BuiltInParameter.ALLOW_AUTO_EMBED).AsInteger() == 1);
        return o;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (Sets(a, "external")) e.Set(BuiltInParameter.FUNCTION_PARAM, (int)(a.Flag("external") ? WallFunction.Exterior : WallFunction.Interior), a.Where("external"));
        if (Sets(a, "embeds")) e.Set(BuiltInParameter.ALLOW_AUTO_EMBED, a.Flag("embeds") ? 1 : 0, a.Where("embeds"));
        return base.Change(work, e, a);
    }
}

sealed class GlazingTypeKind : GridTypeKind<RoofType>
{
    public override string Name => "glazing_type";
    public override string Group => "roofs";
    public override string Title => "sloped glazing type: which lines, mullions and panels it places by itself on each slope";
    public override string Synonyms => "glass roof, skylight, roof lantern, roof glazing, sloped glazing";
    public override bool Is(Element e) => e is RoofType type && type.GetCompoundStructure() is null;
    protected override GridRules Rules => GridRules.Roof;
    protected override string Places => "Where: verticals and horizontals are on all interior lines, bottom and top are on the lower and upper edge of the slope, left and right are on its sides looking from bottom to top";
    protected override string Nothing => "The file has no sloped glazing type at all, there is nothing to start from";
    protected override IEnumerable<CurtainGrid?> Grids(Element type) => new FilteredElementCollector(type.Document).OfClass(typeof(RoofBase)).Where(r => r.GetTypeId() == type.Id).ToList().SelectMany(GlazedRoof.Grids);
    protected override Field Verticals => Lines("verticals", "Lines that run up the slope; null: none", BySteps);
    protected override Field Horizontals => Lines("horizontals", "Lines across the slope, at one height, the spacing is measured along the slope; null: none", BySteps);
}

sealed class CurtainSystemTypeKind : GridTypeKind<CurtainSystemType>
{
    public override string Name => "curtain_system_type";
    public override string Group => "curtain walls";
    public override string Title => "type of curtain system on the faces of a mass: which lines, mullions and panels it places by itself on each face";
    public override string Synonyms => "curtain system type";
    public override bool Is(Element e) => e is CurtainSystemType;
    protected override GridRules Rules => GridRules.Faces;
    protected override string Places => "Where: verticals and horizontals are on all interior lines; first_vertical and first_horizontal are on the border from which Revit counts the spacing (on each face it chooses this border itself), last_vertical and last_horizontal on the opposite one. Usually both borders get the same";
    protected override string Nothing => "The file has no curtain system type at all, there is nothing to start from";
    protected override IEnumerable<CurtainGrid?> Grids(Element type) => new FilteredElementCollector(type.Document).OfCategory(BuiltInCategory.OST_CurtaSystem).WhereElementIsNotElementType().OfType<CurtainSystem>().Where(s => s.GetTypeId() == type.Id).ToList().SelectMany(CurtainSystemKind.Grids);
    protected override Field Verticals => Lines("verticals", "Lines that run up the face; null: none", BySteps);
    protected override Field Horizontals => Lines("horizontals", "Horizontal lines, the spacing is measured along the face; null: none", BySteps);
}
