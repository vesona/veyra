using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using Veyra.Application.Investigations;
using Veyra.Core.Definitions;
using Veyra.Core.Scenarios;
using Xunit;

namespace Veyra.Tests.Application;

public sealed class InvestigationPackTests
{
    [Fact]
    [Trait("Category", "Application")]
    [Trait("Speed", "Medium")]
    public void Load_EmptyFolder_ListsBuiltInsAndMatchesInvestigationLibrary()
    {
        string tempFolder = CreateTempFolder();
        try
        {
            var pack = InvestigationPack.Load(tempFolder);
            ImmutableArray<ScenarioListing> scenarios = pack.ListScenarios();

            scenarios.Should().HaveCount(3);
            scenarios.Select(s => s.Id).Should().Equal(ScenarioIds.All);

            foreach (string scenarioId in ScenarioIds.All)
            {
                var request = new InvestigationRequest(scenarioId, Seed: 42, Days: 5, Employees: 10);
                Investigation expected = InvestigationLibrary.Generate(request, TestContext.Current.CancellationToken);
                Investigation actual = pack.Generate(request, TestContext.Current.CancellationToken);

                actual.Records.Should().HaveCount(expected.Records.Length);
                for (int i = 0; i < expected.Records.Length; i++)
                {
                    actual.Records[i].Id.Should().Be(expected.Records[i].Id);
                    actual.Records[i].Time.Should().Be(expected.Records[i].Time);
                    actual.Records[i].Source.Should().Be(expected.Records[i].Source);
                    actual.Records[i].Host.Should().Be(expected.Records[i].Host);
                    actual.Records[i].EventId.Should().Be(expected.Records[i].EventId);
                    actual.Records[i].Fields.Should().Equal(expected.Records[i].Fields);
                }
            }
        }
        finally
        {
            Directory.Delete(tempFolder, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Application")]
    [Trait("Speed", "Fast")]
    public void Load_MissingFolder_ThrowsDirectoryNotFoundException()
    {
        string missingFolder = Path.Combine(Path.GetTempPath(), "veyra-missing-" + Guid.NewGuid().ToString("N"));

        Action act = () => InvestigationPack.Load(missingFolder);

        act.Should().Throw<DirectoryNotFoundException>();
    }

    [Fact]
    [Trait("Category", "Application")]
    [Trait("Speed", "Fast")]
    public void Load_BrokenScenarioYaml_ThrowsInvalidOperationExceptionNamingFile()
    {
        string tempFolder = CreateTempFolder();
        try
        {
            string scenarioDir = Path.Combine(tempFolder, "broken-scenario");
            Directory.CreateDirectory(scenarioDir);
            File.WriteAllText(Path.Combine(scenarioDir, "scenario.yaml"), "not: [valid: yaml");

            Action act = () => InvestigationPack.Load(tempFolder);

            act.Should().Throw<InvalidOperationException>().WithMessage("*scenario.yaml*");
        }
        finally
        {
            Directory.Delete(tempFolder, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Application")]
    [Trait("Speed", "Medium")]
    public void Load_ExamplesScenarios_ListsFourScenariosAndGeneratesAfterHoursMaintenance()
    {
        string repoRoot = FindRepoRoot();
        string examplesFolder = Path.Combine(repoRoot, "examples", "scenarios");

        var pack = InvestigationPack.Load(examplesFolder);
        ImmutableArray<ScenarioListing> scenarios = pack.ListScenarios();

        int exampleCount = Directory.GetDirectories(examplesFolder).Length;
        scenarios.Should().HaveCount(3 + exampleCount);
        scenarios.Select(s => s.Id).Should().Contain("after-hours-maintenance");

        var request = new InvestigationRequest("after-hours-maintenance", Seed: 42, Days: 5, Employees: 10);
        Investigation investigation = pack.Generate(request, TestContext.Current.CancellationToken);

        investigation.Records.Should().NotBeEmpty();
        var recordIds = investigation.Records.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        foreach (InvestigationQuestion question in investigation.Questions)
        {
            foreach (string evidenceId in question.EvidenceRecordIds)
            {
                recordIds.Should().Contain(evidenceId);
            }
        }
    }

    [Fact]
    [Trait("Category", "Application")]
    [Trait("Speed", "Slow")]
    public void Load_ExamplesScenarios_IntrusionAmongAdminWork_Seeds1To20HaveMaliciousAndSuspiciousRecords()
    {
        string repoRoot = FindRepoRoot();
        string examplesFolder = Path.Combine(repoRoot, "examples", "scenarios");
        var pack = InvestigationPack.Load(examplesFolder);

        for (ulong seed = 1; seed <= 20; seed++)
        {
            var request = new InvestigationRequest("intrusion-among-admin-work", Seed: seed, Days: 7, Employees: 12);
            Investigation investigation = pack.Generate(request, TestContext.Current.CancellationToken);

            investigation.MaliciousRecordIds.Should().NotBeEmpty($"seed {seed} should produce malicious records");
            investigation.SuspiciousRecordIds.Should().NotBeEmpty($"seed {seed} should produce suspicious records");
        }
    }

    [Theory]
    [InlineData("spray-that-failed")]
    [InlineData("stolen-password")]
    [Trait("Category", "Application")]
    [Trait("Speed", "Slow")]
    public void Load_ExamplesScenarios_Seeds1To20Generate(string scenarioId)
    {
        string repoRoot = FindRepoRoot();
        string examplesFolder = Path.Combine(repoRoot, "examples", "scenarios");
        var pack = InvestigationPack.Load(examplesFolder);

        for (ulong seed = 1; seed <= 20; seed++)
        {
            var request = new InvestigationRequest(scenarioId, Seed: seed, Days: 7, Employees: 12);
            Investigation investigation = pack.Generate(request, TestContext.Current.CancellationToken);

            investigation.Records.Should().NotBeEmpty($"seed {seed} should produce records");
            investigation.MaliciousRecordIds.Should().NotBeEmpty($"seed {seed} should produce malicious records");
        }
    }

    [Fact]
    public void Generate_SaysWhichStepMadeARecordAndWhatTheStepNeeds()
    {
        var pack = InvestigationPack.Load(Path.Combine(FindRepoRoot(), "examples", "scenarios"));

        Investigation made = pack.Generate(new InvestigationRequest("service-left-behind", Seed: 7, Days: 3, Employees: 8), TestContext.Current.CancellationToken);

        var steps = made.Steps.ToDictionary(s => s.Id);
        made.Records.Where(r => made.MaliciousRecordIds.Contains(r.Id)).Should().OnlyContain(r => r.Step != null && steps.ContainsKey(r.Step));
        made.Records.Should().Contain(r => r.Step == null);
        made.Steps.Should().Contain(s => s.Within != null && s.After != null);
    }

    [Theory]
    [InlineData("account-left-behind", true)]
    [InlineData("account-for-a-reason", false)]
    [Trait("Category", "Application")]
    [Trait("Speed", "Slow")]
    public void Load_ExamplesScenarios_NewAdministratorIsRecorded(string scenarioId, bool attack)
    {
        var pack = InvestigationPack.Load(Path.Combine(FindRepoRoot(), "examples", "scenarios"));

        for (ulong seed = 1; seed <= 10; seed++)
        {
            Investigation investigation = pack.Generate(new InvestigationRequest(scenarioId, Seed: seed, Days: 7, Employees: 12), TestContext.Current.CancellationToken);

            var recordIds = investigation.Records.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            investigation.Questions.Should().NotBeEmpty();
            investigation.Questions.SelectMany(q => q.EvidenceRecordIds).Should().OnlyContain(id => recordIds.Contains(id), $"seed {seed}");
            investigation.MaliciousRecordIds.Any().Should().Be(attack, $"seed {seed}");
            investigation.Records.Count(r => r.EventId == 4720).Should().Be(1, $"seed {seed}");
            investigation.Records.Count(r => r.EventId == 4732).Should().Be(1, $"seed {seed}");
            // The account exists before it is put in a group.
            string.CompareOrdinal(investigation.Records.Single(r => r.EventId == 4720).Time, investigation.Records.Single(r => r.EventId == 4732).Time).Should().BeNegative($"seed {seed}");
        }
    }

    [Fact]
    [Trait("Category", "Application")]
    public void Natural_days_reach_an_investigation_only_when_asked()
    {
        var pack = InvestigationPack.Load(Path.Combine(FindRepoRoot(), "examples", "scenarios"));
        var request = new InvestigationRequest("account-left-behind", Seed: 3, Days: 5, Employees: 12);
        string[] Times(InvestigationRequest asked) => [.. pack.Generate(asked, TestContext.Current.CancellationToken).Records.Select(r => r.Time)];

        Times(request).Should().Equal(Times(request with { NaturalDays = false }));
        Times(request with { NaturalDays = true }).Should().NotEqual(Times(request));
    }

    [Fact]
    [Trait("Category", "Application")]
    public void Home_worker_is_not_also_at_their_desk_when_asked()
    {
        var pack = InvestigationPack.Load(Path.Combine(FindRepoRoot(), "examples", "scenarios"));
        int without = 0;
        for (ulong seed = 1; seed <= 5; seed++)
        {
            var request = new InvestigationRequest("account-left-behind", seed, Days: 5, Employees: 12) { NaturalDays = true };
            without += AtHomeAndAtDesk(pack.Generate(request, TestContext.Current.CancellationToken));
            Investigation asked = pack.Generate(request with { RemoteWorkerStaysHome = true }, TestContext.Current.CancellationToken);

            AtHomeAndAtDesk(asked).Should().Be(0, $"seed {seed}");
        }

        without.Should().BePositive("otherwise this test shows nothing");
    }

    // Days on which one account signed in both at a desk and, harmlessly, over remote desktop from outside.
    private static int AtHomeAndAtDesk(Investigation investigation)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(investigation.TimeZone);
        HashSet<string> malicious = [.. investigation.MaliciousRecordIds];
        HashSet<(string, DateTime)> Days(Func<string, string, bool> wanted) =>
        [
            .. from r in investigation.Records
               where r.EventId == 4624 && !malicious.Contains(r.Id)
               let fields = r.Fields.ToDictionary(f => f.Name, f => f.Value)
               where wanted(fields.GetValueOrDefault("LogonType", ""), fields.GetValueOrDefault("IpAddress", ""))
               select (fields["TargetUserName"], TimeZoneInfo.ConvertTime(DateTimeOffset.Parse(r.Time, CultureInfo.InvariantCulture), zone).Date)
        ];

        HashSet<(string, DateTime)> outside = Days((type, address) => type == "10" && !address.StartsWith("10.", StringComparison.Ordinal) && !address.StartsWith("192.168.", StringComparison.Ordinal));
        outside.IntersectWith(Days((type, _) => type == "2"));
        return outside.Count;
    }

    [Theory]
    [InlineData("log-wiped", true)]
    [InlineData("log-cleared-for-space", false)]
    [Trait("Category", "Application")]
    [Trait("Speed", "Slow")]
    public void Load_ExamplesScenarios_ClearedLogIsRecorded(string scenarioId, bool attack)
    {
        var pack = InvestigationPack.Load(Path.Combine(FindRepoRoot(), "examples", "scenarios"));

        for (ulong seed = 1; seed <= 10; seed++)
        {
            Investigation investigation = pack.Generate(new InvestigationRequest(scenarioId, Seed: seed, Days: 7, Employees: 12) { NaturalDays = true }, TestContext.Current.CancellationToken);

            investigation.Records.Count(r => r.EventId == 1102).Should().Be(1, $"seed {seed}");
            investigation.MaliciousRecordIds.Any().Should().Be(attack, $"seed {seed}");
        }
    }

    private static string FindRepoRoot()
    {
        string? directory = AppContext.BaseDirectory;
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory, "Directory.Build.props")))
            {
                return directory;
            }

            directory = Path.GetDirectoryName(directory);
        }

        throw new DirectoryNotFoundException("Could not locate repository root from " + AppContext.BaseDirectory);
    }

    private static string CreateTempFolder()
    {
        string path = Path.Combine(Path.GetTempPath(), "veyra-pack-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
