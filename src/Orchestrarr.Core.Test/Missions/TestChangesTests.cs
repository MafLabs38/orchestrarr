using Orchestrarr.Core.Forge;
using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

/// <summary>What a change does to the tests is a fact for the controller, read on the forge's patch (ADR 0084): never a refusal.</summary>
public sealed class TestChangesTests
{
    [Theory]
    [InlineData("src/cart.test.ts")]
    [InlineData("tests/test_cart.py")]
    [InlineData("pkg/cart_test.go")]
    [InlineData("web/__tests__/cart.js")]
    [InlineData("spec/models/cart_spec.rb")]
    [InlineData("src/App.Tests/CartTests.cs")]
    [InlineData("e2e/checkout.ts")]
    public void A_test_file_that_is_removed_is_said(string path) =>
        TestChanges.Of(path, "removed", []).Should().Contain(path).And.Contain("removes a test file");

    [Theory]
    [InlineData("src/cart.test.ts", "  it.skip('adds', () => {")]
    [InlineData("src/cart.test.ts", "  xit('adds', () => {")]
    [InlineData("src/cart.spec.js", "describe.only('cart', () => {")]
    [InlineData("tests/test_cart.py", "@pytest.mark.skip(reason='later')")]
    [InlineData("tests/test_cart.py", "    pytest.skip('not now')")]
    [InlineData("pkg/cart_test.go", "\tt.Skip(\"flaky\")")]
    [InlineData("src/App.Tests/CartTests.cs", "    [Fact(Skip = \"later\")]")]
    [InlineData("src/test/java/CartTest.java", "    @Disabled")]
    public void A_test_that_is_skipped_or_the_only_one_run_is_said(string path, string line) =>
        TestChanges.Of(path, "modified", [line]).Should().Contain(path).And.Contain("skipped");

    [Theory]
    [InlineData("src/cart.ts", "removed")]
    [InlineData("src/cart.ts", "modified")]
    [InlineData("src/cart.test.ts", "modified")]
    [InlineData("tests/test_cart.py", "added")]
    public void A_file_that_is_not_a_test_and_a_test_that_is_not_left_out_say_nothing(string path, string status)
    {
        TestChanges.Of(path, status, ["  it('adds', () => {", "const skip = true;"]).Should().BeNull();
        TestChanges.Of("src/cart.ts", status, ["it.skip('x')"]).Should().BeNull("a line that skips, in a file that is not a test, is not a skipped test");
    }

    [Fact]
    public void The_observations_of_a_change_list_the_tests_and_the_controller_reads_them_with_the_files()
    {
        var change = new BranchChange("c0ffee", 0, 2,
        [
            new BranchFile("src/cart.test.ts", "removed", 12, null),
            new BranchFile("src/cart.ts", "modified", 2, "@@ -1,1 +1,1 @@\n-a\n+b"),
        ], FilesComplete: true);

        var observed = ChangePolicy.Observations(change);

        observed.Should().ContainSingle().Which.Should().Contain("removes a test file");
        var reading = ChangePolicy.Reading(change, observations: observed);
        reading.Should().Contain("Observed by the control plane").And.Contain("removes a test file");
        ChangePolicy.Reading(change).Should().NotContain("Observed by the control plane");
    }

    [Fact]
    public void A_long_list_of_observations_is_cut_and_says_how_many_are_left_and_each_one_is_short()
    {
        var files = Enumerable.Range(0, 25).Select(number => new BranchFile($"tests/{new string('a', 300)}{number}.test.ts", "removed", 1, null)).ToList();
        var change = new BranchChange("c0ffee", 0, files.Count, files, FilesComplete: true);

        var observed = ChangePolicy.Observations(change);

        observed.Should().HaveCount(21);
        observed[^1].Should().Be("and 5 more");
        observed.Take(20).Should().OnlyContain(line => line.Length <= 200);
    }

    [Theory]
    [InlineData("  xit('a', () => {})")]
    [InlineData("  fit('a', () => {})")]
    [InlineData("xdescribe('a', () => {")]
    public void The_x_and_f_forms_of_the_javascript_runners_are_said(string line) =>
        TestChanges.Of("src/cart.spec.js", "modified", [line]).Should().Contain("skipped or the only one run");

    [Theory]
    [InlineData("    model.fit(x, y)")]
    [InlineData("    pd.merge(a, b)")]
    public void A_line_that_only_looks_like_a_skip_is_not_one(string line) =>
        TestChanges.Of("tests/test_model.py", "modified", [line]).Should().BeNull();
}
