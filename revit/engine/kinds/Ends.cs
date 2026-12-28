using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// The bottom and the top of what goes from level to level, a stair or a shaft, by the parameters that keep them. Offsets
/// count from their levels, and a height stands for a top that is tied to nothing.
/// </summary>
sealed record Ends(BuiltInParameter Level, BuiltInParameter Bottom, BuiltInParameter TopLevel, BuiltInParameter Top)
{
    public static Field[] Fields(string whose) =>
    [
        Field.Ref<Level>("level", "Bottom level") with { Moves = true }, Field.Mm("bottom_mm", $"Bottom of the {whose} from the level (default 0)") with { Optional = true, Moves = true },
        Field.Ref<Level>("top_level", "Top level; null: the top is not attached to anything, height_mm sets it") with { Optional = true, None = true },
        Field.Mm("top_mm", $"Top of the {whose} from the top level (default 0)") with { Optional = true, Of = "height_mm" },
        Field.Mm("height_mm", $"Height of the {whose}; not needed when top_level is named", 1) with { Optional = true, Computed = true },
    ];

    Level? At(Element e, BuiltInParameter which) => e.Document.GetElement(e.get_Parameter(which).AsElementId()) as Level;

    /// <summary>The height of the bottom in the model, in feet.</summary>
    public double Low(Element e) => At(e, Level)!.ProjectElevation + e.get_Parameter(Bottom).AsDouble();

    /// <summary>Adds both ends to what else is read of the element.</summary>
    public JsonObject Read(Element e, double height, JsonObject read)
    {
        var top = At(e, TopLevel);
        (read["level"], read["bottom_mm"]) = (At(e, Level)?.UniqueId, e.get_Parameter(Bottom).AsDouble().Mm());
        (read["top_level"], read["top_mm"], read["height_mm"]) = (top?.UniqueId, top is null ? null : e.get_Parameter(Top).AsDouble().Mm(), height.Mm());
        return read;
    }

    /// <summary>
    /// The lowest and the highest level. Revit wants two of them to begin with, while the asked ones may be the same or
    /// absent, so those are written afterwards.
    /// </summary>
    public static (Level Low, Level High) Any(Work work, Args a) =>
        new FilteredElementCollector(work.Doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.ProjectElevation).ToList() is [var low, .., var high] ? (low, high)
            : throw new Refusal("not_supported", "To start, Revit needs at least two levels. Create the top level", a.At);

    /// <summary>
    /// Where both ends are asked, in feet. A top that is tied to nothing keeps its height over the bottom, unless
    /// another one is named.
    /// </summary>
    /// <param name="stood">The height it has.</param>
    public static (Level Level, double Bottom, Level? Top, double Low, double High) Asked(Work work, Args a, double stood)
    {
        Level level = work.Get<Level>(a, "level");
        var top = a.Has("top_level") ? work.Get<Level>(a, "top_level") : null;
        double Named(string name, double otherwise) => a.Has(name) ? a.Number(name).Ft() : otherwise;
        double bottom = Named("bottom_mm", 0), low = level.ProjectElevation + bottom;
        if (top is null && a.Has("top_mm"))
            if (a.Named("top_mm")) throw new Refusal("bad_args", "top_mm is counted from the top level: name it too, top_level", a.Where("top_mm"));
            else a.Yield("top_mm", null);
        if (top is null && !a.Has("height_mm") && a.ForNew) throw new Refusal("bad_args", "Where the top is was not said: name top_level (and top_mm) or height_mm", a.Where("top_level"));
        double high = top is null || a.Has("height_mm") && !a.Has("top_mm") ? low + Named("height_mm", stood) : top.ProjectElevation + Named("top_mm", 0);
        return high - low >= 1.0.Ft() ? (level, bottom, top, low, high) : throw new Refusal("bad_args", $"The top is not above the bottom: {(high - low).Mm()} mm", a.Where(top is null ? "height_mm" : "top_level"));
    }

    /// <summary>Puts both ends where they are asked and returns the height, in feet.</summary>
    public double Put(Work work, Element e, Args a, double stood, Action<double> height)
    {
        var (level, bottom, top, low, high) = Asked(work, a, stood);
        void Lower()
        {
            e.Set(Level, level.Id, a.Where("level"));
            e.Set(Bottom, bottom, a.Where("bottom_mm"));
        }
        void Upper()
        {
            e.Set(TopLevel, top?.Id ?? ElementId.InvalidElementId, a.Where("top_level"));
            if (top is not null) e.Set(Top, high - top.ProjectElevation, a.Where("top_mm"));
        }
        // On its way the top never gets under the bottom.
        if (high > Low(e)) { Upper(); Lower(); } else { Lower(); Upper(); }
        if (top is null) height(high - low);
        return high - low;
    }
}
