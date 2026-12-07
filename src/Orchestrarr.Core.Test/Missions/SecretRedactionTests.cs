using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

/// <summary>What the control plane hides of the change of an exposed secret, and what it refuses (ADR 0061): it fails closed.</summary>
public sealed class SecretRedactionTests
{
    private const string Value = "acct-lab-0000-not-real";
    private const string Hidden = "-[a line taken out, not shown]";

    private static BranchChange Change(params BranchFile[] files) => new("base", 0, 1, files, true);

    private static BranchFile File(string path, string patch) => new(path, "modified", 2, patch);

    // The token is on line 6 of the old accounting.py; the test file loses an assertion that has nothing to do with it
    private static readonly BranchFile Accounting = File("accounting.py", $"@@ -4,4 +4,4 @@\n # the service\n URL = \"https://accounting.example\"\n-TOKEN = \"{Value}\"\n+TOKEN = os.environ[\"TOKEN\"]\n \n");
    private static readonly BranchFile Test = File("tests/test_accounting.py", "@@ -10,2 +10,1 @@\n-    assert sent[\"amount\"] == 5\n     pass\n");

    private static readonly ExposedSecretFinding Place = new("token", "accounting.py", 6);

    [Fact]
    public void The_lines_taken_out_of_a_named_file_are_never_shown_and_the_others_are()
    {
        var change = Change(Accounting, Test);

        var reading = ChangePolicy.Reading(change, SecretRedaction.Of(change, [Place]));

        reading.Should().NotContain(Value).And.Contain(Hidden).And.Contain("+TOKEN = os.environ[\"TOKEN\"]");
        reading.Should().Contain("-    assert sent[\"amount\"] == 5", "a line taken out of another file is still for the controller to judge");
        ChangePolicy.Reading(change).Should().Contain(Value, "every other problem shows the lines as they are");
    }

    [Fact]
    public void A_file_that_is_moved_is_hidden_and_its_value_masked_like_the_file_it_was()
    {
        var moved = Accounting with { Path = "billing.py", Status = "renamed", PreviousPath = "accounting.py" };
        var change = Change(moved, Test);

        var reading = ChangePolicy.Reading(change, SecretRedaction.Of(change, [Place]));

        reading.Should().NotContain(Value, "the lines taken out of the moved file are the ones of the named file").And.Contain(Hidden);
        SecretRedaction.Of(change, [Place]).HidesRemovedOf("billing.py").Should().BeTrue();
    }

    [Fact]
    public void A_change_that_writes_the_value_again_is_refused_wherever_it_writes_it_and_the_value_is_masked_there()
    {
        var moved = Change(Accounting, File(".env.example", $"@@ -0,0 +1 @@\n+TOKEN={Value}"));
        var defaulted = Change(File("accounting.py", $"@@ -6 +6 @@\n-TOKEN = \"{Value}\"\n+TOKEN = os.environ.get(\"TOKEN\", \"{Value}\")"));

        SecretRedaction.Of(moved, [Place]).WrittenAgain(moved).Should().Contain(".env.example");
        SecretRedaction.Of(defaulted, [Place]).WrittenAgain(defaulted).Should().Contain("accounting.py");
        SecretRedaction.Of(Change(Accounting), [Place]).WrittenAgain(Change(Accounting)).Should().BeNull();
        ChangePolicy.Reading(moved, SecretRedaction.Of(moved, [Place])).Should().NotContain(Value).And.Contain("+TOKEN=[the exposed value]");
    }

    [Theory]
    [InlineData("api_key: aaaa-1111-bbbb", "aaaa-1111-bbbb")]
    [InlineData("--token=aaaa-1111-bbbb", "aaaa-1111-bbbb")]
    [InlineData("const key = 'aaaa-1111-bbbb';", "aaaa-1111-bbbb")]
    [InlineData("request.add_header(\"Authorization\", \"aaaa-1111-bbbb\")", "aaaa-1111-bbbb")]
    [InlineData("connect(\"https://db.example/x\", \"aaaa-1111-bbbb\")", "aaaa-1111-bbbb")]
    [InlineData("headers = {\"X-Api-Key\": \"aaaa-1111-bbbb\"}", "aaaa-1111-bbbb")]
    [InlineData("TOKEN = os.getenv(\"API_TOKEN\", \"aaaa-1111-bbbb\")", "aaaa-1111-bbbb")]
    public void The_value_a_line_assigns_is_masked_and_refused_and_never_the_name_it_is_assigned_to(string line, string value)
    {
        var change = Change(File("config.txt", $"@@ -3 +3 @@\n-{line}\n+read from the environment"));

        var redaction = SecretRedaction.Of(change, [new ExposedSecretFinding(null, "config.txt", 3)]);

        redaction.Values.Should().Equal(value);
        redaction.Refused.Should().Equal(value);
    }

    [Fact]
    public void The_right_fix_keeps_the_name_of_the_variable_and_is_not_refused()
    {
        var change = Change(File("config.py", "@@ -3 +3 @@\n-TOKEN = os.getenv(\"API_TOKEN\", \"aaaa-1111-bbbb\")\n+TOKEN = os.environ[\"API_TOKEN\"]"));

        SecretRedaction.Of(change, [new ExposedSecretFinding(null, "config.py", 3)]).WrittenAgain(change).Should().BeNull();
    }

    [Fact]
    public void A_literal_of_letters_only_is_masked_and_not_refused_by_code_and_a_header_name_written_again_is_not_refused()
    {
        var change = Change(File("config.txt", "@@ -3 +3 @@\n-request.add_header(\"Authorization\", \"correcthorsebattery\")\n+request.add_header(\"Authorization\", os.environ[\"TOKEN\"])"));

        var redaction = SecretRedaction.Of(change, [new ExposedSecretFinding(null, "config.txt", 3)]);

        redaction.Mask("notes: correcthorsebattery").Should().Be("notes: [the exposed value]");
        redaction.Refused.Should().BeEmpty();
        redaction.WrittenAgain(change).Should().BeNull("a header's name written again is not a credential");
    }

    [Fact]
    public void Values_are_masked_longest_first_so_that_none_is_left_in_part()
    {
        var change = Change(File("config.txt", "@@ -3,2 +3 @@\n-KEY = \"aaaa-1111\"\n-OTHER = \"aaaa-1111-bbbb-2222\"\n+KEYS = read()"));
        var redaction = SecretRedaction.Of(change, [new ExposedSecretFinding(null, "config.txt", 3), new ExposedSecretFinding(null, "config.txt", 4)]);

        redaction.Mask("the notes name aaaa-1111-bbbb-2222 and aaaa-1111").Should().Be("the notes name [the exposed value] and [the exposed value]");
    }

    [Fact]
    public void A_place_whose_value_cannot_be_read_still_hides_its_file_and_no_place_hides_every_line_taken_out()
    {
        var change = Change(Accounting, Test);

        var wrongLine = SecretRedaction.Of(change, [new ExposedSecretFinding("token", "accounting.py", 40)]);
        wrongLine.Values.Should().BeEmpty();
        ChangePolicy.Reading(change, wrongLine).Should().NotContain(Value).And.Contain(Hidden).And.Contain("-    assert sent[\"amount\"] == 5");

        var unplaced = SecretRedaction.Of(change, []);
        unplaced.Unplaced.Should().BeTrue("a source that names no place leaves nothing to refuse by code: the change is not judged");
        wrongLine.Unplaced.Should().BeFalse();
        ChangePolicy.Reading(change, unplaced).Should().NotContain(Value).And.NotContain("assert sent");
        SecretRedaction.None.Mask("-TOKEN = \"x\"").Should().Be("-TOKEN = \"x\"");
    }
}
