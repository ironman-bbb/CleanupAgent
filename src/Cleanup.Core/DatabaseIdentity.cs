using System.Text.RegularExpressions;
namespace Cleanup.Core;
public static class DatabaseIdentity
{
    // SQL Server LocalDB generates a new LOCALDB#xxxxxxxx runtime name after restarting.
    // Keep machine, database name and non-empty database GUID; ignore only that temporary suffix.
    public static string Stable(DbProfile profile,string value)
    {
        if(profile.Kind!=EngineKind.SqlServer||!profile.Host.StartsWith("(localdb)\\",StringComparison.OrdinalIgnoreCase))return value;
        var parts=value.Split('|');
        if(parts.Length!=3||string.IsNullOrWhiteSpace(parts[1])||!Guid.TryParse(parts[2],out var guid)||guid==Guid.Empty)return value;
        var server=Regex.Match(parts[0],@"^(.+)\\LOCALDB#[0-9A-F]+$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        if(!server.Success)return value;
        return server.Groups[1].Value.ToUpperInvariant()+"\\LOCALDB|"+parts[1]+"|"+guid.ToString("D").ToUpperInvariant();
    }
    public static bool Same(DbProfile profile,string? expected,string? actual)=>!string.IsNullOrEmpty(expected)&&!string.IsNullOrEmpty(actual)&&Stable(profile,expected)==Stable(profile,actual);
    public static string Difference(string label,string? expected,string? actual)=>$"{label}实际身份与本轮绑定不同。\n保存标识：{expected??"未保存"}\n当前标识：{actual??"未取得"}\n请检查绑定配置；确实更换数据库时请编辑规则并确认新一轮，旧断点保留。";
}
