using System.Text;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>What the comparison with a real Rocky 10.3 server found and was then changed in the simulated one.</summary>
[Trait("Category", "Labs")]
public sealed class SimRhcsaCompareTests
{
    // Types the lines at a fresh practice server's terminal as root and returns what was shown.
    private static string AsRoot(params string[] lines)
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        StringBuilder shown = new();
        SimTerminal terminal = new(lab.Machine, 200, 40, s => shown.Append(s), () => { });
        terminal.Write("sudo -i\r");
        shown.Clear();
        foreach (string line in lines)
        {
            terminal.Write(line + "\r");
        }

        return shown.ToString();
    }

    // A root shell on a fresh practice server, for tests that read the exit code and the errors.
    private static SimCommands OnPracticeServer()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        SimCommands shell = new(lab.Machine);
        shell.Run("sudo -i");
        return shell;
    }

    [Fact]
    public void A_script_runs_in_the_folder_it_was_started_from()
    {
        string shown = AsRoot("mkdir /srv/q; cd /srv/q", "echo 'pwd; cat < list; touch made' > a.sh; echo entry > list", "bash a.sh; ls");
        shown.Should().Contain("/srv/q\r\nentry\r\na.sh  list  made");
    }

    [Fact]
    public void A_script_finds_what_was_exported_and_a_path_and_keeps_the_umask()
    {
        string shown = AsRoot("cd /tmp; echo 'echo \"[$A] [$B] $PATH\"; touch new' > a.sh", "export A=1; B=2; umask 077", "bash a.sh; ls -l new");
        shown.Should().Contain("[1] [] /").And.Contain("-rw-------. 1 root root 0 ");
    }

    [Fact]
    public void A_script_can_be_typed_into_a_file_line_by_line()
    {
        string shown = AsRoot("cat <<'E' > hello.sh", "#!/bin/bash", "echo \"Hello $1\"", "E", "chmod +x hello.sh; ./hello.sh Ana");
        shown.Should().Contain("Hello Ana").And.NotContain("event not found");
    }

    [Fact]
    public void Functions_lists_and_sourced_files_last_at_the_prompt()
    {
        string shown = AsRoot("f() { echo \"in $1\"; return 4; }", "f x; echo \"code $?\"", "a=(1 2 3); let y=a[1]*4", "echo ${a[2]} $y",
            "printf 'Z=7\\ncd /etc\\numask 027\\n' > s; . ./s", "echo \"Z is $Z\"; pwd; umask", "if [[ $Z == 7 ]]; then echo seven; fi");
        shown.Should().Contain("in x\r\ncode 4").And.Contain("3 8").And.Contain("Z is 7\r\n/etc\r\n0027").And.Contain("seven");
    }

    [Fact]
    public void A_mistake_in_a_harder_line_is_told_as_at_a_prompt() =>
        AsRoot("{ nosuch; echo ${missing:?not set}; }").Should().Contain("bash: nosuch: command not found\r\nbash: missing: not set");

    [Fact]
    public void Root_is_asked_before_a_file_is_removed_or_replaced()
    {
        string shown = AsRoot("cd /tmp; echo one > a; echo two > b", "cp a b", "n", "cat b", "rm a", "y", "ls a", "\\cp b c; \\cp b c", "rm -f b; ls b");
        shown.Should().Contain("cp: overwrite 'b'? ").And.Contain("\r\ntwo").And.Contain("rm: remove regular file 'a'? ")
            .And.Contain("ls: cannot access 'a': No such file or directory").And.Contain("ls: cannot access 'b': No such file or directory");
    }

    [Fact]
    public void A_new_login_reads_the_login_files_and_an_old_one_does_not()
    {
        string shown = AsRoot("echo \"alias k='echo from-alias'\" >> ~/.bashrc; echo 'export SITE=lab' > /etc/profile.d/site.sh", "k", "echo \"[$SITE]\"", "su -", "k", "echo \"[$SITE]\"");
        shown.Should().Contain("bash: k: command not found").And.Contain("[]").And.Contain("\r\nfrom-alias").And.Contain("[lab]");
    }

    [Fact]
    public void What_is_set_in_one_shell_is_not_there_in_the_next()
    {
        string shown = AsRoot("X=1; export Y=2; alias z='echo z'", "su - student", "echo \"[$X$Y]\"; z", "exit", "echo \"[$X$Y]\"; z", "su student", "echo \"<$X$Y>\"");
        shown.Should().Contain("\r\n[]").And.Contain("bash: z: command not found").And.Contain("\r\n[12]").And.Contain("\r\nz\r\n").And.Contain("\r\n<2>");
    }

    [Fact]
    public void A_script_is_run_by_name_only_from_a_folder_on_the_path()
    {
        string shown = AsRoot("printf '#!/bin/bash\\necho ran\\n' > /usr/local/bin/tool; chmod +x /usr/local/bin/tool", "su - student", "tool", "sudo tool", "sudo /usr/local/bin/tool",
            "PATH=/opt", "tool", "ls");
        shown.Should().Contain("\r\nran\r\n").And.Contain("sudo: tool: command not found").And.Contain("bash: tool: command not found").And.Contain("bash: ls: command not found");
    }

    [Fact]
    public void A_program_can_be_named_with_its_folder()
    {
        string shown = AsRoot("/usr/bin/id -u", "/usr/sbin/useradd pat; /bin/id -un pat", "/usr/bin/useradd kim");
        shown.Should().Contain("\r\n0\r\n").And.Contain("\r\npat\r\n").And.Contain("bash: /usr/bin/useradd: No such file or directory");
    }

    [Fact]
    public void Cron_looks_for_programs_in_two_folders_unless_the_table_says_more()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        SimCommands root = new(lab.Machine);
        root.Run("printf '#!/bin/bash\\necho ran\\n' > /usr/local/bin/tool; chmod +x /usr/local/bin/tool", "root");
        root.Run("printf '@reboot tool > /tmp/short 2>&1\\nPATH=/usr/local/bin:/usr/bin\\n@reboot tool > /tmp/long 2>&1\\n' | crontab -", "root");
        lab.Machine.Reboot();
        root.Run("cat /tmp/short", "root").Output.Should().Contain("tool: command not found");
        root.Run("cat /tmp/long", "root").Output.Should().Be("ran\n");
    }

    [Fact]
    public void A_script_needs_the_right_to_be_run_and_an_interpreter_that_exists()
    {
        string shown = AsRoot("cd /tmp; printf '#!/bin/bash\\necho ran\\n' > s.sh; ./s.sh; echo \"code $?\"", "chmod +x s.sh; ./s.sh",
            "printf '#!/bin/bsh\\necho hi\\n' > b.sh; chmod +x b.sh; ./b.sh; echo \"code $?\"");
        shown.Should().Contain("bash: ./s.sh: Permission denied\r\ncode 126").And.Contain("\r\nran\r\n")
            .And.Contain("bash: ./b.sh: cannot execute: required file not found\r\ncode 127").And.NotContain("\r\nhi\r\n");
    }

    [Fact]
    public void A_mistake_in_a_script_names_the_script_and_the_line()
    {
        string shown = AsRoot("cd /tmp; printf '#!/bin/bash\\nif [ $1 -gt 5 ]; then echo big; fi\\n' > n.sh; bash n.sh abc",
            "printf '#!/bin/bash\\nif true\\n  echo x\\nfi\\n' > e.sh; bash e.sh");
        shown.Should().Contain("n.sh: line 2: [: abc: integer expression expected")
            .And.Contain("e.sh: line 4: syntax error near unexpected token `fi'\r\ne.sh: line 4: `fi'");
    }

    [Fact]
    public void A_list_inside_a_longer_command_has_one_name_a_line() =>
        AsRoot("mkdir /srv/q; cd /srv/q; touch a b c", "echo \"$(ls)\"").Should().Contain("a\r\nb\r\nc");

    [Fact]
    public void A_service_that_cannot_start_says_why()
    {
        string shown = AsRoot("cd /etc/systemd/system", "printf '[Service]\\nExecStart=/usr/local/bin/none\\n[Install]\\nWantedBy=multi-user.target\\n' > shop.service",
            "systemctl daemon-reload; systemctl start shop; echo \"code $?\"", "systemctl is-failed shop", "systemctl --failed --no-pager", "systemctl status shop --no-pager; echo \"code $?\"",
            "systemctl reset-failed; systemctl is-active shop");
        shown.Should().Contain("status=203/EXEC").And.Contain("\r\nfailed\r\n").And.Contain("shop.service").And.Contain("code 3").And.Contain("\r\ninactive\r\n");
    }

    [Fact]
    public void A_changed_unit_warns_until_the_units_are_read_again()
    {
        const string Warning = "changed on disk. Run 'systemctl daemon-reload' to reload units.";
        string[] make = ["printf '[Service]\\nExecStart=/usr/bin/sleep 900\\n' > /etc/systemd/system/shop.service; systemctl daemon-reload; systemctl start shop", "sed -i 's/900/800/' /etc/systemd/system/shop.service"];
        AsRoot([.. make, "systemctl restart shop"]).Should().Contain(Warning);
        AsRoot([.. make, "systemctl daemon-reload; systemctl restart shop"]).Should().NotContain(Warning);
    }

    [Fact]
    public void An_unknown_verb_gets_a_suggestion_and_a_unit_that_is_not_there_is_named()
    {
        string shown = AsRoot("systemctl strat sshd", "systemctl start nosuch; echo \"code $?\"", "systemctl enable nosuch");
        shown.Should().Contain("Unknown command verb 'strat', did you mean 'start'?").And.Contain("Failed to start nosuch.service: Unit nosuch.service not found.\r\ncode 5")
            .And.Contain("Unit nosuch.service does not exist");
    }

    [Fact]
    public void Sudo_and_the_account_commands_refuse_as_the_real_ones_do()
    {
        string shown = AsRoot("usermod nosuch; echo \"code $?\"", "useradd -s /bin/nosh ana; echo \"code $?\"", "useradd 9lives; echo \"code $?\"", "useradd 12345; echo \"code $?\"");
        shown.Should().Contain("usermod: user 'nosuch' does not exist\r\ncode 6").And.Contain("useradd: Warning: missing or non-executable shell '/bin/nosh'\r\ncode 0")
            .And.Contain("useradd: invalid user name '12345'");
        AsRoot("id 9lives; useradd 9lives; id 9lives").Should().Contain("uid=1001(9lives)");
    }

    [Fact]
    public void A_mistake_in_a_sudo_file_is_pointed_at() =>
        AsRoot("echo 'student ALL=(ALL ALL' > /etc/sudoers.d/student", "visudo -cf /etc/sudoers.d/student").Should().Contain("syntax error").And.Contain("^");

    [Fact]
    public void Folders_and_files_have_the_labels_the_policy_gives_them()
    {
        string shown = AsRoot("matchpathcon /etc/hosts /var/www/html/a /srv/www/html /home/student/.ssh /var/log/messages");
        shown.Should().Contain("net_conf_t").And.Contain("httpd_sys_content_t").And.Contain("ssh_home_t").And.Contain("var_log_t");
    }

    [Fact]
    public void Truncate_makes_a_file_of_any_size()
    {
        string shown = AsRoot("cd /tmp; truncate -s 5M big; stat -c %s big; truncate -s +1K big; stat -c %s big", "truncate -s abc big", "echo hello > small; truncate -s 2 small; cat small; echo");
        shown.Should().Contain("5242880\r\n5243904").And.Contain("truncate: Invalid number: ‘abc’").And.Contain("he\r\n");
    }

    [Fact]
    public void Agreeing_to_remove_a_protected_file_asks_once()
    {
        string shown = AsRoot("su - student", "rm /etc/hosts", "y", "echo next");
        shown.Split("rm: remove write-protected regular file '/etc/hosts'?").Should().HaveCount(2);
        shown.Should().Contain("rm: cannot remove '/etc/hosts': Permission denied").And.Contain("\r\nnext\r\n");
    }

    [Theory]
    [InlineData("echo 'Lisen 82' >> /etc/httpd/conf/httpd.conf", "Invalid command 'Lisen', perhaps misspelled")]
    [InlineData("sed -i 's,^DocumentRoot.*,DocumentRoot \"/srv/none\",' /etc/httpd/conf/httpd.conf", "DocumentRoot '/srv/none' is not a directory, or is not readable")]
    [InlineData("sed -i '0,/<.Directory>/{/<.Directory>/d}' /etc/httpd/conf/httpd.conf", "<Directory> was not closed.")]
    [InlineData("echo 'Listen eighty' > /etc/httpd/conf.d/port.conf", "Port must be specified")]
    public void A_web_server_with_a_wrong_file_does_not_start(string mistake, string said)
    {
        string shown = AsRoot("dnf -y install httpd", "systemctl start httpd; httpd -t", mistake, "systemctl reload httpd; systemctl is-active httpd", "httpd -t; echo \"code $?\"",
            "systemctl restart httpd; echo \"ended $?\"", "systemctl is-active httpd", "journalctl -u httpd --no-pager | tail -n 8");
        shown.Should().Contain("Syntax OK").And.Contain("Job for httpd.service failed.\r\n").And.Contain("\r\nactive\r\n").And.Contain("code 1")
            .And.Contain("Job for httpd.service failed because the control process exited with error code.").And.Contain("ended 1").And.Contain("\r\nfailed\r\n");
        shown.Split(said).Length.Should().BeGreaterThan(2, "httpd -t and the journal both name the mistake");
    }

    [Fact]
    public void Tuned_adm_starts_its_service_when_a_profile_is_chosen()
    {
        string shown = AsRoot("systemctl disable --now tuned", "tuned-adm profile powersave; tuned-adm active", "systemctl is-enabled tuned", "tuned-adm profile | head -n 1");
        shown.Should().Contain("TuneD (re)started.").And.Contain("Current active profile: powersave").And.Contain("\r\ndisabled\r\n").And.Contain("Available profiles:");
    }

    [Fact]
    public void Nmcli_shows_the_fields_that_were_asked_for_in_that_order()
    {
        SimCommands shell = OnPracticeServer();
        shell.Run("nmcli con add type ethernet con-name lab2 ifname enp2s0 ipv4.method manual ipv4.addresses 192.168.50.20/24").Code.Should().Be(0);
        shell.Run("nmcli con mod lab2 connection.autoconnect no ipv6.method manual ipv6.addresses fd00::10/64");
        shell.Run("nmcli -f NAME,AUTOCONNECT con show | grep lab2").Output.Should().MatchRegex(@"\Alab2 +no +\n\z");
        shell.Run("nmcli -g NAME,AUTOCONNECT,TYPE con show | grep lab2").Output.Should().Be("lab2:no:802-3-ethernet\n");
        shell.Run("nmcli -g ipv4.addresses,ipv4.method con show lab2").Output.Should().Be("192.168.50.20/24\nmanual\n");
        shell.Run("nmcli -g ipv6.addresses con show lab2").Output.Should().Be("fd00\\:\\:10/64\n");
        SimCommands.Result wrong = shell.Run("nmcli -f NAME,NOSUCH con show");
        wrong.Code.Should().Be(2);
        wrong.Error.Should().StartWith("Error: invalid field 'NOSUCH'; allowed fields: NAME,UUID,");
    }

    // What real Rocky answered to the examples of the lessons.
    [Theory]
    [InlineData("cp -d l new; readlink new", 0, "f\n", "")]
    [InlineData("cp -P l new; readlink new", 0, "f\n", "")]
    [InlineData("cp -a dl new; readlink new", 0, "d\n", "")]
    [InlineData("cp -rL l new; readlink new", 1, "", "")]
    [InlineData("cp l new; cat new", 0, "hi\n", "")]
    [InlineData("ls b", 0, "b\n", "")]
    [InlineData("ls b/", 2, "", "ls: cannot access 'b/': No such file or directory\n")]
    [InlineData("ls -ld b/", 2, "", "ls: cannot access 'b/': No such file or directory\n")]
    [InlineData("ls -L b", 2, "", "ls: cannot access 'b': No such file or directory\n")]
    [InlineData("ls f/", 2, "", "ls: cannot access 'f/': Not a directory\n")]
    [InlineData("cat f/", 1, "", "cat: f/: Not a directory\n")]
    [InlineData("sha1sum f", 0, "55ca6286e3e4f4fba5d0448333fa99fc5a404a73  f\n", "")]
    [InlineData("sha1sum f > s; echo x >> f; sha1sum -c s", 1, "f: FAILED\n", "sha1sum: WARNING: 1 computed checksum did NOT match\n")]
    public void Links_and_checksums_answer_as_on_real_rocky(string line, int code, string output, string error)
    {
        SimCommands shell = OnPracticeServer();
        shell.Run("mkdir /root/p; cd /root/p; echo hi > f; mkdir d; ln -s f l; ln -s d dl; ln -s nowhere b");
        SimCommands.Result said = shell.Run(line);
        said.Code.Should().Be(code);
        said.Output.Should().Be(output);
        said.Error.Should().Be(error);
    }

    [Fact]
    public void A_unit_in_the_local_folder_works_like_any_other()
    {
        SimCommands shell = OnPracticeServer();
        const string File = "/usr/local/lib/systemd/system/q.service";
        shell.Run($"mkdir -p /usr/local/lib/systemd/system; printf '[Unit]\\nDescription=Q\\n[Service]\\nExecStart=/usr/bin/sleep 900\\n[Install]\\nWantedBy=multi-user.target\\n' > {File}; systemctl daemon-reload");
        shell.Run("systemctl enable --now q").Error.Should().Be($"Created symlink '/etc/systemd/system/multi-user.target.wants/q.service' → '{File}'.\n");
        shell.Run("systemctl is-active q").Output.Should().Be("active\n");
        shell.Run("systemctl cat q").Output.Should().StartWith($"# {File}\n[Unit]\n");
        shell.Run("systemctl status q").Output.Should().Contain($"Loaded: loaded ({File}; enabled; preset: disabled)");
    }

    [Fact]
    public void The_web_server_writes_down_who_asked_and_why_a_page_was_refused()
    {
        SimCommands shell = OnPracticeServer();
        shell.Run("dnf -y -q install httpd; systemctl start httpd; echo hi > /var/www/html/a.html; echo hi > /root/h.html; mv /root/h.html /var/www/html/; echo hi > /var/www/html/m.html; chmod 600 /var/www/html/m.html");
        shell.Run("tail -n 1 /var/log/httpd/error_log").Output.Should().EndWith("AH00094: Command line: '/usr/sbin/httpd -D FOREGROUND'\n");
        shell.Run("for page in a.html h.html m.html nosuch; do curl -s http://localhost/$page; done");

        shell.Run("cut -d' ' -f6-9 /var/log/httpd/access_log").Output.Should().Be("\"GET /a.html HTTP/1.1\" 200\n\"GET /h.html HTTP/1.1\" 403\n\"GET /m.html HTTP/1.1\" 403\n\"GET /nosuch HTTP/1.1\" 404\n");
        shell.Run("tail -n 2 /var/log/httpd/error_log | head -n 1").Output.Should().Contain("[core:error]").And
            .EndWith("AH00035: access to /h.html denied (filesystem path '/var/www/html/h.html') because search permissions are missing on a component of the path\n");
        shell.Run("tail -n 1 /var/log/httpd/error_log").Output.Should().EndWith("AH00132: file permissions deny server access: /var/www/html/m.html\n");
        shell.Run("ls -ld /var/log/httpd").Output.Should().StartWith("drwx------.");
    }

    // What real Rocky answered with the options of a filesystem on a spare disk.
    [Theory]
    [InlineData("-o noexec,nosuid", "rw,nosuid,noexec,relatime,seclabel,attr2,inode64,logbufs=8,logbsize=32k,noquota")]
    [InlineData("-o user", "rw,nosuid,nodev,noexec,relatime,seclabel,attr2,inode64,logbufs=8,logbsize=32k,noquota")]
    [InlineData("-o usrquota,discard", "rw,relatime,seclabel,attr2,discard,inode64,logbufs=8,logbsize=32k,usrquota")]
    [InlineData("-o ro,noatime", "ro,noatime,seclabel,attr2,inode64,logbufs=8,logbsize=32k,noquota")]
    [InlineData("", "rw,relatime,seclabel,attr2,inode64,logbufs=8,logbsize=32k,noquota")]
    public void Findmnt_shows_the_options_a_filesystem_was_mounted_with(string options, string shown)
    {
        SimCommands shell = OnPracticeServer();
        shell.Run($"mkfs.xfs -q /dev/vdb; mkdir /data; mount {options} /dev/vdb /data").Code.Should().Be(0);
        shell.Run("findmnt -no OPTIONS /data").Output.Should().Be(shown + "\n");
        shell.Run("mount | grep /data").Output.Should().Be($"/dev/vdb on /data type xfs ({shown})\n");
    }

    [Fact]
    public void Remount_changes_the_options_of_what_is_mounted()
    {
        SimCommands shell = OnPracticeServer();
        shell.Run("mount -o remount,rw /").Should().Be(new SimCommands.Result(""));
        shell.Run("mount -o remount,rw /boot").Code.Should().Be(0);
        shell.Run("mount -o remount,ro /").Error.Should().StartWith("mount: /: mount point is busy.\n");
        shell.Run("mount -o remount,rw /tmp").Error.Should().StartWith("mount: /tmp: mount point not mounted or bad option.\n");
        shell.Run("mount -o remount,rw /nosuch").Error.Should().StartWith("mount: /nosuch: mount point does not exist.\n");

        shell.Run("mkfs.xfs -q /dev/vdb; mkdir /data; mount /dev/vdb /data; mount -o remount,noexec /data");
        shell.Run("findmnt -no OPTIONS /data").Output.Should().StartWith("rw,noexec,relatime,");
        shell.Run("mount -o remount,nosuch /data").Error.Should().StartWith("mount: /data: fsconfig system call failed: xfs: Unknown parameter 'nosuch'.\n");
        shell.Run("printf '#!/bin/bash\\necho ran\\n' > /data/s.sh; chmod +x /data/s.sh; /data/s.sh").Code.Should().Be(126);
        // Without other options it takes those of /etc/fstab.
        shell.Run("echo '/dev/vdb /data xfs defaults,nodev 0 0' >> /etc/fstab; mount -o remount /data");
        shell.Run("findmnt -no OPTIONS /data").Output.Should().StartWith("rw,nodev,relatime,");
        shell.Run("/data/s.sh").Output.Should().Be("ran\n");
    }

    [Theory]
    [InlineData("touch /data/new", "touch: cannot touch '/data/new': Read-only file system\n")]
    [InlineData("touch /data/x /tmp/x", "touch: cannot touch '/data/x': Read-only file system\n")]
    [InlineData("mkdir /data/d", "mkdir: cannot create directory ‘/data/d’: Read-only file system\n")]
    [InlineData("rm -f /data/x", "rm: cannot remove '/data/x': Read-only file system\n")]
    [InlineData("echo b > /data/x", "bash: /data/x: Read-only file system\n")]
    [InlineData("echo b >> /data/new", "bash: /data/new: Read-only file system\n")]
    [InlineData("chmod 700 /data/x", "chmod: changing permissions of '/data/x': Read-only file system\n")]
    [InlineData("chown student /data/x", "chown: changing ownership of '/data/x': Read-only file system\n")]
    [InlineData("cp /etc/hosts /data/", "cp: cannot create regular file '/data/hosts': Read-only file system\n")]
    [InlineData("ln -s x /data/b", "ln: failed to create symbolic link '/data/b': Read-only file system\n")]
    [InlineData("mv /data/x /data/y", "mv: cannot move '/data/x' to '/data/y': Read-only file system\n")]
    public void Nothing_changes_on_a_filesystem_that_is_mounted_read_only(string line, string error)
    {
        SimCommands shell = OnPracticeServer();
        shell.Run("mkfs.xfs -q /dev/vdb; mkdir /data; mount /dev/vdb /data; echo a > /data/x; mount -o remount,ro /data");
        SimCommands.Result said = shell.Run(line);
        said.Code.Should().Be(1);
        said.Error.Should().Be(error);
        shell.Run("mount -o remount,rw /data; ls /data; cat /data/x").Output.Should().Be("x\na\n");
    }

    [Fact]
    public void A_target_that_does_not_exist_is_refused()
    {
        string shown = AsRoot("systemctl set-default nosuch", "systemctl isolate nosuch; echo \"code $?\"", "systemctl get-default");
        shown.Should().Contain("Failed to set default target: Unit nosuch.target does not exist").And.Contain("Operation refused, unit may not be isolated.").And.Contain("code 4")
            .And.Contain("\r\nmulti-user.target");
    }

    [Theory]
    [InlineData("61 * * * * x", "1: bad minute")]
    [InlineData("nonsense", "0: bad minute")]
    [InlineData("* * * * date", "0: bad day-of-week")]
    [InlineData("0 2 * * 9 x", "1: bad day-of-week")]
    [InlineData("0 2 * * *", "1: bad command")]
    [InlineData("# note\\nabc * * * * x", "2: bad minute")]
    public void Crontab_names_the_line_the_real_one_names(string table, string said) =>
        AsRoot($"printf '{table}\\n' > /tmp/j; crontab /tmp/j").Should().Contain($"\"/tmp/j\":{said}\r\nInvalid crontab file, can't install.");

    [Theory]
    [InlineData("printf 'Tq9-vLm2x\\nTq9-vLm2x\\n' | sudo passwd ann")]
    [InlineData("bash -c 'printf \"Tq9-vLm2x\\nTq9-vLm2x\\n\" | passwd ann'")]
    public void A_password_can_come_through_a_pipe(string line)
    {
        SimCommands shell = OnPracticeServer();
        shell.Run("useradd ann");
        shell.Run(line).Code.Should().Be(0);
        shell.Run("passwd -S ann").Output.Should().StartWith("ann P ");
        shell.Run("bash -c 'echo Tq9-vLm2x | su - ann -c whoami'").Output.Should().Be("ann\n");
    }

    [Fact]
    public void With_noclobber_a_file_is_only_replaced_on_purpose()
    {
        SimCommands shell = OnPracticeServer();
        shell.Run("set -o noclobber; echo a > /tmp/f");
        SimCommands.Result refused = shell.Run("echo b > /tmp/f");
        refused.Code.Should().Be(1);
        refused.Error.Should().Be("bash: /tmp/f: cannot overwrite existing file\n");
        shell.Run("echo c >> /tmp/f; cat /tmp/f; echo d > /dev/null").Output.Should().Be("a\nc\n");
        shell.Run("echo d >| /tmp/f; cat /tmp/f").Output.Should().Be("d\n");
        shell.Run("set +C; echo e > /tmp/f; cat /tmp/f").Output.Should().Be("e\n");
    }

    [Fact]
    public void Read_waits_for_a_line_at_the_prompt()
    {
        SimCommands shell = OnPracticeServer();
        shell.Run("read -p 'Name: ' first rest; echo \"[$first][$rest]\"").Output.Should().BeEmpty();
        shell.Waiting.Should().Be("Name: ");
        shell.Answer("Ann B  Lee").Output.Should().Be("[Ann][B  Lee]\n");
        shell.Run("echo $first").Output.Should().Be("Ann\n");
        shell.Run("read -sp 'Password: ' word");
        shell.Secret.Should().BeTrue();
        shell.Answer("abc");
        shell.Run("echo $word").Output.Should().Be("abc\n");
    }

    [Theory]
    [InlineData("Europe/Berlin", "CET", "CEST")]
    [InlineData("America/New_York", "EST", "EDT")]
    [InlineData("Asia/Dubai", "+04", "+04")]
    [InlineData("Australia/Sydney", "AEDT", "AEST")]
    [InlineData("UTC", "UTC", "UTC")]
    public void A_time_zone_has_its_short_name(string zone, string january, string july)
    {
        SimCommands shell = OnPracticeServer();
        shell.Run($"timedatectl set-timezone {zone}");
        shell.Run("date -d '2027-01-05 12:00' '+%H:%M %Z'; date -d '2027-07-05 12:00' '+%H:%M %Z'").Output.Should().Be($"12:00 {january}\n12:00 {july}\n");
        shell.Run("timedatectl").Output.Should().MatchRegex($@"Time zone: {zone} \((\+04|[A-Z]+), [+-]\d{{4}}\)");
    }

    [Fact]
    public void Without_a_home_folder_a_login_stays_where_it_was()
    {
        SimCommands.Result said = OnPracticeServer().Run("useradd -M nohome; cd /etc; su - nohome -c pwd");
        said.Output.Should().Be("/etc\n");
        said.Error.Should().Be("su: warning: cannot change directory to /home/nohome: No such file or directory\n");
    }

    [Fact]
    public void Security_labels_line_up_in_a_listing()
    {
        SimCommands shell = OnPracticeServer();
        shell.Run("ls -Z /etc/hosts /etc/shadow").Output.Should().Be("system_u:object_r:net_conf_t:s0 /etc/hosts\n  system_u:object_r:shadow_t:s0 /etc/shadow\n");
        shell.Run("ls -lZ /etc/hosts /etc/shadow").Output.Should().Contain("system_u:object_r:shadow_t:s0   ");
    }

    [Fact]
    public void Rsyslog_follows_rules_in_the_old_and_the_new_form()
    {
        SimCommands shell = OnPracticeServer();
        shell.Run("grep -v '^#' /etc/rsyslog.conf | grep -c /var/log").Output.Should().Be("6\n");
        shell.Run("echo 'local3.* /var/log/old.log' > /etc/rsyslog.d/a.conf; echo 'local4.err action(type=\"omfile\" file=\"/var/log/new.log\")' > /etc/rsyslog.d/b.conf; systemctl restart rsyslog");
        shell.Run("logger -p local3.info one; logger -p local4.err two; logger -p local4.info three; logger -p cron.info four");
        shell.Run("true");
        shell.Run("cat /var/log/old.log").Output.Should().EndWith("one\n");
        shell.Run("cat /var/log/new.log").Output.Should().EndWith("two\n").And.NotContain("three");
        shell.Run("cat /var/log/cron").Output.Should().Contain("four\n");
    }

    [Theory]
    [InlineData("tree t", "t\n├── a\n│   ├── lx -> x\n│   └── x\n└── c\n    └── y\n\n3 directories, 3 files\n")]
    [InlineData("tree -L 1 t", "t\n├── a\n└── c\n\n3 directories, 0 files\n")]
    [InlineData("tree -pug --noreport t/c", "[drwxr-xr-x root     root    ]  t/c\n└── [-rw-r--r-- root     root    ]  y\n")]
    [InlineData("tree -P 'x*' -f t", "t\n├── t/a\n│   └── t/a/x\n└── t/c\n\n3 directories, 1 file\n")]
    [InlineData("tree -d t", "t\n├── a\n└── c\n\n3 directories\n")]
    public void Tree_draws_what_the_real_one_draws(string line, string drawn)
    {
        SimCommands shell = OnPracticeServer();
        shell.Run("dnf -y -q install tree; cd /tmp; mkdir -p t/a t/c; touch t/a/x t/c/y; ln -s x t/a/lx");
        shell.Run(line).Output.Should().Be(drawn);
    }

    [Fact]
    public void Shared_memory_is_empty_after_a_restart()
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = RhcsaCatalog.Server });
        SimCommands shell = new(lab.Machine);
        shell.Run("echo a > /dev/shm/x; ls /dev/shm").Output.Should().Be("x\n");
        lab.Machine.Reboot();
        shell.Run("ls -ld /dev/shm; ls /dev/shm").Output.Should().StartWith("drwxrwxrwt").And.NotContain("x\n");
    }

    [Fact]
    public void Semodule_lists_the_modules_of_the_policy()
    {
        SimCommands shell = OnPracticeServer();
        shell.Run("semodule -l | wc -l").Output.Should().Be("365\n");
        shell.Run("semodule -l | head -2").Output.Should().Be("abrt\naccountsd\n");
        shell.Run("semodule -r nosuch").Code.Should().Be(1);
    }
}
