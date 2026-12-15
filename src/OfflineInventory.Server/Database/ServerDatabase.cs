using System.Data.SQLite;
using System.Text.Json;
using OfflineInventory.Shared.Models;
using OfflineInventory.Shared.Protocol;

namespace OfflineInventory.Server.Database;

public sealed record SubmitOpOutcome(
    OpAckPayload? Ack,
    OpConflictPayload? Conflict,
    SyncEventItem? BroadcastEvent);

public sealed record ResolveConflictOutcome(
    ResolveConflictAckPayload Ack,
    SyncEventItem? BroadcastEvent);

public sealed class ServerDatabase
{
    private readonly string _connectionString;
    private readonly object _writeLock = new();

    public string DbPath { get; }

    public ServerDatabase(string dbPath)
    {
        DbPath = Path.GetFullPath(dbPath);
        string? dir = Path.GetDirectoryName(DbPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = $"Data Source={DbPath};Version=3;Journal Mode=Wal;Synchronous=Full;BusyTimeout=5000;";
        InitializeSchemaAndSeed();
    }

    private SQLiteConnection OpenConnection()
    {
        var conn = new SQLiteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void InitializeSchemaAndSeed()
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS Products (
                    Sku TEXT PRIMARY KEY,
                    Name TEXT NOT NULL,
                    Quantity INTEGER NOT NULL,
                    NameVersion INTEGER NOT NULL DEFAULT 1,
                    UpdatedAt TEXT NOT NULL,
                    UpdatedBy TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS EventLog (
                    ServerSeq INTEGER PRIMARY KEY AUTOINCREMENT,
                    OpId TEXT NOT NULL,
                    EventType TEXT NOT NULL,
                    Sku TEXT NOT NULL,
                    BranchId TEXT NOT NULL,
                    PayloadJson TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS IX_EventLog_OpId ON EventLog(OpId);

                CREATE TABLE IF NOT EXISTS StockTransactions (
                    OpId TEXT PRIMARY KEY,
                    ServerSeq INTEGER NOT NULL UNIQUE,
                    Sku TEXT NOT NULL,
                    BranchId TEXT NOT NULL,
                    OpType TEXT NOT NULL,
                    QuantityDelta INTEGER NOT NULL,
                    Note TEXT NOT NULL DEFAULT '',
                    CreatedAt TEXT NOT NULL,
                    ServerCommittedAt TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS IX_StockTransactions_Sku ON StockTransactions(Sku);
                CREATE INDEX IF NOT EXISTS IX_StockTransactions_Branch ON StockTransactions(BranchId);

                CREATE TABLE IF NOT EXISTS ConflictLogs (
                    ConflictId TEXT PRIMARY KEY,
                    OpId TEXT NOT NULL UNIQUE,
                    Sku TEXT NOT NULL,
                    BranchId TEXT NOT NULL,
                    BaseVersion INTEGER NOT NULL,
                    ServerVersion INTEGER NOT NULL,
                    BaseName TEXT NOT NULL,
                    LocalName TEXT NOT NULL,
                    ServerName TEXT NOT NULL,
                    ServerUpdatedBy TEXT NOT NULL,
                    Status TEXT NOT NULL,
                    Resolution TEXT NOT NULL DEFAULT '',
                    ResolvedName TEXT NOT NULL DEFAULT '',
                    CreatedAt TEXT NOT NULL,
                    ResolvedAt TEXT NOT NULL DEFAULT ''
                );

                CREATE TABLE IF NOT EXISTS ProcessedOps (
                    OpId TEXT PRIMARY KEY,
                    ServerSeq INTEGER NOT NULL,
                    ResultType TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL
                );
                """;
            cmd.ExecuteNonQuery();

            using var countCmd = conn.CreateCommand();
            countCmd.CommandText = "SELECT COUNT(*) FROM Products;";
            long existingCount = Convert.ToInt64(countCmd.ExecuteScalar());
            if (existingCount == 0)
            {
                SeedDefaultProductsInternal(conn);
            }
        }
    }

    public void ResetToSampleData()
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var clearCmd = conn.CreateCommand();
            clearCmd.Transaction = tx;
            clearCmd.CommandText = """
                DELETE FROM StockTransactions;
                DELETE FROM ConflictLogs;
                DELETE FROM ProcessedOps;
                DELETE FROM EventLog;
                DELETE FROM Products;
                DELETE FROM sqlite_sequence WHERE name = 'EventLog';
                """;
            clearCmd.ExecuteNonQuery();
            tx.Commit();

            SeedDefaultProductsInternal(conn);
        }
    }

    private static void SeedDefaultProductsInternal(SQLiteConnection conn)
    {
        string now = DateTime.UtcNow.ToString("O");
        var seedItems = new (string Sku, string Name, int Qty)[]
        {
            ("SKU-100", "But bi", 50),
            ("SKU-101", "Vo 200 trang Campus", 120),
            ("SKU-102", "Thuoc ke 20cm", 80),
            ("SKU-103", "But chi 2B Staedtler", 65),
            ("SKU-104", "Tay gom Pentel", 90)
        };

        using var tx = conn.BeginTransaction();
        foreach (var item in seedItems)
        {
            using var insertProd = conn.CreateCommand();
            insertProd.Transaction = tx;
            insertProd.CommandText = """
                INSERT INTO Products (Sku, Name, Quantity, NameVersion, UpdatedAt, UpdatedBy)
                VALUES (@sku, @name, @qty, 1, @now, 'SERVER-INIT');
                """;
            insertProd.Parameters.AddWithValue("@sku", item.Sku);
            insertProd.Parameters.AddWithValue("@name", item.Name);
            insertProd.Parameters.AddWithValue("@qty", item.Qty);
            insertProd.Parameters.AddWithValue("@now", now);
            insertProd.ExecuteNonQuery();

            var productSnapshot = new Product
            {
                Sku = item.Sku,
                Name = item.Name,
                Quantity = item.Qty,
                NameVersion = 1,
                UpdatedAt = now,
                UpdatedBy = "SERVER-INIT"
            };

            var eventItem = new SyncEventItem
            {
                OpId = $"SEED-{item.Sku}",
                EventType = OperationTypes.CreateProduct,
                Sku = item.Sku,
                BranchId = "SERVER-INIT",
                ProductSnapshot = productSnapshot,
                CreatedAt = now
            };

            InsertEventLog(conn, tx, eventItem);
        }

        tx.Commit();
    }

    public long GetLatestServerSeq()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(ServerSeq), 0) FROM EventLog;";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public FullSnapshotPayload GetFullSnapshot()
    {
        // WAL mode allows concurrent snapshot reads without blocking active writers.
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        long snapshotSeq;
        using (var seqCmd = conn.CreateCommand())
        {
            seqCmd.Transaction = tx;
            seqCmd.CommandText = "SELECT COALESCE(MAX(ServerSeq), 0) FROM EventLog;";
            snapshotSeq = Convert.ToInt64(seqCmd.ExecuteScalar());
        }

        var products = ReadAllProducts(conn, tx);
        var transactions = ReadAllTransactions(conn, tx);
        var conflicts = ReadAllConflicts(conn, tx);

        tx.Commit();

        return new FullSnapshotPayload
        {
            SnapshotSeq = snapshotSeq,
            Products = products,
            Transactions = transactions,
            Conflicts = conflicts
        };
    }

    public SyncEventsPayload GetEventsSince(long sinceServerSeq)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        var events = new List<SyncEventItem>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT ServerSeq, PayloadJson
                FROM EventLog
                WHERE ServerSeq > @since
                ORDER BY ServerSeq ASC;
                """;
            cmd.Parameters.AddWithValue("@since", sinceServerSeq);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                long seq = reader.GetInt64(0);
                string json = reader.GetString(1);
                var item = JsonSerializer.Deserialize<SyncEventItem>(json, ProtocolJson.Options);
                if (item != null)
                {
                    item.ServerSeq = seq;
                    events.Add(item);
                }
            }
        }

        long latestSeq = sinceServerSeq;
        using (var maxCmd = conn.CreateCommand())
        {
            maxCmd.Transaction = tx;
            maxCmd.CommandText = "SELECT COALESCE(MAX(ServerSeq), 0) FROM EventLog;";
            latestSeq = Convert.ToInt64(maxCmd.ExecuteScalar());
        }

        tx.Commit();

        return new SyncEventsPayload
        {
            LatestServerSeq = latestSeq,
            Events = events
        };
    }

    public SubmitOpOutcome SubmitOperation(SubmitOpPayload op)
    {
        if (string.IsNullOrWhiteSpace(op.OpId))
            throw new ArgumentException("OpId is required.");
        if (string.IsNullOrWhiteSpace(op.Sku))
            throw new ArgumentException("Sku is required.");
        if (string.IsNullOrWhiteSpace(op.BranchId))
            throw new ArgumentException("BranchId is required.");

        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            string now = DateTime.UtcNow.ToString("O");

            // 1. Idempotency check (D5: safe retry after mid-sync network drop)
            var existingProcessed = GetProcessedOp(conn, tx, op.OpId);
            if (existingProcessed != null)
            {
                if (existingProcessed.Value.ResultType == "CONFLICT")
                {
                    var existingConflict = GetConflictByOpId(conn, tx, op.OpId);
                    var currentProd = GetProduct(conn, tx, op.Sku);
                    tx.Commit();

                    if (existingConflict != null && existingConflict.Status == ConflictStatuses.Pending)
                    {
                        return new SubmitOpOutcome(
                            Ack: null,
                            Conflict: new OpConflictPayload
                            {
                                OpId = op.OpId,
                                Conflict = existingConflict,
                                CurrentProduct = currentProd
                            },
                            BroadcastEvent: null);
                    }

                    return new SubmitOpOutcome(
                        Ack: new OpAckPayload
                        {
                            OpId = op.OpId,
                            Accepted = true,
                            Duplicate = true,
                            ServerSeq = existingProcessed.Value.ServerSeq,
                            Message = "Conflict already resolved earlier (idempotent ACK).",
                            ProductSnapshot = currentProd
                        },
                        Conflict: null,
                        BroadcastEvent: null);
                }
                else
                {
                    var currentProd = GetProduct(conn, tx, op.Sku);
                    var existingTx = GetTransactionByOpId(conn, tx, op.OpId);
                    tx.Commit();

                    return new SubmitOpOutcome(
                        Ack: new OpAckPayload
                        {
                            OpId = op.OpId,
                            Accepted = true,
                            Duplicate = true,
                            ServerSeq = existingProcessed.Value.ServerSeq,
                            Message = "Duplicate OpId ignored (idempotent ACK).",
                            ProductSnapshot = currentProd,
                            Transaction = existingTx
                        },
                        Conflict: null,
                        BroadcastEvent: null);
                }
            }

            // 2. Process by operation type
            if (OperationTypes.IsStockMovement(op.OpType))
            {
                var product = GetProduct(conn, tx, op.Sku);
                if (product == null)
                {
                    tx.Rollback();
                    return new SubmitOpOutcome(
                        Ack: new OpAckPayload
                        {
                            OpId = op.OpId,
                            Accepted = false,
                            Message = $"Khong tim thay mat hang {op.Sku}."
                        },
                        Conflict: null,
                        BroadcastEvent: null);
                }

                // Commutative delta update (D3: Quantity = Quantity + Delta)
                product.Quantity += op.QuantityDelta;
                product.UpdatedAt = now;
                product.UpdatedBy = op.BranchId;

                UpdateProduct(conn, tx, product);

                var stockTx = new StockTransaction
                {
                    OpId = op.OpId,
                    Sku = op.Sku,
                    BranchId = op.BranchId,
                    OpType = op.OpType,
                    QuantityDelta = op.QuantityDelta,
                    Note = op.Note ?? string.Empty,
                    CreatedAt = string.IsNullOrWhiteSpace(op.CreatedAt) ? now : op.CreatedAt,
                    ServerCommittedAt = now
                };

                var syncEvent = new SyncEventItem
                {
                    OpId = op.OpId,
                    EventType = op.OpType,
                    Sku = op.Sku,
                    BranchId = op.BranchId,
                    ProductSnapshot = product,
                    Transaction = stockTx,
                    CreatedAt = now
                };

                long serverSeq = InsertEventLog(conn, tx, syncEvent);
                syncEvent.ServerSeq = serverSeq;
                stockTx.ServerSeq = serverSeq;

                // Update EventLog payload so ServerSeq inside JSON matches row id
                UpdateEventLogPayload(conn, tx, serverSeq, syncEvent);
                InsertStockTransaction(conn, tx, stockTx);
                InsertProcessedOp(conn, tx, op.OpId, serverSeq, "ACK", now);

                tx.Commit();

                return new SubmitOpOutcome(
                    Ack: new OpAckPayload
                    {
                        OpId = op.OpId,
                        Accepted = true,
                        Duplicate = false,
                        ServerSeq = serverSeq,
                        Message = "OK",
                        ProductSnapshot = product,
                        Transaction = stockTx
                    },
                    Conflict: null,
                    BroadcastEvent: syncEvent);
            }

            if (op.OpType == OperationTypes.CreateProduct)
            {
                var existing = GetProduct(conn, tx, op.Sku);
                Product product;
                if (existing == null)
                {
                    product = new Product
                    {
                        Sku = op.Sku.Trim().ToUpperInvariant(),
                        Name = string.IsNullOrWhiteSpace(op.NewName) ? op.Sku : op.NewName.Trim(),
                        Quantity = op.QuantityDelta,
                        NameVersion = 1,
                        UpdatedAt = now,
                        UpdatedBy = op.BranchId
                    };

                    using var insertCmd = conn.CreateCommand();
                    insertCmd.Transaction = tx;
                    insertCmd.CommandText = """
                        INSERT INTO Products (Sku, Name, Quantity, NameVersion, UpdatedAt, UpdatedBy)
                        VALUES (@sku, @name, @qty, 1, @now, @branch);
                        """;
                    insertCmd.Parameters.AddWithValue("@sku", product.Sku);
                    insertCmd.Parameters.AddWithValue("@name", product.Name);
                    insertCmd.Parameters.AddWithValue("@qty", product.Quantity);
                    insertCmd.Parameters.AddWithValue("@now", now);
                    insertCmd.Parameters.AddWithValue("@branch", op.BranchId);
                    insertCmd.ExecuteNonQuery();
                }
                else
                {
                    // Product already created by another branch concurrently -> add initial delta safely
                    existing.Quantity += op.QuantityDelta;
                    existing.UpdatedAt = now;
                    existing.UpdatedBy = op.BranchId;
                    UpdateProduct(conn, tx, existing);
                    product = existing;
                }

                var stockTx = new StockTransaction
                {
                    OpId = op.OpId,
                    Sku = product.Sku,
                    BranchId = op.BranchId,
                    OpType = OperationTypes.CreateProduct,
                    QuantityDelta = op.QuantityDelta,
                    Note = string.IsNullOrWhiteSpace(op.Note) ? $"Tao mat hang {product.Name}" : op.Note,
                    CreatedAt = string.IsNullOrWhiteSpace(op.CreatedAt) ? now : op.CreatedAt,
                    ServerCommittedAt = now
                };

                var syncEvent = new SyncEventItem
                {
                    OpId = op.OpId,
                    EventType = OperationTypes.CreateProduct,
                    Sku = product.Sku,
                    BranchId = op.BranchId,
                    ProductSnapshot = product,
                    Transaction = stockTx,
                    CreatedAt = now
                };

                long serverSeq = InsertEventLog(conn, tx, syncEvent);
                syncEvent.ServerSeq = serverSeq;
                stockTx.ServerSeq = serverSeq;
                UpdateEventLogPayload(conn, tx, serverSeq, syncEvent);
                InsertStockTransaction(conn, tx, stockTx);
                InsertProcessedOp(conn, tx, op.OpId, serverSeq, "ACK", now);

                tx.Commit();

                return new SubmitOpOutcome(
                    Ack: new OpAckPayload
                    {
                        OpId = op.OpId,
                        Accepted = true,
                        Duplicate = false,
                        ServerSeq = serverSeq,
                        Message = "Created",
                        ProductSnapshot = product,
                        Transaction = stockTx
                    },
                    Conflict: null,
                    BroadcastEvent: syncEvent);
            }

            if (op.OpType == OperationTypes.RenameProduct)
            {
                var product = GetProduct(conn, tx, op.Sku);
                if (product == null)
                {
                    tx.Rollback();
                    return new SubmitOpOutcome(
                        Ack: new OpAckPayload
                        {
                            OpId = op.OpId,
                            Accepted = false,
                            Message = $"Khong tim thay mat hang {op.Sku}."
                        },
                        Conflict: null,
                        BroadcastEvent: null);
                }

                string requestedName = op.NewName.Trim();
                if (string.IsNullOrWhiteSpace(requestedName))
                {
                    tx.Rollback();
                    return new SubmitOpOutcome(
                        Ack: new OpAckPayload
                        {
                            OpId = op.OpId,
                            Accepted = false,
                            Message = "Ten mat hang khong duoc de trong."
                        },
                        Conflict: null,
                        BroadcastEvent: null);
                }

                // Optimistic Concurrency Check (D4)
                if (op.BaseNameVersion != product.NameVersion)
                {
                    // Same target name -> already converged, no conflict needed
                    if (string.Equals(product.Name, requestedName, StringComparison.Ordinal))
                    {
                        long seq = GetLatestServerSeqInternal(conn, tx);
                        InsertProcessedOp(conn, tx, op.OpId, seq, "ACK", now);
                        tx.Commit();
                        return new SubmitOpOutcome(
                            Ack: new OpAckPayload
                            {
                                OpId = op.OpId,
                                Accepted = true,
                                Duplicate = false,
                                ServerSeq = seq,
                                Message = "Ten da trung voi may chu (hoi tu).",
                                ProductSnapshot = product
                            },
                            Conflict: null,
                            BroadcastEvent: null);
                    }

                    // Conflict detected! Record audit log and ask client to resolve explicitly.
                    var conflict = new ConflictRecord
                    {
                        ConflictId = Guid.NewGuid().ToString("N"),
                        OpId = op.OpId,
                        Sku = product.Sku,
                        BranchId = op.BranchId,
                        BaseVersion = op.BaseNameVersion,
                        ServerVersion = product.NameVersion,
                        BaseName = op.OldName,
                        LocalName = requestedName,
                        ServerName = product.Name,
                        ServerUpdatedBy = product.UpdatedBy,
                        Status = ConflictStatuses.Pending,
                        Resolution = string.Empty,
                        ResolvedName = string.Empty,
                        CreatedAt = now,
                        ResolvedAt = string.Empty
                    };

                    InsertConflict(conn, tx, conflict);

                    var conflictEvent = new SyncEventItem
                    {
                        OpId = $"CONFLICT-{conflict.ConflictId}",
                        EventType = "CONFLICT_LOGGED",
                        Sku = product.Sku,
                        BranchId = op.BranchId,
                        ProductSnapshot = product,
                        Conflict = conflict,
                        CreatedAt = now
                    };

                    long serverSeq = InsertEventLog(conn, tx, conflictEvent);
                    conflictEvent.ServerSeq = serverSeq;
                    UpdateEventLogPayload(conn, tx, serverSeq, conflictEvent);
                    InsertProcessedOp(conn, tx, op.OpId, serverSeq, "CONFLICT", now);

                    tx.Commit();

                    return new SubmitOpOutcome(
                        Ack: null,
                        Conflict: new OpConflictPayload
                        {
                            OpId = op.OpId,
                            Conflict = conflict,
                            CurrentProduct = product
                        },
                        BroadcastEvent: conflictEvent);
                }

                // Version matched -> apply rename cleanly
                product.Name = requestedName;
                product.NameVersion += 1;
                product.UpdatedAt = now;
                product.UpdatedBy = op.BranchId;
                UpdateProduct(conn, tx, product);

                var renameEvent = new SyncEventItem
                {
                    OpId = op.OpId,
                    EventType = OperationTypes.RenameProduct,
                    Sku = product.Sku,
                    BranchId = op.BranchId,
                    ProductSnapshot = product,
                    CreatedAt = now
                };

                long renameSeq = InsertEventLog(conn, tx, renameEvent);
                renameEvent.ServerSeq = renameSeq;
                UpdateEventLogPayload(conn, tx, renameSeq, renameEvent);
                InsertProcessedOp(conn, tx, op.OpId, renameSeq, "ACK", now);

                tx.Commit();

                return new SubmitOpOutcome(
                    Ack: new OpAckPayload
                    {
                        OpId = op.OpId,
                        Accepted = true,
                        Duplicate = false,
                        ServerSeq = renameSeq,
                        Message = "Renamed",
                        ProductSnapshot = product
                    },
                    Conflict: null,
                    BroadcastEvent: renameEvent);
            }

            tx.Rollback();
            throw new InvalidOperationException($"Unsupported OpType: {op.OpType}");
        }
    }

    public ResolveConflictOutcome ResolveConflict(ResolveConflictPayload req)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            string now = DateTime.UtcNow.ToString("O");

            var conflict = GetConflictById(conn, tx, req.ConflictId);
            if (conflict == null)
            {
                tx.Rollback();
                return new ResolveConflictOutcome(
                    new ResolveConflictAckPayload
                    {
                        ConflictId = req.ConflictId,
                        OpId = req.OpId,
                        Success = false,
                        Message = "Khong tim thay ban ghi xung dot."
                    },
                    null);
            }

            var product = GetProduct(conn, tx, conflict.Sku);
            if (product == null)
            {
                tx.Rollback();
                return new ResolveConflictOutcome(
                    new ResolveConflictAckPayload
                    {
                        ConflictId = req.ConflictId,
                        OpId = conflict.OpId,
                        Success = false,
                        Message = $"Khong tim thay mat hang {conflict.Sku}."
                    },
                    null);
            }

            // Already resolved previously -> idempotent response
            if (conflict.Status != ConflictStatuses.Pending)
            {
                long seq = GetLatestServerSeqInternal(conn, tx);
                tx.Commit();
                return new ResolveConflictOutcome(
                    new ResolveConflictAckPayload
                    {
                        ConflictId = conflict.ConflictId,
                        OpId = conflict.OpId,
                        Success = true,
                        ServerSeq = seq,
                        Message = "Xung dot da duoc xu ly truoc do.",
                        ProductSnapshot = product,
                        UpdatedConflict = conflict
                    },
                    null);
            }

            if (req.Resolution == ConflictResolutions.KeepServer)
            {
                conflict.Status = ConflictStatuses.ResolvedKeepServer;
                conflict.Resolution = ConflictResolutions.KeepServer;
                conflict.ResolvedName = product.Name;
                conflict.ResolvedAt = now;
                UpdateConflict(conn, tx, conflict);

                var resolvedEvent = new SyncEventItem
                {
                    OpId = $"RESOLVE-{conflict.ConflictId}",
                    EventType = "CONFLICT_RESOLVED",
                    Sku = product.Sku,
                    BranchId = req.BranchId,
                    ProductSnapshot = product,
                    Conflict = conflict,
                    CreatedAt = now
                };

                long serverSeq = InsertEventLog(conn, tx, resolvedEvent);
                resolvedEvent.ServerSeq = serverSeq;
                UpdateEventLogPayload(conn, tx, serverSeq, resolvedEvent);
                UpdateProcessedOpResult(conn, tx, conflict.OpId, serverSeq, "ACK");

                tx.Commit();

                return new ResolveConflictOutcome(
                    new ResolveConflictAckPayload
                    {
                        ConflictId = conflict.ConflictId,
                        OpId = conflict.OpId,
                        Success = true,
                        ServerSeq = serverSeq,
                        Message = $"Da giu ten may chu: {product.Name}",
                        ProductSnapshot = product,
                        UpdatedConflict = conflict
                    },
                    resolvedEvent);
            }

            // KEEP_LOCAL or CUSTOM -> verify server version hasn't changed again while user was deciding
            if (product.NameVersion != req.ExpectedServerVersion)
            {
                conflict.ServerVersion = product.NameVersion;
                conflict.ServerName = product.Name;
                conflict.ServerUpdatedBy = product.UpdatedBy;
                UpdateConflict(conn, tx, conflict);
                tx.Commit();

                return new ResolveConflictOutcome(
                    new ResolveConflictAckPayload
                    {
                        ConflictId = conflict.ConflictId,
                        OpId = conflict.OpId,
                        Success = false,
                        VersionChangedAgain = true,
                        Message = $"May chu vua co phien ban ten moi (v{product.NameVersion}: '{product.Name}'). Vui long chon lai.",
                        ProductSnapshot = product,
                        UpdatedConflict = conflict
                    },
                    null);
            }

            string chosenName = req.Resolution == ConflictResolutions.KeepLocal
                ? conflict.LocalName
                : req.ChosenName.Trim();

            if (string.IsNullOrWhiteSpace(chosenName))
            {
                tx.Rollback();
                return new ResolveConflictOutcome(
                    new ResolveConflictAckPayload
                    {
                        ConflictId = conflict.ConflictId,
                        OpId = conflict.OpId,
                        Success = false,
                        Message = "Ten moi khong duoc de trong."
                    },
                    null);
            }

            product.Name = chosenName;
            product.NameVersion += 1;
            product.UpdatedAt = now;
            product.UpdatedBy = req.BranchId;
            UpdateProduct(conn, tx, product);

            conflict.Status = req.Resolution == ConflictResolutions.KeepLocal
                ? ConflictStatuses.ResolvedKeepLocal
                : ConflictStatuses.ResolvedCustom;
            conflict.Resolution = req.Resolution;
            conflict.ResolvedName = chosenName;
            conflict.ResolvedAt = now;
            UpdateConflict(conn, tx, conflict);

            var syncEvent = new SyncEventItem
            {
                OpId = $"RESOLVE-{conflict.ConflictId}",
                EventType = "CONFLICT_RESOLVED",
                Sku = product.Sku,
                BranchId = req.BranchId,
                ProductSnapshot = product,
                Conflict = conflict,
                CreatedAt = now
            };

            long resolveSeq = InsertEventLog(conn, tx, syncEvent);
            syncEvent.ServerSeq = resolveSeq;
            UpdateEventLogPayload(conn, tx, resolveSeq, syncEvent);
            UpdateProcessedOpResult(conn, tx, conflict.OpId, resolveSeq, "ACK");

            tx.Commit();

            return new ResolveConflictOutcome(
                new ResolveConflictAckPayload
                {
                    ConflictId = conflict.ConflictId,
                    OpId = conflict.OpId,
                    Success = true,
                    ServerSeq = resolveSeq,
                    Message = $"Da cap nhat ten thanh '{chosenName}' (v{product.NameVersion}).",
                    ProductSnapshot = product,
                    UpdatedConflict = conflict
                },
                syncEvent);
        }
    }

    public List<Product> GetProducts()
    {
        using var conn = OpenConnection();
        return ReadAllProducts(conn, null);
    }

    public List<ConflictRecord> GetConflicts()
    {
        using var conn = OpenConnection();
        return ReadAllConflicts(conn, null);
    }

    public List<(string Sku, string BranchId, string OpType, long Count, long TotalDelta)> GetTransactionSummary()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Sku, BranchId, OpType, COUNT(*), COALESCE(SUM(QuantityDelta), 0)
            FROM StockTransactions
            GROUP BY Sku, BranchId, OpType
            ORDER BY Sku, BranchId, OpType;
            """;
        var result = new List<(string, string, string, long, long)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result.Add((
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.GetInt64(4)));
        }
        return result;
    }

    public (List<string> Columns, List<string[]> Rows) ExecuteSelectQuery(string sql)
    {
        string trimmed = sql.Trim();
        if (!trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("WITH", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Chi cho phep cau lenh truy van doc (SELECT / WITH / PRAGMA).");
        }

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = trimmed;
        using var reader = cmd.ExecuteReader();

        var columns = new List<string>();
        for (int i = 0; i < reader.FieldCount; i++)
        {
            columns.Add(reader.GetName(i));
        }

        var rows = new List<string[]>();
        while (reader.Read())
        {
            var values = new string[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
            {
                values[i] = reader.IsDBNull(i) ? "NULL" : Convert.ToString(reader.GetValue(i)) ?? string.Empty;
            }
            rows.Add(values);
        }

        return (columns, rows);
    }

    private static (long ServerSeq, string ResultType)? GetProcessedOp(SQLiteConnection conn, SQLiteTransaction tx, string opId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT ServerSeq, ResultType FROM ProcessedOps WHERE OpId = @opId;";
        cmd.Parameters.AddWithValue("@opId", opId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return (reader.GetInt64(0), reader.GetString(1));
    }

    private static void InsertProcessedOp(SQLiteConnection conn, SQLiteTransaction tx, string opId, long serverSeq, string resultType, string now)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO ProcessedOps (OpId, ServerSeq, ResultType, CreatedAt)
            VALUES (@opId, @seq, @res, @now);
            """;
        cmd.Parameters.AddWithValue("@opId", opId);
        cmd.Parameters.AddWithValue("@seq", serverSeq);
        cmd.Parameters.AddWithValue("@res", resultType);
        cmd.Parameters.AddWithValue("@now", now);
        cmd.ExecuteNonQuery();
    }

    private static void UpdateProcessedOpResult(SQLiteConnection conn, SQLiteTransaction tx, string opId, long serverSeq, string resultType)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE ProcessedOps SET ServerSeq = @seq, ResultType = @res WHERE OpId = @opId;
            """;
        cmd.Parameters.AddWithValue("@opId", opId);
        cmd.Parameters.AddWithValue("@seq", serverSeq);
        cmd.Parameters.AddWithValue("@res", resultType);
        cmd.ExecuteNonQuery();
    }

    private static Product? GetProduct(SQLiteConnection conn, SQLiteTransaction tx, string sku)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT Sku, Name, Quantity, NameVersion, UpdatedAt, UpdatedBy FROM Products WHERE Sku = @sku;";
        cmd.Parameters.AddWithValue("@sku", sku);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return ReadProduct(reader);
    }

    private static void UpdateProduct(SQLiteConnection conn, SQLiteTransaction tx, Product product)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE Products
            SET Name = @name, Quantity = @qty, NameVersion = @ver, UpdatedAt = @at, UpdatedBy = @by
            WHERE Sku = @sku;
            """;
        cmd.Parameters.AddWithValue("@sku", product.Sku);
        cmd.Parameters.AddWithValue("@name", product.Name);
        cmd.Parameters.AddWithValue("@qty", product.Quantity);
        cmd.Parameters.AddWithValue("@ver", product.NameVersion);
        cmd.Parameters.AddWithValue("@at", product.UpdatedAt);
        cmd.Parameters.AddWithValue("@by", product.UpdatedBy);
        cmd.ExecuteNonQuery();
    }

    private static long InsertEventLog(SQLiteConnection conn, SQLiteTransaction tx, SyncEventItem item)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO EventLog (OpId, EventType, Sku, BranchId, PayloadJson, CreatedAt)
            VALUES (@opId, @type, @sku, @branch, @json, @at);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@opId", item.OpId);
        cmd.Parameters.AddWithValue("@type", item.EventType);
        cmd.Parameters.AddWithValue("@sku", item.Sku);
        cmd.Parameters.AddWithValue("@branch", item.BranchId);
        cmd.Parameters.AddWithValue("@json", JsonSerializer.Serialize(item, ProtocolJson.Options));
        cmd.Parameters.AddWithValue("@at", item.CreatedAt);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static void UpdateEventLogPayload(SQLiteConnection conn, SQLiteTransaction tx, long serverSeq, SyncEventItem item)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE EventLog SET PayloadJson = @json WHERE ServerSeq = @seq;";
        cmd.Parameters.AddWithValue("@seq", serverSeq);
        cmd.Parameters.AddWithValue("@json", JsonSerializer.Serialize(item, ProtocolJson.Options));
        cmd.ExecuteNonQuery();
    }

    private static void InsertStockTransaction(SQLiteConnection conn, SQLiteTransaction tx, StockTransaction st)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO StockTransactions (OpId, ServerSeq, Sku, BranchId, OpType, QuantityDelta, Note, CreatedAt, ServerCommittedAt)
            VALUES (@opId, @seq, @sku, @branch, @type, @delta, @note, @createdAt, @committedAt);
            """;
        cmd.Parameters.AddWithValue("@opId", st.OpId);
        cmd.Parameters.AddWithValue("@seq", st.ServerSeq);
        cmd.Parameters.AddWithValue("@sku", st.Sku);
        cmd.Parameters.AddWithValue("@branch", st.BranchId);
        cmd.Parameters.AddWithValue("@type", st.OpType);
        cmd.Parameters.AddWithValue("@delta", st.QuantityDelta);
        cmd.Parameters.AddWithValue("@note", st.Note);
        cmd.Parameters.AddWithValue("@createdAt", st.CreatedAt);
        cmd.Parameters.AddWithValue("@committedAt", st.ServerCommittedAt);
        cmd.ExecuteNonQuery();
    }

    private static StockTransaction? GetTransactionByOpId(SQLiteConnection conn, SQLiteTransaction tx, string opId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT OpId, ServerSeq, Sku, BranchId, OpType, QuantityDelta, Note, CreatedAt, ServerCommittedAt
            FROM StockTransactions WHERE OpId = @opId;
            """;
        cmd.Parameters.AddWithValue("@opId", opId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return ReadTransaction(reader);
    }

    private static void InsertConflict(SQLiteConnection conn, SQLiteTransaction tx, ConflictRecord c)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO ConflictLogs (
                ConflictId, OpId, Sku, BranchId, BaseVersion, ServerVersion,
                BaseName, LocalName, ServerName, ServerUpdatedBy,
                Status, Resolution, ResolvedName, CreatedAt, ResolvedAt
            )
            VALUES (
                @cid, @opId, @sku, @branch, @baseVer, @srvVer,
                @baseName, @localName, @srvName, @srvBy,
                @status, @res, @resName, @createdAt, @resolvedAt
            );
            """;
        cmd.Parameters.AddWithValue("@cid", c.ConflictId);
        cmd.Parameters.AddWithValue("@opId", c.OpId);
        cmd.Parameters.AddWithValue("@sku", c.Sku);
        cmd.Parameters.AddWithValue("@branch", c.BranchId);
        cmd.Parameters.AddWithValue("@baseVer", c.BaseVersion);
        cmd.Parameters.AddWithValue("@srvVer", c.ServerVersion);
        cmd.Parameters.AddWithValue("@baseName", c.BaseName);
        cmd.Parameters.AddWithValue("@localName", c.LocalName);
        cmd.Parameters.AddWithValue("@srvName", c.ServerName);
        cmd.Parameters.AddWithValue("@srvBy", c.ServerUpdatedBy);
        cmd.Parameters.AddWithValue("@status", c.Status);
        cmd.Parameters.AddWithValue("@res", c.Resolution);
        cmd.Parameters.AddWithValue("@resName", c.ResolvedName);
        cmd.Parameters.AddWithValue("@createdAt", c.CreatedAt);
        cmd.Parameters.AddWithValue("@resolvedAt", c.ResolvedAt);
        cmd.ExecuteNonQuery();
    }

    private static void UpdateConflict(SQLiteConnection conn, SQLiteTransaction tx, ConflictRecord c)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE ConflictLogs
            SET ServerVersion = @srvVer,
                ServerName = @srvName,
                ServerUpdatedBy = @srvBy,
                Status = @status,
                Resolution = @res,
                ResolvedName = @resName,
                ResolvedAt = @resolvedAt
            WHERE ConflictId = @cid;
            """;
        cmd.Parameters.AddWithValue("@cid", c.ConflictId);
        cmd.Parameters.AddWithValue("@srvVer", c.ServerVersion);
        cmd.Parameters.AddWithValue("@srvName", c.ServerName);
        cmd.Parameters.AddWithValue("@srvBy", c.ServerUpdatedBy);
        cmd.Parameters.AddWithValue("@status", c.Status);
        cmd.Parameters.AddWithValue("@res", c.Resolution);
        cmd.Parameters.AddWithValue("@resName", c.ResolvedName);
        cmd.Parameters.AddWithValue("@resolvedAt", c.ResolvedAt);
        cmd.ExecuteNonQuery();
    }

    private static ConflictRecord? GetConflictByOpId(SQLiteConnection conn, SQLiteTransaction tx, string opId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT ConflictId, OpId, Sku, BranchId, BaseVersion, ServerVersion,
                   BaseName, LocalName, ServerName, ServerUpdatedBy,
                   Status, Resolution, ResolvedName, CreatedAt, ResolvedAt
            FROM ConflictLogs WHERE OpId = @opId;
            """;
        cmd.Parameters.AddWithValue("@opId", opId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return ReadConflict(reader);
    }

    private static ConflictRecord? GetConflictById(SQLiteConnection conn, SQLiteTransaction tx, string conflictId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT ConflictId, OpId, Sku, BranchId, BaseVersion, ServerVersion,
                   BaseName, LocalName, ServerName, ServerUpdatedBy,
                   Status, Resolution, ResolvedName, CreatedAt, ResolvedAt
            FROM ConflictLogs WHERE ConflictId = @cid;
            """;
        cmd.Parameters.AddWithValue("@cid", conflictId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return ReadConflict(reader);
    }

    private static long GetLatestServerSeqInternal(SQLiteConnection conn, SQLiteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(MAX(ServerSeq), 0) FROM EventLog;";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static List<Product> ReadAllProducts(SQLiteConnection conn, SQLiteTransaction? tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT Sku, Name, Quantity, NameVersion, UpdatedAt, UpdatedBy FROM Products ORDER BY Sku ASC;";
        var list = new List<Product>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(ReadProduct(reader));
        return list;
    }

    private static List<StockTransaction> ReadAllTransactions(SQLiteConnection conn, SQLiteTransaction? tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT OpId, ServerSeq, Sku, BranchId, OpType, QuantityDelta, Note, CreatedAt, ServerCommittedAt
            FROM StockTransactions
            ORDER BY ServerSeq DESC;
            """;
        var list = new List<StockTransaction>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(ReadTransaction(reader));
        return list;
    }

    private static List<ConflictRecord> ReadAllConflicts(SQLiteConnection conn, SQLiteTransaction? tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT ConflictId, OpId, Sku, BranchId, BaseVersion, ServerVersion,
                   BaseName, LocalName, ServerName, ServerUpdatedBy,
                   Status, Resolution, ResolvedName, CreatedAt, ResolvedAt
            FROM ConflictLogs
            ORDER BY CreatedAt DESC;
            """;
        var list = new List<ConflictRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(ReadConflict(reader));
        return list;
    }

    private static Product ReadProduct(SQLiteDataReader r) => new()
    {
        Sku = r.GetString(0),
        Name = r.GetString(1),
        Quantity = r.GetInt32(2),
        NameVersion = r.GetInt64(3),
        UpdatedAt = r.GetString(4),
        UpdatedBy = r.GetString(5)
    };

    private static StockTransaction ReadTransaction(SQLiteDataReader r) => new()
    {
        OpId = r.GetString(0),
        ServerSeq = r.GetInt64(1),
        Sku = r.GetString(2),
        BranchId = r.GetString(3),
        OpType = r.GetString(4),
        QuantityDelta = r.GetInt32(5),
        Note = r.GetString(6),
        CreatedAt = r.GetString(7),
        ServerCommittedAt = r.GetString(8)
    };

    private static ConflictRecord ReadConflict(SQLiteDataReader r) => new()
    {
        ConflictId = r.GetString(0),
        OpId = r.GetString(1),
        Sku = r.GetString(2),
        BranchId = r.GetString(3),
        BaseVersion = r.GetInt64(4),
        ServerVersion = r.GetInt64(5),
        BaseName = r.GetString(6),
        LocalName = r.GetString(7),
        ServerName = r.GetString(8),
        ServerUpdatedBy = r.GetString(9),
        Status = r.GetString(10),
        Resolution = r.GetString(11),
        ResolvedName = r.GetString(12),
        CreatedAt = r.GetString(13),
        ResolvedAt = r.GetString(14)
    };
}
