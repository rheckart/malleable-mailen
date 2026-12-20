using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Mailien.Crypto;
using Mailien.Data;
using Mailien.Desktop;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Mailien.Providers;
using Mailien.Specs;
using Mailien.UI.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mailien.UI.Tests;

public sealed class WorkspaceSpecPersistenceTests
{
    [Fact]
    public async Task WorkspaceStateService_PersistsEditsPackSwitchUndoRedoAndRestoreAcrossColdRestart()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"mailien-spec-test-{Guid.NewGuid():N}.db");
        try
        {
            string defaultName;
            string? rev0Id;
            string? rev1Id;
            string switchedPackName;

            await using (var store = new LocalDbStore(dbPath))
            {
                var state = new WorkspaceStateService(localStore: store);
                await state.LoadPersistedRevisionsAsync();

                defaultName = state.ActiveSpec.Metadata.Name;
                rev0Id = state.History[0].RevisionId;
                Assert.False(string.IsNullOrWhiteSpace(rev0Id));

                // 1. Apply custom YAML edit
                var v2 = WorkspaceSpecCodec.DeserializeYaml(state.ActiveSpecYaml);
                v2.Metadata.Name = "Custom YAML v2";
                Assert.True(state.ApplySpecYaml(WorkspaceSpecCodec.SerializeYaml(v2), "Edited YAML v2").IsValid);
                rev1Id = state.History[^1].RevisionId;
                Assert.False(string.IsNullOrWhiteSpace(rev1Id));

                // 2. Switch starter pack
                Assert.True(state.SwitchStarterPack("dev-triage"));
                switchedPackName = state.ActiveSpec.Metadata.Name;

                // 3. Apply another spec edit
                var v3 = WorkspaceSpecCodec.DeserializeYaml(state.ActiveSpecYaml);
                v3.Metadata.Name = "Custom YAML v3";
                Assert.True(state.ApplySpec(v3, "Renamed to Custom YAML v3").IsValid);

                await state.FlushPersistenceAsync();

                var allRevs = await store.ListSpecRevisionsAsync(limit: 50);
                Assert.Equal(4, allRevs.Count);
                Assert.Equal(state.History[^1].RevisionId, (await store.GetActiveSpecRevisionAsync())?.Id);

                // 4. Undo -> Redo persist is_active changes
                Assert.True(state.Undo());
                await state.FlushPersistenceAsync();
                Assert.Equal(switchedPackName, state.ActiveSpec.Metadata.Name);
                Assert.Equal(state.History[2].RevisionId, (await store.GetActiveSpecRevisionAsync())?.Id);

                Assert.True(state.Redo());
                await state.FlushPersistenceAsync();
                Assert.Equal("Custom YAML v3", state.ActiveSpec.Metadata.Name);
                Assert.Equal(state.History[3].RevisionId, (await store.GetActiveSpecRevisionAsync())?.Id);

                // 5. Restore specific revision by ID and by history index
                Assert.True(state.RestoreRevision(rev0Id!));
                await state.FlushPersistenceAsync();
                Assert.Equal(defaultName, state.ActiveSpec.Metadata.Name);
                Assert.Equal(rev0Id, (await store.GetActiveSpecRevisionAsync())?.Id);

                Assert.False(state.RestoreRevision("rev-does-not-exist"));
                Assert.False(state.RestoreHistoryIndex(-1));
                Assert.False(state.RestoreHistoryIndex(99));

                Assert.True(state.RestoreHistoryIndex(1));
                await state.FlushPersistenceAsync();
                Assert.Equal("Custom YAML v2", state.ActiveSpec.Metadata.Name);
                Assert.Equal(rev1Id, (await store.GetActiveSpecRevisionAsync())?.Id);
            }

            // 6. Simulate cold restart with brand-new LocalDbStore and WorkspaceStateService
            await using (var restartedStore = new LocalDbStore(dbPath))
            {
                var restartedState = new WorkspaceStateService(localStore: restartedStore);
                await restartedState.LoadPersistedRevisionsAsync();

                Assert.Equal(4, restartedState.History.Count);
                Assert.Equal(1, restartedState.HistoryIndex);
                Assert.Equal("Custom YAML v2", restartedState.ActiveSpec.Metadata.Name);
                Assert.Equal(rev0Id, restartedState.History[0].RevisionId);
                Assert.Equal(rev1Id, restartedState.History[1].RevisionId);
                Assert.True(restartedState.CanUndo);
                Assert.True(restartedState.CanRedo);
            }
        }
        finally
        {
            TryDeleteFile(dbPath);
            TryDeleteFile($"{dbPath}-wal");
            TryDeleteFile($"{dbPath}-shm");
        }
    }

    [Fact]
    public async Task WorkspaceStateService_LoadPersistedRevisions_FallsBackWhenActiveYamlCorrupt()
    {
        await using var store = new LocalDbStore(":memory:");
        var state = new WorkspaceStateService(localStore: store);
        await state.LoadPersistedRevisionsAsync();
        var validName = state.ActiveSpec.Metadata.Name;

        // Inject a newer corrupt revision as active directly in SQLite.
        await store.AddSpecRevisionAsync(new SpecRevisionRecord(
            Id: "rev-corrupt",
            SpecYaml: "not: [valid: yaml",
            Sha256: "badsha",
            Source: "corrupt",
            Summary: "Broken revision",
            CreatedAt: DateTimeOffset.UtcNow.AddSeconds(10),
            IsActive: true));

        var reloaded = new WorkspaceStateService(localStore: store);
        await reloaded.LoadPersistedRevisionsAsync();

        Assert.Equal(validName, reloaded.ActiveSpec.Metadata.Name);
        Assert.Contains("valid revision", reloaded.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WorkspaceStateService_OpenSculptorWithPrompt_HandoffWorks()
    {
        var state = new WorkspaceStateService();
        var changes = 0;
        state.Changed += () => changes++;

        var thread = new UiThreadSummary(
            Id: "t1",
            AccountId: "a1",
            Subject: "Production incident",
            Snippet: "CPU at 99%",
            SenderName: "Pager",
            SenderEmail: "alerts@example.com",
            LastMessageAt: DateTimeOffset.UtcNow,
            MessageCount: 1,
            UnreadCount: 1,
            IsStarred: false,
            HasAttachments: false,
            HasListUnsubscribe: false,
            SenderInContacts: false,
            LocalScamScore: 0,
            Labels: ["inbox"],
            Chips: []);

        state.OpenThreadContextMenu(thread, 100, 200);
        Assert.NotNull(state.ContextMenu);
        Assert.False(state.IsSculptorOpen);

        var before = changes;
        state.OpenSculptorWithPrompt("  Highlight urgent outage threads  ");
        Assert.True(state.IsSculptorOpen);
        Assert.Null(state.ContextMenu);
        Assert.Equal("Highlight urgent outage threads", state.SculptorDraftPrompt);
        Assert.True(changes > before);

        Assert.Equal("Highlight urgent outage threads", state.ConsumeSculptorDraftPrompt());
        Assert.Null(state.SculptorDraftPrompt);
        Assert.Null(state.ConsumeSculptorDraftPrompt());
    }

    [Fact]
    public async Task AddMailienUiServices_WiresOptionalLocalStore()
    {
        // Without ILocalStore
        var withoutStore = new ServiceCollection();
        withoutStore.AddMailienUiServices();
        using (var sp = withoutStore.BuildServiceProvider())
        using (var scope = sp.CreateScope())
        {
            var ws = scope.ServiceProvider.GetRequiredService<WorkspaceStateService>();
            await ws.LoadPersistedRevisionsAsync();
            Assert.NotNull(ws.ActiveSpec);
        }

        // With ILocalStore
        await using var store = new LocalDbStore(":memory:");
        var withStore = new ServiceCollection();
        withStore.AddSingleton<ILocalStore>(store);
        withStore.AddMailienUiServices();
        using (var sp = withStore.BuildServiceProvider())
        using (var scope = sp.CreateScope())
        {
            var ws = scope.ServiceProvider.GetRequiredService<WorkspaceStateService>();
            await ws.LoadPersistedRevisionsAsync();
            Assert.Single(await store.ListSpecRevisionsAsync(limit: 10));
        }
    }

    [Fact]
    public async Task DesktopCloudSyncService_EndToEndEncryptedRoundTrip_ActivatesRemoteSpecAndProtectsSecrets()
    {
        const string passphrase = "correct-horse-battery-staple-sync-test";
        const string authToken = "jwt-bearer-secret-token";
        const string userId = "11111111-2222-3333-4444-555555555555";
        const string serverUrl = "https://sync.test.local";

        var server = new MockCloudSyncServer();

        await using var storeA = new LocalDbStore(":memory:");
        await storeA.SetSettingAsync(DesktopCloudSyncService.KeyServerUrl, serverUrl);
        var secretsA = new InMemorySecretStore();
        var stateA = new WorkspaceStateService(localStore: storeA);
        await stateA.LoadPersistedRevisionsAsync();

        var custom = WorkspaceSpecCodec.DeserializeYaml(stateA.ActiveSpecYaml);
        custom.Metadata.Name = "Device A Cloud Spec";
        Assert.True(stateA.ApplySpec(custom, "Customize on Device A").IsValid);
        await stateA.FlushPersistenceAsync();

        var syncA = new DesktopCloudSyncService(storeA, secretsA, stateA, KdfParams.FastForTests);
        using var httpA = new HttpClient(server) { BaseAddress = new Uri(serverUrl) };
        var statusA = await syncA.SyncNowAsync(passphrase, authToken, userId, httpA);

        Assert.True(statusA.Ok, statusA.Message);
        Assert.True(statusA.Configured);
        Assert.True(statusA.LastSeq >= 1);
        Assert.NotNull(statusA.LastSyncedAt);
        Assert.Equal("Device A Cloud Spec", statusA.ActiveSpecName);
        Assert.True(statusA.SpecRevisionCount >= 2);
        Assert.Equal($"Bearer {authToken}", server.LastAuthorizationHeader);

        // Secrets must ONLY live in ISecretStore, never SQLite settings.
        var settingsA = await storeA.GetAllSettingsAsync();
        AssertNoSecretsInSettings(settingsA, passphrase, authToken, userId);

        // Server must only see opaque encrypted payload (no plaintext spec name or secrets).
        var serverDump = server.DumpRawPayloads();
        Assert.NotEmpty(serverDump);
        Assert.DoesNotContain("Device A Cloud Spec", serverDump, StringComparison.Ordinal);
        Assert.DoesNotContain(passphrase, serverDump, StringComparison.Ordinal);
        Assert.DoesNotContain(authToken, serverDump, StringComparison.Ordinal);

        // Device B starts fresh with the same KDF salt provisioned in its secret store.
        var saltB64 = await secretsA.GetAsync(DesktopCloudSyncService.SecretKdfSalt);
        Assert.False(string.IsNullOrWhiteSpace(saltB64));
        Assert.DoesNotContain(saltB64!, string.Join('\n', settingsA.Values), StringComparison.Ordinal);

        await using var storeB = new LocalDbStore(":memory:");
        await storeB.SetSettingAsync(DesktopCloudSyncService.KeyServerUrl, serverUrl);
        var secretsB = new InMemorySecretStore();
        await secretsB.SetAsync(DesktopCloudSyncService.SecretKdfSalt, saltB64!);

        var stateB = new WorkspaceStateService(localStore: storeB);
        var syncB = new DesktopCloudSyncService(storeB, secretsB, stateB, KdfParams.FastForTests);
        using var httpB = new HttpClient(server) { BaseAddress = new Uri(serverUrl) };
        var statusB = await syncB.SyncNowAsync(passphrase, authToken, userId, httpB);

        Assert.True(statusB.Ok, statusB.Message);
        Assert.True(statusB.Configured);
        Assert.Equal("Device A Cloud Spec", stateB.ActiveSpec.Metadata.Name);
        Assert.Equal("Device A Cloud Spec", statusB.ActiveSpecName);
        Assert.True(stateB.History.Count >= 2);

        var settingsB = await storeB.GetAllSettingsAsync();
        AssertNoSecretsInSettings(settingsB, passphrase, authToken, userId);

        var queriedStatusB = await syncB.GetStatusAsync();
        Assert.True(queriedStatusB.Configured);
        Assert.Equal("Device A Cloud Spec", queriedStatusB.ActiveSpecName);
        Assert.Equal(statusB.SpecRevisionCount, queriedStatusB.SpecRevisionCount);

        // Unconfigured Device C fails cleanly without crashing.
        await using var storeC = new LocalDbStore(":memory:");
        var stateC = new WorkspaceStateService(localStore: storeC);
        var syncC = new DesktopCloudSyncService(storeC, new InMemorySecretStore(), stateC, KdfParams.FastForTests);
        var statusC = await syncC.SyncNowAsync();
        Assert.False(statusC.Configured);
        Assert.False(statusC.Ok);
        Assert.False(string.IsNullOrWhiteSpace(statusC.Message));
    }

    private static void AssertNoSecretsInSettings(
        IReadOnlyDictionary<string, string> settings,
        string passphrase,
        string authToken,
        string userId)
    {
        foreach (var (key, value) in settings)
        {
            Assert.DoesNotContain("passphrase", key, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("auth_token", key, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("kdf_salt", key, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(passphrase, value, StringComparison.Ordinal);
            Assert.DoesNotContain(authToken, value, StringComparison.Ordinal);
            Assert.DoesNotContain(userId, value, StringComparison.Ordinal);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore temp cleanup races.
        }
    }

    private sealed class MockCloudSyncServer : HttpMessageHandler
    {
        private readonly object _gate = new();
        private long _latestSeq;
        private short _keyVersion = 1;
        private string _kdfSaltB64 = string.Empty;
        private object? _snapshot;
        private readonly List<(long Seq, object Dto)> _deltas = [];

        public string? LastAuthorizationHeader { get; private set; }

        public string DumpRawPayloads()
        {
            lock (_gate)
            {
                return JsonSerializer.Serialize(new { snapshot = _snapshot, deltas = _deltas.Select(d => d.Dto).ToArray() });
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastAuthorizationHeader = request.Headers.Authorization?.ToString();

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/v1/sync")
            {
                var query = request.RequestUri.Query;
                var sinceSeq = ParseQueryLong(query, "since_seq");
                var includeSnapshot = query.Contains("include_snapshot=true", StringComparison.OrdinalIgnoreCase);

                lock (_gate)
                {
                    var deltas = _deltas
                        .Where(d => d.Seq > sinceSeq)
                        .OrderBy(d => d.Seq)
                        .Select(d => d.Dto)
                        .ToArray();

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new
                        {
                            latest_seq = _latestSeq,
                            key_version = _keyVersion,
                            kdf_salt_b64 = _kdfSaltB64,
                            snapshot = includeSnapshot ? _snapshot : null,
                            deltas
                        })
                    };
                }
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/v1/sync")
            {
                var raw = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                var kind = root.GetProperty("kind").GetString()!;
                var baseSeq = root.GetProperty("base_seq").GetInt64();
                var schemaVersion = root.GetProperty("schema_version").GetInt16();
                var keyVersion = root.GetProperty("key_version").GetInt16();
                var saltB64 = root.GetProperty("kdf_salt_b64").GetString()!;
                var alg = root.GetProperty("alg").GetString()!;
                var nonceB64 = root.GetProperty("nonce_b64").GetString()!;
                var ciphertextB64 = root.GetProperty("ciphertext_b64").GetString()!;
                var deviceId = root.GetProperty("device_id").GetString()!;
                var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                lock (_gate)
                {
                    if (baseSeq != _latestSeq)
                    {
                        var missed = _deltas.Where(d => d.Seq > baseSeq).OrderBy(d => d.Seq).Select(d => d.Dto).ToArray();
                        return new HttpResponseMessage(HttpStatusCode.Conflict)
                        {
                            Content = JsonContent.Create(new
                            {
                                error = new { code = "sync_conflict", message = "behind" },
                                latest_seq = _latestSeq,
                                key_version = _keyVersion,
                                kdf_salt_b64 = _kdfSaltB64,
                                snapshot = _snapshot,
                                deltas = missed
                            })
                        };
                    }

                    _latestSeq++;
                    _keyVersion = keyVersion;
                    _kdfSaltB64 = saltB64;

                    if (string.Equals(kind, "snapshot", StringComparison.OrdinalIgnoreCase))
                    {
                        _snapshot = new
                        {
                            seq = _latestSeq,
                            schema_version = schemaVersion,
                            key_version = keyVersion,
                            alg,
                            nonce_b64 = nonceB64,
                            ciphertext_b64 = ciphertextB64,
                            updated_at = nowMs
                        };
                    }
                    else
                    {
                        _deltas.Add((_latestSeq, new
                        {
                            seq = _latestSeq,
                            device_id = deviceId,
                            schema_version = schemaVersion,
                            key_version = keyVersion,
                            alg,
                            nonce_b64 = nonceB64,
                            ciphertext_b64 = ciphertextB64,
                            created_at = nowMs
                        }));
                    }

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new
                        {
                            new_seq = _latestSeq,
                            needs_compaction = false
                        })
                    };
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static long ParseQueryLong(string query, string key)
        {
            var trimmed = query.TrimStart('?');
            foreach (var part in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0)
                    continue;
                if (string.Equals(part[..eq], key, StringComparison.OrdinalIgnoreCase) &&
                    long.TryParse(part[(eq + 1)..], out var parsed))
                {
                    return parsed;
                }
            }
            return 0;
        }
    }
}
