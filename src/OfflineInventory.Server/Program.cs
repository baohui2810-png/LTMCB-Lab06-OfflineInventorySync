// Khai báo các thư viện chuẩn của .NET phục vụ tầng mạng
using System.Net;                     // Dùng cho lớp IPAddress (kiểm tra địa chỉ IP, Loopback)
using System.Net.NetworkInformation;  // Dùng cho NetworkInterface để quét các card mạng (Wi-Fi, Ethernet) lấy IP LAN
using System.Net.Sockets;             // Dùng cho AddressFamily.InterNetwork (lọc lấy địa chỉ IPv4, bỏ qua IPv6)

// Khai báo 2 namespace nội bộ của project Server
using OfflineInventory.Server.Database; // Chứa lớp ServerDatabase thao tác với CSDL SQLite
using OfflineInventory.Server.Network;  // Chứa lớp TcpInventoryServer xử lý kết nối TCP Socket

// File-scoped namespace (cú pháp C# 10+): toàn bộ code trong file này thuộc namespace OfflineInventory.Server
namespace OfflineInventory.Server;

// Lớp Program là điểm khởi chạy (entry point) của ứng dụng Console Server
// internal: chỉ dùng nội bộ trong project này; static: không cần tạo đối tượng (new Program)
internal static class Program
{
    // Hàm Main bất đồng bộ (async Task) để có thể dùng từ khóa 'await' khi dừng Server (await server.StopAsync())
    // Tham số args: mảng chuỗi chứa các đối số truyền từ dòng lệnh khi chạy (VD: dotnet run -- --port 6000 --db custom.db)
    private static async Task Main(string[] args)
    {
        // Thiết lập bảng mã xuất ra màn hình Console là UTF-8 để hiển thị tiếng Việt có dấu (tên hàng hóa, log) không bị lỗi font
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        // 1. THIẾT LẬP CẤU HÌNH MẶC ĐỊNH CHO SERVER
        int port = 5050; // Cổng TCP mặc định mà Server sẽ mở để chờ các chi nhánh kết nối vào
        // Ghép đường dẫn file CSDL SQLite nằm trong thư mục "Data" đặt ngay cạnh file thực thi (.exe)
        // Dùng AppContext.BaseDirectory giúp đường dẫn luôn chính xác dù chạy từ Visual Studio hay chạy file .exe trực tiếp
        string dbPath = Path.Combine(AppContext.BaseDirectory, "Data", "server_inventory.db");

        // 2. ĐỌC THAM SỐ DÒNG LỆNH (CLI ARGUMENTS) ĐỂ GHI ĐÈ CẤU HÌNH MẶC ĐỊNH (NẾU CÓ)
        for (int i = 0; i < args.Length; i++)
        {
            // Nếu gặp cờ "--port", đảm bảo phía sau còn phần tử (i + 1 < args.Length) và ép kiểu sang số nguyên thành công
            if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out int parsedPort))
            {
                port = parsedPort;
                i++; // Tăng i thêm 1 để bỏ qua giá trị cổng vừa đọc ở vòng lặp kế tiếp
            }
            // Nếu gặp cờ "--db", lấy chuỗi kế tiếp làm đường dẫn file SQLite tùy chỉnh
            else if (args[i] == "--db" && i + 1 < args.Length)
            {
                dbPath = args[i + 1];
                i++; // Bỏ qua phần tử giá trị đường dẫn vừa đọc
            }
        }

        // 3. KHỞI TẠO CSDL VÀ TẦNG MẠNG TCP SERVER
        // Tạo đối tượng quản lý CSDL SQLite (tự tạo file/bảng và dữ liệu mẫu nếu chưa có)
        var db = new ServerDatabase(dbPath);

        // Khởi tạo TCP Server, truyền vào:
        // - port: cổng lắng nghe
        // - db: đối tượng CSDL (Dependency Injection) để Server đọc/ghi dữ liệu khi nhận phiếu từ Client
        // - Log: truyền hàm callback (Action<string>) để các luồng mạng bên trong TcpInventoryServer gọi ngược ra in log lên Console
        var server = new TcpInventoryServer(port, db, Log);

        // Bắt đầu lắng nghe kết nối TCP trên luồng nền (không làm treo hàm Main)
        server.Start();

        // 4. IN THÔNG TIN KHỞI ĐỘNG & DANH SÁCH IP LAN RA MÀN HÌNH
        Console.WriteLine("==================================================================");
        Console.WriteLine("  OFFLINE INVENTORY SYNC - TCP SERVER (DE A - LTMCB)");
        Console.WriteLine("==================================================================");
        // 0.0.0.0 (IPAddress.Any) nghĩa là Server lắng nghe trên MỌI card mạng của máy tính này (Wi-Fi, dây LAN, Localhost)
        Console.WriteLine($"  Port lang nghe : {server.ListeningPort} (0.0.0.0)");
        Console.WriteLine($"  CSDL SQLite    : {db.DbPath}");
        Console.WriteLine("  Dia chi IP LAN de cac may khach ket noi:");

        // Duyệt và in tất cả địa chỉ IPv4 hiện có để các máy khách (A, B, C) nhìn vào và gõ đúng IP khi demo
        foreach (string ip in GetLocalIPv4Addresses())
        {
            Console.WriteLine($"    -> {ip}:{server.ListeningPort}");
        }
        Console.WriteLine("------------------------------------------------------------------");
        Console.WriteLine("  Cac lenh ho tro: status | products | count | conflicts | sql <SELECT...> | reset | help | exit");
        Console.WriteLine("==================================================================");

        // 5. VÒNG LẶP ĐỌC LỆNH QUẢN TRỊ TRỰC TIẾP TRÊN CONSOLE (REPL - Read-Eval-Print Loop)
        // Giúp luồng chính tiếp tục chạy giữ cho Server sống, đồng thời cho phép giảng viên/nhóm kiểm tra CSDL ngay tại chỗ
        while (true)
        {
            Console.Write("server> ");
            string? line = Console.ReadLine(); // Chờ người dùng gõ lệnh và nhấn Enter
            if (line == null) break;           // Thoát nếu luồng nhập chuẩn (stdin) bị đóng (VD: Ctrl+Z / Ctrl+C)

            string input = line.Trim();        // Cắt bỏ khoảng trắng thừa ở đầu và cuối lệnh
            if (string.IsNullOrEmpty(input)) continue; // Nếu chỉ bấm Enter trống thì hiện lại dấu nhắc "server> "

            // Nếu gõ "exit" hoặc "quit" (không phân biệt hoa/thường) -> thoát vòng lặp để tắt Server an toàn
            if (input.Equals("exit", StringComparison.OrdinalIgnoreCase) ||
                input.Equals("quit", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            // Bọc trong try-catch để nếu người dùng gõ sai cú pháp SQL hoặc gặp lỗi khi chạy lệnh,
            // chương trình chỉ báo lỗi chứ KHÔNG bị crash (sập) cả Server đang chạy
            try
            {
                HandleCommand(input, db, server);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[LOI] {ex.Message}");
            }
        }

        // 6. DỪNG SERVER AN TOÀN (GRACEFUL SHUTDOWN)
        // Đóng TcpListener, hủy các luồng nền và ngắt kết nối gọn gàng với các máy khách trước khi kết thúc chương trình
        await server.StopAsync();
        Console.WriteLine("Server da dung.");
    }

    /// <summary>
    /// Phân tích chuỗi lệnh người dùng nhập trên Console và gọi hàm tương ứng từ ServerDatabase hoặc TcpInventoryServer.
    /// </summary>
    private static void HandleCommand(string input, ServerDatabase db, TcpInventoryServer server)
    {
        // Lệnh 'help': Liệt kê hướng dẫn sử dụng tất cả các lệnh quản trị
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

        // Lệnh 'status': Kiểm tra số thứ tự đồng bộ mới nhất (ServerSeq) và danh sách các máy khách đang online
        // Rất hữu ích khi demo D2 (kiểm tra A đã rớt phiên chưa) và D6 (kiểm tra C đã vào hệ thống chưa)
        if (input.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            var sessions = server.GetActiveSessions();
            Console.WriteLine($"Latest ServerSeq: {db.GetLatestServerSeq()} | Clients online: {sessions.Count}");
            foreach (var s in sessions)
            {
                // Tính số giây kể từ lần gần nhất máy khách này gửi gói tin (PING hoặc phiếu) đến Server
                // Định dạng {-12}: căn trái rộng 12 ký tự; {F1}: làm tròn 1 chữ số thập phân
                Console.WriteLine($"  - {s.BranchId,-12} | Session={s.SessionId} | Endpoint={s.RemoteEndPoint} | LastActive={(DateTime.UtcNow - s.LastActivityUtc).TotalSeconds:F1}s ago");
            }
            return;
        }

        // Lệnh 'products': In bảng tồn kho thực tế đang lưu trong CSDL SQLite
        // Dùng để đối chiếu nhanh số tồn 45 (D1), số tồn 37 (D3) và tên + NameVersion mới nhất (D4)
        if (input.Equals("products", StringComparison.OrdinalIgnoreCase))
        {
            var products = db.GetProducts();
            // In dòng tiêu đề bảng với độ rộng cột cố định (âm = căn trái, dương = căn phải)
            Console.WriteLine($"{"SKU",-10} | {"Ten mat hang",-28} | {"Ton",6} | {"Ver",4} | {"Cap nhat boi",-14}");
            Console.WriteLine(new string('-', 74)); // Vẽ đường kẻ ngang gồm 74 dấu '-'
            foreach (var p in products)
            {
                Console.WriteLine($"{p.Sku,-10} | {p.Name,-28} | {p.Quantity,6} | {p.NameVersion,4} | {p.UpdatedBy,-14}");
            }
            return;
        }

        // Lệnh 'count': Thống kê tổng hợp số lượng phiếu và tổng Delta theo từng nhóm (SKU, Chi nhánh, Loại phiếu)
        // Dùng trực tiếp để kiểm chứng kịch bản D5 (đúng 20 phiếu, không thiếu, không trùng) và D7 (đủ 5 phiếu)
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
            long grandCount = 0; // Biến cộng dồn tổng số phiếu toàn hệ thống
            foreach (var row in summary)
            {
                grandCount += row.Count;
                Console.WriteLine($"{row.Sku,-10} | {row.BranchId,-12} | {row.OpType,-14} | {row.Count,8} | {row.TotalDelta,10}");
            }
            Console.WriteLine($"Tong cong: {grandCount} phieu.");
            return;
        }

        // Lệnh 'conflicts': In toàn bộ nhật ký xung đột đổi tên đã được ghi vết trong CSDL
        // Dùng để chứng minh yêu cầu D4: hệ thống phát hiện xung đột, không âm thầm ghi đè và có lưu vết đầy đủ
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

        // Lệnh 'reset': Đưa CSDL về trạng thái sạch ban đầu (SKU-100 = 50) để chuẩn bị demo lại từ D1
        if (input.Equals("reset", StringComparison.OrdinalIgnoreCase))
        {
            db.ResetToSampleData();
            Console.WriteLine("Da reset CSDL ve du lieu mau (SKU-100 = 50). Cac client nen dang nhap lai hoac xoa local db neu muon test tu dau.");
            return;
        }

        // Lệnh 'sql <câu SELECT>': Cho phép giảng viên gõ câu truy vấn SQL trực tiếp ngay trên Console Server
        // Rất tiện cho kịch bản D5 (VD: sql SELECT COUNT(*) FROM StockTransactions WHERE Sku='SKU-100') mà không cần mở phần mềm DB Browser
        if (input.StartsWith("sql ", StringComparison.OrdinalIgnoreCase))
        {
            // Cắt bỏ 4 ký tự đầu ("sql ") bằng cú pháp Range [4..] của C# để lấy nguyên câu truy vấn SQL phía sau
            string query = input[4..].Trim();

            // Gọi hàm thực thi SELECT trong ServerDatabase, trả về dạng Tuple gồm: danh sách tên cột (cols) và danh sách các dòng dữ liệu (rows)
            var (cols, rows) = db.ExecuteSelectQuery(query);

            // Ghép tên các cột cách nhau bằng " | " để in dòng tiêu đề
            Console.WriteLine(string.Join(" | ", cols));
            // Vẽ đường kẻ ngang co giãn theo số cột (tối thiểu 40 ký tự)
            Console.WriteLine(new string('-', Math.Max(40, cols.Count * 16)));
            // In từng dòng kết quả truy vấn
            foreach (var r in rows)
            {
                Console.WriteLine(string.Join(" | ", r));
            }
            Console.WriteLine($"({rows.Count} dong)");
            return;
        }

        // Trường hợp người dùng gõ lệnh không khớp với bất kỳ từ khóa nào ở trên
        Console.WriteLine("Lenh khong hop le. Go 'help' de xem danh sach lenh.");
    }

    /// <summary>
    /// Hàm callback ghi nhật ký sự kiện mạng (được truyền vào TcpInventoryServer).
    /// Xuống dòng trước (\n) để không in đè lên chữ "server> ", ghi kèm giờ hiện tại, rồi in lại dấu nhắc "server> ".
    /// </summary>
    private static void Log(string message)
    {
        Console.WriteLine($"\n[{DateTime.Now:HH:mm:ss}] {message}");
        Console.Write("server> ");
    }

    /// <summary>
    /// Quét toàn bộ card mạng đang hoạt động trên máy tính để liệt kê các địa chỉ IPv4 LAN.
    /// Giúp người dùng biết cần điền IP nào vào các máy khách khác trong cùng mạng khi demo.
    /// </summary>
    private static IEnumerable<string> GetLocalIPv4Addresses()
    {
        // Luôn đưa sẵn địa chỉ loopback 127.0.0.1 (dùng khi test nội bộ trên cùng 1 máy)
        var ips = new List<string> { "127.0.0.1" };
        try
        {
            // Duyệt qua tất cả giao diện mạng của hệ điều hành (Wi-Fi, Ethernet, VPN, ảo...)
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                // Bỏ qua các card mạng đang tắt / không kết nối
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                // Bỏ qua card mạng vòng lặp nội bộ (Loopback) vì đã thêm 127.0.0.1 ở trên rồi
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                // Duyệt qua danh sách địa chỉ IP Unicast (IP định danh riêng) gắn trên card mạng đó
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    // Chỉ giữ lại địa chỉ IPv4 (InterNetwork), loại bỏ IPv6 (InterNetworkV6) và kiểm tra lại không phải Loopback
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
            // Nếu hệ điều hành chặn quyền đọc thông tin card mạng thì im lặng bỏ qua, chỉ trả về "127.0.0.1"
        }

        // Dùng LINQ Distinct() để loại bỏ các địa chỉ IP bị trùng lặp trước khi trả về
        return ips.Distinct();
    }
}