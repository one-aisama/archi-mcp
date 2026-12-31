using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace Archi.Revit.Engine;

/// <summary>The C# compiler lies beside the add-in. It is big, so one copy in memory serves every build of the engine.</summary>
static class Compiler
{
    const string Name = "archi-compiler";
    static readonly string[] Parts = ["Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp"];

    /// <summary>Before anything of the engine is touched: even its list of types cannot be read without the compiler.</summary>
    [ModuleInitializer]
    internal static void Prepare() => AssemblyLoadContext.GetLoadContext(typeof(Compiler).Assembly)!.Resolving += (_, wanted) => Parts.Contains(wanted.Name) ? Loaded().First(a => a.GetName().Name == wanted.Name) : null;

    static IEnumerable<Assembly> Loaded()
    {
        if (AssemblyLoadContext.All.FirstOrDefault(c => c.Name == Name) is { } ready) return ready.Assemblies;
        var beside = Path.GetDirectoryName(AppDomain.CurrentDomain.GetAssemblies().First(a => a.GetName().Name == "Archi.Revit").Location)!;
        var context = new AssemblyLoadContext(Name);
        return Parts.Select(p => context.LoadFromAssemblyPath(Path.Combine(beside, "roslyn", p + ".dll"))).ToList();
    }
}

/// <summary>
/// The agent's own code, compiled to be run once. It works with the open model and nothing else: files, the network, other
/// programs and whatever leads to them are recognised by the meaning of every name in the code, not by its spelling.
/// </summary>
sealed class AgentCode
{
    /// <summary>The method the code becomes: the document, the view on the screen, where to say something, what to call in every loop.</summary>
    public delegate object? Body(Autodesk.Revit.DB.Document doc, Autodesk.Revit.DB.View? view, Action<string> say, Action tick);

    const string Head = """
        using System; using System.Collections.Generic; using System.Linq; using System.Text;
        using Autodesk.Revit.DB; using Autodesk.Revit.DB.Architecture; using Autodesk.Revit.DB.Structure;
        using Autodesk.Revit.DB.Mechanical; using Autodesk.Revit.DB.Plumbing; using Autodesk.Revit.DB.Electrical;
        public static class Agent
        {
            static Action clock = () => { };
            public static void Tick() => clock();
            public static bool Pass() { clock(); return true; }
            public static double Ft(this double mm) => mm / 304.8;
            public static double Ft(this int mm) => mm / 304.8;
            public static double Mm(this double ft) => ft * 304.8;
            public static object Start(Document doc, View view, Action<string> say, Action tick) { clock = tick; return Run(doc, view, say); }
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            static object Run(Document doc, View view, Action<string> say)
            {
        #line 1 "code"

        """;
    const string Tail = "\nreturn null;\n}\n}\n";
    const int Members = 8, MostErrors = 5;

    static readonly CSharpParseOptions Language = new(LanguageVersion.CSharp12);
    static readonly Lazy<MetadataReference[]> References = new(() =>
    {
        var net = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return new[] { "System.Private.CoreLib", "System.Runtime", "System.Collections", "System.Linq", "System.Runtime.Extensions", "netstandard" }
            .Select(n => Path.Combine(net, n + ".dll")).Append(typeof(Autodesk.Revit.DB.Document).Assembly.Location)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToArray();
    });

    readonly byte[] program, symbols;

    public AgentCode(string code, string at)
    {
        var tree = CSharpSyntaxTree.ParseText(Head + code + Tail, Language, encoding: Encoding.UTF8);
        var compilation = CSharpCompilation.Create("agent-" + Guid.NewGuid().ToString("N"), [tree], References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        Refuse(compilation.GetDiagnostics(), at);
        var model = compilation.GetSemanticModel(tree);
        var wrong = new Limits(model).Broken(tree.GetRoot(), new TextSpan(Head.Length, code.Length)).Distinct().Take(MostErrors).ToList();
        if (wrong.Count > 0) throw new Refusal("bad_args", $"Code can work only with the open model. Not allowed: {string.Join("; ", wrong)}", at);

        var timed = CSharpSyntaxTree.Create((CSharpSyntaxNode)new Clock(model).Visit(tree.GetRoot()), Language, encoding: Encoding.UTF8);
        using var pe = new MemoryStream();
        using var pdb = new MemoryStream();
        Refuse(compilation.ReplaceSyntaxTree(tree, timed).Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb)).Diagnostics, at);
        (program, symbols) = (pe.ToArray(), pdb.ToArray());
    }

    static void Refuse(IEnumerable<Diagnostic> found, string at)
    {
        var errors = found.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count == 0) return;
        throw new Refusal("bad_args", $"The code does not compile: {string.Join("; ", errors.Take(MostErrors).Select(d => $"{Line(d.Location)}: {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}"))}", at);
    }

    static string Line(Location where) => $"line {where.GetMappedLineSpan().StartLinePosition.Line + 1}";

    /// <summary>The line of the code where it broke, when it can be told.</summary>
    public static int? LineOf(Exception e) => new StackTrace(e, true).GetFrames().FirstOrDefault(f => f.GetFileName() == "code")?.GetFileLineNumber();

    /// <summary>Runs the code and gives its result to somebody who turns it into plain data before the code is unloaded.</summary>
    public T Run<T>(Autodesk.Revit.DB.Document doc, Action<string> say, Action tick, Func<object?, T> take)
    {
        var context = new AssemblyLoadContext("archi-code", isCollectible: true);
        try
        {
            var start = context.LoadFromStream(new MemoryStream(program), new MemoryStream(symbols)).GetType("Agent", true)!.GetMethod("Start")!;
            return take(start.CreateDelegate<Body>()(doc, doc.ActiveView, say, tick));
        }
        finally { context.Unload(); }
    }

    /// <summary>What the code may name. Everything not known to be harmless is refused.</summary>
    sealed class Limits(SemanticModel model)
    {
        static readonly HashSet<string> Open =
            ["System.Linq", "System.Collections", "System.Collections.Generic", "System.Collections.ObjectModel", "System.Text", "System.Globalization"];
        static readonly HashSet<string> Basic =
        [
            "Object", "String", "Char", "Boolean", "Byte", "SByte", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64", "Single", "Double", "Decimal", "Void", "Math", "MathF", "Convert", "BitConverter",
            "DateTime", "DateTimeKind", "TimeSpan", "DayOfWeek", "Guid", "Nullable", "Tuple", "ValueTuple", "Func", "Action", "Predicate", "Comparison", "Array", "Enum", "ValueType", "Random", "Type", "Index", "Range", "HashCode",
            "StringComparison", "StringComparer", "StringSplitOptions", "MidpointRounding", "IComparable", "IEquatable", "IFormattable", "IFormatProvider", "IDisposable", "Exception", "ArgumentException",
            "ArgumentNullException", "ArgumentOutOfRangeException", "InvalidOperationException", "NotSupportedException", "NotImplementedException", "FormatException", "InvalidCastException", "NullReferenceException",
            "IndexOutOfRangeException", "ArithmeticException", "DivideByZeroException", "OverflowException", "ApplicationException", "Span", "ReadOnlySpan",
        ];
        static readonly HashSet<string> Transactions = ["Transaction", "SubTransaction", "TransactionGroup"];
        static readonly HashSet<string> Closed = ["UpdaterRegistry", "PrintManager", "ExternalFileUtils", "TransmissionData", "ModelPathUtils", "WorksharingUtils",
            // The first starts another program in the background, the second lets in a reader of files of somebody else.
            "SystemsAnalysisOptions", "PointCloudEngineRegistry"];
        /// <summary>Takes the name of a file under another word.</summary>
        static readonly HashSet<string> Readers = ["PointCloudType.Create"];
        static readonly string[] ClosedParts = ["Events", "ExternalService", "ExternalData", "DirectContext3D", "Macros"];
        static readonly HashSet<string> OfApplication = ["Create", "VersionNumber", "VersionName", "Language", "ShortCurveTolerance", "AngleTolerance", "VertexTolerance", "GetAssets"];
        static readonly HashSet<string> OfDocument = ["Close", "Save", "SaveCloudModel", "SynchronizeWithCentral", "ReloadLatest", "EditFamily", "Enable", "Print", "Export", "ExportImage", "Import", "Link", "LoadFamily", "LoadFamilySymbol"];

        public IEnumerable<string> Broken(SyntaxNode root, TextSpan theirs)
        {
            var own = root.DescendantNodes().OfType<TypeDeclarationSyntax>().ToList();
            if (own.Count != 1 || own[0].Members.Count != Members) yield return "own classes and an extra closing brace; use local functions instead of methods";
            foreach (var node in root.DescendantNodes(theirs))
            {
                // More of it than fits brings the whole of Revit down.
                if (node is StackAllocArrayCreationExpressionSyntax or ImplicitStackAllocArrayCreationExpressionSyntax) yield return $"stackalloc ({Line(node.GetLocation())})";
                if (node is not (ExpressionSyntax or AttributeSyntax or ConstructorInitializerSyntax)) continue;
                var (symbol, type) = (model.GetSymbolInfo(node).Symbol, model.GetTypeInfo(node));
                var what = (symbol is not null ? Wrong(symbol) : null) ?? Wrong(type.Type) ?? Wrong(type.ConvertedType);
                if (what is not null) yield return $"{what} ({Line(node.GetLocation())})";
            }
        }

        string? Wrong(ISymbol symbol)
        {
            if (symbol is ITypeSymbol type) return Wrong(type);
            if (symbol is INamespaceSymbol or ILabelSymbol or IRangeVariableSymbol || symbol.DeclaringSyntaxReferences.Length > 0 || symbol.ContainingType is not { } owner) return null;
            var name = $"{owner.Name}.{symbol.Name}";
            // What everybody writes, 'e.GetType().Name', is declared by an ancestor of the type.
            if (symbol is IPropertySymbol { Name: "Name" } && owner.ToDisplayString() == "System.Reflection.MemberInfo") return null;
            if (Wrong(owner) is { } inside) return inside;
            if (symbol is IEventSymbol) return name;
            if (owner.ContainingNamespace?.ToDisplayString() == "Autodesk.Revit.ApplicationServices" && !OfApplication.Contains(symbol.Name.Replace("get_", ""))) return name;
            if (owner is { Name: "Document" } && OfDocument.Any(n => symbol.Name.StartsWith(n, StringComparison.Ordinal))) return name;
            if (IsRevit(owner) && (Readers.Contains(name) || symbol is IPropertySymbol { SetMethod: not null } p && NamesFile(p.Type, p.Name) || symbol is IMethodSymbol m && m.Parameters.Any(x => NamesFile(x.Type, x.Name))))
                return $"{name}: works with files, there are ready commands for that";
            if (symbol is not IMethodSymbol method) return null;
            return method.Parameters.Select(p => Wrong(p.Type)).FirstOrDefault(w => w is not null) ?? Wrong(method.ReturnType);
        }

        static bool NamesFile(ITypeSymbol type, string name) => type.Name == "ModelPath"
            || type.SpecialType == SpecialType.System_String && new[] { "path", "file", "folder", "directory" }.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));

        static bool IsRevit(INamedTypeSymbol type) => type.ContainingNamespace?.ToDisplayString().StartsWith("Autodesk.Revit.", StringComparison.Ordinal) == true;

        string? Wrong(ITypeSymbol? type)
        {
            switch (type)
            {
                case null or IErrorTypeSymbol or ITypeParameterSymbol: return null;
                case IArrayTypeSymbol array: return Wrong(array.ElementType);
                case INamedTypeSymbol { IsAnonymousType: true }: return null;
                case INamedTypeSymbol named when named.DeclaringSyntaxReferences.Length > 0: return null;
                case INamedTypeSymbol named:
                    var space = named.ContainingNamespace?.ToDisplayString() ?? "";
                    if (space == "Autodesk.Revit.DB" && Transactions.Contains(named.Name)) return $"{named.Name}: changes already run as one action, no own one is needed";
                    var fits = space == "System" ? Basic.Contains(named.Name) : Open.Contains(space)
                        || space is "Autodesk.Revit.Creation" or "Autodesk.Revit.Exceptions" || space == "Autodesk.Revit.ApplicationServices" && named.Name is "Application" or "LanguageType"
                        || (space + ".").StartsWith("Autodesk.Revit.DB.", StringComparison.Ordinal) && !Closed.Contains(named.Name) && !ClosedParts.Contains(space.Split('.').Last());
                    return fits ? named.TypeArguments.Select(Wrong).FirstOrDefault(w => w is not null) : named.ToDisplayString();
                default: return type.ToDisplayString();
            }
        }
    }

    /// <summary>Puts a look at the clock into every loop and function, so that endless code stops by itself: Revit cannot be interrupted from outside.</summary>
    sealed class Clock(SemanticModel model) : CSharpSyntaxRewriter
    {
        static readonly StatementSyntax Tick = SyntaxFactory.ParseStatement("Agent.Tick();");
        static readonly QueryClauseSyntax Pass = ((QueryExpressionSyntax)SyntaxFactory.ParseExpression("from x in y where Agent.Pass() select x")).Body.Clauses[0];
        static BlockSyntax Timed(SyntaxNode? body) => body switch
        {
            BlockSyntax block => block.WithStatements(block.Statements.Insert(0, Tick)),
            StatementSyntax one => SyntaxFactory.Block(Tick, one),
            _ => throw new InvalidOperationException("no body"),
        };
        static BlockSyntax Timed(ExpressionSyntax value, bool gives) => SyntaxFactory.Block(Tick, gives
            ? SyntaxFactory.ReturnStatement(value).WithReturnKeyword(SyntaxFactory.Token(SyntaxKind.ReturnKeyword).WithTrailingTrivia(SyntaxFactory.Space)) : SyntaxFactory.ExpressionStatement(value));

        public override SyntaxNode? VisitWhileStatement(WhileStatementSyntax n) => n.WithCondition((ExpressionSyntax)Visit(n.Condition)).WithStatement(Timed(Visit(n.Statement)));
        public override SyntaxNode? VisitDoStatement(DoStatementSyntax n) => n.WithCondition((ExpressionSyntax)Visit(n.Condition)).WithStatement(Timed(Visit(n.Statement)));
        public override SyntaxNode? VisitForStatement(ForStatementSyntax n) => ((ForStatementSyntax)base.VisitForStatement(n)!) is var f ? f.WithStatement(Timed(f.Statement)) : null;
        public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax n) => ((ForEachStatementSyntax)base.VisitForEachStatement(n)!) is var f ? f.WithStatement(Timed(f.Statement)) : null;
        public override SyntaxNode? VisitForEachVariableStatement(ForEachVariableStatementSyntax n) => ((ForEachVariableStatementSyntax)base.VisitForEachVariableStatement(n)!) is var f ? f.WithStatement(Timed(f.Statement)) : null;

        public override SyntaxNode? VisitGotoStatement(GotoStatementSyntax n) => SyntaxFactory.Block(Tick, n);
        public override SyntaxNode? VisitQueryBody(QueryBodySyntax n) => ((QueryBodySyntax)base.VisitQueryBody(n)!) is var q
            ? q.WithClauses(SyntaxFactory.List(q.Clauses.SelectMany(c => c is FromClauseSyntax ? new[] { c, Pass } : [c]).Prepend(Pass))) : null;

        public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax n)
        {
            var gives = n.ReturnType is not PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.VoidKeyword };
            var f = (LocalFunctionStatementSyntax)base.VisitLocalFunctionStatement(n)!;
            if (f.Body is not null) return f.WithBody(Timed(f.Body));
            // The ends of lines around what is taken away stay: a failure further down is told by its line.
            return f.WithExpressionBody(null).WithSemicolonToken(default).WithBody(Timed(f.ExpressionBody!.Expression, gives).WithLeadingTrivia(f.ExpressionBody.ArrowToken.TrailingTrivia).WithTrailingTrivia(f.GetTrailingTrivia()));
        }

        public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax n) => Lambda((SimpleLambdaExpressionSyntax)base.VisitSimpleLambdaExpression(n)!, n);
        public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax n) => Lambda((ParenthesizedLambdaExpressionSyntax)base.VisitParenthesizedLambdaExpression(n)!, n);

        LambdaExpressionSyntax Lambda(LambdaExpressionSyntax now, LambdaExpressionSyntax was) => now.Block is { } block ? now.WithBlock(Timed(block))
            : now.WithExpressionBody(null).WithBlock(Timed(now.ExpressionBody!, model.GetSymbolInfo(was).Symbol is not IMethodSymbol { ReturnsVoid: true }));
    }
}
