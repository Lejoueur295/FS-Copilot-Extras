namespace FsCopilot.Simulation;

using System.Globalization;
using System.Text.RegularExpressions;

/// <summary>
/// Runs the code behind a switch the way the simulator does (reverse Polish, "1 (>L:X)"), with everything it reads from a table,
/// and says what it wrote. So a click can be tried on paper: nothing here reaches a simulator.
/// </summary>
internal sealed partial class CockpitCode
{
    public readonly Dictionary<string, double> Values = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<(string Name, double? Value)> Writes = [];
    private readonly string[] _tokens;

    private double? _left;
    /// <summary>What it works out to, for code that only calculates.</summary>
    public double? Result() => Run("") ? _left : null;

    public CockpitCode(string code) => _tokens = Token().Matches(code).Select(m => m.Value).ToArray();

    [GeneratedRegex(@"\([^()]*\)|'[^']*'|if\{|els\{|\}|[^\s(){}']+|[{]", RegexOptions.IgnoreCase)]
    private static partial Regex Token();

    /// <summary>False: there was something in it that isn't known here, and what was written may not be right.</summary>
    public bool Run(string mouse)
    {
        Writes.Clear(); _left = null;
        var stack = new Stack<object>();
        var kept = new Dictionary<string, object>();
        double Num() => stack.TryPop(out var v) && v is double d ? d : 0;
        string Text() => stack.TryPop(out var v) ? v as string ?? "" : "";
        void Push(double d) => stack.Push(d);
        void Yes(bool b) => stack.Push(b ? 1d : 0d);

        for (var i = 0; i < _tokens.Length; i++)
        {
            var t = _tokens[i];
            if (t[0] == '(')
            {
                var inner = t[1..^1].Trim();
                if (inner.StartsWith('>'))
                {
                    var name = Name(inner[1..]);
                    // An event may come without a value: "(>K:TOGGLE_X)".
                    double? value = stack.Count > 0 ? Num() : null;
                    Writes.Add((name, value));
                    if (value is { } v && name.Length > 1 && name[1] == ':' && "LOZ".Contains(char.ToUpperInvariant(name[0]))) Values[name] = v;
                }
                else if (inner.StartsWith("M:Event", StringComparison.OrdinalIgnoreCase)) stack.Push(mouse);
                else Push(Values.GetValueOrDefault(Name(inner)));
                continue;
            }
            if (t[0] == '\'') { stack.Push(t[1..^1]); continue; }
            if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) { Push(number); continue; }
            switch (t.ToLowerInvariant())
            {
                case "if{":
                    if (Num() == 0)
                    {
                        i = End(i);
                        if (i + 1 < _tokens.Length && _tokens[i + 1].Equals("els{", StringComparison.OrdinalIgnoreCase)) i++;
                    }
                    break;
                case "els{": i = End(i); break;
                case "}": break;
                case "quit": return true;
                case "+": Push(Num() + Num()); break;
                case "*": Push(Num() * Num()); break;
                case "-": { var b = Num(); Push(Num() - b); break; }
                case "/": { var b = Num(); var a = Num(); Push(b == 0 ? 0 : a / b); break; }
                case "%": { var b = Num(); var a = Num(); Push(b == 0 ? 0 : a % b); break; }
                case "++": Push(Num() + 1); break;
                case "--": Push(Num() - 1); break;
                case "==": Yes(Num() == Num()); break;
                case "!=": Yes(Num() != Num()); break;
                case ">": { var b = Num(); Yes(Num() > b); break; }
                case "<": { var b = Num(); Yes(Num() < b); break; }
                case ">=": { var b = Num(); Yes(Num() >= b); break; }
                case "<=": { var b = Num(); Yes(Num() <= b); break; }
                case "and" or "&&": { var b = Num(); var a = Num(); Yes(a != 0 && b != 0); break; }
                case "or" or "||": { var b = Num(); var a = Num(); Yes(a != 0 || b != 0); break; }
                case "!" or "not": Yes(Num() == 0); break;
                case "&": { var b = (long)Num(); Push((long)Num() & b); break; }
                case "|": { var b = (long)Num(); Push((long)Num() | b); break; }
                case "^": { var b = (long)Num(); Push((long)Num() ^ b); break; }
                case "~": Push(~(long)Num()); break;
                case "min": Push(Math.Min(Num(), Num())); break;
                case "max": Push(Math.Max(Num(), Num())); break;
                case "abs": Push(Math.Abs(Num())); break;
                case "neg" or "/-/": Push(-Num()); break;
                case "int" or "flr": Push(Math.Floor(Num())); break;
                case "near": Push(Math.Round(Num())); break;
                case "ceil": Push(Math.Ceiling(Num())); break;
                case "scmp": { var b = Text(); Push(string.CompareOrdinal(Text(), b)); break; }
                case "scmi": { var b = Text(); Push(string.Compare(Text(), b, StringComparison.OrdinalIgnoreCase)); break; }
                case "?": { var yes = Num(); var b = stack.TryPop(out var x) ? x : 0d; var a = stack.TryPop(out var y) ? y : 0d; stack.Push(yes != 0 ? a : b); break; }
                case "d": if (stack.Count > 0) stack.Push(stack.Peek()); break;
                case "p": stack.TryPop(out _); break;
                case "c": stack.Clear(); break;
                case "r": { if (stack.Count > 1) { var b = stack.Pop(); var a = stack.Pop(); stack.Push(b); stack.Push(a); } break; }
                case var s when Register().Match(s) is { Success: true } m:
                    var at = m.Groups[2].Value;
                    if (m.Groups[1].Value == "l") stack.Push(kept.GetValueOrDefault(at, 0d));
                    else if (m.Groups[1].Value == "s") kept[at] = stack.Count > 0 ? stack.Peek() : 0d;
                    else kept[at] = stack.Count > 0 ? stack.Pop() : 0d;
                    break;
                default: return false;
            }
        }
        _left = stack.TryPeek(out var last) && last is double d2 ? d2 : null;
        return true;
    }

    [GeneratedRegex(@"^(sp|s|l)(\d+)$")]
    private static partial Regex Register();

    private int End(int open)
    {
        for (int i = open + 1, deep = 1; i < _tokens.Length; i++)
        {
            if (_tokens[i].EndsWith('{')) deep++;
            else if (_tokens[i] == "}" && --deep == 0) return i;
        }
        return _tokens.Length;
    }

    /// <summary>"L:NAME, number" without the unit.</summary>
    public static string Name(string inner) => (inner.IndexOf(',') is var c and >= 0 ? inner[..c] : inner).Trim();
}
