using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

/// <summary>
/// How much concrete bars keep from the sides of an element. A side pressed to other concrete, as the top of a beam in a slab or of a column under
/// it, has no face to give a cover to, and the parameter that Revit shows for it is locked: empty, or left from the time before. So such a side goes
/// by the others when all of them are given the same, and by the request when they are not.
/// </summary>
/// <param name="named">What the request says for sides that are given nothing.</param>
/// <param name="where">Where in the request it says so.</param>
sealed class Covers(Element host, string at, double? named = null, string? where = null)
{
    public static readonly Field Field = Field.Mm("cover_mm", "Concrete cover at faces without a cover of their own: those pressed against other concrete (Revit does not keep it there) and those where it is not set yet. "
        + "Not named: pressed faces get the same as the other faces, if all of those have one cover", 0, 900) with { Optional = true };

    /// <summary>What the request for a whole job says.</summary>
    public static Covers Of(Args a, Element host, string at) => new(host, at, a.Has("cover_mm") ? a.Number("cover_mm") : null, a.Where("cover_mm"));

    /// <summary>The faces that are not pressed to anything. A round one looks no way.</summary>
    readonly List<(XYZ? Way, string Name, double? Cover)> skin = Skin.Named(host).Select(s =>
        (s.Side.Face is PlanarFace flat ? s.Side.Place.OfVector(flat.FaceNormal) : null, s.Name, s.Side.Cover?.CoverDistance.Mm())).ToList();

    /// <summary>False when all that looks this way is pressed to other concrete.</summary>
    public bool Shows(XYZ way) => skin.Any(s => s.Way?.DotProduct(way) > 0.99);
    public bool Shows(string name) => skin.Any(s => s.Name == name);

    /// <summary>What bars keep from the faces that look this way.</summary>
    public double Over(XYZ way) => way.Z > 0.7 ? Kept(skin.Where(s => s.Way?.DotProduct(way) > 0.99), "Top face", BuiltInParameter.CLEAR_COVER_TOP)
        : way.Z < -0.7 ? Kept(skin.Where(s => s.Way?.DotProduct(way) > 0.99), "Bottom face", BuiltInParameter.CLEAR_COVER_BOTTOM)
        : Kept(skin.Where(s => s.Way?.DotProduct(way) > 0.99), "Side face", BuiltInParameter.CLEAR_COVER_OTHER, BuiltInParameter.CLEAR_COVER_EXTERIOR, BuiltInParameter.CLEAR_COVER_INTERIOR);

    /// <summary>The same for faces by their names.</summary>
    public double Over(string words, string[] names, params BuiltInParameter[] own) => Kept(skin.Where(s => names.Contains(s.Name)), words, own);

    /// <summary>The same for the side of a round column.</summary>
    public double Round => Kept(skin.Where(s => s.Way is null), "Side face", BuiltInParameter.CLEAR_COVER_OTHER);

    double Kept(IEnumerable<(XYZ? Way, string Name, double? Cover)> faces, string words, params BuiltInParameter[] own)
    {
        var open = faces.ToList();
        if ((open.Max(s => s.Cover) ?? named) is { } known) return known;
        var told = own.Append(BuiltInParameter.CLEAR_COVER).Select(p => host.Document.GetElement(host.get_Parameter(p)?.AsElementId() ?? ElementId.InvalidElementId) as RebarCoverType)
            .FirstOrDefault(t => t is not null)?.CoverDistance.Mm();
        var others = open.Count > 0 ? [] : skin.Select(s => s.Cover).OfType<double>().DistinctBy(c => Math.Round(c, 2)).Order().ToList();
        return others.Count switch
        {
            0 => told ?? throw new Refusal("bad_args", $"'{host.Name}' has no rebar cover set: first rebar.cover", at),
            1 => others[0],
            _ => throw new Refusal("ambiguous", $"{words} of '{host.Name}' is pressed against other concrete, Revit keeps no cover of its own for it, and the other faces differ: "
                + $"{string.Join(", ", others.Select(c => c.ToString("0.#")))} mm. Name it in the request: cover_mm", where ?? at),
        };
    }
}
