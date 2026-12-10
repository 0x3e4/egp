using System.Text.Json;
using EwsGraphProxy.Core.Context;
using Microsoft.EntityFrameworkCore;

namespace EwsGraphProxy.Host.Persistence;

/// <summary>
/// EF Core-backed sync-state store. Uses IDbContextFactory so calls from the
/// singleton ExchangeService can spin up short-lived scoped contexts safely.
/// </summary>
public sealed class EfCoreFolderSyncStateStore : IFolderSyncStateStore
{
    private readonly IDbContextFactory<EwsGraphProxyDbContext> _factory;

    public EfCoreFolderSyncStateStore(IDbContextFactory<EwsGraphProxyDbContext> factory)
    {
        _factory = factory;
    }

    public string Save(string mailboxSmtp, IReadOnlySet<string> folderIds)
    {
        var token = Guid.NewGuid().ToString("N");
        using var ctx = _factory.CreateDbContext();
        ctx.FolderSyncStates.Add(new FolderSyncStateEntity
        {
            MailboxSmtp = mailboxSmtp,
            Token = token,
            FolderIdsJson = JsonSerializer.Serialize(folderIds)
        });
        ctx.SaveChanges();
        return token;
    }

    public IReadOnlySet<string>? TryGet(string mailboxSmtp, string token)
    {
        using var ctx = _factory.CreateDbContext();
        var row = ctx.FolderSyncStates.AsNoTracking()
            .FirstOrDefault(e => e.MailboxSmtp == mailboxSmtp && e.Token == token);
        if (row is null) return null;
        var ids = JsonSerializer.Deserialize<HashSet<string>>(row.FolderIdsJson);
        return ids;
    }
}
