using Cleanup.Core;
using Xunit;
namespace Cleanup.Tests;
public sealed class TaskBatchTests
{
    [Fact]public void QueueDeduplicatesAndStopsOnlyChosenItems()
    {
        var queue=new RunQueue();queue.Enqueue("a");queue.Enqueue("b");queue.Enqueue("a");Assert.Equal(2,queue.Count);Assert.Equal("a",queue.Head);queue.Remove(["b"]);Assert.Equal("a",queue.Head);queue.Remove(["a"]);Assert.Null(queue.Head);queue.Enqueue("c");queue.Clear();Assert.Equal(0,queue.Count);
    }
    [Fact]public void DeleteRemovesAllRoundsAndCandidatesKeepsOtherTasksAndAudit()
    {
        using var f=new Fixture();var(d,a)=f.Store.CreateSaved(Fixture.Plan(),"删除任务");f.Store.State(a.Id,"已完成");var b=f.Store.CreateNextRun(d.Id,d.Rule);f.Store.AddCandidates(b.Id,0,[ValueCell.From(1)]);f.Store.UpdateExecutionSettings(b.Id,new(200,1000));var(keep,other)=f.Store.CreateSaved(Fixture.Plan() with{Scope=Fixture.Plan().Scope with{Cutoff=new(2021,1,1)}},"保留任务");
        f.Store.DeleteSavedTasks([d.Id]);var reopened=new Store(f.Store.Root);reopened.MigrateSavedTasks();Assert.Equal(keep.Id,Assert.Single(reopened.Settings<SavedTask>("saved-task")).Id);Assert.Equal(other.Id,Assert.Single(reopened.Tasks()).Id);Assert.Empty(reopened.Keys(b.Id,0,10));Assert.Contains(reopened.Events(b.Id),e=>e.Event=="任务已删除");Assert.Empty(reopened.Settings<RunSettings>("run-settings"));
    }
    [Fact]public void BatchDeleteIsRejectedBeforeChangingAnythingIfAnyTaskIsRunning()
    {
        using var f=new Fixture();var(d,a)=f.Store.CreateSaved(Fixture.Plan());var(e,b)=f.Store.CreateSaved(Fixture.Plan() with{BatchSize=200});f.Store.State(b.Id,"执行中");Assert.Throws<InvalidOperationException>(()=>f.Store.DeleteSavedTasks([d.Id,e.Id]));Assert.Equal(2,f.Store.Tasks().Count);Assert.Equal(2,f.Store.Settings<SavedTask>("saved-task").Count);
    }
    [Fact]public void UncertainCommitSnapshotCannotBeDeleted()
    {
        using var f=new Fixture();var(d,a)=f.Store.CreateSaved(Fixture.Plan());f.Store.SavePending(a.Id,new(1,[]));Assert.Throws<InvalidOperationException>(()=>f.Store.DeleteSavedTasks([d.Id]));Assert.NotNull(f.Store.Task(a.Id).Pending);
    }
}
