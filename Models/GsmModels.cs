namespace DashChecker.Models;

public sealed class GsmConfigInputModel
{
    public string AccountName { get; set; } = "Xanh SM Admin (Nam Thắng Nhượng Quyền)";
    public string Email { get; set; } = "cskh.ntst@namthanggroup.vn";
    public string Password { get; set; } = "o9M%i6H[";
    public string PartnerId { get; set; } = "468924b5-2f17-4173-8995-52a1abf9a114";
    public string AccessToken { get; set; } = string.Empty;
    public string OtpCode { get; set; } = string.Empty;
}

public sealed record GsmApiActionResult(
    bool Success,
    int StatusCode,
    string Message,
    string? AccessToken = null);

public sealed record GsmSyncResult(
    int TransactionsCount,
    int OrdersCount,
    int CancelOrdersCount,
    DateTime FromAt,
    DateTime ToAt,
    DateTime SyncedAt);
