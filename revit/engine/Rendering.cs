using System;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace Archi.Revit.Engine;

/// <summary>
/// A photorealistic picture of a 3D view by Revit's own rendering, kept in the project as an image view. The API only
/// keeps the settings of rendering, so its window is opened and its buttons are pressed: render, then save into the project.
/// </summary>
sealed class RenderView : EditCommand
{
    static readonly (string, RenderingQuality)[] Qualities =
        [("draft", RenderingQuality.Draft), ("medium", RenderingQuality.Medium), ("high", RenderingQuality.High), ("very_high", RenderingQuality.VeryHigh)];
    // The size on screen is not among them: it follows the window of Revit and is nothing when that is not seen.
    static readonly (string, PrinterResolution)[] Dots =
        [("low", PrinterResolution.Low), ("medium", PrinterResolution.Medium), ("high", PrinterResolution.High), ("very_high", PrinterResolution.VeryHigh)];

    const string Command = "ID_PHOTO_RENDERING_VIEW";
    const int Render = 2033, Save = 2046, Longest = 300;

    public override string Name => "view.render";
    public override string Title => "Photorealistic rendering of a 3D view or camera by means of Revit; saved in the project as a picture (picture_view). Slow: minutes at high quality";
    public override string Synonyms => "render, photorealistic picture, visualization for the client, render a view, rendering";
    public override string Group => "views";
    public override bool OnScreen(Document doc) => true;
    public override Field[] Fields =>
    [
        Field.Ref<View>("view", "3D view or camera", v => v is View3D { IsTemplate: false }),
        new("name", Kind.Text, "Picture name in the project"),
        new("quality", Kind.Choice, "Quality") { Options = Qualities.Keys(), Optional = true, Otherwise = "draft" },
        new("dots", Kind.Choice, "Dot density when printing the size of the view frame") { Options = Dots.Keys(), Optional = true, Otherwise = "low" },
        new("new_id", Kind.Text, "Picture id in the project") { Optional = true },
    ];

    protected override void Apply(Edit edit)
    {
        var (a, work, doc) = (edit.Args, edit.Work, edit.Doc);
        var (view, name) = (work.Get<View3D>(a, "view"), a.Text("name"));
        var how = new JsonObject { ["rendered"] = Note.Call(work, view), ["quality"] = a.Text("quality"), ["dots"] = a.Text("dots") };
        var old = work.Find(name, typeof(View)) as View;
        if (old is not null && (old is not ImageView || Note.Read(old)?.ToJsonString() != how.ToJsonString()))
            throw new Refusal("exists_different", $"The view '{name}' already exists, and it is different. Name another name or delete it", a.Where("name"));
        var made = old as ImageView;
        if (made is null)
        {
            if (!NamingUtils.IsValidName(name)) throw new Refusal("bad_args", $"The name '{name}' has characters that Revit does not accept", a.Where("name"));
            made = Take(edit, view);
            edit.Do(Title, () =>
            {
                made.Name = name;
                Note.Write(made, how);
            });
            Adopt(edit, made, a.TextOr("new_id"), null);
        }
        var id = made.Id;
        edit.Prove(id, "rendering", now =>
        {
            if (now is not ImageView) throw Mismatch($"Picture '{name}'", a.At, name, null);
        });
        edit.Row(new JsonObject { ["element"] = work.NameOf(made), ["view"] = view.Name, ["already"] = old is not null });
    }

    ImageView Take(Edit edit, View3D view)
    {
        var (doc, a) = (edit.Doc, edit.Args);
        edit.Do("Archi: rendering settings", () =>
        {
            using var settings = view.GetRenderingSettings();
            using var quality = settings.GetRenderingQualitySettings();
            quality.RenderingQuality = Qualities.Of(a.Text("quality"));
            settings.SetRenderingQualitySettings(quality);
            settings.ResolutionTarget = ResolutionTarget.Printer;
            settings.PrinterResolution = Dots.Of(a.Text("dots"));
            view.SetRenderingSettings(settings);
        });
        ElementId[] Images() => new FilteredElementCollector(doc).OfClass(typeof(ImageView)).ToElementIds().ToArray();
        var had = Images();
        Tools.In(view, doc, _ => Window.Panel(doc, Command, a.At, panel =>
        {
            panel.Through(Render, progress => progress.Wait(Longest));
            panel.Through(Save, question => question.Accept());
        }));
        return Images().Except(had).Select(doc.GetElement).Cast<ImageView>().SingleOrDefault()
            ?? throw new Refusal("revit_refused", "Revit did not save the rendering to the project", a.At);
    }
}
