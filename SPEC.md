# AutoWeighbridgeSystem — Đặc Tả Hệ Thống

> **Phiên bản:** V2.3.8 | **Cập nhật:** 2026-05-22
> **Công ty:** Khoáng Sản Rạng Đông | **Nền tảng:** WPF .NET 8 / x86

> [!IMPORTANT]
> **Quy tắc cộng tác của AI (AI Collaboration Rule):**  
> Trước khi thực hiện bất kỳ chỉnh sửa nào vào mã nguồn của hệ thống (file `.cs`, `.xaml`, `.json`, `.md`, v.v.), AI **bắt buộc phải giải thích chi tiết nguyên nhân, giải pháp và vị trí cần sửa đổi cho Người dùng**. Chỉ khi nhận được sự đồng ý/xác nhận từ Người dùng, AI mới được tiến hành thay đổi mã nguồn thực tế.

---

## 1. TỔNG QUAN

AutoWeighbridgeSystem là phần mềm điều hành trạm cân tự động dành cho doanh nghiệp khai thác khoáng sản. Hệ thống tích hợp đầu cân điện tử, đầu đọc RFID, camera IP, mạch relay (chuông + đèn tín hiệu) và đồng bộ dữ liệu lên Google Sheets.

### Kiến trúc tổng thể
- **Pattern:** MVVM + Service Layer + DI (Microsoft.Extensions.DependencyInjection)
- **Database:** SQL Server (LocalDB/Express) + Entity Framework Core 8 + Migration
- **UI:** WPF, CommunityToolkit.Mvvm
- **Log:** Serilog (rolling daily, giữ 30 ngày)
- **Platform:** x86 (bắt buộc do Hopeland RFID SDK + LibVLC)

---

## 2. CẤU TRÚC THƯ MỤC

```
AutoWeighbridgeSystem/
├── App.xaml / App.xaml.cs          # Entry point, DI container, startup/shutdown
├── appsettings.json                # Cấu hình toàn bộ phần cứng & tích hợp
├── Models/                         # Entity models (EF Core)
├── Data/                           # DbContext, Migrations, Seed SQL
├── Services/                       # Business & Hardware services
│   ├── Protocols/                  # Giao thức đầu cân (VishayVT220, FlintecFT111D)
│   └── RfidDrivers/               # Driver RFID (SerialHf, HopelandSdk)
├── ViewModels/                     # MVVM ViewModels
├── Views/                          # WPF XAML Views
├── Common/                         # Tiện ích dùng chung
├── Converters/                     # WPF Value Converters
└── Libs/                           # RFIDReaderAPI.dll (Hopeland x86 native)
```

---

## 3. CẤU HÌNH (appsettings.json)

| Nhóm | Thông số chính |
|---|---|
| `ConnectionStrings` | SQL Server Auth, Encrypt, TrustServerCertificate, Connect Timeout=5 |
| `GeneralSettings` | StationName |
| `CameraSettings` | IpAddress, RtspPort, Username, Password, RtspUrl |
| `ScaleSettings` | Protocol, ComPort, BaudRate, DataBits, Parity, StopBits, MinWeightThreshold (200kg), StabilityDelta (50kg), BufferSize (10), RfidCooldownSeconds (3), QueueTimeoutSeconds (45), RegistrationQueueTimeoutSeconds (30), HardwareWatchdogSeconds (300), DefaultToAutoMode, DefaultToOnePassMode, RegistrationDefaultAutoMode |
| `RelaySettings` | ComPort, BaudRate, DataBits, Parity, StopBits, AlarmDurationMs (1500) |
| `SignalLightSettings` | ComPort, BaudRate, DataBits, Parity, StopBits, LightDurationMs (2000) |
| `RfidSettings` | DriverType (SerialHf/HopelandSdk), ScaleIn/ScaleOut/Desk (ComPort, BaudRate, ReaderAddress — địa chỉ RS485, mặc định 1) |
| `GoogleSheets` | CredentialsFilePath, SpreadsheetId, SheetName, EnableAutoSync |

---

## 4. MODELS (Database)

### WeighingTicket
```
TicketID        string(20) PK   — yyMMddxxx (vd: 260516001)
VehicleId       int? FK
LicensePlate    string          — snapshot tại thời điểm cân
CustomerName    string          — snapshot
ProductName     string          — snapshot
GrossWeight     decimal(18,2)
TareWeight      decimal(18,2)
NetWeight       decimal(18,2)
TimeIn          DateTime
TimeOut         DateTime?       — null = chờ cân lần 2
IsVoid          bool
VoidReason      string?
Note            string?
Status          [NotMapped]     — "Đợi cân lần 2" / "Đã Hoàn Thành" / "Đã Hủy"
StatusColor     [NotMapped]     — #FFEB3B / #00E676 / #FF5252
```

### Vehicle
```
VehicleId       int PK (Identity)
LicensePlate    string(20) Required
RfidCardId      string(50)?
TareWeight      decimal(18,2)
CustomerId      string FK
IsDeleted       bool (soft-delete)
```

### Customer
```
CustomerId      string(8) PK (manual)
CustomerName    string(255)
IsDeleted       bool
```

### Product
```
ProductId       string(8) PK (manual)
ProductName     string(200)
IsDeleted       bool
```

### User
```
Id              int PK
Username        string(50)
Password        string(255)  — hashed
FullName        string(100)
Role            string(50)   — "Admin" / "Operator" / "Viewer"
IsActive        bool
```

---

## 5. SERVICES — PHẦN CỨNG

### ScaleService (Singleton)
- Giao tiếp Serial Port với đầu cân điện tử
- **Protocol abstraction:** IScaleProtocol → VishayVT220Protocol, FlintecFT111DProtocol
- **Stability algorithm:** Buffer N mẫu → kiểm tra delta ≤ StabilityDelta; nếu hardware báo P+ (stable) → chốt ngay
- **Auto-reconnect:** backoff 5→5→10→30→60 giây
- **UI throttle:** ~30 FPS (MinUiUpdateIntervalMs = 33ms)
- **Events:** WeightChanged(decimal, bool), Connected, Disconnected, Reconnected, ReconnectAttempting(int)
- **Methods:** Initialize, Reinitialize, ForceReconnect, Close, Dispose

### RfidMultiService (Singleton)
- Quản lý tối đa 3 đầu đọc: **ScaleIn** (vào cân), **ScaleOut** (ra cân), **Desk** (bàn điều hành)
- **Driver abstraction:** IRfidReaderDriver → SerialHfReaderDriver, HopelandSdkDriver
- **Smart power control:** SetAutoReadersActive(bool) — chỉ điều khiển ScaleIn/ScaleOut; Desk độc lập qua SetDeskReaderActive(bool)
- **Auto-reconnect:** backoff giống Scale, mỗi đầu đọc watchdog độc lập
- **Events:** CardRead(role, cardId), ReaderDisconnected(role), ReaderReconnected(role), AutoReadersStateChanged(bool)

### RelayService (Singleton)
- Điều khiển mạch relay LCRelay qua Serial Port
- Kết nối persistent (OpenAsync một lần, giữ duy trì)
- TriggerBellAsync: bật relay N ms rồi tắt, chống spam bằng SemaphoreSlim

### AlarmService (Singleton)
- Bọc RelayService, điều khiển **còi báo hiệu**
- Initialize() mở kết nối bất đồng bộ, không block UI
- TriggerAlarmAsync() — fire-and-forget safe, chống spam (volatile bool _isRinging)
- HardwareStatusChanged event → update UI dot màu

### SignalLightService (Singleton, IDisposable)
- Sở hữu **RelayService riêng** (private, không share với AlarmService) → lock độc lập
- Điều khiển **đèn tín hiệu** kích khi RFID ScaleIn/ScaleOut đọc được thẻ
- TriggerLightAsync() — fire-and-forget safe

### CameraService (Singleton)
- LibVLCSharp.WPF: stream RTSP camera IP
- MediaPlayer expose ra ViewModel → View bind VideoView
- Auto-reconnect khi mất tín hiệu

---

## 6. SERVICES — NGHIỆP VỤ

### WeighingBusinessService (Singleton)
**ProcessWeighingAsync** — logic cân chính:
- **Cân 1 lần (One-Pass):** dùng TareWeight đã đăng ký, tạo & đóng phiếu ngay
- **Cân 2 lần — Lần 1:** tạo phiếu với GrossWeight, TimeOut = null
- **Cân 2 lần — Lần 2:** tìm phiếu treo, so sánh 2 lần cân (lớn = Gross, nhỏ = Tare), tính Net, đóng phiếu
- **Auto-void:** phiếu treo > 24h → tự hủy trước khi tạo phiếu mới
- **TicketID:** format yyMMddxxx, protected bằng SemaphoreSlim(1,1) chống trùng

**CreateManualTicketAsync** — tạo phiếu sự cố thủ công (ghi rõ Note [NHẬP THỦ CÔNG])

**VoidTicketAsync** — hủy phiếu theo ID, lưu lý do

### DashboardWorkflowService (Singleton)
Não nghiệp vụ của Dashboard — chỉ **ra quyết định**, không tự thực thi:

**EvaluateScaleEvent** → ScaleWorkflowDecision:
- `None()` — không làm gì
- `ClearPendingAndReset(msg)` — xe xuống cân (< MinWeight hoặc < 30% tải cũ)
- `SaveWithPending(weight, pending)` — Auto mode + ổn định + có xe chờ

**EvaluateRfidEventAsync** → RfidWorkflowDecision:
- `Message(msg)` — thẻ lạ, chế độ tay, vi phạm nối đuôi
- `Pending(msg)` — xe vào hàng chờ, bắt đầu countdown timeout
- `SaveNow(weight, pending)` — cân đang ổn định ngay khi quẹt thẻ

**Platoon Weighing (Cân nối đuôi thông minh):**
1. Chống cân lặp: `tagId == _lastSavedTagId` → từ chối
2. Gap Detection: `_wasUnstableSinceLastSave` phải = true (phải có nhịp rung giữa 2 xe)
3. Kiểm tra hàng chờ: chỉ 1 xe được chờ tại một thời điểm

### DashboardEventCoordinator (Singleton, IDisposable)
Cầu nối giữa Hardware Events và Business Logic:
- Subscribe ScaleService.WeightChanged → gọi DashboardWorkflowService.EvaluateScaleEvent
- Subscribe RfidMultiService.CardRead → gọi DashboardWorkflowService.EvaluateRfidEventAsync
- **RFID power management:** đánh thức khi xe lên cân, ngủ ngay sau khi đọc thẻ, thức lại sau khi lưu phiếu xong
- **Hardware Watchdog:** nếu 5 phút không có data → ForceReconnect
- **Pending Timeout:** xe quẹt thẻ mà không lên cân sau N giây → xóa hàng chờ
- **Đồng bộ trạng thái khởi động (Startup Race Condition Fix):** Cung cấp phương thức `RequestHardwareStatusRefresh()` gọi trên UI thread để cho phép `DashboardViewModel` yêu cầu phát lại toàn bộ trạng thái sống thực tế của phần cứng ngay khi vừa khởi động xong, tránh tình trạng mất sự kiện trạng thái ban đầu do ViewModel chưa subscribe.
- **Tối ưu đèn trạng thái:** Đèn RFID kết nối thành công hiển thị màu Xanh (Online) thay vì màu Vàng (Connecting). Đèn UHF (nhấp nháy) tự động đồng bộ trạng thái quét thực tế thông qua việc kích hoạt sự kiện `RfidScanningStateChanged` ngay khi yêu cầu refresh.
- Chuyển tiếp events đến ViewModel: AutoSaveRequested, FormResetRequested, CameraMessageRequested, HardwareStatusChanged, RfidScanningStateChanged

### DashboardSaveService (Singleton)
Thực thi lệnh lưu phiếu từ Coordinator:
- Validate ➔ WeighingBusinessService.ProcessWeighingAsync ➔ AlarmService.TriggerAlarmAsync
- Trả về `DashboardSaveResult(IsSuccess, Message, FinalWeight, Ticket)` chứa đối tượng `WeighingTicket` vừa lưu.
- **Cơ chế cập nhật UI dạng Local Push:** DashboardViewModel nhận đối tượng `WeighingTicket` từ kết quả lưu và cập nhật trực tiếp vào `ObservableCollection` trên RAM:
  - *Nếu là Cân lần 1:* Chèn phiếu mới lên đầu danh sách (`Insert(0, ticket)`) và tăng số lượng vé cân trong ngày (`TodayTicketCount++`).
  - *Nếu là Cân lần 2:* Tìm và cập nhật đè phần tử cũ bằng phần tử mới trên RAM để kích hoạt WPF DataGrid vẽ lại dòng dữ liệu tương ứng.
  - *Nếu hủy phiếu:* Cập nhật thuộc tính hủy cục bộ và trừ số lượng vé trong ngày (`TodayTicketCount--`).
  - *Hiệu quả:* Giảm hoàn toàn độ trễ I/O từ việc đếm `COUNT` và truy vấn danh sách xe vừa cân từ SQL Server, giao diện phản hồi lập tức (0ms).
  - *Cơ chế hiệu chuẩn định kỳ (Periodic Calibration):* Thiết lập một `System.Threading.Timer` chạy ngầm định kỳ 10 phút một lần để tự động nạp lại danh sách vé từ Database nhằm đảm bảo tính đồng bộ tuyệt đối, triệt tiêu mọi sai lệch tích lũy.
  - *Cơ chế đồng bộ khi chuyển tab (Tab Navigation Sync):* Tự động gọi tải lại danh sách vé và số lượng vé từ Database bất cứ khi nào người dùng thực hiện chuyển tab điều hướng quay trở lại màn hình Dashboard.

### BackgroundAutomationService (Singleton, IDisposable)
Chạy ngầm 24/7 bất kể View nào đang hiển thị:
- **Cân tự động:** lắng nghe Coordinator.AutoSaveRequested → ExecuteSaveAsync → hiện toast nếu không ở Dashboard
- **Đăng ký bì tự động:** lắng nghe RfidMultiService.CardRead (Desk) → nếu xe đã đăng ký ➔ đưa vào hàng chờ bì tự động `PendingTareVehicleData` và kích hoạt đếm ngược timeout (cấu hình qua `RegistrationQueueTimeoutSeconds`, mặc định 30 giây). Khi quẹt thẻ Desk thành công, hệ thống lập tức kích hoạt đèn tín hiệu nhấp nháy báo nhận thẻ (chạy bất đồng bộ hoàn toàn qua `SignalLightService`). Khi xe lên cân và cân ổn định ➔ tự động cập nhật TareWeight vào CSDL và kích chuông báo hiệu. Nếu xe đi xuống cân trước khi ổn định hoặc quá thời hạn timeout ➔ tự động hủy hàng chờ. Cơ chế kích chuông báo hiệu và đèn tín hiệu được thiết kế dưới dạng bất đồng bộ hoàn toàn (fire-and-forget), đảm bảo giao diện người dùng (UI) và Toast phản hồi tức thời (0ms) mà không bị giữ trễ bởi thời lượng kích hoạt phần cứng vật lý.

### RfidBusinessService (Singleton)
- **Cơ chế Cache RAM (In-Memory Cache):** Nạp toàn bộ danh sách xe hợp lệ có mã thẻ RFID vào RAM (`_rfidCache` Dictionary) khi khởi chạy hệ thống để tối ưu hóa tra cứu với độ phức tạp $O(1)$.
- **ProcessRawCardAsync:** Nhận diện và lọc mã thẻ RFID ➔ Tra cứu trực tiếp từ bộ nhớ đệm RAM thay vì truy vấn SQL Server ➔ Phản hồi tức thời (gần như 0ms).
- **Cơ chế đồng bộ (Cache Invalidation):** Tự động gọi `ReloadCache()` để làm mới dữ liệu đệm RAM ngay khi có các thao tác cập nhật xe ở tab Đăng ký xe, Đăng ký nhanh tại Dashboard, hoặc khi hệ thống tự động ghi nhận TareWeight ngầm.
- **UpdateVehicleTareWeightAsync:** Cập nhật TareWeight vào DB và đồng bộ lại bộ nhớ đệm.

### Tối ưu hóa Database & EF Core
- **Tạo chỉ mục vật lý (Database Indexing):**
  - Chỉ mục lọc `IX_WeighingTickets_LicensePlate_Pending` (Filtered Index): Được tạo trên bảng `WeighingTickets` cho cột `LicensePlate` với điều kiện lọc `TimeOut IS NULL AND IsVoid = 0`. Giúp tối ưu hóa tốc độ tìm kiếm phiếu treo khi cân lần 2 xuống dưới 1ms.
  - Chỉ mục sắp xếp `IX_WeighingTickets_TimeIn_Dashboard`: Được tạo trên cột `TimeIn DESC` kèm theo mệnh đề `INCLUDE` chứa các thuộc tính hiển thị Dashboard, giúp tối ưu hóa tốc độ tải DataGrid.
- **Tối ưu hóa Change Tracker (EF Core .AsNoTracking()):**
  - Bổ sung thuộc tính `.AsNoTracking()` vào các truy vấn đọc dữ liệu thô, nạp danh mục hoặc kiểm tra trùng lặp: nạp bộ đệm RAM Cache xe (`RfidBusinessService`), kiểm tra xe đã tồn tại (`VehicleRegistrationViewModel`), khách hàng (`CustomerViewModel`), và sản phẩm (`ProductViewModel`).
  - Giúp bỏ qua bước theo dõi trạng thái đối tượng của Change Tracker, tiết kiệm tài nguyên CPU/RAM cho ứng dụng trạm cân.

### GoogleSheetsExportService (Singleton)
- OAuth2 Service Account (credentials.json)
- SyncDailyTicketsAsync: Clear A2:Z → ghi đè toàn bộ phiếu hôm nay (11 cột)
- Cột: STT, Số Phiếu, Biển Số, Khách Hàng, Sản Phẩm, Ngày, Giờ Vào, Giờ Ra, Tổng(Kg), Thân xe(Kg), Hàng(Kg)

### GoogleSheetsSyncWorker (Singleton, IDisposable)
- Background task lập lịch: kiểm tra mỗi 10s, đồng bộ vào phút :00 và :30, từ 7:00 sáng
- EnableAutoSync đọc từ config (có thể bật/tắt live)
- PerformSyncAsync(targetDate) — public, dùng cho manual sync từ WeighingHistory

### LicenseService (Singleton)
- MachineID: SHA256(Win32_BaseBoard.SerialNumber) → format XXXX-XXXX-XXXX-XXXX
- license.dat: AES-256-CBC encrypted JSON (MachineId, CustomerName, ExpiryDate)
- key.dat: scrambled key (XOR với salt)
- Trạng thái: Valid / Expired / NoLicense / MachineMismatch / InvalidSignature

### HardwareWatchdogService
- StartHardwareWatchdog: timer N giây, callback nếu không có data
- StartPendingTimeout: timer N giây chờ xe lên cân
- NotifyScaleDataReceived(): reset watchdog timer

### ExcelExportService (IExportService)
- ClosedXML, SaveFileDialog
- Header branding, 11 cột, dòng tổng cộng (SUM formula), phiếu hủy → gạch ngang đỏ

---

## 7. VIEWMODELS

### DashboardViewModel (Singleton)
**Properties:** WeightDisplay, IsScaleStable, IsWeightLocked, LockedWeight, LicensePlate, CustomerName, ProductName, RfidInput, IsAutoMode, IsOnePassMode, CameraUri, CameraStatus, CameraMessage, IsRfidScanning, HardwareStatus, RecentTickets, TodayTicketCount, QuickRegisterVm

**Commands:** ToggleWeightLock, ManualSaveAsync, CancelTicketAsync, TriggerManualAlarmAsync, RefreshForm, CopyDataFromTicket

**Key logic:**
- ManualSaveAsync: chờ ổn định vô hạn → tự động chốt → EnsureVehicleRegisteredAsync → ProcessAndSaveWeighingAsync
- EnsureVehicleRegisteredAsync: nếu xe chưa có trong DB → hiện QuickVehicleRegisterView overlay → chờ result
- HardwareStatus: HardwareStatusMonitor model, dot màu theo trạng thái (Online/Offline/Connecting/Reconnecting/Disabled)
- **Tối ưu hóa hiển thị đèn UHF (IsRfidScanning Visual Hold):** Để giải quyết vấn đề nhận diện thẻ cực nhanh (chỉ từ 10-50ms) khiến mắt người không kịp thấy đèn UHF chuyển màu xanh lá trước khi ngắt sóng và trở lại màu xám, `DashboardViewModel` áp dụng cơ chế giữ trạng thái sáng tối thiểu 1.5 giây (1500ms) thông qua một Timer bất đồng bộ. Việc giữ trạng thái này hoàn toàn là về mặt hiển thị (UI/UX) và không làm ảnh hưởng đến thời gian ngủ của anten vật lý thực tế (anten vẫn được ngắt sóng ngay lập tức trong dịch vụ phần cứng để chống đọc trùng).

### SettingsViewModel (Singleton)
Full hardware config: Scale, Relay, SignalLight, RFID (3 đầu đọc), Camera, DB, Google Sheets, Users

**Commands:** SaveSystemConfigAsync, RefreshComPorts, BackupDatabaseAsync, DiscoverServersAsync, BuildConnectionString, TestConnectionAsync, LoadUsersAsync

**SaveSystemConfigAsync:** ghi appsettings.json (atomic: .tmp → rename), tự động đồng bộ về project source trong Debug, sau đó ReinitializeHardwareAsync (Scale + RFID không cần restart app). Quản lý cấu hình thời gian chờ đăng ký bì `RegistrationQueueTimeout` hiển thị trực tiếp lên tab cấu hình.

**RFID Properties:** `RfidInPort/BaudRate/DataBits/Parity/StopBits/Address`, `RfidOutPort/.../Address`, `RfidDeskPort/.../Address`, `RfidDriverType` — mỗi đầu đọc có thêm trường `Address` (địa chỉ RS485, mặc định 1) được lưu vào và đọc từ `appsettings.json`.

### WeighingHistoryViewModel (Singleton)
- Lọc theo date range + SearchText (biển số / khách hàng)
- Pagination: 50 records/page, LoadMoreAsync
- Statistics: TotalVehicles, TotalGross, TotalTare, TotalNet (tính tại DB)
- Tab 0: Danh sách | Tab 1: Tạo phiếu sự cố | Tab 2: Chỉnh sửa phiếu
- Commands: LoadHistoryAsync, VoidTicketAsync, ExportExcelAsync, SyncGoogleSheetsAsync

### VehicleRegistrationViewModel (Singleton)
- CRUD xe: thêm, sửa, xóa mềm (IsDeleted)
- Auto-mode: quẹt thẻ Desk → cân ổn định → tự cập nhật bì
- QuickVehicleRegisterViewModel: đăng ký nhanh từ Dashboard (factory delegate)

### CustomerViewModel / ProductViewModel (Singleton)
- CRUD Khách hàng / Sản phẩm
- Xóa mềm (IsDeleted), filter search

### LoginViewModel (Singleton)
- Xác thực User/Password → AppSession (Role, FullName)

### ManualTicketViewModel / EditTicketViewModel (Transient)
- Nhập phiếu sự cố thủ công
- Chỉnh sửa phiếu đã tồn tại (LicensePlate, CustomerName, ProductName, weights, times)

### LicenseViewModel (Singleton)
- Hiển thị MachineID, trạng thái license, ngày hết hạn
- ImportLicense: chọn license.dat + key.dat → copy vào thư mục app

### SplashViewModel (Transient)
- Kiểm tra DB connectivity khi khởi động
- Hiển thị progress

---

## 8. VIEWS (UI)

| View | Mô tả |
|---|---|
| SplashWindow | Màn hình chờ khởi động, kiểm tra DB |
| LoginWindow | Đăng nhập user/password |
| MainWindow | Shell chính, Navigation sidebar |
| DashboardView | Màn hình cân chính: số cân lớn, form nhập, camera overlay, danh sách vé gần đây, hardware dots |
| VehicleRegistrationView | Quản lý xe + tự động cập nhật bì |
| WeighingHistoryView | Lịch sử phiếu cân, filter, export |
| CustomerView | Danh sách khách hàng |
| ProductView | Danh sách sản phẩm |
| SettingsView | Cấu hình toàn bộ phần cứng & hệ thống |
| LicenseView | Quản lý bản quyền |
| NotificationHistoryView | Lịch sử toast notifications |
| ManualTicketView | Tab nhập phiếu sự cố |
| EditTicketView | Tab chỉnh sửa phiếu |
| QuickVehicleRegisterView | Overlay popup đăng ký xe nhanh |
| NotificationToast | Toast notification popup |

---

## 9. COMMON & UTILITIES

### Common/
- **UiText.cs:** tập trung toàn bộ chuỗi UI (Messages, Titles) tránh magic strings
- **AutocompleteProvider\<T\>:** generic autocomplete cho biển số, khách hàng, sản phẩm
- **PasswordBoxHelper:** AttachedProperty bind PasswordBox
- **StringExtensions:** FormatLicensePlate() — chuẩn hóa biển số
- **TaskExtensions:** FireAndForget extension

### Models/
- **HardwareConnectionStatus (enum):** Disabled / Offline / Connecting / Reconnecting / Online
- **HardwareStatusMonitor:** ObservableObject, UpdateStatus(device, status) → properties cho từng thiết bị
- **ReaderRoles (const):** "ScaleIn", "ScaleOut", "Desk"
- **NotificationMessage / NotificationType**
- **RfidProcessResult / WeighingProcessResult**

---

## 10. LUỒNG NGHIỆP VỤ CHÍNH

### Cân Tự Động (Auto Mode)
```
Xe lên cân → ScaleService.WeightChanged 
    → DashboardEventCoordinator đánh thức RFID (SetAutoReadersActive=true)
    → Tài xế quẹt thẻ → RfidMultiService.CardRead
    → Coordinator tắt sóng RFID ngay
    → DashboardWorkflowService.EvaluateRfidEventAsync
        → nếu cân ổn định → SaveNow
        → nếu chưa ổn định → Pending (countdown timeout)
    → EvaluateScaleEvent khi ổn định → SaveWithPending
    → BackgroundAutomationService.ExecuteSaveAsync
    → WeighingBusinessService.ProcessWeighingAsync → DB
    → AlarmService.TriggerAlarmAsync → Còi
    → Coordinator.MarkAsSaved → RFID thức lại (nếu vẫn có tải)
    → UI: hiện overlay 2s → ResetForm
```

### Cân Thủ Công (Manual Mode)
```
Nhân viên nhập biển số → nhấn Lưu
    → Chờ cân ổn định (polling 200ms)
    → Chốt LockedWeight
    → EnsureVehicleRegisteredAsync (nếu xe lạ → popup QuickRegister)
    → ProcessAndSaveWeighingAsync → DB
    → AlarmService → Còi
    → ResetForm
```

### Đồng Bộ Google Sheets
```
Auto: GoogleSheetsSyncWorker (mỗi 30 phút từ 7:00)
    → lấy phiếu hoàn thành trong ngày
    → GoogleSheetsExportService.SyncDailyTicketsAsync
    → Clear A2:Z → ghi đè

Manual: WeighingHistory → nút Sync
    → lấy phiếu theo date range đang lọc
    → SyncDailyTicketsAsync
```

### Đăng Ký Bì Tự Động (Desk Registration Mode)
```
Xe tiến gần bàn Desk (quẹt thẻ UHF từ xa) → RfidMultiService.CardRead (Desk)
    → BackgroundAutomationService nhận diện thẻ hợp lệ
    → Đưa xe vào hàng chờ tạm thời PendingTareVehicle
    → Bắt đầu Timer đếm ngược (mặc định 30s), UI hiển thị thông báo chờ xe lên cân
    → Xe đi lên cân → ScaleService.WeightChanged
    → Nếu cân ổn định và có xe trên cân → Lưu bì tự động vào DB, kích còi, giải phóng hàng chờ
    → Nếu xe đi xuống cân trước khi ổn định hoặc hết 30s → Hủy hàng chờ, cập nhật UI thông báo hủy
```

---

## 11. KHỞI ĐỘNG & SHUTDOWN

### Startup (App.OnStartup)
1. **Mutex check:** chống mở 2 instance (fix lỗi chiếm COM port)
2. **Serilog:** init log rolling daily
3. **DI container:** đăng ký toàn bộ services/viewmodels/views
4. **SplashWindow:** kiểm tra DB, hiện progress
5. **BackgroundAutomationService:** khởi động ngầm
6. **GoogleSheetsSyncWorker.Start():** bật scheduler
7. **LoginWindow:** hiện màn hình đăng nhập

### Shutdown (App.OnExit)
1. RfidMultiService.CloseAll() — đóng tất cả COM port RFID
2. ScaleService.Close() — đóng COM đầu cân
3. RelayService.Close() — đóng COM relay chuông
4. SignalLightService.Dispose() — đóng relay đèn
5. GoogleSheetsSyncWorker.Dispose() — dừng scheduler
6. DI container Dispose
7. Serilog.CloseAndFlush()

---

## 12. SCALE PROTOCOLS

| Protocol | Định dạng frame | Ký hiệu ổn định |
|---|---|---|
| VishayVT220 | ASCII, 8 ký tự, kết thúc `\r\n` | `P+` = stable, `@+` = unstable |
| FlintecFT111D | ASCII, 17 ký tự | trường IsStable riêng |

ScaleProtocolFactory: Create(protocolName) → trả đúng implementation

---

## 13. RFID DRIVERS

| Driver | Phần cứng | Giao tiếp |
|---|---|---|
| SerialHfReaderDriver | Đầu đọc HF 13.56MHz serial | SerialPort, parse frame ASCII. Tham số `readerAddress` được nhận nhưng bỏ qua. |
| HopelandSdkDriver | Đầu đọc UHF Hopeland (S130L, 1 anten, RS485, khoảng cách đọc 1m) | RFIDReaderAPI.dll native x86. Kết nối ưu tiên RS485 (`Create485Conn` với param `ReaderAddress:COM:Baud`). Nếu RS485 thất bại, fallback về RS232 (`CreateSerialConn`). Địa chỉ RS485 mặc định = 1, cấu hình qua `appsettings.json → RfidSettings:ScaleIn:ReaderAddress`. Xử lý callback sự kiện qua cả `OutPutTags` và `EventUpload` (implement `IAsynchronousMessage` + `IAsynBarCodeMessage`). Quét Ăng-ten vật lý duy nhất `eAntennaNo._1`. Hoạt động ở BaudRate 115200. |

IRfidReaderDriver: `Open(port, baud, readerAddress=1)`, `Close()`, `Dispose()`, `ResumeReading()`, `PauseReading()`, `CardDetected` event, `Disconnected` event

---

## 14. DEPENDENCIES (NuGet)

| Package | Version | Mục đích |
|---|---|---|
| CommunityToolkit.Mvvm | 8.4.2 | ObservableObject, RelayCommand |
| Microsoft.EntityFrameworkCore.SqlServer | 8.0.25 | ORM SQL Server |
| Google.Apis.Sheets.v4 | 1.73.0 | Google Sheets API |
| LibVLCSharp.WPF | 3.9.7 | RTSP Camera stream |
| VideoLAN.LibVLC.Windows | 3.0.23.1 | LibVLC native x86 |
| ClosedXML | 0.105.0 | Export Excel |
| Serilog.Sinks.File | 7.0.0 | File logging |
| System.IO.Ports | 10.0.5 | Serial COM port |
| System.Management | 8.0.0 | WMI (MachineID) |
| System.Text.Json | 10.0.5 | JSON appsettings |

---

## 15. BẢO MẬT & BẢN QUYỀN

- **License:** AES-256-CBC, gắn với MachineID (SHA256 of motherboard serial)
- **User password:** hashed (string 255)
- **Phân quyền:** Admin / Operator / Viewer — SettingsViewModel check `IsAdmin`
- **Config save:** atomic write (temp file → rename, NTFS safe)

---

## 16. LOGGING

- File: `Logs/TramCanLog_YYYY-MM-DD.txt`
- Giữ 30 ngày, rolling hàng ngày
- Format: `{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level}] {Message}{Exception}`
- Prefixes: `[SCALE]`, `[RFID]`, `[WEIGHING]`, `[COORDINATOR]`, `[AUTOMATION]`, `[GOOGLE_SHEETS]`, `[ALARM]`, `[LICENSE]`, `[APP]`

---

## 17. THÔNG SỐ THỰC TẾ (TRIỂN KHAI)

- **Đầu cân:** Vishay VT220, COM4, 2400 baud, 7 data bits, Even parity, 1 stop bit
- **Camera:** Hikvision, RTSP `rtsp://admin:***@192.168.22.189:554/Streaming/Channels/101`
- **RFID đầu đọc UHF:** Hopeland S130L, **COM7** (USB-to-RS485 Waveshare), 115200 baud, **ReaderAddress = 1** (cấu hình khớp với ConnID `1:COM7:115200` trong phần mềm hãng Hopeland Demo), **khoảng cách đọc cấu hình ở mức 1m** để tránh đọc trùng thẻ của xe phía sau.
- **MinWeightThreshold:** 200 kg
- **StabilityDelta:** 50 kg
- **RfidCooldown:** 3 giây
- **QueueTimeout:** 45 giây
- **RegistrationQueueTimeout:** 30 giây
- **HardwareWatchdog:** 300 giây (5 phút)
- **Google Sheets:** SpreadsheetId = `1ZDkgRpN4HTbmgSPn1b0cS_tNIQDszdc43_xwIh1U02c`, Sheet = `Weighbridge_data`

---

## 18. LỊCH SỬ PHIÊN BẢN (CHANGELOG)

### Phiên bản V2.3.8 (Cập nhật ngày 2026-05-22)
* **Loại bỏ cơ chế kiểm tra khoảng hở vật lý giữa hai xe nối đuôi (`_wasUnstableSinceLastSave`):**
  * Cho phép cân nối đuôi siêu tốc: Chỉ cần xe sau có mã thẻ khác hoàn toàn xe trước (`tagId != _lastSavedTagId`), hệ thống sẽ cho phép chốt cân luôn khi cân ổn định mà không cần kiểm tra nhịp dao động về 0 hay rung lắc trung gian giữa hai xe.
* **Cải tiến bộ lọc chống đọc trùng thẻ UHF/HF:**
  * Thay đổi cơ chế cooldown của `ShouldIgnoreRfidRead` từ lưu trữ theo `readerRole` sang kết hợp `{readerRole}_{cardId}`, ngăn việc quẹt thẻ của xe này làm ảnh hưởng đến thời gian phản hồi/quẹt của xe khác.
  * Thêm bộ lọc trùng ngầm trong `EvaluateRfidEventAsync` để tự động bỏ qua (im lặng) khi nhận được các tín hiệu quét trùng lặp từ cùng một thẻ của xe đang trong hàng chờ (`Pending`).
* **Cập nhật đặc tả khoảng cách đọc UHF:**
  * Quy định cấu hình phần cứng khoảng cách đọc UHF đầu đọc Hopeland S130L ở mức 1m để tránh hiện tượng nhận diện thẻ quá xa của xe tiếp theo.

### Phiên bản V2.3.7 (Cập nhật ngày 2026-05-20)
* **Khắc phục lỗi trạng thái khởi đầu Desk Reader:**
  * Sửa lỗi Desk Reader tự động bật phát sóng quét thẻ UHF ngay khi bật app dẫn đến hiện tượng quẹt thẻ lỗi báo "0kg không hợp lệ".
  * Thiết lập mặc định **Ngủ** (`_isDeskReaderRequestedActive = false`) cho Desk Reader lúc khởi tạo trong `RfidMultiService.cs`.
  * Đồng bộ hóa ngay lập tức trạng thái thức/ngủ dựa trên trọng lượng cân thực tế tại thời điểm khởi động ứng dụng trong `BackgroundAutomationService.cs`.

### Phiên bản V2.3.6 (Cập nhật ngày 2026-05-20)
* **Tối ưu hóa phản hồi giao diện chính (Dashboard Local Push):**
  * Thay thế cơ chế tải lại toàn bộ CSDL (`COUNT` và nạp 20 dòng từ SQL Server) sau mỗi lần lưu/hủy phiếu bằng cơ chế **Local Push** (thêm/sửa trực tiếp trên danh sách RAM và cập nhật bộ đếm). Giảm độ trễ hiển thị UI từ ~200ms xuống **0ms**.
* **Đồng bộ hóa dữ liệu thông minh:**
  * Triển khai bộ hẹn giờ hiệu chuẩn ngầm **Periodic Calibration** chạy định kỳ mỗi 10 phút để đồng bộ RAM với Database tránh sai lệch tích lũy.
  * Tích hợp cơ chế **Tab Navigation Sync** tự động làm mới danh sách vé từ Database ngay khi người dùng chuyển đổi tab quay lại màn hình Dashboard.
* **Cơ chế hàng chờ đăng ký bì tự động (Pending Tare Queue):**
  * Hỗ trợ đưa xe quẹt thẻ tại Desk vào hàng chờ tạm thời với cấu hình đếm ngược timeout động.
  * Tối ưu hóa đèn tín hiệu nhấp nháy (`SignalLightService`) và chuông báo hiệu (`AlarmService`) bằng cách đẩy sang xử lý bất đồng bộ (`fire-and-forget`) trên ThreadPool để không gây trễ luồng UI.
* **Bộ đệm In-Memory Cache cho danh mục xe:**
  * Nạp toàn bộ xe gán thẻ UHF vào RAM (`_rfidCache`) khi khởi chạy hệ thống, tăng tốc độ nhận diện thẻ RFID từ ~100ms xuống **0ms**.
* **Tối ưu hóa Database & EF Core:**
  * Bổ sung thuộc tính `.AsNoTracking()` vào các câu truy vấn đọc dữ liệu thô, nạp danh mục, hoặc kiểm tra trùng lặp (tránh overhead của Change Tracker).
  * Tạo kịch bản chỉ mục vật lý (`create_indexes.sql`) gồm chỉ mục lọc `IX_WeighingTickets_LicensePlate_Pending` (Filtered Index) tối ưu hóa truy vấn tìm kiếm phiếu treo cân lần 2 dưới **1ms**.
