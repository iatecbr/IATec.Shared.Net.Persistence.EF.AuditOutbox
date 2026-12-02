using IATec.Shared.Domain.Identifies.Base;
using IATec.Shared.Domain.SeedWorks;

namespace IATec.Shared.Persistence.EF.AuditOutbox.Tests.Fakes;

/// <summary>
/// Auditable entity whose owner and log content do not depend on its database-generated key, so two
/// instances with the same <see cref="Name"/> produce byte-identical payloads (hence the same
/// <c>DedupKey</c>) even within one save.
/// </summary>
internal sealed class TestConstantAuditableEntity : EntityInt32
{
    public const string SourceValue = "TestConstantAuditableEntity";

    public string Name { get; set; } = string.Empty;

    public override BaseIdentify GetSourceType() => new TestSourceIdentify(SourceValue);

    public override string GetOwner() => "constant-owner";

    public override object GetLogContent() => new { Name };
}
