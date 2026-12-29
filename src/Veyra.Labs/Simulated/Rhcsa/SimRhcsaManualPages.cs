using System.IO.Compression;
using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>
/// The manual pages, help texts and /usr/share/doc files of the practice server, taken from a real Rocky Linux 10.
/// They are built by tools/rhcsa-manuals into one compressed file, which is read once, when first asked for.
/// Their licenses are those of the programs they describe: see THIRD-PARTY-NOTICES.md of the app.
/// </summary>
internal static class RhcsaManualPages
{
    /// <summary>One line of "man -k": a name, its section, the page it opens, its one-line summary and the package it comes with.</summary>
    internal sealed record Name(string Word, string Section, string Page, string Summary, string Package);

    private const char EntryMark = '\x1e';

    private static readonly Lazy<Dictionary<string, string>> Entries = new(Load);

    private static readonly Lazy<List<Name>> Index = new(() => Lines(Entry("whatis") ?? "")
        .Select(l => l.Split('\t'))
        .Where(f => f.Length == 5)
        .Select(f => new Name(f[0], f[1], f[2], f[3], f[4]))
        .ToList());

    internal static IReadOnlyList<Name> Names => Index.Value;

    /// <summary>"man/semanage-fcontext.8", "help/useradd", "builtin/umask" or "doc/chrony/README". Null when not carried.</summary>
    internal static string? Entry(string key) => Entries.Value.GetValueOrDefault(key);

    internal static IEnumerable<KeyValuePair<string, string>> Documents() =>
        Entries.Value.Where(e => e.Key.StartsWith("doc/", StringComparison.Ordinal));

    private static IEnumerable<string> Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static Dictionary<string, string> Load()
    {
        using var packed = typeof(RhcsaManualPages).Assembly.GetManifestResourceStream("rhcsa-manuals.br")
            ?? throw new InvalidDataException("The manual pages are missing from the program.");
        using var unpacked = new BrotliStream(packed, CompressionMode.Decompress);
        using var reader = new StreamReader(unpacked, Encoding.UTF8);
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in reader.ReadToEnd().Split(EntryMark, StringSplitOptions.RemoveEmptyEntries))
        {
            var end = entry.IndexOf('\n');
            if (end > 0) entries[entry[..end]] = entry[(end + 1)..];
        }
        return entries;
    }
}
