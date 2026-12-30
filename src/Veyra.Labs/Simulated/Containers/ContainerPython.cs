using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>What a web server in a container answered.</summary>
internal sealed record WebAnswer(int Status, string Body, string? Location = null);

/// <summary>Python in a container: pip, the notice board and the small checks a health test is made of.</summary>
public sealed partial class SimCommands
{
    // The virtual environment the program just asked for belongs to, or null for the image's own Python.
    private string? _venv;

    private string SitePackages(ContainerImage image) => PythonFolder(image, _venv ?? "/usr/local");

    private static string PythonFolder(ContainerImage image, string root) =>
        $"{root}/lib/python{string.Join('.', (image.Setting("PYTHON_VERSION") ?? "3.13").Split('.').Take(2))}/site-packages";

    // What pip can install, with the newest version, its size and what comes along with it.
    private static readonly Dictionary<string, (string Version, int Size, string[] Needs)> PythonPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["flask"] = ("3.1.3", 1_100_000, ["blinker", "click", "itsdangerous", "jinja2", "markupsafe", "werkzeug"]),
        ["waitress"] = ("3.0.2", 500_000, []), ["gunicorn"] = ("26.0.0", 900_000, ["packaging"]), ["psycopg"] = ("3.3.11", 1_600_000, []), ["psycopg-binary"] = ("3.3.11", 16_000_000, []),
        ["blinker"] = ("1.9.0", 60_000, []), ["click"] = ("8.4.1", 700_000, []), ["itsdangerous"] = ("2.2.0", 80_000, []), ["jinja2"] = ("3.1.6", 900_000, []), ["markupsafe"] = ("3.0.3", 100_000, []),
        ["werkzeug"] = ("3.1.9", 1_600_000, []), ["packaging"] = ("26.2", 300_000, []), ["pip"] = ("26.2.2", 10_000_000, []),
    };

    private Result BoxedPython(string command, List<string> args, string user)
    {
        if (command is "gunicorn" or "waitress-serve" or "flask") return ServeModule(command, args, user);
        if (command is "pip" or "pip3") return Pip(args, user);
        if (args is ["-m", "venv", ..]) return MakeVenv(args.Skip(2).Where(a => !a.StartsWith('-')).ToList(), user);
        while (args is ["-u" or "-B" or "-O", ..]) args = args[1..];
        switch (args)
        {
            case ["--version" or "-V"]: return new Result($"Python {machine.Inside!.Image.Setting("PYTHON_VERSION")}\n");
            case []: return new Result(""); // python with nobody at the keyboard reads nothing and ends
            case ["-m", "pip", .. var words]: return Pip(words, user);
            case ["-m", "http.server", .. var words]: return ServeFolder(words);
            case ["-m", "gunicorn" or "waitress" or "flask", .. var words]: return ServeModule(args[1] == "waitress" ? "waitress-serve" : args[1], words, user);
            case ["-m", var module, ..]: return Fail($"/usr/local/bin/{command}: No module named {module}");
            case ["-c", var code, ..]: return PythonLine(code);
        }
        if (args[0].StartsWith('-')) return Fail($"unknown option {args[0]}\nusage: python3 [option] ... [-c cmd | -m mod | file | -] [arg] ...\nTry `python -h' for more information.", 2);
        var path = Full(args[0]);
        var (text, unread) = Read(path, user);
        if (text is null)
            return Fail($"python: can't open file '{path}': [Errno {(unread == "Permission denied" ? "13" : unread == "Is a directory" ? "21" : "2")}] {unread}", 2);
        return text.Trim().Length == 0 ? new Result("") : RunBoard(path, text, user);
    }

    /// <summary>The virtual environment a program lies in: named by its path, or the first one found through PATH.</summary>
    internal static string? VenvOf(SimMachine inside, string? path, string program)
    {
        IEnumerable<string> folders = program.Contains('/') ? [program[..program.LastIndexOf('/')]] : (path ?? "").Split(':');
        var name = program[(program.LastIndexOf('/') + 1)..];
        return folders.Where(f => f.EndsWith("/bin", StringComparison.Ordinal)).Select(f => f[..^4]).FirstOrDefault(f => inside.Files.ContainsKey(f + "/pyvenv.cfg") && inside.Files.ContainsKey($"{f}/bin/{name}"));
    }

    private Result MakeVenv(List<string> folders, string user)
    {
        if (folders.Count == 0) return Fail("usage: venv [-h] [--system-site-packages] ENV_DIR [ENV_DIR ...]\nvenv: error: the following arguments are required: ENV_DIR", 2);
        foreach (var folder in folders.Select(Full))
        {
            var path = Follow(folder);
            if (Write(path + "/pyvenv.cfg", "", user) is { } first && first != "No such file or directory") return Fail($"Error: [Errno 13] {first}: '{folder}'");
            var made = MakeDirectory(["-p", path + "/bin", path + "/lib"], user);
            if (made.Code != 0) return Fail($"Error: [Errno 13] Permission denied: '{folder}'");
            foreach (var program in (string[])["python", "python3", "pip", "pip3"]) { machine.Put($"{path}/bin/{program}", "", user, machine.PrimaryGroup(user), "755"); }
            machine.Put(path + "/pyvenv.cfg", $"home = /usr/local/bin\ninclude-system-site-packages = false\nversion = {machine.Inside!.Image.Setting("PYTHON_VERSION")}\n", user, machine.PrimaryGroup(user));
            machine.Put(path + "/bin/activate", $"export VIRTUAL_ENV={folder}\nexport PATH={folder}/bin:$PATH\n", user, machine.PrimaryGroup(user));
        }
        return new Result("");
    }

    // The checks people write into a HEALTHCHECK: fetch a page, and fail when that fails.
    private Result PythonLine(string code)
    {
        if (UrlInCode().Match(code) is not { Success: true } url || !Uri.TryCreate(url.Value, UriKind.Absolute, out var uri))
            return SocketInCode().Match(code) is { Success: true } socket
                ? Ask(new($"http://{socket.Groups[1].Value}:{socket.Groups[2].Value}/"), "GET", "").Answer is null ? Fail("ConnectionRefusedError: [Errno 111] Connection refused") : new Result("")
                : Fail("The simulated container runs python -c only to fetch a page with urllib.request.urlopen(\"http://...\")");
        var (answer, why) = Ask(uri, "GET", "");
        if (answer is null) return Fail($"Traceback (most recent call last):\n  File \"<string>\", line 1, in <module>\nurllib.error.URLError: <urlopen error {(why == "name" ? "[Errno -2] Name or service not known" : "[Errno 111] Connection refused")}>");
        if (answer.Status >= 400) return Fail($"Traceback (most recent call last):\n  File \"<string>\", line 1, in <module>\nurllib.error.HTTPError: HTTP Error {answer.Status}: {Reason(answer.Status)}");
        return new Result(code.Contains("print(", StringComparison.Ordinal) ? code.Contains(".status", StringComparison.Ordinal) ? answer.Status + "\n" : $"{answer.Body}\n" : "");
    }

    [GeneratedRegex(@"https?://[^'""\s)]+")]
    private static partial Regex UrlInCode();

    [GeneratedRegex(@"\(\(?['""](localhost|127\.0\.0\.1)['""],\s*(\d+)\)")]
    private static partial Regex SocketInCode();

    // ---- pip ---------------------------------------------------------------------------------

    private string PackageFile(string name) => $"{SitePackages(machine.Inside!.Image)}/{name.ToLowerInvariant().Replace('-', '_')}/__init__.py";

    private bool HasPackage(string name) => machine.Files.ContainsKey(PackageFile(name));

    private Result Pip(List<string> args, string user)
    {
        var installed = PythonPackages.Where(p => p.Key == "pip" || HasPackage(p.Key)).OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
        if (args is ["--version" or "-V"]) return new Result($"pip 26.2.2 from {SitePackages(machine.Inside!.Image)}/pip (python 3)\n");
        if (args is ["list" or "freeze", ..])
            return new Result(args[0] == "freeze" ? string.Concat(installed.Where(p => p.Key != "pip").Select(p => $"{p.Key}=={p.Value.Version}\n"))
                : $"Package        Version\n-------------- -------\n{string.Concat(installed.Select(p => $"{p.Key,-14} {p.Value.Version}\n"))}");
        if (args is not ["install", ..]) return Fail($"ERROR: unknown command \"{args.FirstOrDefault()}\"");
        var wanted = new List<string>();
        for (var i = 1; i < args.Count; i++)
            if (args[i] is "-r" or "--requirement" or "--requirements" && i + 1 < args.Count)
            {
                var (text, unread) = Read(Full(args[++i]), user);
                if (text is null) return Fail($"ERROR: Could not open requirements file: [Errno {(unread == "Permission denied" ? "13" : "2")}] {unread}: '{args[i]}'");
                wanted.AddRange(text.Split('\n').Select(l => l.Split('#')[0].Trim()).Where(l => l.Length > 0));
            }
            else if (!args[i].StartsWith('-')) wanted.Add(args[i]);
        if (wanted.Count == 0) return Fail("ERROR: You must give at least one requirement to install (see \"pip help install\")");
        var said = new StringBuilder();
        var added = new List<string>();
        foreach (var line in wanted)
        {
            var match = Requirement().Match(line);
            var (name, extra, version) = (match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value);
            if (!match.Success || !PythonPackages.TryGetValue(name, out var package))
                return new Result(said.ToString(), 1, $"ERROR: Could not find a version that satisfies the requirement {line} (from versions: none)\nERROR: No matching distribution found for {line}\n");
            if (version.Length > 0 && version != package.Version)
                return new Result(said.ToString(), 1, $"ERROR: Could not find a version that satisfies the requirement {line} (from versions: {package.Version})\nERROR: No matching distribution found for {line}\n");
            foreach (var each in new[] { name }.Concat(package.Needs).Concat(extra.Contains("binary", StringComparison.Ordinal) ? ["psycopg-binary"] : []))
            {
                if (HasPackage(each)) { if (each == name) said.Append($"Requirement already satisfied: {line} in {SitePackages(machine.Inside!.Image)}\n"); continue; }
                said.Append($"Collecting {(each == name ? line : each)}\n");
                if (user != "root" && _venv is null) return new Result(said.ToString(), 1, $"ERROR: Could not install packages due to an OSError: [Errno 13] Permission denied: '{Parent(PackageFile(each))}'\nCheck the permissions.\n\n");
                machine.Put(PackageFile(each), $"(simulated) {each.ToLowerInvariant()} {PythonPackages[each].Version}\n");
                machine.Files[PackageFile(each)].Size = PythonPackages[each].Size;
                foreach (var program in each.ToLowerInvariant() switch { "flask" => new[] { "flask" }, "gunicorn" => ["gunicorn"], "waitress" => ["waitress-serve"], _ => [] })
                    machine.Put($"{_venv ?? "/usr/local"}/bin/{program}", "", mode: "755");
                added.Add($"{each.ToLowerInvariant()}-{PythonPackages[each].Version}");
            }
        }
        if (added.Count == 0) return new Result(said.ToString());
        return new Result($"{said}Installing collected packages: {string.Join(", ", added.Select(a => a[..a.LastIndexOf('-')]))}\nSuccessfully installed {string.Join(' ', added.Order(StringComparer.Ordinal))}\n", 0,
            _venv is not null || args.Any(a => a.StartsWith("--root-user-action", StringComparison.Ordinal)) ? "" : "WARNING: Running pip as the 'root' user can result in broken permissions and conflicting behaviour with the system package manager, possibly rendering your system unusable. "
            + "It is recommended to use a virtual environment instead: https://pip.pypa.io/warnings/venv. Use the --root-user-action option if you know what you are doing and want to suppress this warning.\n");
    }

    [GeneratedRegex(@"\A([A-Za-z][A-Za-z0-9_-]*)(\[[a-z,]+\])?\s*(?:(?:==|>=|~=)\s*([0-9.]+))?\z")]
    private static partial Regex Requirement();

    // ---- the notice board --------------------------------------------------------------------

    // What the app reads from its settings may be given another default in the file itself. Nothing else may change.
    [GeneratedRegex("""os\.environ\.get\("(\w+)", "([^"]*)"\)""")]
    private static partial Regex SettingInCode();

    /// <summary>Which version of the notice board a file is: 1, 2, or 0 for something else.</summary>
    private static int BoardVersion(string text)
    {
        static string Bare(string code) => SettingInCode().Replace(code.Replace("\r", "").TrimEnd(), "os.environ.get($1)");
        var bare = Bare(text);
        return bare == Bare(NoticeBoard.FileApp) ? 1 : bare == Bare(NoticeBoard.DatabaseApp) ? 2 : 0;
    }

    private string BoardSetting(string text, string name) =>
        Setting(name) ?? SettingInCode().Matches(text).FirstOrDefault(m => m.Groups[1].Value == name)?.Groups[2].Value ?? "";

    private static Result NoModule(string path, int line, string code, string name) =>
        Fail($"Traceback (most recent call last):\n  File \"{path}\", line {line}, in <module>\n    {code}\nModuleNotFoundError: No module named '{name}'");

    // What an app file needs before its first own line runs.
    private Result? Imports(string path, string text, int version)
    {
        var lines = text.Split('\n');
        foreach (var (code, name) in version == 2 ? new[] { ("import psycopg", "psycopg"), ("from flask import Flask, redirect, request", "flask"), ("from waitress import serve", "waitress") }
            : [("from flask import Flask, redirect, request", "flask"), ("from waitress import serve", "waitress")])
            if (!HasPackage(name)) return NoModule(path, Array.FindIndex(lines, l => l.TrimEnd() == code) + 1, code, name);
        if (version == 2 && !HasPackage("psycopg-binary") && !machine.Files.Keys.Any(k => k.StartsWith("/usr/share/doc/libpq", StringComparison.Ordinal)))
            return Fail($"Traceback (most recent call last):\n  File \"{path}\", line {Array.FindIndex(lines, l => l.TrimEnd() == "import psycopg") + 1}, in <module>\n    import psycopg\n"
                + "ImportError: no pq wrapper available.\nAttempts made:\n- couldn't import psycopg 'c' implementation: No module named 'psycopg_c'\n- couldn't import psycopg 'binary' implementation: No module named 'psycopg_binary'\n"
                + "- couldn't import psycopg 'python' implementation: libpq library not found");
        return null;
    }

    private Result RunBoard(string path, string text, string user)
    {
        var version = BoardVersion(text);
        if (version == 0) return Fail("The simulated server runs only the notice board as it came. This Python file is something else, or app.py was changed.");
        if (Imports(path, text, version) is { } missing) return missing;
        if (version == 2)
        {
            var (database, wrong) = BoardDatabase(path, text, user);
            if (wrong is not null) return Fail(wrong);
            if (Server!.Connect(machine.Inside!.Container, database!) is var link && link.Problem is { } problem) return Fail("Cannot use the database: " + problem);
            link.Cluster!.Run(database!.Name, "CREATE TABLE IF NOT EXISTS notices (id serial PRIMARY KEY, text text NOT NULL)", database.User);
            Server.SaveCluster(link);
            return Serve(database.Written("0.0.0.0", "8000"), "Notice board on port 8000\n");
        }
        var (host, port) = (BoardSetting(text, "HOST"), BoardSetting(text, "PORT"));
        if (!int.TryParse(port, out _)) return Fail($"Traceback (most recent call last):\n  File \"{path}\", line {LineWith(text, "PORT = ")}, in <module>\n    PORT = int(os.environ.get(\"PORT\", \"8000\"))\nValueError: invalid literal for int() with base 10: '{port}'");
        var notices = BoardSetting(text, "DATA_DIR") is var data && data.Length == 0 ? "notices.txt" : data.TrimEnd('/') + "/notices.txt";
        var folder = Follow(Full(Parent(Full(notices))));
        if (!machine.Files.TryGetValue(folder, out var there))
        {
            var above = folder;
            while (!machine.Files.ContainsKey(Parent(above))) above = Parent(above);
            if (MakeDirectory(["-p", folder], user).Code != 0)
                return Fail($"Traceback (most recent call last):\n  File \"{path}\", line {LineWith(text, "    os.makedirs(")}, in <module>\n    os.makedirs(os.path.dirname(NOTICES), exist_ok=True)\n"
                    + $"  File \"<frozen os>\", line 227, in makedirs\n{(machine.Inside!.ReadOnly(above) ? "OSError: [Errno 30] Read-only file system" : "PermissionError: [Errno 13] Permission denied")}: '{(above == folder ? Parent(Full(notices)) == folder && !notices.StartsWith('/') ? Parent("/" + notices)[1..] : folder : above)}'");
        }
        else if (!there.IsDirectory) return Fail($"FileExistsError: [Errno 17] File exists: '{folder}'");
        return Serve(string.Join('\u001f', "board-files", host, port, Full(notices), path), $"Notice board on http://{host}:{port}, notices in {notices}\n");
    }

    private static int LineWith(string text, string start) => Array.FindIndex(text.Split('\n'), l => l.StartsWith(start, StringComparison.Ordinal)) + 1;

    private (DatabaseAddress? Database, string? Wrong) BoardDatabase(string path, string text, string user)
    {
        var password = Setting("DB_PASSWORD") ?? "";
        if (Setting("DB_PASSWORD_FILE") is { Length: > 0 } file)
        {
            var (secret, unread) = Read(Full(file), user);
            if (secret is null)
                return (null, $"Traceback (most recent call last):\n  File \"{path}\", line {LineWith(text, "    \"password\": password()")}, in <module>\n    \"password\": password(),\n                ~~~~~~~~^^\n"
                    + $"  File \"{path}\", line {LineWith(text, "    with open(path")}, in password\n    with open(path, encoding=\"utf-8\") as file:\n         ~~~~^^^^^^^^^^^^^^^^^^^^^^^^\n"
                    + (unread == "Permission denied" ? "PermissionError: [Errno 13]" : unread == "Is a directory" ? "IsADirectoryError: [Errno 21]" : "FileNotFoundError: [Errno 2]") + $" {unread}: '{file}'");
            password = secret.Trim();
        }
        return (new(BoardSetting(text, "DB_HOST"), 5432, BoardSetting(text, "DB_NAME"), BoardSetting(text, "DB_USER"), password), null);
    }

    // gunicorn -b 0.0.0.0:8000 app:app, waitress-serve --port=8000 app:app, flask --app app run --host 0.0.0.0
    private Result ServeModule(string server, List<string> args, string user)
    {
        string? module = null, listen = null, host = null, port = null, folder = Cwd;
        for (var i = 0; i < args.Count; i++)
        {
            var (option, value) = args[i].StartsWith("--", StringComparison.Ordinal) && args[i].Split('=', 2) is [var left, var right] ? (left, right) : (args[i], null);
            string? Value() => value ?? (i + 1 < args.Count ? args[++i] : null);
            if (option is "-b" or "--bind" or "--listen") listen = Value();
            else if (option is "--host" or "-h") host = Value();
            else if (option is "--port" or "-p") port = Value();
            else if (option is "--app" or "-A") module = Value();
            else if (option == "--chdir") folder = Full(Value() ?? ".");
            else if (option.StartsWith('-')) { if (value is null && i + 1 < args.Count && !args[i + 1].StartsWith('-') && !args[i + 1].Contains(':')) i++; }
            else if (server != "flask" || option != "run") module = option;
        }
        if (server == "flask") module ??= Setting("FLASK_APP") ?? "app";
        if (module is null) return Fail(server == "gunicorn" ? "Error: No application module specified." : "Error: Specify one and only one WSGI application.");
        if (listen?.Split(':') is { } parts) (host, port) = (parts[0].Length > 0 ? parts[0] : "0.0.0.0", parts.Length > 1 ? parts[1] : null);
        host = host is null or "*" ? server == "waitress-serve" ? "0.0.0.0" : "127.0.0.1" : host;
        port ??= server switch { "gunicorn" => "8000", "flask" => "5000", _ => "8080" };
        var file = $"{folder.TrimEnd('/')}/{module.Split(':')[0].Replace(".py", "").Replace('.', '/')}.py";
        var (text, _) = Read(file, user);
        if (text is null) return Fail(server == "flask" ? $"Error: Could not import '{module.Split(':')[0]}'." : $"ModuleNotFoundError: No module named '{module.Split(':')[0]}'", server == "gunicorn" ? 3 : 2);
        var version = BoardVersion(text);
        if (version == 0) return Fail("The simulated server runs only the notice board as it came. This Python file is something else, or app.py was changed.");
        if (Imports(file, text, version) is { } missing) return missing;
        var said = server switch
        {
            "gunicorn" => $"[INFO] Starting gunicorn 26.0.0\n[INFO] Listening at: http://{host}:{port} (1)\n", "flask" => $" * Serving Flask app '{module}'\n * Running on http://{host}:{port}\n", _ => $"INFO:waitress:Serving on http://{host}:{port}\n",
        };
        if (version == 2)
        {
            // Started this way, the last lines of app.py do not run, so nothing makes the table.
            var (database, wrong) = BoardDatabase(file, text, user);
            return wrong is not null ? Fail(wrong) : Serve(database!.Written(host, port), said);
        }
        var data = BoardSetting(text, "DATA_DIR");
        return Serve(string.Join('\u001f', "board-files", host, port, Full((data.Length == 0 ? "" : data.TrimEnd('/') + "/") + "notices.txt"), file), said);
    }

    private Result ServeFolder(List<string> args)
    {
        string host = "0.0.0.0", port = "8000", folder = Cwd;
        for (var i = 0; i < args.Count; i++)
            if (args[i] is "--bind" or "-b" && i + 1 < args.Count) host = args[++i];
            else if (args[i] is "--directory" or "-d" && i + 1 < args.Count) folder = Full(args[++i]);
            else if (int.TryParse(args[i], out _)) port = args[i];
        return Serve(string.Join('\u001f', "folder", host, port, folder), "");
    }

    // ---- answering ---------------------------------------------------------------------------

    /// <summary>What a container answers on one of its own ports, or null when nothing listens there for whoever asks.</summary>
    private WebAnswer? AskContainer(Container c, int port, string path, string method, string form, bool fromItself, string client)
    {
        if (!c.Running) return null;
        var serves = c.Serves.Split('\u001f');
        if (serves[0] is not ("nginx" or "board-files" or "board-database" or "folder")) return null;
        var (host, own) = serves[0] == "nginx" ? ("0.0.0.0", "80") : (serves[1], serves[2]);
        // A program that listens on 127.0.0.1 in there hears only its own container.
        if (own != port.ToString(CultureInfo.InvariantCulture) || !fromItself && (host.StartsWith("127.", StringComparison.Ordinal) || host == "localhost")) return null;
        var box = Open(c);
        var shell = box.Shell(c.WorkDir, []);
        var user = RunsAs(box.Inside, c.User);
        WebAnswer answer;
        if (serves[0] is "nginx" or "folder") answer = StaticPage(c, box, shell, serves[0] == "nginx" ? NginxRoot : serves[3], path, method, client, serves[0] == "nginx" ? "nginx" : user);
        else
        {
            answer = (path, method) switch
            {
                ("/", "GET" or "HEAD") => serves[0] == "board-files" ? FilePage(shell, serves[3], user) : DatabasePage(c, serves),
                ("/health", "GET" or "HEAD") => serves[0] == "board-files" ? new(200, "ok\n") : Connect(c, DatabaseAddress.Read(serves)).Problem is null ? new(200, "ok\n") : new(503, "no database\n"),
                ("/notices", "POST") => PinUp(c, shell, serves, form, user),
                ("/" or "/health" or "/notices", _) => new(405, HtmlError("405 Method Not Allowed", "The method is not allowed for the requested URL.")),
                _ => new(404, HtmlError("404 Not Found", "The requested URL was not found on the server. If you entered the URL manually please check your spelling and try again.")),
            };
            if (answer.Status == 500)
            {
                AddToLog(c, $"ERROR:app:Exception on {path} [{method}]\nTraceback (most recent call last):\n{answer.Body}\n");
                answer = new(500, HtmlError("500 Internal Server Error", "The server encountered an internal error and was unable to complete your request. Either the server is overloaded or there is an error in the application."));
            }
            box.Keep();
        }
        return answer;
    }

    private static string HtmlError(string title, string text) => $"<!doctype html>\n<html lang=en>\n<title>{title}</title>\n<h1>{title[4..]}</h1>\n<p>{text}</p>\n";

    private static string BoardPage(IEnumerable<string> notices) => "<!doctype html>\n<title>Notice board</title>\n<h1>Notice board</h1>\n<ul>\n"
        + string.Concat(notices.Select(n => $"<li>{n.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&#x27;")}</li>\n"))
        + "</ul>\n<form method=\"post\" action=\"/notices\"><input name=\"text\" required><button>Pin it up</button></form>\n";

    private static WebAnswer FilePage(SimCommands shell, string notices, string user)
    {
        var (text, unread) = shell.Read(notices, user);
        return unread is null or "No such file or directory" ? new(200, BoardPage(Lines(text ?? ""))) : new(500, $"PermissionError: [Errno 13] {unread}: '{notices}'");
    }

    private WebAnswer DatabasePage(Container c, string[] serves)
    {
        var address = DatabaseAddress.Read(serves);
        var link = Connect(c, address);
        if (link.Problem is { } problem) return new(500, "psycopg.OperationalError: " + problem);
        var found = link.Cluster!.Run(address.Name, "SELECT text FROM notices ORDER BY id", address.User);
        return found.Error is { } wrong ? new(500, "psycopg.errors.UndefinedTable: " + wrong) : new(200, BoardPage(found.Rows.Select(r => r[0] ?? "None")));
    }

    private WebAnswer PinUp(Container c, SimCommands shell, string[] serves, string form, string user)
    {
        var text = form.Split('&').Select(f => f.Split('=', 2)).Where(f => f.Length == 2 && f[0] == "text").Select(f => WebUtility.UrlDecode(f[1])).FirstOrDefault() ?? "";
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0) return new(400, "Write something first.\n");
        if (serves[0] == "board-files")
        {
            if (shell.Write(serves[3], text + "\n", user, append: true) is { } why)
                return new(500, (why == "Permission denied" ? "PermissionError: [Errno 13]" : why == "Read-only file system" ? "OSError: [Errno 30]" : "FileNotFoundError: [Errno 2]") + $" {why}: '{serves[3]}'");
        }
        else
        {
            var address = DatabaseAddress.Read(serves);
            var link = Connect(c, address);
            if (link.Problem is { } problem) return new(500, "psycopg.OperationalError: " + problem);
            var ran = link.Cluster!.Run(address.Name, $"INSERT INTO notices (text) VALUES ('{text.Replace("'", "''")}')", address.User);
            if (ran.Error is { } wrong) return new(500, "psycopg.errors.UndefinedTable: " + wrong);
            SaveCluster(link);
        }
        return new(303, "<!doctype html>\n<html lang=en>\n<title>Redirecting...</title>\n<h1>Redirecting...</h1>\n<p>You should be redirected automatically to the target URL: <a href=\"/\">/</a>. If not, click the link.\n", "/");
    }

    private WebAnswer StaticPage(Container c, OpenBox box, SimCommands shell, string root, string path, string method, string client, string user)
    {
        var file = root + Uri.UnescapeDataString(path) + (path.EndsWith('/') ? "index.html" : "");
        var (body, _) = shell.Read(file, user);
        if (box.Inside.Image.Kind != "nginx") return body is null ? new(404, "<!DOCTYPE HTML>\n<html lang=\"en\">\n<h1>Error response</h1>\n<p>Error code: 404</p>\n</html>\n") : new(200, body);
        var exists = box.Machine.Files.ContainsKey(shell.Follow(file));
        var status = body is not null ? 200 : exists || path.EndsWith('/') ? 403 : 404;
        body ??= $"<html>\n<head><title>{(status == 403 ? "403 Forbidden" : "404 Not Found")}</title></head>\n<body>\n<center><h1>{(status == 403 ? "403 Forbidden" : "404 Not Found")}</h1></center>\n<hr><center>nginx/1.31.11</center>\n</body>\n</html>\n";
        var when = machine.Now;
        if (status != 200)
            AddToLog(c, $"{when.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture)} [error] 20#20: *1 "
                + (status == 403 && !exists ? $"directory index of \"{file[..^10]}\" is forbidden" : $"open() \"{file}\" failed ({(status == 403 ? "13: Permission denied" : "2: No such file or directory")})")
                + $", client: {client}, server: localhost, request: \"{method} {path} HTTP/1.1\", host: \"localhost\"\n");
        AddToLog(c, $"{client} - - [{when.ToString("dd/MMM/yyyy:HH:mm:ss", CultureInfo.InvariantCulture)} +0000] \"{method} {path} HTTP/1.1\" {status} {(method == "HEAD" ? 0 : Encoding.UTF8.GetByteCount(body))} \"-\" \"curl/8.5.0\" \"-\"\n");
        return new(status, body);
    }

    /// <summary>Who a container's program runs as, by name. "USER name:group" also sets its first group.</summary>
    private static string RunsAs(ContainerInside place, string given)
    {
        var parts = (given.Length == 0 ? "root" : given).Split(':', 2);
        var user = place.UserNamed(parts[0]);
        if (parts.Length > 1) place.RunAs(user, place.GroupNamed(parts[1]));
        return user;
    }
}
