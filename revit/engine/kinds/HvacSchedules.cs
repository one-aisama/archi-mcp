using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Analysis;

namespace Archi.Revit.Engine;

/// <summary>How much of the full load there is in each hour of a day.</summary>
sealed class DayScheduleKind : ElementKind
{
    public override string Name => "hvac_day_schedule";
    public override string Group => "loads";
    public override string Title => "daily work schedule: of people, lights and equipment";
    public override string Synonyms => "work schedule of people and lights, daily schedule";
    public override Type? UniqueByName => typeof(BuildingOperatingDaySchedule);
    public override bool Is(Element e) => e is BuildingOperatingDaySchedule;
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Schedule name"),
        Field.Numbers("hours_percent", 24, "Share of the full load by hour, %: 24 numbers, the first is from 0 to 1 h, the last from 23 to 24 h"),
    ];

    public override JsonObject Read(Work work, Element e)
    {
        var day = (BuildingOperatingDaySchedule)e;
        return new() { ["name"] = day.ScheduleName, ["hours_percent"] = new JsonArray(Enumerable.Range(0, 24).Select(h => (JsonNode)Math.Round(day.GetValueForHour(h) * 100, 4)).ToArray()) };
    }

    public override Element Create(Work work, Args a)
    {
        CheckHours(a);
        var day = BuildingOperatingDaySchedule.Create(work.Doc, Schedules.Named(a));
        Write(day, a);
        return day;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var day = (BuildingOperatingDaySchedule)e;
        if (a.New("name")) day.ScheduleName = Schedules.Named(a);
        if (!a.New("hours_percent")) return true;
        CheckHours(a);
        Write(day, a);
        return true;
    }

    static void CheckHours(Args a)
    {
        if (a.Numbers("hours_percent").Any(x => x is < 0 or > 100)) throw new Refusal("bad_args", "Load shares are from 0 to 100 %", a.Where("hours_percent"));
    }

    static void Write(BuildingOperatingDaySchedule day, Args a)
    {
        var hours = a.Numbers("hours_percent");
        for (var h = 0; h < 24; h++) day.SetValueForHour(h, hours[h] / 100);
    }
}

static class Schedules
{
    /// <summary>Revit changes a name it does not like into another one without a word, or refuses with its own text.</summary>
    public static string Named(Args a)
    {
        var name = a.Text("name");
        return NamingUtils.IsValidName(name) ? name : throw new Refusal("bad_args", $"The name '{name}' has characters that Revit does not accept", a.Where("name"));
    }
}

/// <summary>
/// A day schedule for every day of the year, told as working days, Saturdays, Sundays and the dates that differ. Revit
/// keeps the days of its template year 2023, which begins on a Sunday.
/// </summary>
sealed class YearScheduleKind : ElementKind
{
    public override string Name => "hvac_schedule";
    public override string Group => "loads";
    public override string Title => "annual work schedule made of daily ones: weekdays, Saturday, Sunday and special dates";
    public override string Synonyms => "building operating schedule, schedule for a year";
    public override Type? UniqueByName => typeof(BuildingOperatingYearSchedule);
    public override bool Is(Element e) => e is BuildingOperatingYearSchedule;

    static Field Day(string name, string title) => Field.Ref<BuildingOperatingDaySchedule>(name, title);
    public override Field[] Fields =>
    [
        new("name", Kind.Text, "Schedule name"),
        Day("workdays", "Daily schedule from Monday to Friday"),
        Day("saturday", "Schedule of Saturdays; if not named, as on weekdays") with { Optional = true },
        Day("sunday", "Schedule of Sundays; if not named, as on weekdays") with { Optional = true },
        new("dates", Kind.List, "Dates that do not follow their own day of the week: holidays, moved days") { Optional = true, Key = "date", Sparse = true, Item = [new("date", Kind.Text, "Day and month, DD.MM"), Day("day", "Daily schedule")] },
    ];

    static DateTime[] Days => Enumerable.Range(0, 365).Select(i => new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(i)).ToArray();
    static int PartOfWeek(DateTime d) => d.DayOfWeek switch { DayOfWeek.Saturday => 1, DayOfWeek.Sunday => 2, _ => 0 };
    static string Date(DateTime d) => d.ToString("dd.MM", System.Globalization.CultureInfo.InvariantCulture);

    public override JsonObject Read(Work work, Element e)
    {
        var year = (BuildingOperatingYearSchedule)e;
        var days = Days.Select(d => (Date: d, Day: year.GetScheduleForDay(d))).ToList();
        var usual = Enumerable.Range(0, 3).Select(g => days.Where(d => PartOfWeek(d.Date) == g).GroupBy(d => d.Day?.UniqueId).MaxBy(x => x.Count())!.Key).ToArray();
        return new()
        {
            ["name"] = year.ScheduleName, ["workdays"] = usual[0], ["saturday"] = usual[1], ["sunday"] = usual[2],
            ["dates"] = new JsonArray(days.Where(d => d.Day?.UniqueId != usual[PartOfWeek(d.Date)])
                .Select(d => (JsonNode)new JsonObject { ["date"] = Date(d.Date), ["day"] = d.Day?.UniqueId }).ToArray()),
        };
    }

    public override Element Create(Work work, Args a)
    {
        var usual = Usual(work, a);
        var year = BuildingOperatingYearSchedule.Create(work.Doc, usual[0], Schedules.Named(a));
        Write(work, year, a, usual);
        return year;
    }

    public override bool Change(Work work, Element e, Args a)
    {
        var year = (BuildingOperatingYearSchedule)e;
        if (a.New("name")) year.ScheduleName = Schedules.Named(a);
        if (a.AnyNew("workdays", "saturday", "sunday", "dates")) Write(work, year, a, Usual(work, a));
        return true;
    }

    static BuildingOperatingDaySchedule[] Usual(Work work, Args a)
    {
        var workdays = work.Get<BuildingOperatingDaySchedule>(a, "workdays");
        return [workdays, a.Has("saturday") ? work.Get<BuildingOperatingDaySchedule>(a, "saturday") : workdays, a.Has("sunday") ? work.Get<BuildingOperatingDaySchedule>(a, "sunday") : workdays];
    }

    static void Write(Work work, BuildingOperatingYearSchedule year, Args a, BuildingOperatingDaySchedule[] usual)
    {
        var special = new Dictionary<string, BuildingOperatingDaySchedule>();
        foreach (var item in a.List("dates"))
        {
            var date = item.Text("date");
            if (!Days.Any(d => Date(d) == date)) throw new Refusal("bad_args", $"'{date}' is not a date in the form DD.MM (Revit schedules have no 29.02)", item.Where("date"));
            special[date] = work.Get<BuildingOperatingDaySchedule>(item, "day");
        }
        // A date that goes like its day of the week is not special to Revit and is not read back as one.
        var alike = Days.Where(d => special.TryGetValue(Date(d), out var own) && own.Id == usual[PartOfWeek(d)].Id).Select(Date).ToHashSet();
        if (alike.Count > 0) a.Yield("dates", new JsonArray(a.List("dates").Where(i => !alike.Contains(i.Text("date"))).Select(i => i.Json.DeepClone()).ToArray()));
        foreach (var d in Days) year.SetScheduleForDay(d, special.GetValueOrDefault(Date(d)) ?? usual[PartOfWeek(d)]);
    }
}
