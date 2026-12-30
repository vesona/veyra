using AwesomeAssertions;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>docker on the simulated server. Messages were compared with Docker Engine on Linux.</summary>
[Trait("Category", "Labs")]
[Trait("Speed", "Fast")]
public sealed class SimDockerTests
{
    private static SimCommands Shell(params string[] lines)
    {
        SimCommands shell = new(new SimMachine()) { Interactive = false };
        foreach (string line in lines)
        {
            shell.Run(line);
        }

        return shell;
    }

    private static SimCommands Web() => Shell("sudo mkdir -p /srv/site", "echo hello | sudo tee /srv/site/index.html",
        "sudo docker run -d --name web -p 8080:80 -e MODE=prod -v /srv/site:/usr/share/nginx/html:ro nginx:alpine");

    [Fact]
    public void A_service_can_start_a_container()
    {
        SimCommands shell = Shell("sudo docker create --name web nginx:alpine",
            "printf '[Service]\\nType=oneshot\\nRemainAfterExit=yes\\nExecStart=/usr/bin/docker start web\\n' | sudo tee /etc/systemd/system/web.service", "sudo systemctl daemon-reload");

        shell.Run("sudo systemctl start web").Error.Should().Be("");

        shell.Run("sudo docker ps").Output.Should().Contain("Up ");
    }

    [Fact]
    public void A_published_web_server_answers_logs_and_is_listed()
    {
        SimCommands shell = Web();

        shell.Run("curl -s http://127.0.0.1:8080/").Output.Should().Be("hello\n");
        shell.Run("sudo docker logs web").Output.Should().Contain("\"GET / HTTP/1.1\" 200 6");
        shell.Run("sudo docker ps").Output.Should().Contain("\"/docker-entrypoint.…\"").And.Contain("0.0.0.0:8080->80/tcp");
        shell.Run("sudo ss -tlnp").Output.Should().Contain("docker-proxy");
        shell.Run("sudo docker exec web env").Output.Should().Contain("MODE=prod\n");
        shell.Run("sudo docker inspect -f '{{.State.Status}} {{.Config.Image}}' web").Output.Should().Be("running nginx:alpine\n");
        shell.Run("sudo docker inspect web").Output.Should().Contain("\"HostPort\": \"8080\"");
    }

    [Fact]
    public void A_folder_the_web_server_may_not_enter_gives_an_error_page()
    {
        SimCommands shell = Shell("echo hello > /home/student/index.html", "sudo docker run -d -p 8080:80 -v /home/student:/usr/share/nginx/html:ro nginx:alpine");

        shell.Run("curl -s http://127.0.0.1:8080/").Output.Should().Contain("403 Forbidden");
    }

    [Fact]
    public void Stopping_closes_the_port_and_only_a_stopped_container_is_removed()
    {
        SimCommands shell = Web();

        shell.Run("sudo docker rm web").Error.Should().Contain("container is running");
        shell.Run("sudo docker stop web").Output.Should().Be("web\n");
        shell.Run("curl -s http://127.0.0.1:8080/").Code.Should().Be(7);
        shell.Run("sudo docker ps -a").Output.Should().Contain("Exited (0)");
        shell.Run("sudo docker rm web").Code.Should().Be(0);
        shell.Run("sudo docker logs web").Error.Should().Be("Error response from daemon: No such container: web\n");
    }

    [Fact]
    public void What_the_engine_would_refuse_is_refused()
    {
        SimCommands shell = Web();

        shell.Run("docker ps").Error.Should().Contain("permission denied while trying to connect");
        shell.Run("sudo docker run -d --name web nginx:alpine").Error.Should().Contain("is already in use");
        shell.Run("sudo docker run -d --name two -p 8080:80 nginx:alpine").Error.Should().Contain("port is already allocated");
        shell.Run("sudo docker run -d mysqll").Error.Should().Contain("pull access denied");
        shell.Run("sudo docker build .").Error.Should().Contain("failed to read dockerfile: open Dockerfile: no such file or directory");
        shell.Run("sudo docker run alpine echo hi").Output.Should().Be("hi\n");
    }
}
