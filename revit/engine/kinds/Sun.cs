using System;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>The sun of a view of the model: where it stands, how strong it is and whether its path is shown.</summary>
static class Sun
{
    const string Written = "yyyy-MM-dd HH:mm";

    public static Field[] Fields =>
    [
        new("sun_time", Kind.Text, "Sun by date and time of the project location, for example 2026-06-21 12:00; null: the sun is set by angles")
        { Optional = true, None = true, Of = "sun_angles template" },
        new("sun_angles", Kind.Group, "Sun by angles, degrees; null: the sun is set by date and time")
        {
            Optional = true, None = true, Of = "sun_time template",
            Item =
            [
                new("azimuth_deg", Kind.Number, "Azimuth: clockwise rotation") { Min = -360, Max = 360 },
                new("altitude_deg", Kind.Number, "Altitude above the horizon") { Min = 0, Max = 90 },
                new("from", Kind.Choice, "What the azimuth is counted from: north: from north, view: from the view direction") { Options = ["north", "view"], Optional = true, Otherwise = "north" },
            ],
        },
        new("sun_path", Kind.Bool, "Show the sun path on the view") { Optional = true },
        new("shadow_intensity", Kind.Number, "Shadow intensity 0–100") { Min = 0, Max = 100, Whole = true, Optional = true, Of = "template" },
        new("sunlight_intensity", Kind.Number, "Sun brightness 0–100") { Min = 0, Max = 100, Whole = true, Optional = true, Of = "template" },
    ];

    public static void Read(View view, JsonObject into)
    {
        if (view.SunAndShadowSettings is not { } s) return;
        if (view.get_Parameter(BuiltInParameter.VIEW_GRAPH_SUN_PATH) is { } path) into["sun_path"] = path.AsInteger() == 1;
        into["shadow_intensity"] = (double)view.ShadowIntensity;
        into["sunlight_intensity"] = (double)view.SunlightIntensity;
        switch (s.SunAndShadowType)
        {
            case SunAndShadowType.StillImage:
                // Revit takes the clock of this computer for the clock of the place of the project.
                into["sun_time"] = s.StartDateAndTime.ToLocalTime().ToString(Written, CultureInfo.InvariantCulture);
                into["sun_angles"] = null;
                break;
            case SunAndShadowType.Lighting:
                into["sun_time"] = null;
                into["sun_angles"] = new JsonObject { ["azimuth_deg"] = s.Azimuth * 180 / Math.PI, ["altitude_deg"] = s.Altitude * 180 / Math.PI, ["from"] = s.RelativeToView ? "view" : "north" };
                break;
            default:
                into["sun_time"] = "the sun moves: a study over days or hours, set in Revit";
                break;
        }
    }

    public static void Apply(View view, Args a)
    {
        if (!Fields.Any(f => a.New(f.Name))) return;
        var first = Fields.First(f => a.New(f.Name)).Name;
        var s = view.SunAndShadowSettings ?? throw new Refusal("not_supported", $"View '{view.Name}' has no sun", a.Where(first));
        if (a.Has("sun_time") && a.Has("sun_angles")) throw new Refusal("bad_args", "The sun is set by one of two things: date and time, or angles", a.Where("sun_angles"));
        if (a.New("sun_path")) view.Set(BuiltInParameter.VIEW_GRAPH_SUN_PATH, a.Flag("sun_path") ? 1 : 0, a.Where("sun_path"));
        if (a.New("shadow_intensity")) view.ShadowIntensity = a.Whole("shadow_intensity", 0);
        if (a.New("sunlight_intensity")) view.SunlightIntensity = a.Whole("sunlight_intensity", 0);
        if (a.New("sun_time") && a.Has("sun_time"))
        {
            if (!DateTime.TryParseExact(a.Text("sun_time"), Written, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
                throw new Refusal("bad_args", $"Time is written like this: {new DateTime(2026, 6, 21, 12, 0, 0).ToString(Written, CultureInfo.InvariantCulture)}", a.Where("sun_time"));
            s.SunAndShadowType = SunAndShadowType.StillImage;
            s.StartDateAndTime = DateTime.SpecifyKind(local, DateTimeKind.Local);
        }
        if (a.New("sun_angles") && a.Has("sun_angles"))
        {
            var angles = a.Group("sun_angles")!;
            s.SunAndShadowType = SunAndShadowType.Lighting;
            // Not named when the sun was given by time until now: then from north.
            s.RelativeToView = angles.TextOr("from") == "view";
            s.Azimuth = angles.Number("azimuth_deg") * Math.PI / 180;
            s.Altitude = angles.Number("altitude_deg") * Math.PI / 180;
        }
    }
}
