using Cleanup.Core;
using Xunit;

namespace Cleanup.Tests;

public sealed class BusinessResultContextTests
{
    [Fact]public void ContextRequiresExplicitConsentForBusinessValues()
    {
        var result=new BusinessResult("一车间 / 生产记录","SELECT ...",["设备"],[ ["设备A"],["设备B"] ],"按返回行统计");
        var without=BusinessQuery.ResultContext(result,false);
        Assert.DoesNotContain("设备A",without);Assert.Contains("ReturnedRows",without);
        var with=BusinessQuery.ResultContext(result,true);
        Assert.Contains("设备A",with);Assert.Contains("AllReturnedRowsSummary",with);
    }
    [Fact]public void ContextSamplesAtMostFiftyRows()
    {
        var result=new BusinessResult("测试","SELECT ...",["编号"],Enumerable.Range(1,10000).Select(i=>new List<string>{i.ToString()}).ToList(),"");
        var text=BusinessQuery.ResultContext(result,true);
        Assert.Contains("\"ReturnedRows\": 10000",text);
        Assert.Contains("\"RowsSent\": 50",text);
        Assert.Equal(10000,BusinessQuery.MaxResultRows);
    }
}
