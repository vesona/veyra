namespace Veyra.Labs.Simulated;

/// <summary>
/// The images the simulated registry has. Their ids, settings and sizes were read from the real ones with
/// "docker inspect" (Docker 29.10, December 2026).
/// </summary>
internal static class ReadyImages
{
    private const string SystemPath = "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
    private const string PythonPath = "PATH=/usr/local/bin:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";

    public static readonly ContainerImage[] All =
    [
        Python("3.13-slim", "8ecf205d1da0963036b80808e1d91b2a92c6eb305ecf9e663b5b4934e33d0f1f", "3.13.18", "179MB"),
        Python("3.13", "c755b9da2bbf247d2ee0b9ea65436657f28b6e16fe086a8f5a3db99eea1d46de", "3.13.18", "1.63GB"),
        Python("3.13-alpine", "2dafa4c95926379dcc636436837cce19e084c7c42cf65f141e011529febca06e", "3.13.18", "70.6MB"),
        Python("3.14-slim", "6d1ef73b35eb9aa9e2e268517bc82e2e8ec7a74dbac397b46c70b020331084d0", "3.14.11", "182MB"),
        Python("slim", "0f67aa500f18586fe4e9bb124c4431661e28e5254fddab76027fc8b8fc751b8a", "3.15.3", "185MB"),
        Python("latest", "df4a11766eb1fc814c2c6ee97f40f2b1344721187b8ba625cd4339577823c1c3", "3.15.3", "1.65GB"),
        Postgres("latest", "a3b48114862b375a73475637947e96ac529f8833eb805f85e9b3c7257e5f03e8", "19", "19.0-2.pgdg13+1", "681MB"),
        Postgres("alpine", "6b82e2d3451fb17269ec8993e3aaad8e02f8d729c8c207a0a3cb83a3e938b6b8", "19", "19.0", "452MB"),
        Postgres("18", "6ffe8a1f493d046f17c6ba72238347d9b9c63bf90d1dd385ecee394942eaf8bc", "18", "18.7-1.pgdg13+5", "676MB"),
        Postgres("18-alpine", "8b91ad9fee480dd9c050dd82285299bd6922db2a7cf19afb00fdb936ec561ce5", "18", "18.7", "449MB"),
        Postgres("17-alpine", "84962f84a57fd2e6333de040999ad81cb6497e10bbf428579955fec06c5db325", "17", "17.12", "439MB"),
        Nginx("alpine", "25a0ee122bb000ec1286aa01f6dd34c8e01fb1a2c730e723398c513093cdc2c8", "103MB"),
        Nginx("latest", "d7651a0bea498cc758e97b83fd83bfd43971169f4a5ef8009ccda1cec48813e7", "244MB"),
        new() { Repository = "alpine", Id = "deacde40308b959536d03736c06b3d40e090189155a25fe244ec5c606cf9dc2e", Size = "13.1MB", Kind = "alpine", Alpine = true, Command = ["/bin/sh"], Env = [SystemPath] },
        new() { Repository = "hello-world", Id = "8c1bdbe92e92a6c632bd8ece95b3547a40c7607df1e44fd91f649a030a4abdd1", Size = "25.9kB", Kind = "hello", Command = ["/hello"], Env = [SystemPath] },
    ];

    public const string Names = "python:3.13-slim, python:3.13, python:3.13-alpine, python:3.14-slim, python:slim, postgres:19, postgres:18, postgres:18-alpine, postgres:17-alpine, nginx, nginx:alpine, alpine and hello-world";

    /// <summary>A registry name as it is written: "postgres", "postgres:18", "docker.io/library/postgres:18".</summary>
    public static ContainerImage? Find(string name)
    {
        foreach (var start in (string[])["docker.io/library/", "docker.io/", "library/"])
            if (name.StartsWith(start, StringComparison.Ordinal)) name = name[start.Length..];
        if (!name.Contains(':')) name += ":latest";
        name = name switch { "python:3-slim" => "python:slim", "python:3" => "python:latest", "postgres:19" => "postgres:latest", "postgres:19-alpine" => "postgres:alpine", _ => name };
        return All.FirstOrDefault(i => i.Name == name);
    }

    private static ContainerImage Python(string tag, string id, string version, string size) => new()
    {
        Repository = "python", Tag = tag, Id = id, Size = size, Kind = "python", Alpine = tag.EndsWith("alpine", StringComparison.Ordinal), Slim = tag.EndsWith("slim", StringComparison.Ordinal),
        Command = ["python3"], Env = [PythonPath, "LANG=C.UTF-8", "PYTHON_VERSION=" + version],
    };

    private static ContainerImage Postgres(string tag, string id, string major, string version, string size)
    {
        var alpine = tag.EndsWith("alpine", StringComparison.Ordinal);
        // From version 18 on, the data lies in a folder named after the version, one level further down.
        var (volume, data) = major == "17" ? ("/var/lib/postgresql/data", "/var/lib/postgresql/data") : ("/var/lib/postgresql", $"/var/lib/postgresql/{major}/docker");
        return new()
        {
            Repository = "postgres", Tag = tag, Id = id, Size = size, Kind = "postgres", Alpine = alpine, Entrypoint = ["docker-entrypoint.sh"], Command = ["postgres"],
            Env = [SystemPath + (alpine ? "" : $":/usr/lib/postgresql/{major}/bin"), "LANG=en_US.utf8", "PG_MAJOR=" + major, "PG_VERSION=" + version, "PGDATA=" + data],
            Exposed = ["5432"], Volumes = [volume],
        };
    }

    private static ContainerImage Nginx(string tag, string id, string size) => new()
    {
        Repository = "nginx", Tag = tag, Id = id, Size = size, Kind = "nginx", Alpine = tag == "alpine",
        Entrypoint = ["/docker-entrypoint.sh"], Command = ["nginx", "-g", "daemon off;"], Env = [SystemPath, "NGINX_VERSION=1.31.11"], Exposed = ["80"], Labels = ["maintainer=NGINX Docker Maintainers <docker-maint@nginx.com>"],
    };
}
