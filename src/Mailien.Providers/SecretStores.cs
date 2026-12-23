using System.Collections.Concurrent;
using System.Text;
using Mailien.Domain.Contracts;
using Tmds.DBus.Protocol;

namespace Mailien.Providers;

public sealed class InMemorySecretStore : ISecretStore
{
    private readonly ConcurrentDictionary<string, string> _secrets = new(StringComparer.Ordinal);

    public int Count => _secrets.Count;
    public IReadOnlyCollection<string> Keys => _secrets.Keys.ToList();

    public Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_secrets.TryGetValue(key, out var value) ? value : null);
    }

    public Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ct.ThrowIfCancellationRequested();
        _secrets[key] = value ?? string.Empty;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ct.ThrowIfCancellationRequested();
        _secrets.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public void Clear() => _secrets.Clear();
}

/// <summary>
/// Linux Secret Service (org.freedesktop.secrets) store using Tmds.DBus.Protocol.
/// Gracefully reports <see cref="IsAvailable"/> = false and falls back to an optional
/// fallback <see cref="ISecretStore"/> when the session bus or Secret Service is unavailable.
/// </summary>
public sealed class LinuxSecretServiceStore : ISecretStore, IAsyncDisposable
{
    private const string ServiceBusName = "org.freedesktop.secrets";
    private const string ServicePath = "/org/freedesktop/secrets";
    private const string ServiceInterface = "org.freedesktop.Secret.Service";
    private const string CollectionInterface = "org.freedesktop.Secret.Collection";
    private const string ItemInterface = "org.freedesktop.Secret.Item";
    private const string AppAttribute = "mailien";
    private const string KeyAttribute = "key";

    private readonly ISecretStore? _fallback;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private DBusConnection? _connection;
    private ObjectPath? _sessionPath;
    private ObjectPath? _collectionPath;
    private bool _initialized;
    private bool _available;

    public bool IsAvailable => _available;
    public string? LastError { get; private set; }

    public LinuxSecretServiceStore(ISecretStore? fallback = null)
    {
        _fallback = fallback ?? new InMemorySecretStore();
    }

    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (!await EnsureConnectedAsync(ct).ConfigureAwait(false))
            return _fallback is not null ? await _fallback.GetAsync(key, ct).ConfigureAwait(false) : null;

        try
        {
            var canonical = await SearchByAttributesAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["app"] = AppAttribute,
                [KeyAttribute] = key
            }).ConfigureAwait(false);

            var targetPath = await ResolveUnlockedItemAsync(canonical).ConfigureAwait(false);
            if (targetPath is not null)
                return await ReadItemSecretAsync(targetPath.Value).ConfigureAwait(false);

            if (TryParseLegacyAccountKey(key, out var accountId, out var kind))
            {
                var legacy = await SearchByAttributesAsync(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["account_id"] = accountId,
                    ["kind"] = kind
                }).ConfigureAwait(false);

                var legacyPath = await ResolveUnlockedItemAsync(legacy).ConfigureAwait(false);
                if (legacyPath is not null)
                    return await ReadItemSecretAsync(legacyPath.Value).ConfigureAwait(false);
            }

            return null;
        }
        catch (Exception ex)
        {
            MarkUnavailable(ex);
            return _fallback is not null ? await _fallback.GetAsync(key, ct).ConfigureAwait(false) : null;
        }
    }

    public async Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (!await EnsureConnectedAsync(ct).ConfigureAwait(false))
        {
            if (_fallback is not null)
                await _fallback.SetAsync(key, value, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            await CreateOrReplaceItemAsync(key, value ?? string.Empty).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            MarkUnavailable(ex);
            if (_fallback is not null)
                await _fallback.SetAsync(key, value, ct).ConfigureAwait(false);
        }
    }

    public async Task DeleteAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (!await EnsureConnectedAsync(ct).ConfigureAwait(false))
        {
            if (_fallback is not null)
                await _fallback.DeleteAsync(key, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            var (unlocked, locked) = await SearchByAttributesAsync(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["app"] = AppAttribute,
                [KeyAttribute] = key
            }).ConfigureAwait(false);
            foreach (var itemPath in unlocked)
                await DeleteItemAsync(itemPath).ConfigureAwait(false);
            foreach (var itemPath in locked)
                await DeleteItemAsync(itemPath).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            MarkUnavailable(ex);
            if (_fallback is not null)
                await _fallback.DeleteAsync(key, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> EnsureConnectedAsync(CancellationToken ct)
    {
        if (_initialized)
            return _available;

        await _initLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized)
                return _available;

            _initialized = true;
            var address = DBusAddress.Session;
            if (string.IsNullOrWhiteSpace(address))
            {
                var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
                if (!string.IsNullOrWhiteSpace(runtimeDir))
                {
                    var busPath = Path.Combine(runtimeDir, "bus");
                    if (File.Exists(busPath))
                        address = $"unix:path={busPath}";
                }
            }

            if (string.IsNullOrWhiteSpace(address))
            {
                LastError = "DBUS_SESSION_BUS_ADDRESS is not set.";
                _available = false;
                return false;
            }

            var conn = new DBusConnection(address);
            await conn.ConnectAsync().ConfigureAwait(false);

            var sessionPath = await OpenPlainSessionAsync(conn).ConfigureAwait(false);
            var collectionPath = await ReadDefaultCollectionAsync(conn).ConfigureAwait(false);
            if (string.IsNullOrEmpty(collectionPath.ToString()) || collectionPath.ToString() == "/")
            {
                conn.Dispose();
                LastError = "Secret Service default collection is not available.";
                _available = false;
                return false;
            }

            _connection = conn;
            _sessionPath = sessionPath;
            _collectionPath = collectionPath;
            _available = true;
            LastError = null;
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _available = false;
            return false;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private static Task<ObjectPath> OpenPlainSessionAsync(DBusConnection conn)
    {
        static MessageBuffer BuildRequest(DBusConnection c)
        {
            using var writer = c.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: ServiceBusName,
                path: ServicePath,
                @interface: ServiceInterface,
                signature: "sv",
                member: "OpenSession");
            writer.WriteString("plain");
            writer.WriteVariantString(string.Empty);
            return writer.CreateMessage();
        }

        return conn.CallMethodAsync(
            BuildRequest(conn),
            static (Message message, object? _) =>
            {
                var reader = message.GetBodyReader();
                _ = reader.ReadVariantValue();
                return reader.ReadObjectPath();
            },
            null);
    }

    private static Task<ObjectPath> ReadDefaultCollectionAsync(DBusConnection conn)
    {
        static MessageBuffer BuildRequest(DBusConnection c)
        {
            using var writer = c.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: ServiceBusName,
                path: ServicePath,
                @interface: ServiceInterface,
                signature: "s",
                member: "ReadAlias");
            writer.WriteString("default");
            return writer.CreateMessage();
        }

        return conn.CallMethodAsync(
            BuildRequest(conn),
            static (Message message, object? _) =>
            {
                var reader = message.GetBodyReader();
                return reader.ReadObjectPath();
            },
            null);
    }

    public static bool TryParseLegacyAccountKey(string key, out string accountId, out string kind)
    {
        accountId = string.Empty;
        kind = string.Empty;
        if (string.IsNullOrWhiteSpace(key))
            return false;

        var trimmed = key.Trim();
        if (trimmed.StartsWith("account_secret:", StringComparison.Ordinal))
            trimmed = trimmed["account_secret:".Length..];

        var sep = trimmed.LastIndexOf(':');
        if (sep <= 0 || sep >= trimmed.Length - 1)
            return false;

        accountId = trimmed[..sep];
        kind = trimmed[(sep + 1)..];
        return !string.IsNullOrWhiteSpace(accountId) && !string.IsNullOrWhiteSpace(kind);
    }

    private async Task<ObjectPath?> ResolveUnlockedItemAsync((List<ObjectPath> Unlocked, List<ObjectPath> Locked) found)
    {
        if (found.Unlocked.Count > 0)
            return found.Unlocked[0];

        if (found.Locked.Count == 0)
            return null;

        var newlyUnlocked = await UnlockItemsAsync(found.Locked).ConfigureAwait(false);
        if (newlyUnlocked.Count > 0)
            return newlyUnlocked[0];

        LastError = "OS keyring item is locked — unlock your login keyring.";
        return null;
    }

    private Task<(List<ObjectPath> Unlocked, List<ObjectPath> Locked)> SearchByAttributesAsync(IReadOnlyDictionary<string, string> attrs)
    {
        var conn = _connection!;
        static MessageBuffer BuildRequest(DBusConnection c, IReadOnlyDictionary<string, string> searchAttrs)
        {
            using var writer = c.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: ServiceBusName,
                path: ServicePath,
                @interface: ServiceInterface,
                signature: "a{ss}",
                member: "SearchItems");
            var dictStart = writer.WriteDictionaryStart();
            foreach (var pair in searchAttrs)
            {
                writer.WriteDictionaryEntryStart();
                writer.WriteString(pair.Key);
                writer.WriteString(pair.Value);
            }
            writer.WriteDictionaryEnd(dictStart);
            return writer.CreateMessage();
        }

        return conn.CallMethodAsync(
            BuildRequest(conn, attrs),
            static (Message message, object? _) =>
            {
                var reader = message.GetBodyReader();
                var unlocked = reader.ReadArrayOfObjectPath();
                var locked = reader.ReadArrayOfObjectPath();
                return (Unlocked: new List<ObjectPath>(unlocked), Locked: new List<ObjectPath>(locked));
            },
            null);
    }

    private Task<List<ObjectPath>> UnlockItemsAsync(IReadOnlyList<ObjectPath> lockedPaths)
    {
        var conn = _connection!;
        static MessageBuffer BuildRequest(DBusConnection c, IReadOnlyList<ObjectPath> paths)
        {
            using var writer = c.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: ServiceBusName,
                path: ServicePath,
                @interface: ServiceInterface,
                signature: "ao",
                member: "Unlock");
            var arrStart = writer.WriteArrayStart(DBusType.ObjectPath);
            foreach (var p in paths)
                writer.WriteObjectPath(p);
            writer.WriteArrayEnd(arrStart);
            return writer.CreateMessage();
        }

        return conn.CallMethodAsync(
            BuildRequest(conn, lockedPaths),
            static (Message message, object? _) =>
            {
                var reader = message.GetBodyReader();
                var unlocked = reader.ReadArrayOfObjectPath();
                _ = reader.ReadObjectPath(); // prompt path
                return new List<ObjectPath>(unlocked);
            },
            null);
    }

    private Task<string> ReadItemSecretAsync(ObjectPath itemPath)
    {
        var conn = _connection!;
        var sessionPath = _sessionPath!.Value;
        static MessageBuffer BuildRequest(DBusConnection c, ObjectPath path, ObjectPath session)
        {
            using var writer = c.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: ServiceBusName,
                path: path.ToString(),
                @interface: ItemInterface,
                signature: "o",
                member: "GetSecret");
            writer.WriteObjectPath(session);
            return writer.CreateMessage();
        }

        return conn.CallMethodAsync(
            BuildRequest(conn, itemPath, sessionPath),
            static (Message message, object? _) =>
            {
                var reader = message.GetBodyReader();
                reader.AlignStruct();
                _ = reader.ReadObjectPath(); // session
                _ = reader.ReadArrayOfByte(); // parameters
                var secretBytes = reader.ReadArrayOfByte(); // value
                _ = reader.ReadString(); // content_type
                return Encoding.UTF8.GetString(secretBytes);
            },
            null);
    }

    private Task CreateOrReplaceItemAsync(string key, string value)
    {
        var conn = _connection!;
        var collectionPath = _collectionPath!.Value;
        var sessionPath = _sessionPath!.Value;
        var secretBytes = Encoding.UTF8.GetBytes(value);

        static MessageBuffer BuildRequest(DBusConnection c, ObjectPath collection, ObjectPath session, string itemKey, byte[] bytes)
        {
            using var writer = c.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: ServiceBusName,
                path: collection.ToString(),
                @interface: CollectionInterface,
                signature: "a{sv}(oayays)b",
                member: "CreateItem");

            var propsStart = writer.WriteDictionaryStart();
            writer.WriteDictionaryEntryStart();
            writer.WriteString("org.freedesktop.Secret.Item.Label");
            writer.WriteVariantString($"Mailien ({itemKey})");
            writer.WriteDictionaryEntryStart();
            writer.WriteString("org.freedesktop.Secret.Item.Attributes");
            var attrsDict = new Dict<string, string>
            {
                ["app"] = AppAttribute,
                [KeyAttribute] = itemKey
            };
            writer.WriteVariant(attrsDict);
            writer.WriteDictionaryEnd(propsStart);

            writer.WriteStructureStart();
            writer.WriteObjectPath(session);
            writer.WriteArray(Array.Empty<byte>());
            writer.WriteArray(bytes);
            writer.WriteString("text/plain; charset=utf8");

            writer.WriteBool(true); // replace
            return writer.CreateMessage();
        }

        return conn.CallMethodAsync(BuildRequest(conn, collectionPath, sessionPath, key, secretBytes));
    }

    private Task DeleteItemAsync(ObjectPath itemPath)
    {
        var conn = _connection!;
        static MessageBuffer BuildRequest(DBusConnection c, ObjectPath path)
        {
            using var writer = c.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: ServiceBusName,
                path: path.ToString(),
                @interface: ItemInterface,
                member: "Delete");
            return writer.CreateMessage();
        }

        return conn.CallMethodAsync(BuildRequest(conn, itemPath));
    }

    private void MarkUnavailable(Exception ex)
    {
        LastError = ex.Message;
        _available = false;
    }

    public ValueTask DisposeAsync()
    {
        _connection?.Dispose();
        _connection = null;
        _initLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
