using System.Text.RegularExpressions;
using Veyra.Labs.Simulated;

namespace Veyra.Labs.Environments;

/// <summary>
/// The staff start page: a small site that three people keep in Git, with a protected main branch and a pipeline. Simulated
/// only, because a real run would need a Git server with pull requests, a runner and Docker on the VM.
/// </summary>
public static class TeamGitLab
{
    public const string Repo = "ops/start-page", Address = "git@" + SimHub.Host + ":" + Repo + ".git", Folder = "/home/" + SimMachine.Learner + "/start-page";
    public const string Workflow = ".github/workflows/page.yml", Port = "8080";

    public const string Dockerfile = "FROM nginx:alpine\nCOPY site/ /usr/share/nginx/html/\n";

    public const string Test = """
        #!/bin/bash
        # Checks the pages before they go live: every page has a title, and every link to a page of ours leads somewhere.
        cd "$(dirname "$0")/../site" || exit 1
        bad=0
        for page in *.html; do
          if ! grep -q '<title>..*</title>' "$page"; then
            echo "$page has no title"
            bad=1
          fi
          for target in $(grep -o 'href="[^":#]*"' "$page" | cut -d'"' -f2); do
            if [ ! -f "$target" ]; then
              echo "$page links to $target, which does not exist"
              bad=1
            fi
          done
        done
        if [ "$bad" -eq 0 ]; then echo "All pages are fine"; fi
        exit "$bad"

        """;

    public const string Deploy = """
        #!/bin/bash
        # Puts an image live as the staff start page: ./deploy.sh IMAGE
        set -e
        image=$1
        if [ -z "$image" ]; then
          echo "Usage: ./deploy.sh IMAGE" >&2
          exit 2
        fi
        docker image inspect "$image" > /dev/null
        docker rm -f start-page
        docker run -d --name start-page --restart unless-stopped -p 8080:80 "$image"

        """;

    public const string Pipeline = """
        name: Start page

        on:
          push:
            branches: [main]
          pull_request:

        jobs:
          test:
            runs-on: self-hosted
            steps:
              - uses: actions/checkout@v4
              - name: Check the pages
                run: ./tests/check.sh

          deploy:
            needs: test
            if: github.event_name == 'push'
            runs-on: self-hosted
            steps:
              - uses: actions/checkout@v4
              - name: Build the image
                run: docker build -t start-page:${{ github.sha }} .
              - name: Put it live
                run: ./deploy.sh start-page:${{ github.sha }}

        """;

    /// <summary>The same, in three jobs. The number of the image goes from one job to the next, which is where it can get lost.</summary>
    public const string PipelineInThree = """
        name: Start page

        on:
          push:
            branches: [main]
          pull_request:

        jobs:
          test:
            runs-on: self-hosted
            steps:
              - uses: actions/checkout@v4
              - name: Check the pages
                run: ./tests/check.sh

          build:
            needs: test
            if: github.event_name == 'push'
            runs-on: self-hosted
            steps:
              - uses: actions/checkout@v4
              - name: Choose a tag
                id: version
                run: echo "tag=$(git rev-parse --short HEAD)" >> "$GITHUB_OUTPUT"
              - name: Build the image
                run: docker build -t "start-page:${{ steps.version.outputs.tag }}" .

          deploy:
            needs: build
            runs-on: self-hosted
            steps:
              - uses: actions/checkout@v4
              - name: Put it live
                run: ./deploy.sh "start-page:${{ needs.build.outputs.tag }}"

        """;

    public static string Page(string title, string body) => $"<!doctype html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n<title>{title}</title>\n<link rel=\"stylesheet\" href=\"style.css\">\n</head>\n<body>\n<h1>{title}</h1>\n{body}</body>\n</html>\n";

    public static readonly string Index = Page("Staff start page", "<ul>\n<li><a href=\"hours.html\">Opening hours</a></li>\n<li><a href=\"phones.html\">Phone numbers</a></li>\n<li><a href=\"canteen.html\">Canteen</a></li>\n</ul>\n");
    public static readonly string Hours = Page("Opening hours", "<ul>\n<li>Monday to Friday: 8:00 to 17:00</li>\n<li>Saturday and Sunday: closed</li>\n</ul>\n<p><a href=\"index.html\">Back</a></p>\n");
    public static readonly string Phones = Page("Phone numbers", "<ul>\n<li>Front desk: 100</li>\n<li>IT: 200</li>\n<li>Building: 300</li>\n</ul>\n<p><a href=\"index.html\">Back</a></p>\n");
    public static readonly string Canteen = Page("Canteen", "<p>Lunch is from 11:30 to 13:30.</p>\n<p><a href=\"index.html\">Back</a></p>\n");
    public static readonly string Contacts = Page("Contacts", "<ul>\n<li>Front desk: 100, desk@veyra.internal</li>\n<li>IT: 200, it@veyra.internal</li>\n<li>Building: 300, building@veyra.internal</li>\n</ul>\n<p><a href=\"index.html\">Back</a></p>\n");
    public static readonly string IndexInCards = Page("Staff start page", "<div class=\"cards\">\n<a class=\"card\" href=\"hours.html\">Opening hours</a>\n<a class=\"card\" href=\"phones.html\">Phone numbers</a>\n<a class=\"card\" href=\"canteen.html\">Canteen</a>\n</div>\n");
    public static readonly string CanteenWithMenu = Page("Canteen", "<p>Lunch is from 11:30 to 13:30.</p>\n<ul>\n<li>Monday: lentil soup</li>\n<li>Tuesday: pasta</li>\n<li>Wednesday: fish pie</li>\n</ul>\n<p><a href=\"index.html\">Back</a></p>\n");
    public static readonly string Menu = Page("Menu of the week", "<ul>\n<li>Monday: lentil soup</li>\n<li>Tuesday: pasta</li>\n<li>Wednesday: fish pie</li>\n</ul>\n<p><a href=\"index.html\">Back</a></p>\n");
    public const string CardStyle = ".cards {\n  display: grid;\n  gap: 1rem;\n}\n.card {\n  padding: 2rem;\n  border: 1px solid #ccc;\n}\n";
    public const string HeaderStyle = "h1 {\n  padding: 1rem;\n  background: #222;\n  color: white;\n}\n";

    /// <summary>The page about the move, with what each person has added to it.</summary>
    public static string Move(bool packing = false, bool parking = false, bool company = false, bool date = false) => Page("We are moving",
        (date ? "<p>We move on 14 March.</p>\n" : "") + "<ul>\n<li>New address: Harbour Street 12</li>\n" + (parking ? "<li>Parking: behind the building, the front desk has the gate code</li>\n" : "")
        + (company ? "<li>Moving company: Brandt, they arrive at 8:00</li>\n" : "") + "</ul>\n" + (packing ? "<p><a href=\"packing.html\">Packing list</a></p>\n" : "") + "<p><a href=\"index.html\">Back</a></p>\n");

    public const string Style = "body {\n  font-family: sans-serif;\n  margin: 2rem;\n}\n";
    public const string Readme = "# Staff start page\n\nThe page everyone sees when they open the browser at work.\n\n- `site/` holds the pages. `health.txt` answers \"ok\", so that a program can ask whether the page is up.\n- `tests/check.sh` checks the pages.\n- `Dockerfile` packs them with a web server.\n- `deploy.sh IMAGE` puts an image live on port 8080.\n\nmain is protected: changes come in through pull requests, and the job `test` has to succeed.\n";
}

public static partial class OperationCatalog
{
    /// <summary>"story" says what has happened in the repository before the learner arrives.</summary>
    public const string InstallTeamGit = "install_team_git";

    private static bool ValidateTeamGit(StepSpec step)
    {
        if (step.Op != InstallTeamGit) return false;
        Arg(step, "story", TeamGitStory());
        return true;
    }

    [GeneratedRegex(@"\A(review|undo|lost|red|build)\z")] private static partial Regex TeamGitStory();
}

public static partial class CheckCatalog
{
    // The checks run on a copy of the server, so they may open, merge and deploy as a colleague would. Each starts in a fresh
    // clone, and what it prints on the way is kept short, since the answer is read from it.
    private const string TeamClone = $"git config --global user.name Check; git config --global user.email check@veyra.internal; rm -rf /tmp/veyra-check; git clone -q {TeamGitLab.Address} /tmp/veyra-check && cd /tmp/veyra-check";
    private const string TeamHub = SimHub.Folder + "/" + TeamGitLab.Repo + ".git/hub";

    private static string Live(string page) => $"curl -s --max-time 5 http://127.0.0.1:{TeamGitLab.Port}/{page}";

    // A colleague's change on a branch of its own, with a pull request.
    private static string Propose(string branch, string change) =>
        $"git switch -q main && git pull -q && git switch -q -c {branch} && {change} && git add -A && git commit -q -m 'Change by {branch}' && git push -q -u origin {branch} >/dev/null 2>&1; gh pr create -t 'Change by {branch}' -b '' >/dev/null 2>&1";

    private static string MergeIt(string branch) => $"gh pr merge {branch} --merge >/dev/null 2>&1 && echo merged || echo refused";

    private static string Added(string page, string text) => $"sed -i 's|</body>|<p>{text}</p></body>|' site/{page}";

    private static CheckProbe? TeamGitProbe(ConditionSpec check)
    {
        static bool Has(string output, params string[] all) => all.All(t => output.Contains(t, StringComparison.Ordinal));
        static bool Lacks(string output, params string[] none) => !none.Any(t => output.Contains(t, StringComparison.Ordinal));
        const string soup = "Soup by the check";
        return check.Type switch
        {
            // ---- the page and the branch, in every story ----
            "team_git_live_is_main" => new($"{TeamClone}; cd site; for f in *; do if [ \"$({Live("$f")})\" = \"$(cat $f)\" ]; then echo same; else echo other; fi; done", o => Has(o, "same") && Lacks(o, "other")),
            // The test as it was first written, so that a test made easier does not count.
            "team_git_pages_good" => new($"{TeamClone}; git show $(git log --format=%h -- tests/check.sh | tail -n 1):tests/check.sh > tests/check.sh; bash tests/check.sh", o => o.Contains("All pages are fine", StringComparison.Ordinal)),

            // ---- a change on the way into a busy main ----
            "team_git_review_both" => new($"{TeamClone}; cat site/hours.html", o => Has(o, "24 December to 1 January: closed", "Saturday: 9:00 to 12:00", "<li>Sunday: closed", "Something urgent?", "href=\"contacts.html\"") && Lacks(o, "Saturday and Sunday", "<<<<<<<", "=======", ">>>>>>>")),
            "team_git_review_colleagues" => new($"{TeamClone}; ls site; cat site/index.html; git log --format='%an: %s'", o =>
                Has(o, "contacts.html", "contacts.html\">Contacts", "Mira Sand: Open on Saturday mornings", "Tom Hale: Phone numbers become contacts") && Lacks(o, "phones.html")),

            // ---- a merge taken back ----
            "team_git_undo_off" => new($"{TeamClone}; b=$(cat {TeamHub}/story-before); for f in index.html style.css; do if [ \"$({Live("$f")})\" = \"$(git show $b:site/$f)\" ]; then echo same; else echo other; fi; done", o => Has(o, "same") && Lacks(o, "other")),
            "team_git_undo_later" => new($"{Live("canteen.html")}; {Live("hours.html")}", o => Has(o, "lentil soup", "Saturday: 9:00 to 12:00")),
            "team_git_undo_history" => new($"{TeamClone}; git merge-base --is-ancestor $(cat {TeamHub}/story-main) main && echo kept; git log --format='%an: %s'", o => Has(o, "kept", "Tom Hale: Cards instead of a list")),
            // Tom adds his repair to his branch and merges it, as he said he would. All of the layout has to come back.
            "team_git_undo_again" => new($"{TeamClone}; grep -q 'class=\"card\"' site/index.html || echo 'off first'; git switch -q new-layout && echo '.card {{ font-size: 2rem; }}' >> site/style.css && git commit -q -a -m 'Bigger text' && git push -q >/dev/null 2>&1; gh pr create -B main -t 'New layout' -b '' >/dev/null 2>&1; {MergeIt("new-layout")}; "
                + "git switch -q main && git pull -q; cat site/index.html site/style.css site/canteen.html site/hours.html; ls site", o => Has(o, "off first", "merged", "class=\"card\"", "background: #222", "font-size: 2rem", "cards.js\"></script>", "cards.js\n", "lentil soup", "Saturday: 9:00 to 12:00")),

            // ---- commits lost to a forced push ----
            "team_git_lost_back" => new($"{TeamClone}; git log --format='%an: %s' origin/moving-office", o =>
                Has(o, "Mira Sand: Add the packing list", "Mira Sand: Say where to park", "Student: Add the phone numbers at Harbour Street")),
            "team_git_lost_whole" => new($"{TeamClone}; git switch -q moving-office; cat site/move.html site/packing.html site/phones.html", o =>
                Has(o, "Parking: behind the building", "Moving company: Brandt", "We move on 14 March", "packing.html\">Packing list", "Label every box", "Harbour Street: 110") && Lacks(o, "<<<<<<<", "=======", ">>>>>>>")),
            "team_git_lost_tom" => new($"{TeamClone}; git merge-base --is-ancestor $(cat {TeamHub}/story-tip) origin/moving-office && echo kept", o => Has(o, "kept")),
            "team_git_lost_own_work" => new($"cat {TeamGitLab.Folder}/site/hours.html", o => Has(o, "14 March: closed, we are moving")),

            // ---- a pipeline that does its work ----
            // Open, a good change waits. Merged, it goes live.
            "team_git_good_goes_live" => new($"{TeamClone}; {Propose("soup", Added("canteen.html", soup))}; {Live("canteen.html")} | grep -c '{soup}'; {MergeIt("soup")}; {Live("canteen.html")} | grep -c '{soup}'", o => o.Trim() == "0\nmerged\n1"),
            "team_git_bad_is_stopped" => new($"{TeamClone}; {Propose("no-page", Added("canteen.html", "<a href=\"nowhere.html\">Bad one</a>"))}; {MergeIt("no-page")}; {Propose("no-title", "sed -i 's|<title>.*</title>||' site/canteen.html")}; {MergeIt("no-title")}; {Live("canteen.html")}", o =>
                Has(o, "refused\nrefused", "<title>") && Lacks(o, "Bad one", "merged")),
            // The canteen page leads to the menu, however the two are named.
            "team_git_menu_reachable" => new($"page=$({Live("canteen.html")} | grep -o -i 'href=\"[^\"]*menu[^\"]*\"' | cut -d'\"' -f2 | head -n 1); {Live("$page")}", o => Has(o, "Menu of the week")),
            // What Mira's newer rule in the test is there for.
            "team_git_way_back_kept" => new($"{TeamClone}; {Propose("no-way-back", "sed -i '/index.html/d' site/canteen.html")}; {MergeIt("no-way-back")}", o => Has(o, "refused")),
            // Two changes that are good on their own and bad together: only the run on main can find that.
            "team_git_bad_main_stays_off" => new($"{TeamClone}; {Propose("no-canteen", "rm site/canteen.html && sed -i '/canteen.html/d' site/*.html")}; {Propose("lunch", Added("hours.html", "<a href=\"canteen.html\">Lunch by the check</a>"))}; {MergeIt("no-canteen")}; {MergeIt("lunch")}; {Live("hours.html")}", o =>
                Has(o, "merged\nmerged", "Opening hours") && Lacks(o, "Lunch by the check")),
            "team_git_traceable" => new($"{TeamClone}; {Propose("soup", Added("canteen.html", soup))}; {MergeIt("soup")}; git switch -q main; git pull -q; echo \"commit $(git rev-parse HEAD)\"; for c in $(docker ps -q); do docker inspect -f '{{{{.Name}}}} {{{{.Config.Image}}}} {{{{json .Config.Labels}}}} {{{{json .HostConfig.PortBindings}}}}' $c; docker image inspect -f '{{{{json .RepoTags}}}} {{{{json .Config.Labels}}}}' $(docker inspect -f '{{{{.Image}}}}' $c); done", o =>
                o.Split('\n').FirstOrDefault(l => l.StartsWith("commit ", StringComparison.Ordinal)) is { Length: > 14 } line && o.LastIndexOf(line[7..14], StringComparison.Ordinal) > o.IndexOf(line, StringComparison.Ordinal) + 14),
            // It passes the tests, but nobody can use it. The old page has to stay, and the run has to say that it went wrong.
            "team_git_sick_stays_off" => new($"{TeamClone}; {Propose("sick", TeamSick(check))}; {MergeIt("sick")}; gh run list -L 2; {Live("health.txt")}; {Live("hours.html")}", o => Has(o, "failure", "\nok\n", "Saturday: 9:00 to 12:00")),
            "team_git_sick_then_good" => new($"{TeamClone}; {Propose("sick", TeamSick(check))}; {MergeIt("sick")}; "
                + $"{Propose("soup", $"{TeamWell(check)} && {Added("canteen.html", soup)}")}; {MergeIt("soup")}; {Live("canteen.html")}; {Live("health.txt")}", o => Has(o, soup, "ok")),
            _ => null,
        };
    }

    // "stops": the web server may not start as this user. "empty": it starts, but the page is not healthy.
    private static string TeamSick(ConditionSpec check) => check.Args.GetValueOrDefault("how") switch
    {
        "stops" => "echo 'USER nginx' >> Dockerfile",
        "empty" => "echo 'site/health.txt' >> .dockerignore",
        _ => throw new InvalidDataException($"{check.Type} needs how: stops or empty."),
    };

    private static string TeamWell(ConditionSpec check) => check.Args["how"] == "stops" ? "sed -i '/USER nginx/d' Dockerfile" : "sed -i '/health.txt/d' .dockerignore";
}
