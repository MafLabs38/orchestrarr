using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Infrastructure;

namespace Orchestrarr.Core.Test.Infrastructure;

public sealed class ImageOnlyChangeTests
{
    private static readonly string[] Kinds = ["kubernetes"];

    private static ImageOnlyChange Read(params BranchFile[] files) => ImageOnlyChange.Read(new BranchChange("base", 3, 1, files, FilesComplete: true), Kinds, "example/infra");

    private static BranchFile Modified(string patch, string path = "apps/browser/deployment.yaml") => new(path, "modified", 2, patch);

    private const string Bump = "@@ -12,7 +12,7 @@ spec:\n       containers:\n-        - image: example/browser:v1 # kept\n+        - image: example/browser:v2 # kept\n           name: browser";

    [Fact]
    public void A_line_whose_tag_alone_changes_is_a_change_of_version_whatever_the_base_did_since()
    {
        var read = Read(Modified(Bump));

        read.Refusal.Should().BeNull();
        read.Changes.Should().ContainSingle().Which.Should().Match<ImageLineChange>(change => change.Path == "apps/browser/deployment.yaml" && change.From.Written == "example/browser:v1" && change.To.Written == "example/browser:v2");
    }

    [Fact]
    public void The_last_line_of_a_file_that_ends_with_no_new_line_is_read_like_any_other()
    {
        var read = Read(Modified("@@ -3 +3 @@\n-image: example/browser:v1\n\\ No newline at end of file\n+image: example/browser:v2\n\\ No newline at end of file"));

        read.Refusal.Should().BeNull();
        read.Changes.Should().ContainSingle().Which.To.Tag.Should().Be("v2");
    }

    [Fact]
    public void A_digest_written_beside_the_tag_is_part_of_the_version()
    {
        var digest = "sha256:" + new string('a', 64);

        var read = Read(Modified($"@@ -1 +1 @@\n-image: example/browser:v1@sha256:{new string('b', 64)}\n+image: example/browser:v2@{digest}"));

        read.Changes.Should().ContainSingle().Which.To.Digest.Should().Be(digest);
    }

    [Theory]
    [InlineData("@@ -1 +1,2 @@\n-image: example/browser:v1\n+image: example/browser:v2\n+privileged: true", "a line is added or removed")]
    [InlineData("@@ -1,2 +1 @@\n-image: example/browser:v1\n-readOnlyRootFilesystem: true\n+image: example/browser:v2", "a line is added or removed")]
    [InlineData("@@ -1 +1 @@\n-image: example/browser:v1\n+image: example/miner:v2", "something else than the tag")]
    [InlineData("@@ -1 +1 @@\n-image: example/browser:v1\n+image: other.example/example/browser:v2", "something else than the tag")]
    [InlineData("@@ -1 +1 @@\n-image: example/browser:v1\n+image: example/browser:v2 # {\"hostNetwork\": true}", "something else than the tag")]
    [InlineData("@@ -1 +1 @@\n-replicas: 1\n+replicas: 9", "something else than the tag")]
    [InlineData("@@ -1,5 +1,5 @@\n-  - image: example/browser:v1\n   - name: sidecar\n+  - image: example/browser:v2\n     command: [sh]", "a line is added or removed")]
    [InlineData("@@ -1 +1 @@\n-image: example/browser:v1\n+image: example/browser", "something else than the tag")]
    [InlineData("@@ -1 +1 @@\n-  newTag: v1\n+  newTag: v2", "something else than the tag")]
    [InlineData("@@ -1 +1 @@\n-image: example/browser:v1\n+image: example/browser:v2\n@@ -9 +9 @@\n-  hostPID: false\n+  hostPID: true", "something else than the tag")]
    public void Anything_else_than_the_version_of_one_image_on_its_line_is_refused(string patch, string why) =>
        Read(Modified(patch)).Should().Match<ImageOnlyChange>(read => read.Changes.Count == 0 && read.Refusal!.Contains(why));

    [Fact]
    public void A_file_that_is_not_modified_in_place_or_a_list_that_is_not_whole_is_refused()
    {
        Read(Modified(Bump), new BranchFile("apps/miner.yaml", "added", 9, "@@ -0,0 +1 @@\n+image: example/miner:v1")).Refusal.Should().Contain("apps/miner.yaml is added");
        Read(new BranchFile("apps/browser/deployment.yaml", "modified", 900, null)).Refusal.Should().Contain("its lines were not given");
        Read(new BranchFile("apps/browser/deployment.yaml", "removed", 30, "@@ -1 +0,0 @@\n-image: example/browser:v1")).Refusal.Should().Contain("is removed");
        Read().Refusal.Should().Contain("changes no file");
        ImageOnlyChange.Read(new BranchChange("base", 0, 1, [Modified(Bump)], FilesComplete: false), Kinds, "example/infra").Refusal.Should().Contain("whole list");
    }

    [Fact]
    public void The_images_a_diff_adds_are_read_for_the_runner_and_a_text_that_is_not_a_reference_is_never_pullable()
    {
        var added = ImageOnlyChange.AddedIn("diff --git a/x.yaml b/x.yaml\n--- a/x.yaml\n+++ b/x.yaml\n@@ -1 +1,3 @@\n-image: example/browser:v1\n+FROM example/base:9\n+image: example/browser:v2\n+image: \"example/x:1;reboot\"\n+image: example/untagged\n+other: line");

        added.Select(image => image.Written).Should().Equal("example/browser:v2", "example/x:1;reboot");
        added.Select(image => image.IsPullable).Should().Equal(true, false);
        ImageReference.Parse("--privileged:v1")!.IsPullable.Should().BeFalse("an option is not a name");
        ImageReference.Parse("example/browser:v2@sha256:short")!.IsPullable.Should().BeFalse();
    }
}
