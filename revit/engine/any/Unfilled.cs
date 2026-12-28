using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>Whether anybody has filled in what the project says of itself.</summary>
static class State
{
    /// <summary>What the templates of Revit in Russian and English say there. Their words stay the same whatever the language of Revit is.</summary>
    static readonly HashSet<string> Samples = new(Localized.Samples, StringComparer.CurrentCultureIgnoreCase)
    {
        "0001", "Project Name", "Project Number", "Owner", "Client Name", "Project Status", "Enter address here", "Enter address here Address Line 2", "## Street City, State Zip", "Issue Date",
        "Building Name", "Organization Name", "Organization Description",
    };

    /// <summary>In one line: an address may take several.</summary>
    static string? Text(Parameter field) => field.AsString() is { } text ? Regex.Replace(text, @"\s+", " ").Trim() : null;

    /// <summary>Nobody has filled the field in: it is empty, or holds what the template has put there, often just its own name.</summary>
    public static bool Unfilled(Parameter field) => Text(field) is not { Length: > 0 } text || Work.Same(text, field.Definition.Name) || Samples.Contains(text);
}
