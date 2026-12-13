using Cleanup.Core;
using Xunit;

namespace Cleanup.Tests;

public sealed class TaskSummaryMemoryTests
{
    [Fact]public void TaskListsKeepPendingPresenceWithoutLoadingSnapshot()
    {
        using var fixture=new Fixture();var (definition,run)=fixture.Store.CreateSaved(Fixture.Plan(),"内存检查");
        fixture.Store.SavePending(run.Id,new PendingBatch(1,[new Dictionary<string,ValueCell>{{"Id",ValueCell.From(7)}}]));
        Assert.Equal("PRESENT",fixture.Store.LatestRuns().Single().Pending);
        Assert.Equal("PRESENT",fixture.Store.Runs(definition.Id).Single().Pending);
        Assert.Contains("Id",fixture.Store.Task(run.Id).Pending!);
    }
}
