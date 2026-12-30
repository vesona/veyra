namespace Veyra.Labs.Simulated;

internal sealed partial class SimHub(SimMachine machine, string root)
{
    private readonly SimMachine _machine = machine; private readonly string _root = root;
    public const string Host = "git.veyra.internal", Folder = "/srv/git";
    public static SimHub? At(SimMachine machine, string root) => machine.Files.ContainsKey(root + "/hub/settings") ? new(machine, root) : null;
    public string? Refusal(string target, string? old, string? now, bool forward) => null;
    public string Pushed(string target, string? old, string? now, string user) => "";
}
