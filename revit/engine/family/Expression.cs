using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Archi.Revit.Engine;

/// <summary>What a value measures: a power of length, an angle, or neither.</summary>
readonly record struct Quantity(int Length, int Angle = 0)
{
    public static readonly Quantity None = new(0), Mm = new(1), Degrees = new(0, 1);
    public static Quantity operator *(Quantity a, Quantity b) => new(a.Length + b.Length, a.Angle + b.Angle);
    public static Quantity operator /(Quantity a, Quantity b) => new(a.Length - b.Length, a.Angle - b.Angle);
}

/// <summary>
/// What a request says in place of a number: 'Width/2 - 50'. Lengths are in millimetres and angles in degrees, as everywhere
/// in requests; for a formula of Revit every number gets the unit that its place asks for.
/// </summary>
abstract record Expression
{
    public sealed record Number(double Value) : Expression;
    public sealed record Name(string Of, Quantity Quantity) : Expression;
    public sealed record Sum(Expression Left, Expression Right, bool Minus) : Expression;
    public sealed record Product(Expression Left, Expression Right, bool Over) : Expression;
    public sealed record Power(Expression Base, Expression Exponent) : Expression;
    public sealed record Compare(Expression Left, Expression Right, char Sign) : Expression;
    public sealed record Call(string Function, Expression[] Of) : Expression;

    /// <summary>Millimetres in formulas. Revit only knows the word of its own language.</summary>
    public static string Mm { private get; set; } = "mm";

    static readonly string[] Turns = ["sin", "cos", "tan"], Angles = ["asin", "acos", "atan"], Logic = ["and", "or", "not"], Rounds = ["round", "roundup", "rounddown"], Bare = ["exp", "log"];
    static readonly Dictionary<string, (int Least, int Most)> Functions = new()
    {
        ["if"] = (3, 3), ["and"] = (2, 9), ["or"] = (2, 9), ["not"] = (1, 1), ["sqrt"] = (1, 1), ["abs"] = (1, 1), ["pi"] = (0, 0), ["min"] = (2, 4), ["max"] = (2, 4),
        ["round"] = (1, 1), ["roundup"] = (1, 1), ["rounddown"] = (1, 1), ["exp"] = (1, 1), ["log"] = (1, 1),
        ["sin"] = (1, 1), ["cos"] = (1, 1), ["tan"] = (1, 1), ["asin"] = (1, 1), ["acos"] = (1, 1), ["atan"] = (1, 1),
    };

    /// <summary>Everything it depends on.</summary>
    public IEnumerable<string> Names() => Called().Select(n => n.Of);
    IEnumerable<Name> Called() => this switch
    {
        Name n => [n],
        Sum s => s.Left.Called().Concat(s.Right.Called()),
        Product p => p.Left.Called().Concat(p.Right.Called()),
        Power p => p.Base.Called().Concat(p.Exponent.Called()),
        Compare c => c.Left.Called().Concat(c.Right.Called()),
        Call c => c.Of.SelectMany(x => x.Called()),
        _ => [],
    };

    /// <summary>The same with other expressions in place of some names.</summary>
    public Expression With(Func<string, Expression?> other) => this switch
    {
        Name n => other(n.Of) ?? n,
        Sum s => new Sum(s.Left.With(other), s.Right.With(other), s.Minus),
        Product p => new Product(p.Left.With(other), p.Right.With(other), p.Over),
        Power p => new Power(p.Base.With(other), p.Exponent.With(other)),
        Compare c => new Compare(c.Left.With(other), c.Right.With(other), c.Sign),
        Call c => new Call(c.Function, c.Of.Select(x => x.With(other)).ToArray()),
        _ => this,
    };

    public static Expression operator +(Expression a, Expression b) => new Sum(a, b, false);
    public static Expression operator -(Expression a, Expression b) => new Sum(a, b, true);
    public static Expression operator *(double k, Expression a) => new Product(new Number(k), a, false);

    /// <summary>The value, a yes being 1 and a no 0.</summary>
    public double At(IReadOnlyDictionary<string, double> values)
    {
        const double Turn = Math.PI / 180;
        double V(Expression x) => x.At(values);
        return this switch
        {
            Number n => n.Value,
            Name n => values[n.Of],
            Sum s => s.Minus ? V(s.Left) - V(s.Right) : V(s.Left) + V(s.Right),
            Product p => p.Over ? V(p.Left) / V(p.Right) : V(p.Left) * V(p.Right),
            Power p => Math.Pow(V(p.Base), V(p.Exponent)),
            Compare c => (c.Sign switch { '<' => V(c.Left) < V(c.Right), '>' => V(c.Left) > V(c.Right), _ => Math.Abs(V(c.Left) - V(c.Right)) < 1e-9 }) ? 1 : 0,
            Call c => c.Function switch
            {
                "if" => V(c.Of[0]) != 0 ? V(c.Of[1]) : V(c.Of[2]),
                "and" => c.Of.All(x => V(x) != 0) ? 1 : 0, "or" => c.Of.Any(x => V(x) != 0) ? 1 : 0, "not" => V(c.Of[0]) == 0 ? 1 : 0,
                "sqrt" => Math.Sqrt(V(c.Of[0])), "abs" => Math.Abs(V(c.Of[0])), "pi" => Math.PI, "min" => c.Of.Min(V), "max" => c.Of.Max(V),
                "round" => Math.Round(V(c.Of[0]), MidpointRounding.AwayFromZero), "roundup" => Math.Ceiling(V(c.Of[0]) - 1e-9), "rounddown" => Math.Floor(V(c.Of[0]) + 1e-9),
                "exp" => Math.Exp(V(c.Of[0])), "log" => Math.Log10(V(c.Of[0])),
                "sin" => Math.Sin(V(c.Of[0]) * Turn), "cos" => Math.Cos(V(c.Of[0]) * Turn), "tan" => Math.Tan(V(c.Of[0]) * Turn),
                "asin" => Math.Asin(V(c.Of[0])) / Turn, "acos" => Math.Acos(V(c.Of[0])) / Turn, _ => Math.Atan(V(c.Of[0])) / Turn,
            },
            _ => throw new InvalidOperationException(),
        };
    }

    /// <summary>
    /// The same as a sum of parameters with numbers before them, or null when it is not one. Two expressions with equal sums
    /// always give the same place, however they are written.
    /// </summary>
    public (SortedDictionary<string, double> Of, double Plus)? Linear()
    {
        static (SortedDictionary<string, double>, double) Join((SortedDictionary<string, double> Of, double Plus) a, (SortedDictionary<string, double> Of, double Plus) b, double k)
        {
            var sum = new SortedDictionary<string, double>(a.Of, StringComparer.Ordinal);
            foreach (var (name, by) in b.Of) sum[name] = sum.GetValueOrDefault(name) + k * by;
            foreach (var name in sum.Where(p => Math.Abs(p.Value) < 1e-9).Select(p => p.Key).ToList()) sum.Remove(name);
            return (sum, a.Plus + k * b.Plus);
        }
        var none = new SortedDictionary<string, double>(StringComparer.Ordinal);
        switch (this)
        {
            case Number n: return (none, n.Value);
            case Name n: none[n.Of] = 1; return (none, 0);
            case Sum s: return s.Left.Linear() is { } a && s.Right.Linear() is { } b ? Join(a, b, s.Minus ? -1 : 1) : null;
            case Product p:
                if (p.Left.Linear() is not { } l || p.Right.Linear() is not { } r) return null;
                if (r.Of.Count == 0 && !(p.Over && r.Plus == 0)) return Join((none, 0), l, p.Over ? 1 / r.Plus : r.Plus);
                return l.Of.Count == 0 && !p.Over ? Join((none, 0), r, l.Plus) : null;
            case Call { Function: "pi" }: return (none, Math.PI);
            default: return null;
        }
    }

    /// <summary>The same without what cancels out in it.</summary>
    public Expression Tidy() => Linear() is var (of, plus) ? SumOf(of.Select(p => (p.Value, Called().First(n => n.Of == p.Key))), plus) : this;

    /// <summary>A sum of parameters with numbers before them, as a person writes it: a half is said by division, a minus stands between.</summary>
    public static Expression SumOf(IEnumerable<(double By, Name Name)> parts, double plus)
    {
        Expression? sum = null;
        foreach (var (by, name) in parts.OrderBy(p => p.By < 0))
        {
            var (times, over) = Parts(Math.Abs(by));
            if (sum is null) times *= Math.Sign(by);
            Expression term = times == 1 ? name : new Product(new Number(times), name, false);
            if (over > 1) term = new Product(term, new Number(over), true);
            sum = sum is null ? term : new Sum(sum, term, by < 0);
        }
        return sum is null ? new Number(plus) : Math.Abs(plus) < 1e-9 ? sum : new Sum(sum, new Number(Math.Abs(plus)), plus < 0);
    }

    /// <summary>A number as so many parts of a whole: two thirds and not 0.66667. One that is no such thing stays as it is.</summary>
    static (double Times, int Over) Parts(double size, double noise = 1e-9) => Enumerable.Range(1, 24).FirstOrDefault(n => Math.Abs(size * n - Math.Round(size * n)) < noise * n) is var over and > 0 ? (Math.Round(size * over), over) : (size, 1);
    /// <summary>The same number without what measuring has added to it.</summary>
    public static double Neat(double by) => Parts(Math.Abs(by), 1e-5) is var (times, over) ? Math.Sign(by) * times / over : by;

    /// <summary>One text for expressions that always give the same.</summary>
    public string Key => Linear() is var (of, rest) ? string.Join("+", of.Select(p => $"{Round(p.Value)}*[{p.Key}]").Append(Round(rest))) : Say(this);
    static string Round(double v) => Math.Round(v, 9).ToString(CultureInfo.InvariantCulture);
    public bool Fixed => !Names().Any();

    /// <summary>In the words of requests.</summary>
    public sealed override string ToString() => Say(this);

    static int Rank(Expression e) => e switch { Compare => 0, Sum => 1, Product => 2, Number { Value: < 0 } => 2, Power => 3, _ => 4 };
    static string Say(Expression e)
    {
        string In(Expression x, int least) => Rank(x) < least ? $"({Say(x)})" : Say(x);
        return e switch
        {
            Number n => Round(n.Value),
            Name n => n.Of,
            Sum s => $"{In(s.Left, 1)} {(s.Minus ? "-" : "+")} {In(s.Right, 2)}",
            Product { Left: Number { Value: -1 }, Over: false } p => "-" + In(p.Right, 3),
            Product p => $"{In(p.Left, 2)}{(p.Over ? "/" : "*")}{In(p.Right, 3)}",
            Power p => $"{In(p.Base, 4)}^{In(p.Exponent, 4)}",
            Compare c => $"{In(c.Left, 1)} {c.Sign} {In(c.Right, 1)}",
            Call c => $"{c.Function}({string.Join(", ", c.Of.Select(Say))})",
            _ => "",
        };
    }

    /// <summary>What it measures; null for a bare number, which measures what its place asks for.</summary>
    public Quantity? Measured() => this switch
    {
        Name n => n.Quantity,
        _ when Fixed => null,
        Sum s => s.Left.Measured() ?? s.Right.Measured(),
        Product p when p.Over => (p.Left.Measured() ?? Quantity.None) / (p.Right.Measured() ?? Quantity.None),
        Product p => (p.Left.Measured() ?? Quantity.None) * (p.Right.Measured() ?? Quantity.None),
        Power p => p.Exponent.Fixed && p.Base.Measured() is { } m && p.Exponent.At(new Dictionary<string, double>()) is var n && n % 1 == 0 ? new(m.Length * (int)n, m.Angle * (int)n) : Quantity.None,
        Call { Function: "if" } c => c.Of[1].Measured() ?? c.Of[2].Measured(),
        Call { Function: "sqrt" } c => c.Of[0].Measured() is { } m ? new(m.Length / 2, m.Angle / 2) : null,
        Call c when Angles.Contains(c.Function) => Quantity.Degrees,
        Call { Function: "abs" or "min" or "max" or "round" or "roundup" or "rounddown" } c => c.Of.Select(x => x.Measured()).FirstOrDefault(m => m is not null),
        _ => Quantity.None,
    };

    /// <summary>As a formula of Revit for a parameter that measures this.</summary>
    public string Formula(Quantity asked)
    {
        if (Fixed) return Unit(At(new Dictionary<string, double>()), asked);
        var own = Measured() ?? asked;
        // A number may stand for a length: 'Number * 100' is a hundred millimetres that many times. Otherwise millimetres are counted as numbers.
        if (own != asked && this is not (Sum or Call { Function: "if" or "abs" or "min" or "max" or "sqrt" or "round" or "roundup" or "rounddown" }))
            return this is Product p && Lent(p, asked) is { } lent ? lent : Turned(Formula(own), own, asked);
        string In(Expression x, Quantity m, int least) => x.Fixed || Rank(x) >= least ? x.Formula(m) : $"({x.Formula(m)})";
        return this switch
        {
            Name n => $"[{n.Of}]",
            Sum s => $"{In(s.Left, asked, 1)} {(s.Minus ? "-" : "+")} {In(s.Right, asked, 2)}",
            Product p => $"{In(p.Left, p.Left.Measured() ?? Quantity.None, 2)} {(p.Over ? "/" : "*")} {In(p.Right, p.Right.Measured() ?? Quantity.None, 3)}",
            Power p => $"{In(p.Base, p.Base.Measured() ?? Quantity.None, 4)} ^ {In(p.Exponent, Quantity.None, 4)}",
            Compare c => (c.Left.Measured() ?? c.Right.Measured() ?? Quantity.None) is var m ? $"{In(c.Left, m, 1)} {c.Sign} {In(c.Right, m, 1)}" : "",
            Call { Function: "if" } c => $"if({c.Of[0].Formula(Quantity.None)}, {c.Of[1].Formula(asked)}, {c.Of[2].Formula(asked)})",
            Call { Function: "sqrt" } c => $"sqrt({c.Of[0].Formula(asked * asked)})",
            // Revit knows neither.
            Call { Function: "min" or "max" } c => c.Of.Reverse().Select(x => x.Formula(asked)).Aggregate((rest, x) => $"if({x} {(c.Function == "min" ? "<" : ">")} {rest}, {x}, {rest})"),
            Call c when Turns.Contains(c.Function) => $"{c.Function}({c.Of[0].Formula(Quantity.Degrees)})",
            // Revit rounds bare numbers only.
            Call c when Rounds.Contains(c.Function) => Turned($"{c.Function}({c.Of[0].Formula(Quantity.None)})", Quantity.None, asked),
            Call c => $"{c.Function}({string.Join(", ", c.Of.Select(x => x.Formula(Logic.Contains(c.Function) || Bare.Contains(c.Function) || Angles.Contains(c.Function) ? Quantity.None : asked)))})",
            _ => "",
        };

        static string? Lent(Product p, Quantity asked)
        {
            var (left, right) = (p.Left.Measured() ?? Quantity.None, p.Right.Measured() ?? Quantity.None);
            var rest = p.Left.Fixed ? p.Over ? asked * right : asked / right : p.Over ? left / asked : asked / left;
            string Side(Expression x, Quantity m) => x.Fixed || Rank(x) > 2 ? x.Formula(m) : $"({x.Formula(m)})";
            if (!Has(rest) || !p.Left.Fixed && !p.Right.Fixed) return null;
            return $"{Side(p.Left, p.Left.Fixed ? rest : left)} {(p.Over ? "/" : "*")} {Side(p.Right, p.Left.Fixed ? right : rest)}";
        }

        // Whether a number may be written with it.
        static bool Has(Quantity m) => m == Quantity.Degrees || m is { Length: >= 0, Angle: 0 };

        static string Unit(double value, Quantity m)
        {
            var number = Math.Round(value, 9).ToString("0.#########", CultureInfo.InvariantCulture);
            return Has(m) ? m == Quantity.None ? number : m == Quantity.Degrees ? number + "°" : $"{number} {Mm}" + string.Concat(Enumerable.Repeat($" * 1 {Mm}", m.Length - 1))
                : Turned(number, Quantity.None, m);
        }

        static string Turned(string formula, Quantity from, Quantity to)
        {
            string By(int power, string unit) => string.Concat(Enumerable.Repeat(power > 0 ? $" * 1{unit}" : $" / 1{unit}", Math.Abs(power)));
            return from == to ? formula : $"({formula})" + By(to.Length - from.Length, " " + Mm) + By(to.Angle - from.Angle, "°");
        }
    }

    /// <param name="known">What may stand in it by name, with what each measures.</param>
    public static Expression Parse(string text, IReadOnlyDictionary<string, Quantity> known, string at) => new Reading(text, known, at).All();

    sealed class Reading(string text, IReadOnlyDictionary<string, Quantity> known, string at)
    {
        static readonly (string, double)[] Units = [("mm", 1), ("cm", 10), ("m", 1000), ("°", 1)];
        /// <summary>As a family drawn in feet writes it: 0'  4 3/4".</summary>
        static readonly Regex Inches = new(@"\G(?=[\d./]+\s*['""\d])(?:(?<ft>\d+(?:\.\d+)?)\s*')?(?:\s*(?:(?:(?<in>\d+)\s+)?(?<of>\d+)/(?<by>\d+)|(?<in>\d+(?:\.\d+)?))\s*"")?", RegexOptions.CultureInvariant);
        /// <summary>Names may have spaces and signs in them, so a longer one goes first.</summary>
        readonly List<string> names = known.Keys.OrderByDescending(n => n.Length).ToList();
        int i;

        Refusal Odd(string what) => new("bad_args", $"Cannot parse the expression '{text}': {what}", at);

        public Expression All()
        {
            var e = Comparison();
            return i == text.Length ? e : throw Odd($"extra text from '{text[i..]}'");
        }

        bool Take(char c)
        {
            Space();
            if (i >= text.Length || text[i] != c) return false;
            i++;
            return true;
        }
        void Space() { while (i < text.Length && char.IsWhiteSpace(text[i])) i++; }

        Expression Comparison()
        {
            var left = Sum();
            foreach (var sign in "<>=") if (Take(sign)) return new Compare(left, Sum(), sign);
            return left;
        }

        Expression Sum()
        {
            var left = Term();
            while (true)
                if (Take('+')) left = new Sum(left, Term(), false);
                else if (Take('-')) left = new Sum(left, Term(), true);
                else return left;
        }

        Expression Term()
        {
            var left = Signed();
            while (true)
                if (Take('*')) left = new Product(left, Signed(), false);
                else if (Take('/')) left = new Product(left, Signed(), true);
                else return left;
        }

        Expression Signed()
        {
            if (Take('-')) return Signed() is var of && of is Number n ? new Number(-n.Value) : new Product(new Number(-1), of, false);
            Take('+');
            var x = Atom();
            return Take('^') ? new Power(x, Signed()) : x;
        }

        Expression Atom()
        {
            Space();
            if (i == text.Length) throw Odd("it breaks off");
            if (Take('('))
            {
                var inner = Comparison();
                return Take(')') ? inner : throw Odd("a bracket is not closed");
            }
            if (Take('['))
            {
                int end = text.IndexOf(']', i);
                var name = end < 0 ? "" : text[i..end].Trim();
                if (!known.TryGetValue(name, out var m)) throw Unknown(name);
                i = end + 1;
                return new Name(name, m);
            }
            if (Inches.Match(text, i) is { Length: > 0 } old)
            {
                double Part(string name) => old.Groups[name] is { Success: true } g ? double.Parse(g.Value, CultureInfo.InvariantCulture) : 0;
                i += old.Length;
                return new Number(Math.Round((Part("ft") * 12 + Part("in") + (old.Groups["by"].Success ? Part("of") / Part("by") : 0)) * 25.4, 9));
            }
            if (char.IsDigit(text[i]) || text[i] == '.')
            {
                int from = i;
                while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.')) i++;
                if (!double.TryParse(text[from..i], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) throw Odd($"'{text[from..i]}' is not a number");
                int after = i;
                Space();
                foreach (var (unit, by) in Units) if (Here(unit)) { i += unit.Length; return new Number(value * by); }
                i = after;
                return new Number(value);
            }
            if (names.FirstOrDefault(Here) is { } found)
            {
                i += found.Length;
                return new Name(found, known[found]);
            }
            int start = i;
            while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
            var word = text[start..i];
            if (!Functions.TryGetValue(word.ToLowerInvariant(), out var many) || !Take('(')) throw Unknown(word.Length > 0 ? word : text[start..]);
            var of = new List<Expression>();
            if (!Take(')'))
            {
                do of.Add(Comparison()); while (Take(',') || Take(';'));
                if (!Take(')')) throw Odd("a bracket is not closed");
            }
            if (of.Count < many.Least || of.Count > many.Most) throw Odd($"{word} takes a different number of values");
            return new Call(word.ToLowerInvariant(), of.ToArray());
        }

        /// <summary>The whole word stands here, not the beginning of a longer one.</summary>
        bool Here(string word) => string.CompareOrdinal(text, i, word, 0, word.Length) == 0
            && (i + word.Length == text.Length || !char.IsLetterOrDigit(word[^1]) || !char.IsLetterOrDigit(text[i + word.Length]) && text[i + word.Length] != '_');

        Refusal Unknown(string word) => new("not_found", $"In the expression '{text}' '{word}' is not understood: there is no parameter with this name{Work.Like(known.Keys, word)}", at);
    }
}
