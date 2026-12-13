using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
namespace Cleanup.Core;
internal static class BulkOps
{
    internal const long SnapshotLimit=128L*1024*1024;
    internal static async Task<string> Stage(DbConnection db,EngineKind kind,IReadOnlyList<Column> columns,IReadOnlyList<Dictionary<string,ValueCell>> rows,CancellationToken ct)
    {
        var name=(kind==EngineKind.SqlServer?"#":"")+"agent_"+Guid.NewGuid().ToString("N");var table=DatabaseAdapter.Q(kind,name);
        await using(var create=db.CreateCommand()){create.CommandTimeout=120;create.CommandText=$"CREATE {(kind==EngineKind.MySql?"TEMPORARY ":"")}TABLE {table} ("+string.Join(',',columns.Select(c=>DatabaseAdapter.Q(kind,c.Name)+" "+c.Definition+" NULL"))+")";await create.ExecuteNonQueryAsync(ct);}
        if(rows.Count==0)return table;
        if(db is SqlConnection sql)
        {
            // Transport chunks do not commit business changes. The later set operation is one transaction.
            using var bulk=new SqlBulkCopy(sql){DestinationTableName=table,BatchSize=10000,BulkCopyTimeout=600,EnableStreaming=true};foreach(var col in columns)bulk.ColumnMappings.Add(col.Name,col.Name);
            foreach(var chunk in rows.Chunk(10000))
            {
                ct.ThrowIfCancellationRequested();using var data=new DataTable();foreach(var col in columns){var value=chunk.Select(r=>r[col.Name].Value()).FirstOrDefault(v=>v is not DBNull);data.Columns.Add(col.Name,value?.GetType()??typeof(string));}
                foreach(var row in chunk)data.Rows.Add(columns.Select(c=>row[c.Name].Value()).ToArray());await bulk.WriteToServerAsync(data,ct);
            }
        }
        else
        {
            // Parameterized multi-row INSERT needs neither LOCAL INFILE nor global server changes.
            var size=Math.Max(1,Math.Min(200,1000/columns.Count));
            foreach(var chunk in rows.Chunk(size))
            {
                await using var insert=db.CreateCommand();insert.CommandTimeout=600;var groups=new List<string>();int i=0;
                foreach(var row in chunk){var values=new List<string>();foreach(var col in columns){var p="@v"+i++;values.Add(p);DatabaseAdapter.Param(insert,p,row[col.Name].Value(),col);}groups.Add("("+string.Join(',',values)+")");}
                insert.CommandText=$"INSERT INTO {table} ("+string.Join(',',columns.Select(c=>DatabaseAdapter.Q(kind,c.Name)))+") VALUES "+string.Join(',',groups);await insert.ExecuteNonQueryAsync(ct);
            }
        }
        return table;
    }
    internal static string Match(EngineKind kind,IReadOnlyList<Column> columns,string source,string snapshot)
    {
        return string.Join(" AND ",columns.Select(col=>
        {
            var q=DatabaseAdapter.Q(kind,col.Name);var left=source+"."+q;var right=snapshot+"."+q;
            var binary=col.Type.Contains("char")||col.Type.Contains("binary")||col.Type.Contains("blob");
            var equal=binary?DatabaseAdapter.ExactComparison(kind,col,"@reference").Replace(q,left).Replace("@reference",right):left+"="+right;
            return "("+equal+" OR ("+left+" IS NULL AND "+right+" IS NULL))";
        }));
    }
}
internal sealed class SnapshotTooLarge:Exception;
