using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using System.Text.Json;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Auth;

namespace SenicBilling.Infrastructure.Data.Interceptors;

public class AuditInterceptor(IHttpContextAccessor httpContextAccessor) : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, 
        InterceptionResult<int> result, 
        CancellationToken cancellationToken = default)
    {
        var dbContext = eventData.Context;
        if (dbContext is null) return base.SavingChangesAsync(eventData, result, cancellationToken);

        var entries = dbContext.ChangeTracker.Entries()
            .Where(e => e.Entity is not AuditLog && 
                        e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .ToList();

        // In a support session the log names the operator, not the user the session acts as.
        var caller = httpContextAccessor.HttpContext?.User;
        var username = PlatformRoles.AuditActor(caller) ?? "System";
        var tenantIdClaim = httpContextAccessor.HttpContext?.User?.FindFirst("tenantId")?.Value;
        Guid.TryParse(tenantIdClaim, out var tenantId);
        var defaultTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

        foreach (var existingAuditEntry in dbContext.ChangeTracker.Entries<AuditLog>()
                     .Where(e => e.State == EntityState.Added && e.Entity.TenantId == Guid.Empty))
        {
            existingAuditEntry.Entity.TenantId = tenantId == Guid.Empty ? defaultTenantId : tenantId;
        }

        // The same for a row that a controller wrote itself with the session's user name.
        if (caller is not null && PlatformRoles.IsImpersonation(caller) && caller.Identity?.Name is { Length: > 0 } actedAs)
        {
            foreach (var written in dbContext.ChangeTracker.Entries<AuditLog>()
                         .Where(e => e.State == EntityState.Added && e.Entity.Username == actedAs))
            {
                written.Entity.Username = username;
            }
        }

        if (entries.Count == 0) return base.SavingChangesAsync(eventData, result, cancellationToken);
        
        if (tenantId == Guid.Empty)
        {
            // If no tenant context, try to infer from the first entity if it has a TenantId
            var firstEntity = entries.FirstOrDefault()?.Entity;
            if (firstEntity is not null)
            {
                var tenantIdProp = firstEntity.GetType().GetProperty("TenantId");
                if (tenantIdProp != null)
                {
                    var value = tenantIdProp.GetValue(firstEntity);
                    if (value is Guid guid)
                    {
                        tenantId = guid;
                    }
                }
            }
        }

        var auditLogs = new List<AuditLog>();

        foreach (var entry in entries)
        {
            var entityName = entry.Entity.GetType().Name;
            var action = entry.State.ToString();
            
            // Get primary key
            var primaryKey = entry.Properties.FirstOrDefault(p => p.Metadata.IsPrimaryKey());
            var entityId = primaryKey?.CurrentValue?.ToString() ?? "Unknown";

            var oldValues = entry.State == EntityState.Added ? null : GetOldValues(entry);
            var newValues = entry.State == EntityState.Deleted ? null : GetNewValues(entry);

            auditLogs.Add(new AuditLog
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId == Guid.Empty ? Guid.Parse("00000000-0000-0000-0000-000000000001") : tenantId, // Fallback for safety
                Username = username,
                Action = action,
                EntityName = entityName,
                EntityId = entityId,
                OldValues = oldValues != null ? JsonSerializer.Serialize(oldValues) : null,
                NewValues = newValues != null ? JsonSerializer.Serialize(newValues) : null,
                Timestamp = DateTime.UtcNow
            });
        }

        dbContext.Set<AuditLog>().AddRange(auditLogs);

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private static Dictionary<string, object?> GetOldValues(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry)
    {
        var result = new Dictionary<string, object?>();
        foreach (var prop in entry.Properties)
        {
            if (prop.IsModified || entry.State == EntityState.Deleted)
            {
                result[prop.Metadata.Name] = AuditSecrets.Value(prop.Metadata.Name, prop.OriginalValue);
            }
        }
        return result;
    }

    private static Dictionary<string, object?> GetNewValues(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry)
    {
        var result = new Dictionary<string, object?>();
        foreach (var prop in entry.Properties)
        {
            if (prop.IsModified || entry.State == EntityState.Added)
            {
                result[prop.Metadata.Name] = AuditSecrets.Value(prop.Metadata.Name, prop.CurrentValue);
            }
        }
        return result;
    }
}
