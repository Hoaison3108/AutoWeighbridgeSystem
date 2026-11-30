# GÓI TÍCH HỢP ĐỘC LẬP: ĐẦU ĐỌC RFID IDTECK IP10 & BO ĐIỀU KHIỂN iCON100 (RS-232)

> **Tài liệu hướng dẫn dành cho Lập trình viên / AI Agent tiếp nhận dự án mới.**  
> *Mục đích:* Cung cấp toàn bộ tài nguyên (thư viện, script, cấu hình mẫu, tài liệu manual, mã nguồn C#) để tích hợp thành công tính năng quẹt thẻ xe vào/ra qua bo điều khiển **IDTECK Star iCON100** mà không cần nghiên cứu lại từ đầu.

---

## 1. CẤU TRÚC THƯ MỤC CỦA BỘ KIT

Thư mục này được tổ chức độc lập và tự đóng gói:
```text
iCON100_Integration_Kit/
├── Libs/                                    # Thư viện lõi ActiveX & .NET Interop
│   ├── StarInterface.ocx                    # File ActiveX OCX gốc do IDTECK phát hành (32-bit)
│   ├── Interop.STARINTERFACELib.dll         # DLL Interop .NET cho COM object
│   └── AxInterop.STARINTERFACELib.dll       # DLL AxInterop .NET cho ActiveX Host control
├── Docs/                                    # Tài liệu và file cấu hình mẫu
│   ├── Manual.pdf                           # Sách hướng dẫn vận hành gốc Star iCON100 User's Manual
│   └── BTMain_Sample.ini                    # File cấu hình INI thực tế từ trạm cân đang chạy
├── Scripts/                                 # Kịch bản tự động hóa môi trường
│   └── register_ocx.bat                     # Script 1-click đăng ký OCX vào Windows (Admin)
├── SourceSample/                            # Mã nguồn C# mẫu chuẩn sạch, sẵn sàng copy
│   ├── Icon100Service.cs                    # Service hoàn chỉnh quản lý kết nối, Polling, bóc tách sự kiện
│   └── Icon100CardEventArgs.cs              # Model dữ liệu chứa ReaderIndex (1/2), CardId, EventTime
└── README.md                                # Tài liệu hướng dẫn bạn đang đọc
```

---

## 2. BẢN CHẤT KIẾN TRÚC PHẦN CỨNG & CƠ CHẾ POLLING

### 2.1. Sơ đồ kết nối phần cứng
```
[ IP10 Số 1 (Vào cân) ] --(D0, D1, +12V, GND)--> [ Cọc Reader #1 ]
                                                      |
                                                [ Bo iCON100 ] --(RS-232: 9600,8,N,1)--> [ PC Cổng COM (VD: COM6) ]
                                                      |
[ IP10 Số 2 (Ra cân)  ] --(D0, D1, +12V, GND)--> [ Cọc Reader #2 ]
```

* **Đầu đọc IP10:** Chuẩn ngõ ra Wiegand 26-bit, cấp nguồn 12V trực tiếp từ bo iCON100.
* **Bo điều khiển iCON100:** Có đúng **2 cổng Reader vật lý** (`Reader #1` và `Reader #2`). Nhận xung Wiegand, tự động nhận biết thẻ quẹt từ cổng nào và gắn nhãn dấu thời gian từ chip đồng hồ RTC.
* **Kết nối PC:** Cáp RS-232 chuẩn chân: TX bo $\rightarrow$ Chân 2 (RX) DB9; RX bo $\rightarrow$ Chân 3 (TX) DB9; GND $\rightarrow$ Chân 5.

---

### 2.2. Cơ chế POLLING (Hỏi - Đáp) — Điểm mấu chốt kỹ thuật!
* **Hiện tượng:** Nếu bạn mở một phần mềm Terminal (như Putty, Hercules) kết nối vào cổng COM của iCON100 rồi quẹt thẻ, **sẽ không có bất kỳ dữ liệu nào trả về màn hình**.
* **Nguyên nhân:** iCON100 là thiết bị **Thụ động (Slave)** trên mạng truyền thông công nghiệp. Để tránh xung đột đường truyền, nó **KHÔNG BAO GIỜ tự ý bắn dữ liệu nếu PC không gửi lệnh hỏi (Polling)**.
* **Giải pháp của SDK IDTECK:** 
  Thư viện `StarInterface.ocx` cung cấp phương thức:
  ```csharp
  axStarInterface.PollingStart(0, 0); // Polling từ Bo 0 đến Bo 0
  ```
  Hàm này sẽ tự động tạo một background thread liên tục bắn lệnh hỏi xuống bo mạch (chu kỳ vài chục ms). Khi đó:
  * **Đèn VÀNG (RX) và XANH (TX) trên bo mạch sẽ nhấp nháy liên tục không ngừng.**
  * Khi có người quẹt thẻ, iCON100 lập tức nhả gói tin sự kiện ra cổng COM, và `StarInterface.ocx` sẽ kích hoạt sự kiện `CardEvent` lên ứng dụng C#.

---

## 3. QUY TRÌNH 4 BƯỚC TÍCH HỢP VÀO DỰ ÁN MỚI (C# / .NET)

### BƯỚC 1: Đăng ký file `StarInterface.ocx` vào hệ điều hành Windows
1. Thư viện `StarInterface.ocx` là thành phần COM 32-bit.
2. Nhấp chuột phải vào file [`Scripts/register_ocx.bat`](file:///D:/CODE/AutoWeighbridgeSystem/iCON100_Integration_Kit/Scripts/register_ocx.bat) $\rightarrow$ Chọn **"Run as administrator"**.
3. Windows sẽ thông báo: `DllRegisterServer in StarInterface.ocx succeeded`.

---

### BƯỚC 2: Cấu hình file dự án mới (`.csproj`)

> ⚠️ **QUY TẮC BẮT BUỘC:** Do `StarInterface.ocx` là thư viện **32-bit (x86)**, tiến trình ứng dụng của bạn **bắt buộc phải chạy ở chế độ 32-bit**.

Mở file `.csproj` của dự án mới và cấu hình:

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net8.0-windows</TargetFramework> <!-- hoặc net6.0, .NET Framework 4.7.2+ -->
    <UseWPF>true</UseWPF> <!-- hoặc <UseWindowsForms>true</UseWindowsForms> -->
    <Nullable>enable</Nullable>
    
    <!-- BẮT BUỘC: Đặt PlatformTarget là x86 hoặc bật Prefer32Bit -->
    <PlatformTarget>x86</PlatformTarget>
  </PropertyGroup>

  <!-- Thêm tham chiếu đến 2 file Interop DLL trong thư mục Libs -->
  <ItemGroup>
    <Reference Include="Interop.STARINTERFACELib">
      <HintPath>..\iCON100_Integration_Kit\Libs\Interop.STARINTERFACELib.dll</HintPath>
      <EmbedInteropTypes>False</EmbedInteropTypes>
    </Reference>
    <Reference Include="AxInterop.STARINTERFACELib">
      <HintPath>..\iCON100_Integration_Kit\Libs\AxInterop.STARINTERFACELib.dll</HintPath>
    </Reference>
  </ItemGroup>

</Project>
```

---

### BƯỚC 3: Sao chép mã nguồn mẫu `SourceSample/` vào dự án
Copy 2 file từ thư mục `SourceSample/` vào project mới:
1. [`Icon100CardEventArgs.cs`](file:///D:/CODE/AutoWeighbridgeSystem/iCON100_Integration_Kit/SourceSample/Icon100CardEventArgs.cs)
2. [`Icon100Service.cs`](file:///D:/CODE/AutoWeighbridgeSystem/iCON100_Integration_Kit/SourceSample/Icon100Service.cs)

Lớp `Icon100Service` đã được viết sẵn cơ chế:
* Tự động khởi tạo `AxStarInterface` trên một **Dedicated STA Thread** (Single-Threaded Apartment) độc lập để không gây xung đột luồng hoặc đơ giao diện UI.
* Bơm tin nhắn Windows (`Application.DoEvents()`) ngầm cho ActiveX.
* Tự động giải phóng tài nguyên (`PollingStop`, `CommPortClose`) an toàn khi thoát ứng dụng.

---

### BƯỚC 4: Gọi Service và Đấu nối nghiệp vụ Trạm Cân

Trong ViewModel hoặc Form chính của bạn:

```csharp
using Idteck.Icon100.Integration;

public class WeighbridgeController
{
    private readonly Icon100Service _iconService = new Icon100Service();

    public void Initialize()
    {
        // 1. Đăng ký sự kiện quẹt thẻ
        _iconService.CardScanned += OnCardScanned;
        _iconService.CommunicationError += (s, err) => Console.WriteLine($"[Lỗi]: {err}");

        // 2. Khởi động kết nối và Polling
        // Cổng COM xem trong file cấu hình (ví dụ COM6), Baudrate mặc định 9600, Board ID mặc định 0
        _iconService.Start(comPort: "COM6", baudRate: 9600, boardAddress: 0);
    }

    private void OnCardScanned(object? sender, Icon100CardEventArgs e)
    {
        // e.CardId: 8 chữ số mã thẻ (VD: "18134809")
        // e.ReaderIndex: 1 (Vào), 2 (Ra), 3 (Bàn)
        // e.EventTimeRaw: Giờ quẹt (VD: "022410")
        
        switch (e.ReaderIndex)
        {
            case 1:
                Console.WriteLine($"[XE VÀO CÂN] Mã thẻ: {e.CardId} tại đầu đọc 1");
                // Kích hoạt luồng Cân Lần 1 (Tạo phiếu mới hoặc Cân 1 lần)
                ProcessScaleIn(e.CardId);
                break;

            case 2:
                Console.WriteLine($"[XE RA CÂN] Mã thẻ: {e.CardId} tại đầu đọc 2");
                // Kích hoạt luồng Cân Lần 2 (Tìm phiếu treo và chốt tải trọng Net)
                ProcessScaleOut(e.CardId);
                break;

            case 3:
                Console.WriteLine($"[ĐẦU ĐỌC BÀN] Đăng ký thẻ xe: {e.CardId}");
                break;
        }
    }

    public void Shutdown()
    {
        _iconService.Stop();
        _iconService.Dispose();
    }
}
```

---

## 4. BẢNG TRA CỨU GIẢI MÃ THAM SỐ CỦA IDTECK SDK

Khi sự kiện `axStarInterface1_CardEvent(sender, e)` phát ra từ `StarInterface.ocx`:

| Thuộc tính SDK | Kiểu dữ liệu | Ý nghĩa | Ví dụ giá trị thực tế |
| :--- | :--- | :--- | :--- |
| **`e.readerIndex`** | `string` | **Kênh đầu đọc** vật lý trên bo | `'1'` (Reader #1), `'2'` (Reader #2), `'3'` (Desk) |
| **`e.iDNumber`** | `string` | **Mã số thẻ RFID** (8 chữ số Wiegand) | `"18134809"`, `"18217504"` |
| **`e.eventTime`** | `string` | Dấu thời gian quẹt (từ chip RTC) | `"022410"` (02:24:10) |
| **`e.eventDate`** | `string` | Ngày quẹt thẻ (từ chip RTC) | `"231028"` (Ngày 28/10/2023) |
| **`e.boardIndex`** | `string` | Địa chỉ bo mạch iCON100 (DIP switch) | `"00"` (Mặc định bo số 0) |
| **`e.eventStatus`** | `string` | Trạng thái truy cập | `"00"` (OK / Granted), `"01"` (Denied) |

---

## 5. HƯỚNG DẪN XỬ LÝ SỰ CỐ (TROUBLESHOOTING)

| Hiện tượng | Nguyên nhân | Cách khắc phục |
| :--- | :--- | :--- |
| **`BadImageFormatException`** | Ứng dụng build ở chế độ `x64` hoặc `AnyCPU` không bật 32-bit. | Vào Project Properties $\rightarrow$ Build $\rightarrow$ Đặt **Platform target là `x86`**. |
| **`Class not registered`** (0x80040154) | Chưa chạy `regsvr32` để đăng ký `StarInterface.ocx`. | Chạy file [`Scripts/register_ocx.bat`](file:///D:/CODE/AutoWeighbridgeSystem/iCON100_Integration_Kit/Scripts/register_ocx.bat) bằng quyền Administrator. |
| **Đèn Vàng/Xanh không nháy** | Cổng COM sai hoặc chưa gọi lệnh `PollingStart()`. | Kiểm tra Device Manager để lấy đúng tên cổng COM của bo iCON100 (thường là `COM6`). Đảm bảo hàm `_starInterface.PollingStart(0, 0)` được gọi sau khi `CommPortOpen`. |
| **ActiveX crash khi khởi tạo** | ActiveX được gọi từ một MTA Background Thread. | Đảm bảo sử dụng lớp `Icon100Service.cs` đi kèm vì nó đã bọc sẵn luồng **STA Thread** chuẩn cho ActiveX. |

