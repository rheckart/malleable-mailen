using Mailien.Data;
using Mailien.Domain.Contracts;
using Mailien.Mcp;
using Mailien.Mcp.Transports;
using Mailien.Providers;
using Mailien.Scripting;
using Mailien.Specs;
using Mailien.UI.Services;

namespace Mailien.Desktop;

/// <summary>
/// Wires <c>--mcp</c> stdio mode to the real <see cref="MailienMcpServer"/> and <see cref="StdioMcpTransport"/>.
/// Strictly writes zero diagnostic or startup output to stdout; audit metadata goes to stderr only.
/// </summary>
public sealed class LocalCoreMcpStdioRunner : IMcpStdioRunner
{
    private readonly LocalDbStore _store;
    private readonly IQueryEngine _queryEngine;
    private readonly ISyncEngine _syncEngine;
    private readonly IScamShieldEngine _scamShield;
    private readonly StarterPackCatalog _catalog;
    private readonly DesktopLaunchOptions _options;

    public LocalCoreMcpStdioRunner(
        LocalDbStore store,
        IQueryEngine queryEngine,
        ISyncEngine syncEngine,
        IScamShieldEngine scamShield,
        StarterPackCatalog catalog,
        DesktopLaunchOptions options)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _queryEngine = queryEngine ?? throw new ArgumentNullException(nameof(queryEngine));
        _syncEngine = syncEngine ?? throw new ArgumentNullException(nameof(syncEngine));
        _scamShield = scamShield ?? throw new ArgumentNullException(nameof(scamShield));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public async Task<int> RunAsync(TextReader input, TextWriter output, CancellationToken ct = default)
    {
        try
        {
            await _store.InitializeAsync(ct).ConfigureAwait(false);
            if (_options.Demo)
            {
                var accounts = await _store.GetAccountsAsync(ct).ConfigureAwait(false);
                if (accounts.Count == 0)
                    await DemoSeedProvider.SeedAsync(_store, ct: ct).ConfigureAwait(false);
            }

            var allowSend = string.Equals(await _store.GetSettingAsync("mcp_allow_send", ct).ConfigureAwait(false), "1", StringComparison.Ordinal);
            var allowPermanentDelete = string.Equals(await _store.GetSettingAsync("mcp_allow_permanent_delete", ct).ConfigureAwait(false), "1", StringComparison.Ordinal);

            var server = new MailienMcpServer(new MailienMcpOptions
            {
                LocalStore = _store,
                QueryEngine = _queryEngine,
                SyncEngine = _syncEngine,
                ScamShield = _scamShield,
                DemoMode = _options.Demo,
                Policy = new McpPolicy(
                    Enabled: true,
                    AllowSend: allowSend,
                    AllowPermanentDelete: allowPermanentDelete),
                ActiveWorkspaceSpecAsyncProvider = async token =>
                {
                    var rev = await _store.GetActiveSpecRevisionAsync(token).ConfigureAwait(false);
                    var yaml = rev?.SpecYaml ?? _catalog.DefaultPack.SpecYaml;
                    return WorkspaceSpecCodec.DeserializeYaml(yaml);
                },
                SimulationEmailsProvider = () =>
                    LocalCoreUiDataAdapter.BuildSimulationSampleAsync(_store, ct).GetAwaiter().GetResult(),
                AuditCallback = entry =>
                {
                    // Metadata-only audit output strictly on stderr (never pollute stdout JSON-RPC).
                    Console.Error.WriteLine($"[mcp-audit] tool={entry.ToolName} ok={entry.Ok} ts={entry.ExecutedAt:O}");
                }
            });

            var transport = new StdioMcpTransport(server);
            await transport.RunAsync(input, output, ct).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[mcp-error] {ex.Message}");
            return 1;
        }
    }
}
