# Kho Hàng Ngoại Tuyến (Offline-First Inventory Sync) — Đề A (LTMCB - Bài Thực Hành 6)

Hệ thống quản lý tồn kho đa chi nhánh hỗ trợ **bán hàng / nhập hàng ngoại tuyến** và **tự động đồng bộ nhất quán** khi có mạng trở lại, xây dựng hoàn toàn bằng **C# (.NET)**, **Windows Forms**, **TCP Socket tự viết** và **CSDL SQLite thật**.

---

## 1. Cấu trúc Solution (Mở & chạy ngay trên Visual Studio)

Mở file `OfflineInventorySync.sln` bằng **Visual Studio**:

- **`src/OfflineInventory.Shared`**:
  - Models nghiệp vụ (`Product`, `StockTransaction`, `PendingOperation`, `ConflictRecord`).
  - Giao thức TCP tự viết (`TcpPacketFraming`, `PacketEnvelope`, `MessageType`).
- **`src/OfflineInventory.Server`**:
  - Máy chủ TCP đa kết nối (`TcpListener` + `NetworkStream`, lắng nghe `0.0.0.0:5050`).
  - Kết nối CSDL SQLite thật (`Data/server_inventory.db`, chế độ `WAL` + `synchronous=FULL`).
  - Có sẵn giao diện dòng lệnh quản trị (`products`, `count`, `conflicts`, `sql <SELECT...>`, `status`, `reset`) để giảng viên kiểm tra CSDL trực tiếp khi demo.
- **`src/OfflineInventory.Client`**:
  - Ứng dụng Desktop **Windows Forms** cho các chi nhánh (`CN-A`, `CN-B`, `CN-C`...).
  - Lưu hàng chờ (Outbox) bền vững trên đĩa bằng SQLite (`Data/client_<BranchId>.db`, chế độ `WAL` + `synchronous=FULL`).
  - Tự động phát hiện mất mạng trong `<= 3 giây` bằng cơ chế Heartbeat (`PING`/`PONG`) + `NetworkChange`, tự kết nối lại và đồng bộ khi có mạng.
- **`tests/OfflineInventory.ScenarioVerifier`**:
  - Chương trình kiểm thử tự động toàn bộ 7 kịch bản **D1 → D7** qua TCP socket và SQLite thật (kèm TCP proxy giả lập rút dây mạng & ngắt giữa chừng).

---

## 2. Đặc tả thiết kế & Luật giải quyết xung đột

### 2.1. Tầng mạng TCP tự viết (Custom Framing Protocol)
- Không dùng SignalR, gRPC, WebSocket hay thư viện RPC sinh mã.
- Mỗi gói tin TCP có cấu trúc **Length-Prefixed Frame**:
  ```text
  [4 bytes Big-Endian Int32: Độ dài Payload] [N bytes UTF-8 JSON: PacketEnvelope]
  ```
- Đọc đủ `N` bytes qua vòng lặp `ReadExactAsync` để xử lý triệt để hiện tượng phân mảnh / dính gói trên luồng TCP.
- Mỗi kết nối dùng `SemaphoreSlim` bảo vệ luồng ghi và bản đồ `CorrelationId` để ghép cặp Request/Response không xung đột với gói `BroadcastEvent` đẩy realtime từ máy chủ.

### 2.2. Tại sao D3 (Hai bên cùng trừ tồn) luôn ra đúng `37`?
- Hệ thống **không bao giờ** gửi con số tồn kho tuyệt đối kiểu `SET Quantity = 40` (vì kiểu đó sẽ gây lỗi *Lost Update*: bên gửi sau sẽ ghi đè thành `40` hoặc `42`).
- Thay vào đó, mọi thao tác bán hàng / nhập hàng / điều chỉnh tồn đều được ghi nhận thành **phiếu giao dịch theo độ lệch bất biến (Delta Operation / Inventory Ledger)**:
  - `SKU-100` bắt đầu ở `45`.
  - Chi nhánh A (ngoại tuyến) bán `5` cái → ghi phiếu `OpId = A1`, `QuantityDelta = -5`. Màn hình A tạm tính `45 + (-5) = 40`.
  - Chi nhánh B (trực tuyến) bán `3` cái → ghi phiếu `OpId = B1`, `QuantityDelta = -3`. Server thực hiện `Quantity = Quantity + (-3) = 42`, lưu phiếu `B1` vào `StockTransactions`.
  - Khi A có mạng lại:
    1. A kéo các sự kiện còn thiếu từ Server (`SyncPull`) → nhận phiếu `B1` (`ServerQuantity = 42`).
    2. A đẩy phiếu `A1` (`Delta = -5`) lên Server → Server thực hiện nguyên tử trong SQLite Transaction: `Quantity = 42 + (-5) = 37`, rồi trả `OpAck` cho A và `BroadcastEvent` sang B.
- Vì phép cộng số nguyên có tính **giao hoán và kết hợp** (`45 + (-3) + (-5) = 45 + (-5) + (-3) = 37`), tồn cuối cùng trên **A, B và CSDL Server luôn khớp chính xác `37`**.

### 2.3. Luật phát hiện & xử lý xung đột đổi tên (Kịch bản D4)
- Mỗi mặt hàng có cột phiên bản tên `NameVersion` (tăng `+1` sau mỗi lần đổi tên thành công).
- Khi chi nhánh đổi tên mặt hàng, lệnh `RENAME_PRODUCT` luôn mang theo `BaseNameVersion` (phiên bản tên tại thời điểm nhân viên bắt đầu sửa), `OldName` và `NewName`.
- **Luật của nhóm khi Server nhận `RENAME_PRODUCT`**:
  1. Nếu `BaseNameVersion == CurrentNameVersion`: không có xung đột → cập nhật tên mới, tăng `NameVersion + 1`, broadcast cho tất cả chi nhánh.
  2. Nếu `BaseNameVersion != CurrentNameVersion` và `NewName == CurrentName`: hai chi nhánh tình cờ đổi sang cùng một tên → coi như đã hội tụ, chấp nhận bình thường.
  3. Nếu `BaseNameVersion != CurrentNameVersion` và `NewName != CurrentName`: **XUNG ĐỘT!**
     - Server **tuyệt đối không tự ý ghi đè im lặng**.
     - Server ghi vết xung đột vào bảng `ConflictLogs` (`Status = PENDING`) và trả gói `OP_CONFLICT` về cho chi nhánh gửi.
     - Trên ứng dụng Client, hộp thoại **Giải quyết xung đột (`ConflictResolutionForm`)** hiện lên ngay lập tức, hiển thị rõ **Tên gốc**, **Tên của chi nhánh này**, và **Tên hiện tại trên máy chủ**, cho nhân viên chọn 1 trong 3 phương án:
       1. **Giữ tên của máy chủ** (`RESOLVED_KEEP_SERVER`).
       2. **Áp dụng tên của chi nhánh này** (`RESOLVED_KEEP_LOCAL`).
       3. **Nhập tên hợp nhất mới** (`RESOLVED_CUSTOM`).
     - Mọi lựa chọn đều được kiểm tra lại `ExpectedServerVersion` (tránh ghi đè nếu có bên thứ 3 vừa sửa thêm), cập nhật bảng `ConflictLogs` và broadcast kết quả đến toàn bộ chi nhánh.

### 2.4. Chống mất phiếu & trùng phiếu khi ngắt giữa lúc đồng bộ (Kịch bản D5)
- Mỗi phiếu được gán một mã duy nhất toàn cục `OpId = Guid.NewGuid().ToString("N")` ngay lúc tạo trên Client.
- Client chỉ xóa phiếu khỏi `PendingOps` khi nhận được `OP_ACK(OpId)` từ Server.
- Trên Server, `OpId` là `PRIMARY KEY` trong bảng `ProcessedOps` và `StockTransactions`. Nếu mạng đứt đúng lúc Server vừa commit nhưng Client chưa kịp nhận `OP_ACK`, khi Client gửi lại cùng `OpId`:
  - Server phát hiện `OpId` đã có trong `ProcessedOps` → **không trừ tồn lần nữa, không chèn thêm phiếu**, chỉ trả lại `OP_ACK(Duplicate = true)`.
  - Đảm bảo ngữ nghĩa **Exactly-Once (chính xác 1 lần)** ngay cả khi ngắt-nối mạng nhiều lần giữa chừng.

### 2.5. Phát hiện mất mạng nhanh (`<= 3 giây`) & Bền vững qua Task Manager (D2, D6, D7)
- **D2 (Ngắt mạng)**: Client gửi `PING` mỗi `1 giây` và chờ `PONG` tối đa `2 giây` (tổng thời gian im lặng tối đa `3 giây`), kết hợp lắng nghe sự kiện `NetworkChange` của hệ điều hành → chuyển sang trạng thái **NGOẠI TUYẾN** màu đỏ rõ ràng trong vòng `<= 3 giây` (vượt yêu cầu `5 giây`).
- **D6 (Client mới C)**: SQLite Server chạy chế độ `WAL` nên việc đọc `FullSnapshot` cho C không khóa luồng ghi của A và B; sau khi nhận `FullSnapshot`, C tự động gọi `SyncPull(SnapshotSeq)` để bắt mọi sự kiện xảy ra ngay trong lúc đang tải.
- **D7 (Kill bằng Task Manager)**: Mọi phiếu tạo trên Client đều được `INSERT` và `COMMIT` trực tiếp vào SQLite cục bộ với `PRAGMA synchronous=FULL` trước khi hiển thị lên giao diện → sống sót 100% khi bị `End Task` đột ngột.

---

## 3. Hướng dẫn chạy & Demo trên Visual Studio (Nhiều máy trong LAN)

1. Mở `OfflineInventorySync.sln` trong Visual Studio.
2. **Trên máy chủ (Server)**:
   - Chọn Startup Project là `OfflineInventory.Server` và bấm **F5** (hoặc `Ctrl+F5`).
   - Console sẽ in ra địa chỉ **IP LAN** (ví dụ `192.168.1.10:5050`) và đường dẫn file `server_inventory.db`.
   - *(Lưu ý trên Windows LAN)*: Cho phép mở port TCP `5050` qua Windows Firewall trên máy chủ (hoặc chạy PowerShell Admin: `New-NetFirewallRule -DisplayName "OfflineInventory TCP 5050" -Direction Inbound -Protocol TCP -LocalPort 5050 -Action Allow`).
3. **Trên các máy khách (Client A, B, C)**:
   - Chọn Startup Project là `OfflineInventory.Client` và bấm **F5** (hoặc copy thư mục build `bin\Debug\net10.0-windows` sang các máy khách cùng mạng).
   - Ở màn hình Đăng nhập: nhập **IP LAN máy chủ**, cổng `5050`, mã chi nhánh (`CN-A`, `CN-B`, `CN-C`).
4. **Các lệnh kiểm tra nhanh trên Console Server khi giảng viên chấm (đặc biệt D5)**:
   - `products`: xem bảng tồn kho hiện tại.
   - `count`: đếm tổng phiếu theo từng SKU và chi nhánh.
   - `conflicts`: xem bảng lịch sử xung đột D4.
   - `sql SELECT COUNT(*) AS SoPhieu FROM StockTransactions WHERE Sku = 'SKU-100' AND BranchId = 'CN-A' AND OpType = 'STOCK_OUT'`: chạy câu SQL đếm phiếu trực tiếp trên CSDL thật.
   - `reset`: đặt lại CSDL về dữ liệu mẫu (`SKU-100` tồn `50`) để chạy lại từ đầu.
