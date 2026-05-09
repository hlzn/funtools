#!/usr/bin/env dotnet-script
#r "nuget: Microsoft.Data.Sqlite, 9.0.4"
#r "nuget: Microsoft.Data.SqlClient, 6.0.2"
#r "nuget: Npgsql, 9.0.3"

using Microsoft.Data.Sqlite;
using Microsoft.Data.SqlClient;
using Npgsql;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Data;
using System.Data.Common;

Console.OutputEncoding = Encoding.UTF8;

// --- Connection Storage ---
string storePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "dbviewer_v2_connections.json");

List<ConnectionInfo> LoadConnections()
{
    try
    {
        if (File.Exists(storePath))
        {
            var json = File.ReadAllText(storePath);
            return JsonSerializer.Deserialize<List<ConnectionInfo>>(json) ?? new();
        }
    }
    catch { }
    return new();
}

void SaveConnections(List<ConnectionInfo> conns)
{
    var dir = Path.GetDirectoryName(storePath);
    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
    var json = JsonSerializer.Serialize(conns, new JsonSerializerOptions { WriteIndented = true });
    File.WriteAllText(storePath, json);
}

var connections = LoadConnections();

// --- Types ---
class ConnectionInfo
{
    public string Name { get; set; } = "";
    public string ConnString { get; set; } = "";
    public string DbType { get; set; } = "sqlite";
}

class TableInfo
{
    public string Name { get; set; } = "";
    public string Pk { get; set; } = "rowid";
    public List<string> Columns { get; set; } = new();
}

// --- Runtime State ---
string activeConnString = "";
string activeDbName = "";
string activeDbType = "sqlite";

// --- Provider Helpers ---
DbConnection OpenConnection(string connStr, string dbType)
{
    return dbType switch
    {
        "sqlserver" => new SqlConnection(connStr),
        "postgresql" => new NpgsqlConnection(connStr),
        _ => new SqliteConnection(connStr)
    };
}

string QuoteId(string id, string dbType)
{
    // Handle schema-qualified names like "schema.table"
    if (dbType == "postgresql" && id.Contains('.'))
    {
        var parts = id.Split('.');
        return string.Join(".", parts.Select(p => $"\"{p.Replace("\"", "\"\"")}\""));
    }
    return dbType switch
    {
        "sqlserver" => $"[{id.Replace("]", "]]")}]",
        "postgresql" => $"\"{id.Replace("\"", "\"\"")}\"",
        _ => $"\"{id.Replace("\"", "\"\"")}\""
    };
}

List<string> GetTableNames(DbConnection conn, string dbType)
{
    var result = new List<string>();
    if (dbType == "sqlite")
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
        using var r = cmd.ExecuteReader();
        while (r.Read()) result.Add(r.GetString(0));
    }
    else if (dbType == "sqlserver")
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE='BASE TABLE' ORDER BY TABLE_NAME";
        using var r = cmd.ExecuteReader();
        while (r.Read()) result.Add(r.GetString(0));
    }
    else if (dbType == "postgresql")
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT schemaname, tablename FROM pg_catalog.pg_tables WHERE schemaname NOT IN ('pg_catalog','information_schema') ORDER BY schemaname, tablename";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var schema = r.GetString(0);
            var tbl = r.GetString(1);
            result.Add(schema == "public" ? tbl : $"{schema}.{tbl}");
        }
    }
    return result;
}

string GetPrimaryKey(DbConnection conn, string table, string dbType)
{
    if (dbType == "sqlite")
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT LOWER(name) FROM pragma_table_info('{table.Replace("'", "''")}') WHERE pk > 0 ORDER BY pk LIMIT 1";
        var pk = cmd.ExecuteScalar();
        return pk != null ? (string)pk : "rowid";
    }
    else if (dbType == "sqlserver")
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT COLUMN_NAME
            FROM INFORMATION_SCHEMA.KEY_COLUMN_USAGE
            WHERE OBJECTPROPERTY(OBJECT_ID(CONSTRAINT_SCHEMA + '.' + QUOTENAME(CONSTRAINT_NAME)), 'IsPrimaryKey') = 1
              AND TABLE_NAME = @tbl
            ORDER BY ORDINAL_POSITION";
        cmd.Parameters.Add(new SqlParameter("@tbl", table));
        var pk = cmd.ExecuteScalar();
        return pk != null ? (string)pk : "";
    }
    else // postgresql
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT a.attname
            FROM pg_index i
            JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = ANY(i.indkey)
            WHERE i.indrelid = @tbl::regclass AND i.indisprimary
            ORDER BY a.attnum LIMIT 1";
        cmd.Parameters.Add(new NpgsqlParameter("@tbl", table));
        var pk = cmd.ExecuteScalar();
        return pk != null ? (string)pk : "";
    }
}

List<string> GetColumnNames(DbConnection conn, string table, string dbType)
{
    var result = new List<string>();
    using var cmd = conn.CreateCommand();
    if (dbType == "sqlserver")
    {
        cmd.CommandText = $"SELECT * FROM {QuoteId(table, dbType)} WHERE 1=0";
    }
    else if (dbType == "postgresql")
    {
        cmd.CommandText = $"SELECT * FROM {QuoteId(table, dbType)} LIMIT 0";
    }
    else
    {
        cmd.CommandText = $"SELECT * FROM {QuoteId(table, dbType)}";
    }
    using var r = cmd.ExecuteReader();
    for (int i = 0; i < r.FieldCount; i++)
        result.Add(r.GetName(i));
    return result;
}

List<string> GetViewNames(DbConnection conn, string dbType)
{
    var result = new List<string>();
    if (dbType == "sqlite")
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='view' AND name NOT LIKE 'sqlite_%' ORDER BY name";
        using var r = cmd.ExecuteReader();
        while (r.Read()) result.Add(r.GetString(0));
    }
    else if (dbType == "sqlserver")
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.VIEWS ORDER BY TABLE_NAME";
        using var r = cmd.ExecuteReader();
        while (r.Read()) result.Add(r.GetString(0));
    }
    else if (dbType == "postgresql")
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT schemaname, viewname FROM pg_catalog.pg_views WHERE schemaname NOT IN ('pg_catalog','information_schema') ORDER BY schemaname, viewname";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var schema = r.GetString(0);
            var view = r.GetString(1);
            result.Add(schema == "public" ? view : $"{schema}.{view}");
        }
    }
    return result;
}

List<string> GetStoredProcedureNames(DbConnection conn, string dbType)
{
    var result = new List<string>();
    if (dbType == "sqlserver")
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ROUTINE_NAME FROM INFORMATION_SCHEMA.ROUTINES WHERE ROUTINE_TYPE='PROCEDURE' ORDER BY ROUTINE_NAME";
        using var r = cmd.ExecuteReader();
        while (r.Read()) result.Add(r.GetString(0));
    }
    else if (dbType == "postgresql")
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT n.nspname, p.proname
            FROM pg_catalog.pg_proc p
            JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname NOT IN ('pg_catalog','information_schema')
              AND p.prokind IN ('p', 'f')
            ORDER BY n.nspname, p.proname";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var schema = r.GetString(0);
            var proc = r.GetString(1);
            result.Add(schema == "public" ? proc : $"{schema}.{proc}");
        }
    }
    return result;
}

// --- HTTP Server ---
var listener = new HttpListener();
listener.Prefixes.Add("http://*:9999/");
listener.Start();

Console.WriteLine("DB Viewer v2");
Console.WriteLine("=============");
Console.WriteLine($"Loaded {connections.Count} saved connection(s)");
Console.WriteLine($"Store: {storePath}");
Console.WriteLine();
Console.WriteLine("Server running at http://0.0.0.0:9999");
Console.WriteLine("Press Ctrl+C to stop.\n");

var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    while (!cts.Token.IsCancellationRequested)
    {
        var ctxTask = listener.GetContextAsync();
        var completedTask = await Task.WhenAny(ctxTask, Task.Delay(-1, cts.Token));
        if (cts.Token.IsCancellationRequested) break;

        var ctx = await ctxTask;
        _ = Task.Run(() => HandleRequest(ctx));
    }
}
catch (OperationCanceledException) { }
finally
{
    listener.Stop();
    Console.WriteLine("\nServer stopped.");
}

// --- Request Handler ---
async Task HandleRequest(HttpListenerContext ctx)
{
    try
    {
        var path = ctx.Request.Url.AbsolutePath.TrimEnd('/');
        var method = ctx.Request.HttpMethod;

        // API: Connections CRUD
        if (path == "/api/connections" && method == "GET")
        {
            await WriteJson(ctx, connections.Select(c => new { name = c.Name, dbType = c.DbType }).ToList());
            return;
        }

        if (path == "/api/connections" && method == "POST")
        {
            using (var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding))
            {
                var body = await reader.ReadToEndAsync();
                var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                var name = data["name"].GetString() ?? "";
                var connString = data["connString"].GetString() ?? "";
                var dbType = data["dbType"].GetString() ?? "sqlite";

                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(connString))
                {
                    ctx.Response.StatusCode = 400;
                    await WriteJson(ctx, new { error = "Name and connection string required" });
                    return;
                }

                connections.Add(new ConnectionInfo { Name = name, ConnString = connString, DbType = dbType });
                SaveConnections(connections);
                await WriteJson(ctx, new { ok = true });
            }
            return;
        }

        if (path == "/api/connections" && method == "DELETE")
        {
            using (var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding))
            {
                var body = await reader.ReadToEndAsync();
                var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                var name = data["name"].GetString();

                if (string.IsNullOrWhiteSpace(name))
                {
                    ctx.Response.StatusCode = 400;
                    await WriteJson(ctx, new { error = "Name required" });
                    return;
                }

                connections.RemoveAll(c => c.Name == name);
                SaveConnections(connections);
                await WriteJson(ctx, new { ok = true });
            }
            return;
        }

        // API: Test connection
        if (path == "/api/test" && method == "POST")
        {
            using (var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding))
            {
                var body = await reader.ReadToEndAsync();
                var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                var connString = data["connString"].GetString() ?? "";
                var dbType = data["dbType"].GetString() ?? "sqlite";

                try
                {
                    using var conn = OpenConnection(connString, dbType);
                    conn.Open();
                    var tables = GetTableNames(conn, dbType);
                    if (tables.Count > 10) tables = tables.Take(10).ToList();
                    await WriteJson(ctx, new { ok = true, tables, message = "Connection successful" });
                }
                catch (Exception ex)
                {
                    ctx.Response.StatusCode = 400;
                    await WriteJson(ctx, new { ok = false, error = ex.Message });
                }
            }
            return;
        }

        // API: Connect to a saved connection
        if (path == "/api/connect" && method == "POST")
        {
            using (var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding))
            {
                var body = await reader.ReadToEndAsync();
                var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                var name = data["name"].GetString();

                var connInfo = connections.FirstOrDefault(c => c.Name == name);
                if (connInfo == null)
                {
                    ctx.Response.StatusCode = 404;
                    await WriteJson(ctx, new { error = "Connection not found" });
                    return;
                }

                try
                {
                    activeConnString = connInfo.ConnString;
                    activeDbName = connInfo.Name;
                    activeDbType = connInfo.DbType;

                    using (var conn = OpenConnection(activeConnString, activeDbType))
                    {
                        conn.Open();
                        var tables = GetTableNames(conn, activeDbType);
                        var views = GetViewNames(conn, activeDbType);
                        var sprocs = GetStoredProcedureNames(conn, activeDbType);
                        int tableCount = tables.Count;
                        int viewCount = views.Count;
                        int sprocCount = sprocs.Count;
                        Console.WriteLine($"Connected to: {activeDbName} ({tableCount} tables, {viewCount} views, {sprocCount} sprocs)");
                        await WriteJson(ctx, new
                        {
                            ok = true,
                            dbName = activeDbName,
                            dbType = activeDbType,
                            objectCounts = new { tables = tableCount, views = viewCount, sprocs = sprocCount }
                        });
                    }
                }
                catch (Exception ex)
                {
                    activeConnString = "";
                    activeDbName = "";
                    ctx.Response.StatusCode = 400;
                    await WriteJson(ctx, new { error = ex.Message });
                }
            }
            return;
        }

        // API: Disconnect
        if (path == "/api/disconnect" && method == "POST")
        {
            activeConnString = "";
            activeDbName = "";
            activeDbType = "sqlite";
            await WriteJson(ctx, new { ok = true });
            return;
        }

        // API: Get current status
        if (path == "/api/status" && method == "GET")
        {
            await WriteJson(ctx, new
            {
                connected = !string.IsNullOrEmpty(activeConnString),
                dbName = activeDbName
            });
            return;
        }

        // API: List object names (paginated)
        if (path == "/api/objects" && method == "GET")
        {
            if (string.IsNullOrEmpty(activeConnString))
            {
                ctx.Response.StatusCode = 400;
                await WriteJson(ctx, new { error = "Not connected" });
                return;
            }

            var kind = ctx.Request.QueryString["kind"] ?? "table";
            int offset = int.TryParse(ctx.Request.QueryString["offset"], out var os) ? Math.Max(0, os) : 0;
            int limit = int.TryParse(ctx.Request.QueryString["limit"], out var ls) ? Math.Clamp(ls, 1, 100) : 20;

            using (var c = OpenConnection(activeConnString, activeDbType))
            {
                c.Open();
                List<string> names;
                if (kind == "view")
                    names = GetViewNames(c, activeDbType);
                else if (kind == "sproc")
                    names = GetStoredProcedureNames(c, activeDbType);
                else
                    names = GetTableNames(c, activeDbType);

                var page = names.Skip(offset).Take(limit).ToList();
                await WriteJson(ctx, new { names = page, total = names.Count, offset, limit });
            }
            return;
        }

        // API: Get object data (paginated rows for a single object)
        if (path == "/api/data" && method == "GET")
        {
            if (string.IsNullOrEmpty(activeConnString))
            {
                ctx.Response.StatusCode = 400;
                await WriteJson(ctx, new { error = "Not connected" });
                return;
            }

            var name = ctx.Request.QueryString["name"] ?? "";
            if (string.IsNullOrEmpty(name))
            {
                ctx.Response.StatusCode = 400;
                await WriteJson(ctx, new { error = "name parameter required" });
                return;
            }

            int offset = int.TryParse(ctx.Request.QueryString["offset"], out var os) ? Math.Max(0, os) : 0;
            int limit = int.TryParse(ctx.Request.QueryString["limit"], out var ls) ? Math.Clamp(ls, 1, 200) : 30;

            using (var c = OpenConnection(activeConnString, activeDbType))
            {
                c.Open();
                var pk = GetPrimaryKey(c, name, activeDbType);
                var quoted = QuoteId(name, activeDbType);

                // Get column names
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = $"SELECT * FROM {quoted} LIMIT 0";
                    if (activeDbType == "sqlserver") cmd.CommandText = $"SELECT * FROM {quoted} WHERE 1=0";
                    List<string> columns;
                    using (var r = cmd.ExecuteReader())
                    {
                        columns = new List<string>();
                        for (int i = 0; i < r.FieldCount; i++) columns.Add(r.GetName(i));
                    }

                    // Count total (reader must be closed first - Npgsql doesn't support MARS)
                    var countCmd = c.CreateCommand();
                    countCmd.CommandText = $"SELECT COUNT(*) FROM {quoted}";
                    var totalRows = (long)(countCmd.ExecuteScalar() ?? 0);

                    // Get page
                    cmd.CommandText = activeDbType == "postgresql"
                        ? $"SELECT * FROM {quoted} LIMIT {limit} OFFSET {offset}"
                        : activeDbType == "sqlserver"
                            ? $"SELECT * FROM {quoted} ORDER BY (SELECT NULL) OFFSET {offset} ROWS FETCH NEXT {limit} ROWS ONLY"
                            : $"SELECT * FROM {quoted} LIMIT {limit} OFFSET {offset}";

                    var rows = new List<Dictionary<string, object>>();
                    using (var r2 = cmd.ExecuteReader())
                    {
                        while (r2.Read())
                        {
                            var row = new Dictionary<string, object>();
                            for (int i = 0; i < r2.FieldCount; i++)
                                row[columns[i]] = r2.IsDBNull(i) ? null : r2.GetValue(i);
                            rows.Add(row);
                        }
                    }

                    await WriteJson(ctx, new { columns, rows, totalRows, offset, limit, pk });
                }
            }
            return;
        }

        // API: Update record
        if (path == "/api/update" && method == "POST")
        {
            if (string.IsNullOrEmpty(activeConnString))
            {
                ctx.Response.StatusCode = 400;
                await WriteJson(ctx, new { error = "Not connected" });
                return;
            }

            using (var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding))
            {
                var body = await reader.ReadToEndAsync();
                var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);

                string tbl = data["table"].GetString();
                string pkCol = data["pk"].GetString();
                var pkVal = data["pkVal"];
                var fields = data["fields"];

                var setParts = new List<string>();
                var pars = new List<(string Name, object Val)>();
                int idx = 0;
                foreach (var f in fields.EnumerateObject())
                {
                    idx++;
                    var pname = $"@p{idx}";
                    setParts.Add($"{QuoteId(f.Name, activeDbType)} = {pname}");
                    object val;
                    switch (f.Value.ValueKind)
                    {
                        case JsonValueKind.Null: val = null; break;
                        case JsonValueKind.Number: val = f.Value.GetDouble(); break;
                        case JsonValueKind.True: val = 1; break;
                        case JsonValueKind.False: val = 0; break;
                        default: val = f.Value.GetString(); break;
                    }
                    pars.Add((pname, val));
                }

                using (var c = OpenConnection(activeConnString, activeDbType))
                {
                    c.Open();
                    using (var cmd = c.CreateCommand())
                    {
                        var quotedTbl = QuoteId(tbl, activeDbType);
                        var quotedPk = QuoteId(pkCol, activeDbType);
                        cmd.CommandText = $"UPDATE {quotedTbl} SET {string.Join(", ", setParts)} WHERE {quotedPk} = @pkval";
                        {
                            var p = cmd.CreateParameter();
                            p.ParameterName = "@pkval";
                            p.Value = pkVal.ValueKind == JsonValueKind.Null ? DBNull.Value :
                                pkVal.ValueKind == JsonValueKind.Number ? pkVal.GetDouble() :
                                pkVal.ValueKind == JsonValueKind.True ? 1 :
                                pkVal.ValueKind == JsonValueKind.False ? 0 :
                                pkVal.GetString() ?? "";
                            cmd.Parameters.Add(p);
                        }
                        foreach (var p in pars)
                        {
                            var p2 = cmd.CreateParameter();
                            p2.ParameterName = p.Name;
                            p2.Value = p.Val ?? DBNull.Value;
                            cmd.Parameters.Add(p2);
                        }
                        cmd.ExecuteNonQuery();
                    }
                }
                await WriteJson(ctx, new { ok = true });
            }
            return;
        }

        // API: Run custom SQL query
        if (path == "/api/query" && method == "POST")
        {
            if (string.IsNullOrEmpty(activeConnString))
            {
                ctx.Response.StatusCode = 400;
                await WriteJson(ctx, new { error = "Not connected" });
                return;
            }

            using (var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding))
            {
                var body = await reader.ReadToEndAsync();
                var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                var sql = data["sql"].GetString() ?? "";

                if (string.IsNullOrWhiteSpace(sql))
                {
                    ctx.Response.StatusCode = 400;
                    await WriteJson(ctx, new { error = "SQL query is required" });
                    return;
                }

                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    using var conn = OpenConnection(activeConnString, activeDbType);
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = sql;
                    cmd.CommandTimeout = 30;

                    using var r = cmd.ExecuteReader();
                    sw.Stop();

                    var columns = new List<string>();
                    for (int i = 0; i < r.FieldCount; i++) columns.Add(r.GetName(i));

                    if (columns.Count == 0)
                    {
                        await WriteJson(ctx, new
                        {
                            ok = true,
                            columns = Array.Empty<string>(),
                            rows = Array.Empty<object>(),
                            affectedRows = r.RecordsAffected,
                            elapsedMs = sw.ElapsedMilliseconds
                        });
                    }
                    else
                    {
                        const int maxRows = 500;
                        var rows = new List<Dictionary<string, object>>();
                        while (r.Read() && rows.Count < maxRows)
                        {
                            var row = new Dictionary<string, object>();
                            for (int i = 0; i < r.FieldCount; i++)
                                row[columns[i]] = r.IsDBNull(i) ? null : r.GetValue(i);
                            rows.Add(row);
                        }
                        await WriteJson(ctx, new
                        {
                            ok = true,
                            columns,
                            rows,
                            rowCount = rows.Count,
                            truncated = rows.Count == maxRows,
                            elapsedMs = sw.ElapsedMilliseconds
                        });
                    }
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    ctx.Response.StatusCode = 400;
                    await WriteJson(ctx, new { ok = false, error = ex.Message, elapsedMs = sw.ElapsedMilliseconds });
                }
            }
            return;
        }

        // Serve HTML
        var html = GetHtml();
        ctx.Response.ContentType = "text/html; charset=utf-8";
        var buf = Encoding.UTF8.GetBytes(html);
        ctx.Response.ContentLength64 = buf.Length;
        ctx.Response.OutputStream.Write(buf);
    }
    catch (Exception ex)
    {
        try
        {
            ctx.Response.StatusCode = 500;
            var buf = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { error = ex.Message }));
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.ContentLength64 = buf.Length;
            ctx.Response.OutputStream.Write(buf);
        }
        catch { }
    }
    finally
    {
        try { ctx.Response.OutputStream.Close(); } catch { }
    }
}

async Task WriteJson(HttpListenerContext ctx, object data)
{
    var json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = false });
    ctx.Response.ContentType = "application/json; charset=utf-8";
    var buf = Encoding.UTF8.GetBytes(json);
    ctx.Response.ContentLength64 = buf.Length;
    await ctx.Response.OutputStream.WriteAsync(buf, 0, buf.Length);
}

string GetHtml()
{
    var htmlFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath("dbviewer_v2.csx"))!, "dbviewer_v2.html");
    return File.ReadAllText(htmlFile, Encoding.UTF8);
}

