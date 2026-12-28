using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace Archi.Revit.Engine;

/// <summary>One stair that goes on through many storeys. Revit itself makes and keeps the stairs of the other storeys.</summary>
sealed class MultistoryKind : ElementKind
{
    public override string Name => "stair_multistory";
    public override string Group => "stairs";
    public override string Title => "stair on all floors at once: repeats one stair from level to level";
    public override string Synonyms => "same stair on all floors, "
        + "repeat a stair on floors, identical stairs, multistory stair";
    public override bool Is(Element e) => e is MultistoryStairs;
    public override Field[] Fields =>
    [
        Field.Ref<Stairs>("stair", "Stair of one floor, from level to level. Floors of the same height repeat it together with the railings; for others Revit itself takes as many risers as needed for them to be no higher than its own"),
        new("levels", Kind.List, "Levels up to which it goes, besides its own two: from bottom to top. The stair passes an unnamed level without stopping. Empty list: only its own floor")
        {
            Optional = true, Item = [Field.Ref<Level>("level", "Level")],
        },
    ];

    static Level At(MultistoryStairs all, ElementId id) => (Level)all.Document.GetElement(id);
    static List<Level> Levels(MultistoryStairs all) => all.GetAllConnectedLevels().Select(i => At(all, i)).OrderBy(l => l.ProjectElevation).ToList();
    /// <summary>The levels its first stair stands between, which it cannot leave.</summary>
    static HashSet<ElementId> Own(MultistoryStairs all)
    {
        var levels = Levels(all).Select(l => l.Id).ToList();
        return [.. levels.SkipWhile(l => l != all.get_Parameter(BuiltInParameter.MULTISTORY_STAIRS_REF_LEVEL).AsElementId()).Take(2)];
    }

    public override JsonObject Read(Work work, Element e)
    {
        var all = (MultistoryStairs)e;
        var own = Own(all);
        return new()
        {
            ["stair"] = work.Doc.GetElement(all.StandardStairsId).UniqueId,
            ["levels"] = new JsonArray(Levels(all).Where(l => !own.Contains(l.Id)).Select(l => (JsonNode)new JsonObject { ["level"] = l.UniqueId }).ToArray()),
        };
    }

    public override void Tell(Work work, Element e, JsonObject values) => values["storeys"] = new JsonArray(Storeys((MultistoryStairs)e).Select(s => (JsonNode)new JsonObject
    {
        ["level"] = work.NameOf(s.From), ["stair"] = work.NameOf(s.Stairs), ["height_mm"] = s.Stairs.Height.Mm(), ["risers"] = s.Stairs.ActualRisersNumber, ["riser_mm"] = s.Stairs.ActualRiserHeight.Mm(),
        // A person took it out of the row to change it alone.
        ["unpinned"] = !s.Stairs.Pinned,
    }).ToArray());

    /// <summary>From the bottom up: the level a storey begins on, and the stair that stands there, which may be one for several storeys.</summary>
    static IEnumerable<(Level From, Stairs Stairs)> Storeys(MultistoryStairs all) => Stairs(all).SelectMany(s => all.GetStairsPlacementLevels(s).Select(l => (From: At(all, l), Stairs: s))).OrderBy(s => s.From.ProjectElevation);
    static IEnumerable<Stairs> Stairs(MultistoryStairs all) => all.GetAllStairsIds().Select(all.Document.GetElement).Cast<Stairs>();

    public override bool Owns(Element e, Element part) => part switch
    {
        Stairs stairs => stairs.MultistoryStairsId == e.Id && stairs.Id != ((MultistoryStairs)e).StandardStairsId,
        Railing rail => RailingKind.Follows(rail) && RailingKind.StairOf(rail)!.MultistoryStairsId == e.Id,
        _ => false,
    };

    public override Element Create(Work work, Args a)
    {
        var stairs = work.Get<Stairs>(a, "stair");
        if (stairs.MultistoryStairsId != ElementId.InvalidElementId) throw new Refusal("bad_args", $"This stair already goes through floors: '{work.Words(work.Doc.GetElement(stairs.MultistoryStairsId))}'. Change levels on that one", a.Where("stair"));
        if (!a.Has("levels")) throw new Refusal("bad_args", "Name the levels up to which the stair goes: levels", a.Where("levels"));
        if (!MultistoryStairs.IsAcceptableForMultistoryStairs(stairs))
            throw new Refusal("revit_refused", "Revit does not repeat such a stair through floors" + (stairs.get_Parameter(BuiltInParameter.STAIRS_TOP_LEVEL_PARAM).AsElementId() == ElementId.InvalidElementId ? ": its top is not bound to a level. Name a top_level for it" : ""), a.Where("stair"));
        var all = work.Stage.Put(MultistoryStairs.Create(stairs));
        Reach(work, all, a);
        return all;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.New("stair")) throw new Refusal("not_supported", "A multistory stair cannot be given another stair. Change the one it repeats, or build a second multistory one from another stair", a.Where("stair"));
        Reach(work, (MultistoryStairs)e, a);
        return true;
    }

    static void Reach(Work work, MultistoryStairs all, Args a)
    {
        var asked = a.List("levels").Select(l => (Level: work.Get<Level>(l, "level"), At: l.Where("level"))).ToList();
        foreach (var (lower, upper) in asked.Zip(asked.Skip(1)))
            if (upper.Level.ProjectElevation <= lower.Level.ProjectElevation) throw new Refusal("bad_args", $"Levels are needed from bottom to top, and '{upper.Level.Name}' is not above '{lower.Level.Name}'", upper.At);
        var now = all.GetAllConnectedLevels().Except(Own(all)).ToHashSet();
        foreach (var (level, at) in asked.Where(l => !now.Contains(l.Level.Id)))
            if (!all.CanConnectLevel(level.Id)) throw new Refusal("bad_args", $"The stair cannot be continued to level '{level.Name}': it is not above its own floor and not below it", at);
        var (goes, comes) = (now.Except(asked.Select(l => l.Level.Id)).ToHashSet(), asked.Select(l => l.Level.Id).Except(now).ToHashSet());
        if (goes.Count > 0) all.DisconnectLevels(goes);
        if (comes.Count > 0) all.ConnectLevels(comes);
        work.Doc.Regenerate();
        // What Revit makes for the other storeys is Archi's work too, with marks of its own: that is how a person's change of it is noticed.
        var kind = Of("stair");
        foreach (var stairs in Stairs(all).Where(s => s.Id != all.StandardStairsId))
        {
            work.Saw(stairs, null, kind, kind.ReadBack(work, stairs));
            foreach (var rail in stairs.GetAssociatedRailings().Select(work.Doc.GetElement)) work.Saw(rail, null, Of("railing"), Of("railing").ReadBack(work, rail));
        }
    }

    /// <summary>That there is a stair between every two of its levels, and that it reaches from the one to the other.</summary>
    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var all = (MultistoryStairs)e;
        var (levels, storeys, first) = (Levels(all), Storeys(all).ToList(), (Stairs)work.Doc.GetElement(all.StandardStairsId));
        // Every storey keeps the offsets of the first one from its levels.
        double off = first.get_Parameter(BuiltInParameter.STAIRS_TOP_OFFSET).AsDouble() - first.get_Parameter(BuiltInParameter.STAIRS_BASE_OFFSET).AsDouble();
        s.Add("storeys", levels.Count - 1, storeys.Count, storeys.Count == levels.Count - 1);
        foreach (var ((from, to), storey) in levels.Zip(levels.Skip(1)).Zip(storeys))
        {
            double asked = (to.ProjectElevation - from.ProjectElevation + off).Mm(), got = storey.Stairs.Height.Mm();
            s.Add($"height_mm[{work.NameOf(from)}]", asked, got, storey.From.Id == from.Id && System.Math.Abs(asked - got) <= Sheet.LengthTolerance);
        }
    }
}
