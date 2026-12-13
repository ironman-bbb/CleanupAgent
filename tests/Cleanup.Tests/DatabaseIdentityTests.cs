using Cleanup.Core;
using Xunit;
namespace Cleanup.Tests;
public sealed class DatabaseIdentityTests
{
    private const string Old="PC\\LOCALDB#C6027A6E|Test|F47FA769-A0EF-4DFC-809B-CBEE4B93B1A5";
    private const string Current="PC\\LOCALDB#3B345280|Test|F47FA769-A0EF-4DFC-809B-CBEE4B93B1A5";
    [Fact]public void LocalDbRestartKeepsDatabaseIdentity()=>Assert.True(DatabaseIdentity.Same(Fixture.Db,Old,Current));
    [Theory][InlineData("OTHER\\LOCALDB#3B345280|Test|F47FA769-A0EF-4DFC-809B-CBEE4B93B1A5")][InlineData("PC\\LOCALDB#3B345280|Other|F47FA769-A0EF-4DFC-809B-CBEE4B93B1A5")][InlineData("PC\\LOCALDB#3B345280|Test|F47FA769-A0EF-4DFC-809B-CBEE4B93B1A6")]
    public void RealDatabaseChangesRemainBlocked(string other)=>Assert.False(DatabaseIdentity.Same(Fixture.Db,Old,other));
    [Fact]public void NormalSqlServerAndMySqlDoNotIgnoreServerChanges(){Assert.False(DatabaseIdentity.Same(Fixture.Db with{Host="server"},Old,Current));Assert.False(DatabaseIdentity.Same(Fixture.Db with{Kind=EngineKind.MySql},Old,Current));}
    [Fact]public void MissingDatabaseGuidDoesNotAllowRuntimeNameNormalization(){Assert.False(DatabaseIdentity.Same(Fixture.Db,"PC\\LOCALDB#11|Test|","PC\\LOCALDB#22|Test|"));Assert.False(DatabaseIdentity.Same(Fixture.Db,null,null));}
}
