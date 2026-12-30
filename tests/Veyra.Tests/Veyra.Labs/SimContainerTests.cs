using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>
/// Building images, Compose and the database in a container. What each faulty setup says was compared with
/// Docker 29.10, Compose 5.8 and PostgreSQL 18 on Linux.
/// </summary>
[Trait("Category", "Labs")]
[Trait("Speed", "Fast")]
public sealed class SimContainerTests
{
    private readonly SimMachine _machine = new();
    private readonly SimCommands _shell;

    public SimContainerTests() => _shell = new(_machine) { Interactive = false };

    private void Board(string with)
    {
        _machine.Apply(new StepSpec { Op = OperationCatalog.InstallBoard, Args = new() { ["with"] = with, ["port"] = "8088" } });
        _shell.Run("cd board");
    }

    private void Put(string name, string text) => _shell.Write("/home/student/board/" + name, text, "student").Should().BeNull();

    private string Output(string line)
    {
        SimCommands.Result result = _shell.Run(line);
        result.Code.Should().Be(0, "{0} said {1}", line, result.Error);
        return result.Output;
    }

    private string Error(string line)
    {
        SimCommands.Result result = _shell.Run(line);
        result.Code.Should().NotBe(0);
        return result.Error;
    }

    private const string Good = "FROM python:3.13-slim\nWORKDIR /app\nCOPY requirements.txt .\nRUN pip install -r requirements.txt\nCOPY app.py .\nRUN useradd --system board && install -d -o board /data\n"
        + "ENV HOST=0.0.0.0 DATA_DIR=/data\nUSER board\nCMD [\"python\", \"app.py\"]\n";

    [Fact]
    public void An_image_is_built_run_and_keeps_its_notices_in_a_volume()
    {
        Board("file");
        Put("Dockerfile", Good);

        Output("docker build -t board:1.0 .");
        _shell.Run("docker build -t board:1.0 .").Error.Should().Contain("CACHED").And.NotContain("Collecting flask");
        Output("docker run -d --name board -p 8088:8000 -v notices:/data board:1.0");
        Output("docker logs board").Should().Be("Notice board on http://0.0.0.0:8000, notices in /data/notices.txt\n");
        Output("docker exec board id -un").Should().Be("board\n");
        Output("curl -s -d 'text=Hello & welcome' -o /dev/null -w '%{http_code}' http://localhost:8088/notices").Should().Be("303");
        Output("docker rm -f board");
        Output("docker run -d --name board -p 8088:8000 -v notices:/data board:1.0");
        Output("curl -s localhost:8088").Should().Contain("<li>Hello</li>");
    }

    [Theory]
    [InlineData("ENV HOST=0.0.0.0 DATA_DIR=/data", "ENV DATA_DIR=/data", 56, "listens only inside the container")]
    [InlineData("USER board", "USER nosuchuser", 7, "the account is missing")]
    public void A_container_that_nobody_can_reach_answers_as_a_real_one(string good, string bad, int code, string because)
    {
        Board("file");
        Put("Dockerfile", Good.Replace(good, bad));
        Output("docker build -t board:1.0 .");
        _shell.Run("docker run -d --name board -p 8088:8000 board:1.0");

        _shell.Run("curl http://localhost:8088/").Code.Should().Be(code, because);
    }

    [Theory]
    [InlineData("COPPY app.py .", "dockerfile parse error on line 2: unknown instruction: COPPY (did you mean COPY?)")]
    [InlineData("COPY nothere.txt .", "\"/nothere.txt\": not found")]
    [InlineData("RUN adduserr board", "process \"/bin/sh -c adduserr board\" did not complete successfully: exit code: 127")]
    [InlineData("RUN pip install -r requirements.txt", "ERROR: Could not open requirements file: [Errno 2] No such file or directory: 'requirements.txt'")]
    public void A_dockerfile_with_a_mistake_says_where_it_is(string line, string expected)
    {
        Board("file");
        Put("Dockerfile", "FROM python:3.13-slim\n" + line + "\n");

        Error("docker build .").Should().Contain(expected).And.Contain($"   2 | >>> {line}");
    }

    [Fact]
    public void A_file_removed_in_a_later_step_is_still_in_the_image()
    {
        Board("file");
        Put("Dockerfile", Good.Replace("COPY app.py .", "COPY . .\nRUN rm office.env"));
        Output("docker build -t board:1.0 .");

        Error("docker run --rm board:1.0 cat office.env").Should().BeEmpty();
        Output("docker save board:1.0").Should().Contain(BoardLab.AdminKey);
        Put(".dockerignore", "*.env\n");
        Put("Dockerfile", Good.Replace("COPY app.py .", "COPY . ."));
        Output("docker build -t board:1.1 .");
        Output("docker save board:1.1").Should().NotContain(BoardLab.AdminKey);
    }

    [Fact]
    public void A_restart_of_docker_brings_back_only_what_asked_for_it()
    {
        Board("file");
        Output("docker run -d --name always --restart unless-stopped nginx");
        Output("docker run -d --name once nginx");
        Output("docker run -d --name stopped --restart unless-stopped nginx");
        Output("docker stop stopped");

        Output("sudo systemctl restart docker");

        Output("docker ps --format '{{.Names}}'").Should().Be("always\n");
    }

    [Fact]
    public void Compose_brings_the_board_up_with_its_database_and_keeps_the_data()
    {
        Board("running");

        Output("curl -s localhost:8088").Should().Contain(BoardLab.Notices[2]);
        Output("docker compose down");
        Output("docker compose up -d");
        Output("curl -s localhost:8088").Should().Contain(BoardLab.Notices[2]);
        Output("docker compose down -v");
        Output("docker compose up -d");
        Output("curl -s localhost:8088").Should().Contain("Notice board").And.NotContain("<li>");
    }

    [Theory]
    [InlineData("    healthcheck:\n      test: [\"CMD-SHELL\", \"pg_isready -h localhost -U board\"]\n      interval: 5s\n      retries: 10\n", "", "has no healthcheck configured")]
    [InlineData("      POSTGRES_PASSWORD_FILE: /run/secrets/db-password\n", "", "dependency failed to start: container board-db-1 exited (1)")]
    [InlineData("/var/lib/postgresql", "/var/lib/postgresql/data", "dependency failed to start: container board-db-1 exited (1)")]
    [InlineData("  db-data:\n\nsecrets", "\nsecrets", "service \"db\" refers to undefined volume db-data: invalid compose project")]
    [InlineData("    ports:", "    port:", "services.web.port false schema")]
    [InlineData("    ports:", "   ports:", "did not find expected key")]
    public void A_compose_file_with_a_mistake_says_what_compose_says(string good, string bad, string expected)
    {
        Board("database");
        string file = BoardLab.Compose("8088");
        file.Should().Contain(good);
        Put("compose.yaml", file.Replace(good, bad));

        Error("docker compose up -d").Should().Contain(expected);
    }

    [Fact]
    public void A_web_app_that_does_not_wait_for_a_new_database_ends()
    {
        Board("database");
        Put("compose.yaml", BoardLab.Compose("8088").Replace("    depends_on:\n      db:\n        condition: service_healthy\n", "    depends_on: [db]\n").Replace("    restart: unless-stopped\n", ""));

        Output("docker compose up -d");

        Output("docker compose ps -a").Should().Contain("Exited (1)");
        Output("docker compose logs web").Should().Contain("web-1  | Cannot use the database: connection failed: connection to server at \"172.18.0.2\", port 5432 failed: Connection refused");
    }

    [Theory]
    [InlineData("pg_dump -U board --clean --if-exists board", "psql -U board -d board -v ON_ERROR_STOP=1 -1")]
    [InlineData("pg_dump -U board -Fc board", "pg_restore -U board -d board --clean --if-exists")]
    public void A_dump_of_the_database_can_be_put_back(string dump, string restore)
    {
        Board("running");
        Output($"docker compose exec -T db {dump} > dump");
        Output("docker compose exec db psql -U board -c 'DELETE FROM notices'").Should().Be("DELETE 3\n");

        Output($"docker compose exec -T db {restore} < dump");

        Output("curl -s localhost:8088").Should().Contain(BoardLab.Notices[0]).And.Contain(BoardLab.Notices[2]);
        Output("curl -s -d text=New -o /dev/null -w '%{http_code}' localhost:8088/notices").Should().Be("303");
    }

    // Recorded with PostgreSQL 18: psql runs what is left of a plain dump, while pg_restore and gunzip see that something is missing.
    [Fact]
    public void A_dump_that_was_cut_short_is_noticed_only_by_the_tools_that_can_tell()
    {
        Board("running");
        Output("docker compose exec -T db pg_dump -U board --clean --if-exists board > whole.sql; docker compose exec -T db pg_dump -U board -Fc board > whole.dump; gzip -k whole.sql");
        Output("n=$(grep -n '^COPY' whole.sql | cut -d: -f1); head -n $n whole.sql > cut.sql; for f in whole.dump whole.sql.gz; do head -c $(($(stat -c %s $f) * 8 / 10)) $f > cut-$f; done");

        _shell.Run("docker compose exec -T db pg_restore -U board -d board --clean --if-exists --single-transaction --exit-on-error < cut-whole.dump").Error
            .Should().Contain("could not read from input file: end of file");
        Error("gunzip -t cut-whole.sql.gz").Should().Contain("unexpected end of file");
        Output("curl -s localhost:8088").Should().Contain(BoardLab.Notices[0]);

        Output("docker compose exec -T db psql -U board -d board -q -v ON_ERROR_STOP=1 --single-transaction < cut.sql");
        Output("docker compose exec -T db psql -U board -tAc 'SELECT count(*) FROM notices'").Should().Be("0\n");
    }

    [Fact]
    public void A_sum_takes_the_number_a_command_prints() =>
        Output("echo hello > a; echo $(( $(stat -c %s a) * 8 / 10 )) $(( 2 * $((1+2)) ))").Should().Be("4 6\n");

    [Fact]
    public void Psql_answers_like_the_real_one()
    {
        Board("running");

        Output("docker compose exec db psql -U board -c 'SELECT id, text FROM notices ORDER BY id DESC LIMIT 1'")
            .Should().Be(" id |                      text                      \n----+------------------------------------------------\n  3 | Lost: one blue umbrella, ask at the front desk\n(1 row)\n\n");
        Output("docker compose exec db psql -U board -c 'SELECT count(*), max(id), min(text) FROM notices WHERE id > 2'").Should().Contain("     1 |   3 | Lost: one");
        Error("docker compose exec db psql -U board -c 'SELECT * FROM notes'").Should().StartWith("ERROR:  relation \"notes\" does not exist");
        Output("docker compose exec db psql -U board -tAc 'SELECT count(*) FROM notices'").Should().Be("3\n");
    }

    [Fact]
    public void Umask_and_gzip_work_as_on_ubuntu()
    {
        Output("umask").Should().Be("0022\n");
        _shell.Run("umask 077");
        Output("echo hello > private; mkdir closed; stat -c '%a %n' private closed").Should().Be("600 private\n700 closed\n");
        Output("gzip private; ls").Should().Contain("private.gz");
        Output("zcat private.gz").Should().Be("hello\n");
        Output("umask -S").Should().Be("u=rwx,g=,o=\n");
    }
}
