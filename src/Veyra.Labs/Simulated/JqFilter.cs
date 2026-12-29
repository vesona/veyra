using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>A mistake in a jq program, or in what it was given, worded as jq words it.</summary>
public sealed class JqException(string message, bool compile = false) : Exception(message)
{
    public bool Compile { get; } = compile;
}

/// <summary>
/// The part of the jq language used to read and pick from JSON: paths, pipes, select, building new objects and arrays,
/// comparing, and the everyday functions. A filter takes one value and gives any number of values.
/// </summary>
public sealed partial class JqFilter
{
    // A filter that runs away is stopped, so that one command cannot fill the memory.
    private const int MostResults = 20_000;
    private const int DeepestNesting = 60;

    private delegate IEnumerable<JsonNode?> Step(JsonNode? input);

    private readonly List<string> _tokens;
    private int _at;
    private int _depth;
    private int _made;

    private JqFilter(List<string> tokens) => _tokens = tokens;

    /// <summary>Reads a program, and gives what runs it on one value.</summary>
    public static Func<JsonNode?, IEnumerable<JsonNode?>> Compile(string program)
    {
        var parser = new JqFilter(Tokens(program));
        if (parser._tokens.Count == 0) return input => [input];
        var step = parser.Pipe();
        if (parser._at < parser._tokens.Count) throw Unexpected(parser.Peek);
        return input =>
        {
            parser._made = 0;
            return step(input);
        };
    }

    private const string OnlyReads = "jq: error: the simulated server's jq only reads. Change the file with nano or sed.";

    // A "=" on its own only comes from =, |= and +=, which change the data.
    private static JqException Unexpected(string? token) => new(token == "=" ? OnlyReads
        : $"jq: error: syntax error, unexpected {(token is null ? "end of file" : $"'{token}'")}", compile: true);

    // ---- words -------------------------------------------------------------------------------

    private static List<string> Tokens(string program)
    {
        var tokens = new List<string>();
        for (var at = 0; at < program.Length;)
        {
            if (char.IsWhiteSpace(program[at])) { at++; continue; }
            if (program[at] == '#') { while (at < program.Length && program[at] != '\n') at++; continue; }
            var match = Word().Match(program, at);
            if (!match.Success) throw Unexpected(program[at] == '"' ? "\"" : program[at].ToString());
            tokens.Add(match.Value);
            at += match.Length;
        }
        return tokens;
    }

    private string? Peek => _at < _tokens.Count ? _tokens[_at] : null;

    private bool Take(string token)
    {
        if (Peek != token) return false;
        _at++;
        return true;
    }

    private void Need(string token)
    {
        if (!Take(token)) throw Unexpected(Peek);
    }

    // ---- the grammar, loosest first ------------------------------------------------------------

    private Step Pipe()
    {
        if (++_depth > DeepestNesting) throw new JqException("jq: error: the program is nested too deeply", compile: true);
        var left = Comma();
        while (Take("|"))
        {
            var (first, next) = (left, Comma());
            // Each pipe can multiply what came before it, so what comes out is counted too.
            left = input => first(input).SelectMany(value => next(value)).Select(Counted);
        }
        _depth--;
        return left;
    }

    private Step Comma()
    {
        var left = Alternative();
        while (Take(","))
        {
            var (first, next) = (left, Alternative());
            left = input => first(input).Concat(next(input));
        }
        return left;
    }

    private JsonNode? Counted(JsonNode? value) =>
        ++_made > MostResults ? throw new JqException("the simulated server stops a filter that gives this many results") : value;

    // "a // b": b stands in when a gives nothing but null and false.
    private Step Alternative()
    {
        var left = Or();
        if (!Take("//")) return left;
        var other = Alternative();
        return input =>
        {
            var good = left(input).Where(Truthy).ToList();
            return good.Count > 0 ? good : other(input);
        };
    }

    private Step Or()
    {
        var left = And();
        while (Take("or")) left = Both(left, And(), (a, b) => JsonValue.Create(Truthy(a) || Truthy(b)));
        return left;
    }

    private Step And()
    {
        var left = Comparison();
        while (Take("and")) left = Both(left, Comparison(), (a, b) => JsonValue.Create(Truthy(a) && Truthy(b)));
        return left;
    }

    private Step Comparison()
    {
        var left = Sum();
        if (Peek is not ("==" or "!=" or "<" or ">" or "<=" or ">=")) return left;
        var sign = _tokens[_at++];
        return Both(left, Sum(), (a, b) => JsonValue.Create(sign switch
        {
            "==" => Same(a, b),
            "!=" => !Same(a, b),
            "<" => Order(a, b) < 0,
            ">" => Order(a, b) > 0,
            "<=" => Order(a, b) <= 0,
            _ => Order(a, b) >= 0,
        }));
    }

    private Step Sum()
    {
        var left = Term();
        while (Peek is "+" or "-")
        {
            var add = _tokens[_at++] == "+";
            left = Both(left, Term(), add ? Plus : Minus);
        }
        return left;
    }

    private static Step Both(Step left, Step right, Func<JsonNode?, JsonNode?, JsonNode?> join) =>
        input => right(input).SelectMany(b => left(input).Select(a => join(a, b)));

    // A value, then whatever is taken out of it: .name, ["name"], [0], [] and ?.
    private Step Term()
    {
        var term = Primary();
        while (true)
        {
            if (Peek is { Length: > 1 } field && field[0] == '.' && field != "..")
            {
                _at++;
                term = Then(term, Field(Name(field[1..])));
            }
            else if (Peek == "." && _at + 1 < _tokens.Count && (_tokens[_at + 1] == "[" || _tokens[_at + 1][0] == '"'))
            {
                _at++;
                if (Peek![0] == '"') term = Then(term, Field(Name(_tokens[_at++])));
            }
            else if (Take("[")) term = Index(term);
            else if (Take("?"))
            {
                var tried = term;
                term = input => Quietly(tried, input);
            }
            else return term;
        }
    }

    private static Step Then(Step first, Step next) => input => first(input).SelectMany(value => next(value));

    private static IEnumerable<JsonNode?> Quietly(Step step, JsonNode? input)
    {
        try { return step(input).ToList(); }
        catch (JqException) { return []; }
    }

    private Step Index(Step of)
    {
        if (Take("]")) return Then(of, Each);
        var key = Pipe();
        Need("]");
        // The key is worked out from the same input as what it is taken from.
        return input => of(input).SelectMany(value => key(input).Select(k => At(value, k)));
    }

    private Step Primary()
    {
        var token = Peek ?? throw Unexpected(null);
        _at++;
        if (token == ".")
        {
            if (Peek is { } next && next[0] == '"') return Field(Name(_tokens[_at++]));
            return input => [input];
        }
        if (token[0] == '.' && token != "..") return Field(Name(token[1..]));
        if (token[0] == '"') return Text(token);
        if (char.IsAsciiDigit(token[0])) return Constant(token);
        if (token == "-") { var negated = Term(); return input => negated(input).Select(v => Minus(JsonValue.Create(0), v)); }
        if (token is "true" or "false") return _ => [JsonValue.Create(token == "true")];
        if (token == "null") return _ => [null];
        if (token == "(")
        {
            var inside = Pipe();
            Need(")");
            return inside;
        }
        if (token == "[")
        {
            if (Take("]")) return _ => [new JsonArray()];
            var items = Pipe();
            Need("]");
            return input => [new JsonArray([.. items(input).Select(v => Copy(Counted(v)))])];
        }
        if (token == "{") return Object();
        if (token == "@tsv") return input => [JsonValue.Create(Row(input, "\t", v => v.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n")))];
        if (token == "@csv") return input => [JsonValue.Create(Row(input, ",", v => v, quote: true))];
        if (char.IsAsciiLetter(token[0]) || token[0] == '_') return Function(token);
        throw Unexpected(token);
    }

    private static Step Constant(string number)
    {
        var value = JsonNode.Parse(number);
        return _ => [Copy(value)];
    }

    private static string Name(string token) => token[0] == '"' ? JsonNode.Parse(token)!.GetValue<string>() : token;

    // A string, which may have \( ... ) in it to put a value into the text.
    private Step Text(string token)
    {
        var pieces = new List<Step>();
        var plain = new StringBuilder();
        void Flush()
        {
            if (plain.Length == 0) return;
            var text = JsonNode.Parse($"\"{plain}\"")!.GetValue<string>();
            pieces.Add(_ => [JsonValue.Create(text)]);
            plain.Clear();
        }
        for (var i = 1; i < token.Length - 1; i++)
        {
            if (token[i] == '\\' && token[i + 1] == '(')
            {
                var (from, open) = (i + 2, 1);
                for (i += 2; i < token.Length - 1; i++)
                {
                    if (token[i] == '(') open++;
                    else if (token[i] == ')' && --open == 0) break;
                }
                Flush();
                var inner = new JqFilter(Tokens(token[from..i])) { _depth = _depth };
                var step = inner.Pipe();
                pieces.Add(input => step(input).Select(v => (JsonNode?)JsonValue.Create(Plain(v))));
            }
            else if (token[i] == '\\') plain.Append(token[i]).Append(token[++i]);
            else plain.Append(token[i]);
        }
        Flush();
        return input => pieces.Aggregate((IEnumerable<string>)[""], (made, piece) => piece(input).SelectMany(v => made.Select(m => Limited(m + Plain(v)))).Take(MostResults).ToList())
            .Select(s => (JsonNode?)JsonValue.Create(s));
    }

    // {name, "other name": .x, (.key): .value}
    private Step Object()
    {
        var entries = new List<(Step Key, Step Value)>();
        while (!Take("}"))
        {
            var token = Peek ?? throw Unexpected(null);
            _at++;
            Step key;
            Step? value = null;
            if (token == "(")
            {
                key = Pipe();
                Need(")");
                Need(":");
            }
            else if (token[0] == '"' || char.IsAsciiLetter(token[0]) || token[0] == '_')
            {
                var name = Name(token);
                key = _ => [JsonValue.Create(name)];
                if (Peek != ":") value = Field(name);
                else _at++;
            }
            else throw Unexpected(token);
            entries.Add((key, value ?? Alternative()));
            while (value is null && Take("|"))
            {
                var (k, v) = entries[^1];
                entries[^1] = (k, Then(v, Alternative()));
            }
            if (!Take(",") && Peek != "}") throw Unexpected(Peek);
        }
        return input => entries.Aggregate((IEnumerable<JsonObject>)[new JsonObject()], (made, entry) =>
            (from so in made
             from key in entry.Key(input)
             from value in entry.Value(input)
             select With(so, Plain(key), value)).ToList());
    }

    private static JsonObject With(JsonObject so, string key, JsonNode? value)
    {
        var next = (JsonObject)so.DeepClone();
        next[key] = Copy(value);
        return next;
    }

    // ---- functions -----------------------------------------------------------------------------

    private Step Function(string name)
    {
        Step? given = null;
        if (Take("("))
        {
            given = Pipe();
            Need(")");
        }
        JqException Unknown() => new(name == "del"
            ? OnlyReads
            : $"jq: error: {name}/{(given is null ? 0 : 1)} is not defined", compile: true);
        if (given is { } f)
            return name switch
            {
                "select" => input => f(input).Where(Truthy).Select(_ => input),
                "map" => input => [new JsonArray([.. Each(input).SelectMany(v => f(v)).Select(Copy)])],
                "has" => input => f(input).Select(k => (JsonNode?)JsonValue.Create(Has(input, k))),
                "contains" => input => f(input).Select(part => (JsonNode?)JsonValue.Create(Contains(input, part))),
                "startswith" => input => f(input).Select(s => (JsonNode?)JsonValue.Create(String(input, name).StartsWith(String(s, name), StringComparison.Ordinal))),
                "endswith" => input => f(input).Select(s => (JsonNode?)JsonValue.Create(String(input, name).EndsWith(String(s, name), StringComparison.Ordinal))),
                "test" => input => f(input).Select(p => (JsonNode?)JsonValue.Create(Matches(String(input, name), String(p, name)))),
                "join" => input => f(input).Select(s => (JsonNode?)JsonValue.Create(string.Join(String(s, name), Each(input).Select(v => v is null ? "" : Plain(v))))),
                "sort_by" => input => [Sorted(Items(input), v => f(v).FirstOrDefault())],
                "unique_by" => input => [new JsonArray([.. Items(input).Select(v => (v, key: f(v).FirstOrDefault())).OrderBy(p => p.key, Comparer)
                    .DistinctBy(p => p.key?.ToJsonString() ?? "null").Select(p => Copy(p.v))])],
                "max_by" => input => [Copy(Items(input).OrderBy(v => f(v).FirstOrDefault(), Comparer).LastOrDefault())],
                "min_by" => input => [Copy(Items(input).OrderBy(v => f(v).FirstOrDefault(), Comparer).FirstOrDefault())],
                "any" => input => [JsonValue.Create(Each(input).Any(v => f(v).Any(Truthy)))],
                "all" => input => [JsonValue.Create(Each(input).All(v => f(v).All(Truthy)))],
                _ => throw Unknown(),
            };
        return name switch
        {
            "not" => input => [JsonValue.Create(!Truthy(input))],
            "empty" => _ => [],
            "length" => input => [Length(input)],
            "keys" => input => [Keys(input)],
            "type" => input => [JsonValue.Create(Type(input))],
            "tostring" => input => [JsonValue.Create(Plain(input))],
            "tonumber" => input => [Number(input)],
            "ascii_downcase" => input => [JsonValue.Create(String(input, name).ToLowerInvariant())],
            "ascii_upcase" => input => [JsonValue.Create(String(input, name).ToUpperInvariant())],
            "add" => input => [Each(input).Aggregate((JsonNode?)null, Plus)],
            "sort" => input => [Sorted(Items(input), v => v)],
            "unique" => input => [new JsonArray([.. Items(input).Order(Comparer).DistinctBy(v => v?.ToJsonString() ?? "null").Select(Copy)])],
            "reverse" => input => [new JsonArray([.. Items(input).Reverse().Select(Copy)])],
            "first" => input => [Copy(At(input, JsonValue.Create(0)))],
            "last" => input => [Copy(At(input, JsonValue.Create(-1)))],
            "min" => input => [Copy(Items(input).Order(Comparer).FirstOrDefault())],
            "max" => input => [Copy(Items(input).Order(Comparer).LastOrDefault())],
            "to_entries" => input => [new JsonArray([.. Entries(input).Select(p => (JsonNode)new JsonObject { ["key"] = p.Key, ["value"] = Copy(p.Value) })])],
            _ => throw Unknown(),
        };
    }

    // ---- what the steps do ---------------------------------------------------------------------

    private static Step Field(string name) => input => input switch
    {
        null => [null],
        JsonObject map => [map.TryGetPropertyValue(name, out var value) ? value : null],
        _ => throw new JqException($"Cannot index {Type(input)} with string \"{name}\""),
    };

    private IEnumerable<JsonNode?> Each(JsonNode? input)
    {
        IEnumerable<JsonNode?> values = input switch
        {
            JsonArray list => list,
            JsonObject map => map.Select(p => p.Value),
            _ => throw new JqException($"Cannot iterate over {Described(input)}"),
        };
        foreach (var value in values)
        {
            if (++_made > MostResults) throw new JqException("the simulated server stops a filter that gives this many results");
            yield return value;
        }
    }

    private static JsonNode? At(JsonNode? value, JsonNode? key)
    {
        var kind = key?.GetValueKind();
        if (value is null) return null;
        if (value is JsonObject map && kind == JsonValueKind.String) return map.TryGetPropertyValue(key!.GetValue<string>(), out var found) ? found : null;
        if (value is JsonArray list && kind == JsonValueKind.Number)
        {
            var i = (int)Math.Floor(AsNumber(key!));
            if (i < 0) i += list.Count;
            return i >= 0 && i < list.Count ? list[i] : null;
        }
        throw new JqException($"Cannot index {Type(value)} with {Type(key)}{(kind == JsonValueKind.String ? $" (\"{key!.GetValue<string>()}\")" : "")}");
    }

    private static JsonArray Items(JsonNode? input) =>
        input as JsonArray ?? throw new JqException($"{Described(input)} cannot be sorted, as it is not an array");

    private static IEnumerable<KeyValuePair<string, JsonNode?>> Entries(JsonNode? input) =>
        input as JsonObject ?? throw new JqException($"{Described(input)} has no keys");

    private static JsonArray Sorted(IEnumerable<JsonNode?> items, Func<JsonNode?, JsonNode?> key) =>
        new([.. items.OrderBy(key, Comparer).Select(Copy)]);

    private static JsonNode? Copy(JsonNode? node) => node?.DeepClone();

    public static bool Truthy(JsonNode? node) => node is not null && node.GetValueKind() != JsonValueKind.False;

    private static string Type(JsonNode? node) => node?.GetValueKind() switch
    {
        null or JsonValueKind.Null => "null",
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        _ => "boolean",
    };

    // The value in an error message: its kind, and the start of it.
    private static string Described(JsonNode? node)
    {
        var text = Written(node);
        return $"{Type(node)} ({(text.Length > 11 ? text[..11] + "..." : text)})";
    }

    private static string Written(JsonNode? node) => node is null ? "null" : SimJson.Write(node, compact: true);

    // A string as it is, anything else as JSON.
    private static string Plain(JsonNode? node) =>
        node?.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : Written(node);

    private static string String(JsonNode? node, string function) =>
        node?.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : throw new JqException($"{function}() requires string inputs");

    // Numbers are read from their text, whether they were parsed or worked out here.
    private static double AsNumber(JsonNode node) => double.Parse(node.ToJsonString(), CultureInfo.InvariantCulture);

    private static bool IsNumber(JsonNode? node) => node?.GetValueKind() == JsonValueKind.Number;

    private static JsonNode Made(double number) => Math.Abs(number) < 1e15 && number == Math.Floor(number)
        ? JsonValue.Create((long)number)
        : JsonValue.Create(number);

    private static JsonNode? Number(JsonNode? input) =>
        IsNumber(input) ? Copy(input)
        : input?.GetValueKind() == JsonValueKind.String && double.TryParse(input.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? Made(n)
        : throw new JqException($"{Described(input)} cannot be parsed as a number");

    private static JsonNode? Plus(JsonNode? a, JsonNode? b)
    {
        if (a is null) return Copy(b);
        if (b is null) return Copy(a);
        if (IsNumber(a) && IsNumber(b)) return Made(AsNumber(a) + AsNumber(b));
        if (a.GetValueKind() == JsonValueKind.String && b.GetValueKind() == JsonValueKind.String) return JsonValue.Create(Limited(a.GetValue<string>() + b.GetValue<string>()));
        if (a is JsonArray x && b is JsonArray y && x.Count + y.Count <= MostResults) return new JsonArray([.. x.Concat(y).Select(Copy)]);
        if (a is JsonObject m && b is JsonObject n)
        {
            var merged = (JsonObject)m.DeepClone();
            foreach (var (key, value) in n) merged[key] = Copy(value);
            return merged;
        }
        throw new JqException($"{Described(a)} and {Described(b)} cannot be added");
    }

    private static string Limited(string text) =>
        text.Length <= 1_000_000 ? text : throw new JqException("the simulated server stops a text this long");

    private static JsonNode? Minus(JsonNode? a, JsonNode? b)
    {
        if (IsNumber(a) && IsNumber(b)) return Made(AsNumber(a!) - AsNumber(b!));
        if (a is JsonArray x && b is JsonArray y) return new JsonArray([.. x.Where(v => !y.Any(w => Same(v, w))).Select(Copy)]);
        throw new JqException($"{Described(a)} and {Described(b)} cannot be subtracted");
    }

    private static bool Same(JsonNode? a, JsonNode? b) =>
        IsNumber(a) && IsNumber(b) ? AsNumber(a!) == AsNumber(b!) : JsonNode.DeepEquals(a, b);

    // jq's order of everything: null, false, true, numbers, strings, arrays, objects.
    private static readonly Comparer<JsonNode?> Comparer = Comparer<JsonNode?>.Create(Order);

    private static int Order(JsonNode? a, JsonNode? b)
    {
        static int Rank(JsonNode? n) => n?.GetValueKind() switch
        {
            null or JsonValueKind.Null => 0,
            JsonValueKind.False => 1,
            JsonValueKind.True => 2,
            JsonValueKind.Number => 3,
            JsonValueKind.String => 4,
            JsonValueKind.Array => 5,
            _ => 6,
        };
        if (Rank(a) != Rank(b)) return Rank(a) - Rank(b);
        if (IsNumber(a)) return AsNumber(a!).CompareTo(AsNumber(b!));
        if (a?.GetValueKind() == JsonValueKind.String) return string.CompareOrdinal(a.GetValue<string>(), b!.GetValue<string>());
        if (a is JsonArray x && b is JsonArray y)
        {
            for (var i = 0; i < Math.Min(x.Count, y.Count); i++)
                if (Order(x[i], y[i]) is var found and not 0) return found;
            return x.Count - y.Count;
        }
        return a is null ? 0 : string.CompareOrdinal(Written(a), Written(b));
    }

    private static JsonNode Length(JsonNode? input) => input switch
    {
        null => JsonValue.Create(0),
        JsonArray list => JsonValue.Create(list.Count),
        JsonObject map => JsonValue.Create(map.Count),
        _ when input.GetValueKind() == JsonValueKind.String => JsonValue.Create(input.GetValue<string>().EnumerateRunes().Count()),
        _ when IsNumber(input) => Made(Math.Abs(AsNumber(input))),
        _ => throw new JqException($"{Described(input)} has no length"),
    };

    private static JsonArray Keys(JsonNode? input) => input switch
    {
        JsonArray list => new([.. Enumerable.Range(0, list.Count).Select(i => (JsonNode)JsonValue.Create(i))]),
        _ => new([.. Entries(input).Select(p => p.Key).Order(StringComparer.Ordinal).Select(k => (JsonNode)JsonValue.Create(k)!)]),
    };

    private static bool Has(JsonNode? input, JsonNode? key) => input switch
    {
        JsonObject map when key?.GetValueKind() == JsonValueKind.String => map.ContainsKey(key.GetValue<string>()),
        JsonArray list when IsNumber(key) => AsNumber(key!) >= 0 && AsNumber(key!) < list.Count,
        _ => throw new JqException($"Cannot check whether {Type(input)} has a {Type(key)} key"),
    };

    private static bool Contains(JsonNode? whole, JsonNode? part)
    {
        if (Type(whole) != Type(part)) throw new JqException($"{Described(whole)} and {Described(part)} cannot have their containment checked");
        return part switch
        {
            JsonArray wanted => wanted.All(w => ((JsonArray)whole!).Any(v => Type(v) == Type(w) && Contains(v, w))),
            JsonObject wanted => wanted.All(p => ((JsonObject)whole!).TryGetPropertyValue(p.Key, out var v) && Type(v) == Type(p.Value) && Contains(v, p.Value)),
            _ when part?.GetValueKind() == JsonValueKind.String => whole!.GetValue<string>().Contains(part.GetValue<string>(), StringComparison.Ordinal),
            _ => Same(whole, part),
        };
    }

    private static bool Matches(string text, string pattern)
    {
        try { return Regex.IsMatch(text, pattern, RegexOptions.None, TimeSpan.FromMilliseconds(200)); }
        catch (ArgumentException) { throw new JqException($"Regex failure: {pattern}"); }
        catch (RegexMatchTimeoutException) { throw new JqException("this pattern takes too long to match on the simulated server"); }
    }

    private static string Row(JsonNode? input, string between, Func<string, string> escape, bool quote = false)
    {
        var row = input as JsonArray ?? throw new JqException($"{Described(input)} is not valid in a {(quote ? "csv" : "tsv")} row");
        return string.Join(between, row.Select(v => v?.GetValueKind() switch
        {
            null or JsonValueKind.Null => "",
            JsonValueKind.String => quote ? "\"" + v.GetValue<string>().Replace("\"", "\"\"") + "\"" : escape(v.GetValue<string>()),
            JsonValueKind.Array or JsonValueKind.Object => throw new JqException($"{Described(v)} is not valid in a {(quote ? "csv" : "tsv")} row"),
            _ => Written(v),
        }));
    }

    [GeneratedRegex("""\G(?:\.\.|\.[A-Za-z_]\w*|@\w+|"(?:\\\((?:[^()"]|"(?:\\.|[^"\\])*"|\((?:[^()"]|"(?:\\.|[^"\\])*")*\))*\)|\\.|[^"\\])*"|\d+(?:\.\d+)?|[A-Za-z_]\w*|==|!=|<=|>=|//|[.|,:;()\[\]{}?<>+\-])""")]
    private static partial Regex Word();
}
