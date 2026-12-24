namespace DashChecker.Models;

public sealed class GsmConfigInputModel
{
    public int Id { get; set; }
    public string AccountName { get; set; } = "Tài khoản XANH SM";
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string PartnerId { get; set; } = string.Empty;
    public string AccessToken { get; set; } = string.Empty;
    public string ManualToken { get; set; } = string.Empty;
    public bool EditingToken { get; set; }
    public string OtpCode { get; set; } = string.Empty;
    public bool IsConnected { get; set; }
    public string ConnectionState { get; set; } = "Chưa kết nối";
    public string RequestLog { get; set; } = string.Empty;
    public DateTime? LastConnectedAt { get; set; }
    public bool ShowPassword { get; set; }
    public bool IsBusy { get; set; }
}

public sealed record GsmApiActionResult(
    bool Success,
    int StatusCode,
    string Message,
    string? AccessToken = null,
    string? PartnerId = null);

public sealed record GsmSyncResult(
    int TransactionsCount,
    int OrdersCount,
    int CancelOrdersCount,
    DateTime FromAt,
    DateTime ToAt,
    DateTime SyncedAt);

public sealed class XanhSmTripRow
{
    public long ExportRecordId { get; set; }
    public long ArchiveRecordId { get; set; }
    public bool IsArchiveRecord { get; set; }
    public DateTime? SavedCreatedAt { get; set; }
    public int RowNo { get; set; }
    public string AreaCode { get; set; } = string.Empty;
    public string OrderId { get; set; } = string.Empty;
    public string VehicleNo { get; set; } = string.Empty;
    public string LicensePlate { get; set; } = string.Empty;
    public string DriverName { get; set; } = string.Empty;
    public string DriverPhone { get; set; } = string.Empty;
    public string CustomerName { get; set; } = string.Empty;
    public string CustomerPhone { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public bool IsCancelled { get; set; }
    public decimal Distance { get; set; }
    public decimal BaseFee { get; set; }
    public decimal TotalFee { get; set; }
    public decimal TotalPay { get; set; }
    public decimal TollFee { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal Tip { get; set; }
    public decimal SurchargeFee { get; set; }
    public string PaymentMethod { get; set; } = string.Empty;
    public string CreateTime { get; set; } = string.Empty;
    public string OrderTime { get; set; } = string.Empty;
    public string CompletedTime { get; set; } = string.Empty;
    public string CancelBy { get; set; } = string.Empty;
    public string CancelReason { get; set; } = string.Empty;
    public string PickUpAddress { get; set; } = string.Empty;
    public string DropOffAddress { get; set; } = string.Empty;
    public string VehicleModel { get; set; } = string.Empty;
    public string SapProfileId { get; set; } = string.Empty;
    public string Depot { get; set; } = string.Empty;
    public string PickupCity { get; set; } = string.Empty;
    public IReadOnlyList<KeyValuePair<string, string>> ExtraExportFields { get; set; } = [];
}

public sealed class XanhSmTripEditModel
{
    public long RecordId { get; set; }
    public bool IsArchive { get; set; }
    public string OrderId { get; set; } = string.Empty;
    public string VehicleNo { get; set; } = string.Empty;
    public string LicensePlate { get; set; } = string.Empty;
    public string Status { get; set; } = "COMPLETED";
    public decimal Distance { get; set; }
    public decimal BaseFee { get; set; }
    public decimal TotalFee { get; set; }
    public decimal TotalPay { get; set; }
    public decimal TollFee { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal Tip { get; set; }
    public decimal SurchargeFee { get; set; }
    public string PaymentMethod { get; set; } = string.Empty;
    public string DriverName { get; set; } = string.Empty;
    public string DriverPhone { get; set; } = string.Empty;
    public string SapProfileId { get; set; } = string.Empty;
    public string CustomerPhone { get; set; } = string.Empty;
    public string PickUpAddress { get; set; } = string.Empty;
    public string DropOffAddress { get; set; } = string.Empty;
    public string CreateTime { get; set; } = string.Empty;
    public string CompletedTime { get; set; } = string.Empty;
    public string CancelBy { get; set; } = string.Empty;
    public string CancelReason { get; set; } = string.Empty;
}

public sealed record GsmArchiveCommitResult(
    int TotalProcessed,
    int InsertedCount,
    int UpdatedCount,
    int TotalArchiveCount,
    DateTime SavedAt);

public sealed record GsmExportZipResult(
    int RowCount,
    int MappedVehicleCount,
    string ExportJobId,
    string S3Key,
    DateTime FromAt,
    DateTime ToAt,
    DateTime SyncedAt);

public sealed record GsmOrderByIdSyncResult(
    bool Found,
    string OrderId,
    int CancelledDriverCount,
    int TotalCurrentCount,
    string Message,
    XanhSmTripRow? TripRow = null);
