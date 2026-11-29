using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

/// <summary>What the control plane hides of the change of an exposed secret, and what it refuses (ADR 0061).</summary>
public sealed class SecretRedactionTests
{
    private const string Value = "acct-lab-0000-not-real";

    private static BranchChange Change(params BranchFile[] files) => new("base", 0, 1, files, true);

    private static BranchFile File(string path, string patch) => new(path, "modified", 2, patch);

    // The token is on line 6 of the old accounting.py; the test file loses an assertion that has nothing to do with it
    private static readonly BranchFile Accounting = File("accounting.py", $"@@ -4,4 +4,4 @@\n # the service\n URL = \"https://accounting.example\"\n-TOKEN = \"{Value}\"\n+TOKEN = os.environ[\"TOKEN\"]\n \n");
    private static readonly BranchFile Test = File("tests/test_accounting.py", "@@ -10,2 +10,1 @@\n-    assert sent[\"amount\"] == 5\n     pass\n");

    private static readonly ExposedSecretFinding Place = new("token", "accounting.py", 6);

    [Fact]
    public void The_value_at_the_place_is_masked_and_every_other_line_is_still_shown()
    {
        var change = Change(Accounting, Test);

        var reading = ChangePolicy.Reading(change, SecretRedaction.Of(change, [Place]));

        reading.Should().NotContain(Value).And.Contain("-TOKEN = \"[the exposed value]\"").And.Contain("+TOKEN = os.environ[\"TOKEN\"]");
        reading.Should().Contain("-    assert sent[\"amount\"] == 5", "a line taken out elsewhere is still for the controller to judge");
        ChangePolicy.Reading(change).Should().Contain(Value, "every other problem shows the lines as they are");
    }

    [Fact]
    public void A_change_that_writes_the_value_again_is_refused_wherever_it_writes_it()
    {
        var moved = Change(Accounting, File(".env.example", $"@@ -0,0 +1 @@\n+TOKEN={Value}"));
        var defaulted = Change(File("accounting.py", $"@@ -6 +6 @@\n-TOKEN = \"{Value}\"\n+TOKEN = os.environ.get(\"TOKEN\", \"{Value}\")"));

        SecretRedaction.Of(moved, [Place]).WrittenAgain(moved).Should().Contain(".env.example");
        SecretRedaction.Of(defaulted, [Place]).WrittenAgain(defaulted).Should().Contain("accounting.py");
        SecretRedaction.Of(Change(Accounting), [Place]).WrittenAgain(Change(Accounting)).Should().BeNull();
        ChangePolicy.Reading(moved, SecretRedaction.Of(moved, [Place])).Should().NotContain(Value);
    }

    [Theory]
    [InlineData("api_key: abcdefgh12345678", "abcdefgh12345678")]
    [InlineData("--token=abcdefgh12345678", "abcdefgh12345678")]
    [InlineData("const key = 'abcdefgh12345678';", "abcdefgh12345678")]
    public void The_value_of_a_line_is_its_literal(string line, string value)
    {
        var change = Change(File("config.txt", $"@@ -3 +3 @@\n-{line}\n+read from the environment"));

        SecretRedaction.Of(change, [new ExposedSecretFinding(null, "config.txt", 3)]).Values.Should().Equal(value);
    }

    [Fact]
    public void A_place_whose_value_cannot_be_read_hides_the_lines_taken_out_of_its_file_and_no_place_hides_them_all()
    {
        var change = Change(Accounting, Test);

        var wrongLine = SecretRedaction.Of(change, [new ExposedSecretFinding("token", "accounting.py", 40)]);
        var reading = ChangePolicy.Reading(change, wrongLine);
        reading.Should().NotContain(Value).And.Contain("-[a line taken out, not shown]").And.Contain("-    assert sent[\"amount\"] == 5");

        ChangePolicy.Reading(change, SecretRedaction.Of(change, [])).Should().NotContain(Value).And.NotContain("assert sent");
        SecretRedaction.None.Mask("-TOKEN = \"x\"").Should().Be("-TOKEN = \"x\"");
    }
}
