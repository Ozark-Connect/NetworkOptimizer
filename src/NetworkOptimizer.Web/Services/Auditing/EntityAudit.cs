using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Web.Services.Gates;

namespace NetworkOptimizer.Web.Services.Auditing;

/// <summary>Records which row a gated save changed, and each field's old and new value.</summary>
public static class EntityAudit
{
    /// <summary>
    /// Saves one tracked row and names it on the audit event, with { from, to } for each field that changed. A save that
    /// changes nothing writes no event. Every field's value is logged: never use it for a row that holds a secret.
    /// </summary>
    public static async Task SaveAuditedAsync<T>(
        this DbContext db, IAuditContext audit, T row, Func<T, string?> id, Func<T, string?> name) where T : class
    {
        var entry = db.Entry(row);
        var state = entry.State;
        // Read before the save: it makes the new values the original ones.
        var changes = entry.Properties
            .Where(p => !p.Metadata.IsPrimaryKey() && p.Metadata.Name is not ("CreatedAt" or "UpdatedAt"))
            .Select(p => (p.Metadata.Name,
                From: state == EntityState.Added ? null : p.OriginalValue,
                To: state == EntityState.Deleted ? null : p.CurrentValue))
            .Where(c => !Equals(c.From, c.To))
            .ToDictionary(c => c.Name, c => (object)new { from = c.From, to = c.To });

        await db.SaveChangesAsync();

        // After the save, with nothing awaited behind it: the audit context is shared by the whole circuit.
        if (changes.Count == 0)
        {
            audit.SuppressNoChange();
            return;
        }
        audit.SetTarget(id(row), name(row));
        audit.SetDetails(changes);
    }
}
