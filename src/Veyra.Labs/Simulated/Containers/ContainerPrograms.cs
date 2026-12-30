using System.Text;

namespace Veyra.Labs.Simulated;

/// <summary>The commands of a container that are not the server's own: its shell, its accounts, its packages and its servers.</summary>
public sealed partial class SimCommands
{
    private const string StaysRunning = "The simulated server stopped this: the program goes on running, so nothing after it would ever start.\n";

    /// <summary>Runs a command inside a container, or gives back null when the server's own command does the same.</summary>
    private Result? Boxed(ref string command, List<string> args, string stdin, string user)
    {
        var place = machine.Inside!;
        _venv = VenvOf(machine, Setting("PATH"), command);
        if (_venv is not null) command = command[(command.LastIndexOf('/') + 1)..];
        else if (command.Contains('/'))
        {
            var name = command[(command.LastIndexOf('/') + 1)..];
            if (machine.Files.TryGetValue(Follow(Full(command)), out var file) && !file.IsDirectory && file.Content.Length > 0) return BoxedScript(command, file, args, stdin, user);
            if (command is not ("/docker-entrypoint.sh" or "/hello") && !ContainerInside.ProgramFolders.Contains(command[..^name.Length]) || !place.HasProgram(machine, name)) return Fail($"sh: {(place.Image.Alpine ? "" : "1: ")}{command}: not found", 127);
            command = name;
        }
        if (_venv is null && !place.HasProgram(machine, command)) return new Result("", 127, place.NotFound(command));
        switch (command)
        {
            case "sh" or "bash" or "ash": return BoxedShell(command, args, stdin, user);
            case "env" or "printenv": return BoxedEnvironment(command, args, stdin, user);
            case "id": return BoxedId(args, user);
            case "whoami":
                return place.Users.ContainsKey(user) ? null : Fail(place.Image.Alpine ? $"whoami: unknown uid {user}" : $"whoami: cannot find name for user ID {user}");
            case "su" or "gosu": return BoxedSwitch(command, args, stdin, user);
            case "chown" or "chgrp": return BoxedOwner(command, args, user);
            case "useradd" or "adduser" or "groupadd" or "addgroup": return BoxedAccount(command, args, user);
            case "userdel" or "usermod" or "gpasswd": return Fail($"{command}: the simulated container has useradd, groupadd, adduser and addgroup only");
            case "apt" or "apt-get": return DebianPackages(command, args, user);
            case "apk": return AlpinePackages(args, user);
            case "sleep":
                // Only the command a container was made for keeps it running.
                if (place.MayServe && args is [var time] && (time is "infinity" or "inf" || int.TryParse(time.TrimEnd('s'), out _))) place.Serves = "sleep " + time;
                return null;
            case "tail" when args.Contains("-f") && args.Contains("/dev/null"):
                return Serve("sleep infinity");
            case "ps": return new Result($"PID   USER     TIME  COMMAND\n    1 {place.UserNamed(user),-8} 0:00 {string.Join(' ', place.Container?.Command ?? [])}\n");
            case "wget" or "curl": return BoxedFetch(command, args, user);
            case "ping" or "nc" or "vi" or "less" or "git" or "kill": return Fail($"{command}: the simulated container cannot run {command}");
            case "python" or "python3" or "pip" or "pip3" or "gunicorn" or "waitress-serve" or "flask": return BoxedPython(command, args, user);
            case "nginx": return BoxedNginx(args, user);
            case "docker-entrypoint.sh": return Entrypoint(args, stdin, user);
            case "postgres": return StartPostgres(args, user);
            case "hello": return new Result(HelloWorld);
        }
        return ContainerInside.Postgres.Contains(command) ? PostgresTool(command, args, stdin, user) : null;
    }

    private string? Setting(string name) => _exported.Contains(name) ? _variables.GetValueOrDefault(name) : null;

    // A program that goes on running. Only the one the container was made for may.
    private Result Serve(string what, string said = "")
    {
        if (!machine.Inside!.MayServe) return new Result(said, 1, StaysRunning);
        machine.Inside.Serves = what;
        return new Result(said);
    }

    // ---- the shell ---------------------------------------------------------------------------

    private Result BoxedShell(string shell, List<string> args, string stdin, string user)
    {
        var letters = "";
        while (args.Count > 0 && args[0].StartsWith('-') && args[0].Length > 1) { letters += args[0][1..]; args = args[1..]; }
        if (letters.Contains('c'))
            return args.Count == 0 ? Fail($"{shell}: -c: option requires an argument", 2) : BoxedLines(shell, args[0], args[1..], stdin, user, letters);
        if (args.Count == 0) return stdin.Length == 0 ? new Result("") : BoxedLines(shell, stdin, [], "", user, letters);
        var (text, unread) = Read(Full(args[0]), user);
        return text is null ? Fail($"{shell}: {(machine.Inside!.Image.Alpine ? "can't open" : "0: cannot open")} {args[0]}: {unread}", 2) : BoxedLines(args[0], text, args, stdin, user, letters);
    }

    // A script file of the container, run by its name.
    private Result BoxedScript(string command, SimFile file, List<string> args, string stdin, string user)
    {
        if (!machine.Allows(file, user, 1)) return Fail($"sh: {command}: Permission denied", 126);
        var first = file.Content.Split('\n')[0];
        // Written on Windows, the first line names a program that ends in a carriage return.
        if (first.EndsWith('\r')) return Fail($"exec {command}: no such file or directory", 127);
        if (first.StartsWith("#!", StringComparison.Ordinal))
        {
            var words = first[2..].Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (words.Count > 1 && words[0] == "/usr/bin/env") words.RemoveAt(0);
            if (words.Count == 0 || !machine.Inside!.HasProgram(machine, words[0])) return Fail($"exec {command}: no such file or directory", 127);
            return Execute([NameOf(words[0]), .. words.Skip(1), command, .. args], stdin, user);
        }
        return first.StartsWith("(simulated)", StringComparison.Ordinal) ? Fail($"{command}: the simulated container cannot run this program") : BoxedLines(command, file.Content, [command, .. args], stdin, user, "");
    }

    /// <param name="given">The script's name for $0, then its arguments.</param>
    private Result BoxedLines(string name, string text, List<string> given, string stdin, string user, string letters)
    {
        if (Nesting > MostNested) return Fail("The simulated server stops scripts that call one another this deep.", 2);
        var set = string.Concat(letters.Where("eux".Contains).Select(l => $"set -{l}; "));
        var variables = string.Concat(_exported.Where(n => n is not ("PWD" or "OLDPWD" or "SHLVL" or "_") && _variables.ContainsKey(n)).Select(n => $"export {n}={ShellQuote(_variables[n])}; "));
        var opening = $"BASH_ARGV0={ShellQuote(given.Count > 0 ? given[0] : name)}; {variables}set -- {string.Join(' ', given.Skip(1).Select(ShellQuote))}; {set}";
        var child = new SimCommands(machine) { Interactive = false, Nesting = Nesting + 1, Spent = Spent, Cwd = Cwd, Server = Server };
        var host = new SimScriptHost(machine, child, user, stdin, Spent) { Script = (name, text), Opening = opening };
        var run = host.Run(opening + text);
        return new Result(run.Output, run.Code, run.Error) { Mixed = run.Error.Length > 0 ? host.InOrder : null };
    }

    private Result BoxedEnvironment(string command, List<string> args, string stdin, string user)
    {
        var given = args.TakeWhile(a => a.Contains('=')).ToList();
        if (command == "env" && args.Count > given.Count)
        {
            foreach (var each in given) { _variables[each.Split('=')[0]] = each[(each.IndexOf('=') + 1)..]; _exported.Add(each.Split('=')[0]); }
            return Execute(args[given.Count..], stdin, user);
        }
        if (command == "printenv" && args is [var name]) return Setting(name) is { } value ? new Result(value + "\n") : new Result("", 1);
        return new Result(string.Concat(_exported.Where(_variables.ContainsKey).Select(n => $"{n}={_variables[n]}\n")));
    }

    // ---- accounts ----------------------------------------------------------------------------

    private Result BoxedId(List<string> args, string user)
    {
        var place = machine.Inside!;
        var who = args.FirstOrDefault(a => !a.StartsWith('-')) ?? user;
        if (!place.HasUser(who)) return Fail(place.Image.Alpine ? $"id: unknown user {who}" : $"id: '{who}': no such user");
        string Named(int id, bool known, string name) => known ? $"{id}({name})" : $"{id}";
        var (uid, gid) = (place.UserId(who), place.GroupId(place.FirstGroup(who)));
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } option)
            return option switch
            {
                "-u" => new Result(uid + "\n"), "-g" => new Result(gid + "\n"), "-un" => new Result(who + "\n"), "-gn" => new Result(place.FirstGroup(who) + "\n"),
                "-G" => new Result(string.Join(' ', place.GroupsOf(who).Select(place.GroupId)) + "\n"), "-Gn" or "-nG" => new Result(string.Join(' ', place.GroupsOf(who)) + "\n"),
                _ => Fail($"id: the simulated container has no {option}"),
            };
        return new Result($"uid={Named(uid, place.Users.ContainsKey(who), who)} gid={Named(gid, place.GroupIds.ContainsKey(place.FirstGroup(who)), place.FirstGroup(who))}"
            + $" groups={string.Join(',', place.GroupsOf(who).Select(g => Named(place.GroupId(g), place.GroupIds.ContainsKey(g), g)))}\n");
    }

    private Result BoxedSwitch(string command, List<string> args, string stdin, string user)
    {
        if (user != "root") return Fail(command == "su" ? "su: Authentication failure" : "error: failed switching to user: operation not permitted");
        args = [.. args.Where(a => a is not ("-" or "-l"))];
        // su NAME -s /bin/sh -c "command", in any order; gosu NAME command.
        if (command == "gosu")
            return args.Count < 2 ? Fail("Usage: gosu user-spec command [args]") : !machine.UserExists(args[0]) ? Fail($"error: failed switching to \"{args[0]}\": unable to find user {args[0]}: no matching entries in passwd file")
                : Execute(args[1..], stdin, args[0]);
        string? line = null, who = null;
        for (var i = 0; i < args.Count; i++)
            if (args[i] is "-c" or "-s" && i + 1 < args.Count) line = args[i++] == "-c" ? args[i] : line;
            else if (!args[i].StartsWith('-')) who ??= args[i];
        if (who is null || line is null) return Fail("The simulated container has su NAME -c \"command\"");
        return machine.UserExists(who) ? Execute(["sh", "-c", line], stdin, who) : Fail($"su: user {who} does not exist or the user entry does not contain all the required fields");
    }

    private Result BoxedOwner(string command, List<string> args, string user)
    {
        var place = machine.Inside!;
        var recursive = args.Any(a => a is "--recursive" || a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal) && a.Contains('R'));
        var words = args.Where(a => !a.StartsWith('-')).ToList();
        if (words.Count > 0)
        {
            var parts = words[0].Split(':', 2);
            // A number that has a name here is written as that name, and "name:" stands for the first group of the account.
            if (command == "chgrp") words[0] = place.GroupNamed(words[0]);
            else if (parts.Length == 1) words[0] = place.UserNamed(parts[0]);
            else words[0] = $"{place.UserNamed(parts[0])}:{(parts[1].Length > 0 ? place.GroupNamed(parts[1]) : place.FirstGroup(place.UserNamed(parts[0])))}";
        }
        return Chown(command, words, user, recursive, verbose: false, changes: false);
    }

    /// <summary>useradd and groupadd, Debian's adduser and addgroup, and Alpine's, which share names but not options.</summary>
    private Result BoxedAccount(string command, List<string> args, string user)
    {
        var place = machine.Inside!;
        var (alpine, friendly) = (place.Image.Alpine, command is "adduser" or "addgroup");
        if (user != "root") return Fail(alpine ? $"{command}: permission denied (are you root?)" : friendly ? $"fatal: Only root may add a user or group to the system." : $"{command}: Permission denied.");
        string? id = null, group = null, more = null, home = null;
        bool system = false, makeHome = friendly && command == "adduser", ownGroup = false;
        var names = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var (option, value) = args[i].StartsWith("--", StringComparison.Ordinal) && args[i].Split('=', 2) is [var left, var right] ? (left, right) : (args[i], null);
            string? Value() => value ?? (i + 1 < args.Count ? args[++i] : null);
            if (!option.StartsWith('-')) names.Add(option);
            else if (option is "--system" or "-r" or "-S" && !(option == "-r" && friendly)) system = true;
            else if (option is "-u" or "--uid") id = Value();
            else if (option is "-g" or "--gid" && command is "groupadd" or "addgroup") id = Value();
            else if (option is "-g" or "--gid" or "--ingroup" && !(alpine && option == "-g") || option == "-G" && alpine) group = Value();
            else if (option is "-G" or "--groups") more = Value();
            else if (option is "-d" or "--home-dir" or "--home" or "-h") home = Value();
            else if (option is "-s" or "--shell" or "-c" or "--comment" or "--gecos" or "-g") Value();
            else if (option is "-m" or "--create-home") makeHome = true;
            else if (option is "-M" or "--no-create-home" or "-H") makeHome = false;
            else if (option is "--group" or "-U" or "--user-group") ownGroup = true;
            else if (option is "-D" or "--disabled-password" or "--disabled-login" or "-N" or "--no-user-group" or "--quiet" or "-q" or "-l" or "--no-log-init") continue;
            // Letters written together, as in -rm or -Dh.
            else if (option.Length > 2 && option[1] != '-' && option[1..].All("rmMUDSHN".Contains)) args.InsertRange(i + 1, option[1..].Select(c => "-" + c));
            else return Fail($"{command}: {(alpine ? "unrecognized option" : "invalid option")}{(option.StartsWith("--", StringComparison.Ordinal) ? $" '{option}'" : $" -- '{option[1..]}'")}", 2);
        }
        if (names.Count is 0 or > 2 || names.Count == 2 && !friendly) return Fail($"Usage: {command} [options] {(command.Contains("group") ? "GROUP" : "LOGIN")}", 2);
        var name = names[0];
        if (names.Count == 2)
        {
            if (!place.Users.ContainsKey(name)) return Fail(alpine ? $"{command}: unknown user {name}" : $"fatal: The user `{name}' does not exist.");
            if (!place.GroupIds.ContainsKey(names[1])) return Fail(alpine ? $"{command}: unknown group {names[1]}" : $"fatal: The group `{names[1]}' does not exist.");
            Join(name, names[1]);
            return Done("");
        }
        if (command is "groupadd" or "addgroup")
        {
            if (place.GroupIds.ContainsKey(name)) return Fail(alpine ? $"addgroup: group '{name}' in use" : friendly ? $"fatal: The group `{name}' already exists." : $"groupadd: group '{name}' already exists", friendly ? 1 : 9);
            if (id is not null && place.GroupIds.ContainsValue(int.Parse(id))) return Fail(alpine ? $"addgroup: gid '{id}' in use" : $"{command}: GID '{id}' already exists", friendly ? 1 : 4);
            place.GroupIds[name] = id is not null ? int.Parse(id) : Free(system);
            return Done("");
        }
        if (place.Users.ContainsKey(name)) return Fail(alpine ? $"adduser: user '{name}' in use" : friendly ? $"fatal: The user `{name}' already exists." : $"useradd: user '{name}' already exists", friendly ? 1 : 9);
        if (id is not null && place.Users.Values.Any(u => u.Id == int.Parse(id))) return Fail(alpine ? $"adduser: uid '{id}' in use" : $"{command}: UID {id} is not unique", friendly ? 1 : 4);
        var first = group is null ? "" : place.GroupNamed(group);
        if (group is not null && !place.GroupIds.ContainsKey(first)) return Fail(alpine ? $"adduser: unknown group {group}" : friendly ? $"fatal: The group `{group}' does not exist." : $"useradd: group '{group}' does not exist", friendly ? 1 : 6);
        foreach (var each in more?.Split(',') ?? [])
            if (!place.GroupIds.ContainsKey(each)) return Fail($"useradd: group '{each}' does not exist", 6);
        var number = id is not null ? int.Parse(id) : Free(system);
        if (group is null)
        {
            // A system account of adduser belongs to nogroup. Everyone else gets a group named after them.
            first = friendly && system && !ownGroup ? "nogroup" : name;
            if (first == name && !place.GroupIds.TryAdd(name, place.GroupIds.ContainsValue(number) ? Free(system) : number) && !friendly)
                return Fail($"useradd: group {name} exists - if you want to add this user to that group, use -g.", 9);
        }
        place.Users[name] = new(number, place.GroupIds[first], home ?? (friendly && system && !alpine ? "/nonexistent" : $"/home/{name}"));
        foreach (var each in more?.Split(',') ?? []) Join(name, each);
        if (makeHome && (!friendly || !system || alpine || home is not null))
        {
            var folder = place.Users[name].Home;
            if (!machine.Files.ContainsKey(folder))
            {
                machine.Put(folder + "/x", "");
                machine.Files.Remove(folder + "/x");
                (machine.Files[folder].Owner, machine.Files[folder].Group, machine.Files[folder].Mode) = (name, first, SimMachine.Octal(alpine ? "2755" : "700"));
            }
        }
        return Done("");

        void Join(string who, string into) => (place.MoreGroups.TryGetValue(who, out var held) ? held : place.MoreGroups[who] = []).Add(into);

        Result Done(string said)
        {
            WriteAccountFiles(machine);
            return new Result(said);
        }

        // System accounts count down from 999 on Debian and up from 100 on Alpine, people up from 1000.
        int Free(bool low)
        {
            var taken = place.Users.Values.Select(u => u.Id).Concat(place.GroupIds.Values).ToHashSet();
            var at = !low ? 1000 : alpine || friendly ? 100 : 999;
            while (taken.Contains(at)) at += low && !alpine && !friendly ? -1 : 1;
            return at;
        }
    }

    // ---- packages ----------------------------------------------------------------------------

    private static readonly Dictionary<string, string[]> RegistryPackages = new(StringComparer.Ordinal)
    {
        ["curl"] = ["curl"], ["wget"] = ["wget"], ["procps"] = ["ps"], ["iputils-ping"] = ["ping"], ["iputils"] = ["ping"], ["git"] = ["git"], ["ca-certificates"] = [], ["tzdata"] = [],
        ["libpq5"] = [], ["libpq-dev"] = [], ["libpq"] = [], ["postgresql-client"] = ["psql", "pg_dump", "pg_restore", "pg_isready"], ["bash"] = ["bash"], ["tini"] = ["tini"],
        ["gcc"] = [], ["build-essential"] = [], ["python3-dev"] = [], ["musl-dev"] = [], ["postgresql-dev"] = [], ["shadow"] = ["useradd", "groupadd"], ["netcat-openbsd"] = ["nc"],
    };

    private Result DebianPackages(string command, List<string> args, string user)
    {
        var words = args.Where(a => !a.StartsWith('-')).ToList();
        if (user != "root") return Fail("E: Could not open lock file /var/lib/dpkg/lock-frontend - open (13: Permission denied)\nE: Unable to acquire the dpkg frontend lock (/var/lib/dpkg/lock-frontend), are you root?", 100);
        const string lists = "/var/lib/apt/lists/deb.debian.org_debian_dists_trixie_main_binary-amd64_Packages";
        switch (words.FirstOrDefault())
        {
            case "update":
                machine.Put(lists, "(simulated) package lists\n");
                machine.Files[lists].Size = 20_000_000;
                return new Result("Get:1 http://deb.debian.org/debian trixie InRelease [140 kB]\nGet:2 http://deb.debian.org/debian trixie/main amd64 Packages [9670 kB]\nReading package lists...\n");
            case "install":
                if (!machine.Files.ContainsKey(lists)) return new Result("Reading package lists...\nBuilding dependency tree...\nReading state information...\n", 100, $"E: Unable to locate package {words.ElementAtOrDefault(1)}\n");
                if (words.Skip(1).FirstOrDefault(w => !RegistryPackages.ContainsKey(w)) is { } unknown)
                    return Fail($"E: Unable to locate package {unknown}\n(The simulated registry has {string.Join(", ", RegistryPackages.Keys.Order(StringComparer.Ordinal))}.)", 100);
                if (!args.Any(a => a is "-y" or "--yes" or "-qy" or "-yq" or "-qqy" or "--assume-yes" or "-yqq")) return new Result("Do you want to continue? [Y/n] Abort.\n", 1);
                InstallPrograms(words.Skip(1));
                return new Result($"Reading package lists...\nBuilding dependency tree...\nReading state information...\nThe following NEW packages will be installed:\n  {string.Join(' ', words.Skip(1))}\n"
                    + string.Concat(words.Skip(1).Select(w => $"Setting up {w} ...\n")));
            case "clean" or "autoremove" or "purge" or "remove" or "upgrade": return new Result("");
            default: return Fail($"E: Invalid operation {words.FirstOrDefault()}", 100);
        }
    }

    private Result AlpinePackages(List<string> args, string user)
    {
        var words = args.Where((a, i) => !a.StartsWith('-') && (i == 0 || args[i - 1] is not ("--virtual" or "-t"))).ToList();
        if (user != "root") return Fail("ERROR: Unable to lock database: Permission denied\nERROR: Failed to open apk database: Permission denied", 99);
        if (words is ["update" or "upgrade" or "del", ..]) return new Result("OK: 9 MiB in 16 packages\n");
        if (words is not ["add", .. var wanted]) return Fail("The simulated container has apk add, apk update and apk del");
        if (wanted.FirstOrDefault(w => !RegistryPackages.ContainsKey(w)) is { } unknown)
            return Fail($"ERROR: unable to select packages:\n  {unknown} (no such package):\n    required by: world[{unknown}]\n(The simulated registry has {string.Join(", ", RegistryPackages.Keys.Order(StringComparer.Ordinal))}.)", wanted.Count);
        InstallPrograms(wanted);
        return new Result(string.Concat(wanted.Select((w, i) => $"({i + 1}/{wanted.Count}) Installing {w}\n")) + "OK: 14 MiB in 24 packages\n");
    }

    private void InstallPrograms(IEnumerable<string> packages)
    {
        foreach (var package in packages)
        {
            machine.Put($"/usr/share/doc/{package}/copyright", $"(simulated) {package}\n");
            machine.Files[$"/usr/share/doc/{package}/copyright"].Size = package is "gcc" or "build-essential" or "git" ? 90_000_000 : 4_000_000;
            foreach (var program in RegistryPackages[package]) machine.Put("/usr/bin/" + program, "", mode: "755");
        }
    }

    // ---- web ---------------------------------------------------------------------------------

    private Result BoxedNginx(List<string> args, string user)
    {
        if (args is ["-v" or "-V"]) return new Result("", 0, "nginx version: nginx/1.31.11\n");
        if (machine.Files.GetValueOrDefault(NginxConfig)?.Content.TrimEnd() != NginxDefault.TrimEnd())
            return Fail("The simulated server runs nginx with the settings its image came with. Put /etc/nginx/conf.d/default.conf back as it was.");
        if (args is ["-t"]) return new Result("", 0, "nginx: the configuration file /etc/nginx/nginx.conf syntax is ok\nnginx: configuration file /etc/nginx/nginx.conf test is successful\n");
        if (user != "root") return Fail($"nginx: [emerg] mkdir() \"/var/cache/nginx/client_temp\" failed (13: Permission denied)");
        // Without "daemon off;" nginx goes to the background, and a container ends with its first program.
        if (!args.Any(a => a.Contains("daemon off", StringComparison.Ordinal))) return new Result("");
        var stamp = machine.Now.ToString("yyyy/MM/dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        return Serve("nginx", $"{stamp} [notice] 1#1: nginx/1.31.11\n{stamp} [notice] 1#1: start worker processes\n");
    }

    private Result Entrypoint(List<string> args, string stdin, string user)
    {
        if (args.Count == 0) return new Result("");
        if (args[0].StartsWith('-') && machine.Inside!.Image.Kind == "postgres") args = ["postgres", .. args];
        if (args[0] != "nginx") return Execute(args, stdin, user);
        var started = Execute(args, stdin, user);
        return started with { Output = "/docker-entrypoint.sh: /docker-entrypoint.d/ is not empty, will attempt to perform configuration\n/docker-entrypoint.sh: Configuration complete; ready for start up\n" + started.Output };
    }

    // wget as busybox has it: wget -qO- URL, wget --spider URL.
    private Result BoxedFetch(string command, List<string> args, string user)
    {
        if (command == "curl") return CurlContainer(args, user)!;
        if (args.FirstOrDefault(a => a.Contains("://", StringComparison.Ordinal) || a.StartsWith("localhost", StringComparison.Ordinal) || a.StartsWith("127.", StringComparison.Ordinal)) is not { } url
            || !Uri.TryCreate(url.Contains("://") ? url : "http://" + url, UriKind.Absolute, out var uri)) return Fail("wget: no URL specified", 2);
        var letters = string.Concat(args.Where(a => a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal)).Select(a => a[1..]));
        var (answer, why) = Ask(uri, "GET", "");
        if (answer is null) return Fail(why == "name" ? $"wget: bad address '{uri.Host}:{uri.Port}'" : $"wget: can't connect to remote host ({uri.Host}): Connection refused");
        if (answer.Status >= 400) return Fail($"wget: server returned error: HTTP/1.1 {answer.Status} {Reason(answer.Status)}");
        return args.Contains("--spider") || !letters.Contains('O') && !args.Any(a => a.StartsWith("--output-document", StringComparison.Ordinal)) || args.Any(a => a is "/dev/null" or "-O/dev/null" or "-qO/dev/null") ? new Result("") : new Result(answer.Body);
    }

    /// <summary>A request from inside this container: to itself, or to another one by its name. Says why when nothing answered.</summary>
    private (WebAnswer? Answer, string Why) Ask(Uri uri, string method, string form)
    {
        if (machine.Inside!.Container is not { } own) return (null, "refused");
        if (uri.Host is "localhost" or "127.0.0.1") return (Server!.AskContainer(own, uri.Port, uri.AbsolutePath, method, form, fromItself: true, "127.0.0.1"), "refused");
        if (Server!.PeerNamed(own, uri.Host) is not { } other) return (null, "name");
        return (Server.AskContainer(other, uri.Port, uri.AbsolutePath, method, form, fromItself: false, Server.AddressOf(own)), "refused");
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK", 303 => "SEE OTHER", 400 => "BAD REQUEST", 403 => "Forbidden", 404 => "NOT FOUND", 405 => "METHOD NOT ALLOWED", 500 => "INTERNAL SERVER ERROR", 503 => "SERVICE UNAVAILABLE", _ => "",
    };
}
