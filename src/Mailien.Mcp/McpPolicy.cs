using Mailien.AI;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Mailien.Scripting;
using Mailien.Specs;
using Microsoft.Extensions.AI;

namespace Mailien.Mcp;

/// <summary>
/// Security policy governing Mailien MCP tool execution.
/// Sending and permanent deletion default to false for least-privilege safety.
/// </summary>
public sealed record McpPolicy(
    bool Enabled = true,
    bool AllowSend = false,
    bool AllowPermanentDelete = false);

/// <summary>
/// Dependencies and runtime configuration for <see cref="MailienMcpServer"/>.
/// </summary>
public sealed record MailienMcpOptions
{
    public required ILocalStore LocalStore { get; init; }
    public IQueryEngine? QueryEngine { get; init; }
    public ISyncEngine? SyncEngine { get; init; }
    public IMailProvider? MailProvider { get; init; }
    public Func<string, IMailProvider?>? MailProviderResolver { get; init; }
    public ICalendarProvider? CalendarProvider { get; init; }
    public IContactsProvider? ContactsProvider { get; init; }
    public IScamShieldEngine? ScamShield { get; init; }
    public Func<WorkspaceSpec?>? ActiveWorkspaceSpecProvider { get; init; }
    public Func<CancellationToken, Task<WorkspaceSpec?>>? ActiveWorkspaceSpecAsyncProvider { get; init; }
    public Func<IReadOnlyList<SimulationEmail>>? SimulationEmailsProvider { get; init; }
    public WorkspaceSculptorService? SculptorService { get; init; }
    public IChatClient? ChatClient { get; init; }
    public IMailienScriptEngine? ScriptCompiler { get; init; }
    public InboxSimulator? Simulator { get; init; }
    public Action<McpAuditEntry>? AuditCallback { get; init; }
    public Guid AuditUserId { get; init; }
    public Guid? AuditTokenId { get; init; }
    public bool DemoMode { get; init; }
    public string ServerVersion { get; init; } = "1.0.0";
    public string? AttachmentCacheDirectory { get; init; }
    public McpPolicy Policy { get; init; } = new();
}
