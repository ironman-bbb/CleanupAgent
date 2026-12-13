using Cleanup.Core;
using Microsoft.Data.Sqlite;
using Xunit;
namespace Cleanup.Tests;
public sealed class Fixture:IDisposable
{
    public Store Store{get;}=new(Path.Combine(Path.GetTempPath(),"CleanupAgentTests",Guid.NewGuid().ToString("N")));
    public static readonly DbProfile Db=new(){Id="source",Database="test"};
    public static readonly TableShape Shape=new("dbo","logs",[new("id","int",false,true,"int"),new("created_at","datetime2",false,false,"datetime2(7)"),new("status","nvarchar",true,false,"nvarchar(100) COLLATE Latin1_General_100_CI_AS")],0,0,"1");
    public static OperationPlan Plan()=>new(Db.Id,Db.Fingerprint,"identity",Shape,CleanupMode.DeleteOnly,new("created_at",new(2020,1,1),[],[]),null,null,"dbo","logs_History");
    public void Dispose(){SqliteConnection.ClearAllPools();Directory.Delete(Store.Root,true);}
}
public sealed class CoreTests
{
    [Fact]public void RestartRestoresProgressAndPendingBatchWithoutReset(){using var f=new Fixture();var t=f.Store.Create(Fixture.Plan());f.Store.AddCandidates(t.Id,0,[ValueCell.From(1),ValueCell.From(2),ValueCell.From(3)]);f.Store.Seal(t.Id,default);f.Store.Checkpoint(t.Id,1,1,0,0);f.Store.SavePending(t.Id,new(1,[new(){["id"]=ValueCell.From(2)}]));f.Store.State(t.Id,"执行中");var reopened=new Store(f.Store.Root);reopened.Recover();var loaded=reopened.Task(t.Id);Assert.Equal(1,loaded.Cursor);Assert.Equal(1,loaded.Deleted);Assert.NotNull(loaded.Pending);Assert.Equal("已暂停",loaded.State);Assert.Equal(100d/3,loaded.Percent,4);Assert.Equal(2,Assert.Single(reopened.Keys(t.Id,loaded.Cursor,1)).Value());}
    [Fact]public void CandidateTamperingChangesManifest(){using var f=new Fixture();var t=f.Store.Create(Fixture.Plan());f.Store.AddCandidates(t.Id,0,[ValueCell.From(1)]);f.Store.Seal(t.Id,default);var original=f.Store.Task(t.Id).ManifestHash;using var db=f.Store.Open();using var c=db.CreateCommand();c.CommandText="UPDATE candidates SET payload=@p";c.Parameters.AddWithValue("@p",Codec.Write(ValueCell.From(9)));c.ExecuteNonQuery();Assert.NotEqual(original,f.Store.Manifest(t.Id,default));}
    [Fact]public void PlanTamperingBlocksTaskRead(){using var f=new Fixture();var t=f.Store.Create(Fixture.Plan());using var db=f.Store.Open();using var c=db.CreateCommand();c.CommandText="UPDATE tasks SET plan=@p";c.Parameters.AddWithValue("@p",Codec.Write(t.Plan with{Scope=t.Plan.Scope with{Cutoff=new(2025,1,1)}}));c.ExecuteNonQuery();Assert.Throws<InvalidDataException>(()=>f.Store.Task(t.Id));}
    [Fact]public void FilterValuesAreParametersAndNullsPreserved(){var scope=new Scope("created_at",new(2020,1,1),[new("status","IN",["完成","x'; DELETE logs;"])],[new("id","=",["2"])]);var filter=DatabaseAdapter.Compile(EngineKind.SqlServer,Fixture.Shape,scope);Assert.DoesNotContain("DELETE",filter.Sql);Assert.Contains("IS NOT NULL",filter.Sql);Assert.Contains("AND NOT",filter.Sql);Assert.Contains(filter.Parameters,a=>Equals(a.Value,"x'; DELETE logs;"));}
    [Theory][InlineData("DROP")][InlineData("= 1; DELETE")][InlineData("OR 1=1")]
    public void ArbitrarySqlOperatorsRejected(string op)=>Assert.Throws<InvalidOperationException>(()=>DatabaseAdapter.Compile(EngineKind.SqlServer,Fixture.Shape,new("created_at",new(2020,1,1),[new("status",op,["x"])],[])));
    [Fact]public void UnknownFieldsAndWrongTypesRejected(){Assert.Throws<InvalidOperationException>(()=>DatabaseAdapter.Compile(EngineKind.MySql,Fixture.Shape,new("created_at",new(2020,1,1),[new("other","=",["x"])],[])));Assert.Throws<FormatException>(()=>DatabaseAdapter.Compile(EngineKind.SqlServer,Fixture.Shape,new("created_at",new(2020,1,1),[new("id","=",["oops"])],[])));}
    [Fact]public void ExactTextComparisonUsesSourceEncoding(){var col=new Column("name","varchar",false,false,"varchar(100) COLLATE Cyrillic_General_CI_AS");var sql=DatabaseAdapter.ExactComparison(EngineKind.SqlServer,col,"@value");Assert.Contains("COLLATE Cyrillic_General_CI_AS",sql);Assert.Contains("varbinary",sql);}
    [Fact]public void ProgressDoesNotClaimSkippedRowsWereDeleted(){var t=new TaskRecord("x",Fixture.Plan(),Fixture.Plan().Hash,"已完成",100,100,80,0,20,null,null,null,DateTimeOffset.UtcNow);Assert.Equal(100,t.Percent);Assert.Equal(80,t.Deleted);Assert.Equal(20,t.Skipped);Assert.Equal("已完成",t.NextAction);}
    [Fact]public void SameUnfinishedScopeCannotBeQueuedTwice(){using var f=new Fixture();var p=Fixture.Plan();f.Store.Create(p);Assert.Throws<InvalidOperationException>(()=>f.Store.Create(p));}
    [Fact]public void StructuredValuesRoundTripPrecisely(){foreach(var v in new object[]{123,123456789123L,12.3400m,new DateTime(2020,1,1).AddTicks(1234567),Guid.NewGuid(),new byte[]{0,255},TimeSpan.FromMilliseconds(123)})Assert.Equal(v,Codec.Read<ValueCell>(Codec.Write(ValueCell.From(v))).Value());}
    [Fact]public void SecretsAreEncrypted(){using var f=new Fixture();f.Store.SetSecret("x","test-secret");Assert.Equal("test-secret",f.Store.Secret("x"));Assert.DoesNotContain("test-secret",System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Directory.GetFiles(Path.Combine(f.Store.Root,"secrets")).Single())));}
    [Fact]public void EndpointNormalizedAndUnsafeLocationsRejected(){Assert.Equal("https://example.com/v1/chat/completions",Agent.Endpoint("https://example.com/v1/").ToString());Assert.Throws<InvalidOperationException>(()=>Agent.Endpoint("http://example.com"));Assert.Throws<InvalidOperationException>(()=>Agent.Endpoint("https://example.com/v1?key=secret"));}
}
