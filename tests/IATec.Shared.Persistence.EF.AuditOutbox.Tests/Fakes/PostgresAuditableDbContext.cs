using IATec.Shared.Persistence.EF.AuditOutbox.Entities;
using IATec.Shared.Persistence.EF.AuditOutbox.Interception;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace IATec.Shared.Persistence.EF.AuditOutbox.Tests.Fakes;

/// <summary>
/// PostgreSQL counterpart of <see cref="AuditableTestDbContext"/>: same model, with the outbox
/// interceptor under test attached to a real Npgsql connection. It owns no connection, so every
/// instance opens (and releases) its own and an independent context/connection always sees only
/// committed data.
/// </summary>
internal sealed class PostgresAuditableDbContext : DbContext
{
    private PostgresAuditableDbContext(DbContextOptions<PostgresAuditableDbContext> options)
        : base(options)
    {
    }

    public DbSet<TestAuditableEntity> Entities => Set<TestAuditableEntity>();

    public DbSet<TestConstantAuditableEntity> ConstantEntities => Set<TestConstantAuditableEntity>();

    public DbSet<TestOwnedAuditableEntity> OwnedEntities => Set<TestOwnedAuditableEntity>();

    public DbSet<AuditLogEntry> AuditLogEntries => Set<AuditLogEntry>();

    /// <param name="connectionString">Connection string of the database under test.</param>
    /// <param name="withInterceptor">Attaches the outbox interceptor under test.</param>
    /// <param name="enableRetryOnFailure">
    /// Configures the Npgsql retrying execution strategy (<c>EnableRetryOnFailure</c>) with a short,
    /// bounded back-off so retry tests stay fast.
    /// </param>
    /// <param name="additionalInterceptor">Optional extra interceptor (e.g. a command interceptor injecting a fault).</param>
    public static PostgresAuditableDbContext Create(
        string connectionString,
        bool withInterceptor = true,
        bool enableRetryOnFailure = false,
        IInterceptor? additionalInterceptor = null)
    {
        var builder = new DbContextOptionsBuilder<PostgresAuditableDbContext>().UseNpgsql(
            connectionString,
            npgsql =>
            {
                if (enableRetryOnFailure)
                    npgsql.EnableRetryOnFailure(maxRetryCount: 3, maxRetryDelay: TimeSpan.FromMilliseconds(200), errorCodesToAdd: null);
            });

        if (withInterceptor)
        {
            builder.AddInterceptors(new AuditOutboxSaveChangesInterceptor(
                AuditableTestDbContext.DefaultOptions(),
                new TestCurrentUser()));
        }

        if (additionalInterceptor is not null)
            builder.AddInterceptors(additionalInterceptor);

        return new PostgresAuditableDbContext(builder.Options);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        AuditableTestModel.Configure(modelBuilder);
}
