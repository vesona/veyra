using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Veyra.Labs.Simulated;

/// <summary>sfdisk, which reads its partitions from a file or a pipe. Seen on Rocky Linux 10.3.</summary>
public sealed partial class SimCommands
{
    // The one-letter and long names of the types, and the codes of both kinds of table.
    private static readonly (string Type, string[] Names)[] SfdiskTypes =
    [
        ("linux", ["l", "linux", "83", "0fc63daf-8483-4772-8e79-3d69d8477de4"]), ("swap", ["s", "swap", "82", "0657fd6d-a4ab-43c4-84e5-0933c84b4f4f"]),
        ("lvm", ["v", "lvm", "8e", "e6d6d379-f507-44c2-a23c-238f2a3df928"]), ("esp", ["u", "uefi", "ef", "c12a7328-f81f-11d2-ba4b-00a0c93ec93b"]),
        ("msftdata", ["b", "c", "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7"]),
    ];

    private static string SfdiskCode(string type, bool gpt) => SfdiskTypes.First(t => t.Type == type).Names is var names && gpt ? names[^1].ToUpperInvariant() : type == "msftdata" ? "b" : names[2];

    private Result Sfdisk(List<string> args, string stdin)
    {
        var mode = "";
        var label = "dos";
        bool quiet = false, force = false, dry = false, append = false;
        var only = 0;
        var names = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var (option, value) = args[i].StartsWith("--", StringComparison.Ordinal) && args[i].IndexOf('=') is var at and > 0 ? (args[i][..at], args[i][(at + 1)..]) : (args[i], null);
            string? Next() => value ?? (i + 1 < args.Count ? args[++i] : null);
            switch (option)
            {
                case "-q" or "--quiet": quiet = true; break;
                case "-f" or "--force" or "--no-reread": force = true; break;
                case "-n" or "--no-act": dry = true; break;
                case "-a" or "--append": append = true; break;
                case "-N" or "--partno": only = int.TryParse(Next(), out var number) ? number : 0; break;
                case "-X" or "--label": label = Next() ?? ""; break;
                case "-w" or "--wipe" or "-W" or "--wipe-partitions": Next(); break;
                case "--no-tell-kernel" or "--lock": break;
                case "-l" or "--list" or "-d" or "--dump" or "--delete" or "--part-type" or "--part-label" or "--verify": mode = option.TrimStart('-')[..1] == "l" ? "list" : option is "-d" or "--dump" ? "dump" : option[2..]; break;
                case "-v" or "--version": return new Result("sfdisk from util-linux 2.40.2\n");
                case var unknown when unknown.StartsWith('-') && unknown.Length > 1:
                    return Fail($"sfdisk: {(unknown.StartsWith("--", StringComparison.Ordinal) ? $"unrecognized option '{unknown}'" : $"invalid option -- '{unknown[1]}'")}\nTry 'sfdisk --help' for more information.");
                case var word: names.Add(word); break;
            }
        }
        var disks = machine.ReadDisks();
        if (mode == "list" && names.Count == 0) return new Result(string.Join("\n", disks.All.Select(FdiskList)));
        if (names.Count == 0) return Fail("sfdisk: no disk device specified");
        if (disks.FindDisk(Full(names[0])) is not { } disk) return Fail($"sfdisk: cannot open {names[0]}: No such file or directory");
        var (path, gpt) = (DiskSet.PathOf(disk.Name), disk.Table == "gpt");
        if (mode == "list") return new Result(FdiskList(disk));
        if (mode.Length > 0 && disk.Table == "none") return Fail($"sfdisk: {path}: does not contain a recognized partition table");
        const string Altered = "\nThe partition table has been altered.\nCalling ioctl() to re-read partition table.\nSyncing disks.\n";
        var part = names.Count > 1 ? disk.Parts.FirstOrDefault(p => p.Number.ToString(CultureInfo.InvariantCulture) == names[1]) : null;
        switch (mode)
        {
            case "verify": return new Result("No errors detected.\n");
            case "dump": return new Result(SfdiskDump(disk));
            case "part-type" or "part-label":
                if (part is null) return Fail($"sfdisk: {path}: partition {names.ElementAtOrDefault(1)}: partition is unused");
                if (names.Count == 2) return new Result((mode == "part-type" ? SfdiskCode(part.Type, gpt) : part.Name) + "\n");
                if (mode == "part-label") part.Name = names[2];
                else if (SfdiskTypes.FirstOrDefault(t => t.Names.Contains(names[2].ToLowerInvariant())).Type is { } type) part.Type = type;
                else return Fail($"sfdisk: failed to parse {(gpt ? "GPT" : "MBR")} partition type '{names[2]}'");
                machine.WriteDisks(disks);
                return new Result(Altered);
            case "delete":
                if (names.Count > 1 && part is null) return Fail($"sfdisk: {path}: partition {names[1]}: failed to delete");
                List<DiskSet.Part> going = names.Count == 1 ? [.. disk.Parts] : [.. disk.Parts.Where(p => names.Skip(1).Contains(p.Number.ToString(CultureInfo.InvariantCulture)))];
                if (!force && going.Any(p => InUse(disks, disk.Name + p.Number))) return Fail(SfdiskBusy);
                foreach (var gone in going)
                {
                    disks.Leave(disk.Name + gone.Number);
                    disk.Parts.Remove(gone);
                }
                machine.WriteDisks(disks);
                return new Result(Altered);
        }
        if (stdin.Length > 0) return SfdiskRun(disk.Name, stdin, label, quiet, force, dry, append, only);
        // Typed by hand, the lines are kept until "write".
        var typed = new StringBuilder();
        Wait(">>> ", line =>
        {
            if (line.Trim() is "quit" or "abort") { EndWait(); return new Result(""); }
            if (line.Trim() is not "write") { typed.Append(line).Append('\n'); return new Result(""); }
            EndWait();
            return SfdiskRun(disk.Name, typed.ToString(), label, quiet, force, dry, append, only);
        });
        return new Result($"\nWelcome to sfdisk (util-linux 2.40.2).\nChanges will remain in memory only, until you decide to write them.\nBe careful before using the write command.\n\n{(InUse(disks, disk.Name) ? SfdiskBusy : "Checking that no-one is using this disk right now ... OK\n")}\n{FdiskList(disk)}\n"
            + "Type 'help' to get more information.\n\n");
    }

    private const string SfdiskBusy = "Checking that no-one is using this disk right now ... FAILED\n\nThis disk is currently in use - repartitioning is probably a bad idea.\n"
        + "Umount all file systems, and swapoff all swap partitions on this disk.\nUse the --no-reread flag to suppress this check.\n\nsfdisk: Use the --force flag to overrule all checks.";

    private static string SfdiskDump(DiskSet.Disk disk)
    {
        var gpt = disk.Table == "gpt";
        var text = new StringBuilder($"label: {disk.Table}\nlabel-id: {(gpt ? DiskSet.TableId(disk).ToUpperInvariant() : "0x" + DiskSet.TableId(disk))}\ndevice: {DiskSet.PathOf(disk.Name)}\nunit: sectors\n")
            .Append(gpt ? $"first-lba: 2048\nlast-lba: {DiskSet.DiskSectors - 34}\n" : "").Append("sector-size: 512\n\n");
        foreach (var p in disk.Parts.OrderBy(p => p.Number))
            text.Append($"{DiskSet.PathOf(disk.Name)}{p.Number} : start={p.Start,12}, size={p.Sectors,12}, type={SfdiskCode(p.Type, gpt)}")
                .Append(gpt ? $", uuid={DiskSet.PartUuid(disk.Name + p.Number).ToUpperInvariant()}{(p.Name.Length > 0 ? $", name=\"{p.Name}\"" : "")}\n" : "\n");
        return text.ToString();
    }

    // Reads the lines and makes the whole new table before anything is written.
    private Result SfdiskRun(string name, string script, string label, bool quiet, bool force, bool dry, bool append, int only)
    {
        var disks = machine.ReadDisks();
        var disk = disks.FindDisk(name)!;
        var path = DiskSet.PathOf(name);
        if (!force && InUse(disks, name)) return Fail(SfdiskBusy);
        var (said, wrong) = (new StringBuilder(), new StringBuilder());
        // The disk itself, then what is on it now.
        var before = FdiskList(disk).TrimEnd('\n').Split("\n\n");
        said.Append($"Checking that no-one is using this disk right now ... OK\n\n{before[0]}\n\n").Append(before.Length > 1 ? $"Old situation:\n\n{before[1]}\n\n" : "");
        Result Leave() => new(quiet ? "" : said.Append("Leaving.\n\n").ToString(), 1, wrong.ToString());

        // Everything but -a and -N begins with an empty table.
        var kept = append || only > 0;
        if (kept && disk.Table == "none") return Fail($"sfdisk: {path}: cannot modify: no partition table was found");
        var parts = kept ? disk.Parts.ToList() : [];
        var made = kept;
        var kind = kept ? disk.Table : label;
        void Table()
        {
            if (made) return;
            made = true;
            var id = DiskSet.TableId(new DiskSet.Disk { Name = name, Table = kind });
            said.Append(kind == "gpt" ? $">>> Created a new GPT disklabel (GUID: {id.ToUpperInvariant()}).\n" : $">>> Created a new DOS (MBR) disklabel with disk identifier 0x{id}.\n");
        }

        var number = 0;
        var row = 0;
        foreach (var raw in script.Split('\n'))
        {
            row++;
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (number == 0 && Regex.Match(line, @"\A([a-z-]+):\s*(.*)\z") is { Success: true } header)
            {
                said.Append(">>> Script header accepted.\n");
                if (header.Groups[1].Value != "label") continue;
                kind = header.Groups[2].Value.Trim() is "gpt" ? "gpt" : "dos";
                continue;
            }
            // A line may begin with the device it was dumped from.
            var body = Regex.Replace(line, @"\A\S+\s*:\s", "").Trim();
            if (!Regex.IsMatch(body, @"\A[,;+\d]|\A\s*(start|size|type|name|uuid|attrs|bootable)\b|=|\A-"))
            {
                wrong.Append($">>> line {row}: unsupported command\n");
                return Leave();
            }
            Table();
            number = only > 0 ? only : Enumerable.Range(1, 128).First(n => parts.All(p => p.Number != n));
            said.Append($"{path}{number}: ");
            var old = parts.FirstOrDefault(p => p.Number == number);
            if (SfdiskPart(kind, parts, old, number, body, wrong) is not { } part) return Leave();
            if (old is not null) parts.Remove(old);
            parts.Add(part);
            said.Append($"Created a new partition {number} of type '{PartitionType(part.Type, kind == "gpt")}' and of size {Binary(part.Bytes).Replace("M", " MiB").Replace("G", " GiB")}.\n");
            if (disks.Traces.ContainsKey($"{name}@{part.Start}") || disk.Parts.Any(p => p.Start == part.Start && disks.Signatures.ContainsKey(name + p.Number)))
                wrong.Append($"Partition #{number} contains a {(disks.Traces.GetValueOrDefault($"{name}@{part.Start}") ?? disks.Signatures[name + disk.Parts.First(p => p.Start == part.Start).Number]).Type} signature.\n");
            if (only > 0) break;
        }
        Table();
        said.Append($"{path}{(number == 0 ? 1 : number + 1)}: Done.\n");
        foreach (var part in disk.Parts) disks.Leave(name + part.Number);
        disks.Overwrite(name, whole: false);
        disk.Table = kind;
        disk.Parts.Clear();
        disk.Parts.AddRange(parts);
        foreach (var part in parts) disks.Find(name + part.Number);
        var now = FdiskList(disk);
        said.Append($"\nNew situation:\n{now[now.IndexOf("Disklabel", StringComparison.Ordinal)..]}");
        if (dry) return new Result(quiet ? "" : said.Append("The partition table is unchanged (--no-act).\n").ToString(), 0, wrong.ToString());
        machine.WriteDisks(disks);
        return new Result(quiet ? "" : said.Append("\nThe partition table has been altered.\nCalling ioctl() to re-read partition table.\nSyncing disks.\n").ToString(), 0, wrong.ToString());
    }

    // "start=, size=, type=" by name, or in this order without names. What is left out is the first free place, all of it, and Linux.
    private static DiskSet.Part? SfdiskPart(string table, List<DiskSet.Part> parts, DiskSet.Part? old, int number, string line, StringBuilder wrong)
    {
        string[] order = ["start", "size", "type", "bootable"];
        var given = new Dictionary<string, string>(StringComparer.Ordinal);
        var place = 0;
        foreach (var field in Regex.Split(line, @"[,;]").Select(f => f.Trim()))
        {
            if (Regex.Match(field, @"\A([a-z]+)\s*=\s*""?(.*?)""?\z", RegexOptions.IgnoreCase) is { Success: true } named) given[named.Groups[1].Value.ToLowerInvariant()] = named.Groups[2].Value;
            else if (field.Length > 0 && field != "-" && place < order.Length) given[order[place]] = field;
            place++;
        }
        DiskSet.Part? Refuse(string why)
        {
            wrong.Append(why).Append('\n');
            return null;
        }
        long? Sectors(string text) => Regex.Match(text, @"\A(\d+)\s*(?:([KMGT])(?:iB)?)?\z", RegexOptions.IgnoreCase) is { Success: true } m && long.TryParse(m.Groups[1].Value, out var count)
            ? m.Groups[2].Length == 0 ? count : count * (long)Math.Pow(1024, " KMGT".IndexOf(char.ToUpperInvariant(m.Groups[2].Value[0]))) / 512 : null;

        var refused = $"Failed to add #{number} partition: Invalid argument";
        var type = old?.Type ?? "linux";
        if (given.TryGetValue("type", out var asked) || given.TryGetValue("id", out asked))
        {
            if (SfdiskTypes.FirstOrDefault(t => t.Names.Contains(asked.ToLowerInvariant())).Type is not { } known) return Refuse(refused);
            type = known;
        }
        if (table == "dos" && number > 4) return Refuse($"Failed to add #{number} partition: Numerical result out of range");
        var others = parts.Where(p => p != old).OrderBy(p => p.Start).ToList();
        var limit = table == "gpt" ? DiskSet.DiskSectors - 34 : DiskSet.DiskSectors - 1;
        var start = old?.Start ?? 2048;
        if (given.TryGetValue("start", out var first))
        {
            if (Sectors(first.TrimStart('+')) is not { } at) return Refuse(refused);
            start = first.StartsWith('+') ? start + at : at;
        }
        else if (old is null)
            foreach (var other in others)
                if (start + 2047 >= other.Start && start <= other.End) start = (other.End + 2048) / 2048 * 2048;
        if (others.FirstOrDefault(p => p.Start <= start && start <= p.End) is not null) return Refuse($"Sector {start} already used.\n{refused}");
        var end = others.Where(p => p.Start > start).Select(p => p.Start - 1).DefaultIfEmpty(limit).Min();
        end = (end + 1) / 2048 * 2048 - 1;
        if (given.TryGetValue("size", out var size) && size != "+")
        {
            var more = size.StartsWith('+') && old is not null;
            if (Sectors(size.TrimStart('+')) is not { } count || count == 0) return Refuse(refused);
            var last = start + count + (more ? old!.Sectors : 0) - 1;
            if (last > end && others.Any(p => p.Start > start)) return Refuse(refused);
            end = Math.Min(last, end);
        }
        else if (old is not null && !given.ContainsKey("size")) end = old.End;
        if (start > limit || end <= start) return Refuse($"The last usable GPT sector is {limit}, but {start + 2047} is requested.\n{refused}");
        return new() { Number = number, Start = start, Sectors = end - start + 1, Type = type, Name = given.GetValueOrDefault("name", old?.Name ?? "") };
    }
}
