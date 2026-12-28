using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace Archi.Revit.Engine;

sealed class FabricWireKind : RebarTypeKindOf<FabricWireType>
{
    public override string Name => "fabric_wire";
    public override string Title => "wire or bar of a fabric sheet";
    public override string Synonyms => "fabric wire, welded mesh wire, mesh wire, mesh bar, fabric sheet wire";
    public override Field[] Fields => [NameField with { Title = "Name, e.g. '8 B500'" }, Field.Mm("diameter_mm", "Diameter", 0.1, 299),
        Field.Mm("bend_mm", "Diameter of the mandrel on which the mesh is bent", 0.1, 30000) with { Optional = true }];

    protected override FabricWireType Make(Document doc, Args a) => (FabricWireType)doc.GetElement(FabricWireType.CreateDefaultFabricWireType(doc));
    public override JsonObject Read(Work work, Element e) => new() { ["name"] = e.Name, ["diameter_mm"] = ((FabricWireType)e).WireDiameter.Mm(), ["bend_mm"] = ((FabricWireType)e).BendDiameter.Mm() };

    public override bool Change(Work work, Element e, Args a)
    {
        Rename(e, a);
        if (a.New("diameter_mm")) ((FabricWireType)e).WireDiameter = a.Number("diameter_mm").Ft();
        if (a.Has("bend_mm") && a.New("bend_mm")) ((FabricWireType)e).BendDiameter = a.Number("bend_mm").Ft();
        return true;
    }
}

/// <summary>A sheet of fabric as it comes from the works.</summary>
sealed class FabricTypeKind : RebarTypeKindOf<FabricSheetType>
{
    public override string Name => "fabric_type";
    public override string Title => "fabric sheet type: sheet sizes, wires and spacings";
    public override string Synonyms => "welded mesh type, welded wire fabric type, masonry mesh, road mesh, fabric sheet type";

    static Field[] Net => [Field.Ref<FabricWireType>("wire", "Wire"), Field.Mm("step_mm", "Spacing", 1), Field.Mm("edge_mm", "From the sheet edge to the axis of the first wire")];

    public override Field[] Fields =>
    [
        NameField with { Title = "Name: mesh grade" }, Field.Mm("length_mm", "Sheet length", 1), Field.Mm("width_mm", "Sheet width", 1),
        new("along", Kind.Group, "Longitudinal wires: run along the sheet length, spaced across the width") { Item = Net }, new("across", Kind.Group, "Transverse: run across the width, spaced along the length") { Item = Net },
        Field.Mm("lap_length_mm", "Lap splice of adjacent sheets along the length", 1) with { Optional = true }, Field.Mm("lap_width_mm", "Lap splice across the width", 1) with { Optional = true },
        Field.Ref<Material>("material", "Steel: a material with a density for structural weight, the mass comes from it. null: not set") with { Optional = true, None = true },
        new("mass_kg", Kind.Number, "Sheet mass. Not named: from the diameters and material density, and without it not set") { Optional = true, None = true, Min = 0, Max = 100_000,
            Of = "length_mm width_mm along across material" },
    ];

    protected override FabricSheetType Make(Document doc, Args a) => (FabricSheetType)doc.GetElement(FabricSheetType.CreateDefaultFabricSheetType(doc));

    public override JsonObject Read(Work work, Element e)
    {
        var (doc, t) = (e.Document, (FabricSheetType)e);
        JsonNode Told(ElementId wire, double step, double edge) => t.IsCustom() ? "variable spacing"
            : new JsonObject { ["wire"] = doc.GetElement(wire)?.UniqueId, ["step_mm"] = step.Mm(), ["edge_mm"] = edge.Mm() };
        return new()
        {
            ["name"] = t.Name, ["length_mm"] = t.OverallLength.Mm(), ["width_mm"] = t.OverallWidth.Mm(),
            ["along"] = Told(t.MajorDirectionWireType, t.MajorSpacing, t.MinorStartOverhang), ["across"] = Told(t.MinorDirectionWireType, t.MinorSpacing, t.MajorStartOverhang),
            ["lap_length_mm"] = t.MajorLapSpliceLength.Mm(), ["lap_width_mm"] = t.MinorLapSpliceLength.Mm(), ["material"] = doc.GetElement(t.Material)?.UniqueId,
            ["mass_kg"] = t.SheetMass > 0 ? Math.Round(UnitUtils.ConvertFromInternalUnits(t.SheetMass, UnitTypeId.Kilograms), 4) : null,
        };
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        var t = (FabricSheetType)e;
        if (t.IsCustom()) return;
        double? Square(ElementId wire, double step) => e.Document.GetElement(wire) is FabricWireType w
            && step > 0 ? Math.Round(Math.PI / 4 * Math.Pow(w.WireDiameter.Mm() / 10, 2) / (step.Mm() / 1000), 3) : null;
        (values["along_bars"], values["across_bars"]) = (t.MajorNumberOfWires, t.MinorNumberOfWires);
        (values["along_cm2_m"], values["across_cm2_m"]) = (Square(t.MajorDirectionWireType, t.MajorSpacing), Square(t.MinorDirectionWireType, t.MinorSpacing));
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var t = (FabricSheetType)e;
        Rename(t, a);
        var (length, width, along, across) = (a.Number("length_mm"), a.Number("width_mm"), a.Group("along")!, a.Group("across")!);
        if (a.AnyNew("length_mm", "width_mm", "along", "across"))
        {
            foreach (var (net, whole) in new[] { (along, width), (across, length) })
                if (net.Number("edge_mm") + net.Number("step_mm") > whole) throw new Refusal("bad_args",
                    $"Not even two such wires fit on the sheet: {net.Number("edge_mm")} mm from the edge and spacing {net.Number("step_mm")} mm, while the sheet size is {whole} mm", net.Where("step_mm"));
            // A lap may be no longer than half of the sheet, and those of the old one may not fit the new one.
            (t.MajorLapSpliceLength, t.MinorLapSpliceLength) = (Math.Min(t.MajorLapSpliceLength, length.Ft() / 2), Math.Min(t.MinorLapSpliceLength, width.Ft() / 2));
            t.SetMajorLayoutAsActualSpacing(width.Ft(), along.Number("edge_mm").Ft(), along.Number("step_mm").Ft());
            t.SetMinorLayoutAsActualSpacing(length.Ft(), across.Number("edge_mm").Ft(), across.Number("step_mm").Ft());
            (t.MajorDirectionWireType, t.MinorDirectionWireType) = (work.Get<FabricWireType>(along, "wire").Id, work.Get<FabricWireType>(across, "wire").Id);
        }
        foreach (var (name, whole) in new[] { ("lap_length_mm", length), ("lap_width_mm", width) })
            if (a.Has(name) && a.Number(name) > whole / 2) throw new Refusal("bad_args", $"Revit does not accept a lap splice over half a sheet: {whole / 2} mm", a.Where(name));
        if (a.Has("lap_length_mm")) t.MajorLapSpliceLength = a.Number("lap_length_mm").Ft();
        if (a.Has("lap_width_mm")) t.MinorLapSpliceLength = a.Number("lap_width_mm").Ft();
        if (a.New("material")) t.Material = a.Has("material") ? work.Get<Material>(a, "material").Id : ElementId.InvalidElementId;
        t.SheetMass = UnitUtils.ConvertToInternalUnits(a.Has("mass_kg") ? a.Number("mass_kg") : Weigh(t) ?? 0, UnitTypeId.Kilograms);
        return true;
    }

    static double? Weigh(FabricSheetType t)
    {
        if (Weight.Density(t.Document, t.Material) is not { } density) return null;
        double Of(ElementId wire, int count, double length) => count * length.Mm() / 1000 * density * Math.PI / 4 * Math.Pow(((FabricWireType)t.Document.GetElement(wire)).WireDiameter.Mm() / 1000, 2);
        return Of(t.MajorDirectionWireType, t.MajorNumberOfWires, t.OverallLength) + Of(t.MinorDirectionWireType, t.MinorNumberOfWires, t.OverallWidth);
    }
}

/// <summary>Sheets over a whole slab or wall, or over a part of a slab, with laps: how to cut them Revit works out itself.</summary>
sealed class FabricAreaKind : RebarSystemKind
{
    public static readonly (string, FabricLocation)[] Faces = [("top", FabricLocation.TopOrExternal), ("bottom", FabricLocation.BottomOrInternal)];
    static readonly (string, FabricLapSplicePosition)[] Laps =
        [("aligned", FabricLapSplicePosition.Aligned), ("half_length", FabricLapSplicePosition.MajorHalfwayStagger), ("pass_length", FabricLapSplicePosition.MajorPassingStagger),
            ("half_width", FabricLapSplicePosition.MinorHalfwayStagger), ("pass_width", FabricLapSplicePosition.MinorPassingStagger)];
    static readonly (string, FabricSheetAlignment)[] Edges = [("start", FabricSheetAlignment.StartingEdge), ("end", FabricSheetAlignment.EndingEdge), ("both", FabricSheetAlignment.BothEdges)];

    public override string Name => "fabric_area";
    public override string Title => "reinforcement of a slab or wall with lapped fabric sheets";
    public override string Synonyms => "reinforce with welded mesh, mesh layout, welded mesh in slab, mesh in screed, welded mesh, fabric area";
    public override bool Is(Element e) => e is FabricArea;

    public override Field[] Fields =>
    [
        Slab, Field.Ref<FabricSheetType>("sheet", "Fabric sheet type"), Field.Ref<FabricAreaType>("type", "Fabric area type. Not named: the first in the file") with { Optional = true },
        Field.Way("along", "Which way the sheet length runs") with { Moves = true },
        new("contour_mm", Kind.Contour, "Part of the slab: corners [x, y]. null: the whole element") { Optional = true, None = true, Moves = true },
        new("face", Kind.Choice, "top: top of a slab or exterior side of a wall, bottom: bottom or interior side") { Options = Faces.Keys(), Optional = true, Otherwise = "bottom" },
        Field.Mm("lap_length_mm", "Lap splice along the sheet length. Not named: as in the sheet type. With from_length: both this is the minimum: Revit increases it so that the sheets reach from edge to edge", 1)
            with { Optional = true, Of = "sheet" },
        Field.Mm("lap_width_mm", "Lap splice across the sheet width, likewise", 1) with { Optional = true, Of = "sheet" },
        new("lap", Kind.Choice, "How the laps lie: aligned: in one line, half_length and pass_length: rows staggered along the length by half a sheet and by a varying amount, half_width and pass_width: the same across the width") { Options = Laps.Keys(), Optional = true },
        new("from_length", Kind.Choice, "Which edge the layout along the length starts from: start, end, both") { Options = Edges.Keys(), Optional = true },
            new("from_width", Kind.Choice, "The same across the width") { Options = Edges.Keys(), Optional = true },
        Field.Mm("deeper_mm", "How much deeper than the cover") with { Optional = true, Otherwise = 0 },
    ];

    protected override IEnumerable<ElementId> Layers(Element system) => ((FabricArea)system).GetFabricSheetElementIds();

    public override JsonObject Read(Work work, Element e)
    {
        var (doc, area) = (e.Document, (FabricArea)e);
        var loops = area.GetBoundaryCurveIds().Count == 0 ? [] : area.CopyCurveLoopsInSketch();
        var note = Note.Read(area);
        double Lap(string name, double real, FabricSheetAlignment edges) =>
            edges == FabricSheetAlignment.BothEdges && note?[name]?.GetValue<double>() is { } least && least < real.Mm() + 0.01 ? least : real.Mm();
        return new()
        {
            ["host"] = doc.GetElement(area.HostId)?.UniqueId, ["sheet"] = doc.GetElement(area.FabricSheetTypeId)?.UniqueId, ["type"] = area.FabricAreaType?.UniqueId,
            ["along"] = new JsonArray(Wire.Tidy(area.Direction.X), Wire.Tidy(area.Direction.Y), Wire.Tidy(area.Direction.Z)),
            ["contour_mm"] = loops.Count == 0 ? null : doc.GetElement(area.HostId) is Wall ? "part of a wall" : loops.Any(l => l.Any(c => c is not Line)) ? "part with arcs" : loops.Count > 1
                ? "part of several contours" : Plan.Contour(Plan.Turns(loops[0].Select(c => Plan.Down(c.GetEndPoint(0))))),
            ["face"] = Faces.Key(area.FabricLocation), ["lap_length_mm"] = Lap("lap_length_mm", area.MajorLapSpliceLength, area.MajorSheetAlignment),
                ["lap_width_mm"] = Lap("lap_width_mm", area.MinorLapSpliceLength, area.MinorSheetAlignment), ["lap"] = Laps.Key(area.LapSplicePosition),
            ["from_length"] = Edges.Key(area.MajorSheetAlignment), ["from_width"] = Edges.Key(area.MinorSheetAlignment), ["deeper_mm"] = area.CoverOffset.Mm(),
        };
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        foreach (var (name, value) in Summed(e)) values[name] = value?.DeepClone();
        var area = (FabricArea)e;
        if (area.MajorSheetAlignment == FabricSheetAlignment.BothEdges) values["real_lap_length_mm"] = area.MajorLapSpliceLength.Mm();
        if (area.MinorSheetAlignment == FabricSheetAlignment.BothEdges) values["real_lap_width_mm"] = area.MinorLapSpliceLength.Mm();
    }

    JsonObject Summed(Element e)
    {
        var told = Told(Cage(e, ((FabricArea)e).HostId));
        told["sheets"] = Layers(e).Count();
        return told;
    }

    public override Element Create(Work work, Args a)
    {
        var (doc, host) = (work.Doc, Host(work, a));
        if (a.Has("contour_mm") && host is Wall) throw new Refusal("not_supported", "Archi places fabric on the whole wall, not on a part", a.Where("contour_mm"));
        var along = Flat(host, a, "along");
        var type = TypeOr<FabricAreaType>(work, a, FabricAreaType.CreateDefaultFabricAreaType);
        var sheet = work.Get<FabricSheetType>(a, "sheet").Id;
        FabricArea made;
        if (a.Has("contour_mm"))
        {
            var corners = Plan.Outline(a, host.get_BoundingBox(null).Max.Z);
            made = FabricArea.Create(doc, host, [Plan.Loop(corners)], along, corners[0], type, sheet);
        }
        else made = FabricArea.Create(doc, host, along, type, sheet);
        work.Stage.Put(made, host);
        doc.Regenerate();
        Fill(work, made, a);
        return made;
    }

    /// <summary>A direction in the plane of the slab or the wall.</summary>
    public static XYZ Flat(Element host, Args a, string name)
    {
        var p = a.Numbers(name);
        var along = new XYZ(p[0], p[1], p[2]);
        if (along.GetLength() < 1e-6 || Math.Abs(along.Normalize().DotProduct(host is Wall wall ? wall.Orientation : XYZ.BasisZ)) > 1e-4)
            throw new Refusal("bad_args", host is Wall ? "In a wall, in its plane: up [0, 0, 1] or along it" : "In a slab, horizontal: z of the direction is zero", a.Where(name));
        return along.Normalize();
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("host", "along", "contour_mm", "type")) return false;
        Fill(work, (FabricArea)e, a);
        return true;
    }

    static void Fill(Work work, FabricArea area, Args a)
    {
        var sheet = work.Get<FabricSheetType>(a, "sheet");
        if (area.FabricSheetTypeId != sheet.Id) area.FabricSheetTypeId = sheet.Id;
        area.FabricLocation = Faces.Of(a.Text("face"));
        if (a.Has("lap")) area.LapSplicePosition = Laps.Of(a.Text("lap"));
        foreach (var (name, whole) in new[] { ("lap_length_mm", sheet.OverallLength), ("lap_width_mm", sheet.OverallWidth) })
            if (a.Has(name) && a.Number(name).Ft() > whole / 2 + 1e-6) throw new Refusal("bad_args", $"Revit does not accept a lap splice over half a sheet: {(whole / 2).Mm():0.#} mm", a.Where(name));
        void Lap()
        {
            if (a.Has("lap_length_mm")) area.MajorLapSpliceLength = a.Number("lap_length_mm").Ft();
            if (a.Has("lap_width_mm")) area.MinorLapSpliceLength = a.Number("lap_width_mm").Ft();
        }
        // From edge to edge Revit stretches the laps, starting from what they are then; from one edge they are what they are set to afterwards.
        Lap();
        if (a.Has("from_length")) area.MajorSheetAlignment = Edges.Of(a.Text("from_length"));
        if (a.Has("from_width")) area.MinorSheetAlignment = Edges.Of(a.Text("from_width"));
        Lap();
        JsonNode? Least(string name, string from) => a.TextOr(from) == "both" && a.Has(name) ? a.Number(name) : null;
        Note.Write(area, new JsonObject { ["lap_length_mm"] = Least("lap_length_mm", "from_length"), ["lap_width_mm"] = Least("lap_width_mm", "from_width") });
        area.CoverOffset = a.Number("deeper_mm").Ft();
    }

    public override void Prove(Work work, Element e, Args a, Sheet s) => Measure(work, e, ((FabricArea)e).HostId, a, s);
}

/// <summary>One flat sheet laid in a slab.</summary>
sealed class FabricSheetKind : ElementKind
{
    public override string Name => "fabric_sheet";
    public override string Group => "reinforcement";
    public override string Title => "one flat fabric sheet in a slab";
    public override string Synonyms => "mesh sheet, lay one mesh, fabric sheet, single mesh, place mesh";
    public override bool Is(Element e) => e is FabricSheet f && f.FabricAreaOwnerId == ElementId.InvalidElementId;

    public override Field[] Fields =>
    [
        Field.Ref<Element>("host", "Slab or structural floor", e => e is Floor) with { Moves = true }, Field.Ref<FabricSheetType>("type", "Fabric sheet type"),
        Field.Numbers("corner_mm", 2, "Sheet corner in plan [x, y], mm") with { Moves = true },
            Field.Way("along", "Which way the sheet length runs from this corner; the width is to the left of it, seen from above") with { Moves = true },
        new("face", Kind.Choice, "At which face it lies: top, bottom") { Options = FabricAreaKind.Faces.Keys(), Optional = true, Otherwise = "bottom" },
        new("trim", Kind.Bool, "Whether to trim at the slab edges and openings with their cover") { Optional = true, Otherwise = true },
        Field.Mm("deeper_mm", "How much deeper than the cover") with { Optional = true, Otherwise = 0 },
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var (doc, f) = (e.Document, (FabricSheet)e);
        var place = f.IsBent ? null : f.GetSheetLocation();
        // At the lower face Revit turns a sheet over about its width: its length then goes back from the other corner.
        var over = place?.BasisZ.Z >= 0;
        var type = (FabricSheetType)doc.GetElement(f.GetTypeId());
        var corner = place is null ? null : over ? place.Origin : place.Origin + place.BasisX * type.OverallLength;
        var along = over ? place?.BasisX : place?.BasisX.Negate();
        return new()
        {
            ["host"] = doc.GetElement(f.HostId)?.UniqueId, ["type"] = type.UniqueId,
                ["corner_mm"] = corner is null ? "the mesh is bent" : doc.GetElement(f.HostId) is Floor ? Plan.Point(corner) : "the mesh is not in a slab",
            ["along"] = along is null ? "the mesh is bent" : new JsonArray(Wire.Tidy(along.X), Wire.Tidy(along.Y), Wire.Tidy(along.Z)),
            ["face"] = FabricAreaKind.Faces.Key(f.FabricLocation), ["trim"] = f.FabricHostReference == FabricHostReference.CutByCover, ["deeper_mm"] = f.CoverOffset.Mm(),
        };
    }

    public override void Tell(Work work, Element e, JsonObject values)
    {
        var f = (FabricSheet)e;
        (values["cut_length_mm"], values["cut_width_mm"], values["cut_kg"], values["number"]) = (f.CutOverallLength.Mm(), f.CutOverallWidth.Mm(),
            Cage.Mass(f) is { } kg ? Math.Round(kg, 3) : null, f.FabricNumber);
    }

    public override Element Create(Work work, Args a)
    {
        var (doc, host) = (work.Doc, work.Get<Element>(a, "host"));
        if (!FabricSheet.IsValidHost(host)) throw new Refusal("bad_args", $"'{work.Words(host)}' is not a structural floor: Revit places fabric only in structural ones", a.Where("host"));
        var along = FabricAreaKind.Flat(host, a, "along");
        var made = FabricSheet.Create(doc, host, work.Get<FabricSheetType>(a, "type").Id);
        work.Stage.Put(made, host);
        var p = a.Point("corner_mm");
        var box = host.get_BoundingBox(null);
        var place = new Transform(Transform.Identity) { Origin = new(p.X.Ft(), p.Y.Ft(), (box.Min.Z + box.Max.Z) / 2), BasisX = along, BasisY = XYZ.BasisZ.CrossProduct(along), BasisZ = XYZ.BasisZ };
        if (!made.IsSingleFabricSheetWithinHost(host, place)) throw new Refusal("bad_args", "The mesh from here does not fall into the slab", a.Where("corner_mm"));
        made.PlaceInHost(host, place);
        Fill(made, a);
        return made;
    }

    static void Fill(FabricSheet f, Args a)
    {
        (f.FabricLocation, f.FabricHostReference, f.CoverOffset) = (FabricAreaKind.Faces.Of(a.Text("face")), a.Flag("trim") ? FabricHostReference.CutByCover : FabricHostReference.NotCutByCover,
            a.Number("deeper_mm").Ft());
    }

    public override bool Change(Work work, Element e, Args a)
    {
        if (a.AnyNew("host", "type", "corner_mm", "along")) return false;
        Fill((FabricSheet)e, a);
        return true;
    }

    public override void Prove(Work work, Element e, Args a, Sheet s)
    {
        var cage = new Cage(e.Document.GetElement(((FabricSheet)e).HostId), [e]);
        if (a.Flag("trim")) foreach (var fault in cage.Bare().Take(3)) work.Say($"Revit trimmed it this way. {Cage.Words(work, fault)}");
        s.Add("bars", null, cage.Rows[0].Rods.Count, true);
        s.Add("kg", null, cage.Kilogrammes is { } kg ? Math.Round(kg, 2) : null, true);
    }
}
