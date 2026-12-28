using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>What is written over a table, for whoever looks for words on the drawings.</summary>
sealed partial class ScheduleKind
{
    /// <summary>The headings over several columns, in the order <see cref="Retitle"/> gives them.</summary>
    public static List<string> GroupTitles(ViewSchedule schedule) => Headings(schedule).OrderBy(h => h.Top).ThenBy(h => h.Left).Select(h => h.Title).ToList();

    /// <summary>Other words in the headings over several columns: Revit lets nobody write there, so the headings are made anew.</summary>
    public static void Retitle(ViewSchedule schedule, Func<string, string> title) =>
        GroupAll(schedule, Ungroup(schedule, "").Select(g => (title(g.Title), g.Under, "")).ToList(), Visible(schedule.Definition));
}
