# AutoWeighbridgeSystem (V2.4.7)

Hệ thống điều hành **Trạm Cân Tự Động** cho nhà máy và mỏ khai thác khoáng sản (Công ty Khai thác Khoáng Sản Rạng Đông), xây dựng trên nền tảng **WPF (.NET 8.0, `win-x86`)** kết hợp **SQL Server**, **RFID UHF/HF**, **Camera Hikvision Native SDK** và **Relay Đèn/Chuông**.

---

## Tính Năng Chính

- **Cân tự động 1 lần (One-Pass) & 2 lần (Two-Pass):**
  - Tự động nhận diện xe qua thẻ RFID, kiểm tra độ ổn định đầu cân (Vishay VT220 / Flintec FT111D), chụp ảnh, tính `Gross / Tare / Net` và lưu phiếu cân không cần thao tác tay.
  - Hỗ trợ **bàn cân 2 chiều** với 2 đầu đọc `ScaleIn` (bên phải) và `ScaleOut` (bên trái) dùng chung khóa chống quẹt đúp & khóa Zero-Crossing sớm.
- **Đầu đọc `Desk` Always-Ready:** Quẹt thẻ đăng ký xe mới / cập nhật bì tự động mọi lúc tại bàn điều hành.
- **Tự phục hồi phần cứng 24/7 (Hardware Resilience):**
  - **Đầu cân Serial:** Watchdog giám sát tín hiệu, khóa nguyên tử `HandleDisconnect`, đồng bộ đóng/mở handle COM chống `Access Denied` và tự reconnect theo backoff.
  - **RFID Hopeland S130L:** Health-check định kỳ ngay cả khi đang `Always-Ready`, đóng cổng có timeout bảo vệ và tự reconnect.
  - **Relay Đèn & Chuông độc lập:** Tách riêng `RelayService` cho chuông (`AlarmService`) và đèn tín hiệu (`SignalLightService`), tự phục hồi khi nhiễu xung điện EMI.
- **Camera Hikvision Native C++ SDK:** Live View trực tiếp vào Win32 HWND với độ trễ `< 50ms`, không block UI thread.
- **Đồng bộ & Báo cáo:** Lưu trữ SQL Server (EF Core 8), đồng bộ nền Google Sheets và xuất báo cáo Excel (ClosedXML).

---

## Yêu Cầu Hệ Thống

- **Hệ điều hành:** Windows 10 / 11 (x86/x64)
- **Runtime / SDK:** .NET 8.0 SDK (`win-x86` — **bắt buộc 32-bit** để tương thích `RFIDReaderAPI.dll` và `HCNetSDK.dll`)
- **Cơ sở dữ liệu:** Microsoft SQL Server (Express / Standard)
- **Phần cứng hỗ trợ:**
  - Đầu cân điện tử: `VishayVT220` hoặc `FlintecFT111D` (RS232/USB-COM)
  - Đầu đọc RFID: Hopeland S130L UHF (`HopelandSdk`) hoặc đầu đọc HF 13.56MHz (`SerialHfReader`)
  - Mạch Relay USB (CH340) cho chuông và đèn tín hiệu
  - Camera IP Hikvision

---

## Cấu Trúc Thư Mục Chính

```text
AutoWeighbridgeSystem/
├── AutoWeighbridgeSystem/              # Ứng dụng WPF chính (.NET 8 win-x86)
│   ├── Models/                         # Entities, ReaderRoles, HardwareStatusMonitor
│   ├── Services/                       # Workflow, Coordinator, SaveService, Automation
│   │   ├── Protocols/                  # VishayVT220protocol, FlintecFT111Dprotocol
│   │   ├── RfidDrivers/                # HopelandSdkDriver, SerialHfReaderDriver
│   │   └── HikvisionSdk/               # CHCNetSDK P/Invoke wrapper
│   ├── ViewModels/                     # MVVM Toolkit ViewModels
│   ├── Views/                          # WPF Windows & UserControls
│   └── appsettings.json                # Cấu hình kết nối DB, cân, RFID, camera, relay
├── AutoWeighbridgeSystem.Tests/        # xUnit Unit Tests
├── srs.md                              # Đặc tả hệ thống (SRS) & Nhật ký PLAN
├── CHANGELOG.md                        # Lịch sử thay đổi phiên bản
└── README.md                           # Tài liệu tổng quan dự án
```

---

## Cấu Hình `appsettings.json`

Các thông số quan trọng tại `AutoWeighbridgeSystem/appsettings.json`:

- **`ScaleSettings`**: `Protocol` (`VishayVT220` / `FlintecFT111D`), `ComPort`, `BaudRate`, `MinWeightThreshold` (`200`), `StabilityDelta` (`50`), `BufferSize` (`10`), `RfidCooldownSeconds` (`3`), `HardwareWatchdogSeconds` (`5`), `DefaultToAutoMode`, `DefaultToOnePassMode`.
- **`RfidSettings`**:
  - `DriverType`: `HopelandSdk`
  - `ScaleIn`: Đầu đọc trạm cân phía phải (`ComPort`, `BaudRate`, `ReaderAddress`)
  - `ScaleOut`: Đầu đọc trạm cân phía trái cho chiều ngược lại (đặt `"None"` nếu chỉ dùng 1 đầu đọc)
  - `Desk`: Đầu đọc bàn điều hành (đăng ký xe)
- **`RelaySettings` & `SignalLightSettings`**: Cổng COM riêng cho chuông và đèn tín hiệu.
- **`CameraSettings`**: `IpAddress`, `Port`, `Username`, `Password`, `Channel`.

---

## Build & Kiểm Thử

Do dự án target **`x86`**, luôn chỉ định kiến trúc `x86` khi chạy test trên máy Windows 64-bit:

```powershell
# Build giải pháp
dotnet build AutoWeighbridgeSystem/AutoWeighbridgeSystem.csproj -c Debug

# Chạy toàn bộ Unit Tests (bắt buộc -a x86)
dotnet test AutoWeighbridgeSystem.Tests/AutoWeighbridgeSystem.Tests.csproj -a x86 --verbosity minimal
```

---

## Tài Liệu Tham Khảo

- [Đặc tả hệ thống (srs.md)](./srs.md)
- [Lịch sử phiên bản (CHANGELOG.md)](./CHANGELOG.md)
- [Đặc tả Remote Viewer (REMOTE_VIEWER_SPEC.md)](./REMOTE_VIEWER_SPEC.md)
