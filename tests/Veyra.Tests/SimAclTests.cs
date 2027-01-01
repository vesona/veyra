using AwesomeAssertions;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests;

/// <summary>getfacl and setfacl. Every expected text was printed by acl 2.3.2 on Ubuntu 26.04.</summary>
public sealed class SimAclTests
{
    private static SimCommands Server()
    {
        SimCommands shell = new(new SimMachine()) { Interactive = false };
        shell.Run("sudo useradd -m ben; sudo groupadd auditors; mkdir reports; echo draft > reports/q3.txt");
        return shell;
    }

    private static string Said(SimCommands shell, string line)
    {
        SimCommands.Result result = shell.Run(line);
        return result.Output + result.Error;
    }

    private static string Header(string file) => $"# file: {file}\n# owner: student\n# group: student\n";

    [Fact]
    public void An_entry_shows_in_the_list_and_marks_the_name_in_ls()
    {
        SimCommands shell = Server();
        Said(shell, "getfacl reports/q3.txt").Should().Be(Header("reports/q3.txt") + "user::rw-\ngroup::r--\nother::r--\n\n");
        Said(shell, "setfacl -m u:ben:r reports/q3.txt; setfacl -m g:auditors:rw reports/q3.txt").Should().BeEmpty();
        Said(shell, "getfacl reports/q3.txt").Should().Be(Header("reports/q3.txt") + "user::rw-\nuser:ben:r--\ngroup::r--\ngroup:auditors:rw-\nmask::rw-\nother::r--\n\n");
        Said(shell, "ls -l reports").Should().Contain("-rw-rw-r--+ 1 student student");
    }

    [Fact]
    public void Chmod_changes_the_mask_and_the_list_says_what_is_left()
    {
        SimCommands shell = Server();
        shell.Run("setfacl -m g:auditors:rw reports/q3.txt; chmod g-w reports/q3.txt");
        Said(shell, "getfacl -c reports/q3.txt").Should().Be("user::rw-\ngroup::r--\ngroup:auditors:rw-\t#effective:r--\nmask::r--\nother::r--\n\n");
        shell.Run("chmod 600 reports/q3.txt");
        Said(shell, "getfacl -c reports/q3.txt").Should().Be("user::rw-\ngroup::r--\t#effective:---\ngroup:auditors:rw-\t#effective:---\nmask::---\nother::---\n\n");
    }

    [Fact]
    public void Taking_entries_away_keeps_the_mask_until_the_whole_list_goes()
    {
        SimCommands shell = Server();
        shell.Run("setfacl -m u:ben:rwx,g:auditors:rw reports/q3.txt; setfacl -x u:ben reports/q3.txt");
        Said(shell, "getfacl -c reports/q3.txt").Should().Be("user::rw-\ngroup::r--\ngroup:auditors:rw-\nmask::rw-\nother::r--\n\n");
        shell.Run("setfacl -b reports/q3.txt");
        Said(shell, "getfacl -c reports/q3.txt").Should().Be("user::rw-\ngroup::r--\nother::r--\n\n");
        Said(shell, "ls -l reports").Should().Contain("-rw-r--r-- 1");
    }

    [Fact]
    public void A_default_list_is_given_to_what_is_made_in_the_folder()
    {
        SimCommands shell = Server();
        shell.Run("setfacl -d -m u:ben:rx reports");
        Said(shell, "getfacl reports").Should().Be(Header("reports") + "user::rwx\ngroup::r-x\nother::r-x\ndefault:user::rwx\ndefault:user:ben:r-x\ndefault:group::r-x\ndefault:mask::r-x\ndefault:other::r-x\n\n");
        shell.Run("touch reports/q4.txt; mkdir reports/old");
        Said(shell, "getfacl -c reports/q4.txt").Should().Be("user::rw-\nuser:ben:r-x\t#effective:r--\ngroup::r-x\t#effective:r--\nmask::r--\nother::r--\n\n");
        Said(shell, "getfacl -c reports/old").Should().Be("user::rwx\nuser:ben:r-x\ngroup::r-x\nmask::r-x\nother::r-x\ndefault:user::rwx\ndefault:user:ben:r-x\ndefault:group::r-x\ndefault:mask::r-x\ndefault:other::r-x\n\n");
        shell.Run("setfacl -k reports");
        Said(shell, "getfacl -c reports").Should().Be("user::rwx\ngroup::r-x\nother::r-x\n\n");
    }

    [Fact]
    public void A_setgid_folder_shows_its_flags()
    {
        SimCommands shell = Server();
        shell.Run("mkdir s; chmod 2770 s; setfacl -m g:auditors:rwx,d:g:auditors:rwx s; touch s/f");
        Said(shell, "getfacl s/f").Should().Be(Header("s/f") + "user::rw-\ngroup::rwx\t#effective:rw-\ngroup:auditors:rwx\t#effective:rw-\nmask::rw-\nother::---\n\n");
        Said(shell, "getfacl s").Should().StartWith(Header("s") + "# flags: -s-\nuser::rwx\n");
    }

    [Fact]
    public void Copies_and_moves_keep_what_real_ones_keep()
    {
        SimCommands shell = Server();
        shell.Run("setfacl -m u:ben:rx reports/q3.txt; cp reports/q3.txt copy.txt; cp -p reports/q3.txt kept.txt; mv reports/q3.txt moved.txt");
        Said(shell, "getfacl -c copy.txt").Should().Be("user::rw-\ngroup::r-x\nother::r--\n\n");
        string whole = "user::rw-\nuser:ben:r-x\ngroup::r--\nmask::r-x\nother::r--\n\n";
        Said(shell, "getfacl -c kept.txt").Should().Be(whole);
        Said(shell, "getfacl -c moved.txt").Should().Be(whole);
    }

    [Fact]
    public void Access_follows_the_list()
    {
        SimCommands shell = Server();
        shell.Run("chmod 600 reports/q3.txt; setfacl -m u:ben:r reports/q3.txt");
        Said(shell, "sudo -u ben cat /home/student/reports/q3.txt").Should().Contain("Permission denied");
        shell.Run("setfacl -m u:ben:x /home/student");
        Said(shell, "sudo -u ben cat /home/student/reports/q3.txt").Should().Be("draft\n");
        Said(shell, "sudo -u ben sh -c 'echo z >> /home/student/reports/q3.txt'").Should().Contain("Permission denied");
        shell.Run("chmod g-r reports/q3.txt");
        Said(shell, "sudo -u ben cat /home/student/reports/q3.txt").Should().Contain("Permission denied");
    }

    [Theory]
    [InlineData("setfacl -m u:nobodyx:r reports", "setfacl: Option -m: Invalid argument near character 3\n")]
    [InlineData("setfacl -m u:ben:r missing", "setfacl: missing: No such file or directory\n")]
    [InlineData("setfacl -m u:ben reports", "setfacl: Option -m incomplete\n")]
    [InlineData("setfacl -x u:ben:r reports", "setfacl: Option -x: Invalid argument near character 7\n")]
    [InlineData("setfacl -d -m u:ben:r reports/q3.txt", "setfacl: reports/q3.txt: Only directories can have default ACLs\n")]
    [InlineData("setfacl -m u:ben:r /etc/hosts", "setfacl: /etc/hosts: Operation not permitted\n")]
    [InlineData("getfacl nothing", "getfacl: nothing: No such file or directory\n")]
    public void Mistakes_are_said_as_the_real_tools_say_them(string line, string said) => Said(Server(), line).Should().Be(said);

    [Fact]
    public void A_list_survives_a_save()
    {
        SimMachine machine = new();
        SimCommands shell = new(machine) { Interactive = false };
        shell.Run("sudo useradd -m ben; mkdir reports; setfacl -m u:ben:r,d:u:ben:r reports");
        string before = Said(shell, "getfacl reports");
        SimMachine restored = new();
        restored.Import(System.Text.Json.JsonSerializer.Deserialize<SimState>(System.Text.Json.JsonSerializer.Serialize(machine.Export()))!);
        Said(new SimCommands(restored) { Interactive = false }, "getfacl reports").Should().Be(before);
    }
}
