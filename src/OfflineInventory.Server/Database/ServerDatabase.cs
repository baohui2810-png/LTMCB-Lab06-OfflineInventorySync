// Khai báo thư viện làm việc với CSDL SQLite (gói System.Data.SQLite) và xử lý JSON chuẩn của .NET
using System.Data.SQLite;
using System.Text.Json;
using OfflineInventory.Shared.Models;    // Chứa các model dữ liệu: Product, StockTransaction, ConflictRecord, OperationTypes...
using OfflineInventory.Shared.Protocol;  // Chứa các gói tin Payload và cấu hình ProtocolJson

namespace OfflineInventory.Server.Database;

/// <summary>
/// Kết quả đóng gói sau khi Server xử lý 1 phiếu nghiệp vụ (SubmitOp):
/// - Ack: có giá trị nếu phiếu được chấp nhận (hoặc bị từ chối lỗi nhẹ / trùng lặp idempotent).
/// - Conflict: có giá trị nếu phát hiện xung đột đổi tên (kịch bản D4) -> buộc Client hiện hộp thoại xử lý.
/// - BroadcastEvent: có giá trị nếu dữ liệu thực sự thay đổi và cần phát tán ngay cho các chi nhánh khác (D1, D3).
/// Dùng 'record' để tạo kiểu dữ liệu bất biến ngắn gọn.
/// </summary>
public sealed record SubmitOpOutcome(
    OpAckPayload? Ack,
    OpConflictPayload? Conflict,
    SyncEventItem? BroadcastEvent);

/// <summary>
/// Kết quả đóng gói sau khi người dùng gửi quyết định giải quyết xung đột đổi tên (D4):
/// - Ack: phản hồi kết quả xử lý về cho máy vừa bấm chọn.
/// - BroadcastEvent: sự kiện phát tán tên chốt cuối cùng cho các chi nhánh khác đồng bộ theo.
/// </summary>
public sealed record ResolveConflictOutcome(
    ResolveConflictAckPayload Ack,
    SyncEventItem? BroadcastEvent);

/// <summary>
/// Lớp quản lý toàn bộ CSDL SQLite của máy chủ trung tâm.
/// Đây là "bộ não" đảm bảo tính toàn vẹn dữ liệu cho cả 7 kịch bản (D1–D7):
/// - Chế độ WAL cho phép đọc Snapshot không chặn ghi (D6).
/// - Transaction + _writeLock đảm bảo các phiếu từ nhiều chi nhánh ghi tuần tự, nguyên tử.
/// - Cộng dồn Delta tránh ghi đè tồn kho (D3).
/// - Bảng ProcessedOps chống nhân đôi phiếu khi đứt mạng giữa chừng (D5).
/// - So khớp NameVersion phát hiện & lưu vết xung đột đổi tên (D4).
/// </summary>
public sealed class ServerDatabase
{
    // Chuỗi kết nối tới file SQLite
    private readonly string _connectionString;

    // Khóa đồng bộ ghi (Mutex trong RAM):
    // Dù nhiều luồng mạng (A, B, C) gọi SubmitOperation cùng lúc, chỉ 1 luồng được thực hiện giao dịch GHI tại một thời điểm.
    // Tránh hoàn toàn lỗi "database is locked" của SQLite khi có nhiều máy ghi đồng thời.
    private readonly object _writeLock = new();

    // Đường dẫn tuyệt đối của file .db (dùng để Program.cs in ra màn hình cho giảng viên kiểm tra)
    public string DbPath { get; }

    public ServerDatabase(string dbPath)
    {
        // Chuẩn hóa về đường dẫn đầy đủ và tự tạo thư mục cha (VD: thư mục Data/) nếu chưa tồn tại
        DbPath = Path.GetFullPath(dbPath);
        string? dir = Path.GetDirectoryName(DbPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // Cấu hình chuỗi kết nối SQLite tối ưu cho hệ thống nhiều máy khách:
        // - Journal Mode=Wal: Write-Ahead Logging, cho phép NHIỀU người đọc song song với 1 người ghi (cốt lõi cho D6)
        // - Synchronous=Full: ép hệ điều hành ghi hẳn dữ liệu xuống đĩa cứng sau mỗi commit (không mất dữ liệu khi sập nguồn)
        // - BusyTimeout=5000: nếu file đang bận khóa trong tích tắc, chờ tối đa 5 giây thay vì văng lỗi ngay
        _connectionString = $"Data Source={DbPath};Version=3;Journal Mode=Wal;Synchronous=Full;BusyTimeout=5000;";

        // Tạo cấu trúc bảng nếu chưa có và nạp 5 mặt hàng mẫu (SKU-100 = 50)
        InitializeSchemaAndSeed();
    }

    /// <summary>
    /// Mở một kết nối mới tới file SQLite và áp dụng lại các PRAGMA quan trọng cho kết nối đó.
    /// (Mỗi thao tác tự mở và đóng kết nối trong khối 'using' để an toàn tuyệt đối giữa các luồng).
    /// </summary>
    private SQLiteConnection OpenConnection()
    {
        var conn = new SQLiteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    /// <summary>
    /// Khởi tạo toàn bộ 5 bảng CSDL cùng các chỉ mục (Index) nếu chạy lần đầu, và nạp dữ liệu mẫu nếu bảng Products đang trống.
    /// </summary>
    private void InitializeSchemaAndSeed()
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            // Dùng Raw String Literal ("""...""") của C# 11+ để viết SQL nhiều dòng sạch đẹp
            cmd.CommandText = """
                -- 1. Bảng Products: Trạng thái tồn kho hiện tại của từng mặt hàng
                -- NameVersion dùng làm số phiên bản cho cơ chế Optimistic Concurrency Control (D4)
                CREATE TABLE IF NOT EXISTS Products (
                    Sku TEXT PRIMARY KEY,
                    Name TEXT NOT NULL,
                    Quantity INTEGER NOT NULL,
                    NameVersion INTEGER NOT NULL DEFAULT 1,
                    UpdatedAt TEXT NOT NULL,
                    UpdatedBy TEXT NOT NULL
                );

                -- 2. Bảng EventLog: Nhật ký mọi sự kiện thay đổi theo thứ tự tăng dần tuyệt đối (ServerSeq AUTOINCREMENT)
                -- Giúp các chi nhánh kéo bổ sung các sự kiện bị lỡ trong lúc mất mạng (SyncPull theo SinceServerSeq)
                CREATE TABLE IF NOT EXISTS EventLog (
                    ServerSeq INTEGER PRIMARY KEY AUTOINCREMENT,
                    OpId TEXT NOT NULL,
                    EventType TEXT NOT NULL,
                    Sku TEXT NOT NULL,
                    BranchId TEXT NOT NULL,
                    PayloadJson TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL
                );

                -- Đánh chỉ mục trên cột OpId để tra cứu nhanh
                CREATE INDEX IF NOT EXISTS IX_EventLog_OpId ON EventLog(OpId);

                -- 3. Bảng StockTransactions: Lưu lịch sử tất cả phiếu nhập/xuất/tạo hàng
                -- OpId là PRIMARY KEY đảm bảo mức CSDL không bao giờ chứa 2 phiếu trùng nhau (kiểm chứng D5)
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

                -- Chỉ mục phục vụ truy vấn đếm phiếu theo SKU hoặc Chi nhánh nhanh hơn (lệnh 'count' và 'sql' ở D5)
                CREATE INDEX IF NOT EXISTS IX_StockTransactions_Sku ON StockTransactions(Sku);
                CREATE INDEX IF NOT EXISTS IX_StockTransactions_Branch ON StockTransactions(BranchId);

                -- 4. Bảng ConflictLogs: Lưu vết đầy đủ mọi xung đột đổi tên và kết quả người dùng đã chọn (bắt buộc ở D4)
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

                -- 5. Bảng ProcessedOps: "Sổ ghi nhớ chống trùng lặp" (Idempotency Store - cốt lõi của D5)
                -- Mọi OpId đã từng đi qua Server đều được lưu vào đây kèm kết quả ('ACK' hoặc 'CONFLICT')
                CREATE TABLE IF NOT EXISTS ProcessedOps (
                    OpId TEXT PRIMARY KEY,
                    ServerSeq INTEGER NOT NULL,
                    ResultType TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL
                );
                """;
            cmd.ExecuteNonQuery();

            // Kiểm tra bảng Products; chỉ nạp dữ liệu mẫu khi bảng hoàn toàn trống (tránh ghi đè dữ liệu thật khi khởi động lại Server)
            using var countCmd = conn.CreateCommand();
            countCmd.CommandText = "SELECT COUNT(*) FROM Products;";
            long existingCount = Convert.ToInt64(countCmd.ExecuteScalar());
            if (existingCount == 0)
            {
                SeedDefaultProductsInternal(conn);
            }
        }
    }

    /// <summary>
    /// Xóa sạch toàn bộ giao dịch/xung đột/sự kiện cũ và nạp lại 5 sản phẩm mẫu ban đầu (SKU-100 = 50).
    /// Dùng cho lệnh 'reset' trên Console khi muốn chạy lại demo từ kịch bản D1.
    /// </summary>
    public void ResetToSampleData()
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using var clearCmd = conn.CreateCommand();
            clearCmd.Transaction = tx;
            // Xóa dữ liệu 5 bảng và xóa bộ đếm AUTOINCREMENT của EventLog để ServerSeq quay về đếm lại từ 1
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

    /// <summary>
    /// Nạp sẵn 5 mặt hàng mẫu vào bảng Products và ghi sự kiện khởi tạo tương ứng vào EventLog trong cùng 1 Transaction.
    /// </summary>
    private static void SeedDefaultProductsInternal(SQLiteConnection conn)
    {
        string now = DateTime.UtcNow.ToString("O");
        var seedItems = new (string Sku, string Name, int Qty)[]
        {
            ("SKU-100", "But bi", 50),              // Mặt hàng chính dùng cho toàn bộ kịch bản D1 -> D7 (tồn gốc = 50)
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

            // Đóng gói snapshot sản phẩm và ghi nhận vào EventLog để ServerSeq khởi đầu đồng bộ hợp lệ (> 0)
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

    /// <summary>
    /// Lấy số thứ tự sự kiện mới nhất trên Server (ServerSeq). Nếu chưa có sự kiện nào thì trả về 0 nhờ hàm COALESCE.
    /// Lưu ý: hàm chỉ ĐỌC nên không cần giữ _writeLock.
    /// </summary>
    public long GetLatestServerSeq()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(ServerSeq), 0) FROM EventLog;";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>
    /// KỊCH BẢN D6: Chụp toàn bộ dữ liệu hệ thống (SnapshotSeq + Products + Transactions + Conflicts) cho máy khách C mới đăng nhập.
    /// Kỹ thuật quan trọng:
    /// 1. KHÔNG lấy _writeLock -> máy C đọc dữ liệu không làm khựng máy A, B đang bán hàng.
    /// 2. Bọc toàn bộ các câu SELECT trong 1 Transaction trên SQLite chế độ WAL -> SQLite cung cấp "ảnh chụp nhất quán tại 1 thời điểm"
    ///    (Snapshot Isolation): đảm bảo SnapshotSeq khớp chính xác với danh sách Products và Transactions đọc ra.
    /// </summary>
    public FullSnapshotPayload GetFullSnapshot()
    {
        // Chế độ WAL cho phép luồng đọc snapshot chạy song song mà không chặn các luồng ghi đang hoạt động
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

        tx.Commit(); // Kết thúc giao dịch đọc

        return new FullSnapshotPayload
        {
            SnapshotSeq = snapshotSeq,
            Products = products,
            Transactions = transactions,
            Conflicts = conflicts
        };
    }

    /// <summary>
    /// Đồng bộ bổ sung (Incremental Sync): trả về tất cả các sự kiện đã xảy ra sau mốc sinceServerSeq của Client.
    /// Dùng khi máy A có mạng trở lại để kéo về những thay đổi mà máy B đã thực hiện trong lúc A ngoại tuyến.
    /// </summary>
    public SyncEventsPayload GetEventsSince(long sinceServerSeq)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        var events = new List<SyncEventItem>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            // Lấy đúng thứ tự tăng dần ServerSeq để Client áp dụng lại theo đúng trình tự thời gian trên Server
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
                    item.ServerSeq = seq; // Đảm bảo ServerSeq trên object luôn khớp với khóa chính trong bảng
                    events.Add(item);
                }
            }
        }

        // Lấy mốc ServerSeq cao nhất tại đúng thời điểm của transaction này để Client cập nhật mốc LastServerSeq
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

    /// <summary>
    /// HÀM TRỌNG TÂM CỦA SERVER: Xử lý 1 phiếu thao tác gửi từ máy khách trong 1 Transaction ACID nguyên tử.
    /// Bao gồm đầy đủ 3 trụ cột kỹ thuật của bài:
    /// 1. Kiểm tra chống trùng lặp (Idempotency) theo OpId -> giải quyết D5 (ngắt mạng giữa lúc đồng bộ).
    /// 2. Cộng/trừ tồn kho theo Delta có tính giao hoán -> giải quyết D1, D3 (A trừ 5, B trừ 3 ra đúng 37).
    /// 3. Kiểm tra phiên bản lạc quan (Optimistic Concurrency) theo BaseNameVersion -> giải quyết D4 (xung đột đổi tên).
    /// </summary>
    public SubmitOpOutcome SubmitOperation(SubmitOpPayload op)
    {
        // Kiểm tra đầu vào bắt buộc trước khi chạm vào khóa hay CSDL
        if (string.IsNullOrWhiteSpace(op.OpId))
            throw new ArgumentException("OpId is required.");
        if (string.IsNullOrWhiteSpace(op.Sku))
            throw new ArgumentException("Sku is required.");
        if (string.IsNullOrWhiteSpace(op.BranchId))
            throw new ArgumentException("BranchId is required.");

        // Khóa tuần tự hóa mọi thao tác ghi xuống CSDL
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            string now = DateTime.UtcNow.ToString("O");

            // =========================================================================
            // BƯỚC 1: KIỂM TRA CHỐNG TRÙNG PHIẾU - IDEMPOTENCY CHECK (KỊCH BẢN D5)
            // Tình huống: A gửi phiếu #1 lên Server -> Server đã trừ kho thành công nhưng mạng đứt
            // trước khi gói OpAck về tới A -> Khi nối lại mạng, A gửi lại đúng phiếu #1 (cùng OpId).
            // =========================================================================
            var existingProcessed = GetProcessedOp(conn, tx, op.OpId);
            if (existingProcessed != null)
            {
                // Trường hợp 1a: OpId này trước đó từng gây ra xung đột đổi tên (CONFLICT)
                if (existingProcessed.Value.ResultType == "CONFLICT")
                {
                    var existingConflict = GetConflictByOpId(conn, tx, op.OpId);
                    var currentProd = GetProduct(conn, tx, op.Sku);
                    tx.Commit();

                    // Nếu xung đột đó vẫn đang ở trạng thái Pending (chưa được người dùng chọn cách giải quyết)
                    // -> trả lại đúng gói OpConflict để Client mở hộp thoại xử lý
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

                    // Nếu xung đột đó đã được giải quyết xong rồi -> trả ACK (Duplicate=true) để Client dọn hàng chờ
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
                    // Trường hợp 1b: Phiếu nhập/xuất hoặc đổi tên này đã áp dụng thành công trước đó rồi!
                    // TUYỆT ĐỐI KHÔNG CỘNG/TRỪ KHO LẦN 2. Chỉ đọc lại trạng thái hiện tại và trả về OpAck (Duplicate = true)
                    // để Client biết phiếu đã xong và yên tâm xóa khỏi hàng chờ trên đĩa. BroadcastEvent = null vì đã phát tán rồi.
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

            // =========================================================================
            // BƯỚC 2A: XỬ LÝ PHIẾU NHẬP / BÁN / ĐIỀU CHỈNH TỒN KHO (D1, D3, D5, D7)
            // =========================================================================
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

                // CỐT LÕI KỊCH BẢN D3 (Phép cộng giao hoán - Commutative Delta):
                // Không bao giờ gán cứng (product.Quantity = 40), mà luôn cộng dồn chênh lệch (QuantityDelta: bán là số âm, nhập là số dương).
                // Nhờ tính chất giao hoán của phép cộng: 45 + (-3) + (-5) == 45 + (-5) + (-3) == 37.
                // Dù A đồng bộ trước hay B đồng bộ trước, kết quả cuối cùng luôn chính xác là 37, không mất phiếu của bên nào.
                product.Quantity += op.QuantityDelta;
                product.UpdatedAt = now;
                product.UpdatedBy = op.BranchId;

                UpdateProduct(conn, tx, product);

                // Tạo bản ghi phiếu giao dịch để lưu vào StockTransactions (giảng viên truy vấn bảng này ở D5)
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

                // Tạo sự kiện đồng bộ để ghi EventLog và phát tán (Broadcast) cho các chi nhánh khác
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

                // Chèn vào EventLog để SQLite sinh ra mã thứ tự ServerSeq tăng dần duy nhất
                long serverSeq = InsertEventLog(conn, tx, syncEvent);
                syncEvent.ServerSeq = serverSeq;
                stockTx.ServerSeq = serverSeq;

                // Cập nhật lại chuỗi JSON trong EventLog để trường ServerSeq nằm bên trong JSON khớp với cột ServerSeq của bảng
                UpdateEventLogPayload(conn, tx, serverSeq, syncEvent);

                // Lưu phiếu vào StockTransactions và ghi dấu OpId vào ProcessedOps (tất cả nằm chung trong 1 Transaction!)
                InsertStockTransaction(conn, tx, stockTx);
                InsertProcessedOp(conn, tx, op.OpId, serverSeq, "ACK", now);

                // Chốt Transaction: hoặc cả 4 bảng cùng ghi thành công, hoặc không bảng nào đổi (tính nguyên tử Atomicity)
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

            // =========================================================================
            // BƯỚC 2B: XỬ LÝ PHIẾU TẠO MẶT HÀNG MỚI (CreateProduct)
            // =========================================================================
            if (op.OpType == OperationTypes.CreateProduct)
            {
                var existing = GetProduct(conn, tx, op.Sku);
                Product product;
                if (existing == null)
                {
                    // Chưa có mặt hàng này -> chuẩn hóa SKU in hoa và chèn mới với NameVersion = 1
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
                    // Trường hợp 2 chi nhánh ngoại tuyến cùng tạo trùng 1 mã SKU -> không báo lỗi làm mất tồn ban đầu,
                    // mà gộp cộng dồn số lượng ban đầu (QuantityDelta) vào sản phẩm đã tồn tại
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

            // =========================================================================
            // BƯỚC 2C: XỬ LÝ PHIẾU ĐỔI TÊN MẶT HÀNG (KỊCH BẢN D4 - XUNG ĐỘT ĐỔI TÊN)
            // =========================================================================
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

                // KIỂM TRA ĐỒNG THỜI LẠC QUAN (Optimistic Concurrency Control - D4):
                // Khi A đổi tên lúc ngoại tuyến, A gửi kèm BaseNameVersion (VD: v1).
                // Trong lúc đó B đang online đã đổi tên thành "But bi xanh Thien Long" khiến NameVersion trên Server tăng lên v2.
                // Khi A nối mạng và gửi lên: BaseNameVersion (1) != product.NameVersion (2) -> PHÁT HIỆN XUNG ĐỘT!
                if (op.BaseNameVersion != product.NameVersion)
                {
                    // Ngoại lệ thông minh (Hội tụ): nếu tình cờ cả A và B đều đổi sang CÙNG MỘT TÊN giống hệt nhau
                    // thì thực chất không có mâu thuẫn -> chấp nhận luôn (ACK) không cần làm phiền người dùng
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

                    // XUNG ĐỘT THẬT SỰ (VD: A muốn "But bi xanh", Server đang là "But bi xanh Thien Long"):
                    // Tuyệt đối KHÔNG lặng lẽ ghi đè! Tạo bản ghi ConflictRecord với trạng thái Pending và lưu vết vào ConflictLogs.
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

                    // Ghi sự kiện CONFLICT_LOGGED vào EventLog để các máy khác cũng thấy nhật ký xung đột nếu cần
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
                    // Lưu vào ProcessedOps với ResultType = "CONFLICT" để nếu mạng đứt lúc gửi cảnh báo, lần sau nhận lại vẫn trả đúng Conflict này
                    InsertProcessedOp(conn, tx, op.OpId, serverSeq, "CONFLICT", now);

                    tx.Commit();

                    // Trả về Conflict (Ack = null) để TcpInventoryServer gửi gói OpConflict buộc máy A mở hộp thoại chọn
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

                // Không có xung đột (BaseNameVersion == product.NameVersion) -> Đổi tên và TĂNG NameVersion lên +1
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

            // Loại phiếu lạ không nằm trong danh sách hỗ trợ -> hủy Transaction và ném ngoại lệ
            tx.Rollback();
            throw new InvalidOperationException($"Unsupported OpType: {op.OpType}");
        }
    }

    /// <summary>
    /// KỊCH BẢN D4 (PHẦN 2): Xử lý quyết định giải quyết xung đột do người dùng chọn từ hộp thoại trên máy khách.
    /// Hỗ trợ 3 lựa chọn:
    /// - KeepServer: giữ nguyên tên đang có trên Server.
    /// - KeepLocal: ghi đè tên Server bằng tên mà chi nhánh offline đã nhập.
    /// - Custom: ghi đè bằng một tên thứ 3 do người dùng tự gõ mới trong hộp thoại.
    /// </summary>
    public ResolveConflictOutcome ResolveConflict(ResolveConflictPayload req)
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            string now = DateTime.UtcNow.ToString("O");

            // Tìm bản ghi xung đột tương ứng trong CSDL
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

            // Tính Idempotent cho việc giải quyết xung đột: nếu bản ghi không còn Pending (đã xử lý rồi) -> trả thành công ngay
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

            // PHƯƠNG ÁN 1: Người dùng chọn GIỮ TÊN SERVER (KeepServer)
            if (req.Resolution == ConflictResolutions.KeepServer)
            {
                // Không sửa bảng Products; chỉ cập nhật trạng thái và lưu vết kết quả vào bảng ConflictLogs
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
                // Đổi ResultType của OpId gốc trong ProcessedOps từ "CONFLICT" thành "ACK"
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

            // PHƯƠNG ÁN 2 & 3: Người dùng chọn GHI ĐÈ (KeepLocal hoặc Custom)
            // Kiểm tra bảo vệ thêm 1 tầng: trong lúc nhân viên A đang mở hộp thoại phân vân chưa kịp bấm nút,
            // lỡ máy B lại đổi tên thêm lần nữa (NameVersion tăng lên v3) thì KHÔNG được ghi đè mù quáng -> báo VersionChangedAgain để A xem tên mới và chọn lại!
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

            // Xác định tên cuối cùng sẽ áp dụng (lấy tên Local cũ của A hoặc tên Custom mới gõ)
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

            // Cập nhật tên mới vào bảng Products và tăng NameVersion thêm 1
            product.Name = chosenName;
            product.NameVersion += 1;
            product.UpdatedAt = now;
            product.UpdatedBy = req.BranchId;
            UpdateProduct(conn, tx, product);

            // Ghi vết kết quả giải quyết vào ConflictLogs
            conflict.Status = req.Resolution == ConflictResolutions.KeepLocal
                ? ConflictStatuses.ResolvedKeepLocal
                : ConflictStatuses.ResolvedCustom;
            conflict.Resolution = req.Resolution;
            conflict.ResolvedName = chosenName;
            conflict.ResolvedAt = now;
            UpdateConflict(conn, tx, conflict);

            // Ghi EventLog và đánh dấu OpId gốc thành ACK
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

            // Trả về cả Ack (cho A) và BroadcastEvent (để phát tán tên chốt mới xuống cho B, C)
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

    // =========================================================================
    // CÁC HÀM TRUY VẤN PHỤC VỤ LỆNH QUẢN TRỊ CONSOLE TRONG Program.cs
    // =========================================================================

    // Phục vụ lệnh 'products': lấy toàn bộ bảng tồn kho
    public List<Product> GetProducts()
    {
        using var conn = OpenConnection();
        return ReadAllProducts(conn, null);
    }

    // Phục vụ lệnh 'conflicts': lấy toàn bộ nhật ký xung đột
    public List<ConflictRecord> GetConflicts()
    {
        using var conn = OpenConnection();
        return ReadAllConflicts(conn, null);
    }

    // Phục vụ lệnh 'count' (kiểm chứng D5): gom nhóm đếm số phiếu và tổng Delta theo từng (SKU, Chi nhánh, Loại phiếu)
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

    /// <summary>
    /// Phục vụ lệnh 'sql <SELECT ...>' cho giảng viên chạy câu truy vấn kiểm tra trực tiếp trên CSDL.
    /// Chỉ cho phép các câu lệnh ĐỌC (SELECT / WITH / PRAGMA), chặn hoàn toàn INSERT/UPDATE/DELETE/DROP để tránh hỏng dữ liệu lúc demo.
    /// </summary>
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

        // Đọc danh sách tên cột động từ kết quả truy vấn
        var columns = new List<string>();
        for (int i = 0; i < reader.FieldCount; i++)
        {
            columns.Add(reader.GetName(i));
        }

        // Đọc từng dòng dữ liệu và chuyển mọi giá trị sang chuỗi để in thành bảng ra Console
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

    // =========================================================================
    // CÁC HÀM PHỤ NỘI BỘ (HELPER CRUD) CHẠY BÊN TRONG TRANSACTION
    // Tất cả đều dùng Parameterized Query (@param) để tránh lỗi ký tự đặc biệt và chống SQL Injection
    // =========================================================================

    // Kiểm tra xem 1 OpId đã từng được xử lý hay chưa trong bảng ProcessedOps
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

    // Ghi dấu OpId mới vào bảng ProcessedOps (để lần sau gửi trùng sẽ bị bắt lại)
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

    // Cập nhật trạng thái của 1 OpId trong ProcessedOps (VD: chuyển từ "CONFLICT" sang "ACK" sau khi giải quyết xung đột)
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

    // Đọc thông tin 1 mặt hàng theo mã SKU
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

    // Cập nhật toàn bộ thông tin mới (tên, tồn kho, phiên bản tên, thời gian, chi nhánh sửa) của 1 mặt hàng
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

    // Chèn 1 sự kiện vào EventLog và lấy ngay mã ServerSeq vừa được SQLite tự tăng bằng SELECT last_insert_rowid()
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

    // Cập nhật lại cột PayloadJson trong EventLog sau khi đã gán đúng giá trị ServerSeq vào object SyncEventItem
    private static void UpdateEventLogPayload(SQLiteConnection conn, SQLiteTransaction tx, long serverSeq, SyncEventItem item)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE EventLog SET PayloadJson = @json WHERE ServerSeq = @seq;";
        cmd.Parameters.AddWithValue("@seq", serverSeq);
        cmd.Parameters.AddWithValue("@json", JsonSerializer.Serialize(item, ProtocolJson.Options));
        cmd.ExecuteNonQuery();
    }

    // Lưu 1 phiếu giao dịch nhập/xuất/tạo mới vào bảng StockTransactions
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

    // Tra cứu lại phiếu giao dịch cũ theo OpId (dùng khi trả về gói Duplicate ACK ở D5)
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

    // Lưu 1 bản ghi xung đột đổi tên mới vào bảng ConflictLogs (D4)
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

    // Cập nhật thông tin giải quyết xung đột (trạng thái, phương án chọn, tên chốt, thời gian xử lý) vào bảng ConflictLogs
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

    // Tìm bản ghi xung đột theo OpId (dùng khi Client gửi trùng OpId từng gây xung đột)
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

    // Tìm bản ghi xung đột theo ConflictId (dùng khi người dùng gửi gói ResolveConflict)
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

    // Lấy ServerSeq lớn nhất bên trong 1 Transaction đang mở
    private static long GetLatestServerSeqInternal(SQLiteConnection conn, SQLiteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(MAX(ServerSeq), 0) FROM EventLog;";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    // Đọc toàn bộ danh sách sản phẩm sắp theo mã SKU tăng dần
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

    // Đọc toàn bộ danh sách phiếu giao dịch (mới nhất lên đầu theo ServerSeq DESC)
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

    // Đọc toàn bộ danh sách nhật ký xung đột (mới nhất lên đầu theo CreatedAt DESC)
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

    // =========================================================================
    // CÁC HÀM ÁNH XẠ (MAPPER) TỪ DÒNG DỮ LIỆU SQLiteDataReader SANG OBJECT C#
    // =========================================================================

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