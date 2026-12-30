using System.Text.RegularExpressions;
using Veyra.Labs.Simulated;

namespace Veyra.Labs.Environments;

/// <summary>
/// Projects around the notice board: packing it into an image, bringing it up with its database, and backing that up.
/// Simulated only, because a real run would need Docker and the images on the VM.
/// </summary>
public static class BoardLab
{
    public const string Folder = "/home/" + SimMachine.Learner + "/board", Backups = "/var/backups/board";
    /// <summary>Belongs to another program and has no business in the image.</summary>
    public const string AdminKey = "k7-TIN-ORCHARD";
    public const string OfficeEnv = "# For the office door system, not for the notice board.\nADMIN_KEY=" + AdminKey + "\n";
    public const string Password = "river-stone-42";
    public const string PasswordFile = "db-password.txt";

    public const string Dockerfile = "FROM python:3.13-slim\nWORKDIR /app\nCOPY requirements.txt .\nRUN pip install --no-cache-dir -r requirements.txt\nCOPY app.py .\nRUN useradd --system --no-create-home board\nUSER board\nEXPOSE 8000\nCMD [\"python\", \"app.py\"]\n";

    public static string Compose(string port) => $"""
        services:
          db:
            image: postgres:18
            restart: unless-stopped
            environment:
              POSTGRES_USER: board
              POSTGRES_DB: board
              POSTGRES_PASSWORD_FILE: /run/secrets/db-password
            volumes:
              - db-data:/var/lib/postgresql
            secrets:
              - db-password
            healthcheck:
              test: ["CMD-SHELL", "pg_isready -h localhost -U board"]
              interval: 5s
              retries: 10

          web:
            build: .
            restart: unless-stopped
            ports:
              - "{port}:8000"
            environment:
              DB_HOST: db
              DB_PASSWORD_FILE: /run/secrets/db-password
            secrets:
              - db-password
            depends_on:
              db:
                condition: service_healthy

        volumes:
          db-data:

        secrets:
          db-password:
            file: ./{PasswordFile}

        """;

    public static readonly string[] Notices = ["Fire drill on Thursday at 10:00", "The lift is out of order, use the stairs", "Lost: one blue umbrella, ask at the front desk"];
}

public static partial class OperationCatalog
{
    /// <summary>"with" says how much is there: "file" and "database" are the code only, "running" is the whole board with notices.</summary>
    public const string InstallBoard = "install_notice_board";

    private static bool ValidateBoard(StepSpec step)
    {
        if (step.Op != InstallBoard) return false;
        Arg(step, "with", BoardPattern());
        Arg(step, "port", SitePort());
        return true;
    }

    [GeneratedRegex(@"\A(file|database|running)\z")] private static partial Regex BoardPattern();
}

public static partial class CheckCatalog
{
    // The checks run on a copy of the server, so they may take the board down and wreck its database.
    private static CheckProbe? BoardProbe(ConditionSpec check)
    {
        if (!check.Type.StartsWith("board_", StringComparison.Ordinal)) return null;
        var port = check.Args.GetValueOrDefault("port", "");
        if (!Port().IsMatch(port)) throw new InvalidDataException($"{check.Type} needs a valid port.");
        var page = $"curl -s --max-time 5 http://127.0.0.1:{port}/";
        string Pin(string text) => $"curl -s --max-time 5 -o /dev/null -d 'text={text}' http://127.0.0.1:{port}/notices";
        // As the learner, in the learner's folder. What it prints is not looked at.
        static string Here(string command) => $"sudo -u {SimMachine.Learner} sh -c 'cd {BoardLab.Folder} && {command}' >/dev/null 2>&1";
        const string Newest = "$(ls -t " + BoardLab.Backups + "/* | head -n 1)";
        const string Count = "ls " + BoardLab.Backups + " 2>/dev/null | wc -l";
        static bool Said(string output, params string[] all) => all.All(output.Contains);
        return check.Type switch
        {
            "board_answers" => new(page, o => o.Contains("<h1>Notice board</h1>", StringComparison.Ordinal)),

            // ---- one container ----
            // Pinned up, then the container is replaced by the learner's own script.
            "board_keeps_when_replaced" => new($"{Pin("Kept+by+the+check")}; docker inspect -f 'was {{{{.Id}}}}' board; {Here("bash ./start.sh")} && echo started; docker inspect -f 'is {{{{.Id}}}}' board; {page}", o =>
                Said(o, "started", "<li>Kept by the check</li>") && ContainerId().Matches(o) is { Count: 2 } ids && ids[0].Groups[1].Value != ids[1].Groups[1].Value),
            "board_image_built" => new($"docker inspect -f '{{{{.Config.Image}}}}' board; {Here("docker build -t board-check .")} && echo built", o => Said(o, "board:1.0", "built")),
            "board_not_root" => new("docker exec board id -u", o => int.TryParse(o.Trim(), out var id) && id != 0),
            "board_back_after_restart" => new($"docker ps -q | wc -l; systemctl restart docker; {page}", o => o.Contains("<h1>Notice board</h1>", StringComparison.Ordinal)),
            "board_no_secret" => new($"docker save board:1.0 | grep -c '{BoardLab.AdminKey}'; docker image inspect board:1.0 >/dev/null 2>&1 && echo there", o => Said(o, "there") && o.TrimStart().StartsWith('0')),
            "board_healthy" => new("docker inspect -f '{{.State.Health.Status}} {{json .Config.Healthcheck.Test}}' board", o =>
                o.StartsWith("healthy", StringComparison.Ordinal) && (o.Contains("8000", StringComparison.Ordinal) || o.Contains("PORT", StringComparison.Ordinal))),

            // ---- with its database ----
            "board_up_from_nothing" => new($"{Here("docker compose down -v")}; {Here("docker compose up -d")} && echo up; {Pin("From+nothing")}; {page}", o => Said(o, "up\n", "<li>From nothing</li>")),
            "board_keeps_when_recreated" => new($"{Pin("Kept+by+the+check")}; {Here("docker compose down")} && echo down; {Here("docker compose up -d")}; {page}", o => Said(o, "down\n", "<li>Kept by the check</li>")),
            // The page comes from PostgreSQL, and no other computer can reach that.
            "board_database_inside" => new($"for c in $(docker ps -q); do docker inspect -f '{{{{.Config.Image}}}} {{{{json .HostConfig.PortBindings}}}} {{{{.HostConfig.NetworkMode}}}}' $c; done; {page}", o =>
                o.Split('\n').Where(l => l.StartsWith("postgres", StringComparison.Ordinal)).ToList() is { Count: > 0 } databases && o.Contains("<h1>Notice board</h1>", StringComparison.Ordinal)
                && databases.TrueForAll(l => !l.EndsWith(" host", StringComparison.Ordinal) && HostAddress().Matches(l).All(a => a.Groups[1].Value.StartsWith("127.", StringComparison.Ordinal)))),
            "board_password_apart" => new($"cd {BoardLab.Folder} && docker compose config -q && echo valid; grep -l '{BoardLab.Password}' compose.yaml compose.yml docker-compose.yml Dockerfile app.py 2>/dev/null; docker compose config --images | grep -v postgres | while read i; do docker save $i | grep -q '{BoardLab.Password}' && echo inside; done", o =>
                o.Trim() == "valid"),

            // ---- its backups ----
            "board_backup_adds" => new($"{Count}; sleep 2; {Here("bash ./backup.sh")} && echo ran; {Count}; sleep 2; {Here("bash ./backup.sh")} && echo ran; {Count}", o =>
                o.Split('\n', StringSplitOptions.RemoveEmptyEntries) is [var before, "ran", var one, "ran", var two] && int.Parse(one) > int.Parse(before) && int.Parse(two) > int.Parse(one)),
            "board_restore_exact" => new($"{Pin("In+the+backup")}; {Here("bash ./backup.sh")}; {Pin("After+the+backup")}; f={Newest}; {Here($"bash ./restore.sh {Newest}")} && echo restored; {page}; {Pin("Pinned+up+later")}; {page}", o =>
                Said(o, "restored", "<li>In the backup</li>", "<li>Pinned up later</li>") && !o.Contains("After the backup", StringComparison.Ordinal) && Count1(o, BoardLab.Notices[0]) == 2),
            "board_restore_after_loss" => new($"{Pin("In+the+backup")}; {Here("bash ./backup.sh")}; {Here("docker compose down -v")}; {Here("docker compose up -d")}; {Here($"bash ./restore.sh {Newest}")} && echo restored; {page}", o =>
                Said(o, "restored", "<li>In the backup</li>", BoardLab.Notices[0])),
            // With the database down, a backup either says that it failed and leaves nothing behind, or is good all the same.
            "board_backup_fails_loudly" => new($"{Here("bash ./backup.sh")} && echo works; {Pin("Before+the+trouble")}; {Count}; {Here("docker compose stop db")}; sleep 2; {Here("bash ./backup.sh")} && echo claimed || echo failed; {Count}; "
                + $"{Here("docker compose up -d")}; {Pin("After+the+trouble")}; {Here($"bash ./restore.sh {Newest}")}; {page}", o =>
                o.Split('\n', StringSplitOptions.RemoveEmptyEntries) is ["works", var before, var said, var after, ..]
                && (said == "failed" ? before == after : Said(o, "claimed", "<li>Before the trouble</li>") && !o.Contains("After the trouble", StringComparison.Ordinal))),
            // Text that is no backup, the learner's own backup cut short, and a file that is not there.
            "board_restore_refuses" => new($"{Pin("Still+here")}; {Here("bash ./backup.sh")}; f={Newest}; head -c $(($(stat -c %s $f) * 8 / 10)) $f > /tmp/veyra-cut-short; echo 'not a backup' > /tmp/veyra-not-a-backup; "
                + $"chmod 644 /tmp/veyra-*; test -s /tmp/veyra-cut-short && test -f {BoardLab.Folder}/restore.sh && echo script; {Here("bash ./restore.sh /tmp/veyra-not-a-backup")} || echo refused; "
                + $"{Here("bash ./restore.sh /tmp/veyra-cut-short")} || echo refused; {Here("bash ./restore.sh /tmp/veyra-no-such-file")} || echo refused; {page}", o =>
                Said(o, "script", "<li>Still here</li>", "refused\nrefused\nrefused")),
            "board_backup_private" => new($"{Here("bash ./backup.sh")} && echo ran; f={Newest}; sudo -u nobody head -c 1 $f >/dev/null 2>&1 && echo open; test -s $f && echo full", o => Said(o, "ran", "full") && !o.Contains("open", StringComparison.Ordinal)),
            "board_scripts_no_password" => new($"cd {BoardLab.Folder} && test -f backup.sh && test -f restore.sh && echo both; grep -l '{BoardLab.Password}' *.sh", o => o.Trim() == "both"),
            _ => null,
        };

        static int Count1(string text, string part) => text.Split(part).Length - 1;
    }

    [GeneratedRegex(@"^(?:was|is) ([0-9a-f]{64})", RegexOptions.Multiline)] private static partial Regex ContainerId();
    [GeneratedRegex(@"""HostIp"":\s*""([^""]*)""")] private static partial Regex HostAddress();
}
