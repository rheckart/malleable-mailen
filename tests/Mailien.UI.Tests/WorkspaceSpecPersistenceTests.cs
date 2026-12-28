using System.Net;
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
        string dbPath = Path.Combine(Path.GetTempPath(), $"mailien-spec-test-{Guid.NewGuid():N}.db");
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
            await using var restartedStore = new LocalDbStore(dbPath);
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
        string validName = state.ActiveSpec.Metadata.Name;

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
        int changes = 0;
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

        int before = changes;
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
        _ = withoutStore.AddMailienUiServices();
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
        _ = withStore.AddSingleton<ILocalStore>(store);
        _ = withStore.AddMailienUiServices();
        using (var sp = withStore.BuildServiceProvider())
        using (var scope = sp.CreateScope())
        {
            var ws = scope.ServiceProvider.GetRequiredService<WorkspaceStateService>();
            await ws.LoadPersistedRevisionsAsync();
            _ = Assert.Single(await store.ListSpecRevisionsAsync(limit: 10));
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
        _ = Assert.NotNull(statusA.LastSyncedAt);
        Assert.Equal("Device A Cloud Spec", statusA.ActiveSpecName);
        Assert.True(statusA.SpecRevisionCount >= 2);
        Assert.Equal($"Bearer {authToken}", server.LastAuthorizationHeader);

        // Secrets must ONLY live in ISecretStore, never SQLite settings.
        var settingsA = await storeA.GetAllSettingsAsync();
        AssertNoSecretsInSettings(settingsA, passphrase, authToken, userId);

        // Server must only see opaque encrypted payload (no plaintext spec name or secrets).
        string serverDump = server.DumpRawPayloads();
        Assert.NotEmpty(serverDump);
        Assert.DoesNotContain("Device A Cloud Spec", serverDump, StringComparison.Ordinal);
        Assert.DoesNotContain(passphrase, serverDump, StringComparison.Ordinal);
        Assert.DoesNotContain(authToken, serverDump, StringComparison.Ordinal);

        // Device B starts fresh with the same KDF salt provisioned in its secret store.
        string? saltB64 = await secretsA.GetAsync(DesktopCloudSyncService.SecretKdfSalt);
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

    [Fact]
    public async Task DesktopCloudSyncService_SyncsCustomPacksBackfillAndDeletionsBetweenDevices()
    {
        const string passphrase = "correct-horse-battery-staple-pack-sync";
        const string authToken = "jwt-bearer-pack-sync-token";
        const string userId = "22222222-3333-4444-5555-666666666666";
        const string serverUrl = "https://sync.test.local";

        string rootDir = Path.Combine(Path.GetTempPath(), $"mailien-pack-sync-{Guid.NewGuid():N}");
        string packsDirA = Path.Combine(rootDir, "device-a");
        string packsDirB = Path.Combine(rootDir, "device-b");
        _ = Directory.CreateDirectory(packsDirA);
        _ = Directory.CreateDirectory(packsDirB);

        try
        {
            const string tweetDeckYaml = """
                specVersion: 1
                metadata:
                  name: TweetDeck Labels
                  slug: tweetdeck-labels
                  description: Per-label swimlanes
                  version: 1.0.0
                  tags:
                    - custom
                    - tweetdeck
                perspectives:
                  - id: deck
                    title: Label Deck
                    layout:
                      component: KanbanBoard
                      props:
                        title: Label Deck
                        source: labels
                rules:
                  - id: keep-inbox
                    name: Keep inbox visible
                    on: message.received
                    script: |
                      false
                    then:
                      - type: mark_read
                """;
            // Simulate a pre-existing custom pack written to disk before SQLite sync backfill existed.
            await File.WriteAllTextAsync(Path.Combine(packsDirA, "tweetdeck-labels.mailien.yaml"), tweetDeckYaml);

            var server = new MockCloudSyncServer();
            await using var storeA = new LocalDbStore(":memory:");
            await storeA.SetSettingAsync(DesktopCloudSyncService.KeyServerUrl, serverUrl);
            var secretsA = new InMemorySecretStore();
            var catalogA = new StarterPackCatalog(packsDirA);
            var stateA = new WorkspaceStateService(catalogA, storeA);
            await stateA.LoadPersistedRevisionsAsync();

            // Save a second custom pack through the UI service and enable tweetdeck overlay.
            var (savedOk, savedErr, savedPack) = stateA.SaveCurrentWorkspaceAsPack(
                "Focus Inbox",
                slug: "focus-inbox",
                description: "Focused layout",
                includeOverlayRules: false,
                activateAfterSave: false);
            Assert.True(savedOk, savedErr);
            Assert.NotNull(savedPack);
            Assert.True(stateA.SetOverlayPackEnabled("tweetdeck-labels", true));
            await stateA.FlushPersistenceAsync();

            var syncA = new DesktopCloudSyncService(storeA, secretsA, stateA, KdfParams.FastForTests);
            using var httpA = new HttpClient(server) { BaseAddress = new Uri(serverUrl) };
            var statusA = await syncA.SyncNowAsync(passphrase, authToken, userId, httpA);
            Assert.True(statusA.Ok, statusA.Message);

            // Device B starts with an empty packs directory and NO pre-shared KDF salt; it adopts salt from the server.
            await using var storeB = new LocalDbStore(":memory:");
            await storeB.SetSettingAsync(DesktopCloudSyncService.KeyServerUrl, serverUrl);
            var secretsB = new InMemorySecretStore();
            var catalogB = new StarterPackCatalog(packsDirB);
            var stateB = new WorkspaceStateService(catalogB, storeB);
            var syncB = new DesktopCloudSyncService(storeB, secretsB, stateB, KdfParams.FastForTests);
            using var httpB = new HttpClient(server) { BaseAddress = new Uri(serverUrl) };
            var statusB = await syncB.SyncNowAsync(passphrase, authToken, userId, httpB);
            Assert.True(statusB.Ok, statusB.Message);

            Assert.True(catalogB.TryGet("tweetdeck-labels", out var syncedDeck));
            Assert.NotNull(syncedDeck);
            Assert.True(syncedDeck!.IsCustom);
            Assert.True(File.Exists(Path.Combine(packsDirB, "tweetdeck-labels.mailien.yaml")));
            Assert.True(stateB.IsOverlayPackEnabled("tweetdeck-labels"));

            Assert.True(catalogB.TryGet("focus-inbox", out var syncedFocus));
            Assert.NotNull(syncedFocus);
            Assert.True(syncedFocus!.IsCustom);
            Assert.True(File.Exists(Path.Combine(packsDirB, "focus-inbox.mailien.yaml")));

            // Device A deletes tweetdeck-labels; tombstone removes it from Device B on next sync.
            Assert.True(stateA.DeleteCustomPack("tweetdeck-labels"));
            await stateA.FlushPersistenceAsync();
            var statusA2 = await syncA.SyncNowAsync(passphrase, authToken, userId, httpA);
            Assert.True(statusA2.Ok, statusA2.Message);

            var statusB2 = await syncB.SyncNowAsync(passphrase, authToken, userId, httpB);
            Assert.True(statusB2.Ok, statusB2.Message);
            Assert.False(catalogB.TryGet("tweetdeck-labels", out _));
            Assert.False(File.Exists(Path.Combine(packsDirB, "tweetdeck-labels.mailien.yaml")));
            Assert.False(stateB.IsOverlayPackEnabled("tweetdeck-labels"));
            Assert.True(catalogB.TryGet("focus-inbox", out _));
        }
        finally
        {
            if (Directory.Exists(rootDir))
                Directory.Delete(rootDir, recursive: true);
        }
    }

    [Fact]
    public async Task DesktopCloudSyncService_OtpSignIn_AutoRefresh_NoOpSkip_AndVaultReset()
    {
        const string email = "maya@example.com";
        const string passphrase = "otp-vault-passphrase-test";
        const string serverUrl = "https://sync.test.local";

        var server = new MockCloudSyncServer { RequireValidAccessToken = true };

        await using var store = new LocalDbStore(":memory:");
        await store.SetSettingAsync(DesktopCloudSyncService.KeyServerUrl, serverUrl);
        var secrets = new InMemorySecretStore();
        var state = new WorkspaceStateService(localStore: store);
        await state.LoadPersistedRevisionsAsync();

        var sync = new DesktopCloudSyncService(store, secrets, state, KdfParams.FastForTests);
        using var http = new HttpClient(server) { BaseAddress = new Uri(serverUrl) };

        // 1. OTP sign-in stores canonical user UUID and refresh token in ISecretStore only.
        var startRes = await sync.StartSignInAsync(email, serverUrl, http);
        Assert.True(startRes.Ok, startRes.Message);
        Assert.False(string.IsNullOrWhiteSpace(startRes.ChallengeId));

        var verifyStatus = await sync.VerifySignInAsync(startRes.ChallengeId!, server.LastOtpCode!, passphrase, serverUrl, http);
        Assert.True(verifyStatus.Ok, verifyStatus.Message);
        Assert.True(verifyStatus.SignedIn);
        Assert.True(verifyStatus.Configured);
        Assert.True(verifyStatus.HasPassphrase);
        Assert.Equal(email, verifyStatus.AccountEmail);
        Assert.Equal(1, verifyStatus.LastSeq);
        Assert.Equal(1, server.SyncPostCount);

        string? storedUserId = await secrets.GetAsync(DesktopCloudSyncService.SecretUserId);
        string? storedRefresh = await secrets.GetAsync(DesktopCloudSyncService.SecretRefreshToken);
        Assert.Equal(server.IssuedUserId, storedUserId);
        Assert.False(string.IsNullOrWhiteSpace(storedRefresh));
        AssertNoSecretsInSettings(await store.GetAllSettingsAsync(), passphrase, storedRefresh!, storedUserId!);

        // 2. Unchanged second sync skips redundant POST /v1/sync.
        var noopStatus = await sync.SyncNowAsync(httpClientOverride: http);
        Assert.True(noopStatus.Ok, noopStatus.Message);
        Assert.Equal(1, server.SyncPostCount);

        // 3. Expired access token triggers automatic 401 refresh with rotated refresh token.
        server.ExpireCurrentAccessToken();
        var custom = WorkspaceSpecCodec.DeserializeYaml(state.ActiveSpecYaml);
        custom.Metadata.Name = "Refreshed Spec";
        Assert.True(state.ApplySpec(custom, "Edit after token expiry").IsValid);
        await state.FlushPersistenceAsync();

        var refreshedStatus = await sync.SyncNowAsync(httpClientOverride: http);
        Assert.True(refreshedStatus.Ok, refreshedStatus.Message);
        Assert.Equal(1, server.RefreshCount);
        Assert.Equal(2, server.SyncPostCount);
        string? rotatedRefresh = await secrets.GetAsync(DesktopCloudSyncService.SecretRefreshToken);
        Assert.NotEqual(storedRefresh, rotatedRefresh);

        // 4. ResetVault deletes server vault and allows a fresh passphrase.
        var resetStatus = await sync.ResetVaultAsync(http);
        Assert.True(resetStatus.Ok, resetStatus.Message);
        Assert.Equal(0, resetStatus.LastSeq);
        Assert.Equal(1, server.SyncDeleteCount);
        Assert.Null(await secrets.GetAsync(DesktopCloudSyncService.SecretKdfSalt));

        var newPassStatus = await sync.SyncNowAsync(passphrase: "brand-new-passphrase", httpClientOverride: http);
        Assert.True(newPassStatus.Ok, newPassStatus.Message);
        Assert.True(newPassStatus.LastSeq >= 1);
    }

    static void AssertNoSecretsInSettings(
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

    static void TryDeleteFile(string path)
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

    sealed class MockCloudSyncServer : HttpMessageHandler
    {
        readonly Lock gate = new();
        long latestSeq;
        short keyVersion = 1;
        string kdfSaltB64 = string.Empty;
        object? snapshot;
        readonly List<(long Seq, object Dto)> deltas = [];
        int tokenCounter;
        string? activeAccessToken;
        string? activeRefreshToken;

        public bool RequireValidAccessToken { get; init; }
        public string IssuedUserId { get; } = "99999999-8888-7777-6666-555555555555";
        public string? LastOtpCode { get; private set; }
        public string? LastAuthorizationHeader { get; private set; }
        public int SyncPostCount { get; private set; }
        public int RefreshCount { get; private set; }
        public int SyncDeleteCount { get; private set; }

        public void ExpireCurrentAccessToken()
        {
            lock (gate)
                activeAccessToken = "expired-token";
        }

        public string DumpRawPayloads()
        {
            lock (gate)
            {
                return JsonSerializer.Serialize(new { snapshot, deltas = deltas.Select(d => d.Dto).ToArray() });
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastAuthorizationHeader = request.Headers.Authorization?.ToString();
            string path = request.RequestUri!.AbsolutePath;

            if (request.Method == HttpMethod.Post && path == "/v1/auth/start")
            {
                lock (gate)
                {
                    LastOtpCode = "123456";
                    return new HttpResponseMessage(HttpStatusCode.Accepted)
                    {
                        Content = JsonContent.Create(new { challenge_id = "chal-1", expires_in_sec = 600 })
                    };
                }
            }

            if (request.Method == HttpMethod.Post && path == "/v1/auth/verify")
            {
                string raw = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(raw);
                string code = doc.RootElement.GetProperty("code").GetString()!;
                lock (gate)
                {
                    if (!string.Equals(code, LastOtpCode, StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.Unauthorized);

                    tokenCounter++;
                    activeAccessToken = $"acc-{tokenCounter}";
                    activeRefreshToken = $"mlr_ref_{tokenCounter}";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new
                        {
                            access_token = activeAccessToken,
                            expires_in_sec = 900,
                            refresh_token = activeRefreshToken,
                            user = new { id = IssuedUserId, email = "maya@example.com", plan = "pro", status = "active" }
                        })
                    };
                }
            }

            if (request.Method == HttpMethod.Post && path == "/v1/auth/refresh")
            {
                string raw = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(raw);
                string refTok = doc.RootElement.GetProperty("refresh_token").GetString()!;
                lock (gate)
                {
                    if (!string.Equals(refTok, activeRefreshToken, StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.Unauthorized);

                    RefreshCount++;
                    tokenCounter++;
                    activeAccessToken = $"acc-{tokenCounter}";
                    activeRefreshToken = $"mlr_ref_{tokenCounter}";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new
                        {
                            access_token = activeAccessToken,
                            expires_in_sec = 900,
                            refresh_token = activeRefreshToken,
                            user = new { id = IssuedUserId, email = "maya@example.com", plan = "pro", status = "active" }
                        })
                    };
                }
            }

            if (request.Method == HttpMethod.Post && path == "/v1/auth/logout")
                return new HttpResponseMessage(HttpStatusCode.NoContent);

            if (RequireValidAccessToken && path == "/v1/sync")
            {
                lock (gate)
                {
                    if (request.Headers.Authorization?.Parameter != activeAccessToken || activeAccessToken == "expired-token")
                    {
                        return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                        {
                            Content = JsonContent.Create(new { error = new { code = "unauthorized", message = "Invalid or expired access token." } })
                        };
                    }
                }
            }

            if (request.Method == HttpMethod.Delete && path == "/v1/sync")
            {
                lock (gate)
                {
                    SyncDeleteCount++;
                    latestSeq = 0;
                    kdfSaltB64 = string.Empty;
                    snapshot = null;
                    deltas.Clear();
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }
            }

            if (request.Method == HttpMethod.Get && path == "/v1/sync")
            {
                string query = request.RequestUri.Query;
                long sinceSeq = ParseQueryLong(query, "since_seq");
                bool includeSnapshot = query.Contains("include_snapshot=true", StringComparison.OrdinalIgnoreCase);

                lock (gate)
                {
                    object[] deltas = [.. this.deltas
                        .Where(d => d.Seq > sinceSeq)
                        .OrderBy(d => d.Seq)
                        .Select(d => d.Dto)];

                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new
                        {
                            latest_seq = latestSeq,
                            key_version = this.keyVersion,
                            kdf_salt_b64 = kdfSaltB64,
                            snapshot = includeSnapshot ? snapshot : null,
                            deltas
                        })
                    };
                }
            }

            if (request.Method == HttpMethod.Post && path == "/v1/sync")
            {
                string raw = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                string kind = root.GetProperty("kind").GetString()!;
                long baseSeq = root.GetProperty("base_seq").GetInt64();
                short schemaVersion = root.GetProperty("schema_version").GetInt16();
                short keyVersion = root.GetProperty("key_version").GetInt16();
                string saltB64 = root.GetProperty("kdf_salt_b64").GetString()!;
                string alg = root.GetProperty("alg").GetString()!;
                string nonceB64 = root.GetProperty("nonce_b64").GetString()!;
                string ciphertextB64 = root.GetProperty("ciphertext_b64").GetString()!;
                string deviceId = root.GetProperty("device_id").GetString()!;
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                lock (gate)
                {
                    if (baseSeq != latestSeq)
                    {
                        object[] missed = [.. this.deltas.Where(d => d.Seq > baseSeq).OrderBy(d => d.Seq).Select(d => d.Dto)];
                        return new HttpResponseMessage(HttpStatusCode.Conflict)
                        {
                            Content = JsonContent.Create(new
                            {
                                error = new { code = "sync_conflict", message = "behind" },
                                latest_seq = latestSeq,
                                key_version = this.keyVersion,
                                kdf_salt_b64 = kdfSaltB64,
                                snapshot,
                                deltas = missed
                            })
                        };
                    }

                    SyncPostCount++;
                    latestSeq++;
                    this.keyVersion = keyVersion;
                    kdfSaltB64 = saltB64;

                    if (string.Equals(kind, "snapshot", StringComparison.OrdinalIgnoreCase))
                    {
                        snapshot = new
                        {
                            seq = latestSeq,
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
                        this.deltas.Add((latestSeq, new
                        {
                            seq = latestSeq,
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
                            new_seq = latestSeq,
                            needs_compaction = false
                        })
                    };
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        static long ParseQueryLong(string query, string key)
        {
            string trimmed = query.TrimStart('?');
            foreach (string part in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0)
                    continue;
                if (string.Equals(part[..eq], key, StringComparison.OrdinalIgnoreCase) &&
                    long.TryParse(part[(eq + 1)..], out long parsed))
                {
                    return parsed;
                }
            }
            return 0;
        }
    }
}
