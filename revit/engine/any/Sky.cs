using System;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// The sun over the place of the project, by the short formulas of Meeus that NOAA uses: within a hundredth of a degree in our time.
/// Air bends the light and shows the sun some minutes before it rises; insolation charts leave this out, and so does this.
/// </summary>
sealed class Sky
{
    const double Degree = Math.PI / 180;
    /// <summary>Radians, and hours from Greenwich.</summary>
    public readonly double Latitude, Longitude, Zone;
    /// <summary>The direction of the X axis of the project, from the east against the clock.</summary>
    public readonly double Turn;

    public Sky(ProjectLocation location)
    {
        var site = location.GetSiteLocation();
        (Latitude, Longitude, Zone, Turn) = (site.Latitude, site.Longitude, site.TimeZone, LocationKind.Of(location, XYZ.Zero).Angle);
    }

    /// <summary>The declination, radians, and how many minutes the sun is ahead of a clock that goes evenly.</summary>
    static (double Declination, double Ahead) Moved(DateTime utc)
    {
        double t = (utc - new DateTime(2000, 1, 1, 12, 0, 0)).TotalDays / 36525;
        double mean = (280.46646 + t * (36000.76983 + 0.0003032 * t)) * Degree, turned = (357.52911 + t * (35999.05029 - 0.0001537 * t)) * Degree;
        double oval = 0.016708634 - t * (0.000042037 + 0.0000001267 * t), node = (125.04 - 1934.136 * t) * Degree;
        double centre = Math.Sin(turned) * (1.914602 - t * (0.004817 + 0.000014 * t)) + Math.Sin(2 * turned) * (0.019993 - 0.000101 * t) + Math.Sin(3 * turned) * 0.000289;
        double at = mean + (centre - 0.00569 - 0.00478 * Math.Sin(node)) * Degree;
        double tilt = (23 + (26 + (21.448 - t * (46.815 + t * (0.00059 - t * 0.001813))) / 60) / 60 + 0.00256 * Math.Cos(node)) * Degree, y = Math.Pow(Math.Tan(tilt / 2), 2);
        double ahead = y * Math.Sin(2 * mean) - 2 * oval * Math.Sin(turned) + 4 * oval * y * Math.Sin(turned) * Math.Cos(2 * mean)
            - y * y * Math.Sin(4 * mean) / 2 - 1.25 * oval * oval * Math.Sin(2 * turned);
        return (Math.Asin(Math.Sin(tilt) * Math.Sin(at)), 4 * ahead / Degree);
    }

    /// <summary>The height of the sun and its azimuth from the north by the clock, radians.</summary>
    public (double Height, double Azimuth) Stands(DateTime utc)
    {
        var (declination, ahead) = Moved(utc);
        double hour = ((utc.TimeOfDay.TotalMinutes + ahead + 4 * Longitude / Degree) / 4 - 180) * Degree;
        double height = Math.Asin(Math.Sin(Latitude) * Math.Sin(declination) + Math.Cos(Latitude) * Math.Cos(declination) * Math.Cos(hour));
        return (height, Math.Atan2(Math.Sin(hour), Math.Cos(hour) * Math.Sin(Latitude) - Math.Tan(declination) * Math.Cos(Latitude)) + Math.PI);
    }

    /// <summary>The way to the sun in the axes of the project.</summary>
    public XYZ Way(DateTime utc)
    {
        var (height, azimuth) = Stands(utc);
        double east = Math.Sin(azimuth), north = Math.Cos(azimuth), flat = Math.Cos(height);
        return new((east * Math.Cos(Turn) + north * Math.Sin(Turn)) * flat, (north * Math.Cos(Turn) - east * Math.Sin(Turn)) * flat, Math.Sin(height));
    }

    /// <summary>The moment that the clock of the place shows so many minutes of this day.</summary>
    public DateTime At(DateTime day, double minute) => DateTime.SpecifyKind(day.Date.AddMinutes(minute - Zone * 60), DateTimeKind.Utc);

    /// <summary>When the middle of the sun rises, stands in the south and sets, minutes of the day by the clock of the place. Null when it does not rise at all.</summary>
    public (double Rise, double Noon, double Set)? Day(DateTime day)
    {
        double noon = 720;
        for (int i = 0; i < 3; i++) noon = 720 - Moved(At(day, noon)).Ahead - 4 * Longitude / Degree + Zone * 60;
        double? Edge(int side)
        {
            double at = noon;
            for (int i = 0; i < 4; i++)
            {
                var (declination, ahead) = Moved(At(day, at));
                var reach = -Math.Tan(Latitude) * Math.Tan(declination);
                if (reach >= 1) return null;
                at = 720 - ahead - 4 * Longitude / Degree + Zone * 60 + side * 4 * Math.Acos(Math.Max(reach, -1)) / Degree;
            }
            return at;
        }
        return Edge(-1) is { } rise && Edge(1) is { } set ? (rise, noon, set) : null;
    }
}
