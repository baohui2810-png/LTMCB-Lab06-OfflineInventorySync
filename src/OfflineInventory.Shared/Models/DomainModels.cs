namespace OfflineInventory.Shared.Models;

public sealed class Product
{
    public string Sku { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public long NameVersion { get; set; } = 1;
    public string UpdatedAt { get; set; } = string.Empty;
    public string UpdatedBy { get; set; } = string.Empty;
}

public sealed class StockTransaction
{
    public string OpId { get; set; } = string.Empty;
    public long ServerSeq { get; set; }
    public string Sku { get; set; } = string.Empty;
    public string BranchId { get; set; } = string.Empty;
    public string OpType { get; set; } = string.Empty;
    public int QuantityDelta { get; set; }
    public string Note { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string ServerCommittedAt { get; set; } = string.Empty;
}

public sealed class PendingOperation
{
    public long LocalSeq { get; set; }
    public string OpId { get; set; } = string.Empty;
    public string BranchId { get; set; } = string.Empty;
    public string Sku { get; set; } = string.Empty;
    public string OpType { get; set; } = string.Empty;
    public int QuantityDelta { get; set; }
    public string NewName { get; set; } = string.Empty;
    public string OldName { get; set; } = string.Empty;
    public long BaseNameVersion { get; set; }
    public string Note { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string State { get; set; } = PendingStates.Pending;
}

public sealed class ConflictRecord
{
    public string ConflictId { get; set; } = string.Empty;
    public string OpId { get; set; } = string.Empty;
    public string Sku { get; set; } = string.Empty;
    public string BranchId { get; set; } = string.Empty;
    public long BaseVersion { get; set; }
    public long ServerVersion { get; set; }
    public string BaseName { get; set; } = string.Empty;
    public string LocalName { get; set; } = string.Empty;
    public string ServerName { get; set; } = string.Empty;
    public string ServerUpdatedBy { get; set; } = string.Empty;
    public string Status { get; set; } = ConflictStatuses.Pending;
    public string Resolution { get; set; } = string.Empty;
    public string ResolvedName { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = string.Empty;
    public string ResolvedAt { get; set; } = string.Empty;
}
