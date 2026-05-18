using AutoWeighbridgeSystem.Data;
using AutoWeighbridgeSystem.Models;
using Microsoft.EntityFrameworkCore;
using System;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace AutoWeighbridgeSystem.Services
{
    /// <summary>
    /// Dịch vụ nghiệp vụ RFID cấp cao: nhận mã thẻ thô từ đầu đọc,
    /// làm sạch dữ liệu (lọc chữ số), rồi tra cứu database để xác định
    /// xe nào đang gắn với thẻ đó.
    /// Được dùng chung bởi <see cref="DashboardWorkflowService"/> và
    /// <see cref="VehicleRegistrationViewModel"/>.
    /// </summary>
    public class RfidBusinessService
    {
        private readonly IDbContextFactory<AppDbContext> _dbContextFactory;

        public RfidBusinessService(IDbContextFactory<AppDbContext> dbContextFactory)
        {
            _dbContextFactory = dbContextFactory;
        }

        /// <summary>
        /// Xử lý mã thẻ RFID thô: làm sạch → tra cứu database → trả về kết quả.
        /// <list type="bullet">
        ///   <item>Nếu thẻ chưa đăng ký: <see cref="RfidProcessResult.IsNewCard"/> = <c>true</c>.</item>
        ///   <item>Nếu thẻ đã gắn với xe: <see cref="RfidProcessResult.ExistingVehicle"/> chứa thông tin xe.</item>
        /// </list>
        /// </summary>
        /// <param name="rawCardId">Chuỗi thô nhận từ Serial Port (có thể chứa ký tự điều khiển).</param>
        /// <returns><see cref="RfidProcessResult"/> chứa kết quả tra cứu.</returns>
        public async Task<RfidProcessResult> ProcessRawCardAsync(string rawCardId)
        {
            var result = new RfidProcessResult();

            try
            {
                // 1. Lọc lấy toàn bộ ký tự HEX hợp lệ (0-9 và A-F).
                // Hỗ trợ cả 2 loại đầu đọc:
                //   - HF Serial (SerialHfReaderDriver): trả chuỗi số thuần "0001234567"
                //   - UHF Hopeland SDK: trả EPC hex "0001DDD9014000000000" hoặc ngắn "0001"
                string cleanId = Regex.Replace(rawCardId, @"[^0-9A-Fa-f]", "").ToUpperInvariant();

                if (string.IsNullOrEmpty(cleanId))
                {
                    result.IsSuccess    = false;
                    result.ErrorMessage = $"Không tìm thấy ký tự hợp lệ trong chuỗi thô: {rawCardId}";
                    return result;
                }

                result.CleanCardId = cleanId;

                // 2. Tra cứu Database xem thẻ đã gán cho xe nào chưa
                using var db = _dbContextFactory.CreateDbContext();
                result.ExistingVehicle = await db.Vehicles
                    .Include(v => v.Customer)
                    .FirstOrDefaultAsync(v => v.RfidCardId == result.CleanCardId && !v.IsDeleted);

                result.IsSuccess = true;
            }
            catch (Exception ex)
            {
                result.IsSuccess    = false;
                result.ErrorMessage = "Lỗi Database khi tra cứu thẻ: " + ex.Message;
            }

            return result;
        }
        /// <summary>
        /// Cập nhật khối lượng thân vỏ (Tare Weight) cho một xe và tất cả các xe có cùng biển số (nếu có).
        /// </summary>
        public async Task<bool> UpdateVehicleTareWeightAsync(int vehicleId, decimal newWeight)
        {
            try
            {
                using var db = _dbContextFactory.CreateDbContext();
                var vehicle = await db.Vehicles.FindAsync(vehicleId);
                if (vehicle == null) return false;

                string plate = vehicle.LicensePlate;
                
                // Đồng bộ khối lượng bì cho tất cả các bản ghi có chung Biển số xe
                var sameLicensePlateVehicles = await db.Vehicles
                    .Where(v => v.LicensePlate == plate)
                    .ToListAsync();

                foreach (var v in sameLicensePlateVehicles)
                {
                    v.TareWeight = newWeight;
                    db.Vehicles.Update(v);
                }

                await db.SaveChangesAsync();
                return true;
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Lỗi khi cập nhật bì tự động cho xe ID {Id}", vehicleId);
                return false;
            }
        }
    }
}