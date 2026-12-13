using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Encodings.Web;

namespace Cleanup.Core;

public sealed record BusinessTable(string Id,string ProfileId,string Schema,string Table,string Name,string Description);
public sealed record BusinessFilter(string Field,string Op,string Value);
public sealed record BusinessPlan
{
    public string TableId{get;init;}="";
    public List<string> Select{get;init;}=[];
    public string Aggregate{get;init;}="rows";
    public string Measure{get;init;}="";
    public string GroupBy{get;init;}="";
    public List<BusinessFilter> Filters{get;init;}=[];
    public int Limit{get;init;}=100;
    public string Note{get;init;}="";
    public string Error{get;init;}="";
}
public sealed record BusinessResult(string Source,string Sql,List<string> Columns,List<List<string>> Rows,string Note);

public sealed class BusinessQuery(Store store,DatabaseAdapter adapter,Agent agent)
{
    public const int MaxResultRows=10000;
    public List<BusinessTable> Catalog()=>store.Settings<BusinessTable>("business-table");
    public void Save(BusinessTable table)
    {
        if(string.IsNullOrWhiteSpace(table.Name)||string.IsNullOrWhiteSpace(table.Table))throw new InvalidOperationException("请填写业务名称并选择表。");
        _=store.Profile(table.ProfileId);store.Save("business-table",table.Id,table);
    }
    public static DbProfile MatchDatabase(IEnumerable<DbProfile> profiles,string name)
    {
        var text=name.Trim();if(text.Length==0)throw new InvalidOperationException("请输入数据库名称。");
        var list=profiles.ToList();var named=list.Where(p=>string.Equals(p.Name,text,StringComparison.OrdinalIgnoreCase)).ToList();
        var matches=named.Count>0?named:list.Where(p=>string.Equals(p.Database,text,StringComparison.OrdinalIgnoreCase)).ToList();
        if(matches.Count==0)throw new InvalidOperationException("没有找到名为“"+text+"”的数据库连接，请先在配置页添加并命名。");
        if(matches.Count>1)throw new InvalidOperationException("名称“"+text+"”对应多个连接，请在配置页给它们设置不同的连接名称。");
        return matches[0];
    }
    public async Task<BusinessResult> Ask(string databaseName,string question,CancellationToken ct,string? modelSecretId=null)
    {
        var profiles=store.Settings<DbProfile>("database");var selected=profiles.SingleOrDefault(p=>p.Id==databaseName)??MatchDatabase(profiles,databaseName);
        var entries=Catalog().Where(e=>e.ProfileId==selected.Id).ToList();if(entries.Count==0)throw new InvalidOperationException("数据库“"+selected.Name+"”还没有可查询的业务表，请先在配置页加入目录。");
        if(entries.Count>40)throw new InvalidOperationException("当前最多向模型提供40张表，请缩小业务目录范围。");
        var schemas=new List<(BusinessTable Entry,DbProfile Profile,List<string> Fields)>();
        foreach(var entry in entries)
        {
            ct.ThrowIfCancellationRequested();var profile=selected;
            var fields=await Fields(profile,entry.Schema,entry.Table,ct);
            schemas.Add((entry,profile,fields));
        }
        var catalog=Codec.Write(schemas.Select(x=>new{x.Entry.Id,x.Entry.Name,x.Entry.Description,Database=x.Profile.Name,Engine=x.Profile.Kind,Table=x.Entry.Schema+"."+x.Entry.Table,Columns=x.Fields}));
        var raw=await agent.BusinessQueryPlan(question.Trim(),catalog,ct,modelSecretId);
        var start=raw.IndexOf('{');var end=raw.LastIndexOf('}');if(start<0||end<start)throw new InvalidDataException("模型没有返回有效查询规划。");
        var plan=JsonSerializer.Deserialize<BusinessPlan>(raw[start..(end+1)],new JsonSerializerOptions{PropertyNameCaseInsensitive=true})??throw new InvalidDataException("查询规划为空。");
        if(!string.IsNullOrWhiteSpace(plan.Error))throw new InvalidOperationException(plan.Error);
        var chosen=schemas.SingleOrDefault(x=>x.Entry.Id==plan.TableId);
        if(chosen.Entry is null)throw new InvalidOperationException("模型选择了目录以外的表，查询已拒绝。");
        return await Execute(chosen.Entry,chosen.Profile,chosen.Fields,plan,ct);
    }
    private async Task<List<string>> Fields(DbProfile profile,string schema,string table,CancellationToken ct)
    {
        await using var db=await adapter.Connect(profile,ct);await using var c=db.CreateCommand();c.CommandTimeout=10;
        c.CommandText=profile.Kind==EngineKind.SqlServer?"SELECT c.name FROM sys.columns c JOIN sys.tables t ON c.object_id=t.object_id JOIN sys.schemas s ON t.schema_id=s.schema_id WHERE s.name=@s AND t.name=@t ORDER BY c.column_id":"SELECT COLUMN_NAME FROM information_schema.COLUMNS WHERE TABLE_SCHEMA=@s AND TABLE_NAME=@t ORDER BY ORDINAL_POSITION";
        DatabaseAdapter.Param(c,"@s",schema);DatabaseAdapter.Param(c,"@t",table);
        await using var r=await c.ExecuteReaderAsync(ct);var fields=new List<string>();while(await r.ReadAsync(ct))fields.Add(r.GetString(0));
        if(fields.Count==0)throw new InvalidOperationException($"业务表 {profile.Name}/{schema}.{table} 不存在或不可读取元数据。");return fields;
    }
    private async Task<BusinessResult> Execute(BusinessTable entry,DbProfile profile,List<string> fields,BusinessPlan plan,CancellationToken ct)
    {
        if(plan.Limit is <1 or >MaxResultRows||plan.Filters.Count>8||plan.Select.Count>12)throw new InvalidOperationException("查询范围超出限制，单次最多返回10,000行。");
        var allowed=new HashSet<string>(fields,StringComparer.OrdinalIgnoreCase);
        void Check(string field){if(!allowed.Contains(field))throw new InvalidOperationException("模型使用了不存在的字段："+field);}
        foreach(var field in plan.Select)Check(field);if(plan.GroupBy.Length>0)Check(plan.GroupBy);if(plan.Measure.Length>0)Check(plan.Measure);
        if(plan.Aggregate is not ("rows" or "count" or "sum" or "avg"))throw new InvalidOperationException("不支持的统计方式。");
        if(plan.Aggregate is "sum" or "avg" && plan.Measure.Length==0)throw new InvalidOperationException("统计字段缺失。");
        if(plan.Aggregate=="rows"&&(plan.Select.Count==0||plan.GroupBy.Length>0))throw new InvalidOperationException("明细查询字段无效。");
        await using var db=await adapter.Connect(profile,ct);await using var cmd=db.CreateCommand();cmd.CommandTimeout=10;
        var kind=profile.Kind;var q=(string s)=>DatabaseAdapter.Q(kind,s);var where=new List<string>();
        for(var i=0;i<plan.Filters.Count;i++)
        {
            var f=plan.Filters[i];Check(f.Field);if(f.Op is not ("=" or "!=" or ">" or ">=" or "<" or "<="))throw new InvalidOperationException("筛选运算符无效。");
            var param="@p"+i;where.Add(q(f.Field)+" "+(f.Op=="!="?"<>":f.Op)+" "+param);DatabaseAdapter.Param(cmd,param,f.Value);
        }
        var projection=plan.Aggregate switch{"rows"=>string.Join(",",plan.Select.Select(q)),"count"=>"COUNT(*) AS "+q("数量"),"sum"=>"SUM("+q(plan.Measure)+") AS "+q("合计"),_=>"AVG("+q(plan.Measure)+") AS "+q("平均")};
        if(plan.Aggregate!="rows"&&plan.GroupBy.Length>0)projection=q(plan.GroupBy)+","+projection;
        var limit=kind==EngineKind.SqlServer?$"TOP ({plan.Limit}) ":"";
        cmd.CommandText=$"SELECT {limit}{projection} FROM {DatabaseAdapter.Target(kind,entry.Schema,entry.Table)}"+(where.Count>0?" WHERE "+string.Join(" AND ",where):"")+(plan.Aggregate!="rows"&&plan.GroupBy.Length>0?" GROUP BY "+q(plan.GroupBy):"")+(kind==EngineKind.MySql?$" LIMIT {plan.Limit}":"");
        await using var reader=await cmd.ExecuteReaderAsync(ct);var columns=Enumerable.Range(0,reader.FieldCount).Select(reader.GetName).ToList();var rows=new List<List<string>>();long chars=0;
        while(await reader.ReadAsync(ct))
        {
            var row=Enumerable.Range(0,reader.FieldCount).Select(i=>reader.IsDBNull(i)?"NULL":Convert.ToString(reader.GetValue(i))??"").ToList();
            chars+=row.Sum(x=>(long)x.Length);if(chars>8_000_000)throw new InvalidOperationException("查询结果文本超过约8百万字符，请缩小条件或减少字段后重试。");
            rows.Add(row);
        }
        return new(profile.Name+" / "+entry.Name,cmd.CommandText,columns,rows,plan.Note);
    }
    public static string ResultContext(BusinessResult result,bool includeValues)
    {
        var sample=new List<List<string>>();var budget=18000;
        if(includeValues)foreach(var row in result.Rows.Take(50))
        {
            var limited=row.Select(x=>x.Length>200?x[..200]+"…":x).ToList();var size=limited.Sum(x=>x.Length);
            if(size>budget)break;sample.Add(limited);budget-=size;
        }
        var summary=new List<object>();
        if(includeValues)for(var col=0;col<result.Columns.Count;col++)
        {
            var frequency=new Dictionary<string,int>(StringComparer.Ordinal);var nulls=0;var overflow=false;
            foreach(var row in result.Rows)
            {
                var value=row[col];if(value=="NULL"){nulls++;continue;}
                if(frequency.TryGetValue(value,out var n))frequency[value]=n+1;
                else if(frequency.Count<1000)frequency[value]=1;else overflow=true;
            }
            summary.Add(new{Column=result.Columns[col],Nulls=nulls,Distinct=overflow?"超过1000种":frequency.Count.ToString(),TopValues=frequency.OrderByDescending(x=>x.Value).Take(overflow?0:5).Select(x=>new{Value=x.Key.Length>100?x.Key[..100]+"…":x.Key,Count=x.Value})});
        }
        return JsonSerializer.Serialize(new{result.Source,result.Note,result.Sql,Columns=result.Columns,ReturnedRows=result.Rows.Count,AllReturnedRowsSummary=summary,RowsSent=sample.Count,Sample=sample,Warning=includeValues?"频次摘要覆盖本次返回的所有行；只传前50行样本，每格最多200字。未查询到的数据库行不在统计范围内。":"未授权发送业务值，模型只能看到字段、口径、SQL和返回行数。"},new JsonSerializerOptions{WriteIndented=true,Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping});
    }
}
