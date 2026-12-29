namespace Veyra.Labs.Environments;

/// <summary>
/// The part of YAML that settings files are written in: keys and values, lists with "-", [a, b] and {k: v} on one line,
/// quotes and comments. Indentation is read as strictly as the real parser reads it, and a mistake is reported with its place.
/// </summary>
public static class Yaml
{
    /// <summary>A value with the line and column it starts at, both counted from 1.</summary>
    public abstract record Node(int Line, int Column);
    public sealed record Scalar(string Value, int Line, int Column) : Node(Line, Column);
    public sealed record Sequence(IReadOnlyList<Node> Items, int Line, int Column) : Node(Line, Column);
    public sealed record Mapping(IReadOnlyList<Entry> Entries, int Line, int Column) : Node(Line, Column)
    {
        public Node? this[string key] => Entries.FirstOrDefault(e => e.Key == key)?.Value;
    }

    public sealed record Entry(string Key, Node Value, int Line, int Column);

    /// <summary>What is wrong and where.</summary>
    public sealed record Problem(string Message, int Line, int Column);

    // Indentation is how many spaces come before the text.
    private sealed record Row(int Number, int Indent, string Text);

    private sealed class Stop(Problem problem) : Exception
    {
        public Problem Problem { get; } = problem;
    }

    /// <summary>The document, or the first thing wrong with it. An empty document is an empty mapping.</summary>
    public static (Node? Root, Problem? Problem) Parse(string text)
    {
        try
        {
            var rows = Rows(text);
            if (rows.Count == 0) return (new Mapping([], 1, 1), null);
            var at = 0;
            var root = Block(rows, ref at, rows[0].Indent, -1);
            return at < rows.Count ? (null, Misplaced(rows[at], afterValue: false)) : (root, null);
        }
        catch (Stop stop) { return (null, stop.Problem); }
    }

    private static List<Row> Rows(string text)
    {
        var rows = new List<Row>();
        var number = 0;
        foreach (var line in text.Split('\n'))
        {
            number++;
            var bare = Uncommented(line).TrimEnd();
            if (bare.Length == 0 || bare == "---") continue;
            var indent = bare.Length - bare.TrimStart(' ').Length;
            if (bare[indent] == '\t') throw new Stop(new("tabs are not allowed for indent", number, 1));
            rows.Add(new(number, indent, bare[indent..]));
        }
        return rows;
    }

    // A # starts a comment at the start of a line or after a space, and not inside quotes.
    private static string Uncommented(string line)
    {
        var quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; }
            else if (c is '"' or '\'' && (i == 0 || line[i - 1] is ' ' or '[' or ',')) quote = c;
            else if (c == '#' && (i == 0 || line[i - 1] is ' ' or '\t')) return line[..i];
        }
        return line;
    }

    private static bool IsItem(Row row) => row.Text == "-" || row.Text.StartsWith("- ", StringComparison.Ordinal);

    // parent is the column of the key or dash this block stands under.
    private static Node Block(List<Row> rows, ref int at, int indent, int parent) =>
        IsItem(rows[at]) ? Items(rows, ref at, indent, parent) : Keys(rows, ref at, indent);

    private static Mapping Keys(List<Row> rows, ref int at, int indent)
    {
        var entries = new List<Entry>();
        var first = rows[at];
        while (at < rows.Count && rows[at].Indent == indent && !IsItem(rows[at]))
        {
            var row = rows[at];
            var colon = KeyEnd(row.Text);
            if (colon < 0) throw new Stop(NoColon(rows, at));
            var key = Unquoted(row.Text[..colon].TrimEnd());
            var rest = row.Text[(colon + 1)..].TrimStart();
            at++;
            Node value;
            if (rest.Length > 0) value = Inline(rest, row.Number, indent + row.Text.Length - rest.Length + 1);
            else if (at < rows.Count && (rows[at].Indent > indent || rows[at].Indent == indent && IsItem(rows[at])))
                value = Block(rows, ref at, rows[at].Indent, indent);
            else value = new Scalar("", row.Number, indent + colon + 2);
            // Written twice, the later one counts, as netplan has it.
            entries.RemoveAll(e => e.Key == key);
            entries.Add(new(key, value, row.Number, indent + 1));
            if (at < rows.Count && rows[at].Indent > indent) throw new Stop(Misplaced(rows[at], afterValue: rest.Length > 0));
        }
        // A "-" level with these keys, after the list above it has ended, belongs to no list.
        if (at < rows.Count && rows[at].Indent == indent && IsItem(rows[at]))
            throw new Stop(new("inconsistent indentation", rows[at].Number, indent + 1));
        return new(entries, first.Number, indent + 1);
    }

    private static Sequence Items(List<Row> rows, ref int at, int indent, int parent)
    {
        var items = new List<Node>();
        var first = rows[at];
        while (at < rows.Count && rows[at].Indent == indent && IsItem(rows[at]))
        {
            var row = rows[at];
            var rest = row.Text[1..].TrimStart();
            if (rest.Length == 0)
            {
                at++;
                items.Add(at < rows.Count && rows[at].Indent > indent
                    ? Block(rows, ref at, rows[at].Indent, indent)
                    : new Scalar("", row.Number, indent + 2));
            }
            else if (KeyEnd(rest) >= 0 || rest == "-" || rest.StartsWith("- ", StringComparison.Ordinal))
            {
                // What follows the dash starts a block of its own, at the column it stands in.
                var inner = indent + row.Text.Length - rest.Length;
                rows[at] = new(row.Number, inner, rest);
                items.Add(Block(rows, ref at, inner, indent));
            }
            else
            {
                items.Add(Inline(rest, row.Number, indent + row.Text.Length - rest.Length + 1));
                at++;
            }
        }
        // What follows a list is another item, or something further out. A line in between belongs to neither.
        if (at < rows.Count && !IsItem(rows[at]) && (rows[at].Indent > indent || rows[at].Indent == indent && indent > parent))
            throw new Stop(new("did not find expected '-' indicator", rows[at].Number, rows[at].Indent + 1));
        if (at < rows.Count && IsItem(rows[at]) && rows[at].Indent > indent) throw new Stop(Misplaced(rows[at], afterValue: false));
        return new(items, first.Number, indent + 1);
    }

    // A line that stands where nothing can: deeper than a line that already has its value, or between two levels.
    private static Problem Misplaced(Row row, bool afterValue)
    {
        var colon = afterValue ? KeyEnd(IsItem(row) ? row.Text[1..].TrimStart() : row.Text) : -1;
        var mark = colon < 0 ? 0 : colon + (IsItem(row) ? row.Text.Length - row.Text[1..].TrimStart().Length : 0);
        return new("inconsistent indentation", row.Number, row.Indent + mark + 1);
    }

    // The real parser reads on to find the ":", so what it reports depends on the lines that follow.
    private static Problem NoColon(List<Row> rows, int at)
    {
        if (at + 1 >= rows.Count) return new("aliases are not supported", rows[at].Number + 1, 1);
        var next = rows[at + 1];
        return next.Indent > rows[at].Indent && KeyEnd(next.Text) is var colon and >= 0
            ? new("mapping values are not allowed in this context", next.Number, next.Indent + colon + 1)
            : new("inconsistent indentation", next.Number, next.Indent + 1);
    }

    // Where the ":" of "key: value" is: one followed by a space or ending the line.
    private static int KeyEnd(string text)
    {
        var from = 0;
        if (text.Length > 0 && text[0] is '"' or '\'')
        {
            from = text.IndexOf(text[0], 1) + 1;
            if (from == 0) return -1;
        }
        else if (text.StartsWith('[') || text.StartsWith('{')) return -1;
        for (var i = from; i < text.Length; i++)
            if (text[i] == ':' && (i + 1 == text.Length || text[i + 1] == ' ')) return i;
        return -1;
    }

    private static Node Inline(string text, int line, int column)
    {
        if (text[0] is '&' or '*') throw new Stop(new("aliases are not supported", line, column));
        if (text[0] is '|' or '>') throw new Stop(new($"the simulated server does not read '{text[0]}' here", line, column));
        if (text[0] is '"' or '\'')
        {
            if (text.Length < 2 || text[^1] != text[0]) throw new Stop(new("found unexpected end of stream", line, column));
            return new Scalar(Unquoted(text), line, column);
        }
        if (text[0] is '[' or '{')
        {
            var at = 0;
            var node = Flow(text, ref at, line, column);
            if (at < text.Length) throw new Stop(new("did not find expected <document start>", line, column + at));
            return node;
        }
        // "key: a: b" is a second key on one line.
        if (KeyEnd(text) is var second and >= 0) throw new Stop(new("mapping values are not allowed in this context", line, column + second));
        return new Scalar(text, line, column);
    }

    // [a, b] and {key: value}, which may hold each other, all on one line.
    private static Node Flow(string text, ref int at, int line, int column)
    {
        var open = text[at];
        var close = open == '[' ? ']' : '}';
        var start = column + at;
        var items = new List<Node>();
        var entries = new List<Entry>();
        Stop Unclosed(int where) => new(new($"did not find expected ',' or '{close}'", line, column + where));
        at++;
        while (true)
        {
            Spaces(text, ref at);
            if (at >= text.Length) throw Unclosed(at);
            if (text[at] == close) break;
            var from = column + at;
            var item = FlowValue(text, ref at, line, column);
            Spaces(text, ref at);
            if (open == '{')
            {
                if (item is not Scalar key || at >= text.Length || text[at] != ':') throw Unclosed(at);
                at++;
                Spaces(text, ref at);
                entries.RemoveAll(e => e.Key == key.Value);
                entries.Add(new(key.Value, FlowValue(text, ref at, line, column), line, from));
                Spaces(text, ref at);
            }
            else items.Add(item);
            if (at < text.Length && text[at] == ',') at++;
            else if (at >= text.Length || text[at] != close) throw Unclosed(at);
        }
        at++;
        return open == '[' ? new Sequence(items, line, start) : new Mapping(entries, line, start);
    }

    private static Node FlowValue(string text, ref int at, int line, int column)
    {
        if (at < text.Length && text[at] is '[' or '{') return Flow(text, ref at, line, column);
        var from = at;
        if (at < text.Length && text[at] is '"' or '\'')
        {
            var end = text.IndexOf(text[at], at + 1);
            if (end < 0) throw new Stop(new("found unexpected end of stream", line, column + from));
            at = end + 1;
        }
        // A ":" ends a key only when a space follows it, so 10.0.2.2 and fe80::1 stay whole.
        else while (at < text.Length && text[at] is not (',' or '[' or ']' or '{' or '}') && !(text[at] == ':' && (at + 1 == text.Length || text[at + 1] == ' '))) at++;
        return new Scalar(Unquoted(text[from..at].TrimEnd()), line, column + from);
    }

    private static void Spaces(string text, ref int at)
    {
        while (at < text.Length && text[at] == ' ') at++;
    }

    private static string Unquoted(string text) =>
        text.Length > 1 && text[0] is '"' or '\'' && text[^1] == text[0] ? text[1..^1] : text;
}
