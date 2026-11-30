# ĐẶC TẢ KỸ THUẬT: MÀN HÌNH QUAN SÁT TỪ XA (REMOTE VIEWER TAB)

> **Dành cho Lập trình viên / AI Agent tiếp nhận dự án.**  
> **Dự án:** Hệ thống Cân Điện Tử Tự Động (`AutoWeighbridgeSystem`)  
> **Cập nhật:** 02/11/2026  
> **Mục tiêu:** Tích hợp tính năng Màn hình Giám sát Từ xa (Remote Viewer Mode) trên **cùng 1 ứng dụng duy nhất**, cho phép các máy tính tại phòng Giám đốc, Kế toán, Bảo vệ quan sát trạm cân thời gian thực với **độ trễ số cân siêu tốc (< 2ms)**, xem 2 Camera mượt mà 25fps và **bảo mật tuyệt đối** (không thể nhìn thấy các ứng dụng cá nhân như Zalo, Web của nhân viên cân).

---

## 1. TỔNG QUAN KIẾN TRÚC HỆ THỐNG

### 1.1. Nguyên tắc cốt lõi: 1 Ứng dụng duy nhất (Single Unified Application)
Hệ thống **không chia tách thành 2 file .exe riêng biệt**. Toàn bộ hệ thống chỉ biên dịch ra đúng 1 file chạy duy nhất `AutoWeighbridgeSystem.exe`. Vai trò của từng máy tính được phân định qua cấu hình hoặc tài khoản đăng nhập:

```mermaid
flowchart TD
    subgraph Master["1. MÁY TRẠM CÂN CHÍNH (StationRole = Master)"]
        COM["Đầu cân Indicator (RS-232 / COM)"] -->|Đọc số kg liên tục| Engine["Core Weighing Engine"]
        RFID["Đầu đọc thẻ RFID IP10/iCON100"] --> Engine
        Engine --> UI1["Tab Vận Hành (Đầy đủ chức năng Cân, In, Mở Barrier)"]
        Engine --> Server["WeightBroadcasterServer (TCP Port 8888)"]
    end

    subgraph Cameras["2. HỆ THỐNG CAMERA BÀN CÂN (IP Cameras)"]
        Cam1["Camera Trước (192.168.1.101)"]
        Cam2["Camera Sau (192.168.1.102)"]
    end

    subgraph Viewers["3. CÁC MÁY QUAN SÁT TỪ XA (StationRole = Viewer)"]
        Server == "Gói tin số cân (~150 bytes, Độ trễ < 2ms)" ==> Client1["Máy Sếp (Viewer 1)"]
        Server == "Gói tin số cân (~150 bytes, Độ trễ < 2ms)" ==> Client2["Máy Kế Toán (Viewer 2)"]
        Server == "Gói tin số cân (~150 bytes, Độ trễ < 2ms)" ==> Client3["Phòng Bảo Vệ (Viewer 3)"]

        Cam1 -.->|"Kéo luồng phụ Sub-stream (RTSP 640x480)"| Client1
        Cam2 -.->|"Kéo luồng phụ Sub-stream (RTSP 640x480)"| Client1
        Cam1 -.->|"Kéo luồng phụ Sub-stream (RTSP 640x480)"| Client2
        Cam2 -.->|"Kéo luồng phụ Sub-stream (RTSP 640x480)"| Client2
    end
```

### 1.2. Phân tách quyền hạn giữa 2 chế độ

| Thuộc tính / Tính năng | Chế độ Vận Hành (Master Station) | Chế độ Quan Sát (Remote Viewer) |
| :--- | :--- | :--- |
| **Giao diện hiển thị** | Tab Vận Hành (Operational Dashboard) | **Tab Quan Sát (Viewer Dashboard)** — Giao diện giống hệt 100% |
| **Kết nối Cổng COM (Đầu cân)** | **BẮT BUỘC:** Kết nối trực tiếp cáp RS-232 | **TẮT HOÀN TOÀN:** Không mở COM (tránh báo lỗi thiết bị) |
| **Nguồn nhận Số cân** | Đọc chuỗi Hex/ASCII từ cổng COM của đầu cân | Nhận qua mạng LAN từ `WeightBroadcasterServer` ($< 2\text{ ms}$) |
| **Nguồn nhận Video Camera** | Kéo luồng Main-Stream (1080p) chụp ảnh biển số | Kéo trực tiếp luồng **Sub-Stream (640x480)** từ Camera IP |
| **Thao tác nghiệp vụ** | Cân xe, In phiếu, Sửa biển số, Mở Barrier | **KHÓA TOÀN BỘ (Read-only):** Chỉ quan sát, không can thiệp |
| **Bảo mật màn hình cá nhân** | Nhân viên trạm có thể dùng Zalo, Web, Excel | **Máy Viewer CHỈ THẤY thông tin cân**, không thấy màn hình nhân viên |

---

## 2. ĐẶC TẢ GIAO THỨC ĐỒNG BỘ DỮ LIỆU SỐ CÂN (DATA SYNC PROTOCOL)

### 2.1. Lớp truyền dẫn (Transport Layer)
- **Giao thức:** TCP Socket nhị phân truyền chuỗi ký tự UTF-8 kết thúc bằng ký tự ngắt dòng `\n` (Line-delimited JSON).
- **Cổng kết nối mặc định:** `Port 8888` (Cấu hình được trong `appsettings.json`).
- **Mô hình kết nối:** 1 Master Server phục vụ nhiều Viewer Clients đồng thời (1-to-Many Non-blocking Socket).
- **Tần suất đẩy dữ liệu:** Đẩy theo thời gian thực mỗi khi đầu cân có biến động số kg (chu kỳ 50ms – 100ms / khoảng 10 - 20 gói tin/giây).

### 2.2. Cấu trúc Gói tin Dữ liệu (WeightSyncPacket)
Mỗi gói tin được gửi đi dưới dạng JSON một dòng:

```json
{
  "weight": 35240,
  "isStable": true,
  "unit": "kg",
  "scaleStatus": "WeighingIn",
  "plate": "29C-123.45",
  "cardId": "18135880",
  "ticketId": "PK-20261102-0042",
  "customerName": "Công ty TNHH Thép Toàn Cầu",
  "productName": "Thép cuộn D10",
  "grossWeight": 48500,
  "tareWeight": 13260,
  "netWeight": 35240,
  "timestamp": "2026-11-02T18:25:30.125"
}
```

### 2.3. Bảng giải thích chi tiết các trường dữ liệu

| Trường JSON | Kiểu dữ liệu | Ý nghĩa | Ví dụ |
| :--- | :--- | :--- | :--- |
| **`weight`** | `decimal` | **Khối lượng hiện thời** trên bàn cân từ Indicator | `35240` |
| **`isStable`** | `bool` | **Trạng thái ổn định:** `true` (Cân đã đứng yên), `false` (Đang dao động) | `true` |
| **`unit`** | `string` | Đơn vị đo lường | `"kg"` |
| **`scaleStatus`** | `string` | Trạng thái quy trình: `"Idle"`, `"WeighingIn"`, `"WeighingOut"`, `"Complete"` | `"WeighingIn"` |
| **`plate`** | `string` | Biển số xe hiện tại do Camera LPR nhận diện hoặc nhân viên nhập | `"29C-123.45"` |
| **`cardId`** | `string` | Mã thẻ RFID vừa quẹt (từ đầu đọc IP10) | `"18135880"` |
| **`ticketId`** | `string` | Mã số phiếu cân hiện tại đang xử lý | `"PK-20261102-0042"` |
| **`customerName`**| `string` | Tên khách hàng / Đối tác | `"Công ty TNHH Thép Toàn Cầu"` |
| **`productName`** | `string` | Tên hàng hóa | `"Thép cuộn D10"` |
| **`grossWeight`**  | `decimal` | Khối lượng Tổng (Gross) | `48500` |
| **`tareWeight`**   | `decimal` | Tự trọng xe (Tare) | `13260` |
| **`netWeight`**    | `decimal` | Khối lượng Hàng thực tế (Net) | `35240` |
| **`timestamp`**    | `string`  | Dấu thời gian chính xác mili-giây tại máy trạm | `"2026-11-02T18:25:30.125"` |

---

## 3. ĐẶC TẢ LUỒNG HÌNH ẢNH CAMERA TRỰC TIẾP (DUAL SUB-STREAM RTSP)

### 3.1. Tại sao dùng Sub-stream thay vì Main-stream?
- **Main-stream (Luồng chính):** Độ phân giải Full HD 1080p (1920x1080) $\rightarrow$ Dành riêng cho máy trạm cân để chụp ảnh biển số xe siêu nét lưu trữ vào CSDL phiếu cân.
- **Sub-stream (Luồng phụ):** Độ phân giải VGA (640x480) hoặc D1 (704x576), nén H.264 với bitrate chỉ **~512 Kbps** $\rightarrow$ Dành cho các máy Viewer từ xa hiển thị trực tiếp lên giao diện.
- **Ưu điểm:**
  + Tốc độ chuẩn **25 khung hình/giây** mượt mà như xem truyền hình.
  + Độ trễ mạng cực thấp ($< 100\text{ ms}$).
  + Máy trạm cân **hoàn toàn không tốn CPU** để chuyển tiếp hình ảnh.
  + Camera IP chịu tải cùng lúc 6 - 12 luồng Sub-stream mà không hề bị nóng hay giật hình.

### 3.2. Cấu trúc URL RTSP chuẩn của Camera

| Dòng Camera | Cấu trúc URL Luồng Phụ (Sub-Stream) | Ví dụ thực tế |
| :--- | :--- | :--- |
| **Hikvision** | `rtsp://<user>:<pass>@<IP>:554/Streaming/Channels/102` | `rtsp://admin:Abc12345@192.168.1.101:554/Streaming/Channels/102` |
| **Dahua / KBVision** | `rtsp://<user>:<pass>@<IP>:554/cam/realmonitor?channel=1&subtype=1` | `rtsp://admin:Abc12345@192.168.1.101:554/cam/realmonitor?channel=1&subtype=1` |
| **Chuẩn Onvif** | Tra cứu qua Onvif Device Manager profile "SubStream" | `rtsp://192.168.1.101:554/live/sub` |

---

## 4. MÃ NGUỒN C# MẪU HOÀN CHỈNH SẴN SÀNG TRIỂN KHAI

### 4.1. Model Dữ liệu (`WeightSyncPacket.cs`)

```csharp
using System;
using System.Text.Json.Serialization;

namespace AutoWeighbridgeSystem.Models
{
    public class WeightSyncPacket
    {
        [JsonPropertyName("weight")]
        public decimal Weight { get; set; }

        [JsonPropertyName("isStable")]
        public bool IsStable { get; set; }

        [JsonPropertyName("unit")]
        public string Unit { get; set; } = "kg";

        [JsonPropertyName("scaleStatus")]
        public string ScaleStatus { get; set; } = "Idle";

        [JsonPropertyName("plate")]
        public string Plate { get; set; } = string.Empty;

        [JsonPropertyName("cardId")]
        public string CardId { get; set; } = string.Empty;

        [JsonPropertyName("ticketId")]
        public string TicketId { get; set; } = string.Empty;

        [JsonPropertyName("customerName")]
        public string CustomerName { get; set; } = string.Empty;

        [JsonPropertyName("productName")]
        public string ProductName { get; set; } = string.Empty;

        [JsonPropertyName("grossWeight")]
        public decimal GrossWeight { get; set; }

        [JsonPropertyName("tareWeight")]
        public decimal TareWeight { get; set; }

        [JsonPropertyName("netWeight")]
        public decimal NetWeight { get; set; }

        [JsonPropertyName("timestamp")]
        public DateTime Timestamp { get; set; } = DateTime.Now;
    }
}
```

---

### 4.2. Dịch vụ Phát dữ liệu tại Máy Trạm Cân (`WeightBroadcasterServer.cs`)

Chạy ngầm tại máy trạm cân chính, tự động chấp nhận kết nối từ các máy Viewer và phát số cân theo thời gian thực:

```csharp
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutoWeighbridgeSystem.Models;

namespace AutoWeighbridgeSystem.Services
{
    public class WeightBroadcasterServer : IDisposable
    {
        private TcpListener? _listener;
        private readonly ConcurrentDictionary<string, StreamWriter> _clients = new();
        private CancellationTokenSource? _cts;
        private bool _isRunning;

        public int Port { get; set; } = 8888;
        public int ConnectedClientsCount => _clients.Count;

        public void Start(int port = 8888)
        {
            if (_isRunning) return;
            Port = port;
            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Any, Port);
            _listener.Start(10);
            _isRunning = true;

            Task.Run(() => AcceptClientsLoop(_cts.Token));
        }

        private async Task AcceptClientsLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested && _isRunning)
            {
                try
                {
                    if (_listener == null) break;
                    var client = await _listener.AcceptTcpClientAsync(token);
                    _ = HandleClientAsync(client, token);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Broadcaster Error]: {ex.Message}");
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken token)
        {
            string clientId = client.Client.RemoteEndPoint?.ToString() ?? Guid.NewGuid().ToString();
            client.NoDelay = true; // Vô hiệu hóa Nagle Algorithm để đạt độ trễ nhỏ nhất (< 1ms)

            try
            {
                using var stream = client.GetStream();
                using var writer = new StreamWriter(stream, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };

                _clients.TryAdd(clientId, writer);
                Console.WriteLine($"[Broadcaster] Máy Viewer kết nối: {clientId}. Tổng số: {_clients.Count}");

                // Duy trì kết nối cho đến khi Client ngắt
                var buffer = new byte[16];
                while (!token.IsCancellationRequested && client.Connected)
                {
                    int read = await stream.ReadAsync(buffer, 0, buffer.Length, token);
                    if (read == 0) break; // Client ngắt kết nối
                }
            }
            catch {}
            finally
            {
                _clients.TryRemove(clientId, out _);
                client.Close();
                Console.WriteLine($"[Broadcaster] Máy Viewer đã ngắt: {clientId}. Còn lại: {_clients.Count}");
            }
        }

        /// <summary>
        /// Bắn gói tin số cân tức thời tới toàn bộ máy Viewer đang kết nối.
        /// </summary>
        public void Broadcast(WeightSyncPacket packet)
        {
            if (!_isRunning || _clients.IsEmpty) return;

            string jsonLine = JsonSerializer.Serialize(packet) + "\n";

            foreach (var kvp in _clients)
            {
                var writer = kvp.Value;
                Task.Run(async () =>
                {
                    try
                    {
                        await writer.WriteLineAsync(jsonLine);
                    }
                    catch
                    {
                        // Lỗi kết nối sẽ được HandleClientAsync tự dọn dẹp
                    }
                });
            }
        }

        public void Stop()
        {
            _isRunning = false;
            _cts?.Cancel();
            _listener?.Stop();

            foreach (var kvp in _clients)
            {
                try { kvp.Value.Dispose(); } catch {}
            }
            _clients.Clear();
        }

        public void Dispose() => Stop();
    }
}
```

---

### 4.3. Dịch vụ Nhận dữ liệu tại Máy Giám Sát (`WeightReceiverClient.cs`)

Chạy ngầm tại Tab Viewer trên máy sếp, tự động kết nối và **tự động phục hồi kết nối (Auto-Reconnect)** khi mạng LAN bị chập chờn:

```csharp
using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutoWeighbridgeSystem.Models;

namespace AutoWeighbridgeSystem.Services
{
    public class WeightReceiverClient : IDisposable
    {
        private TcpClient? _client;
        private CancellationTokenSource? _cts;
        private bool _isRunning;

        public event EventHandler<WeightSyncPacket>? WeightDataReceived;
        public event EventHandler<bool>? ConnectionStatusChanged;

        public string HostIp { get; set; } = "192.168.1.50";
        public int Port { get; set; } = 8888;
        public bool IsConnected => _client?.Connected ?? false;

        public void Start(string hostIp, int port = 8888)
        {
            if (_isRunning) return;
            HostIp = hostIp;
            Port = port;
            _isRunning = true;
            _cts = new CancellationTokenSource();

            Task.Run(() => ConnectionWorkerLoop(_cts.Token));
        }

        private async Task ConnectionWorkerLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested && _isRunning)
            {
                try
                {
                    ConnectionStatusChanged?.Invoke(this, false);
                    _client = new TcpClient { NoDelay = true };

                    Console.WriteLine($"[Receiver] Đang kết nối tới trạm cân: {HostIp}:{Port}...");
                    await _client.ConnectAsync(HostIp, Port, token);

                    ConnectionStatusChanged?.Invoke(this, true);
                    Console.WriteLine("[Receiver] Kết nối thành công!");

                    using var stream = _client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.UTF8);

                    while (!token.IsCancellationRequested && _client.Connected)
                    {
                        string? line = await reader.ReadLineAsync(token);
                        if (line == null) break; // Server đóng kết nối

                        if (!string.IsNullOrWhiteSpace(line))
                        {
                            try
                            {
                                var packet = JsonSerializer.Deserialize<WeightSyncPacket>(line);
                                if (packet != null)
                                {
                                    WeightDataReceived?.Invoke(this, packet);
                                }
                            }
                            catch (JsonException) { }
                        }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Receiver Mất kết nối]: {ex.Message}. Thử lại sau 2 giây...");
                }
                finally
                {
                    _client?.Close();
                    _client = null;
                    ConnectionStatusChanged?.Invoke(this, false);
                }

                // Chờ 2 giây trước khi tự động kết nối lại
                if (_isRunning && !token.IsCancellationRequested)
                {
                    await Task.Delay(2000, token);
                }
            }
        }

        public void Stop()
        {
            _isRunning = false;
            _cts?.Cancel();
            _client?.Close();
            ConnectionStatusChanged?.Invoke(this, false);
        }

        public void Dispose() => Stop();
    }
}
```

---

### 4.4. ViewModel Mẫu cho Tab Viewer (`RemoteViewerViewModel.cs`)

```csharp
using System;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using AutoWeighbridgeSystem.Models;
using AutoWeighbridgeSystem.Services;

namespace AutoWeighbridgeSystem.ViewModels
{
    public partial class RemoteViewerViewModel : ObservableObject, IDisposable
    {
        private readonly WeightReceiverClient _receiver = new();

        [ObservableProperty]
        private decimal _currentWeight = 0;

        [ObservableProperty]
        private bool _isStable = false;

        [ObservableProperty]
        private string _scaleStatus = "Sẵn sàng";

        [ObservableProperty]
        private string _licensePlate = "---";

        [ObservableProperty]
        private string _rfidCard = "---";

        [ObservableProperty]
        private string _ticketId = "---";

        [ObservableProperty]
        private string _customerName = "---";

        [ObservableProperty]
        private string _productName = "---";

        [ObservableProperty]
        private bool _isConnectedToStation = false;

        [ObservableProperty]
        private string _stationIp = "192.168.1.50";

        // Đường dẫn RTSP cho 2 khung hình camera trên máy Viewer
        [ObservableProperty]
        private string _frontCameraRtsp = "rtsp://admin:pass@192.168.1.101:554/Streaming/Channels/102";

        [ObservableProperty]
        private string _rearCameraRtsp = "rtsp://admin:pass@192.168.1.102:554/Streaming/Channels/102";

        public RemoteViewerViewModel()
        {
            _receiver.WeightDataReceived += OnWeightDataReceived;
            _receiver.ConnectionStatusChanged += (s, connected) =>
            {
                Application.Current.Dispatcher.Invoke(() => IsConnectedToStation = connected);
            };
        }

        public void Initialize(string masterStationIp)
        {
            StationIp = masterStationIp;
            _receiver.Start(StationIp, 8888);
        }

        private void OnWeightDataReceived(object? sender, WeightSyncPacket packet)
        {
            // Cập nhật giao diện WPF an toàn qua Dispatcher
            Application.Current.Dispatcher.Invoke(() =>
            {
                CurrentWeight = packet.Weight;
                IsStable = packet.IsStable;
                LicensePlate = string.IsNullOrEmpty(packet.Plate) ? "---" : packet.Plate;
                RfidCard = string.IsNullOrEmpty(packet.CardId) ? "---" : packet.CardId;
                TicketId = string.IsNullOrEmpty(packet.TicketId) ? "---" : packet.TicketId;
                CustomerName = string.IsNullOrEmpty(packet.CustomerName) ? "---" : packet.CustomerName;
                ProductName = string.IsNullOrEmpty(packet.ProductName) ? "---" : packet.ProductName;
                ScaleStatus = packet.ScaleStatus;
            });
        }

        public void Dispose()
        {
            _receiver.Stop();
            _receiver.Dispose();
        }
    }
}
```

---

### 4.5. Mẫu Giao Diện WPF XAML (`RemoteViewerTab.xaml`)

Giao diện bố cục chuẩn giống Tab Vận Hành, số cân hiển thị dạng LED lớn, 2 khung hình camera sắc nét và trạng thái kết nối trực quan:

```xml
<UserControl x:Class="AutoWeighbridgeSystem.Views.RemoteViewerTab"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:d="http://schemas.microsoft.com/expression/blend/2008"
             xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
             mc:Ignorable="d" d:DesignHeight="720" d:DesignWidth="1280">

    <Grid Background="#1E1E2E">
        <Grid.RowDefinitions>
            <!-- Thanh trạng thái kết nối -->
            <RowDefinition Height="45"/>
            <!-- Vùng hiển thị chính -->
            <RowDefinition Height="*"/>
        </Grid.RowDefinitions>

        <!-- TOP BAR: Trạng thái kết nối trạm cân -->
        <Border Grid.Row="0" Background="#282A36" Padding="15,0" BorderBrush="#44475A" BorderThickness="0,0,0,1">
            <DockPanel LastChildFill="False">
                <StackPanel Orientation="Horizontal" VerticalAlignment="Center">
                    <Ellipse Width="12" Height="12" 
                             Fill="{Binding IsConnectedToStation, Converter={StaticResource BoolToColorConverter}}" 
                             Margin="0,0,8,0"/>
                    <TextBlock Text="TRẠM CÂN CHÍNH: " Foreground="#8BE9FD" FontWeight="Bold"/>
                    <TextBlock Text="{Binding StationIp}" Foreground="#F8F8F2" FontWeight="SemiBold"/>
                    <TextBlock Text=" | TÌNH TRẠNG: " Foreground="#6272A4" Margin="15,0,0,0"/>
                    <TextBlock Text="{Binding IsConnectedToStation, Converter={StaticResource BoolToStatusTextConverter}}" 
                               Foreground="{Binding IsConnectedToStation, Converter={StaticResource BoolToColorConverter}}" 
                               FontWeight="Bold"/>
                </StackPanel>
            </DockPanel>
        </Border>

        <!-- MAIN CONTENT: Phân đôi màn hình giống Tab Vận Hành -->
        <Grid Grid.Row="1" Margin="15">
            <Grid.ColumnDefinitions>
                <!-- Cột trái: 2 Camera (Trước & Sau) -->
                <ColumnDefinition Width="3*"/>
                <!-- Cột phải: Màn hình Số Cân & Thông tin xe -->
                <ColumnDefinition Width="2*"/>
            </Grid.ColumnDefinitions>

            <!-- CỘT TRÁI: 2 KHUNG HÌNH CAMERA SUB-STREAM -->
            <Grid Grid.Column="0" Margin="0,0,15,0">
                <Grid.RowDefinitions>
                    <RowDefinition Height="*"/>
                    <RowDefinition Height="*"/>
                </Grid.RowDefinitions>

                <!-- Camera Trước -->
                <Border Grid.Row="0" Background="#000" CornerRadius="8" Margin="0,0,0,8" BorderBrush="#6272A4" BorderThickness="1">
                    <Grid>
                        <!-- Điều khiển Video (LibVLCSharp hoặc Image Bitmap RTSP) -->
                        <ContentControl Content="{Binding FrontCameraView}"/>
                        <TextBlock Text="CAMERA TRƯỚC BÀN CÂN" Foreground="#50FA7B" Background="#80000000" Padding="8,4" 
                                   HorizontalAlignment="Left" VerticalAlignment="Top" Margin="8" FontWeight="Bold"/>
                    </Grid>
                </Border>

                <!-- Camera Sau -->
                <Border Grid.Row="1" Background="#000" CornerRadius="8" Margin="0,8,0,0" BorderBrush="#6272A4" BorderThickness="1">
                    <Grid>
                        <ContentControl Content="{Binding RearCameraView}"/>
                        <TextBlock Text="CAMERA SAU BÀN CÂN" Foreground="#50FA7B" Background="#80000000" Padding="8,4" 
                                   HorizontalAlignment="Left" VerticalAlignment="Top" Margin="8" FontWeight="Bold"/>
                    </Grid>
                </Border>
            </Grid>

            <!-- CỘT PHẢI: MÀN HÌNH SỐ CÂN LED & THÔNG TIN XE -->
            <Grid Grid.Column="1">
                <Grid.RowDefinitions>
                    <!-- Màn hình LED Số Cân To -->
                    <RowDefinition Height="200"/>
                    <!-- Bảng thông tin xe & phiếu cân -->
                    <RowDefinition Height="*"/>
                </Grid.RowDefinitions>

                <!-- MÀN HÌNH LED SỐ CÂN TỨC THỜI -->
                <Border Grid.Row="0" Background="#111" CornerRadius="8" Padding="15" BorderBrush="#BD93F9" BorderThickness="2">
                    <Grid>
                        <TextBlock Text="KHỐI LƯỢNG (KG)" Foreground="#6272A4" FontSize="14" FontWeight="Bold" 
                                   HorizontalAlignment="Left" VerticalAlignment="Top"/>

                        <!-- Đèn báo trạng thái Ổn định -->
                        <Border HorizontalAlignment="Right" VerticalAlignment="Top" CornerRadius="4" Padding="8,3"
                                Background="{Binding IsStable, Converter={StaticResource StableToBackgroundConverter}}">
                            <TextBlock Text="{Binding IsStable, Converter={StaticResource StableToTextConverter}}" 
                                       Foreground="#FFF" FontWeight="Bold" FontSize="12"/>
                        </Border>

                        <!-- SỐ CÂN TO VECTOR (Cực nét, không bị vỡ như chụp ảnh) -->
                        <TextBlock Text="{Binding CurrentWeight, StringFormat='{}{0:N0}'}" 
                                   Foreground="#50FA7B" FontSize="76" FontWeight="ExtraBold" 
                                   HorizontalAlignment="Center" VerticalAlignment="Center" 
                                   FontFamily="Consolas"/>
                    </Grid>
                </Border>

                <!-- BẢNG THÔNG TIN PHIẾU CÂN HIỆN THỜI (READ-ONLY) -->
                <Border Grid.Row="1" Background="#282A36" CornerRadius="8" Margin="0,15,0,0" Padding="15">
                    <StackPanel>
                        <TextBlock Text="THÔNG TIN XE TRÊN BÀN CÂN" Foreground="#FF79C6" FontSize="16" FontWeight="Bold" Margin="0,0,0,15"/>

                        <Grid Margin="0,0,0,10">
                            <TextBlock Text="Biển số xe:" Foreground="#F8F8F2" FontSize="14"/>
                            <TextBlock Text="{Binding LicensePlate}" Foreground="#F1FA8C" FontSize="20" FontWeight="Bold" HorizontalAlignment="Right"/>
                        </Grid>

                        <Grid Margin="0,0,0,10">
                            <TextBlock Text="Thẻ RFID:" Foreground="#F8F8F2" FontSize="14"/>
                            <TextBlock Text="{Binding RfidCard}" Foreground="#8BE9FD" FontSize="16" FontWeight="SemiBold" HorizontalAlignment="Right"/>
                        </Grid>

                        <Grid Margin="0,0,0,10">
                            <TextBlock Text="Số phiếu:" Foreground="#F8F8F2" FontSize="14"/>
                            <TextBlock Text="{Binding TicketId}" Foreground="#F8F8F2" FontSize="14" FontWeight="SemiBold" HorizontalAlignment="Right"/>
                        </Grid>

                        <Grid Margin="0,0,0,10">
                            <TextBlock Text="Khách hàng:" Foreground="#F8F8F2" FontSize="14"/>
                            <TextBlock Text="{Binding CustomerName}" Foreground="#F8F8F2" FontSize="14" HorizontalAlignment="Right"/>
                        </Grid>

                        <Grid Margin="0,0,0,10">
                            <TextBlock Text="Loại hàng:" Foreground="#F8F8F2" FontSize="14"/>
                            <TextBlock Text="{Binding ProductName}" Foreground="#F8F8F2" FontSize="14" HorizontalAlignment="Right"/>
                        </Grid>

                        <!-- Ghi chú bảo mật -->
                        <Border Background="#383A59" CornerRadius="6" Padding="10" Margin="0,20,0,0">
                            <TextBlock Text="🔒 CHẾ ĐỘ GIÁM SÁT TỪ XA (READ-ONLY): Toàn bộ thao tác cân và in phiếu chỉ được thực hiện tại Trạm cân chính." 
                                       Foreground="#BD93F9" FontSize="11" TextWrapping="Wrap"/>
                        </Border>
                    </StackPanel>
                </Border>
            </Grid>
        </Grid>
    </Grid>
</UserControl>
```

---

## 5. QUY TRÌNH 4 BƯỚC TÍCH HỢP CHO DỰ ÁN MỚI

Khi bắt tay vào triển khai tính năng này trên mã nguồn:

1. **Bước 1 (Cấu hình `appsettings.json`):**
   ```json
   {
     "StationSettings": {
       "Role": "Master",          // Hoặc "Viewer"
       "BroadcastPort": 8888,     // Port mở tại máy Master
       "MasterStationIp": "192.168.1.50" // IP của máy Master (khi chạy ở máy Viewer)
     }
   }
   ```
2. **Bước 2 (Khởi động Server tại Máy Master):**
   Trong vòng lặp đọc số cân từ Indicator của lớp `ScaleDriver` hoặc `DashboardWorkflowService`:
   ```csharp
   // Mỗi khi đọc được số cân mới từ Indicator:
   _broadcasterServer.Broadcast(new WeightSyncPacket {
       Weight = currentWeight,
       IsStable = isStable,
       Plate = currentPlate,
       ScaleStatus = "Weighing"
   });
   ```
3. **Bước 3 (Khởi động Client tại Tab Viewer):**
   Trong `App.xaml.cs` hoặc Form nạp chính: Nếu `Role == "Viewer"` $\rightarrow$ Tắt các Service mở cổng COM (Indicator, RFID IP10, Relay) và kích hoạt `RemoteViewerViewModel.Initialize(masterIp)`.
4. **Bước 4 (Cấu hình Tường lửa Windows - Windows Firewall):**
   Tại máy Trạm cân Master, mở cổng TCP 8888 để các máy khác trong mạng LAN có thể kết nối:
   ```powershell
   netsh advfirewall firewall add rule name="Weighbridge_Data_Sync_8888" dir=in action=allow protocol=TCP localport=8888
   ```

---

## 6. BẢNG CHECKLIST KIỂM THỬ HOÀN THIỆN

- [ ] **Kiểm tra độ trễ:** Số cân trên máy Viewer nhảy đồng thời cùng lúc với máy Master (độ lệch $< 2\text{ ms}$).
- [ ] **Kiểm tra tự phục hồi (Auto-Reconnect):** Rút dây mạng máy Viewer rồi cắm lại $\rightarrow$ Máy Viewer tự động kết nối lại sau 2 giây mà không cần khởi động lại app.
- [ ] **Kiểm tra nhiều Viewer:** Cho 3 máy tính (hoặc 3 tab Viewer) cùng kết nối vào Master $\rightarrow$ Master vẫn chạy mượt mà, CPU tăng $< 0.5\%$.
- [ ] **Kiểm tra Camera Sub-Stream:** Cả 2 camera hiển thị mượt 25fps trên máy Viewer mà không bị đen hình.
- [ ] **Bảo mật tuyệt đối:** Nhân viên trạm cân mở Zalo, lướt Web $\rightarrow$ Máy sếp chỉ thấy duy nhất giao diện bảng cân và camera, không lộ thông tin cá nhân.

