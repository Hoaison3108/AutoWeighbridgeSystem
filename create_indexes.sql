-- =========================================================================
-- KỊCH BẢN TẠO CHỈ MỤC (INDEX) TỐI ƯU HÓA CHO DỰ ÁN TRẠM CÂN TỰ ĐỘNG
-- =========================================================================

-- 1. Chỉ mục lọc (Filtered Index) tối ưu hóa truy vấn phiếu treo (cân lần 2)
-- Giúp SQL Server tìm thấy ngay xe cần cân ra trong chưa đầy 1ms
IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_WeighingTickets_LicensePlate_Pending' AND object_id = OBJECT_ID('WeighingTickets'))
BEGIN
    CREATE NONCLUSTERED INDEX IX_WeighingTickets_LicensePlate_Pending
    ON WeighingTickets (LicensePlate)
    INCLUDE (GrossWeight, TimeIn, VehicleId, CustomerName, ProductName)
    WHERE TimeOut IS NULL AND IsVoid = 0;
    
    PRINT '✔️ Đã tạo chỉ mục IX_WeighingTickets_LicensePlate_Pending';
END
ELSE
BEGIN
    PRINT 'ℹ️ Chỉ mục IX_WeighingTickets_LicensePlate_Pending đã tồn tại.';
END

-- 2. Chỉ mục sắp xếp tối ưu hóa hiển thị danh sách vé gần đây trên Dashboard
-- Giúp việc gộp và hiển thị 15-20 vé trong ngày không bị quét toàn bảng
IF NOT EXISTS (SELECT * FROM sys.indexes WHERE name = 'IX_WeighingTickets_TimeIn_Dashboard' AND object_id = OBJECT_ID('WeighingTickets'))
BEGIN
    CREATE NONCLUSTERED INDEX IX_WeighingTickets_TimeIn_Dashboard
    ON WeighingTickets (TimeIn DESC)
    INCLUDE (TicketID, LicensePlate, CustomerName, ProductName, GrossWeight, TareWeight, NetWeight, TimeOut, IsVoid);

    PRINT '✔️ Đã tạo chỉ mục IX_WeighingTickets_TimeIn_Dashboard';
END
ELSE
BEGIN
    PRINT 'ℹ️ Chỉ mục IX_WeighingTickets_TimeIn_Dashboard đã tồn tại.';
END
