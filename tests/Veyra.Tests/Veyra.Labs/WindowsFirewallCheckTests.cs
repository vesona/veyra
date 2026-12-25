using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>
/// Runs the Windows firewall checks in real PowerShell, with stand-ins for the firewall's commands. Without PowerShell
/// they are skipped.
/// </summary>
public sealed class WindowsFirewallCheckTests
{
    private const string StandIns = """
        function Get-NetConnectionProfile { [pscustomobject]@{ NetworkCategory = 'Private' } }
        function Get-NetFirewallRule { $rules }
        function Get-NetFirewallPortFilter { process { [pscustomobject]@{ Protocol = 'TCP'; LocalPort = $_.Port } } }
        function Get-NetFirewallApplicationFilter { process { [pscustomobject]@{ Program = 'Any' } } }
        function Get-NetFirewallAddressFilter { process { [pscustomobject]@{ RemoteAddress = $_.From } } }

        """;

    private static string Rule(string action, string ports, string from = "Any") =>
        $"[pscustomobject]@{{ Profile = 'Any'; Action = '{action}'; Port = @({ports}); From = '{from}' }}";

    private static void Passes(string type, bool passes, params string[] rules)
    {
        ConditionSpec check = new() { Type = type };
        if (type == "win_port_open")
        {
            check.Args["port"] = "8081";
        }

        string script = StandIns + $"$rules = @({string.Join(", ", rules)})\n" + WindowsCatalog.Instance.Probe(check).Command;

        ProcessStartInfo start = new("pwsh") { RedirectStandardOutput = true };
        foreach (string argument in new[] { "-NoProfile", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
        {
            start.ArgumentList.Add(argument);
        }
        Process process;
        try { process = Process.Start(start)!; }
        catch (Win32Exception) { return; }
        using (process)
        {
            process.StandardOutput.ReadToEnd().Trim().Should().Be(passes ? "True" : "False");
        }
    }

    [Theory]
    [Trait("Category", "Labs")]
    [InlineData("'8081'", true)]
    [InlineData("'8000-9000'", false)]
    [InlineData("'8081', '9000'", false)]
    public void ARuleForThePortAlone_OpensIt(string ports, bool passes) => Passes("win_port_open", passes, Rule("Allow", ports));

    [Theory]
    [Trait("Category", "Labs")]
    [InlineData("Any", false)]
    [InlineData("10.0.0.9", true)]
    public void ABlockRuleForEveryone_ShutsRemotingOut(string from, bool passes) =>
        Passes("win_remoting_reachable", passes, Rule("Allow", "'5985'"), Rule("Block", "'5985'", from));
}
