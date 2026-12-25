using System;
using System.Threading.Tasks;
using AuditFlow;

namespace AuditFlow.Sample;

[AuditTable("Accounts")]
internal sealed class Account
{
    [AuditKey]
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public decimal Balance { get; set; }
    [AuditMask("***")]
    public string ApiKey { get; set; } = string.Empty;
}

internal static class Program
{
    private static async Task Main()
    {
        var store = new InMemoryAuditStore();
        using var context = new AuditContext(store);

        var account = new Account { Id = 1, Name = "Alpha", Balance = 100m, ApiKey = "sec-1" };
        context.Track(account);

        account.Balance = 250m;
        account.ApiKey = "sec-2";

        var saved = await context.SaveChangesAsync().ConfigureAwait(false);
        Console.WriteLine($"Saved {saved} audit entry(ies).");

        var history = await store.GetHistoryAsync("Accounts", "1").ConfigureAwait(false);
        foreach (var entry in history)
        {
            Console.WriteLine(AuditPatchFormatter.ToSummary(entry));
            Console.WriteLine(AuditPatchFormatter.ToJsonPatch(entry));
        }
    }
}
