using System.Text.Json;
using System.Text.Json.Serialization;
using Mailien.Data;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Microsoft.Data.Sqlite;

namespace Mailien.Query;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(IReadOnlyList<EmailAddress>))]
[JsonSerializable(typeof(IReadOnlyList<AttachmentRecord>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
internal sealed partial class QueryJsonContext : JsonSerializerContext
{
}

public sealed class ReactiveQueryService : IQueryEngine, IDisposable
{
    private readonly LocalDbStore _store;
    private bool _disposed;

    public event Action? QueryInvalidated;

    public ReactiveQueryService(LocalDbStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _store.DataChanged += OnDataChanged;
    }

    public async Task<IReadOnlyList<ThreadRecord>> QueryThreadsAsync(
        string query,
        int limit = 200,
        int offset = 0,
        CancellationToken ct = default)
    {
        var compiled = SqliteQueryCompiler.CompileThreads(query, limit, offset);
        return await _store.ExecuteReadAsync(async (conn, token) =>
        {
            using var cmd = Bind(conn, compiled);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var results = new List<ThreadRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                results.Add(new ThreadRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    (int)reader.GetInt64(4),
                    (int)reader.GetInt64(5),
                    reader.GetInt64(6) != 0,
                    reader.GetInt64(7) != 0,
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(8)),
                    DeserializeStrings(reader.GetString(9))));
            }
            return (IReadOnlyList<ThreadRecord>)results;
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MessageRecord>> QueryMessagesAsync(
        string query,
        int limit = 200,
        int offset = 0,
        CancellationToken ct = default)
    {
        var compiled = SqliteQueryCompiler.CompileMessages(query, limit, offset);
        return await _store.ExecuteReadAsync(async (conn, token) =>
        {
            using var cmd = Bind(conn, compiled);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var results = new List<MessageRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                results.Add(new MessageRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    new EmailAddress(reader.GetString(3), reader.GetString(4)),
                    JsonSerializer.Deserialize(reader.GetString(5), QueryJsonContext.Default.IReadOnlyListEmailAddress) ?? [],
                    JsonSerializer.Deserialize(reader.GetString(6), QueryJsonContext.Default.IReadOnlyListEmailAddress) ?? [],
                    reader.GetString(7),
                    reader.GetString(8),
                    reader.GetString(9),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(10)),
                    reader.GetInt64(11) != 0,
                    reader.GetInt64(12) != 0,
                    reader.GetInt64(13) != 0,
                    reader.GetString(14),
                    DeserializeStrings(reader.GetString(15)),
                    JsonSerializer.Deserialize(reader.GetString(16), QueryJsonContext.Default.IReadOnlyListAttachmentRecord) ?? [],
                    DeserializeStrings(reader.GetString(17)),
                    (int)reader.GetInt64(18)));
            }
            return (IReadOnlyList<MessageRecord>)results;
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AnnotationRecord>> QueryAnnotationsAsync(
        string @namespace,
        string? query = null,
        int limit = 200,
        CancellationToken ct = default)
    {
        var compiled = SqliteQueryCompiler.CompileAnnotations(@namespace, query, limit);
        return await _store.ExecuteReadAsync(async (conn, token) =>
        {
            using var cmd = Bind(conn, compiled);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var results = new List<AnnotationRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                results.Add(new AnnotationRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4))));
            }
            return (IReadOnlyList<AnnotationRecord>)results;
        }, ct).ConfigureAwait(false);
    }

    private static SqliteCommand Bind(SqliteConnection conn, CompiledSqlQuery compiled)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = compiled.Sql;
        foreach (var (name, value) in compiled.Parameters)
            cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    private static IReadOnlyList<string> DeserializeStrings(string json) =>
        string.IsNullOrWhiteSpace(json)
            ? []
            : JsonSerializer.Deserialize(json, QueryJsonContext.Default.IReadOnlyListString) ?? [];

    private void OnDataChanged() => QueryInvalidated?.Invoke();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _store.DataChanged -= OnDataChanged;
    }
}
