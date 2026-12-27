namespace NetworkOptimizer.Storage.Models;

/// <summary>One stored audit as a list shows it, without its findings or report data.</summary>
/// <param name="AuditDate">When it ran, in UTC.</param>
/// <param name="Critical">Critical issues found, acknowledged ones included.</param>
/// <param name="Recommended">Recommended issues found, acknowledged ones included.</param>
public sealed record StoredAudit(int Id, DateTime AuditDate, int Score, int Critical, int Recommended);
