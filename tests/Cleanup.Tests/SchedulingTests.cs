using Cleanup.Core;
using Xunit;
namespace Cleanup.Tests;
public sealed class SchedulingTests
{
    private static DailySchedule Plan()=>new("task",true,new(2,0),new(6,0),"China Standard Time",1);
    [Fact]public void DueCrossingTriggersOnceAndStartupDoesNotCatchUp()
    {
        var s=Plan();var before=new DateTimeOffset(2026,12,12,1,59,59,TimeSpan.FromHours(8));var now=before.AddSeconds(2);Assert.NotNull(ScheduleClock.Due(s,before,now));Assert.Null(ScheduleClock.Due(s,now,now.AddHours(1)));Assert.Null(ScheduleClock.Due(s,now,now));
    }
    [Fact]public void ManualHoldAndDisabledPlansNeverTrigger(){var s=Plan();var now=new DateTimeOffset(2026,12,12,2,0,0,TimeSpan.FromHours(8));Assert.Null(ScheduleClock.Due(s with{ManualHold=true},now.AddSeconds(-1),now));Assert.Null(ScheduleClock.Due(s with{Enabled=false},now.AddSeconds(-1),now));}
    [Fact]public void WindowsCanCrossMidnight(){var s=Plan() with{Start=new(22,0),End=new(6,0)};var due=new DateTimeOffset(2026,12,12,22,0,0,TimeSpan.FromHours(8));Assert.Equal(due.AddHours(8).ToUniversalTime(),ScheduleClock.Deadline(s,due));Assert.Equal(due.AddDays(1).ToUniversalTime(),ScheduleClock.Next(s,due));}
    [Fact]public void CalendarMonthsUseCalendarNotNinetyDays(){using var f=new Fixture();var d=new SavedTask("x","月保留",Fixture.Plan(),0,1){RetainMonths=3};Assert.Equal(new DateTime(2026,9,12),f.Store.Materialize(d,new(2026,12,12)).Scope.Cutoff);Assert.Equal(new DateTime(2025,2,28),f.Store.Materialize(d,new(2025,5,31)).Scope.Cutoff);}
    [Fact]public void ScheduleSurvivesRestartSlotIsDeduplicatedAndDeletionRemovesIt()
    {
        using var f=new Fixture();var(d,run)=f.Store.CreateSaved(Fixture.Plan());var s=Plan() with{TaskId=d.Id};f.Store.SaveSchedule(s);var reopened=new Store(f.Store.Root);Assert.NotNull(reopened.Setting<DailySchedule>("daily-schedule",d.Id));var now=DateTimeOffset.UtcNow;Assert.True(reopened.ClaimSlot(s,now));Assert.False(reopened.ClaimSlot(s,now));reopened.HoldSchedule(d.Id);Assert.True(reopened.Setting<DailySchedule>("daily-schedule",d.Id)!.ManualHold);reopened.DeleteSavedTasks([d.Id]);Assert.Empty(reopened.Settings<DailySchedule>("daily-schedule"));
    }
    [Fact]public void RuleRevisionChangeCannotSilentlyAuthorizeSchedule(){using var f=new Fixture();var(d,run)=f.Store.CreateSaved(Fixture.Plan());f.Store.UpdateDefinition(d);Assert.Throws<InvalidOperationException>(()=>f.Store.SaveSchedule(Plan() with{TaskId=d.Id,Revision=1}));}
    [Fact]public void DesktopTickEnqueuesAndWindowExpiryPreservesRunThenManualStopBlocksAutoResume()
    {
        Exception? error=null;var thread=new Thread(()=>{try
        {
            using var f=new Fixture();f.Store.Save("database",Fixture.Db.Id,Fixture.Db);var(d,run)=f.Store.CreateSaved(Fixture.Plan());var window=new Cleanup.Desktop.MainWindow(f.Store);
            try
            {
                var now=DateTimeOffset.UtcNow;var zone=TimeZoneInfo.FindSystemTimeZoneById("China Standard Time");var start=TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(now.AddSeconds(-5),zone).DateTime);
                f.Store.SaveSchedule(new(d.Id,true,start,null,zone.Id,1));var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
                typeof(Cleanup.Desktop.MainWindow).GetField("scheduleChecked",flags)!.SetValue(window,now.AddSeconds(-10));
                void Tick()=>((Task)typeof(Cleanup.Desktop.MainWindow).GetMethod("TickSchedules",flags)!.Invoke(window,null)!).GetAwaiter().GetResult();Tick();
                var latest=f.Store.Runs(d.Id).First();Assert.NotEqual(run.Id,latest.Id);var queue=(RunQueue)typeof(Cleanup.Desktop.MainWindow).GetField("runQueue",flags)!.GetValue(window)!;Assert.True(queue.Contains(latest.Id));
                var ticket=f.Store.Setting<ScheduleRun>("schedule-run",latest.Id)!;f.Store.Save("schedule-run",latest.Id,ticket with{Deadline=now.AddSeconds(-1)});Tick();Assert.False(queue.Contains(latest.Id));Assert.Equal("WindowPaused",f.Store.Setting<ScheduleRun>("schedule-run",latest.Id)!.State);Assert.Null(f.Store.Task(latest.Id).Pending);
                ((Task)typeof(Cleanup.Desktop.MainWindow).GetMethod("StopRows",flags)!.Invoke(window,new object[]{new List<TaskRecord>{f.Store.Task(latest.Id)}})!).GetAwaiter().GetResult();Tick();Assert.True(f.Store.Setting<DailySchedule>("daily-schedule",d.Id)!.ManualHold);Assert.Equal("Blocked",f.Store.Setting<ScheduleRun>("schedule-run",latest.Id)!.State);
            }
            finally{window.Close();}
        }catch(Exception ex){error=ex;}});thread.SetApartmentState(ApartmentState.STA);thread.Start();Assert.True(thread.Join(TimeSpan.FromSeconds(20)));if(error is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
}
