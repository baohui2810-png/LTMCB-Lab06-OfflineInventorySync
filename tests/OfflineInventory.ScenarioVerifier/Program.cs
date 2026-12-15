using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using OfflineInventory.Client.Database;
using OfflineInventory.Client.Network;
using OfflineInventory.Server.Database;
using OfflineInventory.Server.Network;
using OfflineInventory.Shared.Models;

namespace OfflineInventory.ScenarioVerifier;

/// <summary>
/// Fault-injecting TCP proxy to simulate real cable unplug / disabled NIC (silent packet blackhole)
/// and abrupt mid-sync network cuts for automated testing of D1..D7.
/// </summary>
internal sealed class FaultyTcpProxy : IAsyncDisposable
{
    private readonly int _targetPort;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<TcpClient> _activeSockets = new();
    private readonly object _lock = new();
    private volatile bool _isBlackholed;
    private volatile bool _rejectNewConnections;
    private Task? _acceptTask;

    public int ListenPort { get; }

    public FaultyTcpProxy(int targetPort)
    {
        _targetPort = targetPort;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        ListenPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    /// <summary>
    /// Simulates pulling the network cable: existing TCP sockets stay open (half-open)
    /// while all traffic silently stalls and new connections are rejected.
    /// </summary>
    public void SimulateCableUnplug()
    {
        _isBlackholed = true;
        _rejectNewConnections = true;
    }

    /// <summary>
    /// Simulates abrupt connection reset + network down.
    /// </summary>
    public void DropAllAndBlock()
    {
        _rejectNewConnections = true;
        _isBlackholed = true;
        CloseActiveSockets();
    }

    /// <summary>
    /// Restores network connectivity.
    /// </summary>
    public void RestoreNetwork()
    {
        _isBlackholed = false;
        _rejectNewConnections = false;
    }

    private void CloseActiveSockets()
    {
        lock (_lock)
        {
            foreach (var s in _activeSockets)
            {
                try { s.Close(); } catch { }
            }
            _activeSockets.Clear();
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var clientSide = await _listener.AcceptTcpClientAsync(ct);
                if (_rejectNewConnections)
                {
                    clientSide.Close();
                    continue;
                }

                var serverSide = new TcpClient { NoDelay = true };
                clientSide.NoDelay = true;
                await serverSide.ConnectAsync(IPAddress.Loopback, _targetPort, ct);

                lock (_lock)
                {
                    _activeSockets.Add(clientSide);
                    _activeSockets.Add(serverSide);
                }

                _ = Task.Run(() => RelayAsync(clientSide, serverSide, ct), ct);
                _ = Task.Run(() => RelayAsync(serverSide, clientSide, ct), ct);
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
            }
        }
    }

    private async Task RelayAsync(TcpClient from, TcpClient to, CancellationToken ct)
    {
        byte[] buffer = new byte[8192];
        try
        {
            var src = from.GetStream();
            var dst = to.GetStream();
            while (!ct.IsCancellationRequested)
            {
                int n = await src.ReadAsync(buffer, ct);
                if (n == 0) break;

                // When blackholed (cable pulled), silently drop bytes without closing socket!
                if (_isBlackholed)
                {
                    await Task.Delay(50, ct);
                    continue;
                }

                await dst.WriteAsync(buffer.AsMemory(0, n), ct);
                await dst.FlushAsync(ct);
            }
        }
        catch
        {
            // Expected on disconnect
        }
        finally
        {
            try { from.Close(); } catch { }
            try { to.Close(); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        CloseActiveSockets();
        if (_acceptTask != null)
        {
            try { await _acceptTask; } catch { }
        }
        _cts.Dispose();
    }
}

/// <summary>
/// End-to-end automated verification harness for Scenarios D1 through D7 over real TCP + SQLite (krt0905).
/// </summary>
internal static class Program
{
    private static async Task<int> Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        string tempDir = Path.Combine(Path.GetTempPath(), $"OfflineInvTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        Console.WriteLine($"=== BAT DAU KIEM THU TU DONG 7 KICH BAN D1..D7 ===");
        Console.WriteLine($"Thu muc tam: {tempDir}\n");

        var serverDb = new ServerDatabase(Path.Combine(tempDir, "server.db"));
        var server = new TcpInventoryServer(0, serverDb, _ => { });
        server.Start();

        await using var proxyA = new FaultyTcpProxy(server.ListeningPort);

        var dbA = new ClientDatabase("CN-A", Path.Combine(tempDir, "client_A.db"));
        var dbB = new ClientDatabase("CN-B", Path.Combine(tempDir, "client_B.db"));

        await using var syncA = new SyncEngine("127.0.0.1", proxyA.ListenPort, dbA) { BatchDelayMs = 90 };
        await using var syncB = new SyncEngine("127.0.0.1", server.ListeningPort, dbB) { BatchDelayMs = 0 };

        ConflictRecord? detectedConflictOnA = null;
        syncA.ConflictDetected += c => detectedConflictOnA = c;

        try
        {
            syncA.Start();
            syncB.Start();

            await WaitUntilAsync(() => syncA.State == ConnectionState.Online && syncB.State == ConnectionState.Online, 5000, "A va B ket noi ban dau");
            await WaitUntilAsync(() => GetQty(dbA, "SKU-100") == 50 && GetQty(dbB, "SKU-100") == 50, 3000, "Snapshot ban dau SKU-100 = 50");

            // =========================================================================
            // D1: Lan truyen co ban (50 -> 45 tren A, B tu hien 45 trong <= 2 giay)
            // =========================================================================
            var swD1 = Stopwatch.StartNew();
            dbA.EnqueueOperation("SKU-100", OperationTypes.StockOut, -5, note: "D1: 50 -> 45");
            syncA.TriggerSync();

            await WaitUntilAsync(() => GetQty(dbB, "SKU-100") == 45, 2000, "D1: B nhan duoc 45 trong <= 2s");
            swD1.Stop();
            Assert(syncA.State == ConnectionState.Online && syncB.State == ConnectionState.Online, "D1: Ca A va B phai Online");
            Assert(GetServerQty(serverDb, "SKU-100") == 45, "D1: Server DB phai la 45");
            Console.WriteLine($"[PASS] D1 - Lan truyen co ban: B tu dong cap nhat 50 -> 45 sau {swD1.ElapsedMilliseconds}ms (yeu cau <= 2000ms).");

            // =========================================================================
            // D2: Ngat mang (Rut day mang / silent blackhole -> A chuyen Offline <= 5s)
            // =========================================================================
            var swD2 = Stopwatch.StartNew();
            proxyA.SimulateCableUnplug();

            await WaitUntilAsync(() => syncA.State == ConnectionState.Offline, 5000, "D2: A chuyen Offline trong <= 5s");
            swD2.Stop();
            Assert(syncB.State == ConnectionState.Online, "D2: B khong bi anh huong van Online");
            Console.WriteLine($"[PASS] D2 - Ngat mang (silent cable unplug): A phat hien Offline sau {swD2.ElapsedMilliseconds}ms (yeu cau <= 5000ms), B van Online.");

            // =========================================================================
            // D3: Hai ben cung tru ton (A offline ban 5, B online ban 3 -> ket qua 37)
            // =========================================================================
            dbA.EnqueueOperation("SKU-100", OperationTypes.StockOut, -5, note: "D3: A ban 5 khi offline");
            Assert(GetQty(dbA, "SKU-100") == 40, "D3: A offline hien tam tinh 40");

            dbB.EnqueueOperation("SKU-100", OperationTypes.StockOut, -3, note: "D3: B ban 3 khi online");
            syncB.TriggerSync();
            await WaitUntilAsync(() => GetServerQty(serverDb, "SKU-100") == 42 && GetQty(dbB, "SKU-100") == 42, 2000, "D3: Server & B = 42");

            proxyA.RestoreNetwork();
            await WaitUntilAsync(
                () => syncA.State == ConnectionState.Online &&
                      dbA.GetPendingCount() == 0 &&
                      GetQty(dbA, "SKU-100") == 37 &&
                      GetQty(dbB, "SKU-100") == 37 &&
                      GetServerQty(serverDb, "SKU-100") == 37,
                6000,
                "D3: Ca A, B va Server hoi tu ve dung 37");
            Console.WriteLine($"[PASS] D3 - Hai ben cung tru ton: A=37, B=37, ServerDB=37 (45 - 5 - 3 = 37).");

            // =========================================================================
            // D4: Hai ben cung doi ten -> phat hien xung dot + hop thoai chon + ghi vet
            // =========================================================================
            proxyA.DropAllAndBlock();
            await WaitUntilAsync(() => syncA.State == ConnectionState.Offline, 5000, "D4: A offline");

            var prodA = dbA.GetProductDisplayRows().First(x => x.Sku == "SKU-100");
            var prodB = dbB.GetProductDisplayRows().First(x => x.Sku == "SKU-100");

            dbA.EnqueueOperation("SKU-100", OperationTypes.RenameProduct, 0,
                newName: "But bi xanh", oldName: prodA.ServerName, baseNameVersion: prodA.NameVersion);

            dbB.EnqueueOperation("SKU-100", OperationTypes.RenameProduct, 0,
                newName: "But bi xanh Thien Long", oldName: prodB.ServerName, baseNameVersion: prodB.NameVersion);
            syncB.TriggerSync();
            await WaitUntilAsync(() => GetServerName(serverDb, "SKU-100") == "But bi xanh Thien Long", 2000, "D4: B doi ten thanh cong");

            proxyA.RestoreNetwork();
            await WaitUntilAsync(() => detectedConflictOnA != null, 6000, "D4: A phat hien xung dot doi ten");
            Assert(detectedConflictOnA!.LocalName == "But bi xanh", "D4: LocalName khop");
            Assert(detectedConflictOnA.ServerName == "But bi xanh Thien Long", "D4: ServerName khop");
            Assert(serverDb.GetConflicts().Any(c => c.ConflictId == detectedConflictOnA.ConflictId && c.Status == ConflictStatuses.Pending),
                "D4: Server phai ghi vet xung dot vao ConflictLogs");

            // User resolves conflict explicitly (e.g., Custom merge or KeepServer / KeepLocal)
            var resolveAck = await syncA.ResolveConflictAsync(
                detectedConflictOnA,
                ConflictResolutions.Custom,
                "But bi xanh Thien Long 0.5mm");
            Assert(resolveAck.Success, "D4: Giai quyet xung dot thanh cong");

            await WaitUntilAsync(
                () => GetServerName(serverDb, "SKU-100") == "But bi xanh Thien Long 0.5mm" &&
                      GetName(dbA, "SKU-100") == "But bi xanh Thien Long 0.5mm" &&
                      GetName(dbB, "SKU-100") == "But bi xanh Thien Long 0.5mm",
                3000,
                "D4: Ca A, B, Server dong nhat ten da chon");
            Assert(serverDb.GetConflicts().Any(c => c.ConflictId == detectedConflictOnA.ConflictId && c.Status == ConflictStatuses.ResolvedCustom),
                "D4: ConflictLogs ghi ro trang thai RESOLVED_CUSTOM");
            Console.WriteLine($"[PASS] D4 - Hai ben cung doi ten: Phat hien xung dot, khong ghi de im lang, da xu ly & ghi vet.");

            // =========================================================================
            // D5: Ngat ngay giua luc dong bo 20 phieu (3 lan ngat-noi lien tiep)
            // =========================================================================
            proxyA.DropAllAndBlock();
            await WaitUntilAsync(() => syncA.State == ConnectionState.Offline, 5000, "D5: A offline");

            for (int i = 1; i <= 20; i++)
            {
                dbA.EnqueueOperation("SKU-100", OperationTypes.StockOut, -1, note: $"D5-Ticket-{i}");
            }
            Assert(dbA.GetPendingCount() == 20, "D5: 20 phieu trong hang cho cuc bo");

            // Reconnect and interrupt mid-sync 3 times!
            for (int cut = 1; cut <= 3; cut++)
            {
                proxyA.RestoreNetwork();
                await Task.Delay(650); // Allow partial sync
                proxyA.DropAllAndBlock();
                await Task.Delay(350);
            }

            proxyA.RestoreNetwork();
            await WaitUntilAsync(
                () => syncA.State == ConnectionState.Online && dbA.GetPendingCount() == 0,
                10000,
                "D5: Dong bo xong toan bo 20 phieu sau 3 lan ngat giua chung");

            var (_, countRows) = serverDb.ExecuteSelectQuery(
                "SELECT COUNT(*) FROM StockTransactions WHERE Sku = 'SKU-100' AND BranchId = 'CN-A' AND Note LIKE 'D5-Ticket-%';");
            int committedD5Count = int.Parse(countRows[0][0]);
            Assert(committedD5Count == 20, $"D5: Phai co dung 20 phieu trong CSDL, thuc te={committedD5Count}");
            Assert(GetServerQty(serverDb, "SKU-100") == 17, $"D5: Ton Server phai la 17 (37-20), thuc te={GetServerQty(serverDb, "SKU-100")}");
            Assert(GetQty(dbA, "SKU-100") == 17, $"D5: Ton tren A phai la 17, thuc te={GetQty(dbA, "SKU-100")}");
            await WaitUntilAsync(() => GetQty(dbB, "SKU-100") == 17, 2000, "D5: B cung cap nhat 17");
            Console.WriteLine($"[PASS] D5 - Ngat giua luc dong bo (3 lan): Dung {committedD5Count}/20 phieu trong CSDL, khong thieu khong trung, ton=17.");

            // =========================================================================
            // D6: May khach thu ba C chua tung dong bo (du lieu trong) + A/B van dung binh thuong
            // =========================================================================
            var dbC = new ClientDatabase("CN-C", Path.Combine(tempDir, "client_C.db"));
            Assert(!dbC.HasInitialSnapshot() && dbC.GetProductDisplayRows().Count == 0, "D6: Du lieu cuc bo C ban dau trong");

            await using var syncC = new SyncEngine("127.0.0.1", server.ListeningPort, dbC);
            syncC.Start();

            // Concurrently do a sale on B while C is connecting/loading snapshot
            dbB.EnqueueOperation("SKU-101", OperationTypes.StockOut, -2, note: "D6: B ban trong luc C tai");
            syncB.TriggerSync();

            await WaitUntilAsync(
                () => syncC.State == ConnectionState.Online &&
                      GetQty(dbC, "SKU-100") == 17 &&
                      GetName(dbC, "SKU-100") == "But bi xanh Thien Long 0.5mm" &&
                      GetQty(dbC, "SKU-101") == 118 &&
                      GetQty(dbA, "SKU-101") == 118,
                5000,
                "D6: C tai day du du lieu khop A va B trong khi B van giao dich binh thuong");
            Console.WriteLine($"[PASS] D6 - May khach thu 3 (C): Tu tai full snapshot + delta (SKU-100=17, SKU-101=118), A & B khong bi chan.");

            // =========================================================================
            // D7: Tat chuong trinh bang Task Manager luc con 5 phieu trong hang cho
            // =========================================================================
            proxyA.DropAllAndBlock();
            await WaitUntilAsync(() => syncA.State == ConnectionState.Offline, 5000, "D7: A offline");

            for (int i = 1; i <= 5; i++)
            {
                dbA.EnqueueOperation("SKU-100", OperationTypes.StockOut, -1, note: $"D7-CrashTest-{i}");
            }
            Assert(dbA.GetPendingCount() == 5, "D7: Da ghi 5 phieu xuong dia");

            // Simulate sudden shutdown & reopen from same SQLite file on disk
            await syncA.DisposeAsync();
            var dbAReopened = new ClientDatabase("CN-A", Path.Combine(tempDir, "client_A.db"));
            Assert(dbAReopened.GetPendingCount() == 5, $"D7: Sau khi mo lai phai con du 5 phieu tren dia, thuc te={dbAReopened.GetPendingCount()}");

            await using var syncAReopened = new SyncEngine("127.0.0.1", proxyA.ListenPort, dbAReopened) { BatchDelayMs = 0 };
            syncAReopened.Start();
            proxyA.RestoreNetwork();

            await WaitUntilAsync(
                () => syncAReopened.State == ConnectionState.Online &&
                      dbAReopened.GetPendingCount() == 0 &&
                      GetServerQty(serverDb, "SKU-100") == 12 &&
                      GetQty(dbAReopened, "SKU-100") == 12 &&
                      GetQty(dbB, "SKU-100") == 12 &&
                      GetQty(dbC, "SKU-100") == 12,
                6000,
                "D7: 5 phieu duoc gui day du sau khi mo lai va noi mang");
            Console.WriteLine($"[PASS] D7 - Tat chuong trinh luc con hang cho: 5 phieu con nguyen tren dia SQLite, dong bo du (SKU-100=12 tren A, B, C, Server).");

            Console.WriteLine("\n==================================================================");
            Console.WriteLine("  TAT CA 7/7 KICH BAN (D1 -> D7) DEU DAT 100%!");
            Console.WriteLine("==================================================================");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"\n[FAIL] {ex}");
            return 1;
        }
        finally
        {
            await server.StopAsync();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static int GetQty(ClientDatabase db, string sku) =>
        db.GetProductDisplayRows().FirstOrDefault(p => p.Sku == sku)?.DisplayedQuantity ?? -99999;

    private static string GetName(ClientDatabase db, string sku) =>
        db.GetProductDisplayRows().FirstOrDefault(p => p.Sku == sku)?.DisplayedName ?? "";

    private static int GetServerQty(ServerDatabase db, string sku) =>
        db.GetProducts().FirstOrDefault(p => p.Sku == sku)?.Quantity ?? -99999;

    private static string GetServerName(ServerDatabase db, string sku) =>
        db.GetProducts().FirstOrDefault(p => p.Sku == sku)?.Name ?? "";

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception($"Assertion failed: {message}");
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs, string description)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate()) return;
            await Task.Delay(40);
        }
        throw new TimeoutException($"Timeout ({timeoutMs}ms) khi cho: {description}");
    }
}
