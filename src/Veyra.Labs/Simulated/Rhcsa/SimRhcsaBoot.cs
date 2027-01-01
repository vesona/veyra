using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>
/// Starting the practice server: the boot loader's settings, and getting back in when the root password is lost. The
/// screens follow what a real Rocky Linux 10.3 shows. The boot menu and its editor are drawn by SimTerminalBootMenu.cs;
/// here their steps are lines, which is how checks and tests go through a start.
/// </summary>
public sealed partial class SimMachine
{
    internal const string GrubDefault = "/etc/default/grub";
    internal const string GrubConfig = "/boot/grub2/grub.cfg";
    private const string BootEntries = "/boot/loader/entries/";
    private const string KernelCmdline = "/etc/kernel/cmdline";
    internal const string RootPasswordFile = "/var/lib/veyralab/root-password";

    internal const string Kernel = "6.12.0-124.el10.x86_64";
    private const string RootDevice = $"root=UUID={RootUuid} ro";

    private void SetUpBoot()
    {
        const string Args = "console=tty0 console=ttyS0,115200n8 no_timer_check crashkernel=2G-64G:256M,64G-:512M";
        Put(GrubDefault, "GRUB_TIMEOUT=5\nGRUB_DISTRIBUTOR=\"$(sed 's, release .*$,,g' /etc/system-release)\"\nGRUB_DEFAULT=saved\n"
            + $"GRUB_DISABLE_SUBMENU=true\nGRUB_TERMINAL_OUTPUT=\"console\"\nGRUB_CMDLINE_LINUX=\"{Args}\"\nGRUB_DISABLE_RECOVERY=\"true\"\nGRUB_ENABLE_BLSCFG=true\n");
        Put(KernelCmdline, $"{RootDevice} {Args}\n");
        Put($"{BootEntries}veyra-{Kernel}.conf", $"title Rocky Linux ({Kernel}) 10.3 (Red Quartz)\nversion {Kernel}\nlinux /vmlinuz-{Kernel}\ninitrd /initramfs-{Kernel}.img\noptions {RootDevice} {Args}\n", mode: "600");
        Put($"{BootEntries}veyra-0-rescue.conf", $"title Rocky Linux (0-rescue) 10.3 (Red Quartz)\nversion 0-rescue\nlinux /vmlinuz-0-rescue\ninitrd /initramfs-0-rescue.img\noptions {RootDevice} {Args}\n", mode: "600");
        foreach (var name in (string[])[Kernel, "0-rescue"])
        {
            BootFile($"vmlinuz-{name}", 16_579_400, "755");
            BootFile($"initramfs-{name}.img", 73_444_006, "600");
        }
        BootFile($"System.map-{Kernel}", 9_386_231, "644");
        BootFile($"config-{Kernel}", 263_719, "644");
        BootFile($"symvers-{Kernel}.xz", 294_092, "644");
        Files["/boot/efi"] = new SimFile { IsDirectory = true, Mode = Octal("700"), Modified = Now };
        WriteGrubConfig(updateEntries: false);
        Files["/boot/grub2"].Mode = Octal("700");
        // An ordinary user cannot look in here either, so a pattern such as entries/*.conf finds nothing outside of a root shell.
        Files[BootEntries.TrimEnd('/')].Mode = Octal("700");
    }

    // The files the boot loader reads. Only their length is known here.
    private void BootFile(string name, long size, string mode)
    {
        Put("/boot/" + name, "", mode: mode);
        Files["/boot/" + name].Size = size;
    }

    private void BootRecovery()
    {
        Put("/proc/cmdline", $"BOOT_IMAGE=(hd0,gpt2)/vmlinuz-{Kernel} {KernelArgs()}\n", mode: "444");
        // While nobody can become root, the start stops at the boot menu, where the way back in begins.
        // Without its label nobody can read /etc/shadow, so nobody can log in either.
        if (BootStage.Length == 0 && (Files.ContainsKey(RootLockedFile) || SelinuxEnforcing && TypeOf("/etc/shadow") != "shadow_t")) SetBootStage("grub");
    }

    private const string GrubEnvironment = "/boot/grub2/grubenv";

    /// <summary>Which menu entry is started: 0 the kernel, 1 the rescue entry. Recorded; the practice restart does not act on it.</summary>
    internal int DefaultEntry
    {
        get => Files.GetValueOrDefault(GrubEnvironment)?.Content.Contains("rescue", StringComparison.Ordinal) == true ? 1 : 0;
        set => Put(GrubEnvironment, $"# GRUB Environment Block\nsaved_entry=veyra-{(value == 1 ? "0-rescue" : Kernel)}\nboot_success=1\n");
    }

    internal string KernelArgs() => Files.GetValueOrDefault($"{BootEntries}veyra-{Kernel}.conf")?.Content.Split('\n')
        .FirstOrDefault(l => l.StartsWith("options ", StringComparison.Ordinal))?[8..] ?? "";

    internal IEnumerable<string> EntryPaths() => Files.Keys.Where(p => p.StartsWith(BootEntries, StringComparison.Ordinal) && p.EndsWith(".conf", StringComparison.Ordinal)).Order(StringComparer.Ordinal);

    /// <summary>A setting of /etc/default/grub as a shell reads it: with either kind of quotes or none, and the last line wins.</summary>
    internal string GrubValue(string key)
    {
        var found = Regex.Matches(Files.GetValueOrDefault(GrubDefault)?.Content ?? "", $"^{key}=(?:\"([^\"\n]*)\"|'([^'\n]*)'|([^\\s#]*))", RegexOptions.Multiline);
        return found.Count == 0 ? "" : string.Concat(found[^1].Groups.Values.Skip(1).Select(g => g.Value));
    }

    /// <summary>What grub2-mkconfig does: the menu from /etc/default/grub, and with the flag the entries' kernel lines too.</summary>
    internal void WriteGrubConfig(bool updateEntries)
    {
        var timeout = GrubValue("GRUB_TIMEOUT");
        Put(GrubConfig, $"#\n# DO NOT EDIT THIS FILE\n#\n# It is automatically generated by grub2-mkconfig using templates\n# from /etc/grub.d and settings from /etc/default/grub\n#\nset default=\"${{saved_entry}}\"\nset timeout={(timeout.Length > 0 ? timeout : "5")}\ninsmod blscfg\nblscfg\n", mode: "600");
        if (!updateEntries) return;
        var args = string.Join(' ', new[] { GrubValue("GRUB_CMDLINE_LINUX"), GrubValue("GRUB_CMDLINE_LINUX_DEFAULT") }.Where(v => v.Length > 0));
        SetKernelArgs(EntryPaths().ToList(), _ => $"{RootDevice} {args}".TrimEnd());
        Put(KernelCmdline, $"{RootDevice} {args}".TrimEnd() + "\n");
    }

    internal void SetKernelArgs(IReadOnlyList<string> entries, Func<string, string> change)
    {
        foreach (var path in entries)
            Files[path].Content = Regex.Replace(Files[path].Content, "^options (.*)$", m => "options " + change(m.Groups[1].Value), RegexOptions.Multiline);
    }

    private bool ApplyBootTask(StepSpec step)
    {
        switch (step.Op)
        {
            case "rhcsa_systems_lock_root":
                Put(RootLockedFile, "The root password is not known.\n", mode: "600");
                Files.Remove(RootPasswordFile);
                // student may no longer use sudo either.
                Files.Remove("/etc/sudoers.d/student");
                return true;
            case "rhcsa_systems_target":
                SetDefaultTarget(step.Args["target"]);
                return true;
            case "rhcsa_systems_rescue_only":
                SetDefaultTarget("rescue.target");
                SaveShadow(NewShadow("root", "$y$j9T$veyra$nobody-knows-this-password"));
                Files.Remove(RootPasswordFile);
                Reboot();
                Files.Remove("/var/lib/veyralab/boots");
                return true;
            case "rhcsa_systems_grub":
                Files[GrubDefault].Content = Regex.Replace(Files[GrubDefault].Content, "^GRUB_TIMEOUT=.*$", "GRUB_TIMEOUT=" + step.Args["timeout"], RegexOptions.Multiline);
                WriteGrubConfig(updateEntries: false);
                return true;
            case "rhcsa_systems_kernel_arg":
                SetKernelArgs(EntryPaths().ToList(), had => $"{had} {step.Args["arg"]}");
                Put(KernelCmdline, $"{Text(KernelCmdline).Trim()} {step.Args["arg"]}\n");
                return true;
            default:
                return false;
        }
    }

    private bool? BootHolds(string type, IReadOnlyDictionary<string, string> args) => type switch
    {
        "rhcsa_systems_boots" => true,
        "rhcsa_systems_default_target" => DefaultTargetName == args["target"],
        "rhcsa_systems_grub_timeout" => Regex.IsMatch(Files.GetValueOrDefault(GrubConfig)?.Content ?? "", $"^set timeout={args["seconds"]}$", RegexOptions.Multiline)
            && GrubValue("GRUB_TIMEOUT") == args["seconds"],
        "rhcsa_systems_kernel_arg" => EntryPaths().Where(p => !p.Contains("rescue", StringComparison.Ordinal)).All(p => HasArg(p, args["arg"])),
        "rhcsa_systems_no_kernel_arg" => EntryPaths().All(p => !HasArg(p, args["arg"])) && (!args.ContainsKey("later") || !Text(KernelCmdline).Trim().Split(' ').Contains(args["arg"])),
        "rhcsa_systems_root_password" => !Files.ContainsKey(RootLockedFile) && TypeOf("/etc/shadow") == "shadow_t"
            && Regex.IsMatch(Files.GetValueOrDefault("/etc/selinux/config")?.Content ?? "", "^SELINUX=enforcing", RegexOptions.Multiline) && PasswordMatches("root", args["password"]),
        _ => null,
    };

    private bool HasArg(string entry, string arg) => Files[entry].Content.Split('\n')
        .Any(l => l.StartsWith("options ", StringComparison.Ordinal) && l[8..].Split(' ').Contains(arg));
}

public sealed partial class SimCommands
{
    internal static readonly string[] RhcsaBootNames = ["grubby", "grub2-mkconfig", "grub2-editenv", "grub2-set-default", "grub2-install", "dracut", "runlevel", "systemctl", "reboot"];

    /// <summary>In the boot menu and the recovery shells every line, an empty one too, is read by RecoveryLine.</summary>
    internal bool InRecovery => machine.IsRhcsa && machine.BootStage.Split(' ')[0] is "grub" or "grub-edit" or "rd-locked" or "rd-ask" or "rd" or "init" or "rescue-ask";

    /// <summary>What the server's screen shows where the start stopped. Empty when it is up.</summary>
    internal string BootMessage() => !machine.IsRhcsa ? "" : machine.BootStage.Split(' ')[0] is "grub" or "grub-edit" ? GrubMenu()
        : machine.BootStage.StartsWith("rescue-ask ", StringComparison.Ordinal) ? Welcome(machine.BootStage.Split(' ')[1]) : "";

    private const string RescueEntry = "@rescue";

    /// <summary>A terminal draws the boot menu and reads its keys itself. Without one, the menu is text and its keys are typed as lines.</summary>
    internal bool DrawsBootMenu { get; init; }

    internal static readonly string[] BootTitles = [$"Rocky Linux ({SimMachine.Kernel}) 10.3 (Red Quartz)", "Rocky Linux (0-rescue) 10.3 (Red Quartz)"];

    /// <summary>Whether the second entry of the boot menu is the highlighted one.</summary>
    internal bool RescueHighlighted => machine.BootStage.Split(' ').Contains(RescueEntry);

    /// <summary>What the menu's editor shows for an entry.</summary>
    internal static string[] BootLines(SimMachine machine, bool rescue)
    {
        var kernel = rescue ? "0-rescue" : SimMachine.Kernel;
        return ["load_video", "set gfxpayload=keep", "insmod gzio", $"linux ($root)/vmlinuz-{kernel} {machine.KernelArgs()}", $"initrd ($root)/initramfs-{kernel}.img"];
    }

    private string GrubMenu(bool rescue = false) => DrawsBootMenu ? "\n"
        : "\n                           GRUB version 2.12\n\n"
        + $" {(rescue ? ' ' : '*')}{BootTitles[0]}\n {(rescue ? '*' : ' ')}{BootTitles[1]}\n\n"
        + " Press enter to boot the selected OS, 'e' to edit the commands before\n booting or 'c' for a command-line. (Here, type down or up to move.)\n";

    private Result? RhcsaBoot(string command, List<string> args, string stdin, string user)
    {
        if (command == "sudo" && machine.Files.ContainsKey(SimMachine.RootLockedFile))
            return Fail($"{user} is not in the sudoers file.");
        return command switch
        {
            "grubby" => Grubby(args, user),
            "grub2-mkconfig" or "grub-mkconfig" => GrubMkconfig(command, args, user),
            "grub2-editenv" => args.Contains("list") ? user != "root" ? Fail("grub2-editenv: error: cannot open `/boot/grub2/grubenv': Permission denied.")
                : new Result($"saved_entry=veyra-{(machine.DefaultEntry == 1 ? "0-rescue" : SimMachine.Kernel)}\nboot_success=1\n") : Fail("grub2-editenv: the practice server only lists (grub2-editenv list)."),
            "grub2-set-default" => SetDefaultEntry(args, user),
            "grub2-install" => args.Contains("--version") || args.Contains("-V") ? new Result("grub2-install (GRUB) 2.12\n")
                : Fail("grub2-install: the practice server does not reinstall the boot loader."),
            "dracut" => args.Contains("--help") || args.Contains("-h") ? new Result("Usage: /usr/bin/dracut [OPTION]... [<initramfs> [<kernel-version>]]\n")
                : user != "root" ? Fail("dracut[F]: No permission to use a temporary folder. Run dracut as root.") : new Result(""),
            "runlevel" => new Result($"N {(machine.DefaultTargetName == "graphical.target" ? 5 : 3)}\n"),
            _ => null,
        };
    }

    private Result SetDefaultEntry(List<string> args, string user)
    {
        if (user != "root") return Fail("grub2-set-default: error: cannot open `/boot/grub2/grubenv': Permission denied.");
        if (args.Count == 0) return Fail("grub2-set-default: give the number or the title of the entry.");
        machine.DefaultEntry = args[0] == "1" || args[0].Contains("rescue", StringComparison.Ordinal) ? 1 : 0;
        return new Result("");
    }

    private Result Grubby(List<string> args, string user)
    {
        if (user != "root") return Fail("grubby: you must be root to run this");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var parts = args[i].Split('=', 2);
            if (parts[0] is "--default-kernel" or "--default-index") values[parts[0]] = "";
            else if (parts.Length == 2) values[parts[0]] = parts[1];
            else if (i + 1 < args.Count) values[parts[0]] = args[++i];
            else return Fail($"grubby: {args[i]}: missing argument");
        }
        if (values.TryGetValue("--set-default-index", out var index))
        {
            if (index is not ("0" or "1")) return Fail($"The param {index} is incorrect");
            machine.DefaultEntry = index[0] - '0';
            return new Result("");
        }
        if (values.TryGetValue("--set-default", out var kernel))
        {
            var rescue = kernel.EndsWith("vmlinuz-0-rescue", StringComparison.Ordinal);
            if (!rescue && !kernel.EndsWith(SimMachine.Kernel, StringComparison.Ordinal)) return Fail($"The param {kernel} is incorrect");
            machine.DefaultEntry = rescue ? 1 : 0;
            return new Result("");
        }
        if (values.ContainsKey("--default-kernel")) return new Result($"/boot/vmlinuz-{(machine.DefaultEntry == 1 ? "0-rescue" : SimMachine.Kernel)}\n");
        if (values.ContainsKey("--default-index")) return new Result($"{machine.DefaultEntry}\n");
        var named = values.GetValueOrDefault("--info") ?? values.GetValueOrDefault("--update-kernel");
        if (named is null) return Fail("grubby: use --info, --update-kernel or --default-kernel");
        // The first entry is the kernel, the second the rescue one.
        var entries = machine.EntryPaths().OrderBy(p => p.Contains("rescue", StringComparison.Ordinal) ? 1 : 0).Where(p => named == "ALL"
            || (named == "1" || named.EndsWith("vmlinuz-0-rescue", StringComparison.Ordinal)) && p.Contains("rescue", StringComparison.Ordinal)
            || (named is "DEFAULT" or "0" || named.EndsWith(SimMachine.Kernel, StringComparison.Ordinal)) && !p.Contains("rescue", StringComparison.Ordinal)).ToList();
        if (entries.Count == 0) return Fail($"grubby: no kernel found for {named}");
        if (values.ContainsKey("--info"))
        {
            var said = new StringBuilder();
            foreach (var path in entries)
            {
                var lines = machine.Files[path].Content.Split('\n');
                string Field(string key) => lines.FirstOrDefault(l => l.StartsWith(key + " ", StringComparison.Ordinal))?[(key.Length + 1)..] ?? "";
                var options = Field("options").Split(' ').Where(o => !o.StartsWith("root=", StringComparison.Ordinal) && o != "ro");
                said.Append($"index={(path.Contains("rescue", StringComparison.Ordinal) ? 1 : 0)}\nkernel=\"/boot{Field("linux")}\"\nargs=\"ro {string.Join(' ', options)}\"\n"
                    + $"root=\"UUID={SimMachine.RootUuid}\"\ninitrd=\"/boot{Field("initrd")}\"\ntitle=\"{Field("title")}\"\nid=\"{path[(path.LastIndexOf('/') + 1)..^5]}\"\n");
            }
            return new Result(said.ToString());
        }
        var add = values.GetValueOrDefault("--args", "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var remove = values.GetValueOrDefault("--remove-args", "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (add.Length == 0 && remove.Length == 0) return Fail("grubby: give --args or --remove-args with --update-kernel");
        static string Key(string arg) => arg.Split('=')[0];
        machine.SetKernelArgs(entries, had =>
        {
            var now = had.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            now.RemoveAll(o => remove.Any(r => r == o || !r.Contains('=') && Key(o) == r));
            // A setting given again replaces every old value of it, those of several consoles too.
            now.RemoveAll(o => add.Any(a => Key(a) == Key(o)));
            return string.Join(' ', now.Concat(add));
        });
        if (named == "ALL") machine.Put("/etc/kernel/cmdline", machine.Files[entries[^1]].Content.Split("options ")[1].Trim() + "\n");
        return new Result("");
    }

    private Result GrubMkconfig(string command, List<string> args, string user)
    {
        if (command == "grub-mkconfig") return Fail($"bash: {command}: command not found", 127);
        if (user != "root") return Fail("grub2-mkconfig: You must run this as root");
        var at = args.IndexOf("-o");
        var output = at >= 0 && at + 1 < args.Count ? Full(args[at + 1]) : null;
        if (output is null) return new Result($"set timeout={machine.GrubValue("GRUB_TIMEOUT")}\nblscfg\n");
        if (output is not (SimMachine.GrubConfig or "/etc/grub2.cfg"))
            return Fail($"Running `grub2-mkconfig -o {output}' will not change how this server starts. Its menu is {SimMachine.GrubConfig}.");
        machine.WriteGrubConfig(args.Contains("--update-bls-cmdline"));
        return new Result("", 0, "Generating grub configuration file ...\nAdding boot menu entry for UEFI Firmware Settings ...\ndone\n");
    }

    // ---- getting back in ------------------------------------------------------------------------

    // The stage is kept as words: where we are, then what has been done there. The line is taken as typed, so that a
    // password may hold any character.
    private Result RecoveryLine(string line)
    {
        var stage = machine.BootStage.Split(' ').ToList();
        var typed = line.Trim();
        var pieces = typed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var command = pieces.Length > 0 ? pieces[0] : "";
        var args = pieces.Skip(1).ToList();
        bool Has(string flag) => stage.Contains(flag);
        Result At(string said, params string[] add)
        {
            machine.SetBootStage(string.Join(' ', stage.Concat(add.Where(a => !stage.Contains(a)))));
            return new Result(said);
        }
        Result To(string next, string said)
        {
            machine.SetBootStage(next);
            return new Result(said);
        }

        // While passwd waits for the new password, the line is the password, even one that reads like a command.
        if (stage[0] is "rd" or "init" && PasswordLine(stage, typed) is { } answered) return answered;

        switch (stage[0])
        {
            case "grub":
                if (typed.Length == 0 || typed == "boot") return StartedNormally();
                if (typed is "down" or "up") return To(typed == "down" ? $"grub {RescueEntry}" : "grub", GrubMenu(typed == "down"));
                if (typed == "e")
                {
                    return To(Has(RescueEntry) ? $"grub-edit {RescueEntry}" : "grub-edit",
                        $"\n{string.Join('\n', BootLines(machine, Has(RescueEntry)))}\n\n"
                        + "(Type the words to add to the END of the linux line and press Enter. Then type boot, which\n"
                        + "on a real machine is Ctrl+X. esc discards.)\n");
                }
                return new Result("Press e to edit the highlighted entry, or Enter to start it.\n");
            case "grub-edit":
                var rescue = Has(RescueEntry);
                var added = string.Join(' ', stage.Skip(1).Where(w => w != RescueEntry));
                if (typed is "esc" or "ESC") return To("grub", GrubMenu());
                if (typed is not ("boot" or "ctrl-x" or "Ctrl+x" or "Ctrl+X"))
                {
                    if (typed.Length == 0) return new Result("");
                    machine.SetBootStage(rescue ? $"grub-edit {RescueEntry} {typed}" : $"grub-edit {typed}");
                    return new Result($"linux ($root)/vmlinuz-{(rescue ? "0-rescue" : SimMachine.Kernel)} {machine.KernelArgs()} {typed}\n(Type boot to start with this line.)\n");
                }
                var words = added.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                // An installed system's own boot image holds the root account, so its recovery shell asks for the password.
                // The rescue entry's image is a general one and does not.
                if (words.Contains("rd.break"))
                    return To(rescue ? "rd-ask" : "rd-locked", $"... starting Linux ...\n\nGenerating \"/run/initramfs/rdsosreport.txt\"\n\n\n"
                        + "Entering emergency mode. Exit the shell to continue.\nType \"journalctl\" to view system logs.\n\n\n"
                        + (rescue ? "Press Enter for maintenance\n" : "Give root password for maintenance\n") + "(or press Control-D to continue):\n");
                if (words.Any(w => w is "init=/bin/bash" or "init=/bin/sh" or "init=/usr/bin/bash" or "init=/usr/bin/sh"))
                    return To(words.Contains("rw") ? "init rw" : "init", $"... starting Linux ...\nbash-5.2# \n");
                // The last target named is the one that counts.
                var target = words.LastOrDefault(w => w is "rescue" or "single" or "s" or "S" or "emergency" or "1" or "3" or "5" || w.StartsWith("systemd.unit=", StringComparison.Ordinal)) switch
                {
                    null => null, "3" => "multi-user.target", "5" => "graphical.target", "emergency" => "emergency.target",
                    var unit when unit.StartsWith("systemd.unit=", StringComparison.Ordinal) => unit["systemd.unit=".Length..],
                    _ => "rescue.target",
                };
                if (target is not null && !machine.Files.ContainsKey(SimMachine.RootLockedFile)) return StartInto(target, added);
                if (target is "rescue.target" or "emergency.target")
                    return To("grub", "Cannot open access to console, the root account is locked.\nSee sulogin(8) man page for more details.\n" + GrubMenu());
                return StartedNormally();
            case "rd-locked":
                // Control-D goes on with the start, which ends at the menu again while nobody knows the password.
                if (typed.Length == 0 || typed.Equals("ctrl-d", StringComparison.OrdinalIgnoreCase) || typed.Equals("Ctrl+D", StringComparison.OrdinalIgnoreCase))
                    return To("grub", GrubMenu());
                return new Result("Login incorrect\n\nGive root password for maintenance\n(or press Control-D to continue):\n");
            case "rescue-ask": return RescuePassword(line);
            case "rd-ask":
                return To("rd", "sh-5.2# \n");
            case "rd" when !Has("chroot"):
                switch (command)
                {
                    case "mount" when args is ["-o", var o, "/sysroot"] && IsRemountForWriting(o): return At("", "rw");
                    case "mount" when args is ["-o", var o, "/"] && o.Contains("rw", StringComparison.Ordinal):
                        return new Result("", 32, "mount: /: mount point not mounted or bad option.\n");
                    case "mount" when args.Count == 0: return new Result(RootMountLine("/sysroot"));
                    case "chroot" when args is ["/sysroot", ..]:
                        _recoveryShell = null;
                        return At("", "chroot");
                    case "exit" or "logout" or "reboot": return Continue();
                    case "ls" when args.Count == 0: return new Result("bin  dev  etc  proc  run  sys  sysroot  tmp  usr  var\n");
                }
                if (command == "vi") return new Result("", 1, "(In practice, edit after \"chroot /sysroot\", where the server's own files are.)\n");
                // The start-up image has few programs, and the server's own files are under /sysroot in it.
                if (command.Length > 0 && command != ">" && !StartupImagePrograms.Contains(command)) return new Result("", 127, $"sh: {command}: command not found\n");
                return InRecoveryShell(SysrootPath().Replace(typed, "$1/"));
            case "init" or "rd":
                // "remount && passwd && exec init" on one line: what comes before the end of the shell runs first.
                if (LeavesRecovery().Match(typed) is { Success: true } leaves && leaves.Groups[1].Value.Trim() is { Length: > 0 } first)
                {
                    var before = InRecoveryShell(first);
                    if (TypingRecoveryPassword || before.Code != 0 && leaves.Groups[2].Value == "&&") return before;
                    var then = RecoveryLine(leaves.Groups[3].Value);
                    return then with { Output = before.Output + before.Error + then.Output };
                }
                if (_logins.Count > 0) return InRecoveryShell(typed);
                switch (command)
                {
                    case "exec" when stage[0] == "init" && args is ["/sbin/init"] or ["/usr/sbin/init"] or ["/usr/lib/systemd/systemd"]: return Continue();
                    case "/usr/sbin/reboot" or "/sbin/reboot" when stage[0] == "init" && args.Contains("-f"): return Continue();
                    case "exit" or "logout" when stage[0] == "rd":
                        stage.Remove("chroot");
                        return At("exit\n");
                    case "exit":
                        machine.SetBootStage("");
                        return Restarted("Kernel panic - not syncing: Attempted to kill init! exitcode=0x00000000\n(The practice server is switched off and on again.)\n");
                }
                return InRecoveryShell(typed);
            default:
                return To("grub", GrubMenu());
        }
    }

    // The programs of the start-up image that rd.break stops in, apart from those of bash itself.
    private static readonly HashSet<string> StartupImagePrograms = new(StringComparer.Ordinal)
        { "awk", "cat", "cd", "chmod", "chown", "cp", "cut", "echo", "find", "findmnt", "grep", "journalctl", "less", "ln", "ls", "mkdir", "mount", "mv", "pwd", "readlink", "rm", "sed", "sort", "stat", "tail", "tr", "umount", "uname" };

    // The shell that was set up last: the start it belongs to, and whether it is the one inside the chroot.
    private (int Boots, bool Chroot)? _recoveryShell;

    private static bool IsRemountForWriting(string options) => options.Split(',') is var o && o.Contains("remount") && o.Contains("rw");

    private string RootMountLine(string folder) => $"/dev/vda4 on {folder} type xfs ({(machine.BootStage.Split(' ').Contains("rw") ? "rw" : "ro")},relatime,attr2,inode64)\n";

    [GeneratedRegex(@"^(.*?)(;|&&)\s*(exec\s+/\S+|/(?:usr/)?sbin/reboot\s+-f|exit)\s*$")]
    private static partial Regex LeavesRecovery();

    [GeneratedRegex(@"(^|[\s'""=>])/sysroot(?:/|(?=\s|$))")]
    private static partial Regex SysrootPath();

    /// <summary>
    /// A line in a recovery shell, run by root on the server's own files. The shell of init=/bin/bash has read no login file:
    /// its path has no sbin folder and its umask is 0, as on a real Rocky Linux 10.3.
    /// </summary>
    private Result InRecoveryShell(string line)
    {
        var inChroot = machine.BootStage.StartsWith("rd", StringComparison.Ordinal);
        if (_recoveryShell != (machine.Boots, inChroot))
        {
            _recoveryShell = (machine.Boots, inChroot);
            StartShell("root", "su");
            _aliases.Clear();
            SetVariables(new Dictionary<string, string>
            {
                ["PATH"] = inChroot ? "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin" : "/usr/local/bin:/usr/bin",
                ["HOME"] = inChroot ? "/root" : "/", ["TERM"] = "linux",
            }, ["PATH", "HOME", "TERM"]);
            KeepMask("root", inChroot ? SimMachine.Octal("022") : 0);
            Cwd = "/";
        }
        if (line.Length == 0) return new Result("");

        var known = machine.Files.Keys.ToHashSet(StringComparer.Ordinal);
        var accounts = AccountFiles.ToDictionary(f => f, f => machine.Files.GetValueOrDefault(f)?.Content);
        SyncAccountFiles();
        var result = Interpret(line, User);
        // No policy is loaded yet, so a file made here gets no label until the server relabels itself.
        foreach (var (path, file) in machine.Files)
            if (!known.Contains(path) && !path.StartsWith("/var/lib/veyralab/", StringComparison.Ordinal)
                || accounts.TryGetValue(path, out var content) && content != file.Content) file.Label = "unlabeled_t";
        return result;
    }

    private static readonly string[] AccountFiles = ["/etc/passwd", "/etc/shadow", "/etc/group", "/etc/gshadow"];

    /// <summary>What differs in a recovery shell, where neither systemd nor SELinux runs. Null leaves it to the server's usual answer.</summary>
    private Result? RhcsaRecovery(string command, List<string> args, string stdin, string user)
    {
        if (!AtRecoveryShell) return null;
        var stage = machine.BootStage.Split(' ').ToList();
        switch (command)
        {
            case "mount" when args is ["-o", var o, "/"] && IsRemountForWriting(o):
                if (!stage.Contains("rw")) machine.SetBootStage(machine.BootStage + " rw");
                return new Result("");
            case "mount" when args is ["-o", var back, "/"] && back.Split(',') is var words && words.Contains("remount") && words.Contains("ro"):
                machine.SetBootStage(string.Join(' ', stage.Where(s => s != "rw")));
                return new Result("");
            case "mount" when args.Count == 0 && stage[0] == "init":
                return new Result(RootMountLine("/"));
            case "passwd" when user == "root" && args is [] or ["root"]:
                if (machine.RootIsReadOnly) return new Result("New password: \npasswd: Authentication token manipulation error\npasswd: password unchanged\n", 1);
                machine.SetBootStage(machine.BootStage + " pw1");
                return new Result("New password: \n");
            // The same change without the two questions.
            case "passwd" when args.Contains("--stdin") && args.All(a => a is "--stdin" or "root"):
            case "chpasswd" when stdin.StartsWith("root:", StringComparison.Ordinal) && stdin.TrimEnd('\n').IndexOf('\n') < 0:
                if (machine.RootIsReadOnly) return Fail($"{command}: cannot lock /etc/passwd; try again later.");
                ChooseRootPassword(stage, command == "passwd" ? stdin.TrimEnd('\n') : stdin.TrimEnd('\n')["root:".Length..]);
                return new Result("");
            case "getenforce": return new Result("Disabled\n");
            case "sestatus": return new Result("SELinux status:                 disabled\n");
            case "restorecon": return new Result("");
            // -t alone changes one part of a label, and a file written in this shell has none.
            case "chcon" when args is ["-t", _, "/etc/shadow"] && machine.TypeOf("/etc/shadow") == "unlabeled_t":
                return Fail("chcon: can't apply partial context to unlabeled file '/etc/shadow'");
            case "nmcli": return Fail("Error: Could not create NMClient object: Could not connect: No such file or directory.");
            case "reboot" or "poweroff" or "halt" or "shutdown":
                return stage[0] == "rd" ? new Result("Running in chroot, ignoring request.\n") : Fail(NoSystemd);
            case "systemctl" when !args.Any(a => a is "enable" or "disable" or "mask" or "unmask" or "is-enabled" or "get-default" or "set-default" or "cat" or "list-unit-files"):
                return stage[0] == "rd" ? new Result("Running in chroot, ignoring request.\n") : Fail(NoSystemd);
            default: return null;
        }
    }

    private const string NoSystemd = "System has not been booted with systemd as init system (PID 1). Can't operate.\nFailed to connect to system scope bus via local transport: Host is down";

    private void ChooseRootPassword(List<string> stage, string password)
    {
        stage.RemoveAll(s => s.StartsWith("set=", StringComparison.Ordinal));
        machine.SetBootStage(string.Join(' ', stage.Append("set=" + Convert.ToHexString(Encoding.UTF8.GetBytes(password)))));
        // The kernel's own shell runs without a policy, so a file it writes gets no label.
        machine.Files["/etc/shadow"].Label = "unlabeled_t";
    }

    /// <summary>Whether a root shell of the recovery is reading, which edits and runs what the server has.</summary>
    internal bool AtRecoveryShell => InRecovery && machine.BootStage.Split(' ')[0] is "init" or "rd" && !TypingRecoveryPassword;

    /// <summary>Whether that shell has the server's own files at /, so that an editor can open them.</summary>
    internal bool EditsInRecovery => AtRecoveryShell && machine.BootStage.Split(' ') is var stage && (stage[0] == "init" || stage.Contains("chroot"));

    // The two lines that answer passwd's two questions, or nothing when it has not asked. The password is remembered until the second one matches.
    private Result? PasswordLine(List<string> stage, string typed)
    {
        var first = stage.FirstOrDefault(s => s.StartsWith("pw2=", StringComparison.Ordinal));
        if (stage.Remove("pw1"))
        {
            machine.SetBootStage(string.Join(' ', stage.Append("pw2=" + Convert.ToHexString(Encoding.UTF8.GetBytes(typed)))));
            return new Result((typed.Length < 8 ? "BAD PASSWORD: The password is shorter than 8 characters\n" : "") + "Retype new password: \n");
        }
        if (first is null) return null;
        stage.Remove(first);
        if (Encoding.UTF8.GetString(Convert.FromHexString(first[4..])) != typed || typed.Length == 0)
        {
            machine.SetBootStage(string.Join(' ', stage));
            return new Result("Sorry, passwords do not match.\npasswd: Authentication token manipulation error\npasswd: password unchanged\n", 10);
        }
        ChooseRootPassword(stage, typed);
        return new Result("passwd: password updated successfully\n");
    }

    /// <summary>Whether what is typed now is a password at a recovery prompt, which is not shown or remembered.</summary>
    internal bool TypingRecoveryPassword => InRecovery && machine.BootStage.Split(' ') is var stage
        && (stage[0] is "rd-locked" or "rescue-ask" || stage.Any(s => s == "pw1" || s.StartsWith("pw2=", StringComparison.Ordinal)));

    // Leaving the recovery shell: the start goes on, and what was done there now counts, or does not.
    private Result Continue()
    {
        var password = machine.BootStage.Split(' ').FirstOrDefault(s => s.StartsWith("set=", StringComparison.Ordinal));
        var relabel = machine.Files.ContainsKey(SimMachine.AutoRelabel);
        machine.SetBootStage("");
        var said = new StringBuilder("... the start goes on ...\n");
        var locked = machine.Files.ContainsKey(SimMachine.RootLockedFile);
        // A full relabel puts the label back at the start. So does chcon in the recovery shell, for this one file.
        var labelled = relabel || machine.TypeOf("/etc/shadow") == "shadow_t";
        LeaveAll();
        Cwd = $"/home/{SimMachine.Learner}";
        if (password is not null && (labelled || !locked))
        {
            var chosen = Encoding.UTF8.GetString(Convert.FromHexString(password[4..]));
            machine.Put(SimMachine.RootPasswordFile, chosen + "\n", mode: "600");
            // The new password is root's password from now on, so su and ssh take it.
            machine.SetPassword("root", chosen);
            machine.Files.Remove(SimMachine.RootLockedFile);
            if (relabel) said.Append("*** Warning -- SELinux targeted policy relabel is required.\n*** Relabeling could take a very long time.\n... relabeling, then starting again ...\n");
        }
        else if (password is not null)
            machine.Log("kernel", "SELinux: /etc/shadow was written without a label. Logins cannot read it.");
        // A password file without its label is one the started system cannot read, so it refuses it at the login.
        if (password is not null && !labelled && machine.Files.ContainsKey(SimMachine.RootLockedFile))
            said.Append($"\n{machine.Name} login: root\nPassword: \nLogin incorrect\n\n(Nobody can sign in, so the practice server is restarted.)\n");
        return Restarted(said.ToString());
    }

    // Enter at the menu: the machine starts as it would have, with whatever was or was not repaired.
    private Result StartedNormally()
    {
        if (!machine.Files.ContainsKey(SimMachine.RootLockedFile)) return Restarted("... starting Linux ...\n");
        machine.SetBootStage("");
        return new Result($"... {machine.Name} is starting ...\nReconnected. You are logged in as {SimMachine.Learner}.\n");
    }

    // "target" is the one the boot menu named for this start.
    private Result Restarted(string said, string? target = null)
    {
        machine.Reboot(target);
        if (BootMessage().Length > 0) return new Result(said + BootMessage());
        if (machine.BootStage == "emergency") return new Result(said + "You are in emergency mode, on the console as root. Type \"journalctl -xb\" to view\nsystem logs, \"systemctl reboot\" to reboot.\n");
        // The lock is gone, so the machine has started. The learner is at the login again.
        return new Result(said + $"Reconnected. You are logged in as {SimMachine.Learner}.\n");
    }
}
