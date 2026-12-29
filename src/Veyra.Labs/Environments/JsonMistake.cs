using System.Globalization;

namespace Veyra.Labs.Environments;

/// <summary>Where a JSON text stops being JSON, in the words and at the place jq 1.8 reports it.</summary>
public static class JsonMistake
{
    public sealed record Found(string What, int Line, int Column)
    {
        public string Message => $"{What} at line {Line}, column {Column}";
    }

    private const int Deepest = 64;

    /// <summary>Null when the text is one or more sound JSON values.</summary>
    public static Found? Find(string text)
    {
        var open = new Stack<char>();
        // What has been read at this level and not yet closed by ',', ':', ']' or '}'.
        var (hasValue, valueIsText, afterComma, afterColon) = (false, false, false, false);
        var word = "";
        var (line, column) = (1, 0);
        Found At(string what) => new(what, line, column);

        // A value has been read, whether a word, a string or a whole block.
        Found? Value(bool isText)
        {
            if (hasValue && (open.Count > 0 || afterColon)) return At("Expected separator between values");
            (hasValue, valueIsText, afterComma) = (true, isText, false);
            return null;
        }

        Found? Word()
        {
            if (word.Length == 0) return null;
            var sound = word is "true" or "false" or "null"
                || double.TryParse(word, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out _);
            var first = word[0];
            var quoted = word.Contains('\'');
            word = "";
            if (sound) return Value(false);
            return At(quoted ? "Invalid string literal; expected \", but got '" : first is 't' or 'f' or 'n' ? "Invalid literal" : "Invalid numeric literal");
        }

        // A finished block is a value of the one around it.
        void Close()
        {
            open.Pop();
            (hasValue, valueIsText, afterComma) = (true, false, false);
            afterColon = open.Count > 0 && open.Peek() == '{';
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\n') (line, column) = (line + 1, 0);
            else column++;

            if (c is ' ' or '\t' or '\r' or '\n' or '{' or '}' or '[' or ']' or ':' or ',' or '"')
            {
                if (Word() is { } bad) return bad;
            }
            else { word += c; continue; }

            switch (c)
            {
                case '"':
                    var unescaped = false;
                    for (i++; ; i++)
                    {
                        if (i >= text.Length) return At("Unfinished string at EOF");
                        if (text[i] == '\n') (line, column) = (line + 1, 0);
                        else column++;
                        if (text[i] == '"') break;
                        if (text[i] == '\\' && i + 1 < text.Length) { i++; column++; }
                        else if (text[i] < ' ') unescaped = true;
                    }
                    if (unescaped) return At("Invalid string: control characters from U+0000 through U+001F must be escaped");
                    if (Value(true) is { } textBad) return textBad;
                    break;
                case '{' or '[':
                    if (hasValue && (open.Count > 0 || afterColon)) return At("Expected separator between values");
                    if (open.Count >= Deepest) return At("Exceeds depth limit for parsing");
                    open.Push(c);
                    (hasValue, afterComma, afterColon) = (false, false, false);
                    break;
                case ':':
                    if (!hasValue) return At("Expected string key before ':'");
                    if (open.Count == 0 || open.Peek() != '{' || afterColon) return At("':' not as part of an object");
                    if (!valueIsText) return At("Object keys must be strings");
                    (hasValue, afterColon) = (false, true);
                    break;
                case ',':
                    if (!hasValue) return At("Expected value before ','");
                    if (open.Count == 0) return At("',' not as part of an object or array");
                    if (open.Peek() == '{' && !afterColon) return At("Objects must consist of key:value pairs");
                    (hasValue, afterComma, afterColon) = (false, true, false);
                    break;
                case ']':
                    if (open.Count == 0 || open.Peek() != '[') return At("Unmatched ']'");
                    if (afterComma && !hasValue) return At("Expected another array element");
                    Close();
                    break;
                case '}':
                    if (open.Count == 0) return At("Unmatched '}'");
                    if (hasValue && !(open.Peek() == '{' && afterColon)) return At("Objects must consist of key:value pairs");
                    if (!hasValue && (open.Peek() != '{' || afterColon)) return At("Unmatched '}'");
                    if (!hasValue && afterComma) return At("Expected another key-value pair");
                    Close();
                    break;
            }
        }
        // The end of the text ends a word too.
        column++;
        if (text.EndsWith('\n')) column = 0;
        if (Word() is { } last) return last;
        return open.Count > 0 ? At("Unfinished JSON term at EOF") : null;
    }
}
