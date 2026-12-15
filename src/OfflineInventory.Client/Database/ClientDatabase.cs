using System.Data.SQLite;
using OfflineInventory.Shared.Models;
using OfflineInventory.Shared.Protocol;

namespace OfflineInventory.Client.Database;

public sealed class ProductDisplayRow
{
    public string Sku { get; set; } = string.Empty;
    public string DisplayedName { get; set; } = string.Empty;
    public string ServerName { get; set; } = string.Empty;
    public int DisplayedQuantity { get; set; }
    public int PendingDelta { get; set; }
    public int ServerQuantity { get; set; }
    public long NameVersion { get; set; }
    public bool HasPendingRename { get; set; }
    public string UpdatedBy { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
}

/// <summary>
/// Local SQLite storage and persistent offline outbox for a branch client (krt0905).
/// - Uses WAL + Synchronous=FULL so queued operations survive sudden process termination (D7).
/// - Computes displayed quantity as ServerQuantity + SUM(PendingOps.QuantityDelta) so offline edits
///   never overwrite concurrent edits from other branches (D3).
/// </summary>
public sealed class ClientDatabase
{
    private readonly string _connectionString;
    private readonly object _dbLock = new();

    public string BranchId { get; }
    public string DbPath { get; }

    public ClientDatabase(string branchId, string? customDbPath = null)
    {
        BranchId = branchId.Trim();
        string safeBranch = string.Concat(BranchId.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_'));
        DbPath = Path.GetFullPath(
            customDbPath ?? Path.Combine(AppContext.BaseDirectory, "Data", $"client_{safeBranch}.db"));

        string? dir = Path.GetDirectoryName(DbPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // Synchronous=Full + WAL ensures every queued operation is durably flushed to disk (D7).
        _connectionString = $"Data Source={DbPath};Version=3;Journal Mode=Wal;Synchronous=Full;BusyTimeout=5000;";
        InitializeSchema();
    }

    private SQLiteConnection OpenConnection()
    {
        var conn = new SQLiteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void InitializeSchema()
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS SyncMeta (
                    Key TEXT PRIMARY KEY,
                    Value TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS LocalProducts (
                    Sku TEXT PRIMARY KEY,
                    Name TEXT NOT NULL,
                    ServerQuantity INTEGER NOT NULL,
                    NameVersion INTEGER NOT NULL DEFAULT 1,
                    LastServerSeq INTEGER NOT NULL DEFAULT 0,
                    UpdatedAt TEXT NOT NULL,
                    UpdatedBy TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS PendingOps (
                    LocalSeq INTEGER PRIMARY KEY AUTOINCREMENT,
                    OpId TEXT NOT NULL UNIQUE,
                    BranchId TEXT NOT NULL,
                    Sku TEXT NOT NULL,
                    OpType TEXT NOT NULL,
                    QuantityDelta INTEGER NOT NULL,
                    NewName TEXT NOT NULL DEFAULT '',
                    OldName TEXT NOT NULL DEFAULT '',
                    BaseNameVersion INTEGER NOT NULL DEFAULT 0,
                    Note TEXT NOT NULL DEFAULT '',
                    CreatedAt TEXT NOT NULL,
                    State TEXT NOT NULL DEFAULT 'PENDING'
                );

                CREATE TABLE IF NOT EXISTS TransactionHistory (
                    OpId TEXT PRIMARY KEY,
                    ServerSeq INTEGER NOT NULL,
                    Sku TEXT NOT NULL,
                    BranchId TEXT NOT NULL,
                    OpType TEXT NOT NULL,
                    QuantityDelta INTEGER NOT NULL,
                    Note TEXT NOT NULL DEFAULT '',
                    CreatedAt TEXT NOT NULL,
                    ServerCommittedAt TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS LocalConflicts (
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
                """;
            cmd.ExecuteNonQuery();
        }
    }

    public long GetLastServerSeq()
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            string? val = GetMetaInternal(conn, null, "LastServerSeq");
            return long.TryParse(val, out long seq) ? seq : 0;
        }
    }

    public bool HasInitialSnapshot()
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            return GetMetaInternal(conn, null, "HasInitialSnapshot") == "1";
        }
    }

    /// <summary>
    /// Persists a local operation into PendingOps with an fsync commit before UI refresh (D7).
    /// Each operation gets a unique GUID OpId for server-side idempotency (D5).
    /// </summary>
    public PendingOperation EnqueueOperation(
        string sku,
        string opType,
        int quantityDelta,
        string newName = "",
        string oldName = "",
        long baseNameVersion = 0,
        string note = "")
    {
        var op = new PendingOperation
        {
            OpId = Guid.NewGuid().ToString("N"),
            BranchId = BranchId,
            Sku = sku.Trim().ToUpperInvariant(),
            OpType = opType,
            QuantityDelta = quantityDelta,
            NewName = newName.Trim(),
            OldName = oldName.Trim(),
            BaseNameVersion = baseNameVersion,
            Note = note.Trim(),
            CreatedAt = DateTime.UtcNow.ToString("O"),
            State = PendingStates.Pending
        };

        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO PendingOps (
                    OpId, BranchId, Sku, OpType, QuantityDelta,
                    NewName, OldName, BaseNameVersion, Note, CreatedAt, State
                )
                VALUES (
                    @opId, @branch, @sku, @type, @delta,
                    @newName, @oldName, @baseVer, @note, @createdAt, @state
                );
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("@opId", op.OpId);
            cmd.Parameters.AddWithValue("@branch", op.BranchId);
            cmd.Parameters.AddWithValue("@sku", op.Sku);
            cmd.Parameters.AddWithValue("@type", op.OpType);
            cmd.Parameters.AddWithValue("@delta", op.QuantityDelta);
            cmd.Parameters.AddWithValue("@newName", op.NewName);
            cmd.Parameters.AddWithValue("@oldName", op.OldName);
            cmd.Parameters.AddWithValue("@baseVer", op.BaseNameVersion);
            cmd.Parameters.AddWithValue("@note", op.Note);
            cmd.Parameters.AddWithValue("@createdAt", op.CreatedAt);
            cmd.Parameters.AddWithValue("@state", op.State);

            op.LocalSeq = Convert.ToInt64(cmd.ExecuteScalar());
            tx.Commit();
        }

        return op;
    }

    public List<PendingOperation> GetPendingOperations(bool pendingOnly = false)
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = pendingOnly
                ? """
                  SELECT LocalSeq, OpId, BranchId, Sku, OpType, QuantityDelta,
                         NewName, OldName, BaseNameVersion, Note, CreatedAt, State
                  FROM PendingOps
                  WHERE State = 'PENDING'
                  ORDER BY LocalSeq ASC;
                  """
                : """
                  SELECT LocalSeq, OpId, BranchId, Sku, OpType, QuantityDelta,
                         NewName, OldName, BaseNameVersion, Note, CreatedAt, State
                  FROM PendingOps
                  ORDER BY LocalSeq ASC;
                  """;

            var list = new List<PendingOperation>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new PendingOperation
                {
                    LocalSeq = r.GetInt64(0),
                    OpId = r.GetString(1),
                    BranchId = r.GetString(2),
                    Sku = r.GetString(3),
                    OpType = r.GetString(4),
                    QuantityDelta = r.GetInt32(5),
                    NewName = r.GetString(6),
                    OldName = r.GetString(7),
                    BaseNameVersion = r.GetInt64(8),
                    Note = r.GetString(9),
                    CreatedAt = r.GetString(10),
                    State = r.GetString(11)
                });
            }
            return list;
        }
    }

    public int GetPendingCount()
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM PendingOps WHERE State = 'PENDING';";
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
    }

    public void ApplyFullSnapshot(FullSnapshotPayload snapshot)
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            using (var clearCmd = conn.CreateCommand())
            {
                clearCmd.Transaction = tx;
                clearCmd.CommandText = """
                    DELETE FROM LocalProducts;
                    DELETE FROM TransactionHistory;
                    DELETE FROM LocalConflicts;
                    """;
                clearCmd.ExecuteNonQuery();
            }

            foreach (var p in snapshot.Products)
            {
                UpsertProductInternal(conn, tx, p, snapshot.SnapshotSeq);
            }

            foreach (var st in snapshot.Transactions)
            {
                UpsertTransactionInternal(conn, tx, st);
            }

            foreach (var c in snapshot.Conflicts)
            {
                UpsertConflictInternal(conn, tx, c);
            }

            SetMetaInternal(conn, tx, "LastServerSeq", snapshot.SnapshotSeq.ToString());
            SetMetaInternal(conn, tx, "HasInitialSnapshot", "1");

            tx.Commit();
        }
    }

    public void ApplySyncEvents(SyncEventsPayload payload)
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            foreach (var ev in payload.Events)
            {
                ApplyEventInternal(conn, tx, ev);
            }

            long currentSeq = long.TryParse(GetMetaInternal(conn, tx, "LastServerSeq"), out long s) ? s : 0;
            if (payload.LatestServerSeq > currentSeq)
            {
                SetMetaInternal(conn, tx, "LastServerSeq", payload.LatestServerSeq.ToString());
            }

            tx.Commit();
        }
    }

    public void ApplySingleEvent(SyncEventItem ev)
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            ApplyEventInternal(conn, tx, ev);
            tx.Commit();
        }
    }

    public void MarkOperationAcked(OpAckPayload ack)
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            DeletePendingOpInternal(conn, tx, ack.OpId);

            if (ack.ProductSnapshot != null)
            {
                UpsertProductInternal(conn, tx, ack.ProductSnapshot, ack.ServerSeq);
            }

            if (ack.Transaction != null)
            {
                UpsertTransactionInternal(conn, tx, ack.Transaction);
            }

            UpdateLastServerSeqIfNewer(conn, tx, ack.ServerSeq);
            tx.Commit();
        }
    }

    public void MarkOperationConflict(OpConflictPayload conflictPayload)
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE PendingOps SET State = 'CONFLICT' WHERE OpId = @opId;";
                cmd.Parameters.AddWithValue("@opId", conflictPayload.OpId);
                cmd.ExecuteNonQuery();
            }

            UpsertConflictInternal(conn, tx, conflictPayload.Conflict);

            if (conflictPayload.CurrentProduct != null)
            {
                UpsertProductInternal(conn, tx, conflictPayload.CurrentProduct, GetLastServerSeqInternal(conn, tx));
            }

            tx.Commit();
        }
    }

    public void ApplyConflictResolution(ResolveConflictAckPayload ack)
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            if (ack.Success)
            {
                DeletePendingOpInternal(conn, tx, ack.OpId);
                UpdateLastServerSeqIfNewer(conn, tx, ack.ServerSeq);
            }

            if (ack.UpdatedConflict != null)
            {
                UpsertConflictInternal(conn, tx, ack.UpdatedConflict);
            }

            if (ack.ProductSnapshot != null)
            {
                long seq = ack.ServerSeq > 0 ? ack.ServerSeq : GetLastServerSeqInternal(conn, tx);
                UpsertProductInternal(conn, tx, ack.ProductSnapshot, seq);
            }

            tx.Commit();
        }
    }

    /// <summary>
    /// Builds the UI inventory view by combining server-confirmed state with local pending deltas:
    /// DisplayedQuantity = ServerQuantity + SUM(PendingOps.QuantityDelta WHERE State = 'PENDING').
    /// </summary>
    public List<ProductDisplayRow> GetProductDisplayRows()
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();

            var products = new Dictionary<string, Product>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT Sku, Name, ServerQuantity, NameVersion, UpdatedAt, UpdatedBy FROM LocalProducts ORDER BY Sku ASC;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var p = new Product
                    {
                        Sku = r.GetString(0),
                        Name = r.GetString(1),
                        Quantity = r.GetInt32(2),
                        NameVersion = r.GetInt64(3),
                        UpdatedAt = r.GetString(4),
                        UpdatedBy = r.GetString(5)
                    };
                    products[p.Sku] = p;
                }
            }

            var pendingDeltas = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var pendingRenames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT Sku, OpType, QuantityDelta, NewName, CreatedAt, BranchId
                    FROM PendingOps
                    WHERE State = 'PENDING'
                    ORDER BY LocalSeq ASC;
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string sku = r.GetString(0);
                    string opType = r.GetString(1);
                    int delta = r.GetInt32(2);
                    string newName = r.GetString(3);
                    string createdAt = r.GetString(4);
                    string branchId = r.GetString(5);

                    if (opType == OperationTypes.CreateProduct && !products.ContainsKey(sku))
                    {
                        products[sku] = new Product
                        {
                            Sku = sku,
                            Name = string.IsNullOrWhiteSpace(newName) ? sku : newName,
                            Quantity = 0,
                            NameVersion = 1,
                            UpdatedAt = createdAt,
                            UpdatedBy = $"{branchId} (cho gui)"
                        };
                    }

                    if (OperationTypes.IsStockMovement(opType) || opType == OperationTypes.CreateProduct)
                    {
                        pendingDeltas[sku] = pendingDeltas.GetValueOrDefault(sku) + delta;
                    }
                    else if (opType == OperationTypes.RenameProduct && !string.IsNullOrWhiteSpace(newName))
                    {
                        pendingRenames[sku] = newName;
                    }
                }
            }

            var rows = new List<ProductDisplayRow>();
            foreach (var p in products.Values.OrderBy(x => x.Sku, StringComparer.OrdinalIgnoreCase))
            {
                int delta = pendingDeltas.GetValueOrDefault(p.Sku);
                bool hasRename = pendingRenames.TryGetValue(p.Sku, out string? pendingName);
                rows.Add(new ProductDisplayRow
                {
                    Sku = p.Sku,
                    ServerName = p.Name,
                    DisplayedName = hasRename ? $"{pendingName} (cho dong bo)" : p.Name,
                    ServerQuantity = p.Quantity,
                    PendingDelta = delta,
                    DisplayedQuantity = p.Quantity + delta,
                    NameVersion = p.NameVersion,
                    HasPendingRename = hasRename,
                    UpdatedBy = p.UpdatedBy,
                    UpdatedAt = p.UpdatedAt
                });
            }

            return rows;
        }
    }

    public List<StockTransaction> GetTransactionHistory()
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT OpId, ServerSeq, Sku, BranchId, OpType, QuantityDelta, Note, CreatedAt, ServerCommittedAt
                FROM TransactionHistory
                ORDER BY ServerSeq DESC;
                """;
            var list = new List<StockTransaction>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new StockTransaction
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
                });
            }
            return list;
        }
    }

    public List<ConflictRecord> GetConflicts()
    {
        lock (_dbLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT ConflictId, OpId, Sku, BranchId, BaseVersion, ServerVersion,
                       BaseName, LocalName, ServerName, ServerUpdatedBy,
                       Status, Resolution, ResolvedName, CreatedAt, ResolvedAt
                FROM LocalConflicts
                ORDER BY CreatedAt DESC;
                """;
            var list = new List<ConflictRecord>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new ConflictRecord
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
                });
            }
            return list;
        }
    }

    private static void ApplyEventInternal(SQLiteConnection conn, SQLiteTransaction tx, SyncEventItem ev)
    {
        if (ev.ProductSnapshot != null)
        {
            UpsertProductInternal(conn, tx, ev.ProductSnapshot, ev.ServerSeq);
        }

        if (ev.Transaction != null)
        {
            UpsertTransactionInternal(conn, tx, ev.Transaction);
        }

        if (ev.Conflict != null)
        {
            UpsertConflictInternal(conn, tx, ev.Conflict);
            if (ev.Conflict.Status != ConflictStatuses.Pending)
            {
                DeletePendingOpInternal(conn, tx, ev.Conflict.OpId);
            }
        }

        UpdateLastServerSeqIfNewer(conn, tx, ev.ServerSeq);
    }

    private static void DeletePendingOpInternal(SQLiteConnection conn, SQLiteTransaction tx, string opId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM PendingOps WHERE OpId = @opId;";
        cmd.Parameters.AddWithValue("@opId", opId);
        cmd.ExecuteNonQuery();
    }

    // Guards against out-of-order BroadcastEvent overwriting a newer ProductSnapshot
    private static void UpsertProductInternal(SQLiteConnection conn, SQLiteTransaction tx, Product p, long serverSeq)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO LocalProducts (Sku, Name, ServerQuantity, NameVersion, LastServerSeq, UpdatedAt, UpdatedBy)
            VALUES (@sku, @name, @qty, @ver, @seq, @at, @by)
            ON CONFLICT(Sku) DO UPDATE SET
                Name = excluded.Name,
                ServerQuantity = excluded.ServerQuantity,
                NameVersion = excluded.NameVersion,
                LastServerSeq = excluded.LastServerSeq,
                UpdatedAt = excluded.UpdatedAt,
                UpdatedBy = excluded.UpdatedBy
            WHERE excluded.LastServerSeq >= LocalProducts.LastServerSeq;
            """;
        cmd.Parameters.AddWithValue("@sku", p.Sku);
        cmd.Parameters.AddWithValue("@name", p.Name);
        cmd.Parameters.AddWithValue("@qty", p.Quantity);
        cmd.Parameters.AddWithValue("@ver", p.NameVersion);
        cmd.Parameters.AddWithValue("@seq", serverSeq);
        cmd.Parameters.AddWithValue("@at", p.UpdatedAt);
        cmd.Parameters.AddWithValue("@by", p.UpdatedBy);
        cmd.ExecuteNonQuery();
    }

    private static long GetLastServerSeqInternal(SQLiteConnection conn, SQLiteTransaction tx)
    {
        return long.TryParse(GetMetaInternal(conn, tx, "LastServerSeq"), out long s) ? s : 0;
    }

    private static void UpsertTransactionInternal(SQLiteConnection conn, SQLiteTransaction tx, StockTransaction st)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO TransactionHistory (OpId, ServerSeq, Sku, BranchId, OpType, QuantityDelta, Note, CreatedAt, ServerCommittedAt)
            VALUES (@opId, @seq, @sku, @branch, @type, @delta, @note, @createdAt, @committedAt)
            ON CONFLICT(OpId) DO UPDATE SET
                ServerSeq = excluded.ServerSeq,
                ServerCommittedAt = excluded.ServerCommittedAt;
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

    private static void UpsertConflictInternal(SQLiteConnection conn, SQLiteTransaction tx, ConflictRecord c)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO LocalConflicts (
                ConflictId, OpId, Sku, BranchId, BaseVersion, ServerVersion,
                BaseName, LocalName, ServerName, ServerUpdatedBy,
                Status, Resolution, ResolvedName, CreatedAt, ResolvedAt
            )
            VALUES (
                @cid, @opId, @sku, @branch, @baseVer, @srvVer,
                @baseName, @localName, @srvName, @srvBy,
                @status, @res, @resName, @createdAt, @resolvedAt
            )
            ON CONFLICT(ConflictId) DO UPDATE SET
                ServerVersion = excluded.ServerVersion,
                ServerName = excluded.ServerName,
                ServerUpdatedBy = excluded.ServerUpdatedBy,
                Status = excluded.Status,
                Resolution = excluded.Resolution,
                ResolvedName = excluded.ResolvedName,
                ResolvedAt = excluded.ResolvedAt;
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

    private static string? GetMetaInternal(SQLiteConnection conn, SQLiteTransaction? tx, string key)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT Value FROM SyncMeta WHERE Key = @k;";
        cmd.Parameters.AddWithValue("@k", key);
        object? result = cmd.ExecuteScalar();
        return result == null || result == DBNull.Value ? null : Convert.ToString(result);
    }

    private static void SetMetaInternal(SQLiteConnection conn, SQLiteTransaction tx, string key, string value)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO SyncMeta (Key, Value) VALUES (@k, @v)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            """;
        cmd.Parameters.AddWithValue("@k", key);
        cmd.Parameters.AddWithValue("@v", value);
        cmd.ExecuteNonQuery();
    }

    private static void UpdateLastServerSeqIfNewer(SQLiteConnection conn, SQLiteTransaction tx, long serverSeq)
    {
        if (serverSeq <= 0) return;
        long current = long.TryParse(GetMetaInternal(conn, tx, "LastServerSeq"), out long s) ? s : 0;
        if (serverSeq > current)
        {
            SetMetaInternal(conn, tx, "LastServerSeq", serverSeq.ToString());
        }
    }
}
