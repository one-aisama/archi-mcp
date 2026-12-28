using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// Shadows of views. Revit keeps the switch where no program can read or write it, so its own command is used and the
/// picture of the view tells whether it is on. A template made from a view with shadows carries them to other views.
/// </summary>
sealed class ViewShadows : EditCommand
{
    public override string Name => "view.shadows";
    public override string Title => "Shadows in views: turn on or off. The sun is set by the sun_time and sun_angles fields of the view itself";
    public override string Synonyms => "turn on shadows, shadows of the building, show sun, how the shadow falls, sun";
    public override string Group => "views";
    public override bool OnScreen(Document doc) => true;
    public override Field[] Fields => [Many, new("on", Kind.Bool, "true: shadows are on")];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var on = a.Flag("on");
        var views = a.List("elements").Select(x => Any(edit, x)).DistinctBy(e => e.Id).ToList();
        foreach (var e in views)
        {
            if (e is not View { IsTemplate: false, SunAndShadowSettings: not null } view || !Picture.CanDraw(view)) throw new Refusal("bad_args", $"'{work.Words(e)}' is not a model view, it cannot have shadows", a.Where("elements"));
            if (Template.Holds(view, BuiltInParameter.GRAPHIC_DISPLAY_OPTIONS_SHADOWS))
                throw new Refusal("read_only_parameter", $"Shadows of view '{view.Name}' are set by its template. Remove the template (template: null) or change it", a.Where("elements"));
            Guard(work, view, a, a.Where("elements"));
            void Switch(bool to) => Tools.In(view, doc, _ => Window.Command(doc, to ? "ID_IMAGE_SHADOW_ON" : "ID_IMAGE_SHADOW_OFF", a.At));
            var before = Shot(doc, view, a);
            Switch(on);
            bool already = Shot(doc, view, a).SequenceEqual(before);
            if (already)
            {
                // The same picture: it was so already, or shadows do not show here at all.
                Switch(!on);
                if (Shot(doc, view, a).SequenceEqual(before))
                    throw new Refusal("not_supported", $"In the picture of view '{view.Name}' shadows change nothing: with this sun they have nothing to fall on, or the view does not show them. Everything was undone", a.Where("elements"));
                Switch(on);
            }
            edit.Outcome.Own.Add(view.Id);
            edit.Row(new JsonObject { ["element"] = work.NameOf(view), ["shadows"] = on, ["already"] = already });
        }
    }

    static byte[] Shot(Document doc, View view, Args a)
    {
        var folder = Directory.CreateTempSubdirectory("archi-shadows-");
        try
        {
            var path = Path.Combine(folder.FullName, "view.png");
            Picture.Draw(doc, view, path, 600, a.Where("elements"));
            return File.ReadAllBytes(path);
        }
        finally { folder.Delete(true); }
    }
}
