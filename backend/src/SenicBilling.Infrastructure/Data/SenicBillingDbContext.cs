using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using SenicBilling.Domain.Entities;

namespace SenicBilling.Infrastructure.Data;

/// <summary>
/// EF Core 10 DbContext for Senic Billing Next.
/// Configured with Fluent API for precise control over relationships, indexes, and constraints.
/// </summary>
public class SenicBillingDbContext(DbContextOptions<SenicBillingDbContext> options) : DbContext(options)
{
    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<Attachment> Attachments => Set<Attachment>();
    public DbSet<DocumentHeader> DocumentHeaders => Set<DocumentHeader>();
    public DbSet<DocumentLine> DocumentLines => Set<DocumentLine>();
    public DbSet<DocumentNumberSequence> DocumentNumberSequences => Set<DocumentNumberSequence>();
    public DbSet<AppUser> AppUsers => Set<AppUser>();
    public DbSet<PushSubscription> PushSubscriptions => Set<PushSubscription>();
    public DbSet<PaymentTransaction> PaymentTransactions => Set<PaymentTransaction>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<Permission> Permissions => Set<Permission>();
    public DbSet<RolePermission> RolePermissions => Set<RolePermission>();
    public DbSet<RecurringInvoice> RecurringInvoices => Set<RecurringInvoice>();
    public DbSet<SubscriptionPlan> SubscriptionPlans => Set<SubscriptionPlan>();
    public DbSet<TenantSubscription> TenantSubscriptions => Set<TenantSubscription>();
    public DbSet<GatewayChargeRecord> GatewayChargeRecords => Set<GatewayChargeRecord>();
    public DbSet<BillingInvoice> BillingInvoices => Set<BillingInvoice>();
    public DbSet<TenantUsageStat> TenantUsageStats => Set<TenantUsageStat>();
    public DbSet<ExpenseRecord> ExpenseRecords => Set<ExpenseRecord>();
    public DbSet<Vendor> Vendors => Set<Vendor>();
    public DbSet<PurchaseOrder> PurchaseOrders => Set<PurchaseOrder>();
    public DbSet<PurchaseOrderLine> PurchaseOrderLines => Set<PurchaseOrderLine>();
    public DbSet<Warehouse> Warehouses => Set<Warehouse>();
    public DbSet<ProductWarehouseStock> ProductWarehouseStocks => Set<ProductWarehouseStock>();
    public DbSet<StockMovement> StockMovements => Set<StockMovement>();
    public DbSet<ChartOfAccount> ChartOfAccounts => Set<ChartOfAccount>();
    public DbSet<JournalEntry> JournalEntries => Set<JournalEntry>();
    public DbSet<JournalEntryLine> JournalEntryLines => Set<JournalEntryLine>();
    public DbSet<BankStatementTransaction> BankStatementTransactions => Set<BankStatementTransaction>();
    public DbSet<AccountingPeriodLock> AccountingPeriodLocks => Set<AccountingPeriodLock>();
    public DbSet<PlatformAnnouncement> PlatformAnnouncements => Set<PlatformAnnouncement>();
    public DbSet<TenantEntitlement> TenantEntitlements => Set<TenantEntitlement>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        EndSessionsOfChangedUsers();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        EndSessionsOfChangedUsers();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>
    /// Gives a user a new <see cref="AppUser.SecurityStamp"/> when the user name, password, role or
    /// active flag changes. It is here so that no path can forget it. The stamp is random, not a counter, so two
    /// changes at the same time can never end with a stamp that some token already has.
    /// </summary>
    private void EndSessionsOfChangedUsers()
    {
        foreach (var entry in ChangeTracker.Entries<AppUser>().Where(e => e.State == EntityState.Modified).ToList())
        {
            if (HasChanged(entry.Property(u => u.Role)) ||
                HasChanged(entry.Property(u => u.IsActive)) ||
                HasChanged(entry.Property(u => u.Username)) ||
                (HasChanged(entry.Property(u => u.PasswordHash)) && !entry.Entity.KeepSessionsForHashUpgrade))
            {
                entry.Property(u => u.SecurityStamp).CurrentValue = Guid.NewGuid();
            }

            entry.Entity.KeepSessionsForHashUpgrade = false;
        }
    }

    private static bool HasChanged<T>(PropertyEntry<AppUser, T> property) =>
        property.IsModified && !EqualityComparer<T>.Default.Equals(property.OriginalValue, property.CurrentValue);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // ──────────────────────────────────────────────
        // Tenant Configuration
        // ──────────────────────────────────────────────
        modelBuilder.Entity<Tenant>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.CompanyName).IsRequired().HasMaxLength(200);
            entity.Property(e => e.TaxId).HasMaxLength(13);
            entity.Property(e => e.Address).HasMaxLength(500);
            entity.Property(e => e.Phone).HasMaxLength(50);
            entity.Property(e => e.Email).HasMaxLength(200);
            entity.Property(e => e.LogoUrl).HasMaxLength(500);
            entity.Property(e => e.BranchName).HasMaxLength(100);

            entity.HasIndex(e => e.TaxId).IsUnique().HasFilter("\"TaxId\" IS NOT NULL");
        });

        // ──────────────────────────────────────────────
        // Customer Configuration
        // ──────────────────────────────────────────────
        modelBuilder.Entity<Customer>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
            entity.Property(e => e.TaxId).HasMaxLength(13);
            entity.Property(e => e.Address).HasMaxLength(500);
            entity.Property(e => e.Phone).HasMaxLength(50);
            entity.Property(e => e.Email).HasMaxLength(200);
            entity.Property(e => e.ContactPerson).HasMaxLength(200);
            entity.Property(e => e.Notes).HasMaxLength(1000);

            // Tenant relationship (One-to-Many)
            entity.HasOne(e => e.Tenant)
                .WithMany(t => t.Customers)
                .HasForeignKey(e => e.TenantId)
                .OnDelete(DeleteBehavior.Restrict);

            // Index for fast search by name within a tenant
            entity.HasIndex(e => new { e.TenantId, e.Name });
            entity.HasIndex(e => new { e.TenantId, e.TaxId });
        });

        // ──────────────────────────────────────────────
        // Product Configuration
        // ──────────────────────────────────────────────
        modelBuilder.Entity<Product>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(300);
            entity.Property(e => e.Sku).HasMaxLength(50);
            entity.Property(e => e.Description).HasMaxLength(1000);
            entity.Property(e => e.Unit).IsRequired().HasMaxLength(50);
            entity.Property(e => e.Category).HasMaxLength(100);

            // Precise currency fields
            entity.Property(e => e.UnitPrice).HasPrecision(18, 4);
            entity.Property(e => e.CostPrice).HasPrecision(18, 4);
            entity.Property(e => e.StockQuantity).HasPrecision(18, 4);

            entity.HasOne(e => e.Tenant)
                .WithMany(t => t.Products)
                .HasForeignKey(e => e.TenantId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(e => new { e.TenantId, e.Sku }).IsUnique()
                .HasFilter("\"Sku\" IS NOT NULL");
            entity.HasIndex(e => new { e.TenantId, e.Name });
        });

        // ──────────────────────────────────────────────
        // DocumentHeader Configuration
        // ──────────────────────────────────────────────
        modelBuilder.Entity<DocumentHeader>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.DocumentNumber).IsRequired().HasMaxLength(30);
            entity.Property(e => e.CustomerName).HasMaxLength(200);
            entity.Property(e => e.CustomerAddress).HasMaxLength(500);
            entity.Property(e => e.CustomerTaxId).HasMaxLength(13);
            entity.Property(e => e.Notes).HasMaxLength(2000);
            entity.Property(e => e.CancellationReason).HasMaxLength(500);
            entity.Property(e => e.DeliveryStatus).HasMaxLength(50);
            entity.Property(e => e.CreatedBy).HasMaxLength(100);

            // Precise currency fields (18,4 for exact Thai Baht calculations)
            entity.Property(e => e.Subtotal).HasPrecision(18, 4);
            entity.Property(e => e.DiscountAmount).HasPrecision(18, 4);
            entity.Property(e => e.TotalBeforeVat).HasPrecision(18, 4);
            entity.Property(e => e.VatAmount).HasPrecision(18, 4);
            entity.Property(e => e.GrandTotal).HasPrecision(18, 4);
            entity.Property(e => e.VatRate).HasPrecision(5, 2);
            entity.Property(e => e.WhtRate).HasPrecision(5, 2);
            entity.Property(e => e.WhtAmount).HasPrecision(18, 4);

            // Enum conversions stored as string for readability
            entity.Property(e => e.DocumentType).HasConversion<string>().HasMaxLength(20);
            entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(20);
            entity.Property(e => e.VatMode).HasConversion<string>().HasMaxLength(20);
            entity.Property(e => e.CustomerApprovalStatus).HasConversion<string>().HasMaxLength(20);
            entity.Property(e => e.ApprovedByName).HasMaxLength(200);
            entity.Property(e => e.CustomerSignatureText).HasMaxLength(4000);
            entity.Property(e => e.CustomerApprovalComment).HasMaxLength(1000);

            // Relationships
            entity.HasOne(e => e.Tenant)
                .WithMany(t => t.Documents)
                .HasForeignKey(e => e.TenantId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Customer)
                .WithMany(c => c.Documents)
                .HasForeignKey(e => e.CustomerId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(e => e.ReferenceDocument)
                .WithMany()
                .HasForeignKey(e => e.ReferenceDocumentId)
                .OnDelete(DeleteBehavior.SetNull);

            // Indexes for common queries
            entity.HasIndex(e => new { e.TenantId, e.DocumentType, e.DocumentDate });
            entity.HasIndex(e => new { e.TenantId, e.DocumentNumber }).IsUnique();
            entity.HasIndex(e => new { e.TenantId, e.Status });
            entity.HasIndex(e => new { e.TenantId, e.ConvertedFromDocumentId })
                .HasFilter("\"ConvertedFromDocumentId\" IS NOT NULL");
        });

        // ──────────────────────────────────────────────
        // DocumentLine Configuration
        // ──────────────────────────────────────────────
        modelBuilder.Entity<DocumentLine>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Description).IsRequired().HasMaxLength(500);
            entity.Property(e => e.Unit).IsRequired().HasMaxLength(50);

            // Precise currency fields
            entity.Property(e => e.Quantity).HasPrecision(18, 4);
            entity.Property(e => e.UnitPrice).HasPrecision(18, 4);
            entity.Property(e => e.DiscountAmount).HasPrecision(18, 4);
            entity.Property(e => e.LineTotal).HasPrecision(18, 4);

            entity.HasOne(e => e.DocumentHeader)
                .WithMany(d => d.Lines)
                .HasForeignKey(e => e.DocumentHeaderId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Product)
                .WithMany()
                .HasForeignKey(e => e.ProductId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasIndex(e => new { e.DocumentHeaderId, e.SortOrder });
        });

        // ──────────────────────────────────────────────
        // Attachment Configuration
        // ──────────────────────────────────────────────
        modelBuilder.Entity<Attachment>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.FileName).IsRequired().HasMaxLength(255);
            entity.Property(e => e.OriginalFileName).IsRequired().HasMaxLength(255);
            entity.Property(e => e.ContentType).HasMaxLength(100);
            entity.Property(e => e.ObjectKey).IsRequired().HasMaxLength(1000);
            entity.Property(e => e.UploadedBy).HasMaxLength(100);

            entity.HasOne(e => e.Document)
                .WithMany(d => d.Attachments)
                .HasForeignKey(e => e.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ──────────────────────────────────────────────
        // DocumentNumberSequence Configuration
        // ──────────────────────────────────────────────
        modelBuilder.Entity<DocumentNumberSequence>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.YearMonth).IsRequired().HasMaxLength(6);
            entity.Property(e => e.DocumentType).HasConversion<string>().HasMaxLength(20);

            // CRITICAL: Concurrency token to prevent race conditions
            entity.Property(e => e.RowVersion).IsRowVersion();

            // CRITICAL: Unique composite index ensures one sequence per tenant/type/month
            entity.HasIndex(e => new { e.TenantId, e.DocumentType, e.YearMonth })
                .IsUnique();

            entity.HasOne(e => e.Tenant)
                .WithMany(t => t.NumberSequences)
                .HasForeignKey(e => e.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // ──────────────────────────────────────────────
        // AppUser Configuration
        // ──────────────────────────────────────────────
        modelBuilder.Entity<AppUser>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Username).IsRequired().HasMaxLength(100);
            entity.Property(e => e.DisplayName).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Email).HasMaxLength(200);
            entity.Property(e => e.PasswordHash).IsRequired().HasMaxLength(500);
            entity.Property(e => e.Role).IsRequired().HasMaxLength(50);

            entity.HasOne(e => e.Tenant)
                .WithMany(t => t.Users)
                .HasForeignKey(e => e.TenantId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.Ignore(e => e.KeepSessionsForHashUpgrade);

            // Unique username per tenant
            entity.HasIndex(e => new { e.TenantId, e.Username }).IsUnique();
        });

        // ──────────────────────────────────────────────
        // PushSubscription Configuration
        // ──────────────────────────────────────────────
        modelBuilder.Entity<PushSubscription>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Endpoint).IsRequired().HasMaxLength(1000);
            entity.Property(e => e.P256dh).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Auth).IsRequired().HasMaxLength(200);

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            // Avoid duplicate endpoints
            entity.HasIndex(e => e.Endpoint).IsUnique();
        });

        // ──────────────────────────────────────────────
        // PaymentTransaction Configuration
        // ──────────────────────────────────────────────
        modelBuilder.Entity<PaymentTransaction>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Amount).HasColumnType("decimal(18,4)");

            entity.HasOne(e => e.Tenant)
                .WithMany()
                .HasForeignKey(e => e.TenantId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Document)
                .WithMany()
                .HasForeignKey(e => e.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ──────────────────────────────────────────────
        // AuditLog Configuration
        // ──────────────────────────────────────────────
        modelBuilder.Entity<AuditLog>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Username).HasMaxLength(100);
            entity.Property(e => e.Action).IsRequired().HasMaxLength(50);
            entity.Property(e => e.EntityName).IsRequired().HasMaxLength(100);
            entity.Property(e => e.EntityId).IsRequired().HasMaxLength(100);

            entity.HasOne(e => e.Tenant)
                .WithMany()
                .HasForeignKey(e => e.TenantId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(e => new { e.TenantId, e.EntityName, e.EntityId });
            entity.HasIndex(e => new { e.TenantId, e.Timestamp });
        });

        // ──────────────────────────────────────────────
        // Permission Configuration
        // ──────────────────────────────────────────────
        modelBuilder.Entity<Permission>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Description).HasMaxLength(500);
            entity.Property(e => e.Category).HasMaxLength(100);
            entity.HasIndex(e => e.Name).IsUnique();
        });

        // ──────────────────────────────────────────────
        // RolePermission Configuration
        // ──────────────────────────────────────────────
        modelBuilder.Entity<RolePermission>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.RoleName).IsRequired().HasMaxLength(50);

            entity.HasOne(e => e.Tenant)
                .WithMany()
                .HasForeignKey(e => e.TenantId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Permission)
                .WithMany()
                .HasForeignKey(e => e.PermissionId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(e => new { e.TenantId, e.RoleName, e.PermissionId }).IsUnique();
        });

        // ──────────────────────────────────────────────
        // RecurringInvoice Configuration
        // ──────────────────────────────────────────────
        modelBuilder.Entity<RecurringInvoice>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Frequency).IsRequired().HasMaxLength(50);

            entity.HasOne(e => e.Tenant)
                .WithMany()
                .HasForeignKey(e => e.TenantId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.SourceDocument)
                .WithMany()
                .HasForeignKey(e => e.SourceDocumentId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(e => new { e.TenantId, e.IsActive, e.NextRunDate });
        });

        // ──────────────────────────────────────────────
        // SaaS Subscription Configurations
        // ──────────────────────────────────────────────
        modelBuilder.Entity<SubscriptionPlan>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(100);
            entity.Property(e => e.MonthlyPrice).HasPrecision(18, 4);
            entity.Property(e => e.YearlyPrice).HasPrecision(18, 4);
        });

        modelBuilder.Entity<TenantSubscription>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.BillingCycle).HasMaxLength(50);
            entity.Property(e => e.Status).HasMaxLength(50);

            entity.HasOne(e => e.Tenant)
                .WithMany(t => t.Subscriptions)
                .HasForeignKey(e => e.TenantId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Plan)
                .WithMany()
                .HasForeignKey(e => e.PlanId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // The charge id is the primary key: the database accepts each paid charge only once.
        modelBuilder.Entity<GatewayChargeRecord>(entity =>
        {
            entity.HasKey(e => e.ChargeId);
            entity.Property(e => e.ChargeId).HasMaxLength(100);
            entity.Property(e => e.Purpose).IsRequired().HasMaxLength(20);
            entity.Property(e => e.Currency).IsRequired().HasMaxLength(10);
            entity.Property(e => e.Outcome).IsRequired().HasMaxLength(20);
            entity.Property(e => e.ReviewReason).HasMaxLength(50);
            entity.Property(e => e.Source).IsRequired().HasMaxLength(50);
            entity.Property(e => e.ResolvedBy).HasMaxLength(100);
            entity.HasIndex(e => new { e.Outcome, e.RecordedAt });
            entity.HasIndex(e => e.TenantSubscriptionId);
            entity.HasIndex(e => e.DocumentId);
        });

        modelBuilder.Entity<BillingInvoice>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.InvoiceNumber).IsRequired().HasMaxLength(50);
            entity.Property(e => e.Amount).HasPrecision(18, 4);
            entity.Property(e => e.Status).HasMaxLength(50);
            entity.Property(e => e.PaymentGatewayRef).HasMaxLength(200);

            entity.HasOne(e => e.Tenant)
                .WithMany(t => t.BillingInvoices)
                .HasForeignKey(e => e.TenantId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TenantUsageStat>(entity =>
        {
            entity.HasKey(e => new { e.TenantId, e.YearMonth });
            entity.Property(e => e.YearMonth).IsRequired().HasMaxLength(20);

            entity.HasOne(e => e.Tenant)
                .WithMany(t => t.UsageStats)
                .HasForeignKey(e => e.TenantId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Add CurrentPlan relationship in Tenant
        modelBuilder.Entity<Tenant>(entity =>
        {
            entity.HasOne(e => e.CurrentPlan)
                .WithMany()
                .HasForeignKey(e => e.CurrentPlanId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.Property(e => e.SubscriptionStatus).HasMaxLength(50);
            entity.Property(e => e.LineChannelAccessToken).HasMaxLength(500);
            entity.Property(e => e.LineChannelSecret).HasMaxLength(200);
            entity.Property(e => e.LineDefaultTargetId).HasMaxLength(100);
        });

        // ──────────────────────────────────────────────
        // ExpenseRecord (ใบสำคัญจ่าย / ภาษีซื้อ / หัก ณ ที่จ่าย)
        // ──────────────────────────────────────────────
        modelBuilder.Entity<ExpenseRecord>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.VoucherNumber).IsRequired().HasMaxLength(30);
            entity.Property(e => e.TaxInvoiceNumber).HasMaxLength(50);
            entity.Property(e => e.VendorName).IsRequired().HasMaxLength(200);
            entity.Property(e => e.VendorTaxId).HasMaxLength(13);
            entity.Property(e => e.VendorBranch).HasMaxLength(50);
            entity.Property(e => e.VendorAddress).HasMaxLength(500);
            entity.Property(e => e.Description).IsRequired().HasMaxLength(1000);
            entity.Property(e => e.IncomeTypeDescription).HasMaxLength(200);
            entity.Property(e => e.AttachmentUrl).HasMaxLength(1000);
            entity.Property(e => e.Notes).HasMaxLength(2000);
            entity.Property(e => e.CancellationReason).HasMaxLength(500);
            entity.Property(e => e.CreatedBy).HasMaxLength(100);

            entity.Property(e => e.Subtotal).HasPrecision(18, 4);
            entity.Property(e => e.DiscountAmount).HasPrecision(18, 4);
            entity.Property(e => e.TotalBeforeVat).HasPrecision(18, 4);
            entity.Property(e => e.VatAmount).HasPrecision(18, 4);
            entity.Property(e => e.GrandTotal).HasPrecision(18, 4);
            entity.Property(e => e.WhtAmount).HasPrecision(18, 4);
            entity.Property(e => e.NetPaidAmount).HasPrecision(18, 4);
            entity.Property(e => e.VatRate).HasPrecision(5, 2);
            entity.Property(e => e.WhtRate).HasPrecision(5, 2);

            entity.Property(e => e.Category).HasConversion<string>().HasMaxLength(30);
            entity.Property(e => e.PndType).HasConversion<string>().HasMaxLength(10);
            entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(20);
            entity.Property(e => e.VatMode).HasConversion<string>().HasMaxLength(20);

            entity.HasOne(e => e.Tenant)
                .WithMany()
                .HasForeignKey(e => e.TenantId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(e => new { e.TenantId, e.VoucherNumber }).IsUnique();
            entity.HasIndex(e => new { e.TenantId, e.ExpenseDate });
            entity.HasIndex(e => new { e.TenantId, e.Status });
        });

        // ──────────────────────────────────────────────
        // Phase 10: Vendor, PurchaseOrder, Warehouse & Accounting
        // ──────────────────────────────────────────────
        modelBuilder.Entity<Vendor>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
            entity.Property(e => e.TaxId).HasMaxLength(13);
            entity.Property(e => e.Branch).HasMaxLength(50);
            entity.Property(e => e.Address).HasMaxLength(500);
            entity.Property(e => e.Phone).HasMaxLength(50);
            entity.Property(e => e.Email).HasMaxLength(200);
            entity.Property(e => e.ContactPerson).HasMaxLength(200);
            entity.Property(e => e.Notes).HasMaxLength(1000);
            entity.Property(e => e.DefaultWhtRate).HasPrecision(5, 2);
            entity.Property(e => e.DefaultPndType).HasConversion<string>().HasMaxLength(10);
            entity.HasOne(e => e.Tenant).WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(e => new { e.TenantId, e.Name });
        });

        modelBuilder.Entity<PurchaseOrder>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.PoNumber).IsRequired().HasMaxLength(30);
            entity.Property(e => e.VendorName).IsRequired().HasMaxLength(200);
            entity.Property(e => e.VendorTaxId).HasMaxLength(13);
            entity.Property(e => e.VendorBranch).HasMaxLength(50);
            entity.Property(e => e.VendorAddress).HasMaxLength(500);
            entity.Property(e => e.Notes).HasMaxLength(2000);
            entity.Property(e => e.CancellationReason).HasMaxLength(500);
            entity.Property(e => e.CreatedBy).HasMaxLength(100);
            entity.Property(e => e.Subtotal).HasPrecision(18, 4);
            entity.Property(e => e.DiscountAmount).HasPrecision(18, 4);
            entity.Property(e => e.TotalBeforeVat).HasPrecision(18, 4);
            entity.Property(e => e.VatAmount).HasPrecision(18, 4);
            entity.Property(e => e.GrandTotal).HasPrecision(18, 4);
            entity.Property(e => e.VatRate).HasPrecision(5, 2);
            entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(30);
            entity.Property(e => e.VatMode).HasConversion<string>().HasMaxLength(20);
            entity.HasOne(e => e.Tenant).WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Vendor).WithMany().HasForeignKey(e => e.VendorId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(e => e.Warehouse).WithMany().HasForeignKey(e => e.WarehouseId).OnDelete(DeleteBehavior.SetNull);
            entity.HasIndex(e => new { e.TenantId, e.PoNumber }).IsUnique();
        });

        modelBuilder.Entity<PurchaseOrderLine>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Description).IsRequired().HasMaxLength(500);
            entity.Property(e => e.Unit).IsRequired().HasMaxLength(50);
            entity.Property(e => e.Quantity).HasPrecision(18, 4);
            entity.Property(e => e.ReceivedQuantity).HasPrecision(18, 4);
            entity.Property(e => e.UnitPrice).HasPrecision(18, 4);
            entity.Property(e => e.DiscountAmount).HasPrecision(18, 4);
            entity.Property(e => e.LineTotal).HasPrecision(18, 4);
            entity.HasOne(e => e.PurchaseOrder).WithMany(p => p.Lines).HasForeignKey(e => e.PurchaseOrderId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Product).WithMany().HasForeignKey(e => e.ProductId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<Warehouse>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Code).IsRequired().HasMaxLength(30);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Address).HasMaxLength(500);
            entity.HasOne(e => e.Tenant).WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(e => new { e.TenantId, e.Code }).IsUnique();
        });

        modelBuilder.Entity<ProductWarehouseStock>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Quantity).HasPrecision(18, 4);
            entity.Property(e => e.ReorderLevel).HasPrecision(18, 4);
            entity.HasOne(e => e.Product).WithMany().HasForeignKey(e => e.ProductId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Warehouse).WithMany(w => w.Stocks).HasForeignKey(e => e.WarehouseId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(e => new { e.TenantId, e.ProductId, e.WarehouseId }).IsUnique();
        });

        modelBuilder.Entity<StockMovement>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.MovementType).HasConversion<string>().HasMaxLength(30);
            entity.Property(e => e.QuantityDelta).HasPrecision(18, 4);
            entity.Property(e => e.BalanceAfter).HasPrecision(18, 4);
            entity.Property(e => e.ReferenceNumber).HasMaxLength(50);
            entity.Property(e => e.Notes).HasMaxLength(500);
            entity.Property(e => e.CreatedBy).HasMaxLength(100);
            entity.HasOne(e => e.Product).WithMany().HasForeignKey(e => e.ProductId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Warehouse).WithMany().HasForeignKey(e => e.WarehouseId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(e => new { e.TenantId, e.CreatedAt });
        });

        modelBuilder.Entity<ChartOfAccount>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Code).IsRequired().HasMaxLength(20);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(200);
            entity.Property(e => e.AccountType).HasConversion<string>().HasMaxLength(20);
            entity.HasOne(e => e.Tenant).WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(e => new { e.TenantId, e.Code }).IsUnique();
        });

        modelBuilder.Entity<JournalEntry>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.JournalNumber).IsRequired().HasMaxLength(30);
            entity.Property(e => e.Description).IsRequired().HasMaxLength(500);
            entity.Property(e => e.SourceType).HasConversion<string>().HasMaxLength(30);
            entity.Property(e => e.SourceNumber).HasMaxLength(50);
            entity.Property(e => e.CreatedBy).HasMaxLength(100);
            entity.HasOne(e => e.Tenant).WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(e => new { e.TenantId, e.JournalNumber }).IsUnique();
            entity.HasIndex(e => new { e.TenantId, e.EntryDate });
        });

        modelBuilder.Entity<JournalEntryLine>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Debit).HasPrecision(18, 4);
            entity.Property(e => e.Credit).HasPrecision(18, 4);
            entity.Property(e => e.Memo).HasMaxLength(300);
            entity.HasOne(e => e.JournalEntry).WithMany(j => j.Lines).HasForeignKey(e => e.JournalEntryId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Account).WithMany().HasForeignKey(e => e.AccountId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AccountingPeriodLock>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.LockedBy).HasMaxLength(100);
            entity.Property(e => e.UnlockedBy).HasMaxLength(100);
            entity.Property(e => e.Notes).HasMaxLength(500);
            entity.HasOne(e => e.Tenant).WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(e => new { e.TenantId, e.Year, e.Month }).IsUnique();
        });

        modelBuilder.Entity<BankStatementTransaction>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.BankName).HasMaxLength(100);
            entity.Property(e => e.AccountNumber).HasMaxLength(50);
            entity.Property(e => e.ReferenceNo).HasMaxLength(100);
            entity.Property(e => e.Description).IsRequired().HasMaxLength(500);
            entity.Property(e => e.CounterpartyName).HasMaxLength(200);
            entity.Property(e => e.DepositAmount).HasPrecision(18, 4);
            entity.Property(e => e.WithdrawalAmount).HasPrecision(18, 4);
            entity.Property(e => e.Balance).HasPrecision(18, 4);
            entity.Property(e => e.MatchStatus).HasConversion<string>().HasMaxLength(20);
            entity.Property(e => e.MatchedDocumentNumber).HasMaxLength(50);
            entity.Property(e => e.MatchedExpenseNumber).HasMaxLength(50);
            entity.Property(e => e.MatchedBy).HasMaxLength(100);
            entity.HasOne(e => e.Tenant).WithMany().HasForeignKey(e => e.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(e => new { e.TenantId, e.TransactionDate });
            entity.HasIndex(e => new { e.TenantId, e.MatchStatus });
        });

        modelBuilder.Entity<PlatformAnnouncement>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Title).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Message).IsRequired().HasMaxLength(2000);
            entity.Property(e => e.Severity).IsRequired().HasMaxLength(20);
            entity.Property(e => e.CreatedBy).HasMaxLength(100);
            // Rows made before the platform integration are the product's own: Local, everyone.
            entity.Property(e => e.Source).IsRequired().HasMaxLength(20).HasDefaultValue(AnnouncementSource.Local);
            // Two platform pushes for the same announcement: the later save fails and re-applies the version rule.
            entity.Property(e => e.PlatformVersion).IsConcurrencyToken();
            entity.Property(e => e.AudiencePlanCodes).IsRequired().HasDefaultValueSql("'{}'");
            entity.Property(e => e.AudienceTenantIds).IsRequired().HasDefaultValueSql("'{}'");
            entity.HasIndex(e => new { e.IsActive, e.StartsAt, e.EndsAt });
            entity.HasIndex(e => new { e.Source, e.StartsAt });
        });

        // ──────────────────────────────────────────────
        // TenantEntitlement (snapshot pushed by senic-tenants-platform, one row per tenant)
        // ──────────────────────────────────────────────
        modelBuilder.Entity<TenantEntitlement>(entity =>
        {
            entity.HasKey(e => e.TenantId);
            entity.Property(e => e.Version).IsConcurrencyToken();
            entity.Property(e => e.Status).IsRequired().HasMaxLength(20);
            entity.Property(e => e.PlanCode).IsRequired().HasMaxLength(50);
            entity.Property(e => e.PlanName).IsRequired().HasMaxLength(200);
            entity.Property(e => e.LimitsJson).IsRequired().HasColumnName("Limits").HasColumnType("jsonb");
            entity.Property(e => e.FeaturesJson).IsRequired().HasColumnName("Features").HasColumnType("jsonb");

            entity.HasOne(e => e.Tenant)
                .WithOne()
                .HasForeignKey<TenantEntitlement>(e => e.TenantId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ──────────────────────────────────────────────
        // Data Seeding (Default Admin & Tenant)
        // ──────────────────────────────────────────────
        var defaultTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        
        modelBuilder.Entity<Tenant>().HasData(new Tenant
        {
            Id = defaultTenantId,
            CompanyName = "Senic Corporation",
            TaxId = "0105560000000",
            IsActive = true,
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        });

        modelBuilder.Entity<AppUser>().HasData(new AppUser
        {
            Id = Guid.Parse("00000000-0000-0000-0000-000000000002"),
            TenantId = defaultTenantId,
            Username = "admin",
            DisplayName = "System Admin",
            Email = "admin@senic.local",
            // Never change this row or its hash: EF would reset or delete the live account.
            // SeededOwnerAdmin decides whether it can sign in.
            PasswordHash = "JAvlGPq9JyTdtvBO6x2llnRI1+gxwIyPqCKAn3THIKk=",
            Role = "Admin",
            IsActive = true,
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        });

        // Seed Permissions
        var permissions = new[]
        {
            new { Id = Guid.Parse("10000000-0000-0000-0000-000000000001"), Name = "Documents.View", Description = "ดูเอกสาร", Category = "Documents" },
            new { Id = Guid.Parse("10000000-0000-0000-0000-000000000002"), Name = "Documents.Create", Description = "สร้างเอกสาร", Category = "Documents" },
            new { Id = Guid.Parse("10000000-0000-0000-0000-000000000003"), Name = "Documents.Edit", Description = "แก้ไขเอกสาร", Category = "Documents" },
            new { Id = Guid.Parse("10000000-0000-0000-0000-000000000004"), Name = "Documents.Delete", Description = "ลบเอกสาร", Category = "Documents" },
            new { Id = Guid.Parse("20000000-0000-0000-0000-000000000001"), Name = "Customers.Manage", Description = "จัดการลูกค้า", Category = "Customers" },
            new { Id = Guid.Parse("30000000-0000-0000-0000-000000000001"), Name = "Products.Manage", Description = "จัดการสินค้า/บริการ", Category = "Products" },
            new { Id = Guid.Parse("40000000-0000-0000-0000-000000000001"), Name = "Settings.Manage", Description = "ตั้งค่าระบบ", Category = "Settings" },
            new { Id = Guid.Parse("50000000-0000-0000-0000-000000000001"), Name = "Users.Manage", Description = "จัดการผู้ใช้งานและสิทธิ์", Category = "Users" },
            new { Id = Guid.Parse("60000000-0000-0000-0000-000000000001"), Name = "Reports.View", Description = "ดูรายงาน", Category = "Reports" }
        };

        modelBuilder.Entity<Permission>().HasData(
            permissions.Select(p => new Permission { Id = p.Id, Name = p.Name, Description = p.Description, Category = p.Category }).ToArray()
        );

        // Seed RolePermissions for Admin
        var adminRolePermissions = permissions.Select((p, index) => new RolePermission
        {
            Id = Guid.Parse($"70000000-0000-0000-0000-{(index + 1).ToString().PadLeft(12, '0')}"),
            TenantId = defaultTenantId,
            RoleName = "Admin",
            PermissionId = p.Id
        }).ToArray();

        modelBuilder.Entity<RolePermission>().HasData(adminRolePermissions);
    }
}
