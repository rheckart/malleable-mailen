using Mailien.Domain;
using Mailien.Domain.Contracts;

namespace Mailien.Providers;

public sealed record DemoSeedSnapshot(
    IReadOnlyList<AccountRecord> Accounts,
    IReadOnlyList<IdentityRecord> Identities,
    IReadOnlyList<MailboxRecord> Mailboxes,
    IReadOnlyList<ThreadRecord> Threads,
    IReadOnlyList<MessageRecord> Messages,
    IReadOnlyList<CalendarRecord> Calendars,
    IReadOnlyList<CalendarEventRecord> Events,
    IReadOnlyList<AddressBookRecord> AddressBooks,
    IReadOnlyList<ContactRecord> Contacts,
    IReadOnlyList<DomainIntelRecord> DomainIntel);

public sealed record DemoSeedResult(
    int AccountsSeeded,
    int ThreadsSeeded,
    int MessagesSeeded,
    int EventsSeeded,
    int ContactsSeeded,
    int DomainIntelSeeded);

public static class DemoSeedProvider
{
    public const string FastmailAccountId = "demo_fastmail";
    public const string GmailAccountId = "demo_gmail";

    public static DemoSeedSnapshot CreateDemoSnapshot(DateTimeOffset? nowOverride = null)
    {
        var now = nowOverride ?? DateTimeOffset.UtcNow;

        var fastmail = new AccountRecord(
            Id: FastmailAccountId,
            Email: "maya.lin@fastmail.example",
            DisplayName: "Maya Lin",
            Provider: "fastmail_jmap",
            ServerUrl: "https://api.fastmail.com/jmap/session",
            Username: "maya.lin@fastmail.example",
            Enabled: true,
            CreatedAt: now.AddDays(-90),
            UpdatedAt: now,
            LastSyncedAt: now.AddMinutes(-1),
            SupportsJmap: true,
            SupportsCalDav: true,
            SupportsCardDav: true);

        var gmail = new AccountRecord(
            Id: GmailAccountId,
            Email: "maya.projects@gmail.example",
            DisplayName: "Maya Projects",
            Provider: "gmail_oauth",
            ServerUrl: null,
            Username: "maya.projects@gmail.example",
            Enabled: true,
            CreatedAt: now.AddDays(-180),
            UpdatedAt: now,
            LastSyncedAt: now.AddMinutes(-2));

        var identities = new List<IdentityRecord>
        {
            new("demo_fm_id1", FastmailAccountId, "maya.lin@fastmail.example", "Maya Lin", null, "<p>Best,<br>Maya</p>", IsDefault: true),
            new("demo_fm_id2", FastmailAccountId, "team@fastmail.example", "Maya (Product)", null, "<p>Maya Lin — Product</p>", IsDefault: false),
            new("demo_gm_id1", GmailAccountId, "maya.projects@gmail.example", "Maya Projects", null, string.Empty, IsDefault: true)
        };

        var mailboxes = new List<MailboxRecord>
        {
            new("demo_fm_inbox", FastmailAccountId, "Inbox", null, "inbox", 6, 4, 0),
            new("demo_fm_archive", FastmailAccountId, "Archive", null, "archive", 2, 0, 1),
            new("demo_fm_sent", FastmailAccountId, "Sent", null, "sent", 2, 0, 2),
            new("demo_fm_drafts", FastmailAccountId, "Drafts", null, "drafts", 1, 0, 3),
            new("demo_fm_trash", FastmailAccountId, "Trash", null, "trash", 1, 0, 4),
            new("demo_fm_work", FastmailAccountId, "Work", null, null, 2, 1, 10),
            new("demo_fm_receipts", FastmailAccountId, "Receipts", null, null, 1, 0, 11),
            new("demo_fm_scam", FastmailAccountId, "Scam Check", null, null, 1, 1, 12),
            new("demo_gm_inbox", GmailAccountId, "Inbox", null, "inbox", 2, 1, 0),
            new("demo_gm_sent", GmailAccountId, "Sent", null, "sent", 1, 0, 1)
        };

        var inviteStart = now.Date.AddDays(1).AddHours(11);
        var inviteStartDto = new DateTimeOffset(inviteStart, TimeSpan.Zero);
        string inviteIcs = IcalCodec.SerializeEvent(new IcalEventData(
            Uid: "invite-q1-roadmap@designworks.example",
            CalendarId: "demo_cal_primary",
            Title: "Q1 Product Roadmap Review",
            Start: inviteStartDto,
            End: inviteStartDto.AddHours(1),
            Description: "Agenda: Offline CalDAV cache, malleable workspace specs, and Scam Shield v2.",
            Location: "Boardroom North / Zoom",
            OrganizerEmail: "clara@designworks.example",
            OrganizerName: "Clara Vance",
            Attendees:
            [
                new IcalAttendee("maya.lin@fastmail.example", "Maya Lin", "NEEDS-ACTION", "REQ-PARTICIPANT", Rsvp: true),
                new IcalAttendee("devon@osscloud.example", "Devon Park", "ACCEPTED", "REQ-PARTICIPANT", Rsvp: false)
            ],
            Method: "REQUEST"));

        var mayaAddr = new EmailAddress("Maya Lin", "maya.lin@fastmail.example");
        var messages = new List<MessageRecord>
        {
            // 1. OTP code email
            new(
                Id: "demo_m_otp",
                AccountId: FastmailAccountId,
                ThreadId: "demo_t_otp",
                From: new EmailAddress("GitHub Security", "noreply@github.com"),
                To: [mayaAddr],
                Cc: [],
                Subject: "Your GitHub two-factor verification code",
                Snippet: "Use verification code 482913 to finish signing in. This code expires in 10 minutes.",
                BodyText: "Hi Maya,\n\nWe received a sign-in request for your account. Your one-time verification code is:\n\n482913\n\nThis code expires in 10 minutes. If you did not request it, please rotate your password.",
                Date: now.AddMinutes(-12),
                IsRead: false,
                IsStarred: false,
                HasListUnsubscribe: false,
                AuthResults: "mx.fastmail.com; spf=pass; dkim=pass header.d=github.com; dmarc=pass",
                Labels: ["inbox"],
                Attachments: [],
                LinkHosts: ["github.com"]),

            // 2. .ics invite email
            new(
                Id: "demo_m_invite",
                AccountId: FastmailAccountId,
                ThreadId: "demo_t_invite",
                From: new EmailAddress("Clara Vance", "clara@designworks.example"),
                To: [mayaAddr],
                Cc: [new EmailAddress("Devon Park", "devon@osscloud.example")],
                Subject: "Invitation: Q1 Product Roadmap Review",
                Snippet: "Please RSVP for tomorrow's Q1 Product Roadmap Review at 11:00 in Boardroom North.",
                BodyText: $"Hi Maya,\n\nPlease RSVP for tomorrow's Q1 Product Roadmap Review at 11:00 in Boardroom North / Zoom.\n\n{inviteIcs}",
                Date: now.AddMinutes(-45),
                IsRead: false,
                IsStarred: true,
                HasListUnsubscribe: false,
                AuthResults: "mx.fastmail.com; spf=pass; dkim=pass header.d=designworks.example; dmarc=pass",
                Labels: ["inbox", "Work"],
                Attachments: [new AttachmentRecord("att_ics_1", "invite.ics", "text/calendar", inviteIcs.Length)],
                LinkHosts: ["designworks.example"]),

            // 3. GitHub PR merged email
            new(
                Id: "demo_m_github_pr",
                AccountId: GmailAccountId,
                ThreadId: "demo_t_github_pr",
                From: new EmailAddress("Soren Lindqvist", "notifications@github.com"),
                To: [new EmailAddress("Maya Projects", "maya.projects@gmail.example")],
                Cc: [],
                Subject: "[mailien/malleable] Merged #142: Add first-party inspectable Lenses",
                Snippet: "Merged #142 into main. All 118 unit tests and offscreen snapshots passed.",
                BodyText: "Merged #142 into main by @soren.\n\nSummary:\n- Added OtpLens, IcsInviteLens, ScamCheckLens, and NewsletterLens\n- Exposed canonical YAML via LensSpec so users can Inspect & Fork\n- View PR: https://github.com/mailien/malleable/pull/142",
                Date: now.AddHours(-2),
                IsRead: false,
                IsStarred: false,
                HasListUnsubscribe: true,
                AuthResults: "mx.google.com; spf=pass; dkim=pass header.d=github.com; dmarc=pass",
                Labels: ["inbox", "Engineering"],
                Attachments: [],
                LinkHosts: ["github.com"]),

            // 4. Stripe receipt email
            new(
                Id: "demo_m_stripe",
                AccountId: FastmailAccountId,
                ThreadId: "demo_t_stripe",
                From: new EmailAddress("Stripe", "receipts@stripe.com"),
                To: [mayaAddr],
                Cc: [],
                Subject: "Your receipt from Mailien Cloud #2491-8830",
                Snippet: "Amount paid: $49.00 USD on your Visa ending in 4242. Receipt attached as PDF.",
                BodyText: "Receipt from Mailien Cloud\nReceipt #2491-8830\n\nAmount paid: $49.00\nDate paid: Today\nPlan: Mailien Pro Annual (Early Adopter)\nView invoice: https://pay.stripe.com/receipts/2491-8830",
                Date: now.AddHours(-6),
                IsRead: true,
                IsStarred: false,
                HasListUnsubscribe: false,
                AuthResults: "mx.fastmail.com; spf=pass; dkim=pass header.d=stripe.com; dmarc=pass",
                Labels: ["Receipts", "PaperTrail", "archive"],
                Attachments: [new AttachmentRecord("att_stripe_pdf", "receipt-2491-8830.pdf", "application/pdf", 84210)],
                LinkHosts: ["pay.stripe.com"],
                BodyHtml: """
                    <div style="font-family:sans-serif;color:#1a1d21;">
                      <h2 style="margin:0 0 8px;">Receipt from Mailien Cloud</h2>
                      <p>Receipt <strong>#2491-8830</strong></p>
                      <table border="1" cellpadding="6" style="border-collapse:collapse;width:100%;margin:12px 0;">
                        <tr><th align="left">Description</th><th align="right">Amount</th></tr>
                        <tr><td>Mailien Pro Annual (Early Adopter)</td><td align="right">$49.00</td></tr>
                        <tr><td><strong>Total paid</strong></td><td align="right"><strong>$49.00 USD</strong></td></tr>
                      </table>
                      <p><a href="https://pay.stripe.com/receipts/2491-8830">View invoice online</a></p>
                    </div>
                    """),

            // 5. Phishing impersonation email (display name matches Clara Vance!)
            new(
                Id: "demo_m_phish",
                AccountId: FastmailAccountId,
                ThreadId: "demo_t_phish",
                From: new EmailAddress("Clara Vance", "clara.vance@designw0rks-billing.test"),
                To: [mayaAddr],
                Cc: [],
                Subject: "Quick favor — urgent payment before board meeting",
                Snippet: "Please kindly purchase five $200 Apple gift cards and keep this confidential.",
                BodyText: "Hi Maya,\n\nI'm stuck in a meeting right now and can't take calls. Please kindly pick up five $200 Apple gift cards and send me the codes urgently — keep this confidential until I reimburse you via wire transfer.\n\nVerify here: https://designw0rks-billing.test/reimburse",
                Date: now.AddHours(-1),
                IsRead: false,
                IsStarred: false,
                HasListUnsubscribe: false,
                AuthResults: "mx.fastmail.com; spf=fail; dkim=fail; dmarc=fail",
                Labels: ["inbox", "Scam Check"],
                Attachments: [],
                LinkHosts: ["designw0rks-billing.test"],
                LocalScamScore: 95),

            // 6. Newsletter email
            new(
                Id: "demo_m_newsletter",
                AccountId: FastmailAccountId,
                ThreadId: "demo_t_newsletter",
                From: new EmailAddress("Systems Weekly", "digest@systemsweekly.example"),
                To: [mayaAddr],
                Cc: [],
                Subject: "Systems Weekly #214: Local-first CRDTs & sandboxed plugins",
                Snippet: "This week: Roslyn collectible ALCs, XChaCha20-Poly1305 vault sync, and Wayland compositors.",
                BodyText: "Systems Weekly #214\n\nTop reads:\n1. Collectible AssemblyLoadContexts in .NET\n2. Practical local-first E2EE sync schemas\n\nRead online: https://systemsweekly.example/issues/214\nUnsubscribe: https://mail.systemsweekly.example/unsubscribe",
                Date: now.AddHours(-10),
                IsRead: true,
                IsStarred: false,
                HasListUnsubscribe: true,
                AuthResults: "mx.fastmail.com; spf=pass; dkim=pass header.d=systemsweekly.example; dmarc=pass",
                Labels: ["inbox"],
                Attachments: [],
                LinkHosts: ["systemsweekly.example", "mail.systemsweekly.example"],
                BodyHtml: """
                    <div style="font-family:sans-serif;color:#1a1d21;">
                      <h1>Systems Weekly #214</h1>
                      <img src="https://systemsweekly.example/images/banner.png" alt="Systems Weekly Banner" width="600" height="120" />
                      <img src="https://systemsweekly.example/track/open.gif" width="1" height="1" alt="" />
                      <p>This week: <em>local-first CRDTs</em> and <strong>sandboxed plugins</strong>.</p>
                      <h3>Top reads</h3>
                      <ol>
                        <li><a href="https://systemsweekly.example/issues/214">Collectible AssemblyLoadContexts in .NET</a></li>
                        <li>Practical local-first E2EE sync schemas</li>
                      </ol>
                      <blockquote class="gmail_quote">Earlier issue: Zero-copy parsing patterns in C# 13 and Wayland buffer reuse.</blockquote>
                      <hr />
                      <p><a href="https://mail.systemsweekly.example/unsubscribe">Unsubscribe</a></p>
                    </div>
                    """),

            // 7. Work release thread (2 messages)
            new(
                Id: "demo_m_work_1",
                AccountId: FastmailAccountId,
                ThreadId: "demo_t_work",
                From: new EmailAddress("Soren Lindqvist", "soren@nordicstudio.example"),
                To: [mayaAddr],
                Cc: [],
                Subject: "Release checklist for Mailien v1.0",
                Snippet: "Labels-mode archive and outbox rollback verified against mock JMAP server.",
                BodyText: "Hi Maya,\n\nLabels-mode archive and outbox rollback verified against the mock JMAP server. Ready to ship once the release matrix PDF is signed off.",
                Date: now.AddHours(-4),
                IsRead: true,
                IsStarred: true,
                HasListUnsubscribe: false,
                AuthResults: "mx.fastmail.com; spf=pass; dkim=pass header.d=nordicstudio.example; dmarc=pass",
                Labels: ["inbox", "Work"],
                Attachments: [],
                LinkHosts: []),

            new(
                Id: "demo_m_work_2",
                AccountId: FastmailAccountId,
                ThreadId: "demo_t_work",
                From: mayaAddr,
                To: [new EmailAddress("Soren Lindqvist", "soren@nordicstudio.example")],
                Cc: [],
                Subject: "Release checklist for Mailien v1.0",
                Snippet: "Looks crisp! Please attach the final test matrix.",
                BodyText: "Looks crisp! Please attach the final test matrix before we tag.",
                Date: now.AddHours(-3),
                IsRead: true,
                IsStarred: false,
                HasListUnsubscribe: false,
                AuthResults: string.Empty,
                Labels: ["sent", "Work"],
                Attachments: [],
                LinkHosts: [])
        };

        var threads = messages
            .GroupBy(m => m.ThreadId, StringComparer.Ordinal)
            .Select(g =>
            {
                var ordered = g.OrderByDescending(m => m.Date).ToList();
                var latest = ordered[0];
                return new ThreadRecord(
                    Id: g.Key,
                    AccountId: latest.AccountId,
                    Subject: latest.Subject,
                    Snippet: latest.Snippet,
                    MessageCount: ordered.Count,
                    UnreadCount: ordered.Count(m => !m.IsRead),
                    IsStarred: ordered.Any(m => m.IsStarred),
                    HasAttachments: ordered.Any(m => m.Attachments.Count > 0),
                    LastMessageAt: latest.Date,
                    Labels: [.. ordered.SelectMany(m => m.Labels).Distinct(StringComparer.OrdinalIgnoreCase)]);
            })
            .OrderByDescending(t => t.LastMessageAt)
            .ToList();

        var calendars = new List<CalendarRecord>
        {
            new("demo_cal_primary", FastmailAccountId, "Personal & Work", "#7AA2F7", IsDefault: true, IsReadOnly: false),
            new("demo_cal_team", GmailAccountId, "Engineering", "#9ECE6A", IsDefault: false, IsReadOnly: false)
        };

        var events = new List<CalendarEventRecord>
        {
            new("invite-q1-roadmap@designworks.example", "demo_cal_primary", "Q1 Product Roadmap Review", inviteStartDto, inviteStartDto.AddHours(1), ["maya.lin@fastmail.example", "clara@designworks.example", "devon@osscloud.example"]),
            new("demo_ev_standup", "demo_cal_team", "Daily Engineering Standup", now.Date.AddHours(9).AddMinutes(30), now.Date.AddHours(9).AddMinutes(45), ["maya.lin@fastmail.example", "soren@nordicstudio.example"]),
            new("demo_ev_release", "demo_cal_primary", "Release Freeze Day", now.Date.AddDays(3), now.Date.AddDays(4), ["maya.lin@fastmail.example"], IsAllDay: true)
        };

        var addressBooks = new List<AddressBookRecord>
        {
            new("demo_ab_main", FastmailAccountId, "Contacts", IsDefault: true, IsReadOnly: false)
        };

        var contacts = new List<ContactRecord>
        {
            new("demo_c_clara", "Clara Vance", ["clara@designworks.example"], ["Work", "Design"]),
            new("demo_c_soren", "Soren Lindqvist", ["soren@nordicstudio.example"], ["Work", "Engineering"]),
            new("demo_c_devon", "Devon Park", ["devon@osscloud.example"], ["Work", "Partners"]),
            new("demo_c_maya", "Maya Lin", ["maya.lin@fastmail.example", "maya.projects@gmail.example"], ["Self"])
        };

        var domainIntel = new List<DomainIntelRecord>
        {
            new("github.com", 6500, "MarkMonitor Inc.", HasMxRecord: true, HasWebRecord: true, EspHint: "mailgun"),
            new("stripe.com", 5500, "Cloudflare, Inc.", HasMxRecord: true, HasWebRecord: true, EspHint: "google"),
            new("designworks.example", 1840, "Namecheap, Inc.", HasMxRecord: true, HasWebRecord: true, EspHint: "fastmail"),
            new("nordicstudio.example", 2420, "Gandi SAS", HasMxRecord: true, HasWebRecord: true, EspHint: "fastmail"),
            new("designw0rks-billing.test", 6, "ShadyRegistrar LLC", HasMxRecord: true, HasWebRecord: false, EspHint: "mailgun")
        };

        return new DemoSeedSnapshot(
            fastmail is not null ? [fastmail, gmail] : [],
            identities,
            mailboxes,
            threads,
            messages,
            calendars,
            events,
            addressBooks,
            contacts,
            domainIntel);
    }

    public static async Task<DemoSeedResult> SeedAsync(ILocalStore store, DateTimeOffset? nowOverride = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var snap = CreateDemoSnapshot(nowOverride);

        foreach (var acc in snap.Accounts)
            await store.UpsertAccountAsync(acc, ct).ConfigureAwait(false);
        foreach (var id in snap.Identities)
            await store.UpsertIdentityAsync(id, ct).ConfigureAwait(false);
        await store.UpsertMailboxesAsync(snap.Mailboxes, ct).ConfigureAwait(false);
        await store.UpsertThreadsAsync(snap.Threads, ct).ConfigureAwait(false);
        await store.UpsertMessagesAsync(snap.Messages, ct).ConfigureAwait(false);
        foreach (var cal in snap.Calendars)
            await store.UpsertCalendarAsync(cal, ct).ConfigureAwait(false);
        await store.UpsertCalendarEventsAsync(snap.Events, ct).ConfigureAwait(false);
        foreach (var ab in snap.AddressBooks)
            await store.UpsertAddressBookAsync(ab, ct).ConfigureAwait(false);
        await store.UpsertContactsAsync(snap.Contacts, ct).ConfigureAwait(false);
        foreach (var intel in snap.DomainIntel)
            await store.UpsertDomainIntelAsync(intel, ct).ConfigureAwait(false);

        var annotatedAt = nowOverride ?? DateTimeOffset.UtcNow;
        await store.UpsertAnnotationAsync(new AnnotationRecord(
            EntityType: "message",
            EntityId: "demo_m_stripe",
            Namespace: "finance.invoice",
            JsonPayload: /*lang=json,strict*/ """{"vendor":"Stripe (Mailien Cloud)","amount":"$49.00","invoiceNumber":"2491-8830"}""",
            UpdatedAt: annotatedAt), ct).ConfigureAwait(false);

        return new DemoSeedResult(
            snap.Accounts.Count,
            snap.Threads.Count,
            snap.Messages.Count,
            snap.Events.Count,
            snap.Contacts.Count,
            snap.DomainIntel.Count);
    }
}
