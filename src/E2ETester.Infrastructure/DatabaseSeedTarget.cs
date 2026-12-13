using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using E2ETester.Application;
using E2ETester.Core;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace E2ETester.Infrastructure;

internal sealed partial class DatabaseSeedTarget(DatabaseConnectionProfile profile, TestRun run,
    Func<string,Task<IdentitySession>> identity, IReadOnlyList<string> protectedHosts) : IDatabaseSeedTarget
{
    private DatabaseProvider Provider => profile.Provider;
    public string Fingerprint => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PackageJson.Write(profile))));
    public string Destination
    {
        get
        {
            if (!profile.AllowSeeding || profile.ReadOnlyCredentialsConfirmed || string.IsNullOrWhiteSpace(profile.ConnectionString))
                throw new InvalidOperationException("Enable Allow seeding on this connection for a writable test account.");
            var info = DatabaseConnectionDetails.Read(profile).Details;
            if (Provider == DatabaseProvider.Sqlite)
            {
                var options = new SqliteConnectionStringBuilder(profile.ConnectionString);
                if (options.Mode == SqliteOpenMode.ReadOnly || !Path.IsPathFullyQualified(info.File) || !File.Exists(info.File))
                    throw new InvalidOperationException("Allow seeding requires an existing writable SQLite file with an absolute path.");
                return info.File;
            }
            var host = info.Host.Replace("tcp:","",StringComparison.OrdinalIgnoreCase).Split('\\')[0].TrimEnd('.');
            if (string.IsNullOrWhiteSpace(host) || host.Contains(',') || string.IsNullOrWhiteSpace(info.Database) ||
                protectedHosts.Any(s => string.Equals(s.Trim().TrimEnd('.'),host,StringComparison.OrdinalIgnoreCase)) ||
                Regex.IsMatch(host+" "+info.Database,@"(^|[^a-z])prod(uction)?([^a-z]|$)",RegexOptions.IgnoreCase))
                throw new InvalidOperationException("Seeding is disabled on this host or database.");
            return $"{info.Host} · {info.Database}";
        }
    }

    private void Check(SeedRecovery entry)
    {
        _ = Destination;
        if (entry.Definition.ConnectionRef != profile.Alias || entry.Definition.Provider != Provider ||
            entry.Fingerprint != Fingerprint) throw new InvalidOperationException("Seed connection changed.");
    }

    public Task<QueryEvidence> QueryAsync(QueryDefinition query,TestRun context,CancellationToken token)
        => new DatabaseQueries(new DatabaseExecutor()).ExecuteAsync(query,profile,token,run:context,identity:identity);

    private string Quote(string identifier)
    {
        if (!Regex.IsMatch(identifier,@"\A[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)?\z")) throw new InvalidDataException("Invalid seed identifier.");
        return string.Join(".",identifier.Split('.').Select(name => Provider switch
        {
            DatabaseProvider.MySql => "`"+name+"`", DatabaseProvider.SqlServer => "["+name+"]", _ => "\""+name+"\""
        }));
    }

    private static DbCommand Command(DbTransaction tx,string sql = "")
    {
        var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = 30;
        cmd.CommandText = sql;
        return cmd;
    }

    private static string Add(DbCommand cmd,object value,DbType? type = null,string? name = null)
    {
        var p = cmd.CreateParameter();
        var index=cmd.Parameters.Count;
        if (name==null)
        {
            while (cmd.Parameters.Contains("@p"+index)) index++;
            name="p"+index;
        }
        p.ParameterName = "@"+name.TrimStart('@');
        if (type != null) p.DbType = type.Value;
        p.Value = value;
        cmd.Parameters.Add(p);
        return p.ParameterName;
    }

    private static void Add(DbCommand cmd,QueryParameter parameter)
    {
        var (type,value) = DatabaseExecutor.ParameterValue(parameter);
        Add(cmd,value,type,parameter.Name);
    }

    private static string Bind(DbCommand cmd,JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var inner = value.GetProperty("value");
            var parameter = new QueryParameter { Type = value.GetProperty("type").Deserialize<ParameterType>(PackageJson.Options),
                IsNull = inner.ValueKind == JsonValueKind.Null, Value = ValueBindings.Text(inner) };
            var (type,typed) = DatabaseExecutor.ParameterValue(parameter);
            return Add(cmd,typed,type);
        }
        return Add(cmd,value.ValueKind switch
        {
            JsonValueKind.Null => DBNull.Value, JsonValueKind.True => true, JsonValueKind.False => false,
            JsonValueKind.String => value.GetString()!, JsonValueKind.Number when value.TryGetInt64(out var n) => n,
            JsonValueKind.Number => value.GetDecimal(), _ => throw new InvalidDataException("Expected a scalar.")
        });
    }

    private static SeedCell Capture(object value) => value is DBNull ? new("Null",JsonSerializer.SerializeToElement<object?>(null)) :
        new(value.GetType().Name,JsonSerializer.SerializeToElement(value));

    private static object Original(SeedCell cell) => cell.Type switch
    {
        "Null" => DBNull.Value, "String" => cell.Value.GetString()!, "Boolean" => cell.Value.GetBoolean(),
        "Int16" => cell.Value.GetInt16(), "Int32" => cell.Value.GetInt32(), "Int64" => cell.Value.GetInt64(),
        "Byte" => cell.Value.GetByte(), "SByte" => cell.Value.GetSByte(), "UInt16" => cell.Value.GetUInt16(),
        "UInt32" => cell.Value.GetUInt32(), "UInt64" => cell.Value.GetUInt64(), "Decimal" => cell.Value.GetDecimal(),
        "Double" => cell.Value.GetDouble(), "Single" => cell.Value.GetSingle(), "Guid" => cell.Value.GetGuid(),
        "DateTimeOffset" => cell.Value.GetDateTimeOffset(), "DateTime" => cell.Value.GetDateTime(),
        "TimeSpan" => cell.Value.Deserialize<TimeSpan>(), "DateOnly" => cell.Value.Deserialize<DateOnly>(),
        "TimeOnly" => cell.Value.Deserialize<TimeOnly>(), "Byte[]" => cell.Value.GetBytesFromBase64(),
        _ => throw new InvalidOperationException("Unsupported recovery column type.")
    };

    private string Where(DbCommand cmd,Dictionary<string,SeedCell> keys)
    {
        if (keys.Count == 0 || keys.Values.Any(c => c.Type == "Null")) throw new InvalidDataException("Non-null seed keys required.");
        return string.Join(" AND ",keys.Select(p => $"{Quote(p.Key)} = {Add(cmd,Original(p.Value))}"));
    }

    private static Dictionary<string,SeedCell> Keys(Dictionary<string,JsonElement> values, DbTransaction tx)
    {
        using var scratch = Command(tx);
        return values.ToDictionary(p => p.Key,p => { Bind(scratch,p.Value); return Capture(scratch.Parameters[scratch.Parameters.Count-1].Value!); });
    }

    private async Task<List<Dictionary<string,SeedCell>>> Read(DbTransaction tx,string table,Dictionary<string,SeedCell> keys,int max,CancellationToken token)
    {
        await using var cmd = Command(tx);
        var hint = Provider == DatabaseProvider.SqlServer ? " WITH (UPDLOCK,HOLDLOCK)" : "";
        var suffix = Provider is DatabaseProvider.MySql or DatabaseProvider.PostgreSql ? " FOR UPDATE" : "";
        cmd.CommandText = $"SELECT * FROM {Quote(table)}{hint} WHERE {Where(cmd,keys)}{suffix}";
        await using var reader = await cmd.ExecuteReaderAsync(token);
        var rows = new List<Dictionary<string,SeedCell>>();
        while (await reader.ReadAsync(token))
        {
            if (rows.Count >= max) throw new InvalidOperationException("Seed key matched too many rows.");
            var row = new Dictionary<string,SeedCell>(StringComparer.OrdinalIgnoreCase);
            for (var n=0;n<reader.FieldCount;n++) row.Add(reader.GetName(n),Capture(reader.GetValue(n)));
            rows.Add(row);
        }
        return rows;
    }

    private async Task<string[]> PrimaryKey(DbTransaction tx,string table,CancellationToken token)
    {
        var parts = table.Split('.');
        await using var cmd = Command(tx);
        if (Provider == DatabaseProvider.Sqlite)
        {
            cmd.CommandText = $"PRAGMA {(parts.Length == 2 ? Quote(parts[0])+"." : "")}table_info({Quote(parts[^1])})";
            await using var info = await cmd.ExecuteReaderAsync(token);
            var names = new List<string>();
            while (await info.ReadAsync(token)) if (info.GetInt32(5)>0) names.Add(info.GetString(1));
            return names.ToArray();
        }
        var schema = parts.Length == 2 ? Add(cmd,parts[0]) : Provider switch
        {
            DatabaseProvider.MySql => "DATABASE()",DatabaseProvider.SqlServer => "SCHEMA_NAME()",_ => "current_schema()"
        };
        var name = Add(cmd,parts[^1]);
        if (Provider == DatabaseProvider.MySql)
        {
            cmd.CommandText = $"SELECT ENGINE FROM information_schema.tables WHERE table_schema={schema} AND table_name={name}";
            if (!string.Equals(await cmd.ExecuteScalarAsync(token) as string,"InnoDB",StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Seeds require transactional InnoDB tables.");
        }
        cmd.CommandText = $"""
            SELECT k.column_name FROM information_schema.key_column_usage k
            JOIN information_schema.table_constraints c ON k.constraint_name=c.constraint_name AND k.table_schema=c.table_schema AND k.table_name=c.table_name
            WHERE k.table_schema={schema} AND k.table_name={name} AND c.constraint_type='PRIMARY KEY'
            ORDER BY k.ordinal_position
            """;
        await using var reader = await cmd.ExecuteReaderAsync(token);
        var columns = new List<string>();
        while (await reader.ReadAsync(token)) columns.Add(reader.GetString(0));
        return columns.ToArray();
    }

    private async Task<DbTransaction> Begin(DbConnection connection,CancellationToken token)
    {
        await connection.OpenAsync(token);
        if (Provider==DatabaseProvider.MySql)
        {
            await using var session=connection.CreateCommand();
            session.CommandText="SET SESSION TRANSACTION ISOLATION LEVEL REPEATABLE READ";
            await session.ExecuteNonQueryAsync(token);
        }
        var isolation = Provider == DatabaseProvider.MySql ? IsolationLevel.RepeatableRead : IsolationLevel.Serializable;
        var tx = await connection.BeginTransactionAsync(isolation,token);
        if (Provider == DatabaseProvider.MySql)
        {
            await using var check = Command(tx);
            check.CommandText = connection.ServerVersion.Contains("MariaDB",StringComparison.OrdinalIgnoreCase)
                ? "SELECT @@session.tx_isolation" : "SELECT @@session.transaction_isolation";
            if (tx.IsolationLevel != IsolationLevel.RepeatableRead ||
                !string.Equals(await check.ExecuteScalarAsync(token) as string,"REPEATABLE-READ",StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Expected REPEATABLE READ.");
        }
        return tx;
    }
}
