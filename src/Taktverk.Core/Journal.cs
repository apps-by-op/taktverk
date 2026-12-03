using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Taktverk.Core;

/// <summary>A previewed plan. PlanId is derived from the content, so the same preview yields the same id.</summary>
public sealed record PlanRecord(
    string PlanId,
    string PlanHash,
    string SetRef,
    string SourceClipRef,
    string SourceFingerprint,
    int SourceNoteCount,
    string TargetSlotRef,
    string RecipeName,
    int RecipeVersion,
    long Seed,
    int Pitch,
    IReadOnlyList<Note> AddedNotes,
    string ExpectedFingerprint,
    string Kind = PlanKind.Variation,
    // Transition: the clip is created empty, so its expected empty state replaces the source fingerprint.
    string? BaseFingerprint = null,
    string? TrackRef = null,
    double StretchStart = 0,
    double ClipLength = 0,
    string? ClipName = null,
    string? Style = null,
    ParameterPlan? Parameter = null);

public static class PlanKind
{
    public const string Variation = "variation";
    public const string Transition = "transition";
    public const string Parameter = "parameter";
}

public sealed record ParameterPlan(
    string DeviceRef, string ParameterRef, string DeviceName, string ParameterName, string TrackName,
    double OldValue, double NewValue, double Min, double Max, string? OldDisplay, string? NewDisplay);

public static class OperationStatus
{
    public const string InProgress = "in_progress";
    public const string Applied = "applied";
    public const string Conflict = "conflict";
    public const string Partial = "partial";
    public const string Unknown = "unknown";
    public const string Failed = "failed";
    public const string Restored = "restored";
}

public sealed record StepRecord(string Name, string Status, string? Detail = null);

public sealed record OperationRecord(
    string RequestId,
    string PlanId,
    string PlanHash,
    string Status,
    IReadOnlyList<StepRecord> Steps,
    string? CreatedClipRef,
    string? ReceiptFingerprint,
    string Message,
    string CreatedUtc,
    string UpdatedUtc,
    double? AppliedValue = null);

/// <summary>Local SQLite record of plans and write attempts. It is what makes a repeated or
/// interrupted request answerable after a server restart.</summary>
public sealed class Journal : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly SqliteConnection _connection;
    private readonly Lock _gate = new();

    public Journal(string path)
    {
        if (path != ":memory:" && Path.GetDirectoryName(Path.GetFullPath(path)) is { } folder)
            Directory.CreateDirectory(folder);
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        _connection.Open();
        Execute("""
            CREATE TABLE IF NOT EXISTS plans (plan_id TEXT PRIMARY KEY, json TEXT NOT NULL, created_utc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS operations (request_id TEXT PRIMARY KEY, json TEXT NOT NULL);
            """);
    }

    public void SavePlan(PlanRecord plan) =>
        Execute("INSERT OR IGNORE INTO plans (plan_id, json, created_utc) VALUES ($id, $json, $now)",
            ("$id", plan.PlanId), ("$json", JsonSerializer.Serialize(plan, Json)), ("$now", DateTime.UtcNow.ToString("O")));

    public PlanRecord? GetPlan(string planId) => Read<PlanRecord>("SELECT json FROM plans WHERE plan_id = $id", planId);

    public OperationRecord? GetOperation(string requestId) =>
        Read<OperationRecord>("SELECT json FROM operations WHERE request_id = $id", requestId);

    /// <summary>True when another journaled request already created the given clip.</summary>
    public bool IsClipClaimedByOther(string clipRef, string requestId)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT json FROM operations WHERE request_id <> $id";
            command.Parameters.AddWithValue("$id", requestId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                if (JsonSerializer.Deserialize<OperationRecord>(reader.GetString(0), Json)?.CreatedClipRef == clipRef) return true;
            return false;
        }
    }

    /// <summary>Fails if the request id already exists; the caller must have checked first.</summary>
    public void InsertOperation(OperationRecord operation) =>
        Execute("INSERT INTO operations (request_id, json) VALUES ($id, $json)",
            ("$id", operation.RequestId), ("$json", JsonSerializer.Serialize(operation, Json)));

    public void UpdateOperation(OperationRecord operation) =>
        Execute("UPDATE operations SET json = $json WHERE request_id = $id",
            ("$id", operation.RequestId), ("$json", JsonSerializer.Serialize(operation, Json)));

    private T? Read<T>(string sql, string id) where T : class
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("$id", id);
            return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<T>(json, Json) : null;
        }
    }

    private void Execute(string sql, params (string Name, string Value)[] parameters)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            command.ExecuteNonQuery();
        }
    }

    public void Dispose() => _connection.Dispose();
}
