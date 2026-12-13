using Cleanup.Core;
using Xunit;
namespace Cleanup.Tests;
public sealed class SavedTaskTests
{
    [Fact]public void LegacyMigrationIsIdempotentAndPreservesBindingsAndProgress()
    {
        using var f=new Fixture();f.Store.Save("database",Fixture.Db.Id,Fixture.Db);var run=f.Store.Create(Fixture.Plan());f.Store.AddCandidates(run.Id,0,[ValueCell.From(1),ValueCell.From(2)]);f.Store.Seal(run.Id,default);f.Store.Checkpoint(run.Id,1,1,0,0);f.Store.State(run.Id,"已暂停");
        var reopened=new Store(f.Store.Root);reopened.MigrateSavedTasks();reopened.MigrateSavedTasks();var d=Assert.Single(reopened.Settings<SavedTask>("saved-task"));Assert.Equal(Fixture.Db.Id,d.Rule.SourceId);Assert.Equal(run.Id,Assert.Single(reopened.LatestRuns()).Id);Assert.Equal(1,reopened.Task(run.Id).Cursor);
    }
    [Fact]public void CompletedTaskStartsNewRoundAndRetainsOldResult()
    {
        using var f=new Fixture();var(d,run)=f.Store.CreateSaved(Fixture.Plan(),"长期日志清理");f.Store.State(run.Id,"已完成");var next=f.Store.CreateNextRun(d.Id,d.Rule);Assert.NotEqual(run.Id,next.Id);Assert.Equal(0,next.Cursor);Assert.Equal(2,f.Store.Runs(d.Id).Count);Assert.Equal("已完成",f.Store.Task(run.Id).State);Assert.Equal(next.Id,Assert.Single(f.Store.LatestRuns()).Id);
        Assert.Throws<InvalidOperationException>(()=>f.Store.CreateNextRun(d.Id,d.Rule));
    }
    [Fact]public void RuleEditKeepsOldFrozenPlanAndEndsOldRound()
    {
        using var f=new Fixture();var(d,run)=f.Store.CreateSaved(Fixture.Plan());var revised=d with{Rule=d.Rule with{Scope=d.Rule.Scope with{Cutoff=new(2021,1,1)}},RetainDays=90};f.Store.UpdateDefinition(revised);Assert.Equal("已结束",f.Store.Task(run.Id).State);Assert.Equal(2020,f.Store.Task(run.Id).Plan.Scope.Cutoff.Year);Assert.Equal(2,f.Store.Definition(d.Id).Revision);Assert.Equal(new DateTime(2026,9,2),f.Store.Materialize(f.Store.Definition(d.Id),new(2026,12,1)).Scope.Cutoff);
    }
    [Fact]public void PendingCommitPreventsRuleReplacement()
    {
        using var f=new Fixture();var(d,run)=f.Store.CreateSaved(Fixture.Plan());f.Store.SavePending(run.Id,new(1,[]));Assert.Throws<InvalidOperationException>(()=>f.Store.UpdateDefinition(d));Assert.Equal("待执行",f.Store.Task(run.Id).State);
    }
    [Fact]public void ProfileEditsKeepTaskConnectionIdAndFrozenScope()
    {
        using var f=new Fixture();f.Store.Save("database",Fixture.Db.Id,Fixture.Db);var(d,run)=f.Store.CreateSaved(Fixture.Plan());f.Store.Save("database",Fixture.Db.Id,Fixture.Db with{User="new-user",Host="new-alias"});var reopened=new Store(f.Store.Root);Assert.Equal("new-alias",reopened.Profile(reopened.Definition(d.Id).Rule.SourceId).Host);Assert.Equal(run.PlanHash,reopened.Task(run.Id).PlanHash);
    }
    [Fact]public void RuntimeSettingsPersistWithoutChangingPlanOrCursor()
    {
        using var f=new Fixture();var(_,run)=f.Store.CreateSaved(Fixture.Plan());f.Store.UpdateExecutionSettings(run.Id,new(1000000,2000));Assert.Equal(1000000,new Store(f.Store.Root).ExecutionSettings(run.Id).BatchSize);Assert.Equal(run.PlanHash,f.Store.Task(run.Id).PlanHash);Assert.Throws<InvalidOperationException>(()=>f.Store.UpdateExecutionSettings(run.Id,new(99,1000)));
    }
    [Fact]public void RelativePolicyAndConnectionFailureGuidanceSurviveRestart()
    {
        using var f=new Fixture();var(d,run)=f.Store.CreateSaved(Fixture.Plan(),"保留180天",180);var reopened=new Store(f.Store.Root);Assert.Equal(180,reopened.Definition(d.Id).RetainDays);Assert.Equal(DateTime.Today.AddDays(-180),reopened.Materialize(reopened.Definition(d.Id),DateTime.Today).Scope.Cutoff);
        var issue=ConnectionIssue.From(Fixture.Db,new IOException("internal-password-should-not-appear"));Assert.Equal(Fixture.Db.Id,issue.ProfileId);Assert.Contains("修改对应数据库配置",issue.Message);Assert.DoesNotContain("internal-password",issue.Message);
    }
}
