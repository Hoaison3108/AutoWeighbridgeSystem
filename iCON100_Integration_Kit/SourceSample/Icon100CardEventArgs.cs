using System;

namespace Idteck.Icon100.Integration
{
    /// <summary>
    /// Chứa thông tin sự kiện khi có thẻ RFID quẹt tại một trong các đầu đọc IP10 của bo iCON100.
    /// </summary>
    public class Icon100CardEventArgs : EventArgs
    {
        /// <summary>
        /// Kênh đầu đọc quẹt thẻ.
        /// <para>Giá trị: 1 (Reader #1 - Vào cân), 2 (Reader #2 - Ra cân), 3 (Reader #3 - Đầu đọc bàn).</para>
        /// </summary>
        public int ReaderIndex { get; set; }

        /// <summary>
        /// Tên nhãn mô tả vị trí đầu đọc (ví dụ: "ScaleIn", "ScaleOut", "Desk").
        /// </summary>
        public string ReaderRole { get; set; } = string.Empty;

        /// <summary>
        /// Mã số thẻ RFID chuẩn 8 chữ số (chuỗi Wiegand Decimal, VD: "18134809").
        /// </summary>
        public string CardId { get; set; } = string.Empty;

        /// <summary>
        /// Dấu thời gian ghi nhận từ chip RTC trên bo mạch iCON100 (chuỗi giờ: "022410" hoặc ngày: "231028").
        /// </summary>
        public string EventTimeRaw { get; set; } = string.Empty;

        /// <summary>
        /// Thời điểm hệ thống máy tính nhận được sự kiện.
        /// </summary>
        public DateTime Timestamp { get; set; } = DateTime.Now;

        /// <summary>
        /// Địa chỉ bo điều khiển iCON100 (mặc định "00" theo DIP switch).
        /// </summary>
        public string BoardIndex { get; set; } = "00";

        public override string ToString()
        {
            return $"[iCON100] Reader: {ReaderIndex} ({ReaderRole}) | Card: {CardId} | RTC Time: {EventTimeRaw} | At: {Timestamp:HH:mm:ss.fff}";
        }
    }
}

