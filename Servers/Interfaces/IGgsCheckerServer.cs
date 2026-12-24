namespace DashChecker.Servers.Interfaces;

/// <summary>
/// CRUD dữ liệu Google Sheet "Cuốc Xe Đồng Hồ (Thô)" trên vùng A2:J và sheet "GPS" trên vùng A2:H.
/// RowNumber là số dòng thật trên Google Sheet (1-based như giao diện Google Sheets).
/// </summary>
public interface IGgsCheckerServer
{
    Task<List<GgsCheckerRow>> GetsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Thêm một dòng mới bên dưới dòng cuối đang có dữ liệu trong A:J.
    /// Không tái sử dụng lỗ trống ở giữa và không ghi đè dữ liệu cũ.
    /// </summary>
    Task<int> AddAsync(
        IReadOnlyList<object?> values,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ghi nhiều dòng liên tiếp vào Google Sheet "Cuốc Xe Đồng Hồ (Thô)".
    /// Mặc định (clearFromStartRowBeforePaste = true) sẽ xóa hết dữ liệu từ dòng được dán (A2:J) trở xuống trước khi dán dữ liệu mới.
    /// Trả về dòng bắt đầu và dòng kết thúc vừa ghi.
    /// </summary>
    Task<GgsCheckerAppendResult> AddRangeAsync(
        IReadOnlyList<IReadOnlyList<object?>> rows,
        CancellationToken cancellationToken = default,
        bool clearFromStartRowBeforePaste = true);

    /// <summary>
    /// Sửa đúng vùng A:J tại một dòng cụ thể.
    /// </summary>
    Task<bool> UpdateAsync(
        int rowNumber,
        IReadOnlyList<object?> values,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Clear A:J của dòng, không xóa physical row của Google Sheet.
    /// </summary>
    Task<bool> DeleteAsync(
        int rowNumber,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ghi đè dữ liệu GPS Online vào Google Sheet (xóa từ dòng 2 vùng A2:H rồi dán dữ liệu mới).
    /// </summary>
    Task<GgsCheckerAppendResult> ReplaceGpsSheetAsync(
        IReadOnlyList<IReadOnlyList<object?>> rows,
        string spreadsheetId = "14bKnC2HOWsRxveD2vSK6G2W5KGi1wxMYMyggiYU2w9Y",
        string sheetName = "GPS",
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ghi dữ liệu Báo cáo cuốc khách vào Google Sheet 'Số Liệu Cuốc Khách' từ ô A2 (vùng A2:P, 16 cột).
    /// </summary>
    Task<GgsCheckerAppendResult> ReplaceAppTripsSheetAsync(
        IReadOnlyList<IReadOnlyList<object?>> rows,
        string spreadsheetId = "14bKnC2HOWsRxveD2vSK6G2W5KGi1wxMYMyggiYU2w9Y",
        string sheetName = "Số Liệu Cuốc Khách",
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Đẩy dữ liệu Data Current Xanh SM (vùng A2:BB - 54 cột, trong đó cột BB là Số tài) vào Google Sheet chỉ định.
    /// Kiểm tra sheet đích (tự tạo hoặc tự mở rộng đủ 54 cột), xóa toàn bộ dữ liệu cũ từ dòng A2 trở xuống trước khi đẩy.
    /// </summary>
    Task<GgsCheckerAppendResult> PushXanhSmExportSheetAsync(
        IReadOnlyList<IReadOnlyList<object?>> rows,
        string spreadsheetIdOrUrl,
        string sheetName,
        IReadOnlyList<string> headersAtoBB,
        CancellationToken cancellationToken = default);
}

public sealed class GgsCheckerRow
{
    public int RowNumber { get; init; }
    public List<object> Values { get; init; } = new();
}

public sealed record GgsCheckerAppendResult(
    int StartRow,
    int EndRow,
    int Count);
