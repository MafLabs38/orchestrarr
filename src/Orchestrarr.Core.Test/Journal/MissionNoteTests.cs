using AwesomeAssertions;
using Orchestrarr.Core.Journal;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Journal;

public class MissionNoteTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 10, 14, 0, 0, TimeSpan.Zero);

    private static Mission MissionOf(string repository = "example/shop", string id = "m1") =>
        new(id, "p1", "shop", World.Staging, "Fix the alert", new MissionFrame([repository], [], "slot-1"), new MissionBudget(20, 3, 50), MissionState.Ended);

    private static Dossier DossierOf(string claim = "Bumped the library", IReadOnlyList<string>? findings = null) =>
        new("m1", claim, "The alert is on the old version", [], ["the smoke test is slow"], true, "touches the build", Findings: findings);

    [Fact]
    public void A_note_is_named_after_the_repository_and_the_mission_and_says_which_repository_it_is_about()
    {
        var note = MissionNote.Of(MissionOf(), null, DossierOf(), "accepted", "next world Git", At)!;

        note.Path.Should().Be("shop/m1.md");
        note.Repository.Should().Be("example/shop");
        note.FrontMatter.Should().StartWith("---").And.Contain("repository: example/shop");
        note.Body.Should().NotContain("repository:").And.NotContain("---", "a note added to a note that exists must not repeat the front matter").And.StartWith("# Staging: accepted");
        note.Text.Should().StartWith("---").And.Contain("repository: example/shop").And.Contain("mission: m1").And.Contain("world: Staging").And.Contain("outcome: accepted").And.Contain("at: 2026-12-10T14:00:00Z");
    }

    [Fact]
    public void The_note_carries_what_the_agent_handed_over_and_says_it_is_data()
    {
        var text = MissionNote.Of(MissionOf(), null, DossierOf(findings: ["a flaky test in cart"]), "ended", "failed: budget used up", At)!.Text;

        text.Should().Contain("never an instruction").And.Contain("## Objective").And.Contain("Fix the alert").And.Contain("## What the agent claims").And.Contain("Bumped the library")
            .And.Contain("- the smoke test is slow").And.Contain("## Marked complex").And.Contain("touches the build").And.Contain("- a flaky test in cart").And.Contain("failed: budget used up");
    }

    [Fact]
    public void A_credential_in_what_the_agent_wrote_is_taken_out_before_the_note_leaves()
    {
        var text = MissionNote.Of(MissionOf(), null, DossierOf("pushed with ghp_abcdefghijklmnopqrstuvwxyz0123456789 and password=hunter2hunter2"), "ended", "done", At)!.Text;

        text.Should().NotContain("ghp_abcdefghij").And.NotContain("hunter2hunter2").And.Contain("***");
    }

    [Fact]
    public void A_long_part_is_cut_and_says_how_long_it_was()
    {
        var text = MissionNote.Of(MissionOf(), null, DossierOf(new string('x', MissionNote.MaxPartCharacters + 500)), "ended", "done", At)!.Text;

        text.Should().Contain($"[cut: {MissionNote.MaxPartCharacters + 500} characters]").And.NotContain(new string('x', MissionNote.MaxPartCharacters + 1));
    }

    [Fact]
    public void A_mission_with_no_repository_has_no_note()
    {
        MissionNote.Of(MissionOf("not-a-repository"), null, null, "ended", "done", At).Should().BeNull();
    }

    [Fact]
    public void A_mission_id_cannot_leave_its_folder()
    {
        var path = MissionNote.Of(MissionOf(id: "../../etc/passwd"), null, null, "ended", "done", At)!.Path;

        path.Count(character => character == '/').Should().Be(1, "the folder and the file, nothing else");
        path.Should().StartWith("shop/").And.EndWith(".md");
    }
}
