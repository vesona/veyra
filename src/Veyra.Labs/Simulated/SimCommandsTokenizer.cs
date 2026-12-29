using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>Cutting a typed line into words and operators, and saying when it is badly formed.</summary>
public sealed partial class SimCommands
{
    private readonly record struct Token(string Text, bool Operator, bool Quoted = false);

    // Marks the tokenizer leaves where the shell fills something in when the command runs; quoting is what stops a
    // mark being left. A variable is VarMark (SplitVarMark when unquoted, so its value splits into words), its name, VarEnd.
    private const char VarMark = '\u0001', VarEnd = '\u0002', HomeMark = '\u0003', StarMark = '\u0004', AnyMark = '\u0005', SetMark = '\u0006', SplitVarMark = '\u0013';
    // Unquoted braces and commas, for {a,b} and {1..3}.
    private const char OpenBrace = '\u0014', CloseBrace = '\u0015', CommaMark = '\u0016';

    private static List<Token> Tokenize(string line)
    {
        line = Unmarked(line);
        var tokens = new List<Token>();
        var word = new StringBuilder();
        var started = false;
        var quoted = false;
        void Flush()
        {
            if (started)
                foreach (var each in Braces(word.ToString())) tokens.Add(new Token(each, false, quoted));
            word.Clear();
            started = quoted = false;
        }
        void Operator(string text) => tokens.Add(new Token(text, true));
        bool Next(int i, char c) => i + 1 < line.Length && line[i + 1] == c;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\'')
            {
                var end = line.IndexOf(c, i + 1);
                if (end < 0) end = line.Length;
                word.Append(line, i + 1, end - i - 1);
                started = quoted = true;
                i = end;
            }
            else if (c == '"')
            {
                for (i++; i < line.Length && line[i] != '"'; i++)
                {
                    if (line[i] == '\\' && i + 1 < line.Length && line[i + 1] is '"' or '\\' or '$' or '`') word.Append(line[++i]);
                    else if (line[i] is '$' or '`' && Substitution(line, ref i, quoted: true) is { } command) word.Append(command);
                    else if (line[i] == '$' && Variable(line, ref i) is { } inside) word.Append(inside);
                    else word.Append(line[i]);
                }
                started = quoted = true;
            }
            else if (c == '\\' && i + 1 < line.Length) { word.Append(line[++i]); started = quoted = true; }
            else if (char.IsWhiteSpace(c)) Flush();
            else if (c == ';')
            {
                Flush();
                if (Next(i, ';')) { Operator(";;"); i++; }
                else Operator(";");
            }
            else if (c == '|')
            {
                Flush();
                if (Next(i, '|')) { Operator("||"); i++; }
                else Operator("|");
            }
            else if (c == '&' && Next(i, '&')) { Flush(); Operator("&&"); i++; }
            else if (c == '&' && Next(i, '>'))
            {
                Flush();
                i++;
                var twice = Next(i, '>');
                Operator(twice ? "&>>" : "&>");
                if (twice) i++;
            }
            else if (c == '>')
            {
                // A bare 1 or 2 written against the arrow names the stream, and is not an argument.
                var stream = "";
                if (started && !quoted && word.ToString() is "1" or "2") { stream = word.ToString(); word.Clear(); started = false; }
                Flush();
                if (stream == "1") stream = "";
                if (Next(i, '&') && i + 2 < line.Length && line[i + 2] is '1' or '2')
                {
                    Operator(stream + ">&" + line[i + 2]);
                    i += 2;
                    continue;
                }
                var twice = Next(i, '>');
                Operator(stream + (twice ? ">>" : ">"));
                if (twice) i++;
            }
            else if (c == '<')
            {
                Flush();
                if (Next(i, '<') && i + 2 < line.Length && line[i + 2] == '<') { Operator("<<<"); i += 2; }
                else Operator("<");
            }
            // A "&" standing alone starts a background job. One inside a word, as in a web address, stays as typed.
            else if (c == '&' && !started && (i + 1 >= line.Length || char.IsWhiteSpace(line[i + 1]))) Operator("&");
            else if (c == '#' && !started) break;
            else
            {
                if (c is '$' or '`' && Substitution(line, ref i, quoted: false) is { } command) word.Append(command);
                else if (c == '$' && Variable(line, ref i) is { } mark) word.Append(SplitVarMark).Append(mark, 1, mark.Length - 1);
                else if (c == '{') word.Append(OpenBrace);
                else if (c == '}') word.Append(CloseBrace);
                else if (c == ',') word.Append(CommaMark);
                else if (c == '*') word.Append(StarMark);
                else if (c == '?') word.Append(AnyMark);
                else if (c == '[') word.Append(SetMark);
                // ~ alone or at the start of a path is the home folder; anywhere else it is a plain letter.
                else if (c == '~' && !started && (i + 1 >= line.Length || line[i + 1] is '/' or ' ' or '\t' or ';' or '|' or '&' or '>' or '<' || char.IsAsciiLetter(line[i + 1]))) word.Append(HomeMark);
                else word.Append(c);
                started = true;
            }
        }
        Flush();
        return tokens;
    }

    /// <summary>
    /// Reads $NAME, ${NAME} or $? at line[i], leaving i on its last character. Anything else after a $, such as
    /// $( ), stays as typed.
    /// </summary>
    private static string? Variable(string line, ref int i)
    {
        var rest = line.AsSpan(i + 1);
        if (rest.Length > 0 && rest[0] is '?' or '$' or '0' or '#')
        {
            i++;
            return $"{VarMark}{rest[0]}{VarEnd}";
        }
        var braced = rest.StartsWith("{");
        if (braced) rest = rest[1..];
        var length = 0;
        while (length < rest.Length && (char.IsAsciiLetterOrDigit(rest[length]) || rest[length] == '_') && !(length == 0 && char.IsAsciiDigit(rest[0]))) length++;
        if (length == 0 || (braced && (length >= rest.Length || rest[length] != '}'))) return null;
        var name = rest[..length].ToString();
        i += length + (braced ? 2 : 0);
        return $"{VarMark}{name}{VarEnd}";
    }

    private static bool IsListOperator(Token token) => token is { Operator: true, Text: ";" or "&&" or "||" };

    private static bool IsRedirection(Token token) => token.Operator && (token.Text.Contains('>') || token.Text is "<" or "<<<");

    /// <summary>What bash would say about a badly formed line, or null when it is well formed.</summary>
    private static string? SyntaxError(List<Token> tokens)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            if (!tokens[i].Operator) continue;
            if (tokens[i].Text == "&") return "background jobs are not supported on the simulated server";
            var next = i + 1 < tokens.Count ? tokens[i + 1] : (Token?)null;
            if (IsRedirection(tokens[i]))
            {
                // 2>&1 and its like name a stream, so no file follows them.
                if (tokens[i].Text.Contains(">&", StringComparison.Ordinal)) continue;
                if (next is null) return "syntax error near unexpected token `newline'";
                if (next.Value.Operator) return $"syntax error near unexpected token `{next.Value.Text}'";
                i++;
                continue;
            }
            if (tokens[i].Text == ";;") return "syntax error near unexpected token `;;'";
            var before = i > 0 ? tokens[i - 1] : (Token?)null;
            if (before is null || (before.Value.Operator && !IsRedirection(before.Value)))
                return $"syntax error near unexpected token `{tokens[i].Text}'";
            // An interactive bash would wait for the rest of the line; the simulated one cannot.
            if (next is null && tokens[i].Text != ";") return "syntax error: unexpected end of file";
        }
        return null;
    }
}
