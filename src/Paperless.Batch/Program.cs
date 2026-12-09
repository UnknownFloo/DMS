using System.Globalization;
using System.Xml.Linq;
using System.Xml.Schema;
using Npgsql;

// ############################
// Configurable daily access-log XML batch importer.
// ############################
var connectionString = Environment.GetEnvironmentVariable("BATCH_CONNECTION_STRING")
    ?? "Host=localhost;Port=5432;Database=paperless;Username=paperless;Password=paperless";
var inputFolder = Environment.GetEnvironmentVariable("BATCH_INPUT_FOLDER") ?? "/app/batch/input";
var archiveFolder = Environment.GetEnvironmentVariable("BATCH_ARCHIVE_FOLDER") ?? "/app/batch/archive";
var filenamePattern = Environment.GetEnvironmentVariable("BATCH_FILENAME_PATTERN") ?? "access-log-*.xml";
var scheduledTime = Environment.GetEnvironmentVariable("BATCH_SCHEDULE_TIME") ?? "01:00";
var xsdPath = Environment.GetEnvironmentVariable("BATCH_XSD_PATH") ?? "/app/batch/access-logs.xsd";
var runOnStartup = string.Equals(Environment.GetEnvironmentVariable("BATCH_RUN_ON_STARTUP"), "true", StringComparison.OrdinalIgnoreCase);
var removeAfterProcessing = !string.Equals(Environment.GetEnvironmentVariable("BATCH_ARCHIVE_REMOVE_SOURCE"), "false", StringComparison.OrdinalIgnoreCase);

if (!TryParseSchedule(scheduledTime, out var schedule))
{
    throw new InvalidOperationException($"Invalid BATCH_SCHEDULE_TIME '{scheduledTime}'. Use HH:mm.");
}

Directory.CreateDirectory(inputFolder);
Directory.CreateDirectory(archiveFolder);

Console.WriteLine($"Access-log batch service started. Schedule={scheduledTime}, input={inputFolder}, pattern={filenamePattern}");

if (runOnStartup)
{
    await ProcessPendingFilesAsync();
}

using var stopping = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    stopping.Cancel();
};

while (!stopping.IsCancellationRequested)
{
    var now = DateTime.Now;
    var nextRun = now.Date.Add(schedule);
    if (now >= nextRun)
    {
        nextRun = nextRun.AddDays(1);
    }

    var delay = nextRun - now;
    Console.WriteLine($"Next batch run at {nextRun:yyyy-MM-dd HH:mm:ss} (in {delay:hh\\:mm\\:ss}).");
    try
    {
        await Task.Delay(delay, stopping.Token);
    }
    catch (OperationCanceledException) when (stopping.IsCancellationRequested)
    {
        break;
    }

    if (!stopping.IsCancellationRequested)
    {
        await ProcessPendingFilesAsync();
    }
}

bool TryParseSchedule(string value, out TimeSpan parsed)
{
    return TimeSpan.TryParseExact(value, "hh\\:mm", CultureInfo.InvariantCulture, out parsed);
}

async Task ProcessPendingFilesAsync()
{
    try
    {
        await EnsureSchemaAsync();
        var files = Directory.EnumerateFiles(inputFolder, filenamePattern, SearchOption.TopDirectoryOnly)
            .Where(path => Path.GetExtension(path).Equals(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        Console.WriteLine($"[{DateTime.UtcNow:O}] Processing {files.Length} access-log file(s).");
        foreach (var file in files)
        {
            await ProcessFileAsync(file);
        }
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"[{DateTime.UtcNow:O}] Batch failed: {exception}");
    }
}

async Task EnsureSchemaAsync()
{
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();

    await using var command = connection.CreateCommand();
    command.CommandText = """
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
        CREATE INDEX IF NOT EXISTS "IX_AccessLogEntries_LogTimestampUtc" ON "AccessLogEntries" ("LogTimestampUtc" DESC);
        """;
    await command.ExecuteNonQueryAsync();
}

async Task ProcessFileAsync(string file)
{
    XDocument document;
    try
    {
        document = await XDocument.LoadAsync(File.OpenRead(file), LoadOptions.None, CancellationToken.None);
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"[batch] Invalid XML '{Path.GetFileName(file)}': {exception.Message}");
        return;
    }

    if (!ValidateAgainstXsd(document, file))
    {
        return;
    }

    var sourceSystem = ((string?)document.Root!.Attribute("sourceSystem") ?? string.Empty).Trim();
    var entries = document.Root.Elements()
        .Where(element => element.Name.LocalName == "entry")
        .ToArray();
    var processed = 0;

    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    await using var transaction = await connection.BeginTransactionAsync();

    foreach (var entry in entries)
    {
        var timestampText = (string?)entry.Element("timestampUtc");
        var userName = ((string?)entry.Element("user") ?? string.Empty).Trim();
        var action = ((string?)entry.Element("action") ?? string.Empty).Trim();
        var resource = ((string?)entry.Element("resource") ?? string.Empty).Trim();
        var statusText = (string?)entry.Element("statusCode");
        var ipAddress = (string?)entry.Element("ipAddress");

        if (!DateTimeOffset.TryParse(timestampText, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var timestamp)
            || string.IsNullOrWhiteSpace(userName)
            || string.IsNullOrWhiteSpace(action)
            || string.IsNullOrWhiteSpace(resource)
            || !int.TryParse(statusText, NumberStyles.None, CultureInfo.InvariantCulture, out var statusCode)
            || statusCode is < 100 or > 599)
        {
            throw new InvalidDataException($"Invalid access-log entry in '{Path.GetFileName(file)}'.");
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO "AccessLogEntries"
                ("SourceSystem", "LogTimestampUtc", "UserName", "Action", "Resource", "StatusCode", "IpAddress", "SourceFile")
            VALUES (@sourceSystem, @timestamp, @userName, @action, @resource, @statusCode, @ipAddress, @sourceFile)
            ON CONFLICT ("SourceFile", "LogTimestampUtc", "UserName", "Action", "Resource") DO NOTHING;
            """;
        command.Parameters.AddWithValue("sourceSystem", sourceSystem);
        command.Parameters.AddWithValue("timestamp", timestamp.UtcDateTime);
        command.Parameters.AddWithValue("userName", userName);
        command.Parameters.AddWithValue("action", action);
        command.Parameters.AddWithValue("resource", resource);
        command.Parameters.AddWithValue("statusCode", statusCode);
        command.Parameters.AddWithValue("ipAddress", (object?)ipAddress?.Trim() ?? DBNull.Value);
        command.Parameters.AddWithValue("sourceFile", Path.GetFileName(file));
        processed += await command.ExecuteNonQueryAsync();
    }

    await transaction.CommitAsync();
    await ArchiveFileAsync(file);
    Console.WriteLine($"[batch] Processed {processed} row(s) from '{Path.GetFileName(file)}'.");
}

bool ValidateAgainstXsd(XDocument document, string file)
{
    if (!File.Exists(xsdPath))
    {
        Console.Error.WriteLine($"[batch] XSD not found at '{xsdPath}'; file '{Path.GetFileName(file)}' was rejected.");
        return false;
    }

    var schemas = new XmlSchemaSet();
    schemas.Add(string.Empty, xsdPath);
    var isValid = true;
    document.Validate(schemas, (_, args) =>
    {
        isValid = false;
        Console.Error.WriteLine($"[batch] XSD validation failed for '{Path.GetFileName(file)}': {args.Message}");
    });

    if (isValid && document.Root?.Name.LocalName == "accessLogs"
        && string.IsNullOrWhiteSpace((string?)document.Root.Attribute("sourceSystem")))
    {
        Console.Error.WriteLine($"[batch] XSD validation failed for '{Path.GetFileName(file)}': sourceSystem is required.");
        isValid = false;
    }

    return isValid;
}

Task ArchiveFileAsync(string file)
{
    if (removeAfterProcessing)
    {
        var archivedPath = Path.Combine(archiveFolder, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}-{Path.GetFileName(file)}");
        File.Move(file, archivedPath);
        Console.WriteLine($"[batch] Archived '{Path.GetFileName(file)}' to '{archivedPath}'.");
    }
    else
    {
        var archivedPath = Path.Combine(archiveFolder, Path.GetFileName(file));
        if (File.Exists(archivedPath)) File.Delete(archivedPath);
        File.Copy(file, archivedPath);
        Console.WriteLine($"[batch] Copied '{Path.GetFileName(file)}' to '{archivedPath}'.");
    }

    return Task.CompletedTask;
}