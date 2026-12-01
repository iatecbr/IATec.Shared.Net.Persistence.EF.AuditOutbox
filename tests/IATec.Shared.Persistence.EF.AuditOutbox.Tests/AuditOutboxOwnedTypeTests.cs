using System.Text.Json;
using FluentAssertions;
using IATec.Shared.Persistence.EF.AuditOutbox.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IATec.Shared.Persistence.EF.AuditOutbox.Tests;

/// <summary>
/// An audited root that owns a value object stays <c>Unchanged</c> in the change tracker when only
/// the owned value changes (the owned entry is the one marked Modified/Added/Deleted). The
/// interceptor must still audit that as MODIFIED on the root, and must NOT audit an Unchanged root
/// whose owned members did not change. Runs on SQLite and on real PostgreSQL, sync and async.
/// </summary>
public sealed class AuditOutboxOwnedTypeTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _postgres;

    public AuditOutboxOwnedTypeTests(PostgresFixture postgres) => _postgres = postgres;

    private static (string Action, string? City)[] ReadLogs(IEnumerable<string> payloads) =>
        payloads.Select(json =>
        {
            using var payload = JsonDocument.Parse(json);
            using var content = JsonDocument.Parse(payload.RootElement.GetProperty("content").GetString()!);
            var city = content.RootElement.GetProperty("City");
            return (payload.RootElement.GetProperty("action").GetString()!,
                    city.ValueKind == JsonValueKind.Null ? null : city.GetString());
        }).ToArray();

    // ---------------------------------------------------------------------------------------------
    // SQLite
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task SaveChangesAsync_WhenOnlyOwnedValueChanges_AuditsRootAsModified()
    {
        using var context = AuditableTestDbContext.CreateInMemory();
        var root = new TestOwnedAuditableEntity { Name = "root", Address = new TestAddress { City = "A" } };
        context.OwnedEntities.Add(root);
        await context.SaveChangesAsync();

        root.Address!.City = "B";
        context.Entry(root).State.Should().Be(EntityState.Unchanged, "only the owned entry is modified");
        await context.SaveChangesAsync();

        var logs = ReadLogs(await context.AuditLogEntries.AsNoTracking().OrderBy(e => e.Id).Select(e => e.PayloadJson).ToListAsync());
        logs.Should().Equal(("ADDED", "A"), ("MODIFIED", "B"));
        context.Database.CurrentTransaction.Should().BeNull();
    }

    [Fact]
    public void SaveChanges_WhenOnlyOwnedValueChanges_AuditsRootAsModified()
    {
        using var context = AuditableTestDbContext.CreateInMemory();
        var root = new TestOwnedAuditableEntity { Name = "root", Address = new TestAddress { City = "A" } };
        context.OwnedEntities.Add(root);
        context.SaveChanges();

        root.Address!.City = "B";
        context.Entry(root).State.Should().Be(EntityState.Unchanged);
        context.SaveChanges();

        var logs = ReadLogs(context.AuditLogEntries.AsNoTracking().OrderBy(e => e.Id).Select(e => e.PayloadJson).ToList());
        logs.Should().Equal(("ADDED", "A"), ("MODIFIED", "B"));
    }

    [Fact]
    public async Task SaveChangesAsync_WhenOwnedInstanceIsReplaced_AuditsRootAsModified()
    {
        using var context = AuditableTestDbContext.CreateInMemory();
        var root = new TestOwnedAuditableEntity { Name = "root", Address = new TestAddress { City = "A" } };
        context.OwnedEntities.Add(root);
        await context.SaveChangesAsync();

        root.Address = new TestAddress { City = "C" };
        await context.SaveChangesAsync();

        var logs = ReadLogs(await context.AuditLogEntries.AsNoTracking().OrderBy(e => e.Id).Select(e => e.PayloadJson).ToListAsync());
        logs.Should().Equal(("ADDED", "A"), ("MODIFIED", "C"));
    }

    [Fact]
    public async Task SaveChangesAsync_WhenOwnedInstanceIsRemoved_AuditsRootAsModified()
    {
        using var context = AuditableTestDbContext.CreateInMemory();
        var root = new TestOwnedAuditableEntity { Name = "root", Address = new TestAddress { City = "A" } };
        context.OwnedEntities.Add(root);
        await context.SaveChangesAsync();

        root.Address = null;
        await context.SaveChangesAsync();

        var logs = ReadLogs(await context.AuditLogEntries.AsNoTracking().OrderBy(e => e.Id).Select(e => e.PayloadJson).ToListAsync());
        logs.Should().Equal(("ADDED", "A"), ("MODIFIED", null));
    }

    [Fact]
    public async Task SaveChangesAsync_WhenNothingChanged_DoesNotAuditUnchangedRoot()
    {
        using var context = AuditableTestDbContext.CreateInMemory();
        var root = new TestOwnedAuditableEntity { Name = "root", Address = new TestAddress { City = "A" } };
        context.OwnedEntities.Add(root);
        await context.SaveChangesAsync();

        (await context.SaveChangesAsync()).Should().Be(0);

        (await context.AuditLogEntries.AsNoTracking().CountAsync()).Should().Be(1, "an Unchanged root with unchanged owned members is not audited");
        context.Database.CurrentTransaction.Should().BeNull();
    }

    [Fact]
    public void SaveChanges_WhenNothingChanged_DoesNotAuditUnchangedRoot()
    {
        using var context = AuditableTestDbContext.CreateInMemory();
        context.OwnedEntities.Add(new TestOwnedAuditableEntity { Name = "root", Address = new TestAddress { City = "A" } });
        context.SaveChanges();

        context.SaveChanges().Should().Be(0);

        context.AuditLogEntries.AsNoTracking().Count().Should().Be(1);
    }

    // ---------------------------------------------------------------------------------------------
    // PostgreSQL
    // ---------------------------------------------------------------------------------------------

    private async Task<string> CreatePostgresDatabaseAsync()
    {
        var connectionString = await _postgres.CreateDatabaseAsync();
        await using var schema = PostgresAuditableDbContext.Create(connectionString, withInterceptor: false);
        await schema.Database.EnsureCreatedAsync();
        return connectionString;
    }

    [Fact]
    public async Task Postgres_SaveChangesAsync_WhenOnlyOwnedValueChanges_CommitsOwnedChangeAndModifiedAuditTogether()
    {
        var connectionString = await CreatePostgresDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString);
        var root = new TestOwnedAuditableEntity { Name = "root", Address = new TestAddress { City = "A" } };
        context.OwnedEntities.Add(root);
        await context.SaveChangesAsync();

        root.Address!.City = "B";
        await context.SaveChangesAsync();

        await using var reader = PostgresAuditableDbContext.Create(connectionString, withInterceptor: false);
        (await reader.OwnedEntities.AsNoTracking().SingleAsync()).Address!.City.Should().Be("B");
        var logs = ReadLogs(await reader.AuditLogEntries.AsNoTracking().OrderBy(e => e.Id).Select(e => e.PayloadJson).ToListAsync());
        logs.Should().Equal(("ADDED", "A"), ("MODIFIED", "B"));
        context.Database.CurrentTransaction.Should().BeNull();
    }

    [Fact]
    public async Task Postgres_SaveChanges_WhenOnlyOwnedValueChanges_CommitsOwnedChangeAndModifiedAuditTogether()
    {
        var connectionString = await CreatePostgresDatabaseAsync();
        await using var context = PostgresAuditableDbContext.Create(connectionString);
        var root = new TestOwnedAuditableEntity { Name = "root", Address = new TestAddress { City = "A" } };
        context.OwnedEntities.Add(root);
        context.SaveChanges();

        root.Address!.City = "B";
        context.SaveChanges();

        await using var reader = PostgresAuditableDbContext.Create(connectionString, withInterceptor: false);
        (await reader.OwnedEntities.AsNoTracking().SingleAsync()).Address!.City.Should().Be("B");
        var logs = ReadLogs(await reader.AuditLogEntries.AsNoTracking().OrderBy(e => e.Id).Select(e => e.PayloadJson).ToListAsync());
        logs.Should().Equal(("ADDED", "A"), ("MODIFIED", "B"));
    }
}
