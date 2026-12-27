using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>Comparing and joining texts line by line, printed as git prints it.</summary>
internal static class SimGitDiff
{
    /// <summary>Lines [OldFrom, OldTo) of the old text were replaced by [NewFrom, NewTo) of the new one.</summary>
    public readonly record struct Change(int OldFrom, int OldTo, int NewFrom, int NewTo);

    /// <summary>A text as lines that keep their line end, so a missing one at the end counts as a difference.</summary>
    public static List<string> Lines(string text)
    {
        var lines = new List<string>();
        for (var at = 0; at < text.Length;)
        {
            var end = text.IndexOf('\n', at);
            var next = end < 0 ? text.Length : end + 1;
            lines.Add(text[at..next]);
            at = next;
        }
        return lines;
    }

    public static List<Change> Changes(List<string> old, List<string> now)
    {
        // Past this size the table would be too large, and the whole file counts as replaced.
        if ((long)old.Count * now.Count > 4_000_000) return [new Change(0, old.Count, 0, now.Count)];
        var common = new int[old.Count + 1, now.Count + 1];
        for (var i = old.Count - 1; i >= 0; i--)
            for (var j = now.Count - 1; j >= 0; j--)
                common[i, j] = old[i] == now[j] ? common[i + 1, j + 1] + 1 : Math.Max(common[i + 1, j], common[i, j + 1]);
        var changes = new List<Change>();
        int a = 0, b = 0;
        while (a < old.Count || b < now.Count)
        {
            if (a < old.Count && b < now.Count && old[a] == now[b]) { a++; b++; continue; }
            int fromA = a, fromB = b;
            while ((a < old.Count || b < now.Count) && !(a < old.Count && b < now.Count && old[a] == now[b]))
                if (b >= now.Count || (a < old.Count && common[a + 1, b] >= common[a, b + 1])) a++;
                else b++;
            changes.Add(new Change(fromA, a, fromB, b));
        }
        return changes;
    }

    /// <summary>The "@@" blocks of a unified diff, with three lines around each change.</summary>
    public static string Hunks(string oldText, string newText)
    {
        var (old, now) = (Lines(oldText), Lines(newText));
        var changes = Changes(old, now);
        var text = new StringBuilder();
        for (var first = 0; first < changes.Count;)
        {
            var last = first;
            while (last + 1 < changes.Count && changes[last + 1].OldFrom - changes[last].OldTo <= 6) last++;
            var oldFrom = Math.Max(0, changes[first].OldFrom - 3);
            var oldTo = Math.Min(old.Count, changes[last].OldTo + 3);
            var newFrom = changes[first].NewFrom - (changes[first].OldFrom - oldFrom);
            var newTo = changes[last].NewTo + (oldTo - changes[last].OldTo);
            text.Append("@@ -").Append(Span(oldFrom, oldTo)).Append(" +").Append(Span(newFrom, newTo)).Append(" @@");
            // Git names the nearest line above that starts a section.
            for (var i = oldFrom - 1; i >= 0; i--)
                if (old[i].Length > 0 && (char.IsAsciiLetter(old[i][0]) || old[i][0] is '_' or '$'))
                {
                    text.Append(' ').Append(old[i].TrimEnd());
                    break;
                }
            text.Append('\n');
            var at = oldFrom;
            for (var c = first; c <= last; c++)
            {
                for (; at < changes[c].OldFrom; at++) Line(' ', old[at]);
                for (; at < changes[c].OldTo; at++) Line('-', old[at]);
                for (var j = changes[c].NewFrom; j < changes[c].NewTo; j++) Line('+', now[j]);
            }
            for (; at < oldTo; at++) Line(' ', old[at]);
            first = last + 1;
        }
        return text.ToString();

        static string Span(int from, int to) => to - from == 1 ? $"{from + 1}" : $"{(to == from ? from : from + 1)},{to - from}";

        void Line(char mark, string line)
        {
            text.Append(mark).Append(line);
            if (!line.EndsWith('\n')) text.Append("\n\\ No newline at end of file\n");
        }
    }

    /// <summary>
    /// What two sides did to the same text, put together. Where they changed the same or touching lines
    /// differently, both are kept between markers for a person to choose.
    /// </summary>
    public static (string Text, bool Conflict) Merge(string baseText, string oursText, string theirsText, string oursName, string theirsName)
    {
        var (common, ours, theirs) = (Lines(baseText), Lines(oursText), Lines(theirsText));
        var mine = Changes(common, ours);
        var other = Changes(common, theirs);
        var result = new StringBuilder();
        var conflict = false;
        int at = 0, m = 0, o = 0;
        while (m < mine.Count || o < other.Count)
        {
            var from = Math.Min(m < mine.Count ? mine[m].OldFrom : int.MaxValue, o < other.Count ? other[o].OldFrom : int.MaxValue);
            var to = from;
            int firstMine = m, firstOther = o;
            // Gather every change from either side that reaches into the same stretch.
            while (true)
                if (m < mine.Count && mine[m].OldFrom <= to) to = Math.Max(to, mine[m++].OldTo);
                else if (o < other.Count && other[o].OldFrom <= to) to = Math.Max(to, other[o++].OldTo);
                else break;
            for (; at < from; at++) result.Append(common[at]);
            var a = Side(ours, mine, firstMine, m, from, to);
            var b = Side(theirs, other, firstOther, o, from, to);
            if (m == firstMine) result.AppendJoin("", b);
            else if (o == firstOther || a.SequenceEqual(b)) result.AppendJoin("", a);
            else
            {
                conflict = true;
                var head = 0;
                while (head < a.Count && head < b.Count && a[head] == b[head]) head++;
                var tail = 0;
                while (tail < a.Count - head && tail < b.Count - head && a[^(tail + 1)] == b[^(tail + 1)]) tail++;
                result.AppendJoin("", a.Take(head));
                result.Append("<<<<<<< ").Append(oursName).Append('\n');
                Block(a.GetRange(head, a.Count - head - tail));
                result.Append("=======\n");
                Block(b.GetRange(head, b.Count - head - tail));
                result.Append(">>>>>>> ").Append(theirsName).Append('\n');
                result.AppendJoin("", a.Skip(a.Count - tail));
            }
            at = to;
        }
        for (; at < common.Count; at++) result.Append(common[at]);
        return (result.ToString(), conflict);

        void Block(List<string> lines)
        {
            foreach (var line in lines) result.Append(line.EndsWith('\n') ? line : line + "\n");
        }

        // One side's lines for the stretch [from, to) of the common text.
        List<string> Side(List<string> side, List<Change> changes, int first, int end, int from, int to)
        {
            if (first == end) return common.GetRange(from, to - from);
            var start = changes[first].NewFrom - (changes[first].OldFrom - from);
            var stop = changes[end - 1].NewTo + (to - changes[end - 1].OldTo);
            return side.GetRange(start, stop - start);
        }
    }

    /// <summary>The view of a file that still has both sides of a merge to answer for: one column for each.</summary>
    public static string Combined(string oursText, string theirsText, string resultText)
    {
        var (ours, theirs, result) = (Lines(oursText), Lines(theirsText), Lines(resultText));
        var mine = Changes(ours, result);
        var other = Changes(theirs, result);
        var text = new StringBuilder();
        text.Append($"@@@ -1,{ours.Count} -1,{theirs.Count} +1,{result.Count} @@@\n");
        for (var i = 0; i <= result.Count; i++)
        {
            foreach (var change in mine.Where(c => c.NewFrom == i))
                foreach (var line in ours.GetRange(change.OldFrom, change.OldTo - change.OldFrom)) text.Append("- ").Append(line.TrimEnd('\n')).Append('\n');
            foreach (var change in other.Where(c => c.NewFrom == i))
                foreach (var line in theirs.GetRange(change.OldFrom, change.OldTo - change.OldFrom)) text.Append(" -").Append(line.TrimEnd('\n')).Append('\n');
            if (i == result.Count) break;
            text.Append(mine.Any(c => i >= c.NewFrom && i < c.NewTo) ? '+' : ' ')
                .Append(other.Any(c => i >= c.NewFrom && i < c.NewTo) ? '+' : ' ')
                .Append(result[i].TrimEnd('\n')).Append('\n');
        }
        return text.ToString();
    }
}
