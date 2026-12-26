using Mailien.Data;
using Mailien.Domain.Contracts;
using Mailien.Mcp;
using Mailien.Mcp.Transports;
using Mailien.Providers;
using Mailien.Specs;
using Mailien.UI.Services;

namespace Mailien.Desktop;

/// <summary>
/// Wires <c>--mcp</c> stdio mode to the real <see cref="MailienMcpServer"/> and <see cref="StdioMcpTransport"/>.
/// Strictly writes zero diagnostic or startup output to stdout; audit metadata goes to stderr only.
/// </summary>
public sealed class LocalCoreMcpStdioRunner(
    LocalDbStore store,
    IQueryEngine queryEngine,
    ISyncEngine syncEngine,
    IScamShieldEngine scamShield,
    StarterPackCatalog catalog,
    DesktopLaunchOptions options) : IMcpStdioRunner
{
    readonly LocalDbStore store = store ?? throw new ArgumentNullException(nameof(store));
    readonly IQueryEngine queryEngine = queryEngine ?? throw new ArgumentNullException(nameof(queryEngine));
    readonly ISyncEngine syncEngine = syncEngine ?? throw new ArgumentNullException(nameof(syncEngine));
    readonly IScamShieldEngine scamShield = scamShield ?? throw new ArgumentNullException(nameof(scamShield));
    readonly StarterPackCatalog catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    readonly DesktopLaunchOptions options = options ?? throw new ArgumentNullException(nameof(options));

    public async Task<int> RunAsync(TextReader input, TextWriter output, CancellationToken ct = default)
    {
        try
        {
            await this.store.InitializeAsync(ct).ConfigureAwait(false);
            if (this.options.Demo)
            {
                var accounts = await this.store.GetAccountsAsync(ct).ConfigureAwait(false);
                if (accounts.Count == 0)
                    _ = await DemoSeedProvider.SeedAsync(this.store, ct: ct).ConfigureAwait(false);
            }

            bool allowSend = string.Equals(await this.store.GetSettingAsync("mcp_allow_send", ct).ConfigureAwait(false), "1", StringComparison.Ordinal);
            bool allowPermanentDelete = string.Equals(await this.store.GetSettingAsync("mcp_allow_permanent_delete", ct).ConfigureAwait(false), "1", StringComparison.Ordinal);

            var server = new MailienMcpServer(new MailienMcpOptions
            {
                LocalStore = this.store,
                QueryEngine = this.queryEngine,
                SyncEngine = this.syncEngine,
                ScamShield = this.scamShield,
                DemoMode = this.options.Demo,
                Policy = new McpPolicy(
                    Enabled: true,
                    AllowSend: allowSend,
                    AllowPermanentDelete: allowPermanentDelete),
                ActiveWorkspaceSpecAsyncProvider = async token =>
                {
                    var rev = await this.store.GetActiveSpecRevisionAsync(token).ConfigureAwait(false);
                    string yaml = rev?.SpecYaml ?? this.catalog.DefaultPack.SpecYaml;
                    return WorkspaceSpecCodec.DeserializeYaml(yaml);
                },
                SimulationEmailsProvider = () =>
                    LocalCoreUiDataAdapter.BuildSimulationSampleAsync(this.store, ct).GetAwaiter().GetResult(),
                AuditCallback = entry =>
                    // Metadata-only audit output strictly on stderr (never pollute stdout JSON-RPC).
                    Console.Error.WriteLine($"[mcp-audit] tool={entry.ToolName} ok={entry.Ok} ts={entry.ExecutedAt:O}")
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
