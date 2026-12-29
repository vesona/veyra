namespace Veyra.Labs.Simulated;

/// <summary>
/// The order in which ls and * list names on a server set to en_US.UTF-8, as Rocky Linux is: letters without regard to
/// case, "." and "_" passed over, and only between names that are then alike small letters first.
/// </summary>
internal sealed class SimNameOrder : IComparer<string>
{
    public static readonly SimNameOrder Instance = new();

    public int Compare(string? x, string? y)
    {
        if (x is null || y is null) return string.CompareOrdinal(x, y);
        var letters = Letters(x, y, static (a, b) => char.ToLowerInvariant(a).CompareTo(char.ToLowerInvariant(b)));
        if (letters != 0) return letters;
        var small = Letters(x, y, static (a, b) => char.IsUpper(a).CompareTo(char.IsUpper(b)));
        if (small != 0) return small;
        // Alike up to here: a sign comes before a letter, and signs keep their own order.
        for (var i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            if (x[i] == y[i]) continue;
            var (first, second) = (char.IsLetterOrDigit(x[i]), char.IsLetterOrDigit(y[i]));
            return first != second ? first.CompareTo(second) : x[i].CompareTo(y[i]);
        }
        return x.Length.CompareTo(y.Length);
    }

    // The letters and digits of both names, one by one. A name that runs out first comes first.
    private static int Letters(string x, string y, Comparison<char> compare)
    {
        int i = 0, j = 0;
        while (true)
        {
            while (i < x.Length && !char.IsLetterOrDigit(x[i])) i++;
            while (j < y.Length && !char.IsLetterOrDigit(y[j])) j++;
            if (i == x.Length || j == y.Length) return (i < x.Length).CompareTo(j < y.Length);
            var order = compare(x[i++], y[j++]);
            if (order != 0) return order;
        }
    }
}
