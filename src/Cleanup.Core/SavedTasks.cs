using Microsoft.Data.SqlClient;
using MySqlConnector;
namespace Cleanup.Core;
public sealed class ConnectionIssue(string profileId,string message):InvalidOperationException(message)
{
    public string ProfileId{get;}=profileId;
    public static ConnectionIssue From(DbProfile p,Exception ex)
    {
        var reason=ex switch
        {
            SqlException s when s.Number==18456=>"账号或密码错误，或该认证方式不被服务器接受",
            SqlException s when s.Number==4060=>"数据库不存在，或账号没有访问权限",
            MySqlException m when m.Number==1045=>"账号或密码错误，或未获准从当前主机访问",
            MySqlException m when m.Number==1049=>"数据库不存在",
            _=>"无法建立连接，请检查主机、端口、网络、认证及证书配置"
        };
        return new(p.Id,$"连接「{p.Name} / {p.Database}」失败：{reason}。请修改对应数据库配置，保存并测试成功后再继续；任务和断点已保留。");
    }
}
public sealed record SavedTask(string Id,string Name,OperationPlan Rule,int RetainDays,int Revision){public int RetainMonths{get;init;}};
public sealed record RunLink(string RunId,string TaskId,int Revision);
public sealed partial class Store
{
    // Legacy execution rows are preserved; each becomes a reusable task once, without rewriting its frozen plan.
    public void MigrateSavedTasks()
    {
        var linked=Settings<RunLink>("run-link").Select(x=>x.RunId).ToHashSet();
        foreach(var run in Tasks().Where(x=>!linked.Contains(x.Id)))
        {
            var saved=new SavedTask(run.Id,run.Table,run.Plan,0,1);
            Save("saved-task",saved.Id,saved);Save("run-link",run.Id,new RunLink(run.Id,saved.Id,1));
        }
    }
    public SavedTask Definition(string id)=>Settings<SavedTask>("saved-task").Single(x=>x.Id==id);
    public SavedTask DefinitionForRun(string id)=>Definition(Settings<RunLink>("run-link").Single(x=>x.RunId==id).TaskId);
    public List<TaskRecord> Runs(string taskId)
    {
        var ids=Settings<RunLink>("run-link").Where(x=>x.TaskId==taskId).Select(x=>x.RunId).ToHashSet();return Tasks(includePending:false).Where(x=>ids.Contains(x.Id)).ToList();
    }
    public List<TaskRecord> LatestRuns()
    {
        MigrateSavedTasks();var profiles=Settings<DbProfile>("database");
        var links=Settings<RunLink>("run-link").ToDictionary(x=>x.RunId,x=>x.TaskId);var latest=Tasks(includePending:false).GroupBy(t=>links[t.Id]).ToDictionary(g=>g.Key,g=>g.First());
        return Settings<SavedTask>("saved-task").Select(d=>latest[d.Id] with{Name=d.Name,ConnectionName=profiles.FirstOrDefault(p=>p.Id==d.Rule.SourceId)?.ToString()??"连接配置缺失"}).ToList();
    }
    public (SavedTask Definition,TaskRecord Run) CreateSaved(OperationPlan p,string? name=null,int retainDays=0)
    {
        var run=Create(p);var saved=new SavedTask(run.Id,name??p.Table.FullName,p,retainDays,1);Save("saved-task",saved.Id,saved);Save("run-link",run.Id,new RunLink(run.Id,saved.Id,1));return(saved,run);
    }
    public void UpdateDefinition(SavedTask updated)
    {
        var old=Definition(updated.Id);
        if(updated.Rule.SourceId!=old.Rule.SourceId)throw new InvalidOperationException("源连接绑定不能在规则编辑中静默替换，请创建新任务。");
        if(updated.RetainDays is <0 or >36500||string.IsNullOrWhiteSpace(updated.Name))throw new InvalidOperationException("任务名称必填；保留天数需为0–36500。");
        // A pending transaction outcome must be resolved against the original snapshots first.
        if(Runs(old.Id).Any(t=>t.Pending is not null))throw new InvalidOperationException("存在结果待核对的提交块，请先按原规则继续复核，再修改规则。");
        if(Runs(old.Id).Any(t=>t.Running))throw new InvalidOperationException("请先暂停执行再编辑规则。");
        foreach(var run in Runs(old.Id).Where(t=>t.State is not ("已完成" or "已结束")))State(run.Id,"已结束","用户修改规则，旧轮次及断点保留，新规则从新一轮开始。");
        Save("saved-task",old.Id,updated with{Revision=old.Revision+1});
    }
    public OperationPlan Materialize(SavedTask d,DateTime today)=>d.Rule with{Scope=d.Rule.Scope with{Cutoff=d.RetainMonths>0?today.Date.AddMonths(-d.RetainMonths):d.RetainDays>0?today.Date.AddDays(-d.RetainDays):d.Rule.Scope.Cutoff}};
    public TaskRecord CreateNextRun(string taskId,OperationPlan validated,DateTime? businessDate=null)
    {
        var d=Definition(taskId);if(Runs(taskId).Any(t=>t.State is not ("已完成" or "已结束")))throw new InvalidOperationException("本任务有未完成轮次，请继续原轮次。");
        var expected=Materialize(d,businessDate??DateTime.Today);
        if(validated.Hash!=expected.Hash)throw new InvalidOperationException("执行条件与保存规则不一致，请重新核对。");
        var run=Create(validated);Save("run-link",run.Id,new RunLink(run.Id,d.Id,d.Revision));return run;
    }
}

public sealed record RunSettings(int BatchSize,int DelayMs);
public sealed partial class Store
{
    public RunSettings ExecutionSettings(string id)
    {
        using var db=Open();using var c=db.CreateCommand();c.CommandText="SELECT payload FROM settings WHERE kind='run-settings' AND id=@i";c.Parameters.AddWithValue("@i",id);var text=c.ExecuteScalar() as string;var p=Task(id).Plan;return text is null?new(p.BatchSize,p.DelayMs):Codec.Read<RunSettings>(text);
    }
    public void UpdateExecutionSettings(string id,RunSettings settings)
    {
        if(settings.BatchSize is <100 or >1000000||settings.DelayMs is <1000 or >3600000)throw new InvalidOperationException("批量100–100万；间隔1–3600秒。");
        if(Task(id).State is "已完成" or "已结束")throw new InvalidOperationException("本轮已结束，请编辑长期规则后开始新一轮。");
        Save("run-settings",id,settings);Audit(id,"调整运行参数",$"下一提交块生效：每批行数{settings.BatchSize}，间隔{settings.DelayMs/1000}秒；业务范围及断点不变。");
    }
}
