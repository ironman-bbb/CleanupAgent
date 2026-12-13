using System.Diagnostics;
using Cleanup.Core;
using Microsoft.Data.SqlClient;
using Xunit;
namespace Cleanup.Tests;
public sealed class LocalDbTests
{
    [Fact]public async Task RealSqlServerPauseResumeArchiveAndUncertainCommitRecovery()
    {
        if(Environment.GetEnvironmentVariable("CLEANUP_LOCALDB_TEST")!="1")return;
        var instance="CleanupTest_"+Guid.NewGuid().ToString("N");var dir=Path.Combine(Path.GetTempPath(),instance);Directory.CreateDirectory(dir);
        await Local("create",instance,"-s");var master=new SqlConnectionStringBuilder{DataSource="(localdb)\\"+instance,InitialCatalog="master",IntegratedSecurity=true,TrustServerCertificate=true,Pooling=false}.ToString();
        try
        {
            await Exec(master,$"CREATE DATABASE [CleanupTest] ON (NAME=N'CleanupTest',FILENAME=N'{Path.Combine(dir,"data.mdf")}') LOG ON (NAME=N'CleanupTest_log',FILENAME=N'{Path.Combine(dir,"log.ldf")}')");
            var cs=new SqlConnectionStringBuilder(master){InitialCatalog="CleanupTest"}.ToString();
            using var f=new Fixture();var db=new DbProfile{Host="(localdb)\\"+instance,Database="CleanupTest",WindowsAuthentication=true,TrustCertificate=true};f.Store.Save("database",db.Id,db);var adapter=new DatabaseAdapter(f.Store);
            await Exec(cs,"CREATE TABLE dbo.logs(id int PRIMARY KEY,created_at datetime2(7) NOT NULL,status nvarchar(40) NULL,payload varchar(100) NULL,amount decimal(18,4) NULL); WITH n AS(SELECT TOP(600) ROW_NUMBER() OVER(ORDER BY(SELECT NULL)) id FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.logs SELECT id,'2019-01-01T01:02:03.1234567',N'完成','Original',12.3400 FROM n; INSERT dbo.logs VALUES(9999,'2026-01-01',N'保留','retain',0);");
            async Task<OperationPlan> Plan(CleanupMode mode,string history)=>new OperationPlan(db.Id,db.Fingerprint,await adapter.Identity(db,default),await adapter.Inspect(db,"dbo","logs",default),mode,new("created_at",new(2020,1,1),[new("status","=",["完成"])],[]),mode==CleanupMode.ArchiveThenDelete?db.Id:null,mode==CleanupMode.ArchiveThenDelete?db.Fingerprint:null,"dbo",history,300,1000){ArchiveIdentity=mode==CleanupMode.ArchiveThenDelete?await adapter.Identity(db,default):null};
            var direct=await Plan(CleanupMode.DeleteOnly,"history");Assert.Contains("600",await adapter.Count(direct,false,default));var first=f.Store.Create(direct);var runner=new Executor(f.Store);await runner.Start(first.Id,s=>{if(s.StartsWith("已检查"))runner.Pause();});await Wait(runner);
            var paused=f.Store.Task(first.Id);Assert.Equal("已暂停",paused.State);Assert.Equal(300,paused.Cursor);Assert.Equal(300,paused.Deleted);Assert.Equal(301,await Count(cs,"SELECT COUNT(*) FROM dbo.logs"));
            f.Store.Save("database",db.Id,db with{User="credential-repaired",Port=1555});
            await adapter.Validate(direct,default); // LocalDB uses the instance, Windows authentication ignores SQL user.
            await Assert.ThrowsAsync<ConnectionIssue>(()=>adapter.Validate(direct with{SourceIdentity="different-database"},default));
            var reopened=new Store(f.Store.Root);reopened.Recover();var resumed=new Executor(reopened);await resumed.Start(first.Id);await Wait(resumed);var completed=reopened.Task(first.Id);Assert.Equal("已完成",completed.State);Assert.Equal(100,completed.Percent);Assert.Equal(600,completed.Deleted);Assert.Equal(1,await Count(cs,"SELECT COUNT(*) FROM dbo.logs"));
            var empty=f.Store.CreateSaved(direct,"无新增数据时再次执行");var emptyRunner=new Executor(f.Store);await emptyRunner.Start(empty.Run.Id);await Wait(emptyRunner);Assert.Equal("已完成",f.Store.Task(empty.Run.Id).State);Assert.Equal(100,f.Store.Task(empty.Run.Id).Percent);Assert.Equal(0,f.Store.Task(empty.Run.Id).Total);
            var again=f.Store.CreateNextRun(empty.Definition.Id,direct);await emptyRunner.Start(again.Id);await Wait(emptyRunner);Assert.Equal("已完成",f.Store.Task(again.Id).State);Assert.Equal(2,f.Store.Runs(empty.Definition.Id).Count);
            await Exec(cs,"INSERT dbo.logs VALUES(1,'2019-01-01T01:02:03.1234567',N'完成','Original',12.3400),(2,'2019-01-02T01:02:03.1234567',N'完成','Second',1.0000)");
            var archive=await Plan(CleanupMode.ArchiveThenDelete,"logs_history");var archiveTask=f.Store.Create(archive);var changed=false;
            var archiveRunner=new Executor(f.Store){BeforeDeleteForTesting=async()=>{if(!changed){changed=true;await Exec(cs,"UPDATE dbo.logs SET payload='original' WHERE id=1");}}};await archiveRunner.Start(archiveTask.Id);await Wait(archiveRunner);var archived=f.Store.Task(archiveTask.Id);Assert.Equal("已完成",archived.State);Assert.Equal(1,archived.Deleted);Assert.Equal(1,archived.Skipped);Assert.Equal(2,archived.Archived);Assert.Equal(2,await Count(cs,"SELECT COUNT(*) FROM dbo.logs_history"));Assert.Equal(1,await Count(cs,"SELECT COUNT(*) FROM dbo.logs WHERE id=1 AND payload='original'"));
            await Exec(cs,"DELETE dbo.logs WHERE id=1; INSERT dbo.logs VALUES(3,'2019-01-03T01:02:03.1234567',N'完成','uncertain',2.0000)");
            var uncertain=f.Store.Create(await Plan(CleanupMode.ArchiveThenDelete,"uncertain_history"));var fail=new Executor(f.Store){AfterSourceCommitForTesting=()=>throw new IOException("模拟源库提交后本地断点写入失败")};await fail.Start(uncertain.Id);await Wait(fail);var stopped=f.Store.Task(uncertain.Id);Assert.Equal("已暂停",stopped.State);Assert.NotNull(stopped.Pending);Assert.Equal(0,stopped.Cursor);Assert.Equal(0,await Count(cs,"SELECT COUNT(*) FROM dbo.logs WHERE id=3"));
            var recover=new Executor(new Store(f.Store.Root));await recover.Start(uncertain.Id);await Wait(recover);var recovered=f.Store.Task(uncertain.Id);Assert.Equal("已完成",recovered.State);Assert.Equal(1,recovered.Cursor);Assert.Equal(0,recovered.Deleted);Assert.Equal(1,recovered.Skipped);Assert.Equal(1,await Count(cs,"SELECT COUNT(*) FROM dbo.uncertain_history"));Assert.Null(recovered.Pending);
            await Exec(cs,"CREATE TABLE dbo.large_logs(id int PRIMARY KEY,created_at datetime2(7) NOT NULL,payload nvarchar(100) NULL,amount decimal(18,4) NULL); WITH n AS(SELECT TOP(100001) ROW_NUMBER() OVER(ORDER BY(SELECT NULL)) id FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.large_logs SELECT id,'2018-01-01T01:02:03.1234567',CASE WHEN id%2=0 THEN NULL ELSE N'大批量测试' END,12.3400 FROM n;");
            var large=new OperationPlan(db.Id,db.Fingerprint,await adapter.Identity(db,default),await adapter.Inspect(db,"dbo","large_logs",default),CleanupMode.ArchiveThenDelete,new("created_at",new(2020,1,1),[],[]),db.Id,db.Fingerprint,"dbo","large_history",100000,1000){ArchiveIdentity=await adapter.Identity(db,default)};
            var big=f.Store.Create(large);var bigRunner=new Executor(f.Store);await bigRunner.Start(big.Id,s=>{if(s.StartsWith("已检查"))bigRunner.Pause();});await Wait(bigRunner);var bigPaused=f.Store.Task(big.Id);Assert.True(bigPaused.Cursor==100000,bigPaused.Error);Assert.Equal(100000,bigPaused.Deleted);Assert.Equal(100000,bigPaused.Archived);Assert.Equal(100000,await Count(cs,"SELECT COUNT(*) FROM dbo.large_history"));Assert.Equal(1,await Count(cs,"SELECT COUNT(*) FROM dbo.large_logs"));
            var archiveShape=await adapter.Inspect(db,"dbo","large_history",default);f.Store.Save("archive-bound-"+big.Id,"binding",Codec.Hash(large.ArchiveIdentity+"|"+archiveShape.Identity+"|"+archiveShape.Hash));
            await Local("stop",instance,"-k");await Local("start",instance);var afterRestart=await adapter.Identity(db,default);Assert.True(DatabaseIdentity.Same(db,large.SourceIdentity,afterRestart));await adapter.Validate(large,default);
            var last=new Executor(new Store(f.Store.Root));await last.Start(big.Id);await Wait(last);Assert.Equal("已完成",f.Store.Task(big.Id).State);Assert.Equal(100001,f.Store.Task(big.Id).Deleted);Assert.Equal(100001,await Count(cs,"SELECT COUNT(*) FROM dbo.large_history"));

        }
        finally
        {
            SqlConnection.ClearAllPools();try{await Exec(master,"IF DB_ID(N'CleanupTest') IS NOT NULL BEGIN ALTER DATABASE [CleanupTest] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [CleanupTest]; END");}finally{await Local("stop",instance,"-k");await Local("delete",instance);}Directory.Delete(dir,true);
        }
    }
    private static async Task Wait(Executor runner){var until=DateTimeOffset.UtcNow.AddSeconds(300);while(runner.IsRunning){if(DateTimeOffset.UtcNow>until){await runner.Stop();throw new TimeoutException("测试任务未按时完成");}await Task.Delay(30);}}
    private static async Task Exec(string cs,string sql){await using var db=new SqlConnection(cs);await db.OpenAsync();await using var c=db.CreateCommand();c.CommandTimeout=30;c.CommandText=sql;await c.ExecuteNonQueryAsync();}
    private static async Task<long> Count(string cs,string sql){await using var db=new SqlConnection(cs);await db.OpenAsync();await using var c=db.CreateCommand();c.CommandText=sql;return Convert.ToInt64(await c.ExecuteScalarAsync());}
    private static async Task Local(params string[] args){var start=new ProcessStartInfo("SqlLocalDB.exe"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};foreach(var a in args)start.ArgumentList.Add(a);using var process=Process.Start(start)!;var output=process.StandardOutput.ReadToEndAsync();var error=process.StandardError.ReadToEndAsync();await process.WaitForExitAsync();if(process.ExitCode!=0)throw new InvalidOperationException(await output+await error);}
}
