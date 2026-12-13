using System.Net;
using System.Net.Sockets;

namespace Cleanup.Core;

public sealed record DiscoveredDatabase(string Host,int Port,EngineKind Kind)
{
    public override string ToString()=>$"{Host}:{Port} · {Kind}（待验证）";
}
public static class DatabaseDiscovery
{
    public static async Task<List<DiscoveredDatabase>> Scan24(string subnet,CancellationToken ct)
    {
        var parts=subnet.Trim().Split('.');
        if(parts.Length!=3||parts.Any(x=>!byte.TryParse(x,out _)))throw new InvalidOperationException("请输入前三段 IPv4 地址，例如 192.168.1。");
        var results=new System.Collections.Concurrent.ConcurrentBag<DiscoveredDatabase>();using var gate=new SemaphoreSlim(16);
        var jobs=Enumerable.Range(1,254).SelectMany(last=>new[]{(last,Port:1433,Kind:EngineKind.SqlServer),(last,Port:3306,Kind:EngineKind.MySql)}).Select(async target=>
        {
            await gate.WaitAsync(ct);try
            {
                var host=subnet.Trim()+"."+target.last;using var socket=new TcpClient();using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromMilliseconds(450));
                try{await socket.ConnectAsync(host,target.Port,timeout.Token);results.Add(new(host,target.Port,target.Kind));}
                catch(OperationCanceledException)when(!ct.IsCancellationRequested){}catch(SocketException){}
            }
            finally{gate.Release();}
        });
        await Task.WhenAll(jobs);return results.OrderBy(x=>x.Host,StringComparer.Ordinal).ThenBy(x=>x.Port).ToList();
    }
}
