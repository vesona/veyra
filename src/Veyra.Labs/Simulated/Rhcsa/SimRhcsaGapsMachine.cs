using System.Globalization;

namespace Veyra.Labs.Simulated;

/// <summary>Swap files, and what systemd last read of /etc/fstab.</summary>
public sealed partial class SimMachine
{
    private const string FstabRead = "/run/veyra/fstab-read";
    internal const string SwapMark = "SWAPSPACE2\t";

    /// <summary>systemd reads /etc/fstab at a start and at daemon-reload. Until then findmnt says it is behind.</summary>
    internal void SystemdReadFstab()
    {
        Put(FstabRead, Files.GetValueOrDefault("/etc/fstab")?.Content ?? "");
        MakeMountUnits();
    }

    internal bool FstabChangedSinceRead() => Files.GetValueOrDefault(FstabRead) is { } read && read.Content != Files.GetValueOrDefault("/etc/fstab")?.Content;

    internal void SwapOnSystem()
    {
        var on = ActiveSwap();
        if (!on.Contains(SystemSwap)) SaveSwap([SystemSwap, .. on]);
    }

    private const string SwapPriorities = "/run/veyra/swap-priorities";

    private void SetSwapPriority(string path, int? priority)
    {
        var others = TextLines(SwapPriorities).Where(l => l.Split('\t')[0] != path);
        Put(SwapPriorities, string.Concat((priority is { } set ? others.Append($"{path}\t{set}") : others).Select(l => l + "\n")));
    }

    /// <summary>The swap in use with its priority: the one it was given, or the next number below zero.</summary>
    internal List<(string Path, int Priority)> SwapInUse()
    {
        var given = TextLines(SwapPriorities).Select(l => l.Split('\t')).Where(l => l.Length == 2).ToDictionary(l => l[0], l => int.Parse(l[1], CultureInfo.InvariantCulture));
        var next = -2;
        return [.. ActiveSwap().Select(path => (path, given.TryGetValue(path, out var set) ? set : next--))];
    }

    /// <summary>A file that mkswap has been run on.</summary>
    internal bool IsSwapFile(string path) => Files.TryGetValue(path, out var file) && file.Content.StartsWith(SwapMark, StringComparison.Ordinal);

    internal long SwapBytes(DiskSet disks, string path) => path == SystemSwap ? 2048L * DiskSet.MiB
        : Files.TryGetValue(path, out var file) && !path.StartsWith("/dev/", StringComparison.Ordinal) ? file.Size : SwapAreaBytes(disks, disks.Short(path));

    // Swap space has the size it was made with. When its volume grows, it needs mkswap again.
    private static long SwapAreaBytes(DiskSet disks, string device)
    {
        var made = (disks.Signatures.GetValueOrDefault(device)?.SizeMiB ?? 0) * DiskSet.MiB;
        return made > 0 && made + DiskSet.MiB <= disks.Size(device) ? made : disks.Size(device);
    }
}
