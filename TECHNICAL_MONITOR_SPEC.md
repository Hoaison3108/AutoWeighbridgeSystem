# ĐẶC TẢ KIẾN TRÚC: TECHNICAL MONITOR & TELEGRAM ALERT (READ-ONLY)

**Dự án:** Hệ Thống Điều Hành Trạm Cân Tự Động (`AutoWeighbridgeSystem` — V2.4.7)  
**Mục tiêu:** Kiến trúc **Main – Sub** tối giản: Phần mềm cân hiện trường (**Main**) chạy 24/7 tự động bắt lỗi nghiệp vụ/phần cứng và **đẩy cảnh báo tức thì qua Telegram**; Giao diện Web Monitor (**Sub**) chỉ xem Read-only khi cần kiểm tra (tối đa **2 người xem đồng thời**).  
**Ngày cập nhật:** 02/01/2027  

---

## 1. BỐI CẢNH & NGUYÊN TẮC KIẾN TRÚC MAIN – SUB

Vì trạm cân hướng đến **tự động hóa hoàn toàn (không có người trực tại cabin)**, mục tiêu cốt lõi là **phát hiện sớm các lỗi âm thầm và báo ngay cho bộ phận kỹ thuật** mà không làm phức tạp hay tăng rủi ro cho phần mềm trạm cân:

1. **Phần mềm cân hiện trường (`AutoWeighbridgeSystem.exe`) là MAIN (24/7):**
   - Chạy độc lập, tự giám sát toàn bộ phần cứng & nghiệp vụ cân.
   - Khi phát sinh lỗi nghiệp vụ hoặc sự cố phần cứng, **Main chủ động gửi cảnh báo qua Telegram** (kèm ảnh Camera tại thời điểm lỗi) **và lưu lại lịch sử sự cố** (`ActiveIncidents` + `IncidentHistory`).
   - Main **không phụ thuộc** vào việc Web Monitor (`Sub`) có đang mở hay không (`0` người xem là trạng thái bình thường).
2. **Web Monitor là SUB (Read-Only On-Demand):**
   - Kỹ thuật hoặc Người C **chỉ mở trình duyệt khi cần xem chi tiết** (không cần cài đặt thêm phần mềm ở máy người xem).
   - Giao diện chỉ có chức năng **xem trực quan (Read-only)**: số cân live, trạng thái 9 thiết bị, danh sách sự cố và ảnh chụp Camera hiện tại — **không có nút điều khiển/can thiệp** để đảm bảo an toàn tuyệt đối.
   - Hỗ trợ tối đa **2 phiên xem đồng thời** (`MaxClients = 2`).

---

## 2. PHÂN TÍCH HIỆN TRẠNG HỆ THỐNG (`ĐÃ CÓ` vs `CHƯA CÓ`)

### 2.1. Những gì ĐÃ CÓ trong `AutoWeighbridgeSystem`
- **Đầu cân (`ScaleService.cs`):** `CurrentWeight`, `IsScaleStable`, `IsConnected`, `IsReconnecting`, khóa nguyên tử & đồng bộ đóng/mở COM (`PLAN-344`).
- **RFID (`RfidMultiService.cs`, `HopelandSdkDriver.cs`):** 3 vai trò (`ScaleIn`, `ScaleOut`, `Desk`), Health-check `Always-Ready` mỗi 30s (`PLAN-343`), auto-reconnect từng đầu đọc.
- **Điều phối & Lưu phiếu (`DashboardEventCoordinator.cs`, `DashboardWorkflowService.cs`, `BackgroundAutomationService.cs`):** Có sẵn các sự kiện `WeightChanged`, `RfidCaptured`, `CameraMessageRequested`, kết quả lưu thành công/thất bại (`OnAutoSaveRequested`).
- **Camera Hikvision (`CHCNetSDK.cs`):** Đã khai báo sẵn `NET_DVR_CaptureJPEGPicture_NEW` cho phép chụp 1 ảnh JPEG thẳng vào RAM mà không cần bật Live View HWND.
- **Trạng thái thiết bị (`HardwareStatusMonitor.cs`):** Đã tổng hợp `HardwareConnectionStatus` cho 7 thiết bị phần cứng.

### 2.2. Những gì CẦN BỔ SUNG (Gọn nhẹ, không sửa Schema SQL Server)
1. **`MonitorTelemetryService`:** Thu thập trạng thái 9 thành phần kèm `LastActivityUtc`, `LastError`, và lưu `ActiveIncidents` + `IncidentHistory` (~100 sự cố gần nhất trong RAM + file `Logs/incidents.json`).
2. **`SilentFaultDetector`:** Vòng lặp nền kiểm tra 4 điều kiện lỗi âm thầm (kèm Startup Grace Period 15s chống báo giả).
3. **`TelegramAlertService`:** Gửi tin nhắn + ảnh chụp Camera về nhóm Telegram kỹ thuật ngay khi có lỗi (kèm Cooldown 90s chống spam).
4. **Embedded Web Monitor (`System.Net.HttpListener`):** Nhúng Web Server siêu nhẹ (0 dependency ngoài, **không cần cài ASP.NET Core Runtime x86**) phục vụ 1 trang `index.html` Read-only qua Port `8888` và Cloudflare Tunnel `https://quanly.designbysonk.io.vn`.

---

## 3. KIẾN TRÚC TỔNG THỂ (READ-ONLY + TELEGRAM)

```mermaid
flowchart LR
    subgraph Station["MAIN: MÁY TRẠM CÂN (AutoWeighbridgeSystem.exe - win-x86)"]
        HW["Scale / RFID In-Out-Desk / Camera / Relay"] --> Coord["DashboardEventCoordinator & Automation"]
        Coord --> Telemetry["MonitorTelemetryService (State + LastSeen + incidents.json)"]
        Coord --> FaultEngine["SilentFaultDetector (Quét mỗi 2s)"]
        
        FaultEngine -->|"1. Push khẩn ngay khi có lỗi (0/2 client vẫn chạy)"| Telegram["TelegramAlertService (sendPhoto / sendMessage)"]
        Telemetry -->|"2. Phục vụ API Read-only"| HttpSrv["Embedded HttpListener (Port 8888)"]
    end

    Tunnel["Cloudflare Tunnel (cloudflared) + Zero Trust"] <-->|"http://127.0.0.1:8888"| HttpSrv

    subgraph Clients["SUB: TRÌNH DUYỆT XEM KHI CẦN (TỐI ĐA 2 PHIÊN)"]
        Tech["Người xem 1: Kỹ thuật (PC/Mobile)"]
        Obs["Người xem 2: Người C (Quản lý/Dự phòng)"]
    end

    Tunnel <==>|"https://quanly.designbysonk.io.vn"| Tech
    Tunnel <==>|"https://quanly.designbysonk.io.vn"| Obs
```

---

## 4. THIẾT KẾ CHI TIẾT CÁC PHÂN HỆ

### 4.1. Web Server Siêu Nhẹ (`System.Net.HttpListener`) & Giới hạn 2 Phiên Xem
- **Không cần cài đặt thêm Runtime:** Dùng `System.Net.HttpListener` có sẵn trong `.NET 8.0-windows`, mặc định lắng nghe `http://127.0.0.1:8888/` (không cần quyền Admin Windows, chạy mượt qua Cloudflare Tunnel; tự fallback nếu bật truy cập LAN).
- **Chỉ 3 Endpoints Read-only đơn giản:**
  1. `GET /`: Trả về trang giao diện `index.html` (HTML/CSS/JS thuần, không cần Node.js).
  2. `GET /api/status`: Trả về JSON gồm trọng lượng cân hiện tại, cờ `IsStable`, bảng sức khỏe 9 thiết bị (`Scale`, `RfidScaleIn`, `RfidScaleOut`, `RfidDesk`, `RelayAlarm`, `RelayLight`, `Camera`, `Database`, `GoogleSheets`), `ActiveIncidents`, và `IncidentHistory` (trình duyệt tự gọi mỗi `1 giây`).
  3. `GET /api/snapshot.jpg`: Gọi `CameraService` (`NET_DVR_Login_V30` ngầm nếu chưa login → `NET_DVR_CaptureJPEGPicture_NEW` lấy JPEG `< 200KB` trong RAM) để kỹ thuật xem ảnh xe hiện tại khi bấm nút **"Làm mới ảnh"**.
- **Giới hạn tối đa 2 người xem (`MaxClients = 2`) & Bảo mật:**
  - Server theo dõi danh sách phiên hoạt động qua `X-Viewer-Session` (timeout tự giải phóng sau **15 giây** nếu trình duyệt đóng tab hoặc rớt mạng). Quá 2 người xem → trả về HTTP `429` thông báo *"Đã đạt giới hạn 2 người xem đồng thời"*.
  - Yêu cầu nhập **1 mã PIN chung (`AccessPin`)** (cấp token RAM hết hạn sau **12 giờ**, lưu `sessionStorage`; khóa IP `CF-Connecting-IP` **5 phút** nếu nhập sai quá **5 lần**).

### 4.2. Bộ Phát Hiện Lỗi Âm Thầm (`SilentFaultDetector`)
Chạy nền mỗi 2 giây, bỏ qua các thiết bị đang cấu hình `"None"` (`Disabled`):

| Mã lỗi | Điều kiện phát hiện | Mức độ | Xử lý |
| :--- | :--- | :---: | :--- |
| **`FAULT_WEIGHT_NO_RFID`** | `CurrentWeight >= MinWeightThreshold` kéo dài **> 30s** mà chưa quẹt được thẻ hợp lệ hoặc chưa lưu phiếu | **Đỏ** | Gửi Telegram (+ ảnh Camera) + ghi vào `ActiveIncidents`. Tự Clear khi có thẻ hoặc xe xuống cân. |
| **`FAULT_SCALE_STUCK_LOAD`** | Sau khi lưu phiếu xong nhưng tải vẫn `>= MinWeightThreshold` kéo dài **> 120s** | **Vàng** | Gửi Telegram cảnh báo nghi kẹt tải / treo số cân. Tự Clear khi cân về `< 200kg`. |
| **`FAULT_SAVE_FAILED`** | `OnAutoSaveRequested` trả về `IsSuccess == false` (thiếu bì, thẻ chưa đăng ký, phiếu 2 lần chưa đóng, lỗi SQL) | **Đỏ** | Gửi Telegram tức thì kèm lý do lỗi + ảnh Camera. Lưu vào `IncidentHistory`. |
| **`FAULT_DEVICE_OFFLINE`** | Thiết bị cốt lõi (`Scale`, `ScaleIn`, `ScaleOut`) mất kết nối liên tục **> 15s** (sau **Startup Grace Period 15s** lúc mới mở app) | **Đỏ** | Gửi Telegram cảnh báo thiết bị mất kết nối. Tự Clear khi thiết bị `Online` trở lại. |

- **Lưu trữ `IncidentHistory`:** Giữ ~100 sự cố gần nhất trong RAM kết hợp ghi song song ra file `Logs/incidents.json` để khởi động lại app vẫn còn lịch sử tra cứu.

### 4.3. Cảnh báo Chủ động qua Telegram (`TelegramAlertService`)
- Gọi Telegram Bot API (`sendPhoto` nếu chụp được ảnh JPEG từ Camera, fallback `sendMessage` nếu không có ảnh).
- Nội dung tin nhắn gồm: **Tên trạm + Thời gian + Mã lỗi + Trọng lượng hiện tại + Tóm tắt thiết bị + Link mở nhanh `https://quanly.designbysonk.io.vn`**.
- **Chống spam & Thông báo phục hồi:** Cooldown tối thiểu `90s` cho cùng một mã lỗi; chạy bất đồng bộ với `HttpClient` timeout `5s` (mất Internet chỉ ghi `Log.Warning`, tuyệt đối không ảnh hưởng luồng cân). Khi sự cố từng báo trước đó tự động hết (thiết bị `Online` lại / xe xuống cân), gửi thêm 1 tin ngắn **`✅ ĐÃ PHỤC HỒI`** lên Telegram.
- **Phạm vi cảnh báo dữ liệu:** Lỗi SQL / lưu phiếu gửi Telegram ngay (`FAULT_SAVE_FAILED`); đồng bộ Google Sheets chỉ hiển thị trạng thái trên Web Monitor để tránh spam khi rớt mạng tạm.

### 4.4. Truy cập Từ Xa qua Cloudflare Tunnel (`quanly.designbysonk.io.vn`)
- Cài `cloudflared` chạy ngầm dạng Windows Service trên máy trạm cân, trỏ `https://quanly.designbysonk.io.vn` → `http://127.0.0.1:8888`.
- Bật **Cloudflare Zero Trust Access** ngoài biên để chỉ đúng các tài khoản Email/Google của Kỹ thuật & Người C được truy cập tên miền.
- Đọc header `CF-Connecting-IP` để ghi đúng IP thật khi Rate-Limit / ghi log truy cập.

---

## 5. CẤU HÌNH DỰ KIẾN TRONG `appsettings.json`

```json
"MonitorSettings": {
  "Enabled": true,
  "Port": 8888,
  "MaxClients": 2,
  "AccessPin": "123456",
  "PublicMonitorUrl": "https://quanly.designbysonk.io.vn",
  "StuckOnScaleAlertSeconds": 30,
  "StuckAfterSaveAlertSeconds": 120,
  "TelegramBotToken": "",
  "TelegramChatId": "",
  "TelegramAlertCooldownSeconds": 90
}
```

---

## 6. LỘ TRÌNH TRIỂN KHAI RÚT GỌN (CHIA 2 GIAI ĐOẠN)

- **Giai đoạn 1 — Giám sát nội tại & Cảnh báo Telegram (`Main`):**
  - Thêm `MonitorTelemetryService` (9 thành phần + `Logs/incidents.json`), `SilentFaultDetector` (4 rule lỗi âm thầm) và `CameraService.CaptureSnapshotJpegAsync()` (in-memory JPEG).
  - Thêm `TelegramAlertService` gửi cảnh báo kèm ảnh về nhóm Telegram kỹ thuật.
- **Giai đoạn 2 — Web Monitor Read-Only (`HttpListener`) & Cloudflare Tunnel:**
  - Thêm `MonitorHttpServer` (`System.Net.HttpListener`, Port `8888`, giới hạn 2 phiên, `AccessPin` + Rate Limit) và trang `index.html` Read-only.
  - Cấu hình `cloudflared` trỏ `https://quanly.designbysonk.io.vn` và chạy `dotnet test -a x86` xác nhận hệ thống ổn định.
