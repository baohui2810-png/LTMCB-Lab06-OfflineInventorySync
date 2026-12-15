namespace OfflineInventory.Shared.Models;

public static class OperationTypes
{
    public const string StockIn = "STOCK_IN";
    public const string StockOut = "STOCK_OUT";
    public const string StockAdjust = "STOCK_ADJUST";
    public const string RenameProduct = "RENAME_PRODUCT";
    public const string CreateProduct = "CREATE_PRODUCT";

    public static bool IsStockMovement(string opType) =>
        opType is StockIn or StockOut or StockAdjust;
}

public static class PendingStates
{
    public const string Pending = "PENDING";
    public const string Conflict = "CONFLICT";
}

public static class ConflictStatuses
{
    public const string Pending = "PENDING";
    public const string ResolvedKeepServer = "RESOLVED_KEEP_SERVER";
    public const string ResolvedKeepLocal = "RESOLVED_KEEP_LOCAL";
    public const string ResolvedCustom = "RESOLVED_CUSTOM";
}

public static class ConflictResolutions
{
    public const string KeepServer = "KEEP_SERVER";
    public const string KeepLocal = "KEEP_LOCAL";
    public const string Custom = "CUSTOM";
}
