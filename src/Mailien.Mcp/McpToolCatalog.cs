using System.Text.Json.Nodes;
using static Mailien.Mcp.JsonRpcHelpers;

namespace Mailien.Mcp;

internal static class McpToolCatalog
{
    public static readonly IReadOnlySet<string> CoreAndSculptingToolNames = new HashSet<string>(StringComparer.Ordinal)
    {
        // 31 core Mailien tools matching /home/rob/Work/mailien/src/mcp_server.h
        "list_accounts",
        "list_mailboxes",
        "list_threads",
        "search_emails",
        "get_thread",
        "get_message",
        "download_attachment",
        "update_thread",
        "delete_thread",
        "sync_mail",
        "send_email",
        "reply_to_message",
        "forward_message",
        "list_drafts",
        "save_draft",
        "delete_draft",
        "send_draft",
        "list_calendars",
        "list_calendar_events",
        "save_calendar_event",
        "delete_calendar_event",
        "rsvp_invite",
        "list_address_books",
        "search_contacts",
        "save_contact",
        "delete_contact",
        "check_email_scam",
        "list_scam_alerts",
        "block_scam_sender",
        "unblock_scam_sender",
        "list_blocked_senders",

        // 4 malleable spec sculpting tools
        "list_components",
        "validate_workspace_spec",
        "simulate_workspace_spec",
        "propose_workspace_change"
    };

    public static readonly IReadOnlySet<string> BuiltInPromptNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "triage_inbox",
        "draft_reply",
        "daily_briefing"
    };

    public static JsonArray BuildBuiltInTools()
    {
        var tools = new JsonArray();

        // 1. Accounts & Mailboxes
        tools.Add(MakeToolDef(
            "list_accounts",
            "List all configured Mailien email accounts, their sync status, and sending identities/aliases.",
            new JsonObject(), [], readOnly: true, destructive: false, idempotent: true, openWorld: false));

        tools.Add(MakeToolDef(
            "list_mailboxes",
            "List all mailboxes, system folders, and custom labels across accounts with total/unread counts and unified unread summary.",
            new JsonObject { ["account_id"] = PropStr("Optional account ID to filter mailboxes.") },
            [], readOnly: true, destructive: false, idempotent: true, openWorld: false));

        tools.Add(MakeToolDef(
            "sync_mail",
            "Trigger a live sync from connected email servers (and optionally calendars and contacts).",
            new JsonObject
            {
                ["account_id"] = PropStr("Optional account ID to sync. Omit to sync all accounts."),
                ["mailbox"] = PropStr("Optional mailbox/label name or ID."),
                ["include_calendar"] = PropBool("Also sync calendars (default false)."),
                ["include_contacts"] = PropBool("Also sync contacts (default false)."),
                ["wait"] = PropBool("Wait for mail sync to finish before returning (default true)."),
                ["timeout_seconds"] = PropInt("Max seconds to wait for sync (default 25, max 60).")
            },
            [], readOnly: false, destructive: false, idempotent: true, openWorld: true));

        // 2. Reading & Searching Email
        tools.Add(MakeToolDef(
            "list_threads",
            "List email conversation threads from a folder, label, or unified view with optional unread/starred filter and search query.",
            new JsonObject
            {
                ["scope"] = PropStr("Scope to list: 'unified:inbox' (default), 'inbox', 'starred', 'sent', 'drafts', 'trash', 'archive', 'all', 'account:<id>', or 'mailbox:<id>'."),
                ["account_id"] = PropStr("Optional account ID filter."),
                ["label"] = PropStr("Optional label or mailbox name."),
                ["filter"] = PropStr("Optional thread filter.", "all", "unread", "starred"),
                ["query"] = PropStr("Optional Mailien search query."),
                ["limit"] = PropInt("Maximum threads to return (default 25, max 200)."),
                ["offset"] = PropInt("Pagination offset (default 0).")
            },
            [], readOnly: true, destructive: false, idempotent: true, openWorld: false));

        tools.Add(MakeToolDef(
            "search_emails",
            "Search emails across accounts using full-text search and structured filters (sender, recipient, subject, label, date range, attachments, unread/starred).",
            new JsonObject
            {
                ["query"] = PropStr("Full-text query matching subject, sender, recipients, and body."),
                ["account_id"] = PropStr("Optional account ID to search within."),
                ["from"] = PropStr("Filter by sender name or email substring."),
                ["to"] = PropStr("Filter by recipient name or email substring."),
                ["subject"] = PropStr("Filter by subject substring."),
                ["label"] = PropStr("Filter by label/folder name."),
                ["has_attachments"] = PropBool("If true, only return threads with attachments."),
                ["unread_only"] = PropBool("If true, only return unread threads."),
                ["starred_only"] = PropBool("If true, only return starred threads."),
                ["include_trash_spam"] = PropBool("Include Trash and Junk/Spam threads (default false)."),
                ["after_date"] = PropStr("Only threads with messages on or after ISO date/datetime."),
                ["before_date"] = PropStr("Only threads with messages on or before ISO date/datetime."),
                ["limit"] = PropInt("Maximum results (default 25, max 200)."),
                ["offset"] = PropInt("Pagination offset (default 0).")
            },
            [], readOnly: true, destructive: false, idempotent: true, openWorld: false));

        tools.Add(MakeToolDef(
            "get_thread",
            "Read a full email conversation thread and all of its messages in chronological order.",
            new JsonObject
            {
                ["thread_id"] = PropStr("Thread ID returned by list_threads or search_emails."),
                ["format"] = PropStr("Body format to return (default 'text').", "text", "html", "both"),
                ["max_body_chars"] = PropInt("Max characters per message body (default 50000; 0 for unlimited)."),
                ["mark_as_read"] = PropBool("Mark the thread as read after fetching (default false).")
            },
            ["thread_id"], readOnly: true, destructive: false, idempotent: true, openWorld: false));

        tools.Add(MakeToolDef(
            "get_message",
            "Read a single email message by ID, including headers, body, labels, and attachments.",
            new JsonObject
            {
                ["message_id"] = PropStr("Message ID from get_thread or list_drafts."),
                ["format"] = PropStr("Body format to return (default 'text').", "text", "html", "both"),
                ["max_body_chars"] = PropInt("Max characters for message body (default 50000; 0 for unlimited).")
            },
            ["message_id"], readOnly: true, destructive: false, idempotent: true, openWorld: false));

        tools.Add(MakeToolDef(
            "download_attachment",
            "Download an email attachment to a local file path and optionally return text content for small text files.",
            new JsonObject
            {
                ["attachment_id"] = PropStr("Attachment ID from get_thread or get_message."),
                ["message_id"] = PropStr("Optional message ID containing the attachment."),
                ["dest_path"] = PropStr("Optional destination file path. Defaults to Mailien's attachment cache directory."),
                ["include_text"] = PropBool("If true and UTF-8 text <= 256 KB, include text_content in the result (default false).")
            },
            ["attachment_id"], readOnly: true, destructive: false, idempotent: true, openWorld: true));

        // 3. Organizing & Deleting Email
        tools.Add(MakeToolDef(
            "update_thread",
            "Apply an organization action to one or more threads: archive, trash, untrash, spam, purge, mark_read, mark_unread, star, unstar, add_label, or remove_label.",
            new JsonObject
            {
                ["action"] = PropStr("Action to perform.",
                    "archive", "trash", "untrash", "purge", "spam",
                    "mark_read", "mark_unread", "star", "unstar",
                    "add_label", "remove_label"),
                ["thread_id"] = PropStr("Single thread ID to modify."),
                ["thread_ids"] = PropStrArray("Array of thread IDs for batch operations."),
                ["label"] = PropStr("Label/mailbox name (required for add_label and remove_label).")
            },
            ["action"], readOnly: false, destructive: true, idempotent: false, openWorld: true));

        tools.Add(MakeToolDef(
            "delete_thread",
            "Move one or more threads to Trash (default), or permanently delete (purge) them when permanent=true and confirm_permanent=true.",
            new JsonObject
            {
                ["thread_id"] = PropStr("Single thread ID to delete."),
                ["thread_ids"] = PropStrArray("Array of thread IDs to delete."),
                ["permanent"] = PropBool("If true, permanently purge instead of moving to Trash (default false)."),
                ["confirm_permanent"] = PropBool("Must be true when permanent=true to confirm irreversible deletion.")
            },
            [], readOnly: false, destructive: true, idempotent: false, openWorld: true));

        // 4. Composing, Replying, Forwarding & Drafts
        tools.Add(MakeToolDef(
            "send_email",
            "Compose and immediately send a new email from a configured account/identity. Requires AllowSend policy.",
            new JsonObject
            {
                ["to"] = PropRecipients("Primary recipient(s)."),
                ["cc"] = PropRecipients("Optional CC recipient(s)."),
                ["bcc"] = PropRecipients("Optional BCC recipient(s)."),
                ["subject"] = PropStr("Email subject line."),
                ["body_text"] = PropStr("Plain-text email body."),
                ["body_html"] = PropStr("Optional HTML email body."),
                ["account_id"] = PropStr("Optional account ID to send from."),
                ["identity_id"] = PropStr("Optional identity/alias ID to send from."),
                ["from_email"] = PropStr("Optional sender email matching a configured identity."),
                ["include_signature"] = PropBool("Append identity signature (default false).")
            },
            ["subject"], readOnly: false, destructive: false, idempotent: false, openWorld: true));

        tools.Add(MakeToolDef(
            "reply_to_message",
            "Reply or Reply All to a specific message or thread. Sending immediately requires AllowSend policy; set as_draft=true to save a draft.",
            new JsonObject
            {
                ["message_id"] = PropStr("Message ID to reply to (provide message_id or thread_id)."),
                ["thread_id"] = PropStr("Thread ID to reply to."),
                ["body_text"] = PropStr("Plain-text reply body."),
                ["body_html"] = PropStr("Optional HTML reply body."),
                ["reply_all"] = PropBool("Reply to all recipients in To and Cc (default false)."),
                ["to"] = PropRecipients("Optional override for To recipients."),
                ["cc"] = PropRecipients("Optional CC recipients."),
                ["bcc"] = PropRecipients("Optional BCC recipients."),
                ["subject"] = PropStr("Optional subject override."),
                ["identity_id"] = PropStr("Optional identity ID to send from."),
                ["from_email"] = PropStr("Optional sender email matching a configured identity."),
                ["quote_original"] = PropBool("Include quoted original message below reply (default true)."),
                ["as_draft"] = PropBool("Save as a draft instead of sending immediately (default false).")
            },
            [], readOnly: false, destructive: false, idempotent: false, openWorld: true));

        tools.Add(MakeToolDef(
            "forward_message",
            "Forward a message or thread to one or more recipients. Sending immediately requires AllowSend policy; set as_draft=true to save a draft.",
            new JsonObject
            {
                ["message_id"] = PropStr("Message ID to forward (provide message_id or thread_id)."),
                ["thread_id"] = PropStr("Thread ID to forward."),
                ["to"] = PropRecipients("Recipient(s) to forward to."),
                ["cc"] = PropRecipients("Optional CC recipients."),
                ["bcc"] = PropRecipients("Optional BCC recipients."),
                ["body_text"] = PropStr("Optional plain-text introductory note."),
                ["body_html"] = PropStr("Optional HTML introductory note."),
                ["subject"] = PropStr("Optional subject override."),
                ["identity_id"] = PropStr("Optional identity ID."),
                ["from_email"] = PropStr("Optional sender email."),
                ["as_draft"] = PropBool("Save as a draft instead of sending immediately (default false).")
            },
            [], readOnly: false, destructive: false, idempotent: false, openWorld: true));

        tools.Add(MakeToolDef(
            "list_drafts",
            "List all saved drafts, optionally filtered by account_id.",
            new JsonObject { ["account_id"] = PropStr("Optional account ID filter.") },
            [], readOnly: true, destructive: false, idempotent: true, openWorld: false));

        tools.Add(MakeToolDef(
            "save_draft",
            "Create a new draft or update an existing draft.",
            new JsonObject
            {
                ["draft_id"] = PropStr("Optional existing draft ID to update."),
                ["account_id"] = PropStr("Optional account ID."),
                ["identity_id"] = PropStr("Optional identity ID."),
                ["to"] = PropRecipients("Recipient(s)."),
                ["cc"] = PropRecipients("Optional CC recipient(s)."),
                ["bcc"] = PropRecipients("Optional BCC recipient(s)."),
                ["subject"] = PropStr("Draft subject."),
                ["body_text"] = PropStr("Plain-text draft body."),
                ["body_html"] = PropStr("Optional HTML draft body."),
                ["reply_to_message_id"] = PropStr("Optional message ID this draft replies to."),
                ["thread_id"] = PropStr("Optional thread ID to attach this draft to.")
            },
            [], readOnly: false, destructive: false, idempotent: false, openWorld: false));

        tools.Add(MakeToolDef(
            "delete_draft",
            "Discard and delete a saved draft by draft_id.",
            new JsonObject { ["draft_id"] = PropStr("Draft ID from list_drafts or save_draft.") },
            ["draft_id"], readOnly: false, destructive: true, idempotent: true, openWorld: false));

        tools.Add(MakeToolDef(
            "send_draft",
            "Send an existing saved draft by draft_id. Requires AllowSend policy.",
            new JsonObject { ["draft_id"] = PropStr("Draft ID from list_drafts or save_draft.") },
            ["draft_id"], readOnly: false, destructive: false, idempotent: false, openWorld: true));

        // 5. Calendar & Invites
        tools.Add(MakeToolDef(
            "list_calendars",
            "List all synchronized calendars with visibility and read-only status.",
            new JsonObject { ["account_id"] = PropStr("Optional account ID filter.") },
            [], readOnly: true, destructive: false, idempotent: true, openWorld: false));

        tools.Add(MakeToolDef(
            "list_calendar_events",
            "List calendar events within a date range.",
            new JsonObject
            {
                ["start_date"] = PropStr("Start ISO date (YYYY-MM-DD, defaults to today UTC)."),
                ["end_date"] = PropStr("End ISO date (YYYY-MM-DD, defaults to start_date + 7 days)."),
                ["calendar_id"] = PropStr("Optional calendar ID filter."),
                ["only_visible"] = PropBool("Only include visible calendars (default false).")
            },
            [], readOnly: true, destructive: false, idempotent: true, openWorld: false));

        tools.Add(MakeToolDef(
            "save_calendar_event",
            "Create a new calendar event or update an existing event.",
            new JsonObject
            {
                ["event_id"] = PropStr("Optional existing event ID to update."),
                ["calendar_id"] = PropStr("Optional target calendar ID."),
                ["title"] = PropStr("Event title/summary."),
                ["start_date"] = PropStr("Start date in YYYY-MM-DD format or ISO datetime."),
                ["start_time"] = PropStr("Start time in HH:mm 24-hour format."),
                ["end_date"] = PropStr("End date in YYYY-MM-DD format or ISO datetime."),
                ["end_time"] = PropStr("End time in HH:mm 24-hour format."),
                ["all_day"] = PropBool("Whether this is an all-day event (default false)."),
                ["attendees"] = PropRecipients("Optional attendee list.")
            },
            ["title", "start_date"], readOnly: false, destructive: false, idempotent: false, openWorld: true));

        tools.Add(MakeToolDef(
            "delete_calendar_event",
            "Delete a calendar event locally and on the remote calendar server.",
            new JsonObject
            {
                ["event_id"] = PropStr("Event ID to delete."),
                ["calendar_id"] = PropStr("Optional calendar ID owning the event.")
            },
            ["event_id"], readOnly: false, destructive: true, idempotent: true, openWorld: true));

        tools.Add(MakeToolDef(
            "rsvp_invite",
            "Respond to an inline .ics calendar invitation on an email message (ACCEPTED, TENTATIVE, or DECLINED).",
            new JsonObject
            {
                ["message_id"] = PropStr("Message ID containing the calendar invite."),
                ["status"] = PropStr("RSVP status.", "ACCEPTED", "TENTATIVE", "DECLINED")
            },
            ["message_id", "status"], readOnly: false, destructive: false, idempotent: true, openWorld: true));

        // 6. Contacts
        tools.Add(MakeToolDef(
            "list_address_books",
            "List all synchronized address books.",
            new JsonObject { ["account_id"] = PropStr("Optional account ID filter.") },
            [], readOnly: true, destructive: false, idempotent: true, openWorld: false));

        tools.Add(MakeToolDef(
            "search_contacts",
            "Search synced contacts by name, email, or group.",
            new JsonObject
            {
                ["query"] = PropStr("Optional search text (omit to list contacts)."),
                ["address_book_id"] = PropStr("Optional address book ID filter."),
                ["limit"] = PropInt("Maximum results (default 50, max 200).")
            },
            [], readOnly: true, destructive: false, idempotent: true, openWorld: false));

        tools.Add(MakeToolDef(
            "save_contact",
            "Create a new contact or update an existing contact.",
            new JsonObject
            {
                ["contact_id"] = PropStr("Optional existing contact ID to update."),
                ["address_book_id"] = PropStr("Optional target address book ID."),
                ["display_name"] = PropStr("Full display name."),
                ["email"] = PropStr("Primary email address."),
                ["secondary_email"] = PropStr("Secondary email address."),
                ["groups"] = PropStrArray("Optional contact groups.")
            },
            [], readOnly: false, destructive: false, idempotent: false, openWorld: true));

        tools.Add(MakeToolDef(
            "delete_contact",
            "Delete a contact locally and on the remote server.",
            new JsonObject
            {
                ["contact_id"] = PropStr("Contact ID to delete."),
                ["address_book_id"] = PropStr("Optional address book ID.")
            },
            ["contact_id"], readOnly: false, destructive: true, idempotent: true, openWorld: true));

        // 7. Scam Shield
        tools.Add(MakeToolDef(
            "check_email_scam",
            "Run Mailien Scam Shield assessment on a thread or message.",
            new JsonObject
            {
                ["thread_id"] = PropStr("Thread ID to check (provide thread_id or message_id)."),
                ["message_id"] = PropStr("Specific message ID to check."),
                ["use_ai"] = PropBool("Allow AI escalation via configured Scam Shield provider (default false).")
            },
            [], readOnly: true, destructive: false, idempotent: true, openWorld: true));

        tools.Add(MakeToolDef(
            "list_scam_alerts",
            "List messages currently flagged as suspicious or likely scam by Mailien Scam Shield.",
            new JsonObject { ["limit"] = PropInt("Maximum alerts to return (default 50, max 200).") },
            [], readOnly: true, destructive: false, idempotent: true, openWorld: false));

        tools.Add(MakeToolDef(
            "block_scam_sender",
            "Block a sender email or domain cluster in Scam Shield and optionally move the thread to Spam.",
            new JsonObject
            {
                ["thread_id"] = PropStr("Thread ID whose inbound sender should be blocked."),
                ["sender_email"] = PropStr("Specific sender email address to block."),
                ["domain"] = PropStr("Single domain to block."),
                ["domains"] = PropStrArray("List of domains to block together."),
                ["mark_as_spam"] = PropBool("Mark thread as scam/spam (default true)."),
                ["reason"] = PropStr("Optional reason stored on the blocklist entry.")
            },
            [], readOnly: false, destructive: false, idempotent: true, openWorld: false));

        tools.Add(MakeToolDef(
            "unblock_scam_sender",
            "Remove a sender email or domain from the Scam Shield blocklist.",
            new JsonObject
            {
                ["value"] = PropStr("Blocked email address or domain to remove."),
                ["kind"] = PropStr("Optional block type ('sender' or 'domain'); inferred from '@' if omitted.", "sender", "domain")
            },
            ["value"], readOnly: false, destructive: false, idempotent: true, openWorld: false));

        tools.Add(MakeToolDef(
            "list_blocked_senders",
            "List all senders and domains currently blocked by Mailien Scam Shield.",
            new JsonObject(), [], readOnly: true, destructive: false, idempotent: true, openWorld: false));

        // 8. Malleable Spec Sculpting Tools
        tools.Add(MakeToolDef(
            "list_components",
            "List all registered Mailien UI components, allowed props, layout types, events, rule actions, and theme options.",
            new JsonObject(), [], readOnly: true, destructive: false, idempotent: true, openWorld: false));

        tools.Add(MakeToolDef(
            "validate_workspace_spec",
            "Validate a WorkspaceSpec YAML string for schema correctness and Roslyn sandbox security/capabilities.",
            new JsonObject
            {
                ["spec_yaml"] = PropStr("WorkspaceSpec YAML document to validate.")
            },
            ["spec_yaml"], readOnly: true, destructive: false, idempotent: true, openWorld: false));

        tools.Add(MakeToolDef(
            "simulate_workspace_spec",
            "Dry-run a WorkspaceSpec YAML's rules and lenses against sample or local inbox emails using InboxSimulator.",
            new JsonObject
            {
                ["spec_yaml"] = PropStr("WorkspaceSpec YAML document to simulate."),
                ["limit"] = PropInt("Max local emails to simulate against when 'emails' is omitted (default 50, max 200).")
            },
            ["spec_yaml"], readOnly: true, destructive: false, idempotent: true, openWorld: false));

        tools.Add(MakeToolDef(
            "propose_workspace_change",
            "Use WorkspaceSculptorService to propose a validated, sandbox-checked WorkspaceSpec YAML change from a natural-language prompt.",
            new JsonObject
            {
                ["prompt"] = PropStr("Natural-language description of the workspace customization to propose."),
                ["current_spec_yaml"] = PropStr("Optional base WorkspaceSpec YAML. Defaults to the currently active workspace spec."),
                ["max_attempts"] = PropInt("Maximum self-repair attempts (default 3, max 5)."),
                ["roslyn_diagnostics_hint"] = PropStrArray("Optional previous diagnostics to help repair a spec.")
            },
            ["prompt"], readOnly: true, destructive: false, idempotent: false, openWorld: true));

        return tools;
    }

    public static JsonArray BuildBuiltInResources() => new(
        new JsonObject
        {
            ["uri"] = "mailien://accounts",
            ["name"] = "Mailien Accounts",
            ["description"] = "Configured email accounts and sending identities.",
            ["mimeType"] = "application/json"
        },
        new JsonObject
        {
            ["uri"] = "mailien://mailboxes",
            ["name"] = "Mailien Mailboxes",
            ["description"] = "All mailboxes, labels, and unread counts.",
            ["mimeType"] = "application/json"
        },
        new JsonObject
        {
            ["uri"] = "mailien://inbox/summary",
            ["name"] = "Inbox Summary",
            ["description"] = "Unified unread counts and the 20 most recent inbox threads.",
            ["mimeType"] = "application/json"
        });

    public static JsonArray BuildResourceTemplates() => new(
        new JsonObject
        {
            ["uriTemplate"] = "mailien://thread/{threadId}",
            ["name"] = "Email Thread",
            ["description"] = "Read a full email conversation thread by ID.",
            ["mimeType"] = "application/json"
        },
        new JsonObject
        {
            ["uriTemplate"] = "mailien://message/{messageId}",
            ["name"] = "Email Message",
            ["description"] = "Read a single email message by ID.",
            ["mimeType"] = "application/json"
        });

    public static JsonArray BuildBuiltInPrompts() => new(
        new JsonObject
        {
            ["name"] = "triage_inbox",
            ["description"] = "Review unread inbox threads, categorize by urgency, and propose archive/reply/delete actions.",
            ["arguments"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = "account_id",
                    ["description"] = "Optional account ID to focus on.",
                    ["required"] = false
                })
        },
        new JsonObject
        {
            ["name"] = "draft_reply",
            ["description"] = "Read a thread and prepare a thoughtful reply draft for review.",
            ["arguments"] = new JsonArray(
                new JsonObject
                {
                    ["name"] = "thread_id",
                    ["description"] = "Thread ID to reply to.",
                    ["required"] = true
                },
                new JsonObject
                {
                    ["name"] = "intent",
                    ["description"] = "Short instruction on what the reply should say.",
                    ["required"] = false
                })
        },
        new JsonObject
        {
            ["name"] = "daily_briefing",
            ["description"] = "Summarize today's calendar schedule alongside important unread emails.",
            ["arguments"] = new JsonArray()
        });
}
