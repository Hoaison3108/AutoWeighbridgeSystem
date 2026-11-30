# ĐẶC TẢ THUẬT TOÁN BẢN QUYỀN HIỆN ĐẠI (MODERN LICENSING SPECIFICATION - ECDSA P-256)

**Hệ thống Trạm Cân Tự Động KSRD**  
**Phiên bản Thuật toán:** v3.0 (Đồng bộ hóa 100% giữa AutoWeighbridgeSystem, AutoWeighbridgeSystemv2 & Tool Phát Hành Khóa)  
**Cập nhật:** 2026

Tài liệu này cung cấp đặc tả kỹ thuật chi tiết, chuẩn cấu trúc dữ liệu và cơ chế bảo mật của hệ thống bản quyền số thế hệ mới, giải quyết triệt để 4 lỗ hổng nghiêm trọng của kiến trúc cũ (Lộ khóa đối xứng AES-256, Replay Attack, Tua lùi đồng hồ, và Hardware ID chập chờn qua WMI).

---

## 1. NGUYÊN TẮC BẢO MẬT & KIẾN TRÚC TỔNG THỂ

Hệ thống chuyển đổi từ mã hóa đối xứng (Symmetric Encryption) sang **Chữ ký số bất đối xứng (Asymmetric Digital Signature)**:
1. **Khóa bí mật tạo giấy phép (`private_key.pem`):** Được bảo mật tuyệt đối, CHỈ lưu tại máy trạm của Nhà phát triển trong công cụ `LicenseGeneratorAutoWeighBridge`. Ứng dụng trạm cân chạy ở máy khách hàng TUYỆT ĐỐI KHÔNG chứa Private Key.
2. **Khóa công khai xác thực (`LicensePublicKeyBase64`):** Được nhúng trực tiếp vào mã nguồn C# của Client App, chỉ có chức năng giải mã và xác thực tính toàn vẹn chữ ký (Read-only verification).
3. **Cơ chế Niêm phong phần cứng DPAPI LocalMachine (`license.seal`):** Lưu trữ tại thư mục hệ thống `%ProgramData%\KSRD_AutoWeighbridge\license.seal`, mã hóa bằng Windows DPAPI cấp máy chủ với Entropy riêng, ngăn chặn việc can thiệp bằng tay, giữ nguyên mốc dùng thử 7 ngày và lịch sử kích hoạt kể cả khi cài lại ứng dụng hoặc xóa database.
4. **Chống tấn công Replay 3 lớp (Anti-Replay Attack):** Kiểm tra `UsedLicenseIds`, `UsedTokenSha256s` và mốc `LatestIssuedAtUtc`. Không thể tái kích hoạt lại key cũ đã bị hủy hoặc hạ cấp key.
5. **Chống tua lùi đồng hồ Windows (Clock Rollback Detection):** Kiểm tra `HighWaterMarkUtc` trong DPAPI seal cùng với mốc thời gian phiếu cân thực tế gần nhất trong Database. Nếu phát hiện đồng hồ bị chỉnh lùi quá 15 phút, hệ thống tự động khóa an toàn.
6. **Tự động cấp phép dùng thử 7 ngày (7-Day Automatic Trial):** Khi khởi chạy lần đầu tiên trên máy tính mới, hệ thống tự động cấp quyền dùng thử 7 ngày đầy đủ tính năng mà không cần phải can thiệp thủ công.

---

## 2. CẤU TRÚC TOKEN BẢN QUYỀN (`KSRD2.<Payload>.<Signature>`)

Mã kích hoạt bản quyền tuân theo cấu trúc Compact Token 3 phần:
```
KSRD2.<Base64Url(PayloadJson)>.<Base64Url(EcdsaP256Signature)>
```

### 2.1. Cấu trúc Payload (`LicensePayloadV2`)
```json
{
  "FormatVersion": 2,
  "ProductCode": "KSRD_WEIGH_LTS_V2",
  "LicenseId": "4C68B25A4B294FA49F600DF0C725BD3E",
  "IssuedAtUtc": "2026-11-13T08:00:00Z",
  "ExpiresAtUtc": "2027-11-13T08:00:00Z",
  "IsPerpetual": false,
  "MachineId": "KSRD-684C-AFB5-66A4-6888",
  "CustomerName": "CÔNG TY CỔ PHẦN KHOÁNG SẢN RẠNG ĐÔNG",
  "StationCode": "KSRD-LTS-01",
  "Tier": "EnterprisePro",
  "Notes": "Gói 1 năm kích hoạt đồng bộ trạm cân"
}
```

### 2.2. Chữ ký số ECDSA NIST P-256 (`Signature`)
- **Đường cong Elliptic:** `nistP256` (secp256r1).
- **Thuật toán băm:** `SHA-256`.
- **Định dạng chữ ký:** IEEE P1363 Fixed Field Concatenation (r || s, đúng 64 bytes) mã hóa Base64Url.
- **Khóa công khai Public Key SPKI Base64:**
  ```
  MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEosPj8WL6VTucoFIX17J9wvQblrsoeH9HwXlKWnUiXZm6A8Gp4mfMN4z0M5YUBudPNQR/SpVIbp4uyRT/8SUvlw==
  ```

---

## 3. SINH MÃ MÁY LIÊN KẾT PHẦN CỨNG (HARDWARE ID - HWID)

Không sử dụng WMI query (chậm chạp và dễ bị trả về chuỗi rác như "Default string"), thuật toán mới đọc trực tiếp từ Windows Registry 64-bit:
```csharp
string raw = $"KSRD_V2|{machineGuid}|{baseBoard}|{Environment.MachineName}|{Environment.ProcessorCount}";
byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
string hex = Convert.ToHexString(hash)[..16];
return $"KSRD-{hex[..4]}-{hex[4..8]}-{hex[8..12]}-{hex[12..16]}";
```
- Định dạng chuẩn: `KSRD-XXXX-XXXX-XXXX-XXXX`
- Tính chất: Bất biến tuyệt đối theo máy tính, đồng bộ hoàn toàn giữa v1, v2 và bộ sinh key.

---

## 4. SƠ ĐỒ LUỒNG XÁC THỰC BẢN QUYỀN

```mermaid
graph TD
    A[Khởi động ứng dụng] --> B[Nạp DpapiSealStorage từ %ProgramData%]
    B --> C{Kiểm tra đồng hồ hệ thống vs HighWaterMarkUtc}
    C -- Bị lùi > 15 phút --> D[Khóa an toàn: ClockTampered]
    C -- Giờ hợp lệ --> E{Có ActiveToken trong Seal hoặc license.lic?}
    E -- Có Token --> F[Xác thực Chữ ký số ECDSA P-256 với Public Key]
    F -- Chữ ký sai / Bị sửa đổi --> G[Trạng thái: InvalidSignature]
    F -- Hợp lệ --> H{Kiểm tra MachineId}
    H -- Không khớp --> I[Trạng thái: MachineMismatch]
    H -- Khớp --> J{Kiểm tra hạn sử dụng}
    J -- Đã quá hạn --> K[Trạng thái: Expired]
    J -- Còn hạn / Vĩnh viễn --> L[Trạng thái: Valid - Đã kích hoạt chính thức]
    E -- Không có Token --> M{Kiểm tra thời hạn dùng thử 7 ngày}
    M -- Lần đầu khởi chạy --> N[Tự động kích hoạt 7 ngày dùng thử]
    N --> O[Trạng thái: TrialActive - Mở khóa vận hành]
    M -- Còn trong 7 ngày --> O
    M -- Đã quá 7 ngày --> P[Trạng thái: TrialExpired - Khóa vận hành, yêu cầu bản quyền]
```

---

## 5. CÔNG CỤ PHÁT HÀNH BẢN QUYỀN ĐỒNG BỘ

Quản trị viên phát hành giấy phép thông qua công cụ độc lập:
- Đường dẫn: `D:\CODE\LicenseGeneratorAutoWeighBridge\publish\Tao_Key_Ban_Quyen_KSRD.exe`
- File khởi chạy 1-click: `Chay_Tool_Cap_Ban_Quyen.bat`
- Hỗ trợ cấp gói Trial (7-30 ngày), Standard, EnterprisePro, Perpetual (Vĩnh viễn).
- Tự động xuất tệp `license.lic` và `KEY_PASTE.txt` tương thích trên cả hai dự án `AutoWeighbridgeSystem` và `AutoWeighbridgeSystemv2`.
