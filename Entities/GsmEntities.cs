namespace DashChecker.Entities;

/// <summary>
/// Cấu hình & trạng thái phiên liên kết tài khoản XANH SM (admin-api.vn.gsm-api.net).
/// Hỗ trợ danh sách nhiều tài khoản lưu trong Quản lý Liên kết (SQLite).
/// PartnerId và AccessToken được lấy tự động khi xác thực thành công.
/// </summary>
public sealed class GsmLinkConfig
{
    public int Id { get; set; }
    public string AccountName { get; set; } = "Tài khoản XANH SM";
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string PartnerId { get; set; } = string.Empty;
    public string AccessToken { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = "https://admin-api.vn.gsm-api.net";
    public string OriginUrl { get; set; } = "https://admin-customer.xanhsm.com";
    public bool IsConnected { get; set; }
    public string ConnectionState { get; set; } = "Chưa kết nối";
    public string RequestLog { get; set; } = string.Empty;
    public DateTime? LastConnectedAt { get; set; }
    public string LastStatusMessage { get; set; } = "Chưa kết nối";
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// Bảng SQLite cục bộ lưu Đơn hàng GSM (COMPLETED, IN PROCESS, SCHEDULING) - tương ứng ORDER.gs (Sheet Orders).
/// </summary>
public sealed class GsmOrderRecord
{
    public long Id { get; set; }
    public int RowOrder { get; set; }
    public string AreaCode { get; set; } = string.Empty;
    public string OrderId { get; set; } = string.Empty;
    public string CustomerPhone { get; set; } = string.Empty;
    public string DriverName { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Distance { get; set; }
    public string DriverPhone { get; set; } = string.Empty;
    public string VehicleNo { get; set; } = string.Empty;
    public decimal TotalFee { get; set; }
    public decimal TotalPay { get; set; }
    public decimal Tip { get; set; }
    public string CreateTime { get; set; } = string.Empty;
    public string OrderTime { get; set; } = string.Empty;
    public string CompletedTime { get; set; } = string.Empty;
    public string PaymentMethod { get; set; } = string.Empty;
    public string LicensePlate { get; set; } = string.Empty;
    public string PickUpAddress { get; set; } = string.Empty;
    public string DropOffAddress { get; set; } = string.Empty;
    public string CustomerName { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// Bảng SQLite cục bộ lưu Đơn hủy GSM (CANCELLED) - tương ứng CANCELORDER.gs (Sheet CancelOrders).
/// </summary>
public sealed class GsmCancelOrderRecord
{
    public long Id { get; set; }
    public int RowOrder { get; set; }
    public string AreaCode { get; set; } = string.Empty;
    public string OrderId { get; set; } = string.Empty;
    public string CustomerPhone { get; set; } = string.Empty;
    public string DriverName { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string CancelBy { get; set; } = string.Empty;
    public decimal Distance { get; set; }
    public string DriverPhone { get; set; } = string.Empty;
    public string VehicleNo { get; set; } = string.Empty;
    public decimal TotalFee { get; set; }
    public decimal TotalPay { get; set; }
    public string CreateTime { get; set; } = string.Empty;
    public string OrderTime { get; set; } = string.Empty;
    public string CompletedTime { get; set; } = string.Empty;
    public string PaymentMethod { get; set; } = string.Empty;
    public string LicensePlate { get; set; } = string.Empty;
    public string PickUpAddress { get; set; } = string.Empty;
    public string DropOffAddress { get; set; } = string.Empty;
    public string CancelReason { get; set; } = string.Empty;
    public string CustomerName { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// Bảng SQLite cục bộ lưu Giao dịch Tip GSM (wallet_type=gsm_driver, type=tips) - tương ứng TRANSACTION.gs (Sheet Transactions).
/// </summary>
public sealed class GsmTransactionRecord
{
    public long Id { get; set; }
    public int RowOrder { get; set; }
    public string OrderId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string TransactionTime { get; set; } = string.Empty;
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// Cấu trúc cột đồng nhất 100% giữa bảng Current (GsmExportCurrents) và bảng Kho lưu trữ (GsmExportArchives):
/// - Lưu đầy đủ toàn bộ 60 cột dữ liệu gốc từ GSM Export (A..BH) + Phí cầu đường (TollFee) + Họ tên lái xe (DriverName).
/// - Bổ sung cột SoHieu (Số hiệu xe, đồng bộ với VehicleNo) được tự động tra cứu từ Biển số bên GPS Online và lưu trực tiếp vào DB.
/// </summary>
public abstract class GsmExportRecordBase
{
    public long Id { get; set; }
    public int RowOrder { get; set; }
    public string AreaCode { get; set; } = string.Empty;

    /// <summary>
    /// Số hiệu xe (VD: BL3019, ST2052, VL1001; không tìm thấy để "-"), tự động map từ GPS Online khi đồng bộ và lưu lại.
    /// </summary>
    public string SoHieu { get; set; } = "-";
    public string VehicleNo { get; set; } = "-";

    // Toàn bộ 60 trường dữ liệu đồng bộ từ GSM (tương ứng đầy đủ các cột A..BH của báo cáo GSM)
    public string OrderId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Platform { get; set; } = string.Empty;
    public string ServiceType { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public string TravelMode { get; set; } = string.Empty;
    public string CreateTime { get; set; } = string.Empty;
    public string OrderTime { get; set; } = string.Empty;
    public string CompletedTime { get; set; } = string.Empty;
    public string CustomerPhone { get; set; } = string.Empty;
    public string CorporateId { get; set; } = string.Empty;
    public string PartnerId { get; set; } = string.Empty;
    public string PartnerTripId { get; set; } = string.Empty;
    public decimal PartnerDiscount { get; set; }
    public string PartnerVoucherCode { get; set; } = string.Empty;
    public string DriverPhone { get; set; } = string.Empty;
    public string DriverName { get; set; } = string.Empty;
    public string VehicleModel { get; set; } = string.Empty;
    public string LicensePlate { get; set; } = string.Empty;
    public string SapContractType { get; set; } = string.Empty;
    public string SapProfileId { get; set; } = string.Empty;
    public string Depot { get; set; } = string.Empty;
    public string Hub { get; set; } = string.Empty;
    public string PickupCity { get; set; } = string.Empty;
    public string PickUpAddress { get; set; } = string.Empty;
    public string DropOffAddress { get; set; } = string.Empty;
    public int DropOffCount { get; set; }
    public decimal Distance { get; set; }
    public string InsuranceProviderCode { get; set; } = string.Empty;
    public string PaymentMethod { get; set; } = string.Empty;
    public decimal CodValue { get; set; }
    public decimal BaseFee { get; set; }
    public decimal SurchargeFee { get; set; }
    public decimal Discount { get; set; }
    public decimal TipAmount { get; set; }
    public decimal ApplicableFee { get; set; }
    public decimal TotalDeliveryFee { get; set; }
    public decimal TotalItemAmount { get; set; }
    public decimal TotalPromoAmount { get; set; }
    public decimal SubtotalCartItems { get; set; }
    public decimal TotalOrderPaid { get; set; }
    public decimal TotalFee { get; set; }
    public decimal TotalPay { get; set; }
    public decimal TollFee { get; set; }
    public string Item { get; set; } = string.Empty;
    public string StoreId { get; set; } = string.Empty;
    public string StoreName { get; set; } = string.Empty;
    public string BrandId { get; set; } = string.Empty;
    public string BrandName { get; set; } = string.Empty;
    public string CancelReason { get; set; } = string.Empty;
    public string CancelCode { get; set; } = string.Empty;
    public string CancelKey { get; set; } = string.Empty;
    public string DetailReason { get; set; } = string.Empty;
    public string CancelBy { get; set; } = string.Empty;
    public string StaffEmail { get; set; } = string.Empty;
    public string Rating { get; set; } = string.Empty;
    public string RatingComment { get; set; } = string.Empty;
    public string ShuttlePricingMode { get; set; } = string.Empty;
    public string DropOffCity { get; set; } = string.Empty;
    public string SeatQuantity { get; set; } = string.Empty;
    public string PickupAddressNote { get; set; } = string.Empty;

    public string CellsAtoBBJson { get; set; } = "[]";
    public string ExportS3Key { get; set; } = string.Empty;
    public DateTime FromDate { get; set; }
    public DateTime ToDate { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// Bảng SQLite Data Current (GsmExportCurrents) lưu toàn bộ dữ liệu đồng bộ GSM hiện hành + Số hiệu (SoHieu).
/// </summary>
public sealed class GsmExportCurrentRecord : GsmExportRecordBase
{
}

/// <summary>
/// Bảng SQLite Kho lưu trữ (GsmExportArchives) có cấu trúc cột giống hệt bảng Current (GsmExportCurrents),
/// Upsert theo OrderId (ID cuốc xe) và ghi nhận thời điểm lưu vào Kho tại CreatedAt.
/// </summary>
public sealed class GsmExportArchiveRecord : GsmExportRecordBase
{
}
