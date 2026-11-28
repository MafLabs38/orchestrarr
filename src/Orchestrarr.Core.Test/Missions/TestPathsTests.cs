using Orchestrarr.Core.Missions;

namespace Orchestrarr.Core.Test.Missions;

public sealed class TestPathsTests
{
    [Theory]
    [InlineData("tests/test_cache.py", true)]
    [InlineData("src/__tests__/app.js", true)]
    [InlineData("server.test.js", true)]
    [InlineData("src/Orders.spec.ts", true)]
    [InlineData("pkg/cache_test.go", true)]
    [InlineData("Orchestrarr.Core.Test/OrdersTests.cs", true)]
    [InlineData("pytest.ini", true)]
    [InlineData("conftest.py", true)]
    [InlineData("jest.config.js", true)]
    [InlineData("Vitest.Config.ts", true)]
    [InlineData("requirements.txt", false)]
    [InlineData("package.json", false)]
    [InlineData("src/attestation.py", false)]
    [InlineData("Dockerfile", false)]
    public void A_test_a_test_file_or_a_test_runner_configuration_is_told_by_its_name(string path, bool isTest) =>
        TestPaths.IsTest(path).Should().Be(isTest);
}
