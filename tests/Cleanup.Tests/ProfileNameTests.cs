using Cleanup.Core;
using Xunit;

namespace Cleanup.Tests;

public sealed class ProfileNameTests
{
    [Fact]public void ConnectionNamesAreUniqueIgnoringCaseAndWhitespace()
    {
        using var fixture=new Fixture();var first=new DbProfile{Id="first",Name="一车间",Database="A"};fixture.Store.SaveProfile(first);
        Assert.Throws<InvalidOperationException>(()=>fixture.Store.SaveProfile(new DbProfile{Id="second",Name=" 一车间 ",Database="B"}));
        fixture.Store.SaveProfile(first with{Name="新名称"});
        Assert.Equal("新名称",fixture.Store.Profile("first").Name);
        fixture.Store.SaveProfile(new DbProfile{Id="second",Name="一车间",Database="B"});
    }
}
