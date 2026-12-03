namespace DashChecker.Entities;

/// <summary>
/// Cấu hình & trạng thái phiên liên kết CheckerGSM (Xanh SM Admin Portal - admin-api.vn.gsm-api.net).
/// Lưu trong Quản lý Liên kết (SQLite). Nếu đã có thông tin kết nối thì tái sử dụng ngay, không cần thêm lại.
/// </summary>
public sealed class GsmLinkConfig
{
    public int Id { get; set; }
    public string AccountName { get; set; } = "Xanh SM Admin (Nam Thắng Nhượng Quyền)";
    public string Email { get; set; } = "cskh.ntst@namthanggroup.vn";
    public string Password { get; set; } = "o9M%i6H[";
    public string PartnerId { get; set; } = "468924b5-2f17-4173-8995-52a1abf9a114";
    public string AccessToken { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = "https://admin-api.vn.gsm-api.net";
    public string OriginUrl { get; set; } = "https://admin-customer.xanhsm.com";
    public bool IsConnected { get; set; }
    public DateTime? LastConnectedAt { get; set; }
    public string LastStatusMessage { get; set; } = "Đã lưu thông tin tài khoản (Chưa xác thực Token)";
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
