using System;
using System.Threading;
using System.Threading.Tasks;
using AxSTARINTERFACELib;
using STARINTERFACELib;

namespace Idteck.Icon100.Integration
{
    /// <summary>
    /// Service quản lý giao tiếp với Bo điều khiển trung tâm IDTECK iCON100 qua thư viện StarInterface.ocx.
    /// <para>
    /// Lưu ý kiến trúc:
    /// - Thư viện StarInterface.ocx là COM 32-bit (x86) $\rightarrow$ Project bắt buộc build ở cấu hình x86 hoặc AnyCPU (chọn Prefer 32-bit).
    /// - ActiveX Control bắt buộc khởi tạo trên luồng STA (Single-Threaded Apartment), ví dụ UI Thread hoặc Dedicated STA Thread.
    /// </para>
    /// </summary>
    public class Icon100Service : IDisposable
    {
        private AxStarInterface? _starInterface;
        private Thread? _staThread;
        private readonly AutoResetEvent _staReady = new(false);
        private volatile bool _isRunning;
        private volatile bool _isDisposed;

        private string _comPort = "COM6";
        private int _baudRate = 9600;
        private short _boardAddress = 0;

        /// <summary>
        /// Sự kiện kích hoạt khi có người quẹt thẻ tại bất kỳ đầu đọc nào của bo iCON100.
        /// </summary>
        public event EventHandler<Icon100CardEventArgs>? CardScanned;

        /// <summary>
        /// Sự kiện báo mất kết nối hoặc lỗi truyền thông.
        /// </summary>
        public event EventHandler<string>? CommunicationError;

        /// <summary>
        /// Khởi động dịch vụ kết nối với bo iCON100 trên một luồng STA chuyên biệt.
        /// </summary>
        /// <param name="comPort">Cổng COM nối với bo iCON100 (Ví dụ: "COM6").</param>
        /// <param name="baudRate">Tốc độ truyền (Mặc định iCON100 là 9600).</param>
        /// <param name="boardAddress">Địa chỉ bo mạch (DIP Switch 1-5, mặc định 0).</param>
        public void Start(string comPort = "COM6", int baudRate = 9600, short boardAddress = 0)
        {
            if (_isRunning) return;

            _comPort = comPort;
            _baudRate = baudRate;
            _boardAddress = boardAddress;
            _isRunning = true;

            // Khởi chạy trên dedicated STA Thread để ActiveX OCX chạy ổn định không bị xung đột Thread
            _staThread = new Thread(RunStaMessagePump)
            {
                Name = "iCON100_ActiveX_Thread",
                IsBackground = true
            };
            _staThread.SetApartmentState(ApartmentState.STA);
            _staThread.Start();

            // Chờ luồng STA khởi tạo xong
            _staReady.WaitOne(3000);
        }

        private void RunStaMessagePump()
        {
            try
            {
                // Khởi tạo control ActiveX
                _starInterface = new AxStarInterface();
                _starInterface.CreateControl();

                // Đăng ký sự kiện
                _starInterface.CardEvent += OnAxCardEvent;
                _starInterface.CommError += OnAxCommError;
                _starInterface.PollingError += OnAxPollingError;

                // 1. Mở cổng COM nối với bo iCON100
                _starInterface.CommPortOpen(_comPort, _baudRate);

                // 2. Bắt đầu luồng Polling tự động liên tục
                // StartBoard và EndBoard: nếu chỉ có 1 bo mạch, truyền cùng 1 địa chỉ (ví dụ: 0, 0)
                _starInterface.PollingStart(_boardAddress, _boardAddress);

                _staReady.Set();

                // Vòng lặp giữ luồng STA và bơm Message Windows (Message Pump) cho ActiveX
                while (_isRunning && !_isDisposed)
                {
                    System.Windows.Forms.Application.DoEvents();
                    Thread.Sleep(20);
                }
            }
            catch (Exception ex)
            {
                CommunicationError?.Invoke(this, $"[Lỗi khởi động iCON100]: {ex.Message}");
                _staReady.Set();
            }
            finally
            {
                CleanupAxControl();
            }
        }

        private void OnAxCardEvent(object sender, _DStarInterfaceEvents_CardEventEvent e)
        {
            // Trích xuất thông tin
            int readerIndex = 1;
            int.TryParse(e.readerIndex, out readerIndex);

            string role = readerIndex switch
            {
                1 => "ScaleIn",   // Chiều xe vào bàn cân
                2 => "ScaleOut",  // Chiều xe ra bàn cân
                3 => "Desk",      // Bàn điều hành đăng ký thẻ
                _ => $"Reader_{readerIndex}"
            };

            var args = new Icon100CardEventArgs
            {
                ReaderIndex = readerIndex,
                ReaderRole = role,
                CardId = e.iDNumber?.Trim() ?? string.Empty,
                EventTimeRaw = e.eventTime?.Trim() ?? string.Empty,
                BoardIndex = e.boardIndex?.Trim() ?? "00",
                Timestamp = DateTime.Now
            };

            // Bắn sự kiện ra ngoài (dùng Task.Run để không block luồng ActiveX)
            Task.Run(() => CardScanned?.Invoke(this, args));
        }

        private void OnAxCommError(object sender, EventArgs e)
        {
            CommunicationError?.Invoke(this, "Lỗi truyền thông cổng nối tiếp với iCON100.");
        }

        private void OnAxPollingError(object sender, EventArgs e)
        {
            CommunicationError?.Invoke(this, "Bo iCON100 không phản hồi lệnh Polling.");
        }

        public void Stop()
        {
            _isRunning = false;
            if (_staThread != null && _staThread.IsAlive)
            {
                _staThread.Join(1500);
            }
        }

        private void CleanupAxControl()
        {
            try
            {
                if (_starInterface != null)
                {
                    _starInterface.PollingStop();
                    _starInterface.CommPortClose();
                    _starInterface.Dispose();
                    _starInterface = null;
                }
            }
            catch { }
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            Stop();
            _staReady.Dispose();
        }
    }
}

