# ĐẶC TẢ HỆ THỐNG (SOFTWARE REQUIREMENTS SPECIFICATION - SRS)

**Dự án:** Hệ Thống Điều Hành Trạm Cân Tự Động (AutoWeighbridgeSystem)  
**Đơn vị vận hành:** Công ty Khai thác Khoáng Sản Rạng Đông  
**Phiên bản hiện tại:** V2.4.7 (Two-Way Weighbridge & Hardware Resilience Release)  
**Ngày cập nhật:** 02/01/2027  

---

> [!CAUTION]
> ### QUY TẮC TỐI THƯỢNG CHO AI / AGENT (SUPREME AI RULE)
> Trước khi thực hiện bất kỳ chỉnh sửa nào vào mã nguồn của hệ thống (bất kể đó là file `.cs`, `.xaml`, `.json`, `.md`, `.sql`, v.v.), AI / Agent **BẮT BUỘC** phải:
> 1. Giải thích chi tiết nguyên nhân (Tại sao cần sửa?).
> 2. Lập kế hoạch (Implementation Plan) đưa ra giải pháp dự kiến, các file cần sửa đổi và lý do cho người dùng phê duyệt trước khi thực hiện. Các kế hoạch sẽ mang số hiệu tự sinh tăng dần (VD: `PLAN-331`) để không bị nhầm lẫn.
> 3. Chỉ định chính xác vị trí/danh sách file cần sửa đổi cho Người dùng.
> 
> **CHỈ KHI** nhận được sự đồng ý/xác nhận từ Người dùng, AI mới được phép tiến hành thay đổi mã nguồn thực tế. Luật này ưu tiên cao nhất, áp dụng trong mọi tình huống và ngữ cảnh!

---

## 1. TỔNG QUAN HỆ THỐNG & TECH STACK

### 1.1. Mục tiêu dự án
AutoWeighbridgeSystem là giải pháp phần mềm tự động hóa trạm cân tải trọng công nghiệp dành cho nhà máy và mỏ khai thác khoáng sản. Hệ thống cho phép:
- Vận hành cân tự động 100% không cần nhân viên gõ máy: nhận diện phương tiện qua thẻ sóng siêu cao tần RFID UHF, đo lường tải trọng ổn định, điều khiển còi hú, đèn tín hiệu và lưu trữ phiếu cân tự động.
- Chống gian lận cân tải: kiểm soát xe cân nối đuôi (Platoon Weighing), kiểm tra tính ổn định bàn cân, đối soát xe vào/ra qua camera quan sát thời gian thực.
- Đồng bộ dữ liệu đa kênh: lưu trữ tại chỗ vào SQL Server, tự động đẩy dữ liệu lên Google Sheets của Ban giám đốc và cung cấp khả năng xuất báo cáo Excel chuyên nghiệp.

### 1.2. Ngăn xếp công nghệ (Technology Stack)
- **Nền tảng ứng dụng:** Windows Desktop Application (WPF - Windows Presentation Foundation), Microsoft .NET 8.0.
- **Kiến trúc CPU:** **`win-x86` (32-bit bắt buộc)** — Yêu cầu bắt buộc để tương thích nhị phân với các thư viện C++ Native của đầu đọc RFID Hopeland (`RFIDReaderAPI.dll`) và Camera Hikvision (`HCNetSDK.dll`).
- **Mô hình kiến trúc:** MVVM (Model - View - ViewModel) kết hợp Service Layer và Dependency Injection (`Microsoft.Extensions.DependencyInjection`).
- **Cơ sở dữ liệu & ORM:** Microsoft SQL Server (LocalDB / Express / Standard Edition) kết hợp Entity Framework Core 8.0 (`Microsoft.EntityFrameworkCore.SqlServer`).
- **Thư viện điều khiển Camera:** **Hikvision Native C++ SDK (x86)** — Direct HWND Win32 Render vào `WindowsFormsHost` / `PictureBox`, loại bỏ hoàn toàn LibVLC để đạt độ trễ siêu thấp (<50ms).
- **Thư viện điều khiển RFID:** Hopeland SDK C++ wrapper (`RFIDReaderAPI.dll`) cho đầu đọc UHF S130L và Serial Port ASCII Driver cho đầu đọc HF 13.56MHz.
- **Thư viện MVVM Toolkit:** `CommunityToolkit.Mvvm` (8.4.2) cung cấp Source Generators (`[ObservableProperty]`, `[RelayCommand]`).
- **Tích hợp Google Cloud:** `Google.Apis.Sheets.v4` (OAuth2 Service Account credentials).
- **Báo cáo & Xuất Excel:** `ClosedXML` (0.105.0) tạo file bảng tính `.xlsx`.
- **Hệ thống Logging:** `Serilog` (4.3.1) ghi log ra file hàng ngày (`Logs/TramCanLog_YYYYMMDD.txt`), lưu trữ tối đa 30 ngày.
- **Bảo mật bản quyền:** Thuật toán Hardware ID (WMI CPU + Motherboard Serial) mã hóa bảo vệ qua Windows DPAPI (`DpapiSealStorage`).

---

## 2. KIẾN TRÚC PHẦN MỀM & MÔ HÌNH THÀNH PHẦN

Hệ thống được tổ chức theo kiến trúc phân tầng phân tách độc lập (Separation of Concerns):

```mermaid
flowchart TD
    subgraph UI_Layer [Tầng Giao Diện - Presentation Layer]
        MainView[MainWindow / Shell]
        DashView[DashboardView - Màn hình Cân]
        RegView[VehicleRegistrationView - Đăng ký Xe]
        HistView[WeighingHistoryView - Lịch sử Cân]
        SetView[SettingsView - Cấu hình Thiết bị]
    end

    subgraph VM_Layer [Tầng ViewModel - MVVM Toolkit]
        MainVM[MainViewModel]
        DashVM[DashboardViewModel]
        RegVM[VehicleRegistrationViewModel]
        HistVM[WeighingHistoryViewModel]
        SetVM[SettingsViewModel]
    end

    subgraph Service_Coordination [Tầng Điều Phối & Não Nghiệp Vụ]
        Coord[DashboardEventCoordinator]
        Workflow[DashboardWorkflowService - Não quyết định]
        SaveSvc[DashboardSaveService - Thực thi lưu]
        AutoSvc[BackgroundAutomationService - Chạy ngầm 24/7]
        RfidBiz[RfidBusinessService - Cache RAM O1]
        WeighBiz[WeighingBusinessService - Tính Gross/Tare/Net]
    end

    subgraph Hardware_Layer [Tầng Điều Khiển Phần Cứng - Hardware Drivers]
        ScaleSvc[ScaleService - Vishay/Flintec Serial]
        RfidSvc[RfidMultiService - 3 Readers: In/Out/Desk]
        CamSvc[CameraService - Hikvision Native SDK]
        RelaySvc[RelayService & AlarmService - Chuông]
        LightSvc[SignalLightService - Đèn tín hiệu]
        Watchdog[HardwareWatchdogService - Nhịp thở 5s]
    end

    subgraph Data_Layer [Tầng Dữ Liệu & Tích Hợp]
        DbContext[(SQL Server - EF Core 8)]
        GSheets[Google Sheets API Worker]
        DiskLogs[Serilog Rolling Daily File]
    end

    DashView <--> DashVM
    DashVM <--> Coord
    Coord <--> Workflow
    Coord <--> SaveSvc
    SaveSvc <--> WeighBiz
    AutoSvc <--> Coord
    AutoSvc <--> RfidBiz

    ScaleSvc --> Coord
    RfidSvc --> Coord
    SaveSvc --> RelaySvc
    SaveSvc --> LightSvc
    DashVM --> CamSvc

    WeighBiz --> DbContext
    RfidBiz --> DbContext
    GSheets --> DbContext
```

### Các thành phần điều phối cốt lõi:
1. **`DashboardWorkflowService` (Pure Decision Maker):** "Bộ não" đưa ra quyết định nghiệp vụ tinh khiết, không gây tác dụng phụ (Side-effect free). Tiếp nhận trọng lượng cân, trạng thái ổn định và dữ liệu thẻ quét để trả về `ScaleWorkflowDecision` hoặc `RfidWorkflowDecision`.
2. **`DashboardEventCoordinator` (Hardware-to-Business Bridge):** Lắng nghe sự kiện phần cứng từ `ScaleService` và `RfidMultiService`, quản lý chu trình bật/tắt anten RFID, kiểm tra timeout hàng chờ xe và kích hoạt lệnh lưu tự động.
3. **`DashboardSaveService` (Executor):** Thực thi việc chốt cân, tính toán khối lượng, ghi vào SQL Server, kích chuông/đèn bất đồng bộ và trả về kết quả cho ViewModel để cập nhật giao diện dạng Local Push tức thì.
4. **`BackgroundAutomationService` (24/7 Background Daemon):** Đảm bảo trạm cân tự động lưu phiếu cân và tự động đăng ký bì kể cả khi phần mềm đang mở ở các tab khác như Báo cáo lịch sử hay Cài đặt.
5. **`RfidBusinessService` (RAM Caching):** Lưu trữ toàn bộ danh sách phương tiện hợp lệ trong RAM (`_rfidCache`), đảm bảo nhận diện xe trong $O(1)$ (< 1ms).

---

## 3. KIẾN TRÚC CƠ SỞ DỮ LIỆU & RÀNG BUỘC KỸ THUẬT

### 3.1. Sơ đồ thực thể (Entity Relationship Diagram)

```mermaid
erDiagram
    Vehicles ||--o{ WeighingTickets : "phát sinh"
    Customers ||--o{ Vehicles : "sở hữu"
    Customers ||--o{ WeighingTickets : "đứng tên"
    Products ||--o{ WeighingTickets : "chuyên chở"

    WeighingTickets {
        string TicketID PK "yyMMddxxx (vd: 261130001)"
        int VehicleId FK "nullable"
        string LicensePlate "Snapshot biển số"
        string CustomerName "Snapshot khách hàng"
        string ProductName "Snapshot sản phẩm"
        decimal GrossWeight "Tổng tải (18,2)"
        decimal TareWeight "Tải trọng bì (18,2)"
        decimal NetWeight "Hàng ròng (18,2)"
        datetime TimeIn "Thời gian vào"
        datetime TimeOut "Thời gian ra (null = chờ lần 2)"
        bool IsVoid "Trạng thái hủy phiếu"
        string VoidReason "Lý do hủy"
        string Note "Ghi chú phiếu cân"
    }

    Vehicles {
        int VehicleId PK "Identity"
        string LicensePlate UK "Biển số xe (chuẩn hóa)"
        string RfidCardId "Mã thẻ RFID UHF/HF"
        decimal TareWeight "Khối lượng bì mặc định"
        string CustomerId FK "Khách hàng mặc định"
        bool IsDeleted "Xóa mềm (Soft delete)"
    }

    Customers {
        string CustomerId PK "Mã khách hàng (tự nhập)"
        string CustomerName "Tên đơn vị / Khách hàng"
        bool IsDeleted "Xóa mềm"
    }

    Products {
        string ProductId PK "Mã mặt hàng"
        string ProductName "Tên sản phẩm khoáng sản"
        bool IsDeleted "Xóa mềm"
    }

    Users {
        int Id PK "Identity"
        string Username UK "Tên đăng nhập"
        string Password "Mật khẩu băm (Hashed)"
        string FullName "Họ và tên hiển thị"
        string Role "Admin / Operator / Viewer"
        bool IsActive "Trạng thái kích hoạt"
    }
```

### 3.2. Quy tắc toàn vẹn & Tiêu chuẩn dữ liệu
1. **Chuẩn mã phiếu cân (`TicketID`):** Định dạng nghiêm ngặt `yyMMddxxx` (Ví dụ: `261130001` - Năm 2026, ngày 30 tháng 11, phiếu thứ 1 trong ngày). Quá trình sinh mã phiếu được bảo vệ bằng `SemaphoreSlim(1, 1)` để triệt tiêu 100% rủi ro trùng mã trong môi trường đa luồng tự động.
2. **Quy tắc Snapshot dữ liệu:** Trong bảng `WeighingTickets`, các trường `LicensePlate`, `CustomerName`, `ProductName` được lưu trực tiếp dưới dạng chuỗi snapshot tại thời điểm cân. Dù danh mục Xe/Khách/Sản phẩm có bị sửa tên hoặc xóa mềm trong tương lai, số liệu trên phiếu cân lịch sử vẫn giữ nguyên vẹn giá trị pháp lý.
3. **Độ chính xác số học (Precision):** 100% các trường trọng lượng (`GrossWeight`, `TareWeight`, `NetWeight`) phải sử dụng kiểu dữ liệu `decimal(18, 2)`.
4. **Cơ chế Xóa mềm (Soft Delete) & Query Filter:** Tất cả các thực thể danh mục (`Vehicles`, `Customers`, `Products`) đều có cờ `IsDeleted`. DbContext thiết lập Global Query Filter:
   - `builder.Entity<WeighingTicket>().HasQueryFilter(t => !t.IsVoid);`
   - `builder.Entity<Vehicle>().HasQueryFilter(v => !v.IsDeleted);`
5. **Tối ưu hóa chỉ mục (Database Indexing):**
   - Chỉ mục lọc (Filtered Index) `IX_WeighingTickets_OpenTicketLookup`: `WHERE LicensePlate = ? AND IsVoid = 0 AND TimeOut IS NULL` — Tối ưu hóa truy vấn tìm phiếu chờ cân lần 2 xuống dưới **1ms**.
   - Chỉ mục sắp xếp `IX_WeighingTickets_TimeIn`: Phục vụ truy vấn nhanh danh sách vé gần đây trên Dashboard.

---

## 4. PHÂN HỆ ĐIỀU KHIỂN PHẦN CỨNG CÔNG NGHIỆP

Trong môi trường trạm cân mỏ khoáng sản (bụi đất, độ ẩm cao, dây cáp kéo dài và xung nhiễu điện từ mạnh), hệ thống áp dụng các cơ chế tự phục hồi công nghiệp sau:

### 4.1. Đầu cân điện tử (Scale Indicator - Serial RS-232)
- **Giao thức hỗ trợ:** `IScaleProtocol` bao gồm:
  - `VishayVT220Protocol`: Khung ASCII 8 ký tự kết thúc bằng `\r\n`, nhận diện cờ ổn định `P+` (ổn định) và `@+` (chưa ổn định).
  - `FlintecFT111DProtocol`: Khung ASCII 17 ký tự.
- **Thuật toán ổn định trọng lượng (Stability Algorithm):** Duy trì bộ đệm trượt $N$ mẫu (mặc định 10 mẫu). Trọng lượng được xác nhận là ổn định khi độ dao động giữa các mẫu $\le \Delta$ (mặc định $\le 50\text{ kg}$) HOẶC cờ phần cứng từ đầu cân báo `P+`.
- **Cơ chế Safe Delay Reopen:** Khi phát hiện mất kết nối cổng COM, hệ thống giải phóng hoàn toàn handle cũ, duy trì độ trễ an toàn **300ms** để Windows Driver nhả cổng, kích hoạt chuỗi backoff kết nối lại nhanh: `{ 1, 2, 5, 10, 30, 60 }` giây.
- **Kích hoạt chân tín hiệu phần cứng:** Luôn thiết lập `DtrEnable = true` và `RtsEnable = true` để nuôi nguồn chip chuyển đổi USB-RS232 công nghiệp.

### 4.2. Đầu đọc thẻ RFID UHF/HF (RfidMultiService)
- **Cấu hình 3 đầu đọc độc lập:**
  - `ScaleIn`: Đầu đọc làn xe vào cân (UHF Hopeland).
  - `ScaleOut`: Đầu đọc làn xe ra cân (UHF Hopeland).
  - `Desk`: Đầu đọc tại bàn điều hành / cổng bảo vệ (Đăng ký bì tự động).
- **Khắc phục lỗi treo đầu đọc Hopeland UHF (Software Gating):**
  - *Vấn đề cũ:* Việc gửi lệnh `Stop()` và `Inventory()` liên tục qua bus RS485 khiến chip vi điều khiển bên trong đầu đọc bị tràn bộ đệm lệnh và treo cứng firmware.
  - *Giải pháp công nghiệp v2.4.0:* Giữ đầu đọc chạy quét liên tục ở tầng phần cứng. Sử dụng cờ phần mềm (`_isReading`) để chặn/mở luồng nhận thẻ (Software Gating), triệt tiêu hoàn toàn hiện tượng nghẽn lệnh.
- **Bộ giám sát nhịp tim (Heartbeat Watchdog 10s):** Định kỳ mỗi 10 giây gọi lệnh `RFIDReader.CheckConnect(_connId)`. Nếu đầu đọc không phản hồi, tự động đóng phiên và mở lại kết nối RS485 ngay lập tức.

### 4.3. Camera quan sát xe (Hikvision Native SDK)
- **Thay thế hoàn toàn LibVLC:** Không sử dụng luồng RTSP trung gian. Sử dụng trực tiếp 52 file DLL native 32-bit của Hikvision (`HCNetSDK.dll`, `HCCore.dll`, `PlayCtrl.dll`, `HCNetSDKCom/`).
- **Direct HWND Render:** Video được giải mã phần cứng và vẽ trực tiếp vào Window Handle của `PictureBox` nhúng trong `WindowsFormsHost`.
  - Độ trễ hiển thị giảm từ **800ms – 1500ms** xuống còn **< 50ms (Real-time)**.
  - Tự động kết nối lại ngầm thông qua hàm SDK `NET_DVR_SetReconnect(5000, 1)`.
- **Thanh Header OSD chống xung đột WPF Airspace:** Tách khung camera thành 2 hàng Grid độc lập:
  - Hàng trên: Thanh OSD Bar chứa đèn LED trạng thái động (`HardwareStatus.Camera`) và tiêu đề "CAMERA QUAN SÁT XE".
  - Hàng dưới: Viewport video. Tránh triệt để hiện tượng video Win32 HWND che khuất chữ của WPF.

### 4.4. Mạch Relay Chuông & Đèn Tín Hiệu (LC-Relay)
- **Bảo vệ trước xung cảm ứng ngược (Back-EMF / EMI):** Cuộn dây chuông điện 220V ngoài công trường khi đóng ngắt sinh ra tia lửa điện và xung áp ngược làm Windows reset cổng USB trong tích tắc.
- **Cơ chế Self-Healing Auto-Reconnect:** Trong `RelayService.TriggerBellAsync`, nếu lệnh ghi byte gặp ngoại lệ `IOException` hoặc cổng bị đóng âm thầm, hệ thống lập tức khởi tạo kết nối mới và phát lại lệnh mà không làm gián đoạn chuông báo.
- **Tách biệt độc lập:** Chuông báo (`AlarmService`) và Đèn tín hiệu (`SignalLightService`) sở hữu 2 instance `RelayService` riêng biệt, không dùng chung Lock, tránh nghẽn thread.

### 4.5. Bộ Hardware Watchdog nhịp thở 5 giây
- Rút ngắn thời gian phát hiện mất tín hiệu từ **300 giây xuống 5 giây**.
- Nếu trong 5 giây xe đang đỗ trên cân mà cổng COM không phát sinh dữ liệu byte nào (dấu hiệu chip USB bị treo), Watchdog trong `DashboardEventCoordinator` lập tức kích hoạt lệnh `ForceReconnect()` tái khởi động cổng COM trong 1 giây.

---

## 5. QUY TRÌNH NGHIỆP VỤ & THUẬT TOÁN ĐIỀU HÀNH

```mermaid
sequenceDiagram
    autonumber
    actor Driver as Tài xế xe tải
    participant Scale as Bàn cân (ScaleService)
    participant RFID as Đầu đọc UHF (Hopeland)
    participant Coord as Event Coordinator
    participant Work as Workflow Engine
    participant Save as Save Service
    participant DB as SQL Server
    participant Bell as Chuông Relay
    participant Sheets as Google Sheets

    Driver->>Scale: Xe chạy lên bàn cân
    Scale->>Coord: Trọng lượng tăng > 200kg (WeightChanged)
    Coord->>Coord: Kích hoạt nhịp thở Watchdog 5s
    Coord->>RFID: Đánh thức quét thẻ (Software Gating Open)
    Driver->>RFID: Quẹt thẻ RFID trên cabin
    RFID->>Coord: Nhận diện mã thẻ (CardRead)
    Coord->>RFID: Tạm khóa luồng nhận thẻ chống đọc lặp
    Coord->>Work: Đánh giá EvaluateRfidEventAsync
    Work-->>Coord: Quyết định: Chờ cân ổn định (Pending)
    
    Scale->>Coord: Cân ổn định (dao động <= 50kg trong 10 mẫu)
    Coord->>Work: Đánh giá EvaluateScaleEvent
    Work-->>Coord: Quyết định: Đủ điều kiện chốt cân (SaveWithPending)
    Coord->>Save: Ra lệnh ExecuteSaveAsync
    Save->>DB: Ghi nhận phiếu cân (Gross / Tare / Net)
    Save->>Bell: Bật chuông báo hiệu 1.5s (Bất đồng bộ)
    Save-->>Coord: Hoàn thành lưu phiếu
    Coord->>Coord: Đặt cờ đánh dấu xe đã lưu (MarkAsSaved)
    Coord->>Sheets: Đẩy phiếu vào hàng chờ đồng bộ
    Driver->>Scale: Xe rời khỏi bàn cân
    Scale->>Coord: Trọng lượng về < 200kg (ClearPendingAndReset)
    Coord->>Coord: Reset form trên Dashboard về trạng thái sẵn sàng
```

### 5.1. Thuật toán Cân Nối Đuôi Siêu Tốc (Platoon Weighing)
Tại các mỏ khoáng sản vào giờ cao điểm, hàng chục xe tải nối đuôi nhau lên cân liên tục mà không kịp đưa bàn cân về 0. Hệ thống xử lý bài toán này như sau:
1. **Kiểm tra mã thẻ khác biệt (`tagId != _lastSavedTagId`):** Khi xe sau vừa chạm bánh lên cân và quẹt thẻ, nếu mã thẻ khác hoàn toàn xe trước vừa lưu, hệ thống chấp nhận ngay xe mới vào hàng chờ.
2. **Loại bỏ ràng buộc rung lắc trung gian (`_wasUnstableSinceLastSave`):** Cho phép chốt cân xe sau ngay khi cân đạt trạng thái ổn định mới, không bắt buộc trọng lượng phải dao động về 0. Tốc độ giải phóng xe tăng gấp 3 lần.
3. **Bộ lọc chống spam thẻ kép (`{readerRole}_{cardId}`):** Thiết lập cooldown 3 giây riêng biệt theo từng thẻ, tránh việc quẹt thẻ của xe này gây trễ thời gian phản hồi của xe khác.

### 5.2. Quy trình Cân 1 Lần (One-Pass) vs Cân 2 Lần (Two-Pass)
- **Cân 1 lần (One-Pass Mode):** Áp dụng cho các xe nội bộ đã đăng ký Bì chuẩn (`TareWeight > 0` trong danh mục Xe). Hệ thống lấy trực tiếp trọng lượng cân thực tế làm Tổng tải (`GrossWeight`), trừ Bì chuẩn để tính Hàng ròng (`NetWeight = GrossWeight - TareWeight`), hoàn tất và đóng phiếu ngay trong 1 lần cân duy nhất.
- **Cân 2 lần (Two-Pass Mode):** Áp dụng cho xe vãng lai hoặc xe cần cân bì tươi:
  - *Lần 1:* Tạo phiếu cân mới với `TimeOut = null`, ghi nhận khối lượng lần 1 (chưa phân biệt Gross hay Tare). Phiếu ở trạng thái `Chờ cân lần 2` (Màu vàng trên UI).
  - *Lần 2:* Hệ thống tự động truy vấn tìm phiếu đang mở theo Biển số xe (`LicensePlate`). So sánh 2 lần cân: lần có số cân lớn hơn được gán là `GrossWeight`, lần nhỏ hơn là `TareWeight`. Tính `NetWeight = GrossWeight - TareWeight`, cập nhật thời gian ra `TimeOut = DateTime.Now` và đóng phiếu hoàn tất (Màu xanh trên UI).
  - *Cơ chế Auto-Void phiếu quá hạn:* Nếu phiếu treo lần 1 tồn tại quá 24 giờ mà xe không quay lại cân lần 2, hệ thống tự động đánh dấu hủy (`IsVoid = true`, lý do: Quá hạn 24h) trước khi cho phép tạo phiếu mới.

### 5.3. Quy trình Đăng Ký Bì Tự Động (Desk Registration Queue)
Cho phép tài xế tự cập nhật lại trọng lượng bì xe mà không cần bảo vệ thao tác máy tính:
1. Tài xế dừng xe gần bàn điều hành và quẹt thẻ vào đầu đọc `Desk`.
2. `BackgroundAutomationService` nhận diện thẻ xe hợp lệ, đưa xe vào hàng chờ `PendingTareVehicleData` và kích hoạt đếm ngược timeout (cấu hình qua `RegistrationQueueTimeoutSeconds`, mặc định 30 giây).
3. Đèn tín hiệu nhấp nháy xanh xác nhận nhận thẻ.
4. Tài xế điều khiển xe lên bàn cân. Khi cân đạt trạng thái ổn định và có tải trọng hợp lệ, hệ thống tự động ghi đè giá trị `TareWeight` mới vào bảng `Vehicles` trong CSDL, đồng bộ lại RAM Cache và reo chuông 1.5s xác nhận hoàn thành.

---

## 6. HIỆU NĂNG, BỘ NHỚ ĐỆM & TỰ ĐỘNG HÓA NGẦM

### 6.1. Kiến trúc Giao diện Local Push (0ms Latency)
- **Cơ chế cũ:** Mỗi khi lưu hoặc hủy phiếu, hệ thống gọi câu lệnh `COUNT` và nạp lại toàn bộ 20 dòng từ SQL Server, khiến giao diện WPF bị khựng từ 150ms – 300ms do I/O đĩa cứng.
- **Cơ chế Local Push v2.4.0:** `DashboardSaveService` trả về đối tượng `WeighingTicket` vừa lưu. `DashboardViewModel` chèn trực tiếp đối tượng này vào đầu danh sách RAM (`ObservableCollection.Insert(0, ticket)`) và tăng biến đếm `TodayTicketCount++`. Giao diện cập nhật tức thì trong **0ms**.
- **Bộ hiệu chuẩn ngầm (Periodic Calibration Timer):** Thiết lập một timer chạy ngầm định kỳ **10 phút/lần** tự động nạp lại danh sách từ Database để bù trừ sai lệch tích lũy (nếu có).
- **Tab Navigation Sync:** Bất cứ khi nào người dùng chuyển đổi tab từ màn hình khác quay trở lại Dashboard, danh sách vé và số đếm sẽ được đồng bộ lại mới nhất từ CSDL.

### 6.2. Bộ nhớ đệm RAM Cache $O(1)$ cho Danh mục Xe
Khi khởi động ứng dụng, `RfidBusinessService` nạp toàn bộ danh sách xe có gắn mã thẻ RFID vào một cấu trúc `ConcurrentDictionary` trên RAM.
- Tốc độ tra cứu thông tin xe khi quẹt thẻ đạt độ phức tạp **$O(1)$** (< 0.1ms).
- Cơ chế Cache Invalidation tự động: Khi người dùng thêm, sửa, xóa xe ở tab Đăng ký xe hoặc đăng ký nhanh tại Dashboard, hàm `ReloadCache()` được gọi ngay để làm mới bộ đệm RAM.

---

## 7. BẢO MẬT, BẢN QUYỀN & QUẢN TRỊ NGƯỜI DÙNG

### 7.1. Cơ chế Khóa Bản Quyền Phần Cứng (Hardware License Lock)
- **Mã máy duy nhất (Machine ID):** Trích xuất thông tin phần cứng duy nhất thông qua Windows Management Instrumentation (WMI):
  $$\text{Machine ID} = \text{SHA256}(\text{Motherboard UUID} + \text{CPU Processor ID})$$
  Định dạng hiển thị chuẩn: `XXXX-XXXX-XXXX-XXXX` (16 ký tự).
- **Bảo mật file khóa qua Windows DPAPI:**
  - File bản quyền `license.dat` chứa chuỗi JSON mã hóa gồm `MachineId`, `CustomerName`, `ExpiryDate`.
  - Khóa giải mã được bảo vệ bằng cơ chế **Data Protection API (DPAPI)** của hệ điều hành Windows (`DpapiSealStorage.cs`), đảm bảo file bản quyền sao chép sang máy tính khác sẽ hoàn toàn vô hiệu.
- **Trạng thái bản quyền:** `Valid` (Hợp lệ), `Expired` (Hết hạn), `NoLicense` (Chưa kích hoạt), `MachineMismatch` (Sai mã máy), `InvalidSignature` (Chữ ký bị giả mạo).

### 7.2. Phân quyền Người Dùng (Role-Based Access Control - RBAC)
- **Admin:** Toàn quyền cấu hình cổng COM phần cứng, hiệu chỉnh cân, cấu hình camera, sao lưu/phục hồi Database, quản lý danh sách tài khoản và xóa/sửa phiếu cân.
- **Operator:** Thực hiện nghiệp vụ cân xe, tìm kiếm lịch sử phiếu, xuất Excel và in phiếu. Không có quyền sửa đổi cấu hình thiết bị phần cứng.
- **Viewer:** Chỉ xem dữ liệu nhật ký và báo cáo thống kê, không được phép can thiệp thao tác cân.

### 7.3. Chế độ Văn Phòng (Office Mode)
- Cấu hình qua cờ `"IsOfficeMode": true` trong `appsettings.json`.
- Cho phép cài đặt phần mềm trên máy tính văn phòng của Kế toán hoặc Ban giám đốc để tra cứu dữ liệu, in lại phiếu cân và xem báo cáo mà **hoàn toàn không cố gắng mở kết nối tới các cổng COM phần cứng** (Đầu cân, RFID, Relay), loại bỏ các cảnh báo lỗi thiết bị ngoại vi không cần thiết.

---

## 8. LỊCH SỬ PHIÊN BẢN (VERSION CHANGELOG)

### Phiên bản V2.4.0 (30/11/2026) — *Phiên bản Hiện Tại*
1. **Thay thế hoàn toàn LibVLC bằng Hikvision Native C++ SDK (x86):**
   - Loại bỏ 2 package `LibVLCSharp.WPF` và `VideoLAN.LibVLC.Windows`.
   - Nhúng 52 DLL native C++ của Hikvision bung thẳng ra thư mục gốc `bin/`.
   - Độ trễ hiển thị Live View giảm từ 1500ms xuống dưới 50ms, triệt tiêu lỗi đơ hình khi mạng chập chờn.
   - Thiết kế thanh OSD Bar giải quyết dứt điểm xung đột Airspace của WPF.
2. **Khắc phục lỗi treo đầu đọc RFID UHF Hopeland S130L:**
   - Chuyển từ cơ chế gọi lệnh phần cứng `Stop()` sang cơ chế **Software Gating** (quét liên tục ở phần cứng, lọc đóng/mở ở phần mềm).
   - Bổ sung Watchdog Heartbeat Ping 10s tự động phát hiện và phục hồi kết nối RS485.
3. **Nâng cấp Watchdog Đầu cân nhịp thở 5 giây:**
   - Giảm thời gian phát hiện mất tín hiệu từ 300 giây xuống 5 giây.
   - Bổ sung thuật toán Safe Delay Reopen (300ms) nhả cổng COM của Windows driver.
4. **Bảo vệ cổng COM Relay chuông:**
   - Thêm cơ chế Self-healing Auto-Reconnect chống mất kết nối âm thầm do xung điện từ Back-EMF của cuộn cảm chuông báo.
5. **Đồng bộ hóa màn hình Cài đặt Thiết bị:**
   - Thay thế toàn bộ các trường RTSP cũ bằng `Port SDK: 8000` và `Kênh Camera: 1`.
   - Tự động tái kết nối Camera khi bấm nút "Lưu toàn bộ cấu hình".
6. **Điền sẵn thông tin đăng nhập trạm cân (PLAN-332):**
   - Tự động điền sẵn tài khoản quản trị `admin` / `123` và gán `IsDefault="True"` trên nút "ĐĂNG NHẬP" để nhấn Enter vào thẳng Dashboard.
7. **Đồng bộ hóa số cân Thời gian thực Zero-Lag (PLAN-333):**
   - **Parser Frame thông minh:** Quét ngược từ cuối chuỗi để trích xuất frame hoàn chỉnh mới nhất (cho cả Vishay VT-220 và Flintec FT-111D), triệt tiêu hoàn toàn độ trễ 40–80ms do frame dở dang ở đuôi.
   - **Cơ chế Chống dồn toa (Anti-Congestion Buffer Purge):** Tự động phát hiện ứ đọng hàng đợi cổng COM (`BytesToRead > 40 bytes`) và gọi `DiscardInBuffer()`, không bao giờ hiển thị dữ liệu quá khứ.
   - **Thuật toán Fast-Track Ổn định (3 mẫu):** Khi đầu cân phần cứng gửi cờ xác nhận ổn định (`P+` hoặc `i00`), phần mềm chỉ cần đối soát 3 mẫu liên tiếp để chốt số ngay trong **0.2 giây** (rút ngắn gấp 5 lần so với chờ đủ 10 mẫu).
   - **Làm tươi 60 FPS & DispatcherPriority.Render:** Tăng tần số cập nhật số cân lên 16ms (60 FPS) và nâng mức ưu tiên render WPF cao nhất, vẽ số cân mượt mà tức thời bất kể camera Live View đang chạy tải cao.
8. **Loại bỏ dòng cảnh báo màu vàng & Tối giản OSD Camera (PLAN-334):**
   - Gỡ bỏ hoàn toàn TextBlock màu vàng (`#FFD54F`) khỏi thanh tiêu đề Camera trên màn hình Dashboard.
   - Tắt cơ chế đẩy thông báo kết nối lại của Đầu cân và RFID lên thanh Camera.
   - Trạng thái thiết bị được biểu thị tinh gọn, chuẩn mực qua chấm tròn LED (Xanh/Đỏ/Vàng) và ghi log Serilog, mang lại giao diện tĩnh tại, chuyên nghiệp, tạo sự an tâm tuyệt đối cho người vận hành.
9. **Tích hợp Font LED 7 Đoạn DSEG7 Classic & Cô lập Luồng Chống Treo Giao diện (PLAN-335):**
   - **Font LED 7 đoạn DSEG7 Classic:** Sao chép và nhúng `DSEG7Classic-Bold.ttf` từ dự án V2, áp dụng cho mặt số cân `WeightDisplay` trên Dashboard, loại bỏ hoàn toàn số 0 gạch chéo của font Consolas cũ, hiển thị chuẩn mặt số điện tử trạm cân.
   - **Sửa dứt điểm vòng lặp Watchdog liên tục:** Reset mốc thời gian `_lastScaleDataReceivedTime = DateTime.Now` khi phát hiện mất tín hiệu và chặn spam lệnh `ForceReconnect` khi đang trong tiến trình reconnect ngầm.
   - **Tách riêng khóa `_portLock` & Chống treo UI:** Giải phóng hoàn toàn `_weightLock`, chuyển `SafeClosePort()` và `ForceReconnect()` chạy ngầm bất đồng bộ. Khi driver cổng COM bị đơ hoặc cáp cân bị rút đột ngột, luồng giao diện chính và đồng hồ thời gian vẫn chạy mượt mà 60 FPS, không bao giờ bị treo theo.
   - **Phản hồi UI khi Cân Offline:** Lập tức chuyển đèn báo ổn định sang màu Đỏ (`IsScaleStable = false`) khi đầu cân mất kết nối, cảnh báo trực quan chính xác cho người vận hành.
10. **Khôi phục & Tinh chỉnh Huy hiệu Hướng dẫn Vận hành Tinh tế (PLAN-336):**
    - **Tách bạch kênh thông điệp Hướng dẫn vs Trạng thái phần cứng:** Kênh `CameraMessage` hoạt động độc lập tuyệt đối với `CameraStatus`. Khi không có xe hoặc ở trạng thái rảnh, hệ thống hoàn toàn yên tĩnh, không hiển thị dòng chữ vàng gây nhiễu thị giác hay báo "Camera Online".
    - **Huy hiệu OSD Tinh tế (Subtle Badge):** Bố trí tại góc trên bên phải thanh OSD Camera với kích thước chữ nhỏ gọn `FontSize="10"`, nền xám sẫm `#1F242C`, viền hổ phách thanh mảnh `#854D0E` và chữ vàng hổ phách nhã nhặn `#FBBF24`.
    - **Nội dung thông điệp chuẩn hóa & Trực quan:**
      - Khi nhận xe: `🚛 ĐANG CÂN XE: 86H-12345 • VUI LÒNG ĐỢI CÂN ỔN ĐỊNH...`
      - Khi xe xuống cân: `♻️ XE ĐÃ XUỐNG CÂN - HỦY LỆNH CHỜ`
      - Khi có thẻ lạ: `⚠️ THẺ [MÃ_THẺ] CHƯA ĐĂNG KÝ!`
      - Khi có xe chen ngang: `⚠️ ĐANG CÓ XE CHỜ TRÊN BÀN CÂN!`
    - **Cơ chế Tự động Ẩn (Auto-Hide 4 giây):** Quản trị vòng đời thông báo bằng `CancellationTokenSource`, tự động thu gọn và biến mất hoàn toàn sau 4 giây hoặc ngay khi xe lưu phiếu thành công/xuống cân (`Visibility.Collapsed`), giữ giao diện luôn gọn gàng và tinh tế.
11. **Sửa triệt để lỗi Tắt/Bật sóng, Watchdog RS485 & Đồng bộ kết nối RFID (PLAN-337):**
    - **Chống xung đột RS485 của Heartbeat (`HopelandSdkDriver.cs`):** Tuyệt đối không gửi lệnh thăm dò `CheckConnect` khi đầu đọc đang chạy continuous `Inventory` hoặc đang mở cổng đọc thẻ xe; giãn chu kỳ rảnh lên 30 giây và yêu cầu 3 lần lỗi liên tiếp mới ngắt kết nối.
    - **Chuẩn hóa Fallback RS485 → RS232 & Retry `GetEPC`:** Kiểm tra `CheckConnect` ngay sau `Create485Conn`; nếu không phản hồi thì đóng cổng RS485 và tự động fallback sang `CreateSerialConn`. Bổ sung cơ chế `Stop` làm sạch + retry `GetEPC` khi bật sóng thất bại kèm giới hạn tần suất (throttle 3 giây) tránh spam đường truyền.
    - **Khắc phục Reconnect & mất `ReaderAddress` (`RfidMultiService.cs`):** Tự động kích hoạt `StartReconnectLoop` nếu khởi tạo ban đầu thất bại; truyền đầy đủ `entry.ReaderAddress` khi reconnect; bổ sung `IRfidReaderDriver.IsReading` để phát hiện và tự phục hồi tức thì mọi lệch pha trạng thái giữa Service và Driver.
    - **Triệt tiêu Deadlock `_isScaleOccupied` & Cứu hộ 1 chạm (`DashboardEventCoordinator.cs`, `DashboardWorkflowService.cs`, `DashboardViewModel.cs`):** Không tắt sóng RFID khi hết 45 giây timeout nếu xe vẫn đang đỗ trên cân ($\ge 200\text{ kg}$); tự động đánh thức và đồng bộ sóng khi bàn cân có tải; bổ sung `ResetAllLocks()` & `ForceResetRfidCycle()` vào nút **LÀM MỚI** giúp giải phóng khóa Zero-Crossing/Cooldown và quẹt lại thẻ ngay lập tức.
12. **Gói gọn thông báo chốt cân 1 dòng & Cố định chiều cao thanh OSD Camera chống giật màn hình (PLAN-338):**
    - **Cố định chiều cao Header Camera (`DashboardView.xaml`):** Chuyển `<RowDefinition Height="Auto"/>` sang `Height="32"`, chia 2 cột (`Auto` và `*`) kèm `TextWrapping="NoWrap"` và `TextTrimming="CharacterEllipsis"`, loại bỏ hoàn toàn hiện tượng giật nhảy khung hình Camera (`WindowsFormsHost`) khi thông báo ẩn/hiện.
    - **Chuẩn hóa thông điệp 1 hàng (`UiText.cs`, `WeighingBusinessService.cs`, `DashboardViewModel.cs`):** Gói gọn toàn bộ thông tin chốt cân (Biển số, Tổng, Hàng, Bì) lên đúng 1 dòng duy nhất (VD: `✅ 60C-16932 • Tổng: 34.340 KG • Hàng: 20.190 KG • Bì: 14.150 KG`) và tự động làm phẳng mọi ký tự xuống dòng tại `ShowCameraMessage`.
13. **Kiến trúc Stateless Gate RFID (New-ID Trigger & Chống spam tầm xa) & Xử lý 3 lỗi nghiêm trọng (PLAN-339):**
    - **Stateless Weight Gate & Always-Ready RFID (`HopelandSdkDriver.cs`, `RfidMultiService.cs`, `DashboardEventCoordinator.cs`):**
      - Đầu đọc trạm cân (`ScaleIn`/`ScaleOut`) bật sẵn `GetEPC` (`Always-Ready`) ngay sau khi kết nối/reconnect, loại bỏ hoàn toàn cơ chế đóng/mở cờ 3 tầng dễ deadlock.
      - Hạ log callback thô `OutPutTags`/`EventUpload` xuống `Log.Debug` chống phình dung lượng ổ đĩa khi dùng ăng-ten UHF tầm xa.
      - Áp dụng 2 chốt chặn tức thời ngay trên luồng nền trong `OnRfidCardRead` (0ms, không đánh thức UI, không spam log/đèn): (1) Bàn cân trống `< MinWeightThreshold` → chặn im lặng xe đậu ngoài xa; (2) `ShouldIgnoreRfidRead` (Active Session + Zero-Crossing + Cooldown 3s) → chỉ mở chuyến xe mới khi xuất hiện **mã thẻ ID mới**.
    - **Triệt tiêu Race Condition cân nối đuôi (`DashboardViewModel.cs`):** Loại bỏ `await Task.Delay(2000)` + `ResetForm()` sau khi lưu thành công; tách `ClearFormInputsOnly()` và dùng `autoHide: true` để tuyệt đối không xóa nhầm xe nối đuôi vừa quẹt thẻ.
    - **Tự động Reconnect đầu cân khi mở lỗi lúc khởi động (`ScaleService.cs`):** Kích hoạt `StartReconnectLoop()` ngay trong nhánh `catch` của `OpenPort()`, bỏ rào `_isConnected` trong `ForceReconnect()` và đồng bộ `_serialPort` trong `lock (_portLock)`.
    - **Khóa tuần tự Auto-Save, báo lỗi OSD & sửa `VehicleId = NULL` (`BackgroundAutomationService.cs`, `DashboardSaveService.cs`, `WeighingBusinessService.cs`):** Bổ sung `SemaphoreSlim _autoSaveLock`, hiển thị rõ lý do thất bại lên thanh OSD vàng 1 dòng, và truyền/ánh xạ đầy đủ khóa ngoại `VehicleId` cho cả Cân 1 lần lẫn Cân 2 lần.
14. **Chống đơ UI Camera Hikvision, vá Memory/Event Leak, chống phình Log & khóa nguyên tử `TicketID` (PLAN-340):**
    - **Camera không bao giờ làm đơ giao diện (`CameraService.cs`):** Bọc toàn bộ hàm C++ blocking của Hikvision SDK (`NET_DVR_Init`, `NET_DVR_Login_V30`, `NET_DVR_RealPlay_V40`, `NET_DVR_StopRealPlay`, `NET_DVR_Logout`) trong `Task.Run(...)` kết hợp `.ConfigureAwait(false)`, bổ sung `StopRealPlayAsync()` và giới hạn chờ 500ms ở `StopRealPlay()`.
    - **Vá triệt để Memory/Event Leak (`DashboardViewModel.cs`, `DashboardEventCoordinator.cs`):** Gỡ đăng ký `_coordinator.RfidScanningStateChanged` và giải phóng `_rfidScanningDelayTimer` trong `DashboardViewModel.Dispose()`; tách 2 lambda ẩn danh của Coordinator thành phương thức đặt tên và hủy đăng ký đầy đủ trong `Dispose()`.
    - **Chống phình ổ đĩa Log 24/7 (`HopelandSdkDriver.cs`, `App.xaml.cs`):** Chỉ ghi `Log.Debug` cho thẻ sau khi đã vượt qua bộ lọc `EpcCooldownMs` (giảm > 98% dòng log khi dùng ăng-ten UHF tầm xa) và giới hạn dung lượng xoay vòng file Serilog ở mức 20 MB/file (`fileSizeLimitBytes`, `rollOnFileSizeLimit: true`).
    - **Khóa nguyên tử sinh mã `TicketID` + Insert DB (`WeighingBusinessService.cs`):** Giữ `_ticketIdLock` xuyên suốt từ lúc truy vấn `Max(TicketID)` đến khi `SaveChangesAsync()` commit xong cho cả 3 luồng tạo phiếu (Cân 1 lần, Cân 2 lần - Lần 1, Tạo phiếu sự cố thủ công), triệt tiêu 100% nguy cơ trùng khóa chính khi lưu song song.
15. **Chuyển đầu đọc `Desk` sang cơ chế Always-Ready & Hoàn thiện UX Tab Đăng ký xe (PLAN-341):**
    - **Always-Ready cho đầu đọc `Desk` (`RfidMultiService.cs`, `BackgroundAutomationService.cs`):** Mở sẵn `ResumeReading()` ngay khi khởi tạo và sau Reconnect cho tất cả đầu đọc kể cả `Desk`. Gỡ bỏ hoàn toàn lệnh tắt/bật `Desk` theo trọng lượng bàn cân — cho phép quẹt thẻ đăng ký xe mới / gán thẻ mọi lúc kể cả khi bàn cân trống.
    - **Đồng bộ `Auto Mode` & Chống xử lý trùng 2 nơi (`BackgroundAutomationService.cs`, `VehicleRegistrationViewModel.cs`):** Đồng bộ thuộc tính `IsRegistrationAutoMode` thời gian thực từ UI; nhường toàn quyền cho `VehicleRegistrationViewModel` khi đang ở tab Đăng ký xe để loại bỏ hoàn toàn lỗi cập nhật bì và hú còi trùng 2 lần.
    - **Bảo toàn dữ liệu form & Phân luồng rõ ràng:** Quẹt thẻ chưa đăng ký chỉ điền `RfidCardId` (không xóa trắng Biển số & Khách hàng đã nhập); quẹt thẻ đã đăng ký chỉ tự động cập nhật bì khi `Auto Mode = ON` **và** có xe trên cân ($\ge 200\text{ kg}$), ngược lại chỉ nạp thông tin xe lên form để xem/sửa.
    - **Sửa lỗi đè chữ giao diện (`VehicleRegistrationView.xaml`):** Chia 2 cột cố định giữa tiêu đề `DANH SÁCH XE ĐÃ ĐĂNG KÝ` và khung `🔍 TÌM KIẾM:`.
16. **Đồng bộ khóa chống cân đúp cho trạm cân 2 chiều `ScaleIn` + `ScaleOut` (PLAN-342):**
    - **Dùng chung Cooldown bàn cân (`DashboardWorkflowService.cs`):** Gộp nhóm `ReaderRoles.ScaleIn` và `ReaderRoles.ScaleOut` vào cùng khóa `Weighbridge_{cardId}` trong `ShouldIgnoreRfidRead`, tránh quẹt đúp và nháy đèn 2 lần khi cả hai đầu đọc cùng bắt thẻ.
    - **Khóa Zero-Crossing sớm & Hoàn tác khi lỗi (`DashboardWorkflowService.cs`, `DashboardEventCoordinator.cs`, `BackgroundAutomationService.cs`):** Đưa thẻ vào `_awaitingZeroCrossingCards` ngay tại thời điểm phát `SaveNow` / `SaveWithPending` để chặn đầu đọc đối diện lưu đúp trong lúc chờ SQL/Camera; bổ sung `CancelInFlightSaveLock` tự động gỡ khóa nếu `ExecuteSaveAsync` thất bại.
    - **Kiểm chứng Unit Test (`DashboardWorkflowServiceTests.cs`):** Cập nhật và bổ sung test cho kịch bản cân 2 chiều dùng chung khóa và hoàn tác khóa khi lưu lỗi.
17. **Khắc phục điểm mù Watchdog RFID `Always-Ready` & Đóng cổng an toàn (PLAN-343):**
    - **Health-Check định kỳ khi `Always-Ready` (`HopelandSdkDriver.cs`):** Trong `StartHeartbeat()` (chu kỳ 30s), nếu không có sự kiện thẻ mới trong 30s gần nhất, thực hiện tạm `Stop` → `CheckConnect` → bật lại `GetEPC` trong `_driverLock`; tự động ngắt và phát `Disconnected` sau 3 lần thất bại liên tiếp.
    - **Đóng cổng không block & Dọn dẹp CTS (`HopelandSdkDriver.cs`, `RfidMultiService.cs`):** Bọc `Stop`/`CloseConn` trong `CloseSdkConnectionWithTimeout(..., 1500ms)` chống treo luồng reconnect khi driver USB lỗi; hủy và `Dispose()` `_heartbeatCts` / `ReconnectCts` đúng vòng đời.
18. **Đồng bộ đóng/mở COM, khóa nguyên tử & căn chỉnh Watchdog đầu cân (PLAN-344):**
    - **Chờ đóng handle COM trước khi mở lại (`ScaleService.cs`):** Lưu `_closingPortTask` trong `SafeClosePort()` và chờ hoàn tất tối đa `1500ms` (`WaitForPortClose` / `WaitForPortCloseAsync`) trước khi mở lại cổng trong `OpenPort()` và `StartReconnectLoop()`, loại bỏ lỗi `Access Denied` khi driver USB nhả handle chậm.
    - **Khóa nguyên tử `HandleDisconnect` (`ScaleService.cs`):** Thay cờ `volatile bool` bằng `Interlocked.CompareExchange` trên `_reconnectingFlag` để đảm bảo chỉ duy nhất 1 luồng khởi chạy `StartReconnectLoop`.
    - **Căn chỉnh chu kỳ quét Watchdog (`HardwareWatchdogService.cs`):** Tính chu kỳ kiểm tra động `Math.Clamp(hardwareWatchdogSeconds / 2, 2, 10)` giây để phát hiện mất tín hiệu đầu cân đúng ngưỡng cấu hình.

### Phiên bản V2.3.8 (22/05/2026)
- Tối ưu thuật toán cân nối đuôi (Platoon Weighing): Cho phép cân xe liên tục chỉ cần khác mã thẻ, loại bỏ điều kiện chờ dao động về 0.
- Nâng cấp bộ lọc cooldown RFID theo cặp `{readerRole}_{cardId}`.

### Phiên bản V2.3.6 (20/05/2026)
- Triển khai kiến trúc Local Push UI (0ms latency), loại bỏ `COUNT(*)` từ SQL Server sau mỗi lần lưu phiếu.
- Bổ sung Periodic Calibration Timer ngầm (10 phút) và In-Memory RAM Cache tra cứu xe $O(1)$.
- Tạo chỉ mục vật lý Filtered Index `IX_WeighingTickets_OpenTicketLookup`.

---

## 9. CÁC ĐỀ XUẤT NÂNG CẤP HOÀN THIỆN TIẾP THEO

Để hệ thống AutoWeighbridgeSystem v1 tiếp tục nâng cao tính ổn định, tự động hóa toàn diện và tương thích với lộ trình chuyển đổi số của doanh nghiệp, các khuyến nghị kỹ thuật sau được đề xuất triển khai trong các giai đoạn tiếp theo:

### Đề xuất 1: Module hóa Tầng Điều Khiển Phần Cứng (Hardware Isolated Worker)
- **Thực trạng:** Hiện tại phần cứng (COM Port, Camera SDK) chạy chung tiến trình (`process`) với giao diện WPF. Khi driver cổng USB của máy tính gặp sự cố nghiêm trọng (màn hình xanh hoặc crash ở tầng driver C++), có thể làm ứng dụng giao diện bị đóng đột ngột.
- **Khuyến nghị:** Tách toàn bộ `ScaleService`, `RfidMultiService`, `RelayService` thành một **Windows Service ngầm (Background Worker)** độc lập. Giao diện WPF kết nối tới Service này qua giao thức cục bộ IPC siêu tốc (gRPC qua Named Pipes hoặc Local WebSocket). Nếu giao diện tắt, Service phần cứng vẫn chạy ngầm và ghi nhận phiếu cân an toàn.

### Đề xuất 2: Bổ sung AI Nhận Diện Biển Số Xe (ANPR / OCR Đối Soát Kép)
- **Thực trạng:** Hiện tại hệ thống định danh xe hoàn toàn qua thẻ RFID UHF dán trên cabin. Nếu tài xế mượn thẻ của xe khác cắm vào xe mình, trạm cân tự động không thể phát hiện.
- **Khuyến nghị:** Sử dụng chính Camera quan sát xe Hikvision hiện có, kết hợp thư viện xử lý ảnh AI Onnx Runtime (YOLOv8-Nano ANPR) chạy ngầm để đọc biển số xe thực tế khi xe dừng trên bàn cân. Đối soát tự động:
  $$\text{Biển số Camera} == \text{Biển số gán thẻ RFID}$$
  Nếu phát hiện sai lệch, lập tức khóa cân, phát còi cảnh báo gian lận và thông báo lên điện thoại người quản lý.

### Đề xuất 3: Đồng Bộ Dữ Liệu Lên Cloud Đa Trạm Cân (Centralized Cloud Sync)
- **Thực trạng:** Hiện tại hệ thống đang đồng bộ dữ liệu thông qua file Google Sheets (vốn có giới hạn về số dòng, không hỗ trợ quan hệ dữ liệu phức tạp và không xem được trên các ứng dụng di động chuyên nghiệp).
- **Khuyến nghị:** Triển khai một Web API trung tâm (ASP.NET Core Web API) kết hợp cơ sở dữ liệu Cloud. Các trạm cân tại các mỏ khác nhau sẽ tự động gửi dữ liệu phiếu cân về máy chủ Cloud thông qua giao thức HTTPS REST API có mã hóa JWT. Cung cấp ứng dụng Web/Mobile Dashboard cho Ban giám đốc theo dõi doanh thu và sản lượng thời gian thực mọi lúc mọi nơi.

### Đề xuất 4: Nâng Cấp Quản Lý Bản Quyền Lên Cloud Activation
- **Thực trạng:** File bản quyền `license.dat` và `key.dat` hiện đang được sao chép thủ công bằng tay.
- **Khuyến nghị:** Xây dựng License Server sử dụng cặp khóa bất đối xứng RSA-4096 bit. Khách hàng chỉ cần nhập mã kích hoạt (Product Key) dạng `XXXX-XXXX-XXXX`, phần mềm sẽ tự động gửi `MachineID` lên máy chủ để kích hoạt và gia hạn bản quyền trực tuyến tự động qua Internet.

### Đề xuất 5: Tối Ưu Hóa Giao Diện Đồ Họa Theo Chuẩn Fluent Design
- **Thực trạng:** Giao diện Dashboard v1 sử dụng phong cách Dark Theme cố định.
- **Khuyến nghị:** Chuẩn hóa toàn bộ hệ thống màu sắc, kiểu chữ và hỗ trợ chuyển đổi linh hoạt Dark / Light Theme theo chuẩn thiết kế hiện đại của Windows 11 Fluent UI, giúp nhân viên trực cân ban ngày đỡ mỏi mắt và tăng tính thẩm mỹ chuyên nghiệp cho sản phẩm.
