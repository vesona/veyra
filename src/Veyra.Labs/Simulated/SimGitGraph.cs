using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>
/// The lines and stars of "git log --graph". Each line of history has a lane of two characters. It was written from what
/// real Git prints, and draws the same for merges of two branches. Where many lines cross, details can differ.
/// </summary>
internal static class SimGitGraph
{
    /// <summary>A line on its way from one lane to another.</summary>
    private sealed record Way(int From, int To);

    /// <param name="known">All commits a line may lead to, also those further down than what is shown.</param>
    /// <param name="spaced">Whether an empty row stands between two entries.</param>
    public static string Draw(List<GitCommit> commits, HashSet<string> known, Func<GitCommit, string> text, bool spaced)
    {
        var output = new StringBuilder();
        // Which commit each lane leads to.
        var lanes = new List<string>();
        // Lanes that a line reached with a slant in the row before: if it goes on to the left, the slant does too.
        var slanted = new HashSet<int>();
        for (var i = 0; i < commits.Count; i++)
        {
            var commit = commits[i];
            var parents = commit.Parents.Where(known.Contains).Take(2).ToList();
            var at = lanes.IndexOf(commit.Id);
            if (at < 0) { at = lanes.Count; lanes.Add(commit.Id); }
            var (rows, next) = After(lanes, at, parents);
            var star = string.Concat(lanes.Select((id, lane) => lane == at ? "* " : slanted.Contains(lane) && next.IndexOf(id) < lane ? "/ " : "| "));
            // A merge takes a lane more than there are lines.
            var wide = Math.Max(2 * (lanes.Count + (parents.Count == 2 && lanes.ElementAtOrDefault(at + 1) != parents[1] ? 1 : 0)), rows.Select(r => r.Length).DefaultIfEmpty(0).Max());
            slanted = rows.Count == 0 ? [] : [.. Enumerable.Range(0, next.Count).Where(lane => 2 * lane + 1 < rows[^1].Length && rows[^1][2 * lane + 1] == '/')];
            var rest = string.Concat(next.Select(_ => "| "));
            var lines = text(commit).TrimEnd('\n').Split('\n');
            output.Append(star.PadRight(wide)).Append(lines[0]).Append('\n');
            // Text of several lines stands beside what comes next, for as long as there is any of it.
            for (var j = 0; j < Math.Max(rows.Count, lines.Length - 1); j++)
                output.Append((j < rows.Count ? rows[j] : rest).PadRight(wide)).Append(j + 1 < lines.Length ? lines[j + 1] : "").Append('\n');
            if (spaced && i + 1 < commits.Count) output.Append(rest.PadRight(wide)).Append('\n');
            lanes = next;
        }
        return output.ToString();
    }

    // The rows between one commit and the next, and the lanes after them.
    private static (List<string> Rows, List<string> Lanes) After(List<string> lanes, int at, List<string> parents)
    {
        var next = new List<string>();
        int Lane(string id)
        {
            if (next.IndexOf(id) is >= 0 and var there) return there;
            next.Add(id);
            return next.Count - 1;
        }
        var rows = new List<string>();
        var ways = new List<Way>();
        if (parents.Count < 2)
        {
            for (var i = 0; i < lanes.Count; i++)
                if (i != at) ways.Add(new(i, Lane(lanes[i])));
                else if (parents.Count == 1) ways.Add(new(i, Lane(parents[0])));
            return (Slide(rows, ways), next);
        }

        // A merge opens to two sides. Its first parent may already have a lane to the left: then the line goes there at once.
        var before = lanes.GetRange(0, at);
        foreach (var id in before) Lane(id);
        var left = before.IndexOf(parents[0]);
        var row = new StringBuilder();
        if (left >= 0)
        {
            // Too far for one row, it is a flat line, and the end of it slides down in the row after.
            for (var i = 0; i < at; i++) row.Append('|').Append(i == at - 1 ? '/' : i > left ? '_' : ' ');
            row.Append("| ");
            ways.AddRange(Enumerable.Range(0, at).Select(i => new Way(i, i)));
            if (left < at - 1) ways.Add(new(left + 1, left));
            ways.Add(new(at, Lane(parents[1])));
            for (var i = at + 1; i < lanes.Count; i++) { row.Append("| "); ways.Add(new(i, Lane(lanes[i]))); }
            rows.Add(row.ToString());
            return (Slide(rows, ways), next);
        }
        for (var i = 0; i < at; i++) { row.Append("| "); ways.Add(new(i, i)); }
        ways.Add(new(at, Lane(parents[0])));
        row.Append("|\\");
        var joins = at + 1 < lanes.Count && lanes[at + 1] == parents[1];
        var second = Lane(parents[1]);
        if (!joins) ways.Add(new(at + 1, second));
        row.Append(joins ? "" : " ");
        for (var i = at + 1; i < lanes.Count; i++)
        {
            // Lines to the right make room, unless the second parent is the one next to it.
            row.Append(joins ? "| " : "\\ ");
            ways.Add(new(joins ? i : i + 1, Lane(lanes[i])));
        }
        rows.Add(row.ToString());
        return (Slide(rows, ways), next);
    }

    // Moves every line to its lane, one lane to the left in each row.
    private static List<string> Slide(List<string> rows, List<Way> ways)
    {
        while (ways.Exists(w => w.To < w.From))
        {
            var row = new char[2 * (ways.Max(w => w.From) + 1)];
            Array.Fill(row, ' ');
            var moved = new List<Way>();
            var flat = false;
            foreach (var way in ways)
            {
                if (way.To == way.From) { row[2 * way.From] = '|'; moved.Add(way); continue; }
                row[2 * way.From - 1] = '/';
                var step = way.From - 1;
                // The first line with far to go crosses the others in one flat stretch.
                if (!flat && way.From - way.To > 2)
                {
                    for (var lane = way.To + 1; lane < way.From - 1; lane++) row[2 * lane + 1] = '_';
                    step = way.To + 1;
                }
                flat = true;
                moved.Add(way with { From = step });
            }
            rows.Add(new string(row));
            ways = [.. moved.Distinct()];
        }
        return rows;
    }
}
