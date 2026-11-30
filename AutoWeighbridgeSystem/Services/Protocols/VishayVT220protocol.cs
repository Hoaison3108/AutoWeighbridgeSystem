using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace AutoWeighbridgeSystem.Services.Protocols
{
    /// <summary>
    /// Giao thức Vishay VT-220: dữ liệu gửi liên tục qua Serial.
    /// Mỗi frame có dạng: <c>P+031790</c> (ổn định) hoặc <c>@+031790</c> (dao động).
    /// <list type="bullet">
    /// <item><b>P+</b>: phần cứng báo ổn định (Stable)</item>
    /// <item><b>@+</b>: phần cứng báo đang dao động (Unstable)</item>
    /// <item><b>6 chữ số</b> sau dấu <c>+</c>: giá trị cân (kg)</item>
    /// </list>
    /// </summary>
    public class VishayVT220protocol : IScaleProtocol
    {
        public string ProtocolName => "VishayVT220";

        /// <inheritdoc/>
        /// <remarks>Giữ lại để tương thích ngược — delegate sang <see cref="TryExtractFrame"/>.</remarks>
        public (decimal Weight, bool IsHardwareStable)? ParseWeight(string rawData)
        {
            var result = TryExtractFrame(rawData);
            if (result.HasValue)
                return (result.Value.Weight, result.Value.IsHardwareStable);
            return null;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Thuật toán:
        /// <list type="number">
        /// <item>Tìm vị trí cuối cùng của <c>"P+"</c> và <c>"@+"</c> trong buffer.</item>
        /// <item>Chọn vị trí lớn hơn (frame mới nhất).</item>
        /// <item>Kiểm tra đủ 8 ký tự từ vị trí đó (<c>P+</c> + 6 chữ số).</item>
        /// <item>Parse 6 chữ số thành số thập phân.</item>
        /// <item>Trả về <c>Remainder</c> = phần sau frame (giữ lại cho lần append tiếp theo).</item>
        /// </list>
        /// </remarks>
        public (decimal Weight, bool IsHardwareStable, string Remainder)? TryExtractFrame(string buffer)
        {
            if (string.IsNullOrEmpty(buffer))
                return null;

            // Quét ngược từ cuối buffer để tìm frame HOÀN CHỈNH mới nhất (đủ 8 ký tự và parse được số).
            // Cơ chế này loại bỏ hoàn toàn độ trễ khi frame đuôi chỉ mới nhận dở dang (ví dụ: "@+01" ở cuối).
            int searchLimit = buffer.Length - 8;
            for (int i = searchLimit; i >= 0; i--)
            {
                bool isP = (buffer[i] == 'P' && buffer[i + 1] == '+');
                bool isA = (buffer[i] == '@' && buffer[i + 1] == '+');

                if (isP || isA)
                {
                    string weightStr = buffer.Substring(i + 2, 6);
                    if (decimal.TryParse(weightStr, out decimal weight))
                    {
                        bool isHardwareStable = isP; // P+ → ổn định, @+ → dao động
                        string remainder = buffer.Substring(i + 8);
                        return (weight, isHardwareStable, remainder);
                    }
                }
            }

            return null;
        }
    }
}
