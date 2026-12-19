using AwesomeAssertions;
using NSubstitute;
using Orchestrarr.Core.Approvals;
using Orchestrarr.Core.Missions;
using Orchestrarr.Host.Missions;

namespace Orchestrarr.Host.Test;

public sealed class EarlierTriesReaderTests
{
    [Fact]
    public void No_trail_or_one_that_cannot_be_read_is_no_earlier_try_and_the_work_goes_on()
    {
        var missions = Substitute.For<IMissionStore>();
        missions.ForProblem("p-1").Returns([]);
        var unreadable = Substitute.For<IAuditLog>();
        unreadable.About(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<int>()).Returns(_ => throw new StorageUnavailableException("the file is locked"));

        EarlierTriesReader.Of(null, missions, "p-1").Should().BeEmpty();
        EarlierTriesReader.Of(unreadable, missions, "p-1").Should().BeEmpty();
    }
}
