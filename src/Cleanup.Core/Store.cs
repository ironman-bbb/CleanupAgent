using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
namespace Cleanup.Core;
public sealed partial class Store
{
    public string Root{get;}
    public Store(string? root=null)
    {
        Root=root??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"CleanupAgent");Directory.CreateDirectory(Root);
        using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="""
        PRAGMA journal_mode=WAL;
        CREATE TABLE IF NOT EXISTS settings(kind TEXT,id TEXT,payload TEXT,PRIMARY KEY(kind,id));
        CREATE TABLE IF NOT EXISTS tasks(id TEXT PRIMARY KEY,plan TEXT,hash TEXT,state TEXT,total INTEGER DEFAULT 0,cursor INTEGER DEFAULT 0,deleted INTEGER DEFAULT 0,archived INTEGER DEFAULT 0,skipped INTEGER DEFAULT 0,error TEXT,manifest TEXT,pending TEXT,created TEXT);
        CREATE TABLE IF NOT EXISTS candidates(task TEXT,seq INTEGER,payload TEXT,PRIMARY KEY(task,seq));
        CREATE TABLE IF NOT EXISTS events(seq INTEGER PRIMARY KEY AUTOINCREMENT,time TEXT,task TEXT,event TEXT,detail TEXT);
        """;cmd.ExecuteNonQuery();
    }
    public SqliteConnection Open(){var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(Root,"cleanup.db"),Pooling=false,DefaultTimeout=15}.ToString());db.Open();return db;}
    public void Save<T>(string kind,string id,T value){using var db=Open();using var c=db.CreateCommand();c.CommandText="INSERT INTO settings VALUES(@k,@i,@p) ON CONFLICT(kind,id) DO UPDATE SET payload=excluded.payload";c.Parameters.AddWithValue("@k",kind);c.Parameters.AddWithValue("@i",id);c.Parameters.AddWithValue("@p",Codec.Write(value));c.ExecuteNonQuery();}
    public void SaveProfile(DbProfile profile)
    {
        var name=profile.Name.Trim();if(name.Length==0)throw new InvalidOperationException("连接名称不能为空。");
        if(Settings<DbProfile>("database").Any(p=>p.Id!=profile.Id&&string.Equals(p.Name.Trim(),name,StringComparison.OrdinalIgnoreCase)))throw new InvalidOperationException("连接名称“"+name+"”已存在，请使用唯一名称。");
        Save("database",profile.Id,profile with{Name=name});
    }
    public List<T> Settings<T>(string kind){using var db=Open();using var c=db.CreateCommand();c.CommandText="SELECT payload FROM settings WHERE kind=@k ORDER BY rowid";c.Parameters.AddWithValue("@k",kind);using var r=c.ExecuteReader();var values=new List<T>();while(r.Read())values.Add(Codec.Read<T>(r.GetString(0)));return values;}
    public void DeleteSetting(string kind,string id){using var db=Open();using var c=db.CreateCommand();c.CommandText="DELETE FROM settings WHERE kind=@k AND id=@i";c.Parameters.AddWithValue("@k",kind);c.Parameters.AddWithValue("@i",id);c.ExecuteNonQuery();}
    public DbProfile Profile(string id)=>Settings<DbProfile>("database").SingleOrDefault(p=>p.Id==id)??throw new InvalidOperationException("数据库连接不存在。");
    private string SecretPath(string id)=>Path.Combine(Root,"secrets",Codec.Hash(id)+".bin");
    public void SetSecret(string id,string text){Directory.CreateDirectory(Path.Combine(Root,"secrets"));var path=SecretPath(id);var temp=path+".tmp";File.WriteAllBytes(temp,ProtectedData.Protect(Encoding.UTF8.GetBytes(text),null,DataProtectionScope.CurrentUser));File.Move(temp,path,true);}
    public string Secret(string id)=>File.Exists(SecretPath(id))?Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(SecretPath(id)),null,DataProtectionScope.CurrentUser)):"";
    public TaskRecord Create(OperationPlan plan)
    {
        if(Tasks().Any(t=>t.PlanHash==plan.Hash&&t.State is not ("已完成" or "已结束")))throw new InvalidOperationException("已有相同范围的未完成任务，请到任务页继续，避免重复创建。");
        var id=Guid.NewGuid().ToString("N");using var db=Open();using var c=db.CreateCommand();c.CommandText="INSERT INTO tasks(id,plan,hash,state,created) VALUES(@i,@p,@h,'待执行',@at)";c.Parameters.AddWithValue("@i",id);c.Parameters.AddWithValue("@p",Codec.Write(plan));c.Parameters.AddWithValue("@h",plan.Hash);c.Parameters.AddWithValue("@at",DateTimeOffset.UtcNow.ToString("O"));c.ExecuteNonQuery();Audit(id,"用户确认","已确认操作条件和目标；准备主键清单后执行。范围哈希 "+plan.Hash);return Task(id);
    }
    public List<TaskRecord> Tasks(bool includePending=true)
    {
        using var db=Open();using var c=db.CreateCommand();c.CommandText="SELECT id,plan,hash,state,total,cursor,deleted,archived,skipped,error,manifest,"+(includePending?"pending":"CASE WHEN pending IS NULL THEN NULL ELSE 'PRESENT' END")+",created FROM tasks ORDER BY rowid DESC";using var r=c.ExecuteReader();var values=new List<TaskRecord>();while(r.Read())values.Add(ReadTask(r));return values;
    }
    private static TaskRecord ReadTask(SqliteDataReader r)
    {
        var p=Codec.Read<OperationPlan>(r.GetString(1));if(p.Hash!=r.GetString(2))throw new InvalidDataException("任务方案哈希不匹配，禁止继续。");
        return new(r.GetString(0),p,r.GetString(2),r.GetString(3),r.GetInt64(4),r.GetInt64(5),r.GetInt64(6),r.GetInt64(7),r.GetInt64(8),r.IsDBNull(9)?null:r.GetString(9),r.IsDBNull(10)?null:r.GetString(10),r.IsDBNull(11)?null:r.GetString(11),DateTimeOffset.Parse(r.GetString(12)));
    }
    public TaskRecord Task(string id){using var db=Open();using var c=db.CreateCommand();c.CommandText="SELECT id,plan,hash,state,total,cursor,deleted,archived,skipped,error,manifest,pending,created FROM tasks WHERE id=@i";c.Parameters.AddWithValue("@i",id);using var r=c.ExecuteReader();return r.Read()?ReadTask(r):throw new InvalidOperationException("任务不存在。");}
    public void State(string id,string state,string? error=null){using var db=Open();using var c=db.CreateCommand();c.CommandText="UPDATE tasks SET state=@s,error=@e WHERE id=@i";c.Parameters.AddWithValue("@i",id);c.Parameters.AddWithValue("@s",state);c.Parameters.AddWithValue("@e",(object?)error??DBNull.Value);c.ExecuteNonQuery();Audit(id,state,error??"");}
    public void Recover(){foreach(var t in Tasks().Where(t=>t.Running)){State(t.Id,t.State=="准备中"?"准备中断":"已暂停",t.Pending is null?"程序上次未正常退出，断点已保留。": "上次批次结果需核对；继续时使用原批次快照复查，已不存在记录计为跳过，不重复认定删除成功。");}}
    public void ResetCandidates(string id){using var db=Open();using var c=db.CreateCommand();c.CommandText="DELETE FROM candidates WHERE task=@i; UPDATE tasks SET total=0,cursor=0,manifest=NULL,pending=NULL WHERE id=@i";c.Parameters.AddWithValue("@i",id);c.ExecuteNonQuery();}
    public void AddCandidates(string id,long offset,IReadOnlyList<ValueCell> keys)
    {
        using var db=Open();using var tx=db.BeginTransaction();using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="INSERT INTO candidates VALUES(@t,@s,@p)";c.Parameters.AddWithValue("@t",id);var seq=c.Parameters.Add("@s",SqliteType.Integer);var payload=c.Parameters.Add("@p",SqliteType.Text);foreach(var key in keys){seq.Value=++offset;payload.Value=Codec.Write(key);c.ExecuteNonQuery();}c.CommandText="UPDATE tasks SET total=@s WHERE id=@t";c.ExecuteNonQuery();tx.Commit();
    }
    public List<ValueCell> Keys(string id,long cursor,int count){using var db=Open();using var c=db.CreateCommand();c.CommandText="SELECT payload FROM candidates WHERE task=@i AND seq>@s ORDER BY seq LIMIT @n";c.Parameters.AddWithValue("@i",id);c.Parameters.AddWithValue("@s",cursor);c.Parameters.AddWithValue("@n",count);using var r=c.ExecuteReader();var keys=new List<ValueCell>();while(r.Read())keys.Add(Codec.Read<ValueCell>(r.GetString(0)));return keys;}
    public string Manifest(string id,CancellationToken ct)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);using var db=Open();using var c=db.CreateCommand();c.CommandText="SELECT seq,payload FROM candidates WHERE task=@i ORDER BY seq";c.Parameters.AddWithValue("@i",id);using var r=c.ExecuteReader();long n=0;while(r.Read()){ct.ThrowIfCancellationRequested();if(r.GetInt64(0)!=++n)throw new InvalidDataException("候选清单序号不连续。");hash.AppendData(Encoding.UTF8.GetBytes(r.GetString(1)+"\n"));}if(Task(id).Total!=n)throw new InvalidDataException("候选数量不一致。");return Convert.ToHexString(hash.GetHashAndReset());
    }
    public void Seal(string id,CancellationToken ct){var hash=Manifest(id,ct);using var db=Open();using var c=db.CreateCommand();c.CommandText="UPDATE tasks SET manifest=@h WHERE id=@i";c.Parameters.AddWithValue("@h",hash);c.Parameters.AddWithValue("@i",id);c.ExecuteNonQuery();}
    public void SavePending(string id,PendingBatch batch){using var db=Open();using var c=db.CreateCommand();c.CommandText="UPDATE tasks SET pending=@p WHERE id=@i";c.Parameters.AddWithValue("@p",Codec.Write(batch));c.Parameters.AddWithValue("@i",id);c.ExecuteNonQuery();}
    public void Checkpoint(string id,long count,long deleted,long archived,long skipped)
    {
        using var db=Open();using var tx=db.BeginTransaction();using var c=db.CreateCommand();c.Transaction=tx;c.CommandText="UPDATE tasks SET cursor=cursor+@n,deleted=deleted+@d,archived=archived+@a,skipped=skipped+@s,pending=NULL WHERE id=@i AND cursor+@n<=total";c.Parameters.AddWithValue("@n",count);c.Parameters.AddWithValue("@d",deleted);c.Parameters.AddWithValue("@a",archived);c.Parameters.AddWithValue("@s",skipped);c.Parameters.AddWithValue("@i",id);if(c.ExecuteNonQuery()!=1)throw new InvalidDataException("任务断点越界。");tx.Commit();Audit(id,"断点已保存",$"本批检查{count}；清理{deleted}；归档确认{archived}；跳过{skipped}");
    }
    public void Audit(string id,string evt,string detail){using var db=Open();using var c=db.CreateCommand();c.CommandText="INSERT INTO events(time,task,event,detail) VALUES(@at,@i,@e,@d)";c.Parameters.AddWithValue("@at",DateTimeOffset.UtcNow.ToString("O"));c.Parameters.AddWithValue("@i",id);c.Parameters.AddWithValue("@e",evt);c.Parameters.AddWithValue("@d",detail);c.ExecuteNonQuery();}
    public List<EventEntry> Events(string id){using var db=Open();using var c=db.CreateCommand();c.CommandText="SELECT time,task,event,detail FROM events WHERE task=@i ORDER BY seq DESC LIMIT 100";c.Parameters.AddWithValue("@i",id);using var r=c.ExecuteReader();var values=new List<EventEntry>();while(r.Read())values.Add(new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3)));return values;}
}
