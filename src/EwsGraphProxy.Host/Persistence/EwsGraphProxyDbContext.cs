using Microsoft.EntityFrameworkCore;

namespace EwsGraphProxy.Host.Persistence;

public sealed class EwsGraphProxyDbContext : DbContext
{
    public EwsGraphProxyDbContext(DbContextOptions<EwsGraphProxyDbContext> options) : base(options) { }

    public DbSet<FolderSyncStateEntity> FolderSyncStates => Set<FolderSyncStateEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<FolderSyncStateEntity>(e =>
        {
            e.ToTable("FolderSyncStates");
            e.HasIndex(x => new { x.MailboxSmtp, x.Token }).IsUnique();
            e.HasIndex(x => x.CreatedUtc);  // for retention cleanup queries
        });
    }
}
