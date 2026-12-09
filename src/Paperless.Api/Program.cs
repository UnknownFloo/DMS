using Microsoft.EntityFrameworkCore;
using Paperless.Api.Data;
using Paperless.Api.Queues;
using Paperless.Api.Repositories;
using Paperless.Api.Services;
using Paperless.Api.Storage;

// ############################
// API host startup and service composition
// ############################
// ############################
// Register the API's web pipeline, persistence, storage, messaging, and search.
// ############################
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend",
        builder => builder
            .AllowAnyOrigin()
            .AllowAnyMethod()
            .AllowAnyHeader());
});

var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? "Host=localhost;Port=5432;Database=paperless;Username=paperless;Password=paperless";
builder.Services.AddDbContext<PaperlessDbContext>(options => options.UseNpgsql(connectionString));

builder.Services.AddScoped<IDocumentRepository, DocumentRepository>();
builder.Services.AddScoped<ICollectionRepository, CollectionRepository>();
builder.Services.AddScoped<DocumentService>();
builder.Services.AddScoped<CollectionService>();
builder.Services.AddSingleton<IRabbitMqDocumentMessagePublisher, RabbitMqDocumentMessagePublisher>();
builder.Services.AddSingleton<IDocumentStorage, S3DocumentStorage>();
builder.Services.AddHttpClient<ElasticsearchDocumentSearch>(client =>
    client.BaseAddress = new Uri(builder.Configuration["Elasticsearch:Url"] ?? "http://localhost:9200"));
builder.Services.AddHttpClient("readiness");

var uploadsFolder = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "Uploads");
Directory.CreateDirectory(uploadsFolder);

builder.Services.AddSingleton(new DocumentStorageOptions(uploadsFolder));

// ############################
// Configure middleware, routes, and the initial database schema checks.
// ############################
var app = builder.Build();

app.UseCors("AllowFrontend");

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseStaticFiles();

app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? "/";
    var observabilityRequest = path == "/health"
        || path.StartsWith("/api/access-logs", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/api/diagnostics", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase);

    await next();

    if (observabilityRequest) return;

    var forwardedFor = context.Request.Headers["X-Forwarded-For"].FirstOrDefault();
    var clientIp = forwardedFor?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
        ?? context.Connection.RemoteIpAddress?.ToString()
        ?? "unknown";

    if (clientIp.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase))
        clientIp = clientIp[7..];

    try
    {
        var db = context.RequestServices.GetRequiredService<PaperlessDbContext>();
        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = """
            INSERT INTO "AccessLogEntries"
                ("SourceSystem", "LogTimestampUtc", "UserName", "Action", "Resource", "StatusCode", "IpAddress", "SourceFile")
            VALUES (@sourceSystem, @timestamp, @userName, @action, @resource, @statusCode, @ipAddress, 'api-live');
            """;

        var sourceSystem = command.CreateParameter();
        sourceSystem.ParameterName = "sourceSystem";
        sourceSystem.Value = "paperless-api";
        command.Parameters.Add(sourceSystem);

        var timestamp = command.CreateParameter();
        timestamp.ParameterName = "timestamp";
        timestamp.Value = DateTime.UtcNow;
        command.Parameters.Add(timestamp);

        var userName = command.CreateParameter();
        userName.ParameterName = "userName";
        userName.Value = clientIp;
        command.Parameters.Add(userName);

        var action = command.CreateParameter();
        action.ParameterName = "action";
        action.Value = context.Request.Method switch
        {
            "GET" => "HTTP_GET",
            "POST" => "HTTP_POST",
            "PUT" => "HTTP_PUT",
            "DELETE" => "HTTP_DELETE",
            "PATCH" => "HTTP_PATCH",
            _ => "HTTP_REQUEST"
        };
        command.Parameters.Add(action);

        var resource = command.CreateParameter();
        resource.ParameterName = "resource";
        resource.Value = path;
        command.Parameters.Add(resource);

        var statusCode = command.CreateParameter();
        statusCode.ParameterName = "statusCode";
        statusCode.Value = context.Response.StatusCode;
        command.Parameters.Add(statusCode);

        var ipAddress = command.CreateParameter();
        ipAddress.ParameterName = "ipAddress";
        ipAddress.Value = clientIp == "unknown" ? DBNull.Value : clientIp;
        command.Parameters.Add(ipAddress);

        await command.ExecuteNonQueryAsync();
        await db.Database.CloseConnectionAsync();
    }
    catch (Exception exception)
    {
        SystemDiagnostics.Warning("API access log", exception.Message);
    }
});

app.MapControllers();
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

// Read-only access-log endpoint for the batch observability page.
app.MapGet("/api/access-logs", async (
    PaperlessDbContext db,
    string? q,
    int? status,
    int? limit) =>
{
    var tableExists = await db.Database.SqlQueryRaw<int>(
        "SELECT CASE WHEN to_regclass('public.\"AccessLogEntries\"') IS NULL THEN 0 ELSE 1 END AS \"Value\"").SingleAsync();

    if (tableExists == 0)
        return Results.Ok(new { total = 0, entries = Array.Empty<AccessLogResponse>() });

    var take = limit is >= 1 and <= 500 ? limit.Value : 100;
    await db.Database.OpenConnectionAsync();
    await using var command = db.Database.GetDbConnection().CreateCommand();

    var conditions = new List<string>();
    if (!string.IsNullOrWhiteSpace(q))
    {
        conditions.Add("(\"SourceSystem\" ILIKE @q OR \"UserName\" ILIKE @q OR \"Action\" ILIKE @q OR \"Resource\" ILIKE @q OR \"SourceFile\" ILIKE @q)");
        var qParameter = command.CreateParameter();
        qParameter.ParameterName = "q";
        qParameter.Value = $"%{q.Trim()}%";
        command.Parameters.Add(qParameter);
    }

    if (status is >= 100 and <= 599)
    {
        conditions.Add("\"StatusCode\" = @status");
        var statusParameter = command.CreateParameter();
        statusParameter.ParameterName = "status";
        statusParameter.Value = status.Value;
        command.Parameters.Add(statusParameter);
    }

    var whereClause = conditions.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", conditions);
    var limitParameter = command.CreateParameter();
    limitParameter.ParameterName = "limit";
    limitParameter.Value = take;
    command.Parameters.Add(limitParameter);

    command.CommandText = $$"""
        SELECT "Id", "SourceSystem", "LogTimestampUtc", "UserName", "Action", "Resource",
               "StatusCode", "IpAddress", "SourceFile", "ProcessedAtUtc"
        FROM "AccessLogEntries"
        {{whereClause}}
        ORDER BY "LogTimestampUtc" DESC, "Id" DESC
        LIMIT @limit
        """;

    var entries = new List<AccessLogResponse>();
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync())
    {
        entries.Add(new AccessLogResponse(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetDateTime(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetInt32(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.GetString(8),
            reader.GetDateTime(9)));
    }

    await db.Database.CloseConnectionAsync();

    await using var countCommand = db.Database.GetDbConnection().CreateCommand();
    countCommand.CommandText = "SELECT COUNT(*) FROM \"AccessLogEntries\"";
    await db.Database.OpenConnectionAsync();
    var total = Convert.ToInt64(await countCommand.ExecuteScalarAsync());

    return Results.Ok(new { total, entries });
});


// A small readiness endpoint keeps system checks easy to read and easy to extend.
app.MapGet("/api/diagnostics/readiness", async (
    PaperlessDbContext db,
    IConfiguration configuration,
    IHttpClientFactory httpClientFactory) =>
{
    var checks = new List<ReadinessCheck>();

    await AddCheckAsync(checks, "PostgreSQL", async () =>
    {
        if (!await db.Database.CanConnectAsync())
            throw new InvalidOperationException("PostgreSQL is not reachable.");
        return "Database connection is ready.";
    });

    await AddCheckAsync(checks, "Elasticsearch", async () =>
    {
        using var http = httpClientFactory.CreateClient("readiness");
        var baseUrl = configuration["Elasticsearch:Url"] ?? "http://localhost:9200";
        using var response = await http.GetAsync($"{baseUrl.TrimEnd('/')}/_cluster/health");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"HTTP {(int)response.StatusCode}");
        return "Search cluster is reachable.";
    });

    await AddCheckAsync(checks, "RabbitMQ", async () =>
    {
        var host = configuration["RabbitMQ:Host"] ?? "localhost";
        var port = int.TryParse(configuration["RabbitMQ:Port"] ?? "5672", out var parsedPort) ? parsedPort : 5672;
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(host, port);
        return "Message broker is reachable.";
    });

    await AddCheckAsync(checks, "Object storage", async () =>
    {
        using var http = httpClientFactory.CreateClient("readiness");
        var endpoint = configuration["ObjectStorage:Endpoint"] ?? "localhost:9000";
        using var response = await http.GetAsync($"http://{endpoint}/minio/health/live");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"HTTP {(int)response.StatusCode}");
        return "Silo object storage is reachable.";
    });

    await AddCheckAsync(checks, "XML batch", async () =>
    {
        var tableExists = await db.Database.SqlQueryRaw<int>(
            "SELECT CASE WHEN to_regclass('public.\"AccessLogEntries\"') IS NULL THEN 0 ELSE 1 END AS \"Value\"").SingleAsync();

        if (tableExists == 0)
            return "Waiting for the batch service to create the access-log table.";

        var count = await db.Database.SqlQueryRaw<long>(
            "SELECT COUNT(*) AS \"Value\" FROM \"AccessLogEntries\"").SingleAsync();
        return $"Batch table is ready with {count} persisted entry/entries.";
    });

    var hasError = checks.Any(check => check.Status == "error");
    return Results.Ok(new
    {
        status = hasError ? "issues" : "ready",
        checkedAtUtc = DateTime.UtcNow,
        checks,
        log = SystemDiagnostics.GetEntries()
    });
});

static async Task AddCheckAsync(List<ReadinessCheck> checks, string name, Func<Task<string>> check)
{
    try
    {
        var message = await check();
        checks.Add(new ReadinessCheck(name, "ok", message));
        SystemDiagnostics.Info(name, message);
    }
    catch (Exception exception)
    {
        checks.Add(new ReadinessCheck(name, "error", exception.Message));
        SystemDiagnostics.Error(name, exception.Message);
    }
}

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<PaperlessDbContext>();
    await db.Database.EnsureCreatedAsync();
    await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Documents\" ADD COLUMN IF NOT EXISTS \"Summary\" text NULL;");
    await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Documents\" ADD COLUMN IF NOT EXISTS \"OcrText\" text NULL;");
    await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS "AccessLogEntries" (
            "Id" bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            "SourceSystem" varchar(100) NOT NULL,
            "LogTimestampUtc" timestamptz NOT NULL,
            "UserName" varchar(255) NOT NULL,
            "Action" varchar(100) NOT NULL,
            "Resource" varchar(500) NOT NULL,
            "StatusCode" integer NOT NULL,
            "IpAddress" varchar(45),
            "SourceFile" varchar(255) NOT NULL,
            "ProcessedAtUtc" timestamptz NOT NULL DEFAULT now(),
            CONSTRAINT "UX_AccessLogEntries_File_Entry" UNIQUE ("SourceFile", "LogTimestampUtc", "UserName", "Action", "Resource")
        );
        """);
}

app.Run();

public partial class Program { }

public sealed record DocumentStorageOptions(string RootPath);

public sealed record AccessLogResponse(
    long Id,
    string SourceSystem,
    DateTime LogTimestampUtc,
    string UserName,
    string Action,
    string Resource,
    int StatusCode,
    string? IpAddress,
    string SourceFile,
    DateTime ProcessedAtUtc);
