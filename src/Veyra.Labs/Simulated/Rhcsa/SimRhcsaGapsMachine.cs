namespace Veyra.Labs.Simulated;

/// <summary>Swap files, and what systemd last read of /etc/fstab.</summary>
public sealed partial class SimMachine
{
    private const string FstabRead = "/run/veyra/fstab-read";
    internal const string SwapMark = "SWAPSPACE2\t";

    /// <summary>systemd reads /etc/fstab at a start and at daemon-reload. Until then findmnt says it is behind.</summary>
    internal void SystemdReadFstab() => Put(FstabRead, Files.GetValueOrDefault("/etc/fstab")?.Content ?? "");

    internal bool FstabChangedSinceRead() => Files.GetValueOrDefault(FstabRead) is { } read && read.Content != Files.GetValueOrDefault("/etc/fstab")?.Content;

    internal void SwapOnSystem()
    {
        var on = ActiveSwap();
        if (!on.Contains(SystemSwap)) SaveSwap([SystemSwap, .. on]);
    }

    /// <summary>A file that mkswap has been run on.</summary>
    internal bool IsSwapFile(string path) => Files.TryGetValue(path, out var file) && file.Content.StartsWith(SwapMark, StringComparison.Ordinal);

    internal long SwapBytes(DiskSet disks, string path) => path == SystemSwap ? 2048L * DiskSet.MiB
        : Files.TryGetValue(path, out var file) && !path.StartsWith("/dev/", StringComparison.Ordinal) ? file.Size : disks.Size(disks.Short(path));
}
