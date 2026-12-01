using IATec.Shared.Domain.Identifies.Base;
using IATec.Shared.Domain.SeedWorks;

namespace IATec.Shared.Persistence.EF.AuditOutbox.Tests.Fakes;

/// <summary>
/// Value object mapped as an owned type of <see cref="TestOwnedAuditableEntity"/> (<c>OwnsOne</c>,
/// stored in the owner's table).
/// </summary>
internal sealed class TestAddress
{
    public string City { get; set; } = string.Empty;
}

/// <summary>
/// Auditable root that owns a value object. Changing the owned value leaves the root
/// <c>Unchanged</c> in the change tracker while the owned entry becomes Modified/Added/Deleted, so
/// the interceptor has to attribute that change back to the root.
/// </summary>
internal sealed class TestOwnedAuditableEntity : EntityInt32
{
    public const string SourceValue = "TestOwnedAuditableEntity";

    public string Name { get; set; } = string.Empty;

    public TestAddress? Address { get; set; }

    public override BaseIdentify GetSourceType() => new TestSourceIdentify(SourceValue);

    public override string GetOwner() => Id.ToString();

    public override object GetLogContent() => new { Id, Name, City = Address?.City };
}
