using System.Text;

namespace Veyra.Labs.Simulated;

// "nfsstat" and "automount -m", which only report what is already set up.
public sealed partial class SimCommands
{
    private Result NfsStatistics(List<string> args)
    {
        if (args.Count == 0)
            return new Result("Client rpc stats:\ncalls      retrans    authrefrsh\n0          0          0\n");
        if (args is not ["-m" or "--mounts"]) return Fail("The practice server has nfsstat and nfsstat -m.");
        var text = new StringBuilder();
        foreach (var (target, source, _, options) in machine.NetworkMounts())
        {
            var server = machine.Lookup(source.Split(':')[0])?.Address ?? source.Split(':')[0];
            var access = options.Split(',').Contains("ro") ? "ro" : "rw";
            var client = machine.SourceTo(server) ?? "";
            text.Append($"{target} from {source}\n Flags:\t{access},relatime,vers=4.2,rsize=1048576,wsize=1048576,namlen=255,hard,proto=tcp,timeo=600,retrans=2,sec=sys,clientaddr={client},local_lock=none,addr={server}\n\n");
        }

        return new Result(text.ToString());
    }

    private Result DumpMaps()
    {
        var text = new StringBuilder("autofs dump map information\n===========================\n\nglobal options: none configured\n\n");
        foreach (var (folder, map) in machine.AutofsPoints())
        {
            text.Append($"Mount point: {folder}\n\nsource(s):\n\n  instance type(s): files\n  map: {map}\n\n");
            foreach (var words in (machine.Files.GetValueOrDefault(map)?.Content ?? "").Split('\n')
                .Select(l => l.Split('#')[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Where(w => w.Length > 1))
                text.Append($"  {words[0]} | {string.Join(' ', words.Skip(1))}\n");
            text.Append('\n');
        }

        return new Result(text.ToString());
    }
}
