using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Steel;
using Autodesk.SteelConnectionsDB;
using CA = Autodesk.AdvanceSteel.CADAccess;
using CT = Autodesk.AdvanceSteel.ConstructionTypes;
using DM = Autodesk.AdvanceSteel.DocumentManagement;
using G = Autodesk.AdvanceSteel.Geometry;

namespace Archi.Revit.Engine;

/// <summary>
/// The steel model that Revit keeps beside its own. Plates, bolts, welds and cuts are made in it by the library of Revit's
/// steel add-in, the way Autodesk's own tools do, and Revit shows what stands there. It counts in millimetres. A rollback
/// of Revit takes back what was done there too.
/// </summary>
static class Steel
{
    /// <summary>
    /// Until disposed, Revit works the steel model out at once and not in a moment when nobody asks it for anything: only so
    /// can a command read what has come of it, and only so is all of it taken back when something goes wrong.
    /// </summary>
    public static IDisposable? AtOnce(Document doc)
    {
        try { return Switch(doc); }
        // Without the steel add-in there is nothing to work out.
        catch (Exception) { return null; }
    }
    /// <summary>Apart, because a library that is not there is missed where the method that needs it is called.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    static IDisposable? Switch(Document doc) => SteelModelManager.GetInstance().GetModelCallback() is not { } call || call.SetForceSyncExecution(doc, true) ? null : new Later(doc);

    sealed class Later(Document doc) : IDisposable
    {
        public void Dispose()
        {
            try { if (doc.IsValidObject) SteelModelManager.GetInstance().GetModelCallback().SetForceSyncExecution(doc, false); }
            catch (Exception) { }
        }
    }

    const string Name = "Archi: steel";

    /// <summary>Reads the steel model. No transaction of Revit is needed for that.</summary>
    public static T Look<T>(Document doc, Func<T> body)
    {
        if (FabricationOnlyTransaction.IsWriteTransactionStarted(doc)) return body();
        using var look = new FabricationTransaction(doc, true, Name);
        var told = body();
        look.Commit();
        return told;
    }

    /// <summary>Changes the steel model inside the transaction of a command. Revit has its elements as soon as this ends.</summary>
    public static T Do<T>(Work work, string at, Func<T> body)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            using var change = new FabricationTransaction(work.Doc, false, Name, true);
            if (clock.Elapsed.TotalSeconds > 20) work.Say($"Revit took {clock.Elapsed.TotalSeconds:0} s to start up its steel database: this happens once per Revit run, after that it is immediate");
            var made = body();
            change.Commit();
            return made;
        }
        catch (Exception e) when (e is not (Refusal or Autodesk.Revit.Exceptions.ApplicationException))
        {
            throw e.Message.Contains("asynchronous") ? new Refusal("busy", "Revit is still recalculating steel connections in the background. Repeat a little later", at)
                : new Refusal("revit_refused", $"The Revit steel library did not accept: {e.Message}", at);
        }
    }
    public static void Do(Work work, string at, Action body) => Do(work, at, () => { body(); return true; });

    public static bool Is(Element e, GeomObjectType type) => e is SteelProxyElement p && p.GeomType == type;

    static Guid Uid(Element e) => SteelElementProperties.GetFabricationUniqueID(e.Document, new Reference(e));
    /// <summary>Has anything of steel been done to a member yet. Known without the library, whose first start takes minutes.</summary>
    public static bool Entered(Element e) => Uid(e) != Guid.Empty;

    /// <summary>What stands for this element in the steel model. Only inside of <see cref="Look"/> or <see cref="Do"/>.</summary>
    public static T? Of<T>(Element e) where T : CA.FilerObject => Uid(e) is var id && id != Guid.Empty ? Of<T>(id) : null;
    public static T? Of<T>(Guid id) where T : CA.FilerObject
    {
        var handle = DM.DocumentManager.GetCurrentDocument().CurrentDatabase.getUidDictionary().GetHandle(id);
        return string.IsNullOrEmpty(handle) ? null : CA.FilerObject.GetFilerObjectByHandle(handle) as T;
    }

    /// <summary>The element of Revit that shows it; of a cut, the element it is made in.</summary>
    public static Element? Shown(Document doc, CA.FilerObject o) => Shown(doc, o.GetUniqueId());
    public static Element? Shown(Document doc, Guid id) => SteelElementProperties.GetReference(doc, id) is { } r ? doc.GetElement(r) : null;
    public static Element Made(Document doc, Guid id, string at) => Shown(doc, id) ?? throw new Refusal("revit_refused", "The steel library made the part, but Revit did not show it", at);

    /// <summary>
    /// Beams, columns and braces come into the steel model only when something is done to them. Other things never do.
    /// </summary>
    public static bool IsMember(Element e) => e is FamilyInstance { Category.BuiltInCategory: BuiltInCategory.OST_StructuralFraming or BuiltInCategory.OST_StructuralColumns };
    /// <summary>What a bolt or a weld may hold and what may be cut.</summary>
    public static bool IsPart(Element e) => IsMember(e) || Is(e, GeomObjectType.Plate);

    public static void Enter(Work work, IReadOnlyCollection<Element> members, string at)
    {
        // Bolts and cuts change what they are made in. Known beforehand, it does not have to be done all over again to see that.
        foreach (var e in members) work.Look(e);
        var fresh = members.Where(e => IsMember(e) && !Entered(e)).Select(e => e.Id).Distinct().ToList();
        if (fresh.Count == 0) return;
        var tell = Moved(work, members, at);
        var left = SteelElementProperties.AddFabricationInformationForRevitElements(work.Doc, fresh);
        if (left.Count > 0) throw new Refusal("not_supported", $"Revit does not take '{work.Words(work.Doc.GetElement(left.First()))}' into steel: its family has no rolled section and shape", at);
        work.Doc.Regenerate();
        tell();
    }

    /// <summary>Asked before members come into the steel model, this tells afterwards whose ends have moved for that.</summary>
    public static Action Moved(Work work, IEnumerable<Element> members, string at)
    {
        var before = members.Where(e => IsMember(e) && !Entered(e) && !SteelSection.Bent(e) && Plan.Bodies(e).Any()).DistinctBy(e => e.Id).Select(e => new SteelSection(work, e, at)).ToList();
        return () => before.ForEach(was => was.Moves(work, new SteelSection(work, was.Member, at), "is now"));
    }

    /// <summary>
    /// The same part, standing there already. It is looked for only when the request gives no number of the project: these are
    /// the steps of a ready work, and that must find what it made when it is asked for again.
    /// </summary>
    /// <param name="near">Tells at once that a part is somewhere else, before all of it is read.</param>
    public static Element? Twin(Work work, ElementKind kind, BuiltInCategory category, Args asked, Func<CA.FilerObject, bool> near)
    {
        if (asked.Json["id"] is not null) return null;
        var there = new FilteredElementCollector(work.Doc).OfCategory(category).WhereElementIsNotElementType().Where(kind.Is).ToList();
        if (there.Count == 0) return null;
        return Look(work.Doc, () => there.Where(e => Of<CA.FilerObject>(e) is { } o && near(o)).ToList())
            .FirstOrDefault(e => kind.TryRead(work, e) is { } read && Sheet.Compare(work, kind.Fields, asked.Json, read).Ok);
    }

    /// <summary>What is bolted or welded to a part, bolts and welds among it. The library names the part itself too.</summary>
    public static List<CA.FilerObject> Held(CT.AtomicElement part)
    {
        var all = new List<CA.FilerObject>();
        foreach (var level in Enum.GetValues<CT.AtomicElement.eAssemblyLocation>())
        {
            part.GetConnectedObjects(out var ids, level);
            all.AddRange((ids ?? []).Select(CA.DatabaseManager.Open).OfType<CA.FilerObject>());
        }
        return all.DistinctBy(o => o.Handle).Where(o => o.Handle != part.Handle).ToList();
    }

    public static G.Point3d Mm(XYZ p) => new(p.X.Mm(), p.Y.Mm(), p.Z.Mm());
    public static G.Vector3d Way(XYZ v) => new(v.X, v.Y, v.Z);
    public static XYZ Ft(G.Point3d p) => new(p.x.Ft(), p.y.Ft(), p.z.Ft());
    public static XYZ Way(G.Vector3d v) => new(v.x, v.y, v.z);

    /// <summary>A closed line for the steel model. An arc is told by how far its middle stands out, as a part of half its chord.</summary>
    public static G.Polyline3d Line(PlaneFigure flat)
    {
        var sides = flat.Figure.Sides;
        var bulges = flat.Json().Select((c, i) => c!.AsArray().Count > 3 ? 2 * c[3]!.GetValue<double>() / sides[i].GetEndPoint(0).DistanceTo(sides[i].GetEndPoint(1)).Mm() : 0).ToArray();
        return G.Polyline3d.CreateFromVerticesAndBulges(flat.Corners.Select(Mm).ToArray(), bulges, Way(flat.Normal), true, 0.001);
    }

    /// <summary>What a closed line of the steel model is, null when it is not flat. It may say otherwise what was asked: see <see cref="Meant"/>.</summary>
    public static PlaneFigure? Figure(G.Polyline3d line) => PlaneFigure.Of(Whole(Curves(line)));

    public static IEnumerable<Curve> Curves(G.Polyline3d line)
    {
        line.GetCurves(out G.Curve3d[] curves);
        return curves.SelectMany(c => c switch
        {
            G.CircArc3d a when Ft(a.StartPoint).DistanceTo(Ft(a.EndPoint)).Mm() < Sheet.LengthTolerance => Circle(Ft(a.Center), a.Radius.Ft(), Way(a.Normal)),
            G.CircArc3d a => [Arc.Create(Ft(a.StartPoint), Ft(a.EndPoint), Ft(a.MidPoint))],
            G.LineSeg3d s => (IEnumerable<Curve>)[Autodesk.Revit.DB.Line.CreateBound(Ft(s.StartPoint), Ft(s.EndPoint))],
            _ => throw new Refusal("not_supported", "The part contour has a line that is neither straight nor an arc"),
        });
    }

    /// <summary>
    /// Puts an asked outline the way it is read back. The library makes one arc of those that go on along the same circle, so
    /// a corner between two of them is no corner there, and a whole circle has four of them on its axes.
    /// </summary>
    public static void Meant(Args a, string name = "corners_mm")
    {
        var flat = PlaneFigure.Asked(a, name);
        if (flat.Figure.HasArcs) a.Yield(name, PlaneFigure.Of(Whole(flat.Figure.On(flat.Plane)))!.Json());
    }

    static List<Curve> Whole(IEnumerable<Curve> line)
    {
        var sides = line.ToList();
        for (int i = 0; i < sides.Count && sides.Count > 1; i++)
        {
            int next = (i + 1) % sides.Count;
            if (sides[i] is not Arc a || sides[next] is not Arc b) continue;
            XYZ from = a.GetEndPoint(0), middle = a.GetEndPoint(1), to = b.GetEndPoint(1);
            if (from.DistanceTo(to).Mm() < Sheet.LengthTolerance)
            {
                if (Math.Abs(b.Evaluate(0.5, true).DistanceTo(a.Center) - a.Radius).Mm() <= Sheet.LengthTolerance) return Circle(a.Center, a.Radius, a.Normal).ToList();
                continue;
            }
            // A wave: no circle goes through three points in line.
            if ((middle - from).CrossProduct(to - from).GetLength() / from.DistanceTo(to) < Sheet.LengthTolerance.Ft()) continue;
            var one = Arc.Create(from, to, middle);
            if (new[] { a, b }.Any(arc => one.Distance(arc.Evaluate(0.5, true)).Mm() > Sheet.LengthTolerance)) continue;
            sides[i] = one;
            sides.RemoveAt(next);
            i = -1;
        }
        return sides;
    }

    static IEnumerable<Curve> Circle(XYZ centre, double radius, XYZ normal)
    {
        var (x, y) = (SteelGrid.Facing(normal), normal.CrossProduct(SteelGrid.Facing(normal)));
        XYZ At(double quarters) => centre + (x * Math.Cos(quarters * Math.PI / 2) + y * Math.Sin(quarters * Math.PI / 2)) * radius;
        return Enumerable.Range(0, 4).Select(i => (Curve)Arc.Create(At(i), At(i + 1), At(i + 0.5)));
    }

    /// <summary>
    /// One of the values Revit offers for a steel part, by its own word or by the one a person sees. Which ones there are may
    /// depend on what the part already has: a grade belongs to a standard.
    /// </summary>
    public static string Key(Document doc, SteelElementParamType type, CA.FilerObject of, string asked, string what, string at)
    {
        var all = Keys(doc, type, of);
        var found = (all.FirstOrDefault(k => Work.Same(k.Key, asked)) is { Key: { } own } ? own : null) ?? all.FirstOrDefault(k => Work.Same(k.Said, asked) || Work.Same(Both(k), asked)).Key;
        return found ?? throw new Refusal("not_found", $"There is no {what} '{asked}' in the steel database. Available: {string.Join("; ", all.Take(40).Select(k => k.Said.Length > 0 && !Work.Same(k.Said, k.Key) ? $"{k.Key} ({k.Said})" : k.Key))}", at);
    }

    /// <summary>The word of the library together with the one for people, when they are not the same.</summary>
    public static string Both((string Key, string Said) k) => k.Said is { Length: > 0 } said && !Work.Same(said, k.Key) ? $"{k.Key} = {said}" : k.Key;

    public static List<(string Key, string Said)> Keys(Document doc, SteelElementParamType type, CA.FilerObject? of = null)
    {
        var library = SteelModelManager.GetInstance().GetExtModelLibrary();
        return library.GetKeys(type, doc, of is null ? [] : [of.GetUniqueId()]).Select(k => (k, (library.GetParamDescription(type, k) ?? "").Trim())).ToList();
    }
}
