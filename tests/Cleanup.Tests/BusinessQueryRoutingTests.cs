using Cleanup.Core;
using Xunit;

namespace Cleanup.Tests;

public sealed class BusinessQueryRoutingTests
{
    [Fact]public void MatchesSavedConnectionNameBeforePhysicalDatabaseName()
    {
        var first=new DbProfile{Id="a",Name="一车间",Database="Production"};
        var second=new DbProfile{Id="b",Name="二车间",Database="Production"};
        Assert.Equal("a",BusinessQuery.MatchDatabase([first,second],"一车间").Id);
        Assert.Throws<InvalidOperationException>(()=>BusinessQuery.MatchDatabase([first,second],"Production"));
    }
    [Fact]public void RejectsUnknownOrDuplicateConnectionNames()
    {
        var profiles=new[]{new DbProfile{Id="a",Name="生产库"},new DbProfile{Id="b",Name="生产库"}};
        Assert.Throws<InvalidOperationException>(()=>BusinessQuery.MatchDatabase(profiles,"生产库"));
        Assert.Throws<InvalidOperationException>(()=>BusinessQuery.MatchDatabase(profiles,"不存在"));
    }
}
