# CHANGELOG — AutoWeighbridgeSystem

Tất cả các thay đổi quan trọng của dự án **Hệ Thống Điều Hành Trạm Cân Tự Động (AutoWeighbridgeSystem)** được ghi nhận tại đây.

---

## [V2.4.7] - 2027-01-02

### Added
- **Đồng bộ trạm cân 2 chiều `ScaleIn` + `ScaleOut` (`PLAN-342`):**
  - Hỗ trợ bố trí 2 đầu đọc RFID hai bên bàn cân cho xe chạy 2 chiều mà vẫn giữ nguyên luồng cân 1 lần/2 lần đồng nhất, không đảo chiều Trọng lượng Tổng / Bì / Hàng.
  - Thêm cơ chế hoàn tác khóa tạm (`CancelInFlightSaveLock`) ở `DashboardWorkflowService`, `DashboardEventCoordinator` và `BackgroundAutomationService` khi lưu phiếu tự động thất bại để xe có thể quẹt lại ngay trên bàn cân.
- **Unit Tests (`DashboardWorkflowServiceTests.cs`):**
  - Bổ sung kiểm thử chia sẻ cooldown giữa `ScaleIn` và `ScaleOut`, khóa Zero-Crossing sớm trước khi `MarkAsSaved` và gỡ khóa khi lưu thất bại (49/49 tests passed).

### Fixed
- **Chống lưu đúp khi 2 đầu đọc cùng bắt thẻ (`PLAN-342`):**
  - Gộp nhóm cooldown `ScaleIn` và `ScaleOut` thành khóa chung `Weighbridge_{cardId}` trong `ShouldIgnoreRfidRead`.
  - Khóa `_awaitingZeroCrossingCards` ngay thời điểm phát lệnh `SaveNow` / `SaveWithPending` thay vì đợi ghi xong SQL/Camera.
- **Khắc phục điểm mù Watchdog RFID `Always-Ready` (`PLAN-343`):**
  - Cập nhật `HopelandSdkDriver.StartHeartbeat()` chủ động thực hiện `Stop → CheckConnect → GetEPC` mỗi 30 giây khi không có thẻ đọc mới, tự phát hiện đầu đọc treo firmware/rớt nguồn để kích hoạt reconnect.
  - Bọc thao tác đóng kết nối SDK trong `CloseSdkConnectionWithTimeout` (timeout 1500ms) và giải phóng `CancellationTokenSource` sạch sẽ ở `HopelandSdkDriver` và `RfidMultiService`.
- **Gia cố kết nối đầu cân Serial & Watchdog (`PLAN-344`):**
  - Dùng `Interlocked.CompareExchange` trong `ScaleService.HandleDisconnect()` ngăn khởi chạy 2 vòng reconnect song song.
  - Đồng bộ chờ `_closingPortTask` (tối đa 1500ms) trước khi mở lại cổng COM trong `OpenPort()` và `StartReconnectLoop()`, tránh lỗi `Access Denied`.
  - Căn chỉnh chu kỳ quét `HardwareWatchdogService` động theo `Math.Clamp(hardwareWatchdogSeconds / 2, 2, 10)` giây.

---

## [V2.4.0] - 2026-11-30

### Added
- **Chuyển đầu đọc `Desk` sang `Always-Ready` & Đồng bộ Tab Đăng ký xe (`PLAN-341`):** Cho phép quẹt thẻ đăng ký/gán thẻ mọi lúc kể cả khi bàn cân trống, đồng bộ `IsRegistrationAutoMode`, sửa lỗi đè chữ `VehicleRegistrationView.xaml`.
- **Kiến trúc Stateless Weight Gate RFID (`PLAN-339`):** Lọc nhiễu đầu đọc UHF tầm xa tức thời theo tải trọng bàn cân (`>= MinWeightThreshold`), khóa tuần tự Auto-Save (`_autoSaveLock`), ánh xạ đầy đủ `VehicleId`.
- **Tích hợp Hikvision Native C++ SDK (`PLAN-340`):** Thay thế LibVLC cho Live View độ trễ thấp (<50ms), chạy hàm C++ blocking trên ThreadPool chống đơ UI, vá memory/event leak và khóa nguyên tử sinh `TicketID`.

### Fixed
- Đóng gói thông báo chốt cân 1 dòng và cố định chiều cao header Camera (`PLAN-338`).
- Triệt tiêu deadlock `_isScaleOccupied` và bổ sung nút **LÀM MỚI** giải phóng khóa tức thì (`PLAN-337`).

---

## [V2.3.8] - 2026-05-22
- Tối ưu cân nối đuôi (Platoon Weighing) không cần chờ cân về 0 giữa 2 xe khác mã thẻ.
- Chuẩn hóa khoảng cách đọc đầu đọc UHF Hopeland S130L ở mức 1m.

## [V2.3.7] - 2026-05-20
- Khắc phục trạng thái khởi đầu Desk Reader và đồng bộ trạng thái theo trọng lượng thực tế khi khởi động.

## [V2.3.6] - 2026-05-20
- Triển khai Local Push UI (0ms latency), Periodic Calibration Timer (10 phút), RAM Cache `O(1)` cho thẻ RFID và chỉ mục lọc `IX_WeighingTickets_OpenTicketLookup`.
