using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>A server with Docker, and the notice board's code in the learner's home folder.</summary>
public sealed partial class SimMachine
{
    /// <summary>Docker as its own packages set it up, with the learner allowed to use it.</summary>
    public void InstallDocker()
    {
        if (Files.ContainsKey("/var/lib/docker/volumes")) return;
        PutFolder("/var/lib/docker", "710");
        PutFolder("/var/lib/docker/volumes", "701");
        var shell = new SimCommands(this) { Interactive = false };
        shell.Run("groupadd --system docker", "root");
        shell.Run($"usermod -aG docker {Learner}", "root");
    }

    private void PutFolder(string path, string mode)
    {
        Put(path + "/.keep", "");
        Files.Remove(path + "/.keep");
        Files[path].Mode = Octal(mode);
    }

    private void ApplyBoard(StepSpec step)
    {
        InstallDocker();
        var database = step.Args["with"] != "file";
        PutInHome("board/app.py", database ? NoticeBoard.DatabaseApp : NoticeBoard.FileApp);
        PutInHome("board/requirements.txt", database ? NoticeBoard.DatabaseRequirements : NoticeBoard.FileRequirements);
        if (!database)
        {
            PutInHome("board/office.env", BoardLab.OfficeEnv);
            return;
        }
        PutInHome("board/Dockerfile", BoardLab.Dockerfile);
        PutInHome("board/" + BoardLab.PasswordFile, BoardLab.Password + "\n");
        if (step.Args["with"] != "running") return;
        PutFolder(BoardLab.Backups, "755");
        (Files[BoardLab.Backups].Owner, Files[BoardLab.Backups].Group) = (Learner, Learner);
        PutInHome("board/compose.yaml", BoardLab.Compose(step.Args["port"]));
        var shell = new SimCommands(this) { Interactive = false };
        shell.Run($"cd /home/{Learner}/board && docker compose up -d");
        foreach (var notice in BoardLab.Notices) shell.Run($"curl -s --data-urlencode 'text={notice}' http://127.0.0.1:{step.Args["port"]}/notices");
    }
}
