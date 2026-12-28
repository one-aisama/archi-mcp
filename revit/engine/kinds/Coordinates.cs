using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// The shared coordinate system: where the project stands on the site, where true north is and where on the
/// earth. Revit keeps it in named locations, one of them current.
/// </summary>
sealed class LocationKind : ElementKind
{
    const double Degree = Math.PI / 180;

    public override string Name => "location";
    public override string Group => "coordinates";
    public override string Title => "project position on the site (shared coordinates and place on the earth)";
    public override string Synonyms => "seat the building, building elevation above sea level, "
        + "true north, elevation above sea level, building coordinates, georeferencing, building zero, shared coordinates, "
        + "site the building, project location, zero elevation, orient to cardinal directions, site location, "
        + "elevation of zero";
    public override Type UniqueByName => typeof(ProjectLocation);
    public override bool Is(Element e) => e is ProjectLocation l && l.Document.ProjectLocations.Cast<ProjectLocation>().Any(x => x.Id == l.Id);
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Position name"),
        // National grids count in thousands of kilometres.
        Field.Mm("east_mm", "East coordinate of the project origin in shared coordinates", -1e11, 1e11) with { Optional = true },
        Field.Mm("north_mm", "North coordinate of the project origin", -1e11, 1e11) with { Optional = true },
        Field.Mm("elevation_mm", "Elevation of the project zero in shared coordinates") with { Optional = true },
        new("angle_deg", Kind.Number, "Counterclockwise angle of the project X axis from the east direction; 0: project north matches true north") { Optional = true, Min = -180, Max = 180 },
        new("latitude_deg", Kind.Number, "Latitude, degrees") { Optional = true, Min = -90, Max = 90 },
        new("longitude_deg", Kind.Number, "Longitude, degrees") { Optional = true, Min = -180, Max = 180 },
        new("time_zone_h", Kind.Number, "Time zone, hours from Greenwich") { Optional = true, Min = -12, Max = 14 },
        new("current", Kind.Bool, "Make current: coordinates and the sun are computed from it") { Optional = true },
    ];

    /// <summary>East, north and height of a point of the project, and the direction of the X axis there, in the location.</summary>
    public static (double East, double North, double Elevation, double Angle) Of(ProjectLocation location, XYZ point)
    {
        ProjectPosition here = location.GetProjectPosition(point), along = location.GetProjectPosition(point + XYZ.BasisX * 1000);
        return (here.EastWest, here.NorthSouth, here.Elevation, Math.Atan2(along.NorthSouth - here.NorthSouth, along.EastWest - here.EastWest));
    }

    /// <summary>The same place and the same direction, whichever way round it is counted.</summary>
    public static bool Same((double East, double North, double Elevation, double Angle) a, (double East, double North, double Elevation, double Angle) b) =>
        Math.Abs(a.East - b.East) < 1e-4 && Math.Abs(a.North - b.North) < 1e-4 && Math.Abs(a.Elevation - b.Elevation) < 1e-4 && Math.Abs(Math.IEEERemainder(a.Angle - b.Angle, 2 * Math.PI)) < 1e-6;

    /// <summary>Every new file begins with a location at zero.</summary>
    public override bool Untouched(Element e) => e.Document.ProjectLocations.Size == 1 && Of((ProjectLocation)e, XYZ.Zero) is var p && new[] { p.East, p.North, p.Elevation, p.Angle }.All(v => Math.Abs(v) < 1e-9);

    /// <summary>Gives a point of the project the coordinates, and the X axis the direction.</summary>
    public static void Set(ProjectLocation location, XYZ point, double east, double north, double elevation, double angle)
    {
        location.SetProjectPosition(point, new ProjectPosition(east, north, elevation, angle));
        location.Document.Regenerate();
        // Revit counts the angle its own way round; what matters is how the axis lies afterwards.
        if (Math.Abs(Math.IEEERemainder(Of(location, point).Angle - angle, 2 * Math.PI)) > 1e-7)
            location.SetProjectPosition(point, new ProjectPosition(east, north, elevation, -angle));
    }

    public override JsonObject Read(Work work, Element e)
    {
        var location = (ProjectLocation)e;
        var (east, north, elevation, angle) = Of(location, XYZ.Zero);
        var site = location.GetSiteLocation();
        return new()
        {
            ["name"] = location.Name, ["east_mm"] = east.Mm(), ["north_mm"] = north.Mm(), ["elevation_mm"] = elevation.Mm(), ["angle_deg"] = Wire.Tidy(angle / Degree),
            ["latitude_deg"] = Wire.Tidy(site.Latitude / Degree), ["longitude_deg"] = Wire.Tidy(site.Longitude / Degree), ["time_zone_h"] = Wire.Tidy(site.TimeZone),
            ["current"] = work.Doc.ActiveProjectLocation.Id == location.Id,
        };
    }

    public override Element Create(Work work, Args a)
    {
        var name = a.Text("name");
        if (!NamingUtils.IsValidName(name)) throw new Refusal("bad_args", $"The name '{name}' has characters that Revit does not accept", a.Where("name"));
        var made = work.Doc.ActiveProjectLocation.Duplicate(name);
        Change(work, made, a);
        return made;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var location = (ProjectLocation)e;
        if (a.New("name")) Rename(location, a);
        if (a.AnyNew("east_mm", "north_mm", "elevation_mm", "angle_deg"))
        {
            var now = Of(location, XYZ.Zero);
            Set(location, XYZ.Zero,
                a.New("east_mm") ? a.Number("east_mm").Ft() : now.East, a.New("north_mm") ? a.Number("north_mm").Ft() : now.North,
                a.New("elevation_mm") ? a.Number("elevation_mm").Ft() : now.Elevation, a.New("angle_deg") ? a.Number("angle_deg") * Degree : now.Angle);
        }
        if (a.AnyNew("latitude_deg", "longitude_deg", "time_zone_h"))
        {
            var site = location.GetSiteLocation();
            var zone = a.New("time_zone_h") ? a.Number("time_zone_h") : site.TimeZone;
            if (a.New("latitude_deg")) site.Latitude = a.Number("latitude_deg") * Degree;
            if (a.New("longitude_deg")) site.Longitude = a.Number("longitude_deg") * Degree;
            // Revit guesses the time zone from the place, so the asked or the former one is written last.
            if (a.New("time_zone_h") || !a.ForNew) site.TimeZone = zone;
        }
        if (a.New("current"))
        {
            if (a.Flag("current")) work.Doc.ActiveProjectLocation = location;
            else if (work.Doc.ActiveProjectLocation.Id == location.Id) throw new Refusal("not_supported", "Some position always stays current: make another one current", a.Where("current"));
        }
        return true;
    }
}

/// <summary>Gives a known point of the project its shared coordinates, as a surveyor tells them.</summary>
sealed class CoordinatesAtPoint : EditCommand
{
    public override string Name => "coordinates.at_point";
    public override string Group => "coordinates";
    public override string Title => "Specify the shared coordinates of a project point (current position)";
    public override string Synonyms => "elevation of zero above sea level, site the building at coordinates, set shared coordinates, point coordinates, specify coordinates at point";
    public override Field[] Fields =>
    [
        Field.Numbers("point_mm", 3, "Project point [x, y, z], mm"), Field.Mm("east_mm", "Its east coordinate", -1e11, 1e11), Field.Mm("north_mm", "Its north coordinate", -1e11, 1e11),
        Field.Mm("elevation_mm", "Its elevation"),
        new("angle_deg", Kind.Number, "Counterclockwise angle of the project X axis from east; not named: the previous one") { Optional = true, Min = -180, Max = 180 },
        OverHand,
    ];

    protected override void Apply(Edit edit)
    {
        var (a, location) = (edit.Args, edit.Doc.ActiveProjectLocation);
        var point = a.Point3("point_mm");
        var (east, north, elevation) = (a.Number("east_mm").Ft(), a.Number("north_mm").Ft(), a.Number("elevation_mm").Ft());
        var angle = a.Has("angle_deg") ? a.Number("angle_deg") * Math.PI / 180 : LocationKind.Of(location, point).Angle;
        bool Fits((double East, double North, double Elevation, double Angle) now) => LocationKind.Same(now, (east, north, elevation, angle));
        var already = Fits(LocationKind.Of(location, point));
        if (!already)
        {
            Guard(edit.Work, location, a);
            var first = ElementKind.For(location)?.Untouched(location) == true;
            edit.Outcome.Own.Add(location.Id);
            edit.Do(Title, () => LocationKind.Set(location, point, east, north, elevation, angle));
            if (first) edit.Adopt(location);
        }
        edit.Prove(location.Id, "point coordinates", now =>
        {
            var got = LocationKind.Of((ProjectLocation)now!, point);
            if (!Fits(got)) throw Mismatch("Point coordinates", a.At, new JsonArray(east.Mm(), north.Mm(), elevation.Mm()), new JsonArray(got.East.Mm(), got.North.Mm(), got.Elevation.Mm()));
        });
        edit.Row(new JsonObject { ["location"] = location.Name, ["already"] = already });
    }
}

/// <summary>Takes the shared coordinates of a linked model or drawing for this project.</summary>
sealed class CoordinatesAcquire : EditCommand
{
    public override string Name => "coordinates.acquire";
    public override string Group => "coordinates";
    public override string Title => "Acquire shared coordinates from a Revit link or a DWG drawing. The answer gives the shared coordinates of the project zero and (link_zero) of the link zero";
    public override string Synonyms => "take coordinates from the site plan, acquire coordinates, coordinates from site plan, coordinates from linked site plan, coordinates from link, "
        + "shared coordinates from link";
    public override Field[] Fields => [new("link", Kind.Text, "Link instance: id in the project, uid or link file name"), OverHand];

    protected override void Apply(Edit edit)
    {
        var (a, asked) = (edit.Args, edit.Args.Text("link"));
        var found = edit.Work.Find(asked, typeof(Element)) is ImportInstance cad ? cad : (Element?)Links.Instance(edit.Work, asked);
        if (found is null) throw new Refusal("not_found", $"There is no link '{asked}'. Existing: {Links.Names(edit.Doc)}", a.Where("link"));
        if (found is ImportInstance { IsLinked: false }) throw new Refusal("not_supported", "Coordinates are taken from a link, and this drawing is imported as a copy", a.Where("link"));
        if (found is RevitLinkInstance { } link && link.GetLinkDocument() is null) throw new Refusal("not_supported", "The link is unloaded, run link.reload first", a.Where("link"));
        if (found is RevitLinkInstance model && model.GetLinkDocument()!.ProjectLocations.Size > 1)
            throw new Refusal("not_supported", "The linked file has several site positions, and Revit lets programs acquire coordinates only from a file with one. Delete the extra ones in it or acquire the coordinates in Revit itself", a.Where("link"));
        // Where the zero of the file stands in the shared coordinates, and where its X axis looks.
        (double East, double North, double Elevation, double Angle) Zero()
        {
            var t = ((Instance)found).GetTotalTransform();
            var at = LocationKind.Of(edit.Doc.ActiveProjectLocation, t.Origin);
            return at with { Angle = Math.IEEERemainder(at.Angle + Math.Atan2(t.BasisX.Y, t.BasisX.X), 2 * Math.PI) };
        }
        // For a plain drawing its own zero must get zero shared coordinates and zero height, and its own X axis must look east.
        bool Taken() => found is RevitLinkInstance l ? Links.OnShared(edit.Doc, l) == true : LocationKind.Same(Zero(), default);
        var (already, same) = (Taken(), false);
        if (!already)
        {
            var location = edit.Doc.ActiveProjectLocation;
            Guard(edit.Work, location, a);
            var first = ElementKind.For(location)?.Untouched(location) == true;
            edit.Outcome.Own.Add(location.Id);
            edit.Do(Title, () =>
            {
                try { edit.Doc.AcquireCoordinates(found.Id); }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException e)
                {
                    // Revit remembers which files have one system with the project: those it has taken coordinates from, and drawings made of this very project.
                    if (!e.Message.Contains("same as the host")) throw new Refusal("revit_refused", $"Revit did not acquire the coordinates: {e.Message}", a.Where("link"));
                    same = true;
                }
            });
            if (first && !same) edit.Adopt(location);
            if (same) edit.Work.Say("Revit considers that this file and the project already share one coordinate system (coordinates were taken from it earlier or it was exported from this same project), and changed nothing. link_zero says where the file stands in it; coordinates.at_point gives the project another place");
            else if (!Taken())
                if (found is RevitLinkInstance) throw Mismatch("Shared coordinates", a.At, "as in the link", "different");
                else edit.Work.Say("The drawing stores the coordinate system of the project it was exported from: that one was taken, not the zero and axes of the drawing itself");
        }
        JsonObject Told((double East, double North, double Elevation, double Angle) p) =>
            new() { ["east_mm"] = p.East.Mm(), ["north_mm"] = p.North.Mm(), ["elevation_mm"] = p.Elevation.Mm(), ["angle_deg"] = Wire.Tidy(p.Angle * 180 / Math.PI) };
        var taken = LocationKind.Of(edit.Doc.ActiveProjectLocation, XYZ.Zero);
        edit.Prove(edit.Doc.ActiveProjectLocation.Id, "shared coordinates", now =>
        {
            var later = LocationKind.Of((ProjectLocation)now!, XYZ.Zero);
            if (!LocationKind.Same(later, taken)) throw Mismatch("Shared coordinates", a.At, Told(taken), Told(later));
        });
        var row = new JsonObject { ["already"] = already || same };
        foreach (var (name, value) in Told(taken)) row[name] = value!.DeepClone();
        row["link_zero"] = Told(Zero());
        edit.Row(row);
    }
}

/// <summary>Writes the coordinates of this project into the linked file. It changes that file on disk, so it runs after the batch.</summary>
sealed class CoordinatesPublish : LinkState
{
    public override string Name => "coordinates.publish";
    public override string Group => "coordinates";
    public override string Title => "Publish shared coordinates to a linked Revit file and save it in that file. Changes that file on disk";
    public override string Synonyms => "publish coordinates, share coordinates with link, send coordinates to link, push coordinates to linked file, export shared coordinates";
    public override bool ClearsUndo => false;
    public override Field[] Fields => [LinkField];

    sealed class Save : ISaveSharedCoordinatesCallback
    {
        public SaveModifiedLinksOptions GetSaveModifiedLinksOption(RevitLinkType link) => SaveModifiedLinksOptions.SaveLinks;
    }

    static RevitLinkInstance Instance(Work work, Args a)
    {
        var link = Links.Instance(work, a.Text("link")) ?? throw new Refusal("not_found", $"Link '{a.Text("link")}' does not exist. There are: {Links.Names(work.Doc)}", a.Where("link"));
        return link.GetLinkDocument() is null ? throw new Refusal("not_supported", "The link is unloaded, run link.reload first", a.Where("link")) : link;
    }

    public override string[] CheckFirst(Work work, Args a)
    {
        var type = (RevitLinkType)work.Doc.GetElement(Instance(work, a).GetTypeId());
        return Links.FileOf(type) is { } file && !new System.IO.FileInfo(file).IsReadOnly ? [] : throw new Refusal("read_only", "The link file cannot be overwritten", a.Where("link"));
    }

    public override string[] Produce(Work work, Args a)
    {
        var instance = Instance(work, a);
        var type = (RevitLinkType)work.Doc.GetElement(instance.GetTypeId());
        if (Links.OnShared(work.Doc, instance) != true)
        {
            using var transaction = new Transaction(work.Doc, "Archi: publish coordinates");
            transaction.Start();
            work.Doc.PublishCoordinates(new LinkElementId(instance.Id, instance.GetLinkDocument().ActiveProjectLocation.Id));
            transaction.Commit();
        }
        if (Links.OnShared(work.Doc, instance) != true) throw new Refusal("mismatch", "The coordinates were not passed to the link", a.At);
        if (!type.SavePositions(new Save()) || type.HasSaveablePositions()) throw new Refusal("revit_refused", "Revit did not save the coordinates to the link file", a.At);
        return [Links.FileOf(type)!];
    }
}
