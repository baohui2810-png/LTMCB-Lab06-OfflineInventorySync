// Khai báo các thư viện chuẩn của .NET
using System.Collections.Concurrent;    // Dùng cho ConcurrentDictionary (từ điển an toàn đa luồng để lưu danh sách Client)
using System.Net;                       // Dùng cho IPAddress, IPEndPoint
using System.Net.Sockets;               // Dùng cho TcpListener, TcpClient, NetworkStream (tầng mạng TCP thuần theo đề bài)
using OfflineInventory.Server.Database; // Chứa ServerDatabase để đọc/ghi SQLite
using OfflineInventory.Shared.Protocol; // Chứa PacketEnvelope, MessageType, TcpPacketFraming, ProtocolJson dùng chung

namespace OfflineInventory.Server.Network;

/// <summary>
/// Đại diện cho một phiên kết nối TCP đang hoạt động của 1 máy khách (chi nhánh) trên Server.
/// sealed: không cho phép kế thừa để tối ưu hiệu năng.
/// IDisposable: quản lý giải phóng tài nguyên không được GC thu dọn tự động (Socket, NetworkStream, SemaphoreSlim).
/// </summary>
public sealed class ClientSession : IDisposable
{
    // Mã phiên ngắn gọn (8 ký tự đầu của GUID dạng không gạch ngang) dùng để phân biệt các kết nối trong log và khi broadcast
    public string SessionId { get; } = Guid.NewGuid().ToString("N")[..8];

    // Tên/Mã chi nhánh (VD: BRANCH-A). Mặc định là "UNKNOWN" cho đến khi Client gửi gói tin Hello khai báo danh tính
    public string BranchId { get; set; } = "UNKNOWN";

    // Lưu sẵn chuỗi IP:Port của máy khách (VD: 192.168.1.20:54321) để in log kể cả sau khi socket đã đóng
    public string RemoteEndPoint { get; }

    // Đối tượng TCP Socket tầng dưới đại diện cho kết nối với máy khách này
    public TcpClient TcpClient { get; }

    // Luồng đọc/ghi byte trực tiếp trên kết nối TCP
    public NetworkStream Stream { get; }

    // Khóa bất đồng bộ (chỉ cho tối đa 1 luồng đi qua cùng lúc):
    // Cực kỳ quan trọng vì nhiều luồng có thể muốn ghi vào cùng 1 NetworkStream (VD: luồng trả lời Pong và luồng BroadcastEvent).
    // Nếu không có WriteLock, byte của 2 gói tin sẽ bị trộn lẫn vào nhau gây hỏng khung gói tin (corrupted frame).
    public SemaphoreSlim WriteLock { get; } = new(1, 1);

    // Thời điểm gần nhất (giờ quốc tế UTC) Server nhận được bất kỳ gói tin nào từ Client này (dùng để Watchdog phát hiện rớt mạng ngầm)
    public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;

    // Cờ trạng thái đã giải phóng tài nguyên chưa (0 = chưa, 1 = đã Dispose). Dùng kiểu int thay vì bool để thao tác nguyên tử với Interlocked/Volatile
    private int _disposed;

    public ClientSession(TcpClient tcpClient)
    {
        TcpClient = tcpClient;

        // Tắt thuật toán Nagle (Nagle's Algorithm):
        // Mặc định TCP hay gom các gói nhỏ chờ khoảng 40-200ms rồi mới gửi. Bật NoDelay = true giúp gói tin Pong, OpAck, BroadcastEvent
        // đi ngay lập tức, giảm độ trễ để đáp ứng yêu cầu lan truyền trong vòng 2 giây (kịch bản D1).
        TcpClient.NoDelay = true;

        // Lấy luồng đọc/ghi gắn với socket
        Stream = tcpClient.GetStream();

        // Trích xuất IP và Port của đầu kia
        RemoteEndPoint = tcpClient.Client.RemoteEndPoint?.ToString() ?? "unknown";
    }

    /// <summary>
    /// Gửi 1 gói tin (PacketEnvelope) xuống máy khách này một cách an toàn đa luồng.
    /// </summary>
    public async Task SendAsync(PacketEnvelope envelope, CancellationToken cancellationToken)
    {
        // Đọc cờ _disposed an toàn giữa các luồng CPU (Volatile.Read đảm bảo luôn đọc giá trị mới nhất trong RAM, không dùng cache cũ).
        // Nếu phiên đã bị đóng thì thoát ngay, tránh lỗi ObjectDisposedException.
        if (Volatile.Read(ref _disposed) == 1) return;

        // Gọi lớp đóng khung gói tin (TcpPacketFraming) để ghi độ dài + nội dung JSON vào Stream dưới sự bảo vệ của WriteLock.
        // ConfigureAwait(false): báo với .NET không cần quay lại luồng ngữ cảnh cũ sau khi await xong -> tăng hiệu năng cho Server.
        await TcpPacketFraming.SendAsync(Stream, envelope, WriteLock, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Đóng kết nối và giải phóng toàn bộ tài nguyên của phiên một cách an toàn (gọi nhiều lần từ nhiều luồng cùng lúc cũng không lỗi).
    /// </summary>
    public void Dispose()
    {
        // Interlocked.Exchange gán _disposed = 1 và trả về giá trị CŨ trong 1 thao tác nguyên tử (atomic).
        // Nếu giá trị cũ đã là 1 nghĩa là có luồng khác đã/đang Dispose rồi -> return ngay (tránh double-dispose khi Watchdog, Broadcast và HandleClient cùng gọi).
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        // Đóng từng thành phần trong try-catch rỗng để đảm bảo 1 thành phần lỗi không ngăn việc giải phóng các thành phần còn lại
        try { Stream.Dispose(); } catch { }
        try { TcpClient.Close(); } catch { }
        try { TcpClient.Dispose(); } catch { }
        WriteLock.Dispose();
    }
}

/// <summary>
/// Máy chủ TCP đa luồng tự viết hoàn toàn bằng TcpListener (không dùng SignalR/gRPC/WebSocket).
/// Đảm nhận: chấp nhận nhiều máy khách đồng thời, giám sát Heartbeat, định tuyến gói tin đồng bộ/xung đột và phát tán sự kiện (Broadcast).
/// </summary>
public sealed class TcpInventoryServer
{
    private readonly int _port;                // Cổng cấu hình ban đầu (VD: 5050; nếu truyền 0 thì hệ điều hành tự chọn cổng trống)
    private readonly ServerDatabase _db;       // Tham chiếu tới lớp thao tác CSDL SQLite
    private readonly Action<string> _log;      // Hàm callback để đẩy dòng nhật ký ra Console (Program.Log)

    // Danh sách tất cả máy khách đang kết nối (Key = SessionId, Value = ClientSession).
    // Dùng ConcurrentDictionary để nhiều luồng (Accept, HandleClient, Watchdog, Broadcast) thêm/xóa/duyệt đồng thời không cần khóa thủ công.
    private readonly ConcurrentDictionary<string, ClientSession> _sessions = new();

    // Ngưỡng thời gian không hoạt động tối đa (10 giây). Nếu quá 10s Client không gửi Ping hay gói tin nào -> coi như đã rớt mạng (kết nối nửa mở / half-open)
    private readonly TimeSpan _idleTimeout = TimeSpan.FromSeconds(10);

    private TcpListener? _listener;            // Đối tượng lắng nghe kết nối TCP đến
    private CancellationTokenSource? _cts;     // Nguồn phát tín hiệu hủy dùng chung để dừng toàn bộ vòng lặp nền khi tắt Server
    private Task? _acceptTask;                 // Tham chiếu tới tác vụ nền đang chạy AcceptLoopAsync
    private Task? _watchdogTask;               // Tham chiếu tới tác vụ nền đang chạy WatchdogLoopAsync

    // Cổng thực tế mà Server đang lắng nghe (hữu ích nếu _port = 0 hoặc cần hiển thị ra màn hình)
    public int ListeningPort { get; private set; }

    public TcpInventoryServer(int port, ServerDatabase db, Action<string> log)
    {
        _port = port;
        _db = db;
        _log = log;
    }

    // Trả về bản chụp (mảng cố định) danh sách các phiên đang online để lệnh 'status' trong Program.cs duyệt an toàn
    public IReadOnlyCollection<ClientSession> GetActiveSessions() => _sessions.Values.ToArray();

    /// <summary>
    /// Mở cổng TCP và khởi chạy 2 vòng lặp nền: lắng nghe kết nối mới (Accept) và quét kết nối chết (Watchdog).
    /// </summary>
    public void Start()
    {
        _cts = new CancellationTokenSource();

        // IPAddress.Any (0.0.0.0) cho phép nhận kết nối từ mọi card mạng (Wi-Fi, dây LAN, localhost) để các máy khác trong mạng nối vào được
        _listener = new TcpListener(IPAddress.Any, _port);
        _listener.Start();

        // Đọc lại cổng thực tế hệ điều hành đã cấp cho TcpListener
        ListeningPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

        // Chạy 2 vòng lặp trên ThreadPool để hàm Start() trả về ngay, không chặn luồng Console chính
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _watchdogTask = Task.Run(() => WatchdogLoopAsync(_cts.Token));
    }

    /// <summary>
    /// Dừng Server một cách gọn gàng (Graceful Shutdown): hủy token, đóng listener, ngắt mọi Client và chờ 2 vòng lặp nền kết thúc hẳn.
    /// </summary>
    public async Task StopAsync()
    {
        if (_cts == null) return;

        // Phát tín hiệu dừng cho tất cả các vòng lặp đang theo dõi _cts.Token
        _cts.Cancel();

        // Đóng cổng lắng nghe để AcceptTcpClientAsync lập tức thoát
        try { _listener?.Stop(); } catch { }

        // Đóng toàn bộ socket của các máy khách đang nối
        foreach (var kv in _sessions)
        {
            kv.Value.Dispose();
        }
        _sessions.Clear();

        // Chờ 2 tác vụ nền kết thúc hoàn toàn trước khi thoát chương trình (bọc try-catch để bỏ qua OperationCanceledException)
        if (_acceptTask != null)
        {
            try { await _acceptTask.ConfigureAwait(false); } catch { }
        }
        if (_watchdogTask != null)
        {
            try { await _watchdogTask.ConfigureAwait(false); } catch { }
        }
    }

    /// <summary>
    /// Vòng lặp liên tục đón nhận các kết nối TCP mới đến từ các chi nhánh.
    /// </summary>
    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                // Chờ bất đồng bộ cho đến khi có 1 máy khách thực hiện bắt tay TCP (3-way handshake) thành công
                TcpClient client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);

                // Bọc TcpClient thành ClientSession và lưu vào từ điển quản lý phiên
                var session = new ClientSession(client);
                _sessions[session.SessionId] = session;
                _log($"[+] Ket noi moi {session.SessionId} tu {session.RemoteEndPoint}");

                // Giao việc đọc/xử lý gói tin của Client này cho một Task độc lập (fire-and-forget "_ =").
                // Nhờ đó AcceptLoop quay lại chờ kết nối tiếp theo ngay lập tức, và các máy A, B, C hoạt động song song không chặn nhau (kịch bản D6).
                _ = Task.Run(() => HandleClientAsync(session, ct), ct);
            }
            catch (OperationCanceledException)
            {
                // Server đang dừng chủ động qua ct.Cancel() -> thoát vòng lặp êm đẹp
                break;
            }
            catch (ObjectDisposedException)
            {
                // _listener đã bị Stop() -> thoát vòng lặp
                break;
            }
            catch (Exception ex)
            {
                // Ghi log nếu có lỗi mạng cục bộ rồi tiếp tục vòng lặp để không làm chết Server
                _log($"[!] Loi accept TCP: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Vòng lặp "chó canh cổng" (Watchdog): cứ mỗi 2 giây quét toàn bộ phiên đang nối để dọn các máy đã đứt mạng ngầm.
    /// Vì khi rút dây mạng/tắt Wi-Fi đột ngột (D2), TCP không gửi gói FIN nên Server không biết ngay; Watchdog giúp thu dọn các "kết nối ma" này.
    /// </summary>
    private async Task WatchdogLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Ngủ 2 giây trước mỗi lượt kiểm tra
                await Task.Delay(2000, ct).ConfigureAwait(false);

                // Tính mốc thời gian giới hạn: những phiên im lặng trước mốc này (quá 10 giây) bị coi là đã chết
                DateTime cutoff = DateTime.UtcNow - _idleTimeout;

                foreach (var session in _sessions.Values)
                {
                    if (session.LastActivityUtc < cutoff)
                    {
                        _log($"[-] Timeout heartbeat: dong ket noi {session.BranchId} ({session.SessionId})");
                        // Xóa khỏi danh sách và Dispose socket -> đồng thời làm luồng HandleClientAsync đang chờ đọc của máy đó tự thoát ra
                        RemoveSession(session);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Vòng lặp đọc tuần tự từng gói tin cho RIÊNG 1 máy khách cho đến khi máy đó ngắt kết nối hoặc hết thời gian chờ.
    /// </summary>
    private async Task HandleClientAsync(ClientSession session, CancellationToken serverCt)
    {
        try
        {
            while (!serverCt.IsCancellationRequested)
            {
                // Tạo token kết hợp (LinkedToken): sẽ bị hủy nếu Server tắt (serverCt) HOẶC nếu chờ đọc quá lâu (10s + 2s = 12s).
                // Đây là lớp bảo vệ thứ 2 song song với Watchdog để tránh việc ReadAsync bị treo vĩnh viễn khi mất mạng đột ngột.
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                readCts.CancelAfter(_idleTimeout + TimeSpan.FromSeconds(2));

                // Đọc trọn vẹn 1 gói tin đã đóng khung (Framing giải quyết bài toán dính gói / cắt gói của luồng byte TCP)
                PacketEnvelope? packet = await TcpPacketFraming.ReceiveAsync(session.Stream, readCts.Token)
                    .ConfigureAwait(false);

                // packet == null nghĩa là đầu kia đã chủ động đóng socket gọn gàng (nhận được EOF / 0 byte)
                if (packet == null)
                {
                    break;
                }

                // Có gói tin hợp lệ -> cập nhật mốc hoạt động mới nhất để Watchdog biết kết nối vẫn sống
                session.LastActivityUtc = DateTime.UtcNow;

                // Chuyển gói tin sang hàm điều phối nghiệp vụ
                await HandlePacketAsync(session, packet, serverCt).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Quá hạn chờ đọc (idle timeout) hoặc Server đang tắt -> thoát bình thường, không cần in lỗi đỏ
        }
        catch (IOException)
        {
            // Kết nối bị đứt ngang đột ngột (rút dây mạng, tắt Wi-Fi ở D2/D5, hoặc tắt app bằng Task Manager ở D7)
        }
        catch (Exception ex)
        {
            // Các lỗi bất ngờ khác (VD: JSON sai định dạng, lỗi đọc DB...)
            _log($"[!] Loi xu ly client {session.BranchId} ({session.SessionId}): {ex.Message}");
        }
        finally
        {
            // Khối finally luôn chạy dù thoát bằng đường nào: đảm bảo không rò rỉ socket và xóa sạch phiên khỏi danh sách online
            _log($"[-] Ngat ket noi {session.BranchId} ({session.SessionId} - {session.RemoteEndPoint})");
            RemoveSession(session);
        }
    }

    /// <summary>
    /// Bộ định tuyến trung tâm (Dispatcher): kiểm tra loại gói tin (packet.Type) để xử lý tương ứng với từng kịch bản D1–D7.
    /// </summary>
    private async Task HandlePacketAsync(ClientSession session, PacketEnvelope packet, CancellationToken ct)
    {
        switch (packet.Type)
        {
            // 1. NHỊP TIM KIỂM TRA KẾT NỐI (HEARTBEAT - KỊCH BẢN D2)
            case MessageType.Ping:
                {
                    var ping = ProtocolJson.DeserializePayload<PingPayload>(packet);
                    // Tạo gói Pong phản hồi lại đúng TimestampMs của Client (để Client đo độ trễ RTT nếu muốn)
                    // kèm CurrentServerSeq (để Client biết mình có đang bị thiếu sự kiện mới nào trên Server không).
                    // Giữ nguyên packet.CorrelationId để Client khớp cặp Request-Response.
                    var pong = ProtocolJson.Create(
                        MessageType.Pong,
                        new PongPayload
                        {
                            TimestampMs = ping.TimestampMs,
                            CurrentServerSeq = _db.GetLatestServerSeq()
                        },
                        packet.CorrelationId);
                    await session.SendAsync(pong, ct).ConfigureAwait(false);
                    break;
                }

            // 2. BẮT TAY ĐĂNG NHẬP & TẢI DỮ LIỆU BAN ĐẦU (KỊCH BẢN D6)
            case MessageType.Hello:
                {
                    var hello = ProtocolJson.DeserializePayload<HelloPayload>(packet);
                    // Gán tên chi nhánh cho phiên; nếu Client để trống thì tự đặt tên mặc định kèm SessionId
                    session.BranchId = string.IsNullOrWhiteSpace(hello.BranchId) ? $"BRANCH-{session.SessionId}" : hello.BranchId.Trim();

                    // Xác định Client có cần tải lại toàn bộ kho không:
                    // Đúng khi máy chưa từng có dữ liệu cục bộ (máy C mới tinh ở D6) hoặc chưa có mốc LastServerSeq hợp lệ (<= 0)
                    bool needFullSnapshot = !hello.HasLocalSnapshot || hello.LastServerSeq <= 0;

                    _log($"[HELLO] Chi nhanh '{session.BranchId}' dang nhap (LastSeq={hello.LastServerSeq}, NeedSnapshot={needFullSnapshot})");

                    // Trả lời HelloAck xác nhận đăng nhập thành công, báo ServerSeq mới nhất và có gửi kèm FullSnapshot hay không
                    var ack = ProtocolJson.Create(
                        MessageType.HelloAck,
                        new HelloAckPayload
                        {
                            BranchId = session.BranchId,
                            CurrentServerSeq = _db.GetLatestServerSeq(),
                            FullSnapshotRequired = needFullSnapshot,
                            ServerTimeUtc = DateTime.UtcNow.ToString("O") // Chuẩn ISO 8601 (VD: 2026-12-15T07:54:00.0000000Z)
                        },
                        packet.CorrelationId);
                    await session.SendAsync(ack, ct).ConfigureAwait(false);

                    if (needFullSnapshot)
                    {
                        // KỊCH BẢN D6: Đọc ảnh chụp nhất quán toàn bộ sản phẩm + phiếu từ SQLite chế độ WAL.
                        // Chế độ WAL cho phép luồng đọc snapshot cho máy C chạy đồng thời mà không chặn máy A, B đang ghi/bán hàng.
                        var snapshot = _db.GetFullSnapshot();
                        var snapPacket = ProtocolJson.Create(MessageType.FullSnapshot, snapshot);
                        await session.SendAsync(snapPacket, ct).ConfigureAwait(false);
                        _log($"[SNAPSHOT] Da gui {snapshot.Products.Count} mat hang, {snapshot.Transactions.Count} phieu cho '{session.BranchId}' (Seq={snapshot.SnapshotSeq})");
                    }
                    break;
                }

            // 3. ĐỒNG BỘ BỔ SUNG PHẦN THIẾU (INCREMENTAL SYNC PULL)
            // Dùng khi máy khách (VD: máy A sau khi có mạng lại) đã có dữ liệu cũ đến mốc SinceServerSeq, chỉ cần kéo các sự kiện xảy ra trong lúc mình offline
            case MessageType.SyncPull:
                {
                    var pull = ProtocolJson.DeserializePayload<SyncPullPayload>(packet);
                    var events = _db.GetEventsSince(pull.SinceServerSeq);
                    var reply = ProtocolJson.Create(MessageType.SyncEvents, events, packet.CorrelationId);
                    await session.SendAsync(reply, ct).ConfigureAwait(false);
                    break;
                }

            // 4. NHẬN PHIẾU NGHIỆP VỤ TỪ CHI NHÁNH (NHẬP/BÁN DELTA HOẶC ĐỔI TÊN - KỊCH BẢN D1, D3, D4, D5, D7)
            case MessageType.SubmitOp:
                {
                    var op = ProtocolJson.DeserializePayload<SubmitOpPayload>(packet);

                    // Đẩy vào ServerDatabase xử lý trong Transaction:
                    // - Trừ/cộng tồn theo Delta (D3)
                    // - Kiểm tra trùng OpId chống nhân đôi phiếu (D5)
                    // - So sánh BaseNameVersion phát hiện xung đột đổi tên (D4)
                    var outcome = _db.SubmitOperation(op);

                    if (outcome.Conflict != null)
                    {
                        // KỊCH BẢN D4: Phát hiện xung đột đổi tên -> KHÔNG âm thầm ghi đè, gửi gói OpConflict về cho Client hiện hộp thoại xử lý
                        _log($"[CONFLICT] {op.BranchId} doi ten {op.Sku}: '{outcome.Conflict.Conflict.LocalName}' vs Server '{outcome.Conflict.Conflict.ServerName}' (Base v{op.BaseNameVersion} != Server v{outcome.Conflict.Conflict.ServerVersion})");
                        var conflictPacket = ProtocolJson.Create(MessageType.OpConflict, outcome.Conflict, packet.CorrelationId);
                        await session.SendAsync(conflictPacket, ct).ConfigureAwait(false);
                    }
                    else if (outcome.Ack != null)
                    {
                        // Xử lý thành công hoặc là phiếu gửi lặp đã từng áp dụng (Duplicate = true trong kịch bản D5 -> Idempotent).
                        // Cả hai trường hợp đều trả OpAck về để Client yên tâm đánh dấu đã đồng bộ và xóa khỏi hàng chờ trên đĩa.
                        string dupTag = outcome.Ack.Duplicate ? " [DUPLICATE-IDEMPOTENT]" : "";
                        _log($"[OP] {op.BranchId} | {op.OpType} | {op.Sku} | Delta={op.QuantityDelta} | NewName='{op.NewName}' | Seq={outcome.Ack.ServerSeq}{dupTag}");
                        var ackPacket = ProtocolJson.Create(MessageType.OpAck, outcome.Ack, packet.CorrelationId);
                        await session.SendAsync(ackPacket, ct).ConfigureAwait(false);
                    }

                    // Nếu phiếu làm thay đổi dữ liệu thực tế trên Server (không phải phiếu trùng, không bị conflict):
                    // Phát tán (Broadcast) sự kiện mới ngay lập tức tới TẤT CẢ các chi nhánh khác đang online (loại trừ chính máy vừa gửi) -> giải quyết D1, D3.
                    if (outcome.BroadcastEvent != null)
                    {
                        await BroadcastAsync(outcome.BroadcastEvent, excludeSessionId: session.SessionId).ConfigureAwait(false);
                    }
                    break;
                }

            // 5. NHẬN QUYẾT ĐỊNH GIẢI QUYẾT XUNG ĐỘT TỪ NGƯỜI DÙNG (KỊCH BẢN D4)
            case MessageType.ResolveConflict:
                {
                    var req = ProtocolJson.DeserializePayload<ResolveConflictPayload>(packet);

                    // Cập nhật kết quả giải quyết vào CSDL (giữ bản Server hoặc ghi đè theo bản người dùng chọn + lưu vết lịch sử xung đột)
                    var outcome = _db.ResolveConflict(req);

                    _log($"[RESOLVE] {req.BranchId} | Conflict={req.ConflictId} | Resolution={req.Resolution} | Success={outcome.Ack.Success} | Msg={outcome.Ack.Message}");

                    // Trả xác nhận ResolveConflictAck về cho máy vừa bấm chọn
                    var ackPacket = ProtocolJson.Create(MessageType.ResolveConflictAck, outcome.Ack, packet.CorrelationId);
                    await session.SendAsync(ackPacket, ct).ConfigureAwait(false);

                    // Nếu quyết định đó làm đổi tên trên Server (VD: chọn ghi đè bằng tên chi nhánh A),
                    // lập tức phát tán tên mới cho các máy khách khác (VD: máy B) để toàn bộ chi nhánh đồng nhất dữ liệu
                    if (outcome.BroadcastEvent != null)
                    {
                        await BroadcastAsync(outcome.BroadcastEvent, excludeSessionId: session.SessionId).ConfigureAwait(false);
                    }
                    break;
                }

            // 6. LOẠI GÓI TIN KHÔNG ĐƯỢC HỖ TRỢ
            default:
                {
                    var err = ProtocolJson.Create(
                        MessageType.Error,
                        new ErrorPayload { Code = "UNSUPPORTED", Message = $"Khong ho tro goi tin {packet.Type}." },
                        packet.CorrelationId);
                    await session.SendAsync(err, ct).ConfigureAwait(false);
                    break;
                }
        }
    }

    /// <summary>
    /// Phát tán 1 sự kiện thay đổi dữ liệu tới tất cả các máy khách đang online (trừ máy vừa tạo sự kiện đó).
    /// Thực hiện gửi SONG SONG và có giới hạn thời gian 2 giây/máy để 1 máy bị đứt mạng không làm chậm các máy khác.
    /// </summary>
    private async Task BroadcastAsync(SyncEventItem syncEvent, string? excludeSessionId)
    {
        var packet = ProtocolJson.Create(MessageType.BroadcastEvent, new BroadcastEventPayload { Event = syncEvent });

        // Chụp nhanh danh sách các máy nhận mục tiêu (loại trừ máy gửi gốc vì máy gửi đã nhận OpAck rồi)
        var targets = _sessions.Values
            .Where(s => s.SessionId != excludeSessionId)
            .ToArray();

        if (targets.Length == 0) return;

        // Tạo danh sách các Task gửi song song tới từng máy nhận
        var sendTasks = targets.Select(async target =>
        {
            // Mỗi máy có hạn tối đa 2 giây để nhận gói tin.
            // Nếu 1 máy vừa bị rút dây mạng (D2) khiến bộ đệm TCP bị nghẽn, timeout 2s sẽ ngắt máy đó đi mà KHÔNG làm nghẽn việc gửi sang máy B.
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await target.SendAsync(packet, timeoutCts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Gửi thất bại hoặc quá 2 giây -> coi như kết nối máy đó đã chết, gỡ khỏi danh sách online
                RemoveSession(target);
            }
        });

        // Chờ tất cả các lượt gửi song song hoàn tất
        await Task.WhenAll(sendTasks).ConfigureAwait(false);
    }

    /// <summary>
    /// Gỡ phiên máy khách khỏi danh sách online và đóng socket an toàn.
    /// </summary>
    private void RemoveSession(ClientSession session)
    {
        _sessions.TryRemove(session.SessionId, out _);
        session.Dispose();
    }
}