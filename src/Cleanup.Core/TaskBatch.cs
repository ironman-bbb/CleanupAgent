namespace Cleanup.Core;
// A session-only queue: restarting never starts a database write without a fresh user action.
public sealed class RunQueue
{
    private readonly List<string> ids=[];
    public bool Contains(string id)=>ids.Contains(id);
    public int Count=>ids.Count;
    public string? Head=>ids.FirstOrDefault();
    public void Enqueue(string id){if(!Contains(id))ids.Add(id);}
    public void Remove(IEnumerable<string> selected){var set=selected.ToHashSet();ids.RemoveAll(set.Contains);}
    public void Clear()=>ids.Clear();
}
public sealed partial class Store
{
    public void DeleteSavedTasks(IReadOnlyCollection<string> taskIds)
    {
        var ids=taskIds.Distinct().ToList();var runs=ids.SelectMany(Runs).ToList();
        if(runs.Any(t=>t.Running))throw new InvalidOperationException("请先停止所选任务，等待当前提交块结束后再删除。");
        if(runs.Any(t=>t.Pending is not null))throw new InvalidOperationException("所选任务有结果待核对的提交快照，请先继续原批次完成复核，再删除任务。");
        foreach(var id in ids)_=Definition(id);
        var names=runs.ToDictionary(t=>t.Id,t=>DefinitionForRun(t.Id).Name);
        using var db=Open();using var tx=db.BeginTransaction();
        void Delete(string sql,string value){using var c=db.CreateCommand();c.Transaction=tx;c.CommandText=sql;c.Parameters.AddWithValue("@i",value);c.ExecuteNonQuery();}
        foreach(var run in runs)
        {
            Delete("DELETE FROM candidates WHERE task=@i",run.Id);
            Delete("DELETE FROM tasks WHERE id=@i",run.Id);
            Delete("DELETE FROM settings WHERE (kind IN ('run-link','run-settings','connection-error') AND id=@i)",run.Id);
            Delete("DELETE FROM settings WHERE kind=@i","archive-bound-"+run.Id);
            using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="INSERT INTO events(time,task,event,detail) VALUES(@at,@i,'任务已删除',@d)";c.Parameters.AddWithValue("@at",DateTimeOffset.UtcNow.ToString("O"));c.Parameters.AddWithValue("@i",run.Id);c.Parameters.AddWithValue("@d",$"长期任务{names[run.Id]}已删除；历史审计保留，业务源表和归档表未操作。");c.ExecuteNonQuery();
        }
        foreach(var id in ids){Delete("DELETE FROM settings WHERE kind IN ('saved-task','daily-schedule','schedule-slot') AND id=@i",id);}
        foreach(var run in runs)Delete("DELETE FROM settings WHERE kind='schedule-run' AND id=@i",run.Id);
        tx.Commit();
    }
}
