# ĐẶC TẢ THUẬT TOÁN BẢN QUYỀN (LICENSING ALGORITHM SPECIFICATION)

Tài liệu này cung cấp mô tả kỹ thuật chi tiết, cấu trúc dữ liệu và các bước triển khai (bao gồm mã nguồn mẫu C#) của hệ thống bản quyền bảo mật liên kết phần cứng (Hardware-locked Licensing). Tài liệu được tối ưu hóa để lập trình viên hoặc các **AI Agent** khác có thể đọc hiểu và tái cấu trúc mã nguồn một cách chính xác.

---

## 1. TỔNG QUAN CƠ CHẾ

Hệ thống bản quyền sử dụng hai tệp tin được đặt trong thư mục chạy của ứng dụng:
1. `key.dat`: Lưu trữ khóa bí mật đã bị xáo trộn (Scrambled Secret Key).
2. `license.dat`: Lưu trữ thông tin bản quyền đã được mã hóa bằng thuật toán **AES-256-CBC** sử dụng khóa bí mật ở trên.

### Sơ đồ luồng xác thực (Authentication Flow)

```mermaid
graph TD
    A[Khởi động ứng dụng] --> B{Kiểm tra tồn tại của key.dat và license.dat}
    B -- Không tồn tại --> C[Trạng thái: NoLicense]
    B -- Có tồn tại --> D[Đọc key.dat & Giải xáo trộn XOR]
    D --> E[Thu được SecretKey]
    E --> F[Đọc license.dat & Giải mã AES-256-CBC bằng SecretKey]
    F -- Lỗi giải mã/Chữ ký sai --> G[Trạng thái: InvalidSignature]
    F -- Giải mã thành công --> H[Khớp đối tượng JSON LicenseData]
    H --> I[Sinh MachineID thực tế của thiết bị hiện tại]
    I --> J{So sánh MachineID trong file và thực tế}
    J -- Không trùng khớp --> K[Trạng thái: MachineMismatch]
    J -- Trùng khớp --> L{So sánh ExpiryDate với Ngày hiện tại}
    L -- Đã quá hạn --> M[Trạng thái: Expired]
    L -- Còn hạn dùng --> N[Trạng thái: Valid - Bản quyền hợp lệ]
```

---

## 2. ĐẶC TẢ CÁC BƯỚC THỰC THI & MÃ NGUỒN CHI TIẾT

### Bước 1: Sinh mã thiết bị (MachineID) liên kết phần cứng
Mã thiết bị được xây dựng bằng cách lấy số sê-ri bo mạch chủ (Motherboard Serial Number), thực hiện băm SHA-256 và định dạng thành chuỗi gồm 16 ký tự phân tách bằng dấu gạch ngang dạng `XXXX-XXXX-XXXX-XXXX`.

#### Thuật toán chi tiết:
1. Truy vấn thông tin sê-ri bo mạch chủ qua WMI query: `SELECT SerialNumber FROM Win32_BaseBoard`.
2. Nếu không lấy được sê-ri (hoặc chuỗi mặc định vô danh), sử dụng chuỗi thay thế: `Environment.MachineName + "-AWB-ID"`.
3. Băm chuỗi sê-ri thu được bằng thuật toán **SHA-256**.
4. Chuyển đổi mã băm thành chuỗi Hex viết hoa, loại bỏ ký tự gạch nối `-`.
5. Lấy 16 ký tự đầu tiên của chuỗi Hex này.
6. Chia chuỗi 16 ký tự thành 4 nhóm (mỗi nhóm 4 ký tự), nối lại với nhau bằng dấu `-`.

#### Code triển khai (C#):
```csharp
using System;
using System.Management;
using System.Security.Cryptography;
using System.Text;
using System.Linq;

public string GetMachineId()
{
    try
    {
        string mbSerial = "UNKNOWN";
        using (var searcher = new ManagementObjectSearcher("SELECT SerialNumber FROM Win32_BaseBoard"))
        {
            foreach (var obj in searcher.Get())
            {
                mbSerial = obj["SerialNumber"]?.ToString()?.Trim() ?? "UNKNOWN";
                break;
            }
        }

        // Dự phòng nếu phần cứng không trả về số sê-ri chuẩn
        if (mbSerial == "UNKNOWN" || mbSerial.Contains("Default string"))
        {
            mbSerial = Environment.MachineName + "-AWB-ID";
        }

        using (var sha = SHA256.Create())
        {
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(mbSerial));
            string hex = BitConverter.ToString(hash).Replace("-", "").Substring(0, 16);
            return Enumerable.Range(0, 4)
                .Select(i => hex.Substring(i * 4, 4))
                .Aggregate((a, b) => $"{a}-{b}");
        }
    }
    catch
    {
        return "ERROR-ID";
    }
}
```

---

### Bước 2: Giải xáo trộn khóa bí mật (`key.dat`)
Khóa bí mật dùng để giải mã bản quyền được lưu trong `key.dat` dưới dạng chuỗi xáo trộn Base64 để tránh đọc trực tiếp bằng mắt thường.

#### Thuật toán chi tiết:
1. Sử dụng mảng Salt cố định (10 bytes):  
   `byte[] Salt = { 0x41, 0x75, 0x74, 0x6f, 0x57, 0x62, 0x32, 0x30, 0x32, 0x34 }` (chuyển đổi ASCII của chuỗi `"AutoWb2024"`).
2. Chuyển đổi chuỗi xáo trộn đọc từ `key.dat` từ định dạng Base64 về mảng byte dữ liệu.
3. Chạy vòng lặp qua từng phần tử byte, thực hiện phép toán logic **XOR** giữa byte đó với byte Salt tương ứng (theo cơ chế xoay vòng index bằng phép toán modulo):
   $$Data[i] = Data[i] \oplus Salt[i \pmod{10}]$$
4. Đọc mảng byte kết quả dưới dạng chuỗi mã hóa UTF-8 để thu được chuỗi mật khẩu thô (**SecretKey**).

#### Code triển khai (C#):
```csharp
private static readonly byte[] ScrambleSalt = { 0x41, 0x75, 0x74, 0x6f, 0x57, 0x62, 0x32, 0x30, 0x32, 0x34 };

public string Descramble(string scrambledText)
{
    try
    {
        byte[] data = Convert.FromBase64String(scrambledText);
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(data[i] ^ ScrambleSalt[i % ScrambleSalt.Length]);
        }
        return Encoding.UTF8.GetString(data);
    }
    catch
    {
        return string.Empty;
    }
}
```

---

### Bước 3: Giải mã tệp bản quyền (`license.dat`)
Tệp `license.dat` chứa chuỗi Base64 đại diện cho mảng byte đã mã hóa thông tin bản quyền bằng **AES-256-CBC**.

#### Thuật toán giải mã:
1. **Tạo Key mã hóa:** Tính mã băm **SHA-256** của chuỗi **SecretKey** thu được ở Bước 2. Mảng byte băm này (32 bytes / 256 bits) chính là Key để giải mã AES.
2. **Đọc dữ liệu mã hóa:** Chuyển đổi chuỗi Base64 đọc được từ tệp `license.dat` về mảng byte thô (`fullCipher`).
3. **Phân tách Vector khởi tạo (IV):**
   * Tách **16 byte đầu tiên** của mảng `fullCipher` làm Vector khởi tạo (`IV`).
   * Phần còn lại của mảng `fullCipher` (từ byte thứ 17 đến hết) là dữ liệu Ciphertext thực tế cần giải mã.
4. **Thực thi AES Decrypt:** Thiết lập đối tượng giải mã AES với chế độ khối (CipherMode) là **CBC**, truyền vào Key và IV đã chuẩn bị để giải mã Ciphertext thành chuỗi văn bản JSON gốc.

#### Code triển khai (C#):
```csharp
using System.IO;
using System.Security.Cryptography;

public string Decrypt(string encryptedBase64, string password)
{
    byte[] fullCipher = Convert.FromBase64String(encryptedBase64);
    using (Aes aes = Aes.Create())
    {
        // 1. Tạo Key giải mã từ mật khẩu giải mã
        using (var sha256 = SHA256.Create())
        {
            aes.Key = sha256.ComputeHash(Encoding.UTF8.GetBytes(password));
        }

        // 2. Tách IV (16 bytes đầu tiên)
        byte[] iv = new byte[16];
        Array.Copy(fullCipher, 0, iv, 0, iv.Length);
        aes.IV = iv;

        // 3. Giải mã phần ciphertext còn lại
        using (var decryptor = aes.CreateDecryptor(aes.Key, aes.IV))
        using (var ms = new MemoryStream(fullCipher, iv.Length, fullCipher.Length - iv.Length))
        using (var cs = new CryptoStream(ms, decryptor, CryptoStreamMode.Read))
        using (var sr = new StreamReader(cs))
        {
            return sr.ReadToEnd();
        }
    }
}
```

---

## 3. ĐỊNH DẠNG DỮ LIỆU & ĐỐI CHIẾU XÁC THỰC

### Cấu trúc JSON thông tin bản quyền (`LicenseData`)
Sau khi giải mã thành công, chuỗi thu được phải tuân thủ định dạng JSON chứa các thuộc tính sau:

```json
{
  "MachineId": "A1B2-C3D4-E5F6-7890",
  "CustomerName": "KHOÁNG SẢN RẠNG ĐÔNG",
  "ExpiryDate": "2027-05-20T00:00:00"
}
```

### Các trạng thái kiểm tra bản quyền (LicenseStatus Enum)
Ứng dụng kiểm tra và gán trạng thái bản quyền dựa trên các điều kiện logic tuần tự:

| Trạng thái | Điều kiện kích hoạt | Ý nghĩa |
| :--- | :--- | :--- |
| `NoLicense` | Không tìm thấy tệp `key.dat` hoặc `license.dat` | Chưa được cài đặt file kích hoạt. |
| `InvalidSignature` | Lỗi trong quá trình giải mã AES hoặc định dạng JSON sai | File bản quyền bị sửa đổi trái phép hoặc sai khóa Key. |
| `MachineMismatch` | `LicenseData.MachineId` $\neq$ `GetMachineId()` hiện tại của PC | Bản quyền được copy từ máy tính khác sang. |
| `Expired` | `LicenseData.ExpiryDate` < ngày hiện tại của máy tính | Bản quyền đã quá hạn sử dụng. |
| `Valid` | Vượt qua tất cả các kiểm tra trên | Bản quyền hợp lệ, phần mềm mở khóa đầy đủ tính năng. |
