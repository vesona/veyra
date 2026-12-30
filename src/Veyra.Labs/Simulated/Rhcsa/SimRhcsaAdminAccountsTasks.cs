using System.Globalization;
using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>What the accounts tasks set up, and how they are graded.</summary>
public sealed partial class SimMachine
{
    private bool ApplyAccountsTask(StepSpec step)
    {
        string? Or(string key) => step.Args.GetValueOrDefault(key);
        switch (step.Op)
        {
            case "rhcsa_accounts_group":
                if (FindGroup(step.Args["name"]) is null)
                    SaveGroup(new(step.Args["name"], Or("gid") is { } gid ? int.Parse(gid, CultureInfo.InvariantCulture) : NextId(false, [.. RhcsaGroups().Select(g => g.Gid)], "GID"), []));
                return true;
            case "rhcsa_accounts_user":
            {
                var name = step.Args["name"];
                if (FindUser(name) is not null) return true;
                AddRhcsaUser(name, Or("uid") is { } uid ? int.Parse(uid, CultureInfo.InvariantCulture) : null,
                    (Or("comment") ?? "").Replace('+', ' '), shell: Or("shell") ?? "/bin/bash");
                foreach (var group in (Or("groups") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
                    if (FindGroup(group) is { } found) SaveGroup(found with { Members = [.. found.Members, name] });
                if (Or("password") is { } password) SetPassword(name, password);
                return true;
            }
            case "rhcsa_accounts_homefile":
                Put($"/home/{step.Args["user"]}/{step.Args["file"]}", "Practice data.\n", step.Args["user"], step.Args["user"], "644");
                return true;
            case "rhcsa_accounts_broken":
            {
                var user = step.Args["user"];
                SetPassword(user, step.Args["password"]);
                var entry = FindShadow(user)!;
                SaveShadow(entry with { Hash = "!" + entry.Hash, Expire = 1 });
                SaveUser(FindUser(user)! with { Shell = "/sbin/nologin" });
                return true;
            }
            default:
                return false;
        }
    }

    // An account without a shell of its own gets /bin/sh.
    private bool HasLoginShell(RhcsaUser account) => Text("/etc/shells").Split('\n').Contains(account.Shell.Length > 0 ? account.Shell : "/bin/sh");

    private bool? AccountsHolds(string type, IReadOnlyDictionary<string, string> args)
    {
        string A(string key) => args[key];
        string? Or(string key) => args.GetValueOrDefault(key);
        string Number(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";
        switch (type)
        {
            case "rhcsa_accounts_group":
                return FindGroup(A("name")) is { } group && (Or("gid") is null || Number(group.Gid) == A("gid"));
            case "rhcsa_accounts_account":
                return FindUser(A("name")) is { } account
                    && (Or("uid") is null || Number(account.Uid) == A("uid"))
                    && (Or("comment") is null || account.Gecos == A("comment").Replace('+', ' '))
                    && (Or("home") is null || account.Home == A("home") && Files.GetValueOrDefault(account.Home) is { IsDirectory: true } home && home.Owner == account.Name)
                    && Or("shell") switch
                    {
                        null => true,
                        "nologin" => IsNoLoginShell(account.Shell),
                        "login" => HasLoginShell(account) && Files.GetValueOrDefault(account.Home) is { IsDirectory: true } place && place.Owner == account.Name,
                        var shell => account.Shell == shell,
                    };
            case "rhcsa_accounts_member":
                return FindUser(A("user")) is not null && RhcsaGroupsOf(A("user")).Contains(A("group")) != (Or("member") == "no");
            case "rhcsa_accounts_password":
                return FindUser(A("user")) is not null && PasswordMatches(A("user"), A("password"));
            case "rhcsa_accounts_absent":
                return FindUser(A("user")) is null && !Files.ContainsKey("/home/" + A("user"));
            case "rhcsa_accounts_aging":
                return FindShadow(A("user")) is { } aged && Number(A("field") switch { "min" => aged.Min, "max" => aged.Max, "warn" => aged.Warn, _ => aged.Inactive }) == A("value");
            case "rhcsa_accounts_expires":
                var ends = DateTime.ParseExact(A("date"), "yyyy-MM-dd", CultureInfo.InvariantCulture);
                return FindShadow(A("user"))?.Expire is { } stored && (stored == (int)(ends - DateTime.UnixEpoch).TotalDays || stored == StoredDay(ends));
            case "rhcsa_accounts_mustchange":
                return FindShadow(A("user"))?.Changed == 0;
            case "rhcsa_accounts_locked":
                return FindUser(A("user")) is { } blocked && FindShadow(A("user")) is { } closed && (Or("whole") != "yes" && closed.Hash.StartsWith('!') || closed.Expire <= Today || IsNoLoginShell(blocked.Shell));
            case "rhcsa_accounts_login":
                return FindUser(A("user")) is { } person && PasswordMatches(A("user"), A("password")) && HasLoginShell(person)
                    && FindShadow(A("user")) is { Changed: not 0 } dates && !(dates.Expire <= Today);
            case "rhcsa_accounts_logindefs":
                return LoginDef(A("key")) == A("value");
            case "rhcsa_accounts_file":
                return Files.GetValueOrDefault(A("path")) is { IsDirectory: false } file && (Or("owner") is null || file.Owner == A("owner"));
            case "rhcsa_accounts_sudo":
            {
                if (FindUser(A("user")) is null) return false;
                if (Or("command") is null) return SudoGrants(A("user")).Count == 0;
                var command = A("command").Replace('+', ' ');
                var rule = SudoDecision(A("user"), command);
                var allowed = rule is { Denied: false };
                if (Or("allowed") == "no") return !allowed;
                // Whether a password is asked is that of the rule which decides about this command.
                return allowed && Or("nopasswd") switch { "yes" => rule!.NoPassword, "no" => !rule!.NoPassword, _ => true };
            }
            case "rhcsa_accounts_sudo_only":
                var given = A("commands").Replace('+', ' ').Split(',');
                return SudoGrants(A("user")).Where(g => !g.Denied).All(g => given.Contains(UsrPath(Or("exact") == "yes" ? g.Command : g.Command.Split(' ')[0])));
            case "rhcsa_accounts_sudo_group":
            {
                // A member nobody named: the rule has to be the group's, not one for a single person.
                const string Probe = "veyraprobe";
                if (FindGroup(A("group")) is not { } shared) return false;
                SaveGroup(shared with { Members = [.. shared.Members, Probe] });
                var decided = SudoDecision(Probe, A("command").Replace('+', ' '));
                SaveGroup(shared);
                return decided is { Denied: false } && decided.NoPassword != (Or("nopasswd") == "no");
            }
            case "rhcsa_accounts_sudoers":
                if (Or("main") == "unchanged" && Text(SudoersPath) != ShippedSudoers) return false;
                return SudoFiles().Contains(SudoersPath) && SudoFiles().All(p => SudoMistakes(p, Files[p].Content).Count == 0
                    && (Files[p].Mode & Octal("022")) == 0 && Files[p].Owner == "root");
            case "rhcsa_accounts_umask_new":
            {
                // The files may ask who logs in, so the new account has to exist for a moment.
                const string Newcomer = "veyraprobe";
                SaveUser(new(Newcomer, 59999, 59999, "", "/home/" + Newcomer, "/bin/bash"));
                var newcomers = LoginUmask(Newcomer, from: "/etc/skel");
                RemoveUserLines(Newcomer);
                return Convert.ToString(newcomers, 8).PadLeft(4, '0') == A("value");
            }
            case "rhcsa_accounts_umask":
                return FindUser(A("user")) is { } login && !IsNoLoginShell(login.Shell)
                    && Convert.ToString(Or("shell") == "plain" ? PlainUmask(A("user"), PamUmask(A("user"))) : LoginUmask(A("user")), 8).PadLeft(4, '0') == A("value");
            default:
                return null;
        }
    }
}
