using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>A finish without a thickness: a material on faces, whatever the element itself is made of.</summary>
sealed class PaintElements : EditCommand
{
    public override string Name => "element.paint";
    public override string Title => "Paint finish: a material on faces of walls, floors, ceilings, roofs, columns. It has no thickness, the material takeoff gets the area. What is painted is seen when reading an element: paint";
    public override string Synonyms => "paint wall, paint color, wall color, repaint, accent wall, "
        + "room color, paint a room";
    public override Field[] Fields =>
    [
        Many,
        new("faces", Kind.Texts, $"Which faces, several are possible: {string.Join("; ", Surfaces.Names.Select(n => $"{n.Key} — {n.Title}"))}. Elements that lack the named ones are not painted and are named in the reply") { Optional = true },
        Field.Numbers("at_mm", 3, "Or one face of one element: any point on it [x, y, z], mm") with { Optional = true },
        Field.Ref<Material>("material", "Paint material, null: remove the paint") with { None = true },
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (a, doc) = (edit.Args, edit.Doc);
        if (a.Has("faces") == a.Has("at_mm")) throw new Refusal("bad_args", "Name just one: faces (faces by name) or at_mm (a point on a face)", a.At);
        var (names, point) = (a.Texts("faces"), a.Has("at_mm") ? a.Point3("at_mm") : null);
        if (names.FirstOrDefault(n => Surfaces.Names.All(k => k.Key != n)) is { } odd) throw new Refusal("bad_args", $"There are no '{odd}' faces. There are: {string.Join(", ", Surfaces.Names.Select(n => n.Key))}", a.Where("faces"));
        var all = Editables(edit).SelectMany(whole => Surfaces.Bearers(whole).Select(piece => (Whole: whole, Piece: piece))).ToList();
        if (point is not null && all.Count != 1) throw new Refusal("bad_args", "A point names a face of one element, and here there are several", a.Where("at_mm"));
        var paint = a.Has("material") ? edit.Work.Get<Material>(a, "material").Id : ElementId.InvalidElementId;
        // A list of walls is painted where there is what to paint: one of them without windows is no reason to leave the reveals of the others.
        var found = new HashSet<(ElementId, string)>();
        foreach (var (whole, e) in all)
        {
            var words = edit.Work.Words(e);
            List<(string Name, Face Face)> Chosen(Element of) => Surfaces.Of(of) is var faces && point is null ? faces.Where(f => names.Contains(f.Name)).ToList() : [faces[Surfaces.Under(faces.Select(f => f.Face).ToList(), point, words, a.Where("at_mm"))]];
            var chosen = Chosen(e);
            if (chosen.Count == 0) continue;
            found.UnionWith(chosen.Select(f => (whole.Id, f.Name)));
            var was = chosen.Select(f => (f.Name, Paint: Surfaces.Paint(e, f.Face), f.Face.Area)).ToList();
            bool already = was.All(f => f.Paint == paint), done = false;
            if (!already) edit.Do(Title, () => { foreach (var ((_, face), before) in chosen.Zip(was)) if (before.Paint != paint) Put(e, face, paint, words, a); });
            edit.Prove(e.Id, $"paint {string.Join(", ", names.DefaultIfEmpty(a.Json["at_mm"]?.ToJsonString()))}", now =>
            {
                if (now is null) return;
                // What the same request does with the element after that gives it other faces, and nobody has asked to paint those.
                var got = (done && point is not null ? Surfaces.Of(now) : Chosen(now)).Select(f => Surfaces.Paint(now, f.Face)).ToList();
                var other = got.Where(p => p != paint).ToList();
                if (done ? got.Count > 0 && other.Count == got.Count : other.Count > 0) throw Mismatch($"Paint '{words}'", a.At, Surfaces.NameOf(doc, paint), Surfaces.NameOf(doc, other[0]));
                done = true;
            });
            edit.Row(new JsonObject
            {
                ["element"] = edit.Work.NameOf(e), ["material"] = Surfaces.NameOf(doc, paint), ["already"] = already,
                ["painted"] = new JsonArray(was.GroupBy(f => (f.Name, f.Paint)).Select(g => (JsonNode)new JsonObject { ["faces"] = g.Key.Name, ["area_m2"] = Surfaces.Square(g.Sum(f => f.Area)), ["was"] = Surfaces.NameOf(doc, g.Key.Paint) }).ToArray()),
            });
        }
        if (found.Count == 0)
        {
            var (first, there) = (all[0].Whole, all.Where(x => x.Whole.Id == all[0].Whole.Id).SelectMany(x => Surfaces.Of(x.Piece)).Select(f => f.Name).Distinct().ToList());
            throw new Refusal("bad_args", $"There are no such faces{(all.Any(x => x.Whole.Id != first.Id) ? " on any of the named elements" : "")}. '{edit.Work.Words(first)}' {(there.Count == 0 ? "has no solid" : $"has: {string.Join(", ", there)}")}"
                + (first is Wall { WallType.Kind: WallKind.Curtain } ? ". Curtain wall panels and mullions are each painted separately" : ""), a.Where("faces"));
        }
        foreach (var name in names.Distinct())
            if (all.Select(x => x.Whole).DistinctBy(e => e.Id).Where(e => !found.Contains((e.Id, name))).Select(edit.Work.NameOf).ToList() is { Count: > 0 } without)
                edit.Work.Say($"No {name} faces on {Counted.Some(without, 20)}: nothing is painted there");
    }

    static void Put(Element e, Face face, ElementId paint, string words, Args a)
    {
        try
        {
            if (paint == ElementId.InvalidElementId) e.Document.RemovePaint(e.Id, face);
            else e.Document.Paint(e.Id, face, paint);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            throw new Refusal("not_supported", $"Revit does not paint '{words}': walls, floors, ceilings, roofs, columns are painted. The material of a family is set by its type", a.Where("elements"));
        }
        catch (Autodesk.Revit.Exceptions.InternalException)
        {
            throw new Refusal("revit_refused", $"Revit does not let the paint be removed from '{words}', with columns it is always so. You can paint with another material, or delete and place it again", a.Where("material"));
        }
    }
}
