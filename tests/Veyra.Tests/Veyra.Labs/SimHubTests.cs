using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using Veyra.Labs.Environments;
using Veyra.Labs.Simulated;
using Xunit;

namespace Veyra.Tests.Labs;

/// <summary>The team's Git server: pull requests, pipelines and the gh command, and the checks that work with them.</summary>
[Trait("Category", "Labs")]
[Trait("Speed", "Fast")]
public sealed class SimHubTests
{
    private const string WorkflowFile = ".github/workflows/page.yml";

    // A repository in one of its five states, with the learner in the folder.
    private static (SimulatedLab Lab, SimCommands Shell) Story(string story, params string[] lines)
    {
        SimulatedLab lab = new();
        lab.Machine.Apply(new StepSpec { Op = OperationCatalog.InstallTeamGit, Args = new() { ["story"] = story } });
        SimCommands shell = new(lab.Machine) { Interactive = false };
        shell.Run("cd ~/start-page");
        foreach (string line in lines)
        {
            shell.Run(line);
        }

        return (lab, shell);
    }

    // Commits a pipeline on a branch and pushes it. Returns the shell, so a test can look at the run.
    private static SimCommands Pushed(string workflow, params string[] before)
    {
        (_, SimCommands shell) = Story("build", before);
        shell.Run($"mkdir -p .github/workflows; cat > {WorkflowFile} <<'EOF'\n{workflow}\nEOF");
        shell.Run("git switch -q -c try; git add -A; git commit -q -m 'Try a pipeline'; git push -q -u origin try");
        return shell;
    }

    private static string Steps(string steps) => $$"""
        on: push
        jobs:
          one:
            runs-on: self-hosted
            steps:
        {{steps}}
        """;

    private static async Task<bool> Passes(SimulatedLab lab, string check, string? how = null)
    {
        Dictionary<string, string> args = how is null ? [] : new() { ["how"] = how };
        CheckProbe probe = CheckCatalog.Probe(new ConditionSpec { Type = "team_git_" + check, Args = args });
        return probe.Passes((await lab.RunChecksAsync([probe.Command], TestContext.Current.CancellationToken))[0]);
    }

    // It would go on for ever, and with it the app.
    [Fact]
    public void A_pipeline_that_pushes_starts_no_other_one()
    {
        SimCommands shell = Pushed(Steps("""
                  - uses: actions/checkout@v4
                  - run: |
                      git config user.name bot
                      git config user.email bot@example.com
                      echo again >> README.md
                      git commit -a -m "One more line"
                      git push origin HEAD:refs/heads/try
                  - run: gh workflow run page.yml --ref try
            """));

        shell.Run("gh run list").Output.TrimEnd().Split('\n').Should().ContainSingle();
        shell.Run("gh run view --log-failed").Output.Should().Contain("HTTP 403");
        shell.Run("git fetch -q; git log -1 --format=%s origin/try").Output.Should().Be("One more line\n");
    }

    [Fact]
    public void Main_takes_changes_through_a_pull_request_only()
    {
        (_, SimCommands shell) = Story("undo", "echo x >> README.md", "git commit -q -a -m direct");

        SimCommands.Result push = shell.Run("git push");

        push.Code.Should().Be(1);
        push.Error.Should().Contain("remote: error: GH006: Protected branch update failed for refs/heads/main.")
            .And.Contain("! [remote rejected] main -> main (protected branch hook declined)");
        shell.Run("git push --force").Error.Should().Contain("GH006");
    }

    [Fact]
    public void A_pull_request_waits_for_its_test_and_goes_live_when_it_is_merged()
    {
        (_, SimCommands shell) = Story("undo", "git switch -q -c soup", "sed -i 's/pasta/bean soup/' site/canteen.html", "git commit -q -a -m Soup", "git push -q -u origin soup");

        shell.Run("gh pr create --fill").Output.Should().Be("http://git.veyra.internal/ops/start-page/pull/5\n");
        shell.Run("gh pr checks").Output.Should().Contain("test\tpass\t").And.Contain("deploy\tskipping\t");
        shell.Run("curl -s localhost:8080/canteen.html").Output.Should().NotContain("bean soup");
        shell.Run("gh pr merge --squash -d").Error.Should().Contain("Squashed and merged pull request ops/start-page#5 (Soup)");
        shell.Run("curl -s localhost:8080/canteen.html").Output.Should().Contain("bean soup");
        shell.Run("git branch --show-current").Output.Should().Be("main\n");
    }

    [Fact]
    public void A_pull_request_with_a_failed_test_or_a_conflict_is_refused()
    {
        (_, SimCommands shell) = Story("undo", "git switch -q -c bad", "echo '<a href=\"gone.html\">x</a>' >> site/index.html", "git commit -q -a -m Bad", "git push -q -u origin bad", "gh pr create --fill");

        shell.Run("gh pr checks").Code.Should().Be(1);
        shell.Run("gh pr merge --merge").Error.Should().Contain("the base branch policy prohibits the merge");
        shell.Run("gh run view --log-failed").Output.Should().Contain("index.html links to gone.html, which does not exist").And.Contain("##[error]Process completed with exit code 1.");

        (_, SimCommands late) = Story("review", "git push -q -u origin holidays", "gh pr create --fill");
        late.Run("gh pr merge --merge").Error.Should().Contain("the merge commit cannot be cleanly created");
    }

    [Fact]
    public void A_merged_pull_request_can_be_reverted_once()
    {
        (_, SimCommands shell) = Story("undo");

        shell.Run("gh pr revert 2").Output.Should().EndWith("/pull/5\n");
        shell.Run("gh pr view 5").Output.Should().Contain("title:\tRevert \"New layout\"").And.Contain("Reverts ops/start-page#2");
        shell.Run("gh pr merge 5 --merge").Code.Should().Be(0);
        shell.Run("curl -s localhost:8080/index.html").Output.Should().NotContain("cards");
        shell.Run("gh pr revert 2").Code.Should().Be(1);
        shell.Run("gh pr revert 5").Output.Should().EndWith("/pull/6\n");
    }

    [Theory]
    [InlineData("on: push\njobs:\n  one:\n    runs-on: self-hosted\n    need: two\n    steps:\n      - run: ls", "Unexpected value 'need'")]
    [InlineData("on: push\njobs:\n  one:\n    runs-on: self-hosted\n    needs: two\n    steps:\n      - run: ls", "depends on unknown job 'two'")]
    [InlineData("on: push\njobs:\n  one:\n    steps:\n      - run: ls", "Required property is missing: runs-on")]
    [InlineData("on: push\njobs:\n  one:\n    runs-on: self-hosted\n    steps:\n     - run: ls\n      - run: ls", "You have an error in your yaml syntax")]
    public void A_pipeline_with_a_mistake_in_its_file_fails_and_says_where(string workflow, string message) =>
        Pushed(workflow).Run("gh run view").Output.Should().Contain("Invalid workflow file: " + WorkflowFile).And.Contain(message);

    [Fact]
    public void Steps_hand_values_on_and_stop_at_the_first_failure()
    {
        SimCommands shell = Pushed(Steps("""
                  - id: first
                    run: |
                      echo "tag=v7" >> "$GITHUB_OUTPUT"
                      echo "COLOR=green" >> "$GITHUB_ENV"
                  - run: echo "${{ steps.first.outputs.tag }} $COLOR ${{ github.ref_name }}"
                  - run: |
                      false
                      echo not reached
                  - run: echo skipped
                  - if: failure()
                    run: echo cleaning up
                  - if: always()
                    run: echo at the end
            """));

        string log = shell.Run("gh run view --log").Output;

        log.Should().Contain("Z v7 green try").And.Contain("Z cleaning up").And.Contain("Z at the end").And.NotContain("Z not reached").And.NotContain("Z skipped");
        shell.Run("gh run list -L 1").Output.Should().Contain("failure");
    }

    [Fact]
    public void A_secret_reaches_the_step_and_not_the_log()
    {
        SimCommands shell = Pushed(Steps("""
                  - env:
                      KEY: ${{ secrets.DEPLOY_KEY }}
                    run: |
                      echo "the key is $KEY"
                      echo "${#KEY} letters"
            """), "gh secret set DEPLOY_KEY --body river-stone");

        shell.Run("gh run view --log").Output.Should().Contain("the key is ***").And.Contain("11 letters").And.NotContain("river-stone");
        shell.Run("gh secret list").Output.Should().StartWith("DEPLOY_KEY").And.NotContain("river-stone");
    }

    [Fact]
    public void A_job_waits_for_the_ones_it_needs_and_is_skipped_when_they_fail()
    {
        SimCommands shell = Pushed("""
            on: push
            jobs:
              test:
                runs-on: self-hosted
                steps:
                  - run: exit 3
              deploy:
                needs: test
                runs-on: self-hosted
                steps:
                  - run: echo live
              tell:
                needs: [test, deploy]
                if: always()
                runs-on: self-hosted
                steps:
                  - run: echo "test was ${{ needs.test.result }}, deploy was ${{ needs.deploy.result }}"
            """);

        shell.Run("gh run view --log").Output.Should().Contain("test was failure, deploy was skipped").And.NotContain("Z live");
    }

    [Fact]
    public void Labels_of_an_image_are_kept_and_can_be_read()
    {
        (_, SimCommands shell) = Story("build", "echo 'LABEL team=\"front desk\"' >> Dockerfile", "docker build -q -t page:2 --label commit=abc .", "docker run -d --name two --label role=trial page:2");

        shell.Run("docker inspect -f '{{index .Config.Labels \"commit\"}} {{index .Config.Labels \"role\"}} {{.Name}}' two").Output.Should().Be("abc trial /two\n");
        shell.Run("docker image inspect -f '{{json .Config.Labels}}' page:2").Output.Should().Contain("\"team\":\"front desk\"").And.NotContain("trial");
        shell.Run("docker ps -q -f label=role=trial").Output.Should().HaveLength(13);
        shell.Run("docker rm -f nobody").Code.Should().Be(0, "docker rm -f says nothing about a container that is not there");
    }

    [Fact]
    public void Timeout_ends_a_wait_that_never_succeeds()
    {
        (_, SimCommands shell) = Story("build");

        shell.Run("timeout 5 bash -c 'until curl -sf http://localhost:9999/; do sleep 1; done'").Code.Should().Be(124);
        shell.Run("timeout 5 bash -c 'until curl -sf http://localhost:8080/health.txt; do sleep 1; done'").Output.Should().Be("ok\n");
        shell.Run("timeout 5 sleep 9").Code.Should().Be(124);
    }

    // What is still wrong when the learner arrives. The other checks of a story guard what is right already.
    [Theory]
    [InlineData("review", "review_both")]
    [InlineData("undo", "undo_off")]
    [InlineData("lost", "lost_back", "lost_whole")]
    [InlineData("red", "live_is_main", "good_goes_live")]
    [InlineData("build", "good_goes_live", "bad_main_stays_off", "traceable")]
    public async Task Each_story_starts_with_work_to_do(string story, params string[] missing)
    {
        (SimulatedLab lab, _) = Story(story);

        foreach (string check in missing)
        {
            (await Passes(lab, check)).Should().BeFalse(check);
        }
    }

    [Fact]
    public async Task The_checks_accept_a_pipeline_that_tries_the_image_first_and_refuse_one_that_does_not()
    {
        const string Work = "git switch -q -c pipeline; git add -A; git commit -q -m Pipeline; git push -q -u origin pipeline; gh pr create --fill; gh pr merge --merge";
        string careful = TeamGitLab.Pipeline.Replace("      - name: Put it live", "      - name: Try it\n        run: |\n          docker rm -f trial\n          docker run -d --name trial -p 8099:80 start-page:${{ github.sha }}\n          sleep 1\n"
            + "          curl -fsS http://localhost:8099/health.txt\n      - if: always()\n        run: docker rm -f trial\n      - name: Put it live", StringComparison.Ordinal);

        (SimulatedLab good, _) = Story("build", $"mkdir -p .github/workflows; cat > {WorkflowFile} <<'EOF'\n{careful}EOF", Work);
        (SimulatedLab hasty, _) = Story("build", $"mkdir -p .github/workflows; cat > {WorkflowFile} <<'EOF'\n{TeamGitLab.Pipeline}EOF", Work);

        foreach (string check in new[] { "good_goes_live", "bad_is_stopped", "bad_main_stays_off", "traceable" })
        {
            (await Passes(good, check)).Should().BeTrue(check);
            (await Passes(hasty, check)).Should().BeTrue(check);
        }

        foreach (string how in new[] { "stops", "empty" })
        {
            (await Passes(good, "sick_stays_off", how)).Should().BeTrue(how);
            (await Passes(good, "sick_then_good", how)).Should().BeTrue(how);
            (await Passes(hasty, "sick_stays_off", how)).Should().BeFalse(how);
        }
    }
}
