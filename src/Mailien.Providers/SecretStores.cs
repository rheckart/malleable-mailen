using System.Collections.Concurrent;
using System.Text;
using Mailien.Domain.Contracts;
using Tmds.DBus.Protocol;

namespace Mailien.Providers;

public sealed class InMemorySecretStore : ISecretStore
{
    readonly ConcurrentDictionary<string, string> secrets = new(StringComparer.Ordinal);

    public int Count => secrets.Count;
    public IReadOnlyCollection<string> Keys => [.. secrets.Keys];

    public Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(secrets.TryGetValue(key, out string? value) ? value : null);
    }

    public Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ct.ThrowIfCancellationRequested();
        secrets[key] = value ?? string.Empty;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ct.ThrowIfCancellationRequested();
        _ = secrets.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public void Clear() => secrets.Clear();
}

/// <summary>
/// Linux Secret Service (org.freedesktop.secrets) store using Tmds.DBus.Protocol.
/// Gracefully reports <see cref="IsAvailable"/> = false and falls back to an optional
/// fallback <see cref="ISecretStore"/> when the session bus or Secret Service is unavailable.
/// </summary>
public sealed class LinuxSecretServiceStore(ISecretStore? fallback = null) : ISecretStore, IAsyncDisposable
{
    const string ServiceBusName = "org.freedesktop.secrets";
    const string ServicePath = "/org/freedesktop/secrets";
    const string ServiceInterface = "org.freedesktop.Secret.Service";
    const string CollectionInterface = "org.freedesktop.Secret.Collection";
    const string ItemInterface = "org.freedesktop.Secret.Item";
    const string AppAttribute = "mailien";
    const string KeyAttribute = "key";

    readonly ISecretStore? fallback = fallback ?? new InMemorySecretStore();
    readonly SemaphoreSlim initLock = new(1, 1);
    DBusConnection? connection;
    ObjectPath? sessionPath;
    ObjectPath? collectionPath;
    bool initialized;

    public bool IsAvailable { get; private set; }
    public string? LastError { get; private set; }

    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (!await EnsureConnectedAsync(ct).ConfigureAwait(false))
            return this.fallback is not null ? await this.fallback.GetAsync(key, ct).ConfigureAwait(false) : null;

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

            if (TryParseLegacyAccountKey(key, out string? accountId, out string? kind))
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
            return this.fallback is not null ? await this.fallback.GetAsync(key, ct).ConfigureAwait(false) : null;
        }
    }

    public async Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (!await EnsureConnectedAsync(ct).ConfigureAwait(false))
        {
            if (this.fallback is not null)
                await this.fallback.SetAsync(key, value, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            await CreateOrReplaceItemAsync(key, value ?? string.Empty).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            MarkUnavailable(ex);
            if (this.fallback is not null)
                await this.fallback.SetAsync(key, value, ct).ConfigureAwait(false);
        }
    }

    public async Task DeleteAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (!await EnsureConnectedAsync(ct).ConfigureAwait(false))
        {
            if (this.fallback is not null)
                await this.fallback.DeleteAsync(key, ct).ConfigureAwait(false);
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
            if (this.fallback is not null)
                await this.fallback.DeleteAsync(key, ct).ConfigureAwait(false);
        }
    }

    async Task<bool> EnsureConnectedAsync(CancellationToken ct)
    {
        if (initialized)
            return IsAvailable;

        await initLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (initialized)
                return IsAvailable;

            initialized = true;
            string? address = DBusAddress.Session;
            if (string.IsNullOrWhiteSpace(address))
            {
                string? runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
                if (!string.IsNullOrWhiteSpace(runtimeDir))
                {
                    string busPath = Path.Combine(runtimeDir, "bus");
                    if (File.Exists(busPath))
                        address = $"unix:path={busPath}";
                }
            }

            if (string.IsNullOrWhiteSpace(address))
            {
                LastError = "DBUS_SESSION_BUS_ADDRESS is not set.";
                IsAvailable = false;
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
                IsAvailable = false;
                return false;
            }

            connection = conn;
            this.sessionPath = sessionPath;
            this.collectionPath = collectionPath;
            IsAvailable = true;
            LastError = null;
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            IsAvailable = false;
            return false;
        }
        finally
        {
            _ = initLock.Release();
        }
    }

    static Task<ObjectPath> OpenPlainSessionAsync(DBusConnection conn)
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
            static (message, _) =>
            {
                var reader = message.GetBodyReader();
                _ = reader.ReadVariantValue();
                return reader.ReadObjectPath();
            },
            null);
    }

    static Task<ObjectPath> ReadDefaultCollectionAsync(DBusConnection conn)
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
            static (message, _) =>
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

        string trimmed = key.Trim();
        if (trimmed.StartsWith("account_secret:", StringComparison.Ordinal))
            trimmed = trimmed["account_secret:".Length..];

        int sep = trimmed.LastIndexOf(':');
        if (sep <= 0 || sep >= trimmed.Length - 1)
            return false;

        accountId = trimmed[..sep];
        kind = trimmed[(sep + 1)..];
        return !string.IsNullOrWhiteSpace(accountId) && !string.IsNullOrWhiteSpace(kind);
    }

    async Task<ObjectPath?> ResolveUnlockedItemAsync((List<ObjectPath> Unlocked, List<ObjectPath> Locked) found)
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

    Task<(List<ObjectPath> Unlocked, List<ObjectPath> Locked)> SearchByAttributesAsync(IReadOnlyDictionary<string, string> attrs)
    {
        var conn = connection!;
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
            static (message, _) =>
            {
                var reader = message.GetBodyReader();
                var unlocked = reader.ReadArrayOfObjectPath();
                var locked = reader.ReadArrayOfObjectPath();
                return (Unlocked: new List<ObjectPath>(unlocked), Locked: new List<ObjectPath>(locked));
            },
            null);
    }

    Task<List<ObjectPath>> UnlockItemsAsync(IReadOnlyList<ObjectPath> lockedPaths)
    {
        var conn = connection!;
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
            static (message, _) =>
            {
                var reader = message.GetBodyReader();
                var unlocked = reader.ReadArrayOfObjectPath();
                _ = reader.ReadObjectPath(); // prompt path
                return new List<ObjectPath>(unlocked);
            },
            null);
    }

    Task<string> ReadItemSecretAsync(ObjectPath itemPath)
    {
        var conn = connection!;
        var sessionPath = this.sessionPath!.Value;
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
            static (message, _) =>
            {
                var reader = message.GetBodyReader();
                reader.AlignStruct();
                _ = reader.ReadObjectPath(); // session
                _ = reader.ReadArrayOfByte(); // parameters
                byte[] secretBytes = reader.ReadArrayOfByte(); // value
                _ = reader.ReadString(); // content_type
                return Encoding.UTF8.GetString(secretBytes);
            },
            null);
    }

    Task CreateOrReplaceItemAsync(string key, string value)
    {
        var conn = connection!;
        var collectionPath = this.collectionPath!.Value;
        var sessionPath = this.sessionPath!.Value;
        byte[] secretBytes = Encoding.UTF8.GetBytes(value);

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

    Task DeleteItemAsync(ObjectPath itemPath)
    {
        var conn = connection!;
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

    void MarkUnavailable(Exception ex)
    {
        LastError = ex.Message;
        IsAvailable = false;
    }

    public ValueTask DisposeAsync()
    {
        connection?.Dispose();
        connection = null;
        initLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
