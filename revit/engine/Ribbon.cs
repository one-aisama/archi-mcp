using System;
using System.Collections;
using System.Linq;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// What the tool in the hand asks for on the ribbon, such as the view that a reference will lead to. The API of Revit does
/// not reach it. The lists there take their lines from services inside Revit, and there a program can choose a line as well.
/// </summary>
static class Ribbon
{
    static Type Service(string name) => AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "UIFrameworkServices")?.GetType($"UIFrameworkServices.{name}")
        ?? throw new Refusal("not_supported", "This version of Revit is built differently, and Archi cannot do this in it");

    /// <summary>Chooses the first line that stands for such a value, the number of an element for example. False when there is none.</summary>
    public static bool Choose(string tool, string list, Func<long, bool> fits)
    {
        var access = Service("WPFCollectionParameterAccess");
        using var open = (IDisposable)Activator.CreateInstance(access, tool, list)!;
        var line = ((IEnumerable)access.GetProperty("Items")!.GetValue(open)!).Cast<object>().FirstOrDefault(i => fits(Convert.ToInt64(i.GetType().GetProperty("Value")!.GetValue(i))));
        if (line is null) return false;
        access.GetProperty("Current")!.SetValue(open, line);
        return true;
    }

    /// <summary>From now on everything new goes into this design option, as when a person chooses it at the bottom of Revit's window.</summary>
    public static void Enter(DesignOption option, string at)
    {
        static string? Of(object line, string name) => line.GetType().GetProperty(name)?.GetValue(line)?.ToString();
        var line = ((IEnumerable)Service("DesignOptionService").GetMethod("getDesignOptionData")!.Invoke(null, null)!).Cast<object>().FirstOrDefault(l => Of(l, "OptionId") == option.Id.ToString())
            ?? throw new Refusal("revit_refused", $"Revit does not open the option '{option.Name}'. Everything is undone, the model is as before", at);
        Window.Guard(option.Document, at, _ => Service("CommandHandlerService").GetMethod("invokeCommandHandler")!.Invoke(null, [Of(line, "CmdId")]));
    }
}
