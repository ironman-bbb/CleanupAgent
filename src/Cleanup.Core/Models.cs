﻿using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace Cleanup.Core;
public enum EngineKind { SqlServer, MySql }
public enum CleanupMode { DeleteOnly, ArchiveThenDelete }
public static class Codec
{
    public static readonly JsonSerializerOptions Options=new(){WriteIndented=true,Converters={new JsonStringEnumConverter()}};
    public static string Write<T>(T value)=>JsonSerializer.Serialize(value,Options);
    public static T Read<T>(string value)=>JsonSerializer.Deserialize<T>(value,Options)??throw new InvalidDataException("数据为空");
    public static string Hash(string value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
public sealed record DbProfile
{
    public string Id{get;init;}=Guid.NewGuid().ToString("N");public string Name{get;init;}="本地数据库";public EngineKind Kind{get;init;}=EngineKind.SqlServer;
    public string Host{get;init;}="(localdb)\\MSSQLLocalDB";public int Port{get;init;}=1433;public string Database{get;init;}="";public string User{get;init;}="";
    public bool WindowsAuthentication{get;init;}=true;public bool TrustCertificate{get;init;}=true;
    [JsonIgnore]public string Fingerprint=>Codec.Hash($"{Kind}|{Host}|{Port}|{Database}|{User}|{WindowsAuthentication}|{TrustCertificate}");
    public override string ToString()=>$"{Name} · {Database}";
}
public sealed record AiProfile
{
    public string Name{get;init;}="默认模型";public string BaseUrl{get;init;}="https://maas.qianwenaiapi.com/compatible-mode/v1";public string Model{get;init;}="qwen-plus";
    public int TimeoutSeconds{get;init;}=120;public bool AllowMetadata{get;init;}=false;
    public List<AiConnection> Backups{get;init;}=[];
}
public sealed record AiConnection(string Name,string BaseUrl,string Model,string SecretId);
public sealed record Column(string Name,string Type,bool Nullable,bool PrimaryKey,string Definition,bool Generated=false);
public sealed record TableShape(string Schema,string Name,List<Column> Columns,int ForeignKeys,int Triggers,string Identity,string? Restriction=null)
{
    [JsonIgnore]public string FullName=>Schema+"."+Name;
    [JsonIgnore]public string Hash=>Codec.Hash(Codec.Write(this));
    [JsonIgnore]public string? Block=>Restriction??(Columns.Count(c=>c.PrimaryKey)!=1?"首版只执行单列主键表。":ForeignKeys>0?"存在外键，需专用关联处理策略。":Triggers>0?"存在触发器，首版不执行。":Columns.Any(c=>c.Generated||!DatabaseAdapter.Supported.Contains(c.Type))?"存在生成列或未支持的字段类型。":Columns.Any(c=>c.Name.StartsWith("__agent_",StringComparison.OrdinalIgnoreCase))?"包含保留的治理字段，不能作为源表。":null);
}
public sealed record ValueCell(string Type,string? Text)
{
    public static ValueCell From(object? value)=>value is null or DBNull?new("null",null):value switch{byte[] b=>new("bytes",Convert.ToBase64String(b)),DateTime d=>new("date",d.ToString("O",CultureInfo.InvariantCulture)),DateTimeOffset d=>new("offset",d.ToString("O",CultureInfo.InvariantCulture)),Guid g=>new("guid",g.ToString()),TimeSpan t=>new("time",t.ToString("c",CultureInfo.InvariantCulture)),_=>new(value.GetType().Name,Convert.ToString(value,CultureInfo.InvariantCulture))};
    public object Value()=>Type switch{"null"=>DBNull.Value,"bytes"=>Convert.FromBase64String(Text!),"date"=>DateTime.Parse(Text!,CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind),"offset"=>DateTimeOffset.Parse(Text!,CultureInfo.InvariantCulture),"guid"=>Guid.Parse(Text!),"time"=>TimeSpan.Parse(Text!,CultureInfo.InvariantCulture),"Boolean"=>bool.Parse(Text!),"Byte"=>byte.Parse(Text!,CultureInfo.InvariantCulture),"Int16"=>short.Parse(Text!,CultureInfo.InvariantCulture),"Int32"=>int.Parse(Text!,CultureInfo.InvariantCulture),"Int64"=>long.Parse(Text!,CultureInfo.InvariantCulture),"UInt16"=>ushort.Parse(Text!,CultureInfo.InvariantCulture),"UInt32"=>uint.Parse(Text!,CultureInfo.InvariantCulture),"UInt64"=>ulong.Parse(Text!,CultureInfo.InvariantCulture),"Decimal"=>decimal.Parse(Text!,CultureInfo.InvariantCulture),"Double"=>double.Parse(Text!,CultureInfo.InvariantCulture),"Single"=>float.Parse(Text!,CultureInfo.InvariantCulture),_=>Text!};
}
public sealed record Filter(string Field,string Operator,List<string> Values);
public sealed record Scope(string TimeField,DateTime Cutoff,List<Filter> Conditions,List<Filter> Preserve);
public sealed record OperationPlan(string SourceId,string SourceFingerprint,string SourceIdentity,TableShape Table,CleanupMode Mode,Scope Scope,string? ArchiveId,string? ArchiveFingerprint,string ArchiveSchema,string ArchiveTable,int BatchSize=1000,int DelayMs=1000)
{
    public string? ArchiveIdentity{get;init;}
    [JsonIgnore]public string Hash=>Codec.Hash(Codec.Write(this));
}
public sealed record PendingBatch(long Count,List<Dictionary<string,ValueCell>> Rows);
public sealed record TaskRecord(string Id,OperationPlan Plan,string PlanHash,string State,long Total,long Cursor,long Deleted,long Archived,long Skipped,string? Error,string? ManifestHash,string? Pending,DateTimeOffset CreatedAt)
{
    [JsonIgnore]public string QueueState{get;init;}="";
    [JsonIgnore]public string Name{get;init;}="";
    [JsonIgnore]public string ConnectionName{get;init;}="";
    [JsonIgnore]public string Table=>Plan.Table.FullName;
    [JsonIgnore]public string Mode=>Plan.Mode==CleanupMode.DeleteOnly?"直接清理":"归档后清理";
    [JsonIgnore]public double Percent=>Total<=0?(State=="已完成"?100:0):Math.Clamp(Cursor*100d/Total,0,100);
    [JsonIgnore]public string Progress=>$"{Cursor:N0} / {Total:N0} · {Percent:N1}%";
    [JsonIgnore]public bool Preparing=>State=="准备中";
    [JsonIgnore]public bool Running=>State is "执行中" or "准备中" or "暂停中";
    [JsonIgnore]public string NextAction=>State switch{"待执行"=>"开始执行","已暂停"=>"继续执行","准备中断"=>"重新准备并继续","已完成"=>"已完成",_=>"继续执行"};
}
public sealed record EventEntry(string Time,string TaskId,string Event,string Detail);
public sealed record ChatMessage(string Role,string Text);
