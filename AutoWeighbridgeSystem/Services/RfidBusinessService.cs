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

        private readonly Dictionary<string, Vehicle> _rfidCache = new();
        private readonly object _cacheLock = new();
        private bool _isCacheLoaded = false;

        public RfidBusinessService(IDbContextFactory<AppDbContext> dbContextFactory)
        {
            _dbContextFactory = dbContextFactory;
        }

        private void EnsureCacheLoaded()
        {
            if (_isCacheLoaded) return;
            lock (_cacheLock)
            {
                if (_isCacheLoaded) return;
                ReloadCacheInternal();
            }
        }

        private void ReloadCacheInternal()
        {
            try
            {
                using var db = _dbContextFactory.CreateDbContext();
                var vehicles = db.Vehicles
                    .AsNoTracking()
                    .Include(v => v.Customer)
                    .Where(v => !v.IsDeleted && !string.IsNullOrEmpty(v.RfidCardId))
                    .ToList();

                _rfidCache.Clear();
                foreach (var v in vehicles)
                {
                    string cleanRfid = v.RfidCardId.Trim().ToUpperInvariant();
                    if (!string.IsNullOrEmpty(cleanRfid))
                    {
                        _rfidCache[cleanRfid] = v;
                    }
                }
                _isCacheLoaded = true;
                Serilog.Log.Information("[CACHE] Đã nạp thành công {Count} xe vào bộ nhớ đệm RFID.", _rfidCache.Count);
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "[CACHE] Lỗi khi nạp dữ liệu xe vào bộ nhớ đệm");
            }
        }

        /// <summary>
        /// Đồng bộ hoặc làm mới lại toàn bộ dữ liệu cache từ Database.
        /// </summary>
        public void ReloadCache()
        {
            lock (_cacheLock)
            {
                ReloadCacheInternal();
            }
        }

        /// <summary>
        /// Xử lý mã thẻ RFID thô: làm sạch → tra cứu từ bộ nhớ đệm RAM → trả về kết quả.
        /// </list>
        /// </summary>
        /// <param name="rawCardId">Chuỗi thô nhận từ Serial Port.</param>
        /// <returns><see cref="RfidProcessResult"/> chứa kết quả tra cứu.</returns>
        public async Task<RfidProcessResult> ProcessRawCardAsync(string rawCardId)
        {
            var result = new RfidProcessResult();

            try
            {
                // 1. Lọc lấy toàn bộ ký tự HEX hợp lệ (0-9 và A-F).
                string cleanId = Regex.Replace(rawCardId, @"[^0-9A-Fa-f]", "").ToUpperInvariant();

                if (string.IsNullOrEmpty(cleanId))
                {
                    result.IsSuccess    = false;
                    result.ErrorMessage = $"Không tìm thấy ký tự hợp lệ trong chuỗi thô: {rawCardId}";
                    return result;
                }

                result.CleanCardId = cleanId;

                // 2. Tra cứu từ bộ nhớ đệm RAM thay vì Database
                EnsureCacheLoaded();
                lock (_cacheLock)
                {
                    if (_rfidCache.TryGetValue(result.CleanCardId, out var cachedVehicle))
                    {
                        result.ExistingVehicle = cachedVehicle;
                    }
                }

                result.IsSuccess = true;
            }
            catch (Exception ex)
            {
                result.IsSuccess    = false;
                result.ErrorMessage = "Lỗi khi tra cứu thẻ từ bộ nhớ đệm: " + ex.Message;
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
                ReloadCache(); // Tải lại bộ nhớ đệm sau khi lưu thay đổi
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