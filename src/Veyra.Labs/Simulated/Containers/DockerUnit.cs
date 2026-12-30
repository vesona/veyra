namespace Veyra.Labs.Simulated;

/// <summary>Docker as a service of the server: what systemctl says about it, and what a restart does to the containers.</summary>
public sealed partial class SimCommands
{
    private const string DockerDisabled = DockerFolder + "disabled";

    private bool DockerIsDown => machine.Files.ContainsKey(DockerDown);
    private bool DockerIsDisabled => machine.Files.ContainsKey(DockerDisabled);

    /// <summary>Whether this server's exercise has anything to do with containers.</summary>
    private bool UsesDocker => machine.Inside is null && machine.Files.Keys.Any(f => f.StartsWith(DockerFolder, StringComparison.Ordinal));

    private Result? DockerUnit(string verb, string given, List<string> flags, string user)
    {
        if (given is not ("docker" or "docker.service") || !UsesDocker) return null;
        if (verb is "start" or "stop" or "restart" or "enable" or "disable" && user != "root") return Fail($"Failed to {verb} docker.service: Interactive authentication required.");
        switch (verb)
        {
            case "start": if (DockerIsDown) StartDocker(); return new Result("");
            case "restart": if (!DockerIsDown) StopDocker(); StartDocker(); return new Result("");
            case "stop":
                if (!DockerIsDown) StopDocker();
                return new Result("", 0, "Stopping 'docker.service', but its triggering units are still active:\ndocker.socket\n");
            case "enable":
                machine.Files.Remove(DockerDisabled);
                if (flags.Contains("--now") && DockerIsDown) StartDocker();
                return new Result("");
            case "disable":
                machine.Put(DockerDisabled, "");
                if (flags.Contains("--now") && !DockerIsDown) StopDocker();
                return new Result("");
            case "is-active": return DockerIsDown ? new Result("inactive\n", 3) : new Result("active\n");
            case "is-enabled": return DockerIsDisabled ? new Result("disabled\n", 1) : new Result("enabled\n");
            case "status":
                return new Result($"{(DockerIsDown ? "○" : "●")} docker.service - Docker Application Container Engine\n     Loaded: loaded (/usr/lib/systemd/system/docker.service; {(DockerIsDisabled ? "disabled" : "enabled")}; preset: enabled)\n"
                    + (DockerIsDown ? "     Active: inactive (dead)\nTriggeredBy: ● docker.socket\n" : "     Active: active (running)\nTriggeredBy: ● docker.socket\n" + MainProcessNumber(1042, "dockerd")), DockerIsDown ? 3 : 0);
            default: return null;
        }
    }
}
