using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using OfflineInventory.Server.Database;
using OfflineInventory.Server.Network;

namespace OfflineInventory.Server;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        int port = 5050;
        string dbPath = Path.Combine(AppContext.BaseDirectory, "Data", "server_inventory.db");

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out int parsedPort))
            {
                port = parsedPort;
                i++;
            }
            else if (args[i] == "--db" && i + 1 < args.Length)
            {
                dbPath = args[i + 1];
                i++;
            }
        }

        var db = new ServerDatabase(dbPath);
        var server = new TcpInventoryServer(port, db, Log);
        server.Start();

        Console.WriteLine("==================================================================");
        Console.WriteLine("  OFFLINE INVENTORY SYNC - TCP SERVER (DE A - LTMCB)");
        Console.WriteLine("==================================================================");
        Console.WriteLine($"  Port lang nghe : {server.ListeningPort} (0.0.0.0)");
        Console.WriteLine($"  CSDL SQLite    : {db.DbPath}");
        Console.WriteLine("  Dia chi IP LAN de cac may khach ket noi:");
        foreach (string ip in GetLocalIPv4Addresses())
        {
            Console.WriteLine($"    -> {ip}:{server.ListeningPort}");
        }
        Console.WriteLine("------------------------------------------------------------------");
        Console.WriteLine("  Cac lenh ho tro: status | products | count | conflicts | sql <SELECT...> | reset | help | exit");
        Console.WriteLine("==================================================================");

        while (true)
        {
            Console.Write("server> ");
            string? line = Console.ReadLine();
            if (line == null) break;

            string input = line.Trim();
            if (string.IsNullOrEmpty(input)) continue;

            if (input.Equals("exit", StringComparison.OrdinalIgnoreCase) ||
                input.Equals("quit", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            try
            {
                HandleCommand(input, db, server);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[LOI] {ex.Message}");
            }
        }

        await server.StopAsync();
        Console.WriteLine("Server da dung.");
    }

    private static void HandleCommand(string input, ServerDatabase db, TcpInventoryServer server)
    {
        if (input.Equals("help", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("  status                  : Xem chi nhanh dang ket noi & ServerSeq");
            Console.WriteLine("  products                : Xem bang ton kho hien tai trong CSDL");
            Console.WriteLine("  count                   : Dem phieu theo SKU / chi nhanh / loai");
            Console.WriteLine("  conflicts               : Xem lich su xung dot doi ten");
            Console.WriteLine("  sql <SELECT ...>        : Chay truy van SQL truc tiep tren CSDL");
            Console.WriteLine("  reset                   : Dat lai CSDL ve du lieu mau (SKU-100 = 50)");
            Console.WriteLine("  exit                    : Dung server");
            return;
        }

        if (input.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            var sessions = server.GetActiveSessions();
            Console.WriteLine($"Latest ServerSeq: {db.GetLatestServerSeq()} | Clients online: {sessions.Count}");
            foreach (var s in sessions)
            {
                Console.WriteLine($"  - {s.BranchId,-12} | Session={s.SessionId} | Endpoint={s.RemoteEndPoint} | LastActive={(DateTime.UtcNow - s.LastActivityUtc).TotalSeconds:F1}s ago");
            }
            return;
        }

        if (input.Equals("products", StringComparison.OrdinalIgnoreCase))
        {
            var products = db.GetProducts();
            Console.WriteLine($"{"SKU",-10} | {"Ten mat hang",-28} | {"Ton",6} | {"Ver",4} | {"Cap nhat boi",-14}");
            Console.WriteLine(new string('-', 74));
            foreach (var p in products)
            {
                Console.WriteLine($"{p.Sku,-10} | {p.Name,-28} | {p.Quantity,6} | {p.NameVersion,4} | {p.UpdatedBy,-14}");
            }
            return;
        }

        if (input.Equals("count", StringComparison.OrdinalIgnoreCase))
        {
            var summary = db.GetTransactionSummary();
            if (summary.Count == 0)
            {
                Console.WriteLine("Chua co phieu giao dich nao trong StockTransactions.");
                return;
            }
            Console.WriteLine($"{"SKU",-10} | {"Chi nhanh",-12} | {"Loai phieu",-14} | {"So phieu",8} | {"Tong Delta",10}");
            Console.WriteLine(new string('-', 66));
            long grandCount = 0;
            foreach (var row in summary)
            {
                grandCount += row.Count;
                Console.WriteLine($"{row.Sku,-10} | {row.BranchId,-12} | {row.OpType,-14} | {row.Count,8} | {row.TotalDelta,10}");
            }
            Console.WriteLine($"Tong cong: {grandCount} phieu.");
            return;
        }

        if (input.Equals("conflicts", StringComparison.OrdinalIgnoreCase))
        {
            var conflicts = db.GetConflicts();
            if (conflicts.Count == 0)
            {
                Console.WriteLine("Chua co xung dot nao duoc ghi nhan.");
                return;
            }
            foreach (var c in conflicts)
            {
                Console.WriteLine($"[{c.Status}] {c.Sku} | Branch={c.BranchId} | Local='{c.LocalName}' vs Server='{c.ServerName}' (by {c.ServerUpdatedBy}) | Resolved='{c.ResolvedName}'");
            }
            return;
        }

        if (input.Equals("reset", StringComparison.OrdinalIgnoreCase))
        {
            db.ResetToSampleData();
            Console.WriteLine("Da reset CSDL ve du lieu mau (SKU-100 = 50). Cac client nen dang nhap lai hoac xoa local db neu muon test tu dau.");
            return;
        }

        if (input.StartsWith("sql ", StringComparison.OrdinalIgnoreCase))
        {
            string query = input[4..].Trim();
            var (cols, rows) = db.ExecuteSelectQuery(query);
            Console.WriteLine(string.Join(" | ", cols));
            Console.WriteLine(new string('-', Math.Max(40, cols.Count * 16)));
            foreach (var r in rows)
            {
                Console.WriteLine(string.Join(" | ", r));
            }
            Console.WriteLine($"({rows.Count} dong)");
            return;
        }

        Console.WriteLine("Lenh khong hop le. Go 'help' de xem danh sach lenh.");
    }

    private static void Log(string message)
    {
        Console.WriteLine($"\n[{DateTime.Now:HH:mm:ss}] {message}");
        Console.Write("server> ");
    }

    private static IEnumerable<string> GetLocalIPv4Addresses()
    {
        var ips = new List<string> { "127.0.0.1" };
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(ua.Address))
                    {
                        ips.Add(ua.Address.ToString());
                    }
                }
            }
        }
        catch
        {
            // Fallback to localhost only if network interface enumeration fails
        }
        return ips.Distinct();
    }
}
