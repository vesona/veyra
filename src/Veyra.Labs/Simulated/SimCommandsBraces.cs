using System.Globalization;

namespace Veyra.Labs.Simulated;

/// <summary>Brace expansion: <c>a{b,c}</c> is two words, <c>file{1..3}</c> three. The shell does it before anything else.</summary>
public sealed partial class SimCommands
{
    // Enough for any exercise, and small enough that a typed line cannot fill the memory.
    private const int MostBraceWords = 10_000;

    private static List<string> Braces(string word)
    {
        var words = new List<string>();
        // As in bash, the value of NAME={a,b} is kept as typed.
        if (Assigned(word) is not null) words.Add(word);
        else Open(word, words);
        // What did not expand, such as "find -exec rm {} ;", goes back to what was typed.
        return [.. words.Select(w => w.Replace(OpenBrace, '{').Replace(CloseBrace, '}').Replace(CommaMark, ','))];
    }

    private static void Open(string word, List<string> into)
    {
        // Run() turns this into a message; printing only some of the words would be wrong.
        if (into.Count >= MostBraceWords) throw new InvalidOperationException("Too many words from braces.");
        for (var start = word.IndexOf(OpenBrace); start >= 0; start = word.IndexOf(OpenBrace, start + 1))
        {
            var depth = 0;
            var commas = new List<int>();
            for (var end = start; end < word.Length; end++)
            {
                if (word[end] == OpenBrace) depth++;
                else if (word[end] == CommaMark && depth == 1) commas.Add(end);
                else if (word[end] == CloseBrace && --depth == 0)
                {
                    var choices = commas.Count > 0 ? Parts(word, start, commas, end) : Range(word[(start + 1)..end]);
                    if (choices is null) break;
                    foreach (var choice in choices) Open(word[..start] + choice + word[(end + 1)..], into);
                    return;
                }
            }
        }
        into.Add(word);
    }

    private static IEnumerable<string> Parts(string word, int start, List<int> commas, int end)
    {
        var from = start + 1;
        foreach (var comma in commas.Append(end))
        {
            yield return word[from..comma];
            from = comma + 1;
        }
    }

    // "1..5" or "a..e", counting down as well as up. Null when it is neither.
    private static IEnumerable<string>? Range(string inside)
    {
        var ends = inside.Split("..");
        // A third part, as in {1..9..2}, is how far each word is from the one before.
        var by = 1;
        if (ends.Length == 3 && int.TryParse(ends[2], CultureInfo.InvariantCulture, out var asked)) by = asked == 0 ? 1 : Math.Abs(Math.Max(asked, -int.MaxValue));
        else if (ends.Length != 2) return null;
        var (first, last) = (ends[0], ends[1]);
        if (int.TryParse(first, CultureInfo.InvariantCulture, out var low) && int.TryParse(last, CultureInfo.InvariantCulture, out var high))
        {
            // A leading zero, as in {01..10}, pads every number to the same width.
            var width = first.StartsWith('0') || last.StartsWith('0') ? Math.Max(first.Length, last.Length) : 0;
            return Count(low, high, by).Select(n => n.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0'));
        }
        return first is [var a] && last is [var z] && char.IsAsciiLetter(a) && char.IsAsciiLetter(z)
            ? Count(a, z, by).Select(n => ((char)n).ToString()) : null;
    }

    private static IEnumerable<int> Count(int from, int to, int by)
    {
        var step = from <= to ? by : -(long)by;
        // One more than the limit is enough for Open to refuse the line.
        var many = Math.Min(Math.Abs((long)to - from) / by + 1, MostBraceWords + 1);
        for (var i = 0; i < many; i++) yield return (int)(from + i * step);
    }
}
