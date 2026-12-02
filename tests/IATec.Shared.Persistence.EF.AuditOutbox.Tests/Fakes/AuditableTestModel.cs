using IATec.Shared.Persistence.EF.AuditOutbox.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IATec.Shared.Persistence.EF.AuditOutbox.Tests.Fakes;

/// <summary>
/// Model shared by the relational test contexts (SQLite and PostgreSQL): the business entity plus
/// the real <c>AuditLogEntry</c> mapping, so table, column shape and unique <c>DedupKey</c> index
/// match production on every provider under test.
/// </summary>
internal static class AuditableTestModel
{
    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TestAuditableEntity>(entity =>
        {
            entity.ToTable("TestAuditableEntity");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedOnAdd();
            entity.Property(e => e.Name);
        });

        modelBuilder.Entity<TestConstantAuditableEntity>(entity =>
        {
            entity.ToTable("TestConstantAuditableEntity");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedOnAdd();
            entity.Property(e => e.Name);
        });

        modelBuilder.Entity<TestOwnedAuditableEntity>(entity =>
        {
            entity.ToTable("TestOwnedAuditableEntity");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedOnAdd();
            entity.Property(e => e.Name);
            entity.OwnsOne(e => e.Address, address => address.Property(a => a.City));
        });

        modelBuilder.ApplyConfiguration(new AuditLogEntryConfiguration());
    }
}
