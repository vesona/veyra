using Veyra.Labs.Environments;

namespace Veyra.Labs.Simulated;

/// <summary>A server with the team's Git server, its pipelines and Docker, and a repository with a past.</summary>
public sealed partial class SimMachine
{
    private const string Mira = "Mira Sand <mira@veyra.internal>", Tom = "Tom Hale <tom@veyra.internal>";
    private const string TeamRoot = SimHub.Folder + "/" + TeamGitLab.Repo + ".git";

    /// <summary>The Git server, its one runner, and gh. The learner may push, and has a name for commits.</summary>
    public void InstallTeamGit()
    {
        InstallDocker();
        var shell = new SimCommands(this) { Interactive = false };
        shell.Run("useradd --system --home-dir /srv/git --shell /usr/bin/git-shell git; useradd --create-home --groups docker runner; mkdir -p /srv/git /home/runner/actions-runner/_work/_temp", "root");
        shell.Run($"mkdir -p {TeamRoot}/hub; chown -R git:git /srv/git; chmod 750 /srv/git; chown -R runner:runner /home/runner", "root");
        Put(SimHub.Program, "\u007fELF gh 2.89.0\n");
        Files[SimHub.Program].Mode = Octal("755");
        PutInHome(".gitconfig", $"[user]\n\tname = Student\n\temail = {Learner}@veyra.internal\n[init]\n\tdefaultBranch = main\n");
    }

    private void ApplyTeamGit(StepSpec step)
    {
        InstallTeamGit();
        var team = new TeamRepo(this);
        team.Start(step.Args["story"]);
    }

    /// <summary>Writes the past of the repository: who committed what, and how long ago.</summary>
    private sealed class TeamRepo(SimMachine machine)
    {
        private readonly SimGitRepo _repo = new(machine, TeamRoot, "git", bare: true);
        private DateTimeOffset _now;

        private SimHub Hub => new(machine, TeamRoot) { Pretend = _now };

        private void Ago(double hours) => _now = TimeZoneInfo.ConvertTime(machine.Clock.GetUtcNow(), machine.Clock.LocalTimeZone).AddHours(-hours);

        // A null text takes the file away. ".sh" files may be run.
        private string Commit(string branch, string who, string message, params (string Path, string? Text)[] changes) => CommitOn(branch, _repo.BranchId(branch), who, message, changes);

        private string CommitOn(string branch, string? parent, string who, string message, params (string Path, string? Text)[] changes)
        {
            var files = parent is null ? new(StringComparer.Ordinal) : _repo.Tree(_repo.Commit(parent)!.Tree);
            foreach (var (path, text) in changes)
                if (text is null) files.Remove(path);
                else files[path] = new(path.EndsWith(".sh", StringComparison.Ordinal) ? "100755" : "100644", _repo.Store(text));
            var id = _repo.Save(files, parent is null ? [] : [parent], who, _now, message).Id;
            _repo.Set("refs/heads/" + branch, id + "\n");
            return id;
        }

        private string Text(string branch, string path) => _repo.Blob(_repo.Tree(_repo.Commit(_repo.BranchId(branch)!)!.Tree)[path].Blob);

        // Opens and merges a pull request, with the pipeline that belongs to it.
        private void Merge(string branch, string title, string who)
        {
            var login = who.Split(' ')[0].ToLowerInvariant();
            var pull = Hub.Open(title, "", branch, "main", login);
            Hub.Merge(pull, "merge", who, login);
            _repo.DropRef("refs/heads/" + branch);
        }

        // What the learner did before today.
        private void Before(params string[] lines)
        {
            var shell = new SimCommands(machine) { Interactive = false };
            foreach (var line in lines)
                if (shell.Run(line) is { Code: not 0 } failed) throw new InvalidOperationException($"{line}: {failed.Error}");
        }

        public void Start(string story)
        {
            _repo.Attach("main");
            _repo.Set("config", "[core]\n\trepositoryformatversion = 0\n\tfilemode = true\n\tbare = true\n");
            Ago(24 * 40);
            Commit("main", Mira, "Start page with opening hours and phone numbers", ("README.md", TeamGitLab.Readme), ("site/index.html", TeamGitLab.Index), ("site/hours.html", TeamGitLab.Hours),
                ("site/phones.html", TeamGitLab.Phones), ("site/canteen.html", TeamGitLab.Canteen), ("site/style.css", TeamGitLab.Style), ("site/health.txt", "ok\n"));
            Ago(24 * 33);
            Commit("main", Tom, "Pack the page with a web server", ("Dockerfile", TeamGitLab.Dockerfile), ("deploy.sh", TeamGitLab.Deploy), (".dockerignore", ".git\n.github\ntests\n"));
            Ago(24 * 31);
            Commit("main", Mira, "Check the links before they annoy people", ("tests/check.sh", TeamGitLab.Test));
            SimHub.Create(machine, TeamRoot, "main", ["test"]);
            if (story == "build")
            {
                NoPipeline();
                return;
            }
            Ago(24 * 20);
            CommitOn("pipeline", _repo.BranchId("main"), Tom, "Test every change, and put main live", (TeamGitLab.Workflow, TeamGitLab.Pipeline));
            Merge("pipeline", "Test every change, and put main live", Tom);
            switch (story)
            {
                case "review": Review(); break;
                case "undo": Undo(); break;
                case "lost": Lost(); break;
                case "red": Red(); break;
            }
        }

        private void Branch(string name) => _repo.Set("refs/heads/" + name, _repo.BranchId("main") + "\n");

        // For the checks: a commit that has to stay where it is.
        private void Remember(string name, string commit) => _repo.Set("hub/story-" + name, commit + "\n");

        // ---- the learner's own copy ----

        private SimGitRepo _mine = null!;

        private void Clone()
        {
            Before($"git clone -q {TeamGitLab.Address}");
            _mine = new(machine, TeamGitLab.Folder, Learner);
        }

        // A commit the learner made earlier, on the branch that is checked out.
        private void Mine(string message, params (string Path, string Text)[] changes)
        {
            const string me = $"Student <{Learner}@veyra.internal>";
            var files = _mine.HeadTree;
            foreach (var (path, text) in changes)
            {
                files[path] = new("100644", _mine.Store(text));
                _mine.Write(path, text);
            }
            _mine.Index = files;
            _mine.Stamp = $"{me} {_now.ToUnixTimeSeconds()} {(_now.Offset < TimeSpan.Zero ? "-" : "+")}{_now.Offset:hhmm}";
            _mine.MoveHead(_mine.Save(files, [_mine.HeadId!], me, _now, message).Id, "commit: " + message);
        }

        // ---- the stories ----

        /// <summary>The learner's change is ready, but main has moved on: once in the same lines, once in what a link leads to.</summary>
        private void Review()
        {
            Clone();
            Before("cd start-page && git switch -qc holidays");
            Ago(50);
            Mine("Add the closing days in December", ("site/hours.html", TeamGitLab.Hours.Replace("closed</li>\n</ul>\n", "closed</li>\n<li>24 December to 1 January: closed</li>\n</ul>\n<p>Something urgent? See the <a href=\"phones.html\">phone numbers</a>.</p>\n", StringComparison.Ordinal)));
            Ago(27);
            Branch("saturdays");
            Commit("saturdays", Mira, "Open on Saturday mornings", ("site/hours.html", TeamGitLab.Hours.Replace("<li>Saturday and Sunday: closed</li>", "<li>Saturday: 9:00 to 12:00</li>\n<li>Sunday: closed</li>", StringComparison.Ordinal)));
            Merge("saturdays", "Open on Saturday mornings", Mira);
            Ago(5);
            Branch("contacts");
            Commit("contacts", Tom, "Phone numbers become contacts, with mail addresses", ("site/phones.html", null), ("site/contacts.html", TeamGitLab.Contacts),
                ("site/index.html", TeamGitLab.Index.Replace("phones.html\">Phone numbers", "contacts.html\">Contacts", StringComparison.Ordinal)));
            Merge("contacts", "Phone numbers become contacts", Tom);
        }

        /// <summary>A merged branch has to go again, others have built on it since, and its author wants to finish it later.</summary>
        private void Undo()
        {
            Ago(24 * 6);
            Branch("new-layout");
            Commit("new-layout", Tom, "Cards instead of a list", ("site/index.html", TeamGitLab.IndexInCards), ("site/style.css", TeamGitLab.Style + TeamGitLab.CardStyle));
            Ago(24 * 5);
            Commit("new-layout", Tom, "Dark header", ("site/style.css", TeamGitLab.Style + TeamGitLab.CardStyle + TeamGitLab.HeaderStyle));
            Ago(24 * 4);
            Commit("new-layout", Tom, "A script that sorts the cards", ("site/cards.js", "document.querySelector('.cards').append(...[...document.querySelectorAll('.card')].sort((a, b) => a.textContent.localeCompare(b.textContent)));\n"),
                ("site/index.html", TeamGitLab.IndexInCards.Replace("</body>", "<script src=\"cards.js\"></script>\n</body>", StringComparison.Ordinal)));
            Ago(24 * 3);
            Branch("menu");
            Commit("menu", Mira, "Menu of the week", ("site/canteen.html", TeamGitLab.CanteenWithMenu));
            Remember("before", _repo.BranchId("main")!);
            var tip = _repo.BranchId("new-layout")!;
            Merge("new-layout", "New layout", Tom);
            _repo.Set("refs/heads/new-layout", tip + "\n");
            Ago(24 * 2);
            Merge("menu", "Menu of the week", Mira);
            Ago(26);
            Branch("saturdays");
            Commit("saturdays", Mira, "Open on Saturday mornings", ("site/hours.html", TeamGitLab.Hours.Replace("<li>Saturday and Sunday: closed</li>", "<li>Saturday: 9:00 to 12:00</li>\n<li>Sunday: closed</li>", StringComparison.Ordinal)));
            Merge("saturdays", "Open on Saturday mornings", Mira);
            Remember("main", _repo.BranchId("main")!);
            Clone();
        }

        /// <summary>A forced push has taken three commits out of a shared branch, and the learner has just reset to it.</summary>
        private void Lost()
        {
            Ago(24 * 4);
            Branch("moving-office");
            Commit("moving-office", Tom, "A page for the move", ("site/move.html", TeamGitLab.Move()), ("site/index.html", TeamGitLab.Index.Replace("</ul>", "<li><a href=\"move.html\">We are moving</a></li>\n</ul>", StringComparison.Ordinal)));
            var start = _repo.BranchId("moving-office")!;
            Ago(24 * 3);
            Commit("moving-office", Mira, "Add the packing list", ("site/packing.html", TeamGitLab.Page("Packing list", "<ul>\n<li>Label every box with your room number</li>\n<li>Unplug your screen</li>\n</ul>\n<p><a href=\"move.html\">Back</a></p>\n")), ("site/move.html", TeamGitLab.Move(packing: true)));
            Commit("moving-office", Mira, "Say where to park", ("site/move.html", TeamGitLab.Move(packing: true, parking: true)));
            Clone();
            Before("cd start-page && git switch -q moving-office");
            Ago(30);
            Mine("Add the phone numbers at Harbour Street", ("site/phones.html", TeamGitLab.Phones.Replace("</ul>", "<li>Front desk, Harbour Street: 110</li>\n</ul>", StringComparison.Ordinal)));
            Before("cd start-page && git push -q");
            Ago(20);
            CommitOn("moving-office", start, Tom, "Name the moving company", ("site/move.html", TeamGitLab.Move(company: true)));
            Commit("moving-office", Tom, "We move on 14 March", ("site/move.html", TeamGitLab.Move(company: true, date: true)));
            Remember("tip", _repo.BranchId("moving-office")!);
            Before("cd start-page && git fetch -q && git reset -q --hard origin/moving-office");
            _mine.Write("site/hours.html", TeamGitLab.Hours.Replace("closed</li>\n</ul>", "closed</li>\n<li>14 March: closed, we are moving</li>\n</ul>", StringComparison.Ordinal));
        }

        /// <summary>Nothing has gone live for days, and what stops it changes from step to step.</summary>
        private void Red()
        {
            Ago(24 * 5);
            Branch("three-jobs");
            Commit("three-jobs", Tom, "Build once, in a job of its own", (TeamGitLab.Workflow, TeamGitLab.PipelineInThree));
            Merge("three-jobs", "Build once, in a job of its own", Tom);
            Ago(24 * 4);
            Branch("short-lines");
            Commit("short-lines", Mira, "Also check that every page leads back", ("tests/check.sh", TeamGitLab.Test.Replace("  for target in", "  if [ \"$page\" != index.html ] && ! grep -q 'href=\"index.html\"' \"$page\"; then\n    echo \"$page has no way back to index.html\"\n    bad=1\n  fi\n  for target in", StringComparison.Ordinal)));
            // Saved on a computer that knows no right to run a file.
            var tree = _repo.Tree(_repo.Commit(_repo.BranchId("short-lines")!)!.Tree);
            tree["tests/check.sh"] = tree["tests/check.sh"] with { Mode = "100644" };
            _repo.Set("refs/heads/short-lines", _repo.Save(tree, [_repo.BranchId("main")!], Mira, _now, "Also check that every page leads back").Id + "\n");
            Merge("short-lines", "Also check that every page leads back", Mira);
            Ago(24 * 2);
            Branch("menu");
            Commit("menu", Tom, "Menu of the week", ("site/Menu.html", TeamGitLab.Menu), ("site/canteen.html", TeamGitLab.Canteen.Replace("13:30.</p>", "13:30. <a href=\"menu.html\">This week's menu</a></p>", StringComparison.Ordinal)));
            Merge("menu", "Menu of the week", Tom);
            Ago(22);
            Branch("saturdays");
            Commit("saturdays", Mira, "Open on Saturday mornings", ("site/hours.html", TeamGitLab.Hours.Replace("<li>Saturday and Sunday: closed</li>", "<li>Saturday: 9:00 to 12:00</li>\n<li>Sunday: closed</li>", StringComparison.Ordinal)));
            Merge("saturdays", "Open on Saturday mornings", Mira);
            Clone();
        }

        /// <summary>Everything is there but the pipeline. The page that is live was started by hand.</summary>
        private void NoPipeline()
        {
            Ago(24 * 10);
            Commit("main", Mira, "Open on Saturday mornings", ("site/hours.html", TeamGitLab.Hours.Replace("<li>Saturday and Sunday: closed</li>", "<li>Saturday: 9:00 to 12:00</li>\n<li>Sunday: closed</li>", StringComparison.Ordinal)));
            Clone();
            Before("cd start-page && docker build -q -t start-page:by-hand . && ./deploy.sh start-page:by-hand");
        }
    }
}
