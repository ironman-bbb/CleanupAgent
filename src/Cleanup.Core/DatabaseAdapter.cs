using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using MySqlConnector;
namespace Cleanup.Core;
public sealed record BoundFilter(string Sql,List<(string Name,object Value)> Parameters)
{
    public void Bind(DbCommand command){foreach(var (name,value) in Parameters)DatabaseAdapter.Param(command,name,value);}
}
public sealed class DatabaseAdapter(Store store)
{
    public static readonly HashSet<string> Supported=new(StringComparer.OrdinalIgnoreCase){"tinyint","smallint","mediumint","int","integer","bigint","bit","decimal","numeric","money","smallmoney","float","real","double","char","varchar","nchar","nvarchar","binary","varbinary","blob","tinyblob","mediumblob","longblob","date","datetime","datetime2","smalldatetime","time","uniqueidentifier","datetimeoffset"};
    public static string Q(EngineKind kind,string name){if(string.IsNullOrWhiteSpace(name)||name.Contains('\0'))throw new InvalidOperationException("标识符为空或无效。");return kind==EngineKind.SqlServer?"["+name.Replace("]","]]")+"]":"`"+name.Replace("`","``")+"`";}
    public static string Target(EngineKind kind,string schema,string table)=>Q(kind,schema)+"."+Q(kind,table);
    public static void Param(DbCommand c,string name,object? value,Column? column=null)
    {
        var p=c.CreateParameter();p.ParameterName=name;p.Value=value??DBNull.Value;
        if(p is SqlParameter sql && column is not null)
        {
            sql.SqlDbType=column.Type switch{"date"=>SqlDbType.Date,"datetime"=>SqlDbType.DateTime,"datetime2"=>SqlDbType.DateTime2,"smalldatetime"=>SqlDbType.SmallDateTime,"datetimeoffset"=>SqlDbType.DateTimeOffset,"time"=>SqlDbType.Time,"int"=>SqlDbType.Int,"bigint"=>SqlDbType.BigInt,"smallint"=>SqlDbType.SmallInt,"tinyint"=>SqlDbType.TinyInt,"decimal" or "numeric"=>SqlDbType.Decimal,"money"=>SqlDbType.Money,"smallmoney"=>SqlDbType.SmallMoney,"bit"=>SqlDbType.Bit,"float"=>SqlDbType.Float,"real"=>SqlDbType.Real,"uniqueidentifier"=>SqlDbType.UniqueIdentifier,"binary" or "varbinary"=>SqlDbType.VarBinary,_=>SqlDbType.NVarChar};
            if(column.Type is "decimal" or "numeric"){var parts=Regex.Match(column.Definition,@"\((\d+),(\d+)\)");sql.Precision=byte.Parse(parts.Groups[1].Value);sql.Scale=byte.Parse(parts.Groups[2].Value);}
            if(column.Type is "datetime2" or "datetimeoffset" or "time"){var scale=Regex.Match(column.Definition,@"\((\d+)\)");if(scale.Success)sql.Scale=byte.Parse(scale.Groups[1].Value);}
        }
        c.Parameters.Add(p);
    }
    public static string ExactComparison(EngineKind kind,Column col,string parameter)
    {
        var field=Q(kind,col.Name);if(kind==EngineKind.SqlServer)
        {
            var value=parameter;
            if(col.Type.Contains("char"))
            {
                var parts=col.Definition.Split(" COLLATE ",StringSplitOptions.None);if(parts.Length!=2||!Regex.IsMatch(parts[1],"^[A-Za-z0-9_]+$"))throw new InvalidOperationException("文本字段定义不完整。");
                value=$"CAST({parameter} COLLATE {parts[1]} AS {parts[0]})";
            }
            return $"CONVERT(varbinary(max),{field})=CONVERT(varbinary(max),{value})";
        }
        if(col.Type.Contains("char"))
        {
            var marker=" CHARACTER SET ";var index=col.Definition.IndexOf(marker,StringComparison.Ordinal);if(index<0)throw new InvalidOperationException("MySQL文本编码定义缺失。");var charset=col.Definition[(index+marker.Length)..].Split(' ')[0];if(!Regex.IsMatch(charset,"^[A-Za-z0-9_]+$"))throw new InvalidOperationException("编码定义无效。");return $"BINARY {field}=BINARY CONVERT({parameter} USING {charset})";
        }
        return $"BINARY {field}=BINARY {parameter}";
    }
    public async Task<DbConnection> Connect(DbProfile p,CancellationToken ct)
    {
        DbConnection db;
        if(p.Kind==EngineKind.SqlServer){var host=p.Host;if(!host.StartsWith("(localdb)",StringComparison.OrdinalIgnoreCase)&&!host.Contains('\\')&&!host.Contains(','))host+=","+p.Port;var cs=new SqlConnectionStringBuilder{DataSource=host,InitialCatalog=p.Database,IntegratedSecurity=p.WindowsAuthentication,TrustServerCertificate=p.TrustCertificate,ConnectTimeout=10,Pooling=false};if(!p.WindowsAuthentication){cs.UserID=p.User;cs.Password=store.Secret(p.Id);}db=new SqlConnection(cs.ToString());}
        else db=new MySqlConnection(new MySqlConnectionStringBuilder{Server=p.Host,Port=(uint)p.Port,Database=p.Database,UserID=p.User,Password=store.Secret(p.Id),ConnectionTimeout=10,Pooling=false,SslMode=MySqlSslMode.Preferred,DateTimeKind=MySqlDateTimeKind.Unspecified}.ToString());
        try{await db.OpenAsync(ct);return db;}catch(OperationCanceledException){await db.DisposeAsync();throw;}catch(Exception ex){await db.DisposeAsync();throw ConnectionIssue.From(p,ex);}
    }
    public async Task<string> Identity(DbProfile p,CancellationToken ct){await using var db=await Connect(p,ct);await using var c=db.CreateCommand();c.CommandTimeout=10;c.CommandText=p.Kind==EngineKind.SqlServer?"SELECT CONCAT(CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')),'|',name,'|',CONVERT(nvarchar(40),service_broker_guid)) FROM sys.databases WHERE name=DB_NAME()":"SELECT CONCAT(@@server_uuid,'|',DATABASE())";return Convert.ToString(await c.ExecuteScalarAsync(ct))??throw new InvalidDataException("无法识别数据库身份。");}
    public async Task<List<string>> Tables(DbProfile p,CancellationToken ct)
    {
        await using var db=await Connect(p,ct);await using var c=db.CreateCommand();c.CommandTimeout=10;c.CommandText=p.Kind==EngineKind.SqlServer?"SELECT s.name,t.name FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id WHERE t.is_ms_shipped=0 ORDER BY s.name,t.name":"SELECT TABLE_SCHEMA,TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA=DATABASE() AND TABLE_TYPE='BASE TABLE' ORDER BY TABLE_NAME";await using var r=await c.ExecuteReaderAsync(ct);var list=new List<string>();while(await r.ReadAsync(ct))list.Add(r.GetString(0)+"."+r.GetString(1));return list;
    }
    public async Task<TableShape> Inspect(DbProfile p,string schema,string name,CancellationToken ct)
    {
        await using var db=await Connect(p,ct);await using var c=db.CreateCommand();c.CommandTimeout=10;Param(c,"@s",schema);Param(c,"@t",name);var columns=new List<Column>();string identity;string? restriction=null;int fk,triggers;
        if(p.Kind==EngineKind.SqlServer)
        {
            c.CommandText="""
            SELECT c.name,ty.name,c.is_nullable,CASE WHEN EXISTS(SELECT 1 FROM sys.index_columns ic JOIN sys.indexes i ON i.object_id=ic.object_id AND i.index_id=ic.index_id WHERE i.is_primary_key=1 AND ic.object_id=c.object_id AND ic.column_id=c.column_id) THEN 1 ELSE 0 END,c.is_computed,c.max_length,c.precision,c.scale,ISNULL(c.collation_name,''),c.generated_always_type,t.object_id,t.temporal_type,t.is_memory_optimized,t.is_tracked_by_cdc,t.is_replicated
            FROM sys.columns c JOIN sys.tables t ON t.object_id=c.object_id JOIN sys.schemas s ON s.schema_id=t.schema_id JOIN sys.types ty ON ty.user_type_id=c.user_type_id WHERE s.name=@s AND t.name=@t ORDER BY c.column_id
            """;
            int objectId=0;await using(var r=await c.ExecuteReaderAsync(ct))while(await r.ReadAsync(ct))
            {
                var type=r.GetString(1);var len=Convert.ToInt32(r.GetValue(5));var precision=Convert.ToInt32(r.GetValue(6));var scale=Convert.ToInt32(r.GetValue(7));var coll=r.GetString(8);
                var def=type switch{"varchar" or "char" or "varbinary" or "binary"=>$"{type}({(len==-1?"max":len.ToString())})","nvarchar" or "nchar"=>$"{type}({(len==-1?"max":(len/2).ToString())})","decimal" or "numeric"=>$"{type}({precision},{scale})","datetime2" or "time" or "datetimeoffset"=>$"{type}({scale})","float"=>$"float({precision})",_=>type};
                if(type.Contains("char")){if(!Regex.IsMatch(coll,"^[A-Za-z0-9_]+$"))throw new InvalidOperationException("排序规则无效。");def+=" COLLATE "+coll;}
                columns.Add(new(r.GetString(0),type,r.GetBoolean(2),Convert.ToInt32(r.GetValue(3))==1,def,r.GetBoolean(4)||Convert.ToInt32(r.GetValue(9))>0));objectId=r.GetInt32(10);
                if(Convert.ToInt32(r.GetValue(11))!=0||r.GetBoolean(12)||r.GetBoolean(13)||r.GetBoolean(14))restriction="时态、内存优化、CDC或复制表暂不执行。";
            }
            identity=objectId.ToString();c.CommandText="SELECT (SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID(QUOTENAME(@s)+'.'+QUOTENAME(@t)) OR referenced_object_id=OBJECT_ID(QUOTENAME(@s)+'.'+QUOTENAME(@t))),(SELECT COUNT(*) FROM sys.triggers WHERE parent_id=OBJECT_ID(QUOTENAME(@s)+'.'+QUOTENAME(@t)) AND is_disabled=0),HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','VIEW DEFINITION')";
            await using var counts=await c.ExecuteReaderAsync(ct);await counts.ReadAsync(ct);fk=counts.GetInt32(0);triggers=counts.GetInt32(1);if(Convert.ToInt32(counts.GetValue(2))!=1)restriction="执行前需要数据库VIEW DEFINITION元数据可见性。";
        }
        else
        {
            c.CommandText="SELECT COLUMN_NAME,DATA_TYPE,IS_NULLABLE,COLUMN_KEY,COLUMN_TYPE,EXTRA,IFNULL(COLLATION_NAME,'') FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=@s AND TABLE_NAME=@t ORDER BY ORDINAL_POSITION";
            await using(var r=await c.ExecuteReaderAsync(ct))while(await r.ReadAsync(ct)){var raw=r.GetString(4);var type=r.GetString(1);if(!Regex.IsMatch(raw,"^[A-Za-z]+(?:\\([0-9]+(?:,[0-9]+)?\\))?(?: unsigned)?(?: zerofill)?$"))restriction="存在未支持的完整类型定义。";var coll=r.GetString(6);if(coll.Length>0){if(!Regex.IsMatch(coll,"^[A-Za-z0-9_]+$"))throw new InvalidOperationException("排序规则无效。");raw+=" CHARACTER SET "+coll.Split('_')[0]+" COLLATE "+coll;}columns.Add(new(r.GetString(0),type,r.GetString(2)=="YES",r.GetString(3)=="PRI",raw,r.GetString(5).Contains("GENERATED",StringComparison.OrdinalIgnoreCase)||r.GetString(5).Contains("on update",StringComparison.OrdinalIgnoreCase)));}
            c.CommandText="SELECT (SELECT COUNT(*) FROM information_schema.KEY_COLUMN_USAGE WHERE (TABLE_SCHEMA=@s AND TABLE_NAME=@t AND REFERENCED_TABLE_NAME IS NOT NULL) OR (REFERENCED_TABLE_SCHEMA=@s AND REFERENCED_TABLE_NAME=@t)),(SELECT COUNT(*) FROM information_schema.TRIGGERS WHERE EVENT_OBJECT_SCHEMA=@s AND EVENT_OBJECT_TABLE=@t),(SELECT ENGINE FROM information_schema.TABLES WHERE TABLE_SCHEMA=@s AND TABLE_NAME=@t)";
            await using(var r=await c.ExecuteReaderAsync(ct)){await r.ReadAsync(ct);fk=Convert.ToInt32(r.GetValue(0));triggers=Convert.ToInt32(r.GetValue(1));if(Convert.ToString(r.GetValue(2))!="InnoDB")restriction="仅执行InnoDB源表。";}
            c.CommandText="SHOW GRANTS";var grants=new List<string>();await using(var r=await c.ExecuteReaderAsync(ct))while(await r.ReadAsync(ct))grants.Add(r.GetString(0));if(!grants.Any(g=>g.Contains(" ON *.* ",StringComparison.OrdinalIgnoreCase)&&(g.Contains("ALL PRIVILEGES",StringComparison.OrdinalIgnoreCase)||(g.Contains("SELECT",StringComparison.OrdinalIgnoreCase)&&g.Contains("TRIGGER",StringComparison.OrdinalIgnoreCase)))))restriction="当前账号无法完整确认跨库外键及触发器；首版MySQL执行需要直接授予的全局SELECT和TRIGGER可见性。";
            c.CommandText="SELECT CONCAT(IFNULL(CREATE_TIME,''),'|',IFNULL(ENGINE,'')) FROM information_schema.TABLES WHERE TABLE_SCHEMA=@s AND TABLE_NAME=@t";identity=Convert.ToString(await c.ExecuteScalarAsync(ct))??"";
        }
        if(columns.Count==0)throw new InvalidOperationException("表不存在或元数据不可见。");return new(schema,name,columns,fk,triggers,identity,restriction);
    }
    public static object Parse(Column column,string value)=>column.Type.ToLowerInvariant() switch
    {
        "tinyint" or "smallint" or "mediumint" or "int" or "integer" or "bigint" => column.Definition.Contains("unsigned")?ulong.Parse(value,CultureInfo.InvariantCulture):long.Parse(value,CultureInfo.InvariantCulture),
        "decimal" or "numeric" or "money" or "smallmoney"=>decimal.Parse(value,CultureInfo.InvariantCulture),"float" or "real" or "double"=>double.Parse(value,CultureInfo.InvariantCulture),"bit"=>value.ToLowerInvariant() switch{"true" or "1"=>true,"false" or "0"=>false,_=>throw new FormatException("布尔值需为true/false或1/0。")},
        "date" or "datetime" or "datetime2" or "smalldatetime"=>DateTime.Parse(value,CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind),"datetimeoffset"=>DateTimeOffset.Parse(value,CultureInfo.InvariantCulture),"time"=>TimeSpan.Parse(value,CultureInfo.InvariantCulture),"uniqueidentifier"=>Guid.Parse(value),
        _ when column.Type.Contains("char")=>value,_=>throw new InvalidOperationException("该字段类型不能作为筛选常量。")
    };
    public static BoundFilter Compile(EngineKind kind,TableShape table,Scope scope)
    {
        var time=table.Columns.SingleOrDefault(c=>c.Name==scope.TimeField)??throw new InvalidOperationException("时间字段不存在。");if(time.Type is not ("date" or "datetime" or "datetime2" or "smalldatetime"))throw new InvalidOperationException("请使用date/datetime/datetime2时间字段。");
        var args=new List<(string,object)>{("@cutoff",scope.Cutoff)};var nullGuards=new HashSet<string>();
        string FilterSql(Filter f)
        {
            var col=table.Columns.SingleOrDefault(c=>c.Name==f.Field)??throw new InvalidOperationException("筛选字段不存在："+f.Field);var field=Q(kind,col.Name);
            if(f.Operator is "IS NULL" or "IS NOT NULL")return field+" "+f.Operator;
            if(f.Operator is not ("=" or "<>" or ">" or ">=" or "<" or "<=" or "IN" or "NOT IN" or "LIKE" or "NOT LIKE"))throw new InvalidOperationException("运算符未支持。");
            if(f.Values.Count==0||f.Values.Count>100||(f.Operator is not ("IN" or "NOT IN")&&f.Values.Count!=1))throw new InvalidOperationException("筛选值数量不正确，IN最多100项。");
            if(f.Operator.Contains("LIKE")&&!col.Type.Contains("char"))throw new InvalidOperationException("LIKE只用于文本字段。");
            nullGuards.Add(field);var names=new List<string>();foreach(var value in f.Values){var name="@f"+args.Count;args.Add((name,Parse(col,value)));names.Add(name);}
            return field+" "+f.Operator+" "+(f.Operator is "IN" or "NOT IN"?"("+string.Join(',',names)+")":names[0]);
        }
        if(scope.Conditions.Count+scope.Preserve.Count>20)throw new InvalidOperationException("首版最多20条业务条件。");
        var include=scope.Conditions.Select(FilterSql).ToList();var preserve=scope.Preserve.Select(FilterSql).ToList();
        var sql=Q(kind,time.Name)+" < @cutoff";if(nullGuards.Count>0)sql+=" AND "+string.Join(" AND ",nullGuards.Select(f=>f+" IS NOT NULL"));if(include.Count>0)sql+=" AND ("+string.Join(" AND ",include)+")";if(preserve.Count>0)sql+=" AND NOT ("+string.Join(" OR ",preserve)+")";return new(sql,args);
    }
    public async Task Validate(OperationPlan p,CancellationToken ct)
    {
        var db=store.Profile(p.SourceId);var identity=await Identity(db,ct);if(!DatabaseIdentity.Same(db,p.SourceIdentity,identity))throw new ConnectionIssue(db.Id,DatabaseIdentity.Difference("源数据库",p.SourceIdentity,identity));var current=await Inspect(db,p.Table.Schema,p.Table.Name,ct);if(current.Hash!=p.Table.Hash||current.Block is not null)throw new InvalidOperationException("源表结构、身份或执行条件已变化，请重新分析。");_ = Compile(db.Kind,current,p.Scope);
        if(p.Scope.Cutoff.Year<1970||p.Scope.Cutoff>DateTime.Now)throw new InvalidOperationException("截止时间无效。");if(p.BatchSize is <100 or >1000000||p.DelayMs is <1000 or >3600000)throw new InvalidOperationException("批次100–100万，间隔1–3600秒。");
        if(p.Mode==CleanupMode.ArchiveThenDelete){var target=store.Profile(p.ArchiveId??"");var targetIdentity=await Identity(target,ct);if(target.Kind!=db.Kind||!DatabaseIdentity.Same(target,p.ArchiveIdentity,targetIdentity))throw new ConnectionIssue(target.Id,DatabaseIdentity.Difference("归档数据库",p.ArchiveIdentity,targetIdentity));if(DatabaseIdentity.Same(db,p.ArchiveIdentity,p.SourceIdentity)&&p.ArchiveSchema==p.Table.Schema&&p.ArchiveTable==p.Table.Name)throw new InvalidOperationException("归档表不能是源表。");if(p.ArchiveTable.Length>(db.Kind==EngineKind.SqlServer?128:64))throw new InvalidOperationException("历史表名过长。");_ =Target(db.Kind,p.ArchiveSchema,p.ArchiveTable);}
    }
    public async Task<string> Count(OperationPlan p,bool sample,CancellationToken ct)
    {
        await Validate(p,ct);var profile=store.Profile(p.SourceId);var kind=profile.Kind;var filter=Compile(kind,p.Table,p.Scope);await using var db=await Connect(profile,ct);await using var c=db.CreateCommand();c.CommandTimeout=10;filter.Bind(c);var target=Target(kind,p.Table.Schema,p.Table.Name);
        if(!sample){c.CommandText=$"SELECT {(kind==EngineKind.SqlServer?"COUNT_BIG(*)":"COUNT(*)")} FROM {target} WHERE {filter.Sql}";return $"统计时符合条件：{Convert.ToInt64(await c.ExecuteScalarAsync(ct)):N0} 条（尚未冻结清单，执行前准备数量可能变化）。";}
        var fields=p.Table.Columns.Select(col=>kind==EngineKind.SqlServer?$"LEFT(CONVERT(nvarchar(max),{Q(kind,col.Name)}),200) AS {Q(kind,col.Name)}":$"LEFT(CAST({Q(kind,col.Name)} AS CHAR),200) AS {Q(kind,col.Name)}");var pk=p.Table.Columns.Single(col=>col.PrimaryKey);
        c.CommandText=$"SELECT {(kind==EngineKind.SqlServer?"TOP (20) ":"")}{string.Join(',',fields)} FROM {target} WHERE {filter.Sql} ORDER BY {Q(kind,pk.Name)}{(kind==EngineKind.MySql?" LIMIT 20":"")}";
        await using var r=await c.ExecuteReaderAsync(ct);var lines=new List<string>();while(await r.ReadAsync(ct))lines.Add(string.Join(" | ",Enumerable.Range(0,r.FieldCount).Select(i=>r.GetName(i)+"="+(r.IsDBNull(i)?"NULL":r.GetValue(i)))));return "按主键前20条，非随机样本；仅本地显示：\n"+string.Join("\n",lines);
    }
    public async Task Prepare(TaskRecord task,IProgress<string>? progress,CancellationToken ct)
    {
        await Validate(task.Plan,ct);store.ResetCandidates(task.Id);store.State(task.Id,"准备中");var p=task.Plan;var source=store.Profile(p.SourceId);var kind=source.Kind;var filter=Compile(kind,p.Table,p.Scope);var pk=p.Table.Columns.Single(c=>c.PrimaryKey);
        await using var db=await Connect(source,ct);await using var cmd=db.CreateCommand();cmd.CommandTimeout=600;filter.Bind(cmd);cmd.CommandText=$"SELECT {Q(kind,pk.Name)} FROM {Target(kind,p.Table.Schema,p.Table.Name)} WHERE {filter.Sql} ORDER BY {Q(kind,pk.Name)}";
        var buffer=new List<ValueCell>(2000);long count=0;await using var r=await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess,ct);while(await r.ReadAsync(ct)){buffer.Add(ValueCell.From(r.GetValue(0)));if(buffer.Count==2000){store.AddCandidates(task.Id,count,buffer);count+=buffer.Count;buffer.Clear();progress?.Report($"准备中：已记录{count:N0}个候选主键，尚未清理。");if(new DriveInfo(Path.GetPathRoot(store.Root)!).AvailableFreeSpace<256L*1024*1024)throw new IOException("本地磁盘空间不足。");}}if(buffer.Count>0){store.AddCandidates(task.Id,count,buffer);count+=buffer.Count;}store.Seal(task.Id,ct);
    }
}
