using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Cleanup.Core;
using Xunit;
namespace Cleanup.Tests;
public sealed class AgentTests
{
    private sealed class Handler(Func<HttpRequestMessage,int,Task<HttpResponseMessage>> reply):HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken ct)=>reply(r,++Calls);
    }
    private static HttpResponseMessage Response(string message)=>new(HttpStatusCode.OK){Content=new StringContent("{\"choices\":[{\"message\":"+message+"}]}",Encoding.UTF8,"application/json")};
    private static void Configure(Store s)=>s.Save("ai","main",new AiProfile{AllowMetadata=true,BaseUrl="https://primary.invalid/v1",Model="primary",Backups=[new("备用","https://backup.invalid/v1","backup","backup-key")]});
    [Fact]public void OriginalModelUsesConfiguredDisplayName()
    {
        var models=Agent.Models(new AiProfile{Name="现场模型",Backups=[new("分析模型","https://example.invalid","analysis","secondary")]});
        Assert.Equal(new[]{"现场模型","分析模型"},models.Select(x=>x.Name));
        Assert.Equal("ai-main",Agent.SelectModel(new AiProfile{Name="现场模型"},"ai-main").SecretId);
    }
    [Fact]public async Task MetadataConsentIsRequiredBeforeAnyNetworkRequest()
    {
        using var f=new Fixture();f.Store.Save("ai","main",new AiProfile());var h=new Handler((_,_)=>throw new Exception("不应联网"));using var http=new HttpClient(h);var agent=new Agent(f.Store,http);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>agent.Chat(Fixture.Db,"dbo","logs",null,[],"清理旧数据",false,_=>{},default));Assert.Equal(0,h.Calls);
    }
    [Fact]public async Task SelectedModelDoesNotAutomaticallySwitch()
    {
        using var f=new Fixture();Configure(f.Store);var hosts=new List<string>();var h=new Handler((r,n)=>{hosts.Add(r.RequestUri!.Host);return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));});using var http=new HttpClient(h);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>new Agent(f.Store,http).Chat(Fixture.Db,"dbo","logs",null,[],"清理旧数据",false,_=>{},default));Assert.Equal(new[]{"primary.invalid"},hosts);
        Assert.Empty(f.Store.Tasks());
    }
    [Fact]public async Task ExplicitlySelectedModelIsUsed()
    {
        using var f=new Fixture();Configure(f.Store);var hosts=new List<string>();var h=new Handler((r,n)=>{hosts.Add(r.RequestUri!.Host);return Task.FromResult(Response("{\"role\":\"assistant\",\"content\":\"请说明时间范围\"}"));});using var http=new HttpClient(h);
        var reply=await new Agent(f.Store,http).Chat(Fixture.Db,"dbo","logs",null,[],"清理旧数据",false,_=>{},default,"backup-key");Assert.Equal(new[]{"backup.invalid"},hosts);Assert.Null(reply.Plan);
    }
    [Theory][InlineData("get_field_values","用户没有允许")][InlineData("execute_sql","未授权工具")]
    public async Task UnapprovedToolsReturnRefusalWithoutOpeningDatabase(string tool,string expected)
    {
        using var f=new Fixture();Configure(f.Store);var h=new Handler(async(r,n)=>{if(n==1)return Response(new JsonObject{["role"]="assistant",["tool_calls"]=new JsonArray(new JsonObject{["id"]="call-1",["type"]="function",["function"]=new JsonObject{["name"]=tool,["arguments"]="{}"}})}.ToJsonString());var body=JsonNode.Parse(await r.Content!.ReadAsStringAsync())!;Assert.Contains(expected,body["messages"]!.AsArray().Last()!["content"]!.GetValue<string>());return Response("{\"role\":\"assistant\",\"content\":\"需要你补充业务规则\"}");});using var http=new HttpClient(h);
        var reply=await new Agent(f.Store,http).Chat(Fixture.Db,"dbo","logs",null,[],"处理数据",false,_=>{},default);Assert.Null(reply.Plan);Assert.Empty(f.Store.Tasks());Assert.Equal(2,h.Calls);
    }
    [Fact]public async Task BadRequestDoesNotBlindlyFailover()
    {
        using var f=new Fixture();Configure(f.Store);var h=new Handler((_,_)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)));using var http=new HttpClient(h);
        await Assert.ThrowsAsync<ModelException>(()=>new Agent(f.Store,http).Chat(Fixture.Db,"dbo","logs",null,[],"处理数据",false,_=>{},default));Assert.Equal(1,h.Calls);
    }
    [Fact]public async Task TimeOnlyProposalToolDoesNotExposeBusinessConditionEditors()
    {
        using var f=new Fixture();Configure(f.Store);var h=new Handler(async(r,_)=>
        {
            var body=JsonNode.Parse(await r.Content!.ReadAsStringAsync())!;var function=body["tools"]!.AsArray().Select(t=>t!["function"]!).Single(t=>t["name"]!.GetValue<string>()=="propose_operation");var fields=function["parameters"]!["properties"]!.AsObject();Assert.False(fields.ContainsKey("conditions"));Assert.False(fields.ContainsKey("preserve"));Assert.True(fields.ContainsKey("time_field"));
            return Response("{\"role\":\"assistant\",\"content\":\"请说明时间字段与截止日期\"}");
        });using var http=new HttpClient(h);var reply=await new Agent(f.Store,http).Chat(Fixture.Db,"dbo","logs",null,[],"按时间归档",false,_=>{},default);Assert.Null(reply.Plan);
    }
}
