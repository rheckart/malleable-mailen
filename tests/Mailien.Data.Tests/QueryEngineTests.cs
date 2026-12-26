using Mailien.Domain;
using Mailien.Query;
using Xunit;

namespace Mailien.Data.Tests;

public sealed class QueryEngineTests
{
    static readonly DateTimeOffset BaseTime = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);

    static async Task<(LocalDbStore Store, ReactiveQueryService Query)> SeedAsync()
    {
        var store = new LocalDbStore(":memory:");
        await store.UpsertAccountAsync(new AccountRecord(
            "acc-1", "me@example.com", "Me", "jmap", "https://jmap.example.com", "me",
            true, BaseTime, BaseTime));

        await store.UpsertContactsAsync([
            new ContactRecord("c1", "Alice Known", ["alice@trusted.org"], ["team"])
        ]);

        await store.UpsertDomainIntelAsync(new DomainIntelRecord("trusted.org", 2000, "IANA", true, true, "fastmail"));
        await store.UpsertDomainIntelAsync(new DomainIntelRecord("fresh-phish.xyz", 5, "CheapReg", true, false, "unknown"));

        await store.UpsertMessagesAsync([
            new MessageRecord(
                "m1", "acc-1", "t1",
                new EmailAddress("Alice Known", "alice@trusted.org"),
                [new EmailAddress("Me", "me@example.com")], [],
                "Quarterly Invoice #42", "Attached PDF invoice", "Please review the attached Acme invoice for Q4.",
                BaseTime.AddMinutes(10), IsRead: false, IsStarred: true, HasListUnsubscribe: false,
                "spf=pass", ["inbox", "finance"],
                [new AttachmentRecord("att1", "invoice.pdf", "application/pdf", 4096)],
                ["trusted.org"], LocalScamScore: 0),
            new MessageRecord(
                "m2", "acc-1", "t2",
                new EmailAddress("Weekly News", "news@digest.example"),
                [new EmailAddress("Me", "me@example.com")], [],
                "Morning Digest", "Top stories today", "Curated engineering notes and release highlights.",
                BaseTime.AddMinutes(20), IsRead: true, IsStarred: false, HasListUnsubscribe: true,
                "spf=pass", ["archive", "news"], [], ["digest.example"], LocalScamScore: 5),
            new MessageRecord(
                "m3", "acc-1", "t3",
                new EmailAddress("Urgent Security", "alert@fresh-phish.xyz"),
                [new EmailAddress("Me", "me@example.com")], [],
                "Verify your wallet immediately", "Click now", "Your account will be suspended unless verified.",
                BaseTime.AddMinutes(30), IsRead: false, IsStarred: false, HasListUnsubscribe: false,
                "spf=fail", ["inbox", "screener"], [], ["fresh-phish.xyz"], LocalScamScore: 80)
        ]);

        await store.UpsertScamAssessmentAsync(new ScamAssessmentRecord(
            "m3", "t3", "acc-1", 85, ["young_domain", "spf_fail"], null, null, BaseTime.AddMinutes(31)));

        await store.UpsertAnnotationAsync(new AnnotationRecord(
            "message", "m1", "receipt", /*lang=json,strict*/ """{"amount": 250.5, "vendor": "Acme", "paid": false}""", BaseTime.AddMinutes(12)));
        await store.UpsertAnnotationAsync(new AnnotationRecord(
            "message", "m2", "receipt", /*lang=json,strict*/ """{"amount": 19.0, "vendor": "DigestCo", "paid": true}""", BaseTime.AddMinutes(22)));
        await store.UpsertAnnotationAsync(new AnnotationRecord(
            "thread", "t1", "finance.tax", /*lang=json,strict*/ """{"year": 2026, "deductible": true}""", BaseTime.AddMinutes(15)));

        return (store, new ReactiveQueryService(store));
    }

    [Fact]
    public async Task AllQueryOperators_ReturnExpectedThreadsAndMessages()
    {
        var (store, query) = await SeedAsync();
        await using var _ = store;
        using var __ = query;

        Assert.Equal(["t3", "t1"], (await query.QueryThreadsAsync("in:inbox")).Select(t => t.Id));
        Assert.Equal(["t2"], (await query.QueryThreadsAsync("in:archive")).Select(t => t.Id));
        Assert.Equal(["t3", "t1"], (await query.QueryThreadsAsync("unread:true")).Select(t => t.Id));
        Assert.Equal(["t2"], (await query.QueryThreadsAsync("unread:false")).Select(t => t.Id));
        Assert.Equal(["t1"], (await query.QueryThreadsAsync("starred:true")).Select(t => t.Id));
        Assert.Equal(["t3", "t2"], (await query.QueryThreadsAsync("starred:false")).Select(t => t.Id));
        Assert.Equal(["t1"], (await query.QueryThreadsAsync("from:\"Alice Known\"")).Select(t => t.Id));
        Assert.Equal(["t1"], (await query.QueryThreadsAsync("subject:\"Quarterly Invoice\"")).Select(t => t.Id));
        Assert.Equal(["t2"], (await query.QueryThreadsAsync("label:news")).Select(t => t.Id));
        Assert.Equal(["t1"], (await query.QueryThreadsAsync("has:attachment")).Select(t => t.Id));
        Assert.Equal(["t2"], (await query.QueryThreadsAsync("has:unsubscribe")).Select(t => t.Id));
        Assert.Equal(["t1"], (await query.QueryThreadsAsync("sender.in_contacts:true")).Select(t => t.Id));
        Assert.Equal(["t3", "t2"], (await query.QueryThreadsAsync("sender.in_contacts:false")).Select(t => t.Id));
        Assert.Equal(["t3"], (await query.QueryThreadsAsync("domain.age_days:<30")).Select(t => t.Id));
        Assert.Equal(["t3"], (await query.QueryThreadsAsync("domain.age_days:<=5")).Select(t => t.Id));
        Assert.Equal(["t1"], (await query.QueryThreadsAsync("domain.age_days:>30")).Select(t => t.Id));
        Assert.Equal(["t1"], (await query.QueryThreadsAsync("domain.age_days:>=2000")).Select(t => t.Id));
        Assert.Equal(["t3"], (await query.QueryThreadsAsync("domain.age_days:=5")).Select(t => t.Id));
        Assert.Equal(["t3"], (await query.QueryThreadsAsync("scam.score:>=25")).Select(t => t.Id));
        Assert.Equal(["t2", "t1"], (await query.QueryThreadsAsync("scam.score:<25")).Select(t => t.Id));
        Assert.Equal(["t3"], (await query.QueryThreadsAsync("scam.score:=85")).Select(t => t.Id));
        Assert.Equal(["t2", "t1"], (await query.QueryThreadsAsync("has:annotation.receipt")).Select(t => t.Id));
        Assert.Equal(["t1"], (await query.QueryThreadsAsync("has:annotation.finance.tax")).Select(t => t.Id));
        Assert.Equal(["t1"], (await query.QueryThreadsAsync("annotation.receipt.amount:>=100")).Select(t => t.Id));
        Assert.Equal(["t2"], (await query.QueryThreadsAsync("annotation.receipt.amount:<50")).Select(t => t.Id));
        Assert.Equal(["t1"], (await query.QueryThreadsAsync("annotation.receipt.vendor:acme")).Select(t => t.Id));
        Assert.Equal(["t2"], (await query.QueryThreadsAsync("annotation.receipt.paid:true")).Select(t => t.Id));
        Assert.Equal(["t1"], (await query.QueryThreadsAsync("annotation.receipt.paid:false")).Select(t => t.Id));
        Assert.Equal(["t1"], (await query.QueryThreadsAsync("annotation.finance.tax.year:>=2026")).Select(t => t.Id));
        Assert.Equal(["t1", "t2", "t3"], (await query.QueryThreadsAsync("sort:date_asc")).Select(t => t.Id));
        Assert.Equal(["t3", "t2", "t1"], (await query.QueryThreadsAsync("sort:date_desc")).Select(t => t.Id));
        Assert.Equal(["m1"], (await query.QueryMessagesAsync("Acme invoice in:inbox")).Select(m => m.Id));
        Assert.Equal(["m1"], (await query.QueryMessagesAsync("annotation.receipt.amount:>=200")).Select(m => m.Id));
        Assert.Equal(["m1"], (await query.QueryAnnotationsAsync("receipt", "amount:>=100")).Select(a => a.EntityId));
        Assert.Equal(["m2"], (await query.QueryAnnotationsAsync("receipt", "digestco")).Select(a => a.EntityId));
    }

    [Theory]
    [InlineData("from:\"' OR 1=1 --\"")]
    [InlineData("subject:\"x'; DROP TABLE messages; --\"")]
    [InlineData("label:\"inbox' OR '1'='1\"")]
    [InlineData("in:\"inbox' UNION SELECT 1,2,3,4,5,6,7,8,9,10 --\"")]
    [InlineData("has:annotation.foo') OR 1=1 --")]
    [InlineData("annotation.receipt.amount') OR 1=1 --:>=0")]
    [InlineData("annotation.bad..ns.field:1")]
    [InlineData("annotation.receipt.vendor:\"' OR 1=1 --\"")]
    [InlineData("foo\" OR * (bar")]
    public async Task SqlInjectionAttempts_AreStrictlyParameterizedAndSafe(string maliciousQuery)
    {
        var (store, query) = await SeedAsync();
        await using var _ = store;
        using var __ = query;

        var threads = await query.QueryThreadsAsync(maliciousQuery);
        Assert.Empty(threads);

        var messages = await query.QueryMessagesAsync(maliciousQuery);
        Assert.Empty(messages);

        // Database must remain completely intact.
        var all = await query.QueryThreadsAsync("in:all");
        Assert.Equal(3, all.Count);
    }

    [Fact]
    public void Compiler_NeverInterpolatesValuesAndRejectsUnsafeIdentifiers()
    {
        var compiled = SqliteQueryCompiler.CompileThreads(
            "from:evil'sql annotation.finance.receipt.amount:>=100 subject:\"drop table\"");

        Assert.DoesNotContain("evil'sql", compiled.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("drop table", compiled.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("$.amount", compiled.Sql, StringComparison.Ordinal);
        Assert.Contains(compiled.Parameters, p => p.Value is string s && s == "$.amount");
        Assert.Contains(compiled.Parameters, p => p.Value is string s && s.Contains("evil'sql"));

        var badAst = new ParsedQuery();
        badAst.HasAnnotationNamespaces.Add("foo') OR 1=1 --");
        _ = Assert.Throws<ArgumentException>(() => SqliteQueryCompiler.CompileThreads(badAst));

        _ = Assert.Throws<ArgumentException>(() => SqliteQueryCompiler.CompileAnnotations("ns'; DROP TABLE annotations;"));
    }

    [Fact]
    public async Task ReactiveQueryService_FiresInvalidationOnStoreMutations()
    {
        await using var store = new LocalDbStore();
        using var query = new ReactiveQueryService(store);
        int events = 0;
        query.QueryInvalidated += () => events++;

        await store.UpsertAccountAsync(new AccountRecord("a1", "a@b.com", "A", "jmap", null, null, true, BaseTime, BaseTime));
        Assert.Equal(1, events);

        query.Dispose();
        await store.SetSettingAsync("theme_mode", "dark");
        Assert.Equal(1, events);
    }
}
