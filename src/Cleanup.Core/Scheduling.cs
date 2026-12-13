namespace Cleanup.Core;
public sealed record DailySchedule(string TaskId,bool Enabled,TimeOnly Start,TimeOnly? End,string TimeZoneId,int Revision,bool ManualHold=false);
public sealed record ScheduleSlot(string TaskId,DateTimeOffset Due);
public sealed record ScheduleRun(string RunId,string TaskId,DateTimeOffset? Deadline,string State);
public static class ScheduleClock
{
    public static DateTimeOffset At(DateOnly date,TimeOnly time,TimeZoneInfo zone)
    {
        var local=date.ToDateTime(time,DateTimeKind.Unspecified);
        if(zone.IsInvalidTime(local))local=local.AddHours(1);
        var offset=zone.IsAmbiguousTime(local)?zone.GetAmbiguousTimeOffsets(local).Min():zone.GetUtcOffset(local);
        return new DateTimeOffset(local,offset).ToUniversalTime();
    }
    public static DateTimeOffset? Due(DailySchedule s,DateTimeOffset after,DateTimeOffset now)
    {
        if(!s.Enabled||s.ManualHold||now<=after)return null;
        var zone=TimeZoneInfo.FindSystemTimeZoneById(s.TimeZoneId);var day=DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now,zone).DateTime);var due=At(day,s.Start,zone);
        if(due>now)due=At(day.AddDays(-1),s.Start,zone);
        return due>after&&due<=now?due:null;
    }
    public static DateTimeOffset Next(DailySchedule s,DateTimeOffset now)
    {
        var zone=TimeZoneInfo.FindSystemTimeZoneById(s.TimeZoneId);var day=DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now,zone).DateTime);var due=At(day,s.Start,zone);return due>now?due:At(day.AddDays(1),s.Start,zone);
    }
    public static DateTimeOffset? Deadline(DailySchedule s,DateTimeOffset due)
    {
        if(s.End is null)return null;var zone=TimeZoneInfo.FindSystemTimeZoneById(s.TimeZoneId);var day=DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(due,zone).DateTime);if(s.End<=s.Start)day=day.AddDays(1);return At(day,s.End.Value,zone);
    }
}
public sealed partial class Store
{
    public T? Setting<T>(string kind,string id) where T:class
    {
        using var db=Open();using var c=db.CreateCommand();c.CommandText="SELECT payload FROM settings WHERE kind=@k AND id=@i";c.Parameters.AddWithValue("@k",kind);c.Parameters.AddWithValue("@i",id);return c.ExecuteScalar() is string raw?Codec.Read<T>(raw):null;
    }
    public void SaveSchedule(DailySchedule schedule)
    {
        var d=Definition(schedule.TaskId);if(schedule.Revision!=d.Revision)throw new InvalidOperationException("规则版本已变化，请重新核对定时配置。");if(schedule.End==schedule.Start)throw new InvalidOperationException("开始和停止时间不能相同。");_=TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId);Save("daily-schedule",d.Id,schedule);
    }
    public void HoldSchedule(string taskId)
    {
        if(Setting<DailySchedule>("daily-schedule",taskId) is{} s)Save("daily-schedule",taskId,s with{ManualHold=true});
    }
    public bool ClaimSlot(DailySchedule s,DateTimeOffset due)
    {
        if(Setting<ScheduleSlot>("schedule-slot",s.TaskId) is{} old&&old.Due>=due)return false;Save("schedule-slot",s.TaskId,new ScheduleSlot(s.TaskId,due));return true;
    }
}
