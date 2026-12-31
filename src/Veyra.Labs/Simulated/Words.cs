using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>For the app's own messages in a terminal, which would otherwise break in the middle of a word.</summary>
internal static class Words
{
    /// <summary>
    /// Breaks one line at spaces so that each part fits in the columns. Color codes take no room. Parts after the first
    /// start at the indent. A word longer than a whole line is left to the terminal.
    /// </summary>
    public static string Wrap(string line, int columns, int indent = 0)
    {
        if (indent >= columns / 2) indent = 0;
        var text = new StringBuilder();
        var used = 0;
        var words = line.Split(' ');
        for (var i = 0; i < words.Length; i++)
        {
            var width = Width(words[i]);
            if (i > 0)
            {
                if (width > 0 && used + 1 + width > columns)
                {
                    text.Append('\n').Append(' ', indent);
                    used = indent;
                }
                else
                {
                    text.Append(' ');
                    used++;
                }
            }
            text.Append(words[i]);
            used += width;
        }
        return text.ToString();
    }

    // The length as it is seen: an escape sequence runs from ESC to its first letter.
    private static int Width(string word)
    {
        var width = 0;
        for (var i = 0; i < word.Length; i++)
        {
            if (word[i] != '\x1b') { width++; continue; }
            while (i + 1 < word.Length && !char.IsAsciiLetter(word[i])) i++;
        }
        return width;
    }
}
