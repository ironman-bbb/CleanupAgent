using System.Data;
using System.Data.Common;
namespace Cleanup.Core;
public sealed class Executor(Store store)
{
    private readonly SemaphoreSlim gate=new(1,1);private CancellationTokenSource? cancellation;private Task? running;private bool pause;
    internal Func<Task>? BeforeDeleteForTesting {get;init;}
    internal Func<Task>? AfterSourceCommitForTesting {get;init;}
    public bool IsRunning=>running is{IsCompleted:false};public string? ActiveId{get;private set;}
    public Task Start(string id,Action<string>? status=null)
    {
        if(IsRunning)throw new InvalidOperationException("已有任务执行中，请先暂停。");
        var record=store.Task(id);if(record.State is "已完成" or "已结束")throw new InvalidOperationException("本轮已经结束，请从长期任务开始新一轮。");
        pause=false;cancellation?.Dispose();cancellation=new();ActiveId=id;running=Task.Run(()=>Run(id,status,cancellation.Token));return Task.CompletedTask;
    }
    public void Pause(){pause=true;if(ActiveId is{} id&&IsRunning){if(store.Task(id).ManifestHash is null)cancellation?.Cancel();store.State(id,"暂停中","等待当前提交块结束后保存断点。");}}
    public async Task Stop(){pause=true;cancellation?.Cancel();if(running is not null)await running;}
    public void CancelPreparation(){cancellation?.Cancel();}
    private async Task Run(string id,Action<string>? status,CancellationToken ct)
    {
        await gate.WaitAsync();var adapter=new DatabaseAdapter(store);
        try
        {
            var task=store.Task(id);store.Audit(id,"执行启动",$"方式={task.Mode}；源={store.Profile(task.Plan.SourceId).Name}/{task.Plan.Table.FullName}；目标={(task.Plan.Mode==CleanupMode.ArchiveThenDelete?store.Profile(task.Plan.ArchiveId!).Name+"/"+task.Plan.ArchiveSchema+"."+task.Plan.ArchiveTable:"无")}；截止={task.Plan.Scope.Cutoff:O}；已检查={task.Cursor:N0}/{task.Total:N0}。");await adapter.Validate(task.Plan,ct);
            if(task.ManifestHash is null){await adapter.Prepare(task,new Progress<string>(text=>status?.Invoke(text)),ct);task=store.Task(id);store.Audit(id,"候选清单完成",$"候选={task.Total:N0}；清单哈希={task.ManifestHash}。");}
            if(store.Manifest(id,ct)!=task.ManifestHash)throw new InvalidDataException("候选清单损坏或被改动，禁止执行。");
            store.State(id,"执行中");
            while(true)
            {
                task=store.Task(id);if(pause){store.State(id,"已暂停");store.Audit(id,"执行暂停",$"已检查={task.Cursor:N0}/{task.Total:N0}；已清理={task.Deleted:N0}；已归档={task.Archived:N0}。");return;}if(task.Cursor>=task.Total){store.State(id,"已完成");store.Audit(id,"执行完成",$"方式={task.Mode}；已检查={task.Cursor:N0}；已清理={task.Deleted:N0}；已归档={task.Archived:N0}；跳过={task.Skipped:N0}。");return;}ct.ThrowIfCancellationRequested();
                await adapter.Validate(task.Plan,ct);
                var options=store.ExecutionSettings(id);var take=task.Pending is null?(int)Math.Min(options.BatchSize,task.Total-task.Cursor):checked((int)Codec.Read<PendingBatch>(task.Pending).Count);
                PendingBatch pending;
                if(task.Pending is not null)pending=Codec.Read<PendingBatch>(task.Pending);
                else
                {
                    while(true)
                    {
                        var keys=store.Keys(id,task.Cursor,take);if(keys.Count!=take)throw new InvalidDataException("候选清单数量与断点不匹配。");
                        try{status?.Invoke($"正在读取本批{take:N0}个候选的行快照，尚未提交。");pending=await Snapshot(adapter,task,keys,ct);break;}
                        catch(SnapshotTooLarge)when(take>1){var requested=take;take=Math.Max(1,take/2);store.Audit(id,"批量内存调整",$"请求{requested:N0}条的快照超过128MiB，本次缩小为{take:N0}条；尚未写归档或删除。");status?.Invoke($"快照超出内存预算，本批缩小为{take:N0}条。");}
                        catch(SnapshotTooLarge){throw new InvalidOperationException("单条记录快照超过128MiB，暂停等待处理大对象。");}
                    }
                }
                if(pending.Count!=take)throw new InvalidDataException("上次批次与当前断点不匹配。");
                if(task.Pending is null)store.SavePending(id,pending);else store.Audit(id,"复核上次批次","使用原始快照重试；已不存在记录计入跳过，不重复认定清理成功。");
                store.Audit(id,"批量开始",$"配置{options.BatchSize:N0}条，本批{pending.Count:N0}个候选；归档与清理按本批提交。");
                status?.Invoke($"正在处理本批{pending.Count:N0}个候选：批量归档校验/清理，提交后更新进度。");
                await using var archive=task.Plan.Mode==CleanupMode.ArchiveThenDelete?await ArchiveGuard.Create(store,adapter,task,pending.Rows,ct):null;
                if(archive is not null)store.Audit(id,"归档读回校验完成",$"本批校验归档={archive.Verified:N0}；尚未删除源行。跨库不是分布式事务。");
                if(BeforeDeleteForTesting is not null)await BeforeDeleteForTesting();
                var deleted=await Delete(adapter,task,pending.Rows,ct);
                if(AfterSourceCommitForTesting is not null)await AfterSourceCommitForTesting();
                store.Checkpoint(id,pending.Count,deleted,archive?.Verified??0,pending.Count-deleted);
                status?.Invoke($"已检查 {task.Cursor+pending.Count:N0}/{task.Total:N0}，本批清理{deleted}条。");
                if(task.Cursor+pending.Count<task.Total&&!pause){var until=DateTimeOffset.UtcNow.AddMilliseconds(options.DelayMs);while(!pause&&DateTimeOffset.UtcNow<until)await Task.Delay((int)Math.Max(1,Math.Min(250,(until-DateTimeOffset.UtcNow).TotalMilliseconds)),ct);}
            }
        }
        catch(OperationCanceledException){var t=store.Task(id);store.State(id,t.ManifestHash is null?"准备中断":"已暂停","操作取消，已完成提交和候选断点保留。");store.Audit(id,"执行取消",$"断点={t.Cursor:N0}/{t.Total:N0}；待复核批次={(t.Pending is null?"无":"有")}。");}
        catch(Exception ex){if(ex is ConnectionIssue issue)store.Save("connection-error",id,issue.ProfileId);var t=store.Task(id);var message=ex is InvalidOperationException or InvalidDataException or IOException?ex.Message:$"{ex.GetType().Name}：数据库执行失败。断点保留，请检查连接、权限、锁等待及最后提交状态。";store.State(id,t.ManifestHash is null?"准备中断":"已暂停",message);store.Audit(id,"执行失败",$"{message}；断点={t.Cursor:N0}/{t.Total:N0}；待复核批次={(t.Pending is null?"无":"有")}。");}
        finally{ActiveId=null;gate.Release();}
    }
    private async Task<PendingBatch> Snapshot(DatabaseAdapter adapter,TaskRecord task,List<ValueCell> keys,CancellationToken ct)
    {
        var p=task.Plan;var source=store.Profile(p.SourceId);var pk=p.Table.Columns.Single(c=>c.PrimaryKey);var filter=DatabaseAdapter.Compile(source.Kind,p.Table,p.Scope);
        await using var db=await adapter.Connect(source,ct);
        var keyRows=keys.Select(k=>new Dictionary<string,ValueCell>{{pk.Name,k}}).ToList();var stage=await BulkOps.Stage(db,source.Kind,[pk],keyRows,ct);
        await using var c=db.CreateCommand();c.CommandTimeout=600;filter.Bind(c);var q=(string s)=>DatabaseAdapter.Q(source.Kind,s);
        c.CommandText=$"SELECT {string.Join(',',p.Table.Columns.Select(col=>q(col.Name)))} FROM {DatabaseAdapter.Target(source.Kind,p.Table.Schema,p.Table.Name)} WHERE {q(pk.Name)} IN (SELECT {q(pk.Name)} FROM {stage}) AND ({filter.Sql})";
        var rows=new List<Dictionary<string,ValueCell>>();long bytes=0;await using var r=await c.ExecuteReaderAsync(CommandBehavior.SequentialAccess,ct);while(await r.ReadAsync(ct)){var row=new Dictionary<string,ValueCell>();for(var i=0;i<r.FieldCount;i++)row.Add(r.GetName(i),ValueCell.From(r.GetValue(i)));bytes+=System.Text.Encoding.UTF8.GetByteCount(Codec.Write(row));if(bytes>BulkOps.SnapshotLimit)throw new SnapshotTooLarge();rows.Add(row);}return new(keys.Count,rows);
    }

    private async Task<long> Delete(DatabaseAdapter adapter,TaskRecord task,List<Dictionary<string,ValueCell>> rows,CancellationToken ct)
    {
        var p=task.Plan;var source=store.Profile(p.SourceId);var kind=source.Kind;var q=(string s)=>DatabaseAdapter.Q(kind,s);var filter=DatabaseAdapter.Compile(kind,p.Table,p.Scope);var pk=p.Table.Columns.Single(c=>c.PrimaryKey);
        await using var db=await adapter.Connect(source,ct);await using(var setup=db.CreateCommand()){setup.CommandText=kind==EngineKind.SqlServer?"SET LOCK_TIMEOUT 2000":"SET SESSION innodb_lock_wait_timeout=2";await setup.ExecuteNonQueryAsync(ct);}
        var stage=await BulkOps.Stage(db,kind,p.Table.Columns,rows,ct);
        await using var tx=await db.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        try
        {
            await using var c=db.CreateCommand();c.Transaction=tx;c.CommandTimeout=600;filter.Bind(c);
            c.CommandText=$"DELETE s FROM {DatabaseAdapter.Target(kind,p.Table.Schema,p.Table.Name)} s WHERE EXISTS (SELECT 1 FROM {stage} p WHERE s.{q(pk.Name)}=p.{q(pk.Name)} AND {BulkOps.Match(kind,p.Table.Columns,"s","p")}) AND ({filter.Sql})";
            var deleted=await c.ExecuteNonQueryAsync(ct);if(deleted<0||deleted>rows.Count)throw new InvalidOperationException("批量删除数量异常，事务回滚。");
            await tx.CommitAsync(ct);return deleted;
        }
        catch{try{await tx.RollbackAsync(CancellationToken.None);}catch{}throw;}
    }

}
public sealed class ArchiveGuard: IAsyncDisposable
{
    private readonly DbConnection connection;private readonly DbTransaction transaction;public long Verified{get;}
    private ArchiveGuard(DbConnection connection,DbTransaction transaction,long verified){this.connection=connection;this.transaction=transaction;Verified=verified;}
    public async ValueTask DisposeAsync(){try{await transaction.RollbackAsync();}finally{await transaction.DisposeAsync();await connection.DisposeAsync();}}
    public static async Task<ArchiveGuard> Create(Store store,DatabaseAdapter adapter,TaskRecord task,List<Dictionary<string,ValueCell>> rows,CancellationToken ct)
    {
        var p=task.Plan;var profile=store.Profile(p.ArchiveId!);if(!DatabaseIdentity.Same(profile,p.ArchiveIdentity,await adapter.Identity(profile,ct)))throw new ConnectionIssue(profile.Id,"归档数据库实际身份发生变化，请修改对应数据库配置；旧断点只可用于原数据库。");var kind=profile.Kind;var q=(string s)=>DatabaseAdapter.Q(kind,s);var target=DatabaseAdapter.Target(kind,p.ArchiveSchema,p.ArchiveTable);var db=await adapter.Connect(profile,ct);
        try
        {
            await using(var exists=db.CreateCommand())
            {
                exists.CommandTimeout=15;DatabaseAdapter.Param(exists,"@s",p.ArchiveSchema);DatabaseAdapter.Param(exists,"@t",p.ArchiveTable);
                exists.CommandText=kind==EngineKind.SqlServer?"SELECT COUNT(*) FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id WHERE s.name=@s AND t.name=@t":"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA=@s AND TABLE_NAME=@t";
                if(Convert.ToInt32(await exists.ExecuteScalarAsync(ct))==0)
                {
                    // A previously created archive cannot silently disappear and be recreated.
                    if(store.Settings<string>("archive-bound-"+task.Id).Count>0)throw new InvalidOperationException("已绑定历史表丢失，禁止自动重建后继续。");
                    var defs=p.Table.Columns.Select(c=>q(c.Name)+" "+c.Definition+(c.Nullable?" NULL":" NOT NULL")).ToList();
                    defs.Add(q("__agent_id")+" char(64) NOT NULL PRIMARY KEY");defs.Add(q("__agent_task")+" varchar(32) NOT NULL");defs.Add(q("__agent_hash")+" char(64) NOT NULL");defs.Add(q("__agent_at")+(kind==EngineKind.SqlServer?" datetime2(7)":" datetime(6)")+" NOT NULL");
                    exists.Parameters.Clear();exists.CommandText="CREATE TABLE "+target+" ("+string.Join(',',defs)+")"+(kind==EngineKind.MySql?" ENGINE=InnoDB":"");await exists.ExecuteNonQueryAsync(ct);store.Audit(task.Id,"创建历史表",target);
                }
            }
            var shape=await adapter.Inspect(profile,p.ArchiveSchema,p.ArchiveTable,ct);
            var expected=p.Table.Columns.Select(c=>c with{PrimaryKey=false,Generated=false}).ToList();
            var actual=shape.Columns.Where(c=>!c.Name.StartsWith("__agent_",StringComparison.OrdinalIgnoreCase)).Select(c=>c with{PrimaryKey=false}).ToList();
            if(Codec.Write(actual)!=Codec.Write(expected)||shape.Columns.Count!=expected.Count+4||shape.Columns.Count(c=>c.PrimaryKey)!=1||!shape.Columns.Single(c=>c.PrimaryKey).Name.Equals("__agent_id",StringComparison.Ordinal)||shape.ForeignKeys>0||shape.Triggers>0||shape.Restriction is not null||shape.Columns.Any(c=>c.Generated))throw new InvalidOperationException("目标表不是兼容的专用历史表，禁止清理源记录。");
            var binding=Codec.Hash(DatabaseIdentity.Stable(profile,await adapter.Identity(profile,ct))+"|"+shape.Identity+"|"+shape.Hash);var previous=store.Settings<string>("archive-bound-"+task.Id).FirstOrDefault();if(previous is not null&&previous!=binding&&previous!=Codec.Hash(p.ArchiveIdentity+"|"+shape.Identity+"|"+shape.Hash))throw new InvalidOperationException("历史表身份或结构变化，禁止继续。");store.Save("archive-bound-"+task.Id,"binding",binding);
            var pk=p.Table.Columns.Single(c=>c.PrimaryKey);string Hash(Dictionary<string,ValueCell> row)=>Codec.Hash(Codec.Write(row));string Entry(Dictionary<string,ValueCell> row)=>Codec.Hash(task.Id+"|"+Codec.Write(row[pk.Name])+"|"+Hash(row));
            var metadata=shape.Columns.Where(col=>col.Name.StartsWith("__agent_",StringComparison.Ordinal)).ToList();
            var stageRows=rows.Select(row=>{var copy=new Dictionary<string,ValueCell>(row);copy["__agent_id"]=ValueCell.From(Entry(row));copy["__agent_task"]=ValueCell.From(task.Id);copy["__agent_hash"]=ValueCell.From(Hash(row));copy["__agent_at"]=ValueCell.From(DateTime.UtcNow);return copy;}).ToList();
            var columns=p.Table.Columns.Concat(metadata).ToList();var stage=await BulkOps.Stage(db,kind,columns,stageRows,ct);var fields=string.Join(',',columns.Select(col=>q(col.Name)));
            await using(var tx=await db.BeginTransactionAsync(ct))
            {
                await using var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandTimeout=600;
                cmd.CommandText=$"INSERT INTO {target} ({fields}) SELECT {string.Join(',',columns.Select(col=>"p."+q(col.Name)))} FROM {stage} p WHERE NOT EXISTS (SELECT 1 FROM {target} a WHERE a.{q("__agent_id")}=p.{q("__agent_id")})";
                await cmd.ExecuteNonQueryAsync(ct);await tx.CommitAsync(ct);
            }
            var guard=await db.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct);
            try
            {
                var expectedHashes=rows.ToDictionary(Entry,Hash);long read=0;
                await using var c=db.CreateCommand();c.Transaction=guard;c.CommandTimeout=600;
                c.CommandText=$"SELECT {string.Join(',',p.Table.Columns.Select(col=>q(col.Name)))},{q("__agent_id")},{q("__agent_hash")},{q("__agent_task")} FROM {target}{(kind==EngineKind.SqlServer?" WITH (HOLDLOCK)":"")} WHERE {q("__agent_id")} IN (SELECT {q("__agent_id")} FROM {stage}){(kind==EngineKind.MySql?" LOCK IN SHARE MODE":"")}";
                await using(var reader=await c.ExecuteReaderAsync(CommandBehavior.SequentialAccess,ct))
                {
                    while(await reader.ReadAsync(ct))
                    {
                        var copy=new Dictionary<string,ValueCell>();for(var i=0;i<p.Table.Columns.Count;i++)copy.Add(p.Table.Columns[i].Name,ValueCell.From(reader.GetValue(i)));
                        var id=reader.GetString(p.Table.Columns.Count);var hash=reader.GetString(p.Table.Columns.Count+1);var job=reader.GetString(p.Table.Columns.Count+2);
                        if(!expectedHashes.TryGetValue(id,out var expectedHash)||hash!=expectedHash||Hash(copy)!=expectedHash||job!=task.Id)throw new InvalidOperationException("批量归档读回校验失败，禁止清理。");read++;
                    }
                }
                if(read!=rows.Count)throw new InvalidOperationException("批量归档读回数量不一致，禁止清理。");
                return new(db,guard,rows.Count);
            }
            catch{await guard.DisposeAsync();throw;}
        }
        catch{await db.DisposeAsync();throw;}
    }
}
