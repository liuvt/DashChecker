using DashChecker.Extensions;
using DashChecker.Servers.Interfaces;
using DashChecker.Models;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Services;
using Google.Apis.Sheets.v4;
using Google.Apis.Sheets.v4.Data;
using Microsoft.Extensions.Options;

namespace DashChecker.Servers;

/// <summary>
/// CRUD Google Sheet "Cuốc Xe Đồng Hồ (Thô)" (vùng A2:J) và "GPS" (vùng A2:H).
/// </summary>
public sealed class GgsCheckerServer : IGgsCheckerServer, IDisposable
{
    private const int StartRow = 2;
    private const int ColumnCount = 10;
    private const string StartColumn = "A";
    private const string EndColumn = "J";

    private const int GpsColumnCount = 8;
    private const string GpsStartColumn = "A";
    private const string GpsEndColumn = "H";

    private const int AppTripColumnCount = 16;
    private const string AppTripStartColumn = "A";
    private const string AppTripEndColumn = "P";

    private readonly SheetsService _sheetsService;
    private readonly GgsDashCheckerOptions _options;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public GgsCheckerServer(
        IOptions<GgsDashCheckerOptions> ggsOptions,
        IWebHostEnvironment environment)
    {
        _options = ggsOptions.Value;
        ValidateOptions(_options);

        var credential = LoadCredential(_options, environment)
            .CreateScoped(SheetsService.Scope.Spreadsheets);

        _sheetsService = new SheetsService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = string.IsNullOrWhiteSpace(_options.ApplicationName)
                ? "DashChecker - GgsDashChecker"
                : _options.ApplicationName
        });
    }

    public async Task<List<GgsCheckerRow>> GetsAsync(
        CancellationToken cancellationToken = default)
    {
        var range = $"'{EscapeSheetName(_options.SheetName)}'!{StartColumn}{StartRow}:{EndColumn}";
        var values = await _sheetsService.ltvGetSheetValuesAsync(
            _options.SpreadsheetId, range, cancellationToken);

        var result = new List<GgsCheckerRow>();
        for (var index = 0; index < values.Count; index++)
        {
            var row = values[index];
            if (!HasAnyValue(row))
                continue;

            result.Add(new GgsCheckerRow
            {
                RowNumber = StartRow + index,
                Values = NormalizeValues(row)
            });
        }

        return result;
    }

    public async Task<int> AddAsync(
        IReadOnlyList<object?> values,
        CancellationToken cancellationToken = default)
    {
        var result = await AddRangeAsync(
            new List<IReadOnlyList<object?>> { values },
            cancellationToken,
            clearFromStartRowBeforePaste: false);
        return result.StartRow;
    }

    public async Task<GgsCheckerAppendResult> AddRangeAsync(
        IReadOnlyList<IReadOnlyList<object?>> rows,
        CancellationToken cancellationToken = default,
        bool clearFromStartRowBeforePaste = true)
    {
        ArgumentNullException.ThrowIfNull(rows);

        foreach (var row in rows)
            ValidateInput(row);

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var targetRow = clearFromStartRowBeforePaste
                ? StartRow
                : await GetNextAppendRowAsync(cancellationToken);

            var requiredLastRow = Math.Max(targetRow, targetRow + rows.Count - 1);
            var actualSheetTitle = await EnsureSheetWithHeadersAsync(
                _options.SpreadsheetId,
                _options.SheetName,
                requiredLastRow,
                [
                    "Số hiệu", "Biển số", "Bắt đầu", "Kết thúc", "KM có khách",
                    "KM rỗng", "Tổng KM", "Thành tiền", "Điểm đầu", "Điểm cuối"
                ],
                "A1:J1",
                cancellationToken);

            // Trước khi dán: Mặc định xóa toàn bộ dữ liệu Google Sheet từ dòng bắt đầu được dán (A{targetRow}:J) trở xuống.
            var clearRange = $"'{EscapeSheetName(actualSheetTitle)}'!{StartColumn}{targetRow}:{EndColumn}";
            await _sheetsService.ltvClearSheetValuesAsync(
                _options.SpreadsheetId,
                clearRange,
                cancellationToken);

            if (rows.Count == 0)
                return new GgsCheckerAppendResult(targetRow, targetRow, 0);

            var endRow = targetRow + rows.Count - 1;
            var values = rows
                .Select(row => (IList<object>)NormalizeValues(row))
                .ToList();

            var body = new ValueRange { Values = values };
            var writeRange = $"'{EscapeSheetName(actualSheetTitle)}'!{StartColumn}{targetRow}:{EndColumn}{endRow}";

            await _sheetsService.UpdateSheetValuesAsync(
                _options.SpreadsheetId, writeRange, body, cancellationToken);

            return new GgsCheckerAppendResult(targetRow, endRow, rows.Count);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<GgsCheckerAppendResult> ReplaceGpsSheetAsync(
        IReadOnlyList<IReadOnlyList<object?>> rows,
        string spreadsheetId = "14bKnC2HOWsRxveD2vSK6G2W5KGi1wxMYMyggiYU2w9Y",
        string sheetName = "GPS",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var targetSpreadsheetId = string.IsNullOrWhiteSpace(spreadsheetId)
            ? "14bKnC2HOWsRxveD2vSK6G2W5KGi1wxMYMyggiYU2w9Y"
            : spreadsheetId.Trim();
        var targetSheetName = string.IsNullOrWhiteSpace(sheetName)
            ? "GPS"
            : sheetName.Trim();

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var requiredLastRow = Math.Max(StartRow, StartRow + rows.Count - 1);
            var actualSheetTitle = await EnsureRowCapacityAsync(
                targetSpreadsheetId,
                targetSheetName,
                requiredLastRow,
                createIfMissing: true,
                cancellationToken);

            // Bước 1: Xóa toàn bộ dữ liệu từ dòng thứ 2 trở xuống trên vùng A2:H
            var clearRange = $"'{EscapeSheetName(actualSheetTitle)}'!{GpsStartColumn}{StartRow}:{GpsEndColumn}";
            await _sheetsService.ltvClearSheetValuesAsync(
                targetSpreadsheetId,
                clearRange,
                cancellationToken);

            if (rows.Count == 0)
                return new GgsCheckerAppendResult(StartRow, StartRow, 0);

            // Bước 2: Dán dữ liệu mới từ dòng thứ 2 (A2:H{endRow})
            var endRow = StartRow + rows.Count - 1;
            var values = rows
                .Select(row => (IList<object>)NormalizeValues(row, GpsColumnCount))
                .ToList();

            var body = new ValueRange { Values = values };
            var writeRange = $"'{EscapeSheetName(actualSheetTitle)}'!{GpsStartColumn}{StartRow}:{GpsEndColumn}{endRow}";

            await _sheetsService.UpdateSheetValuesAsync(
                targetSpreadsheetId,
                writeRange,
                body,
                cancellationToken);

            return new GgsCheckerAppendResult(StartRow, endRow, rows.Count);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<GgsCheckerAppendResult> PushXanhSmExportSheetAsync(
        IReadOnlyList<IReadOnlyList<object?>> rows,
        string spreadsheetIdOrUrl,
        string sheetName,
        IReadOnlyList<string> headersAtoBB,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(headersAtoBB);

        var targetSpreadsheetId = ExtractSpreadsheetId(spreadsheetIdOrUrl);
        if (string.IsNullOrWhiteSpace(targetSpreadsheetId))
            throw new InvalidOperationException("Vui lòng nhập Google Spreadsheet ID (hoặc dán link Google Sheet) hợp lệ.");

        var targetSheetName = (sheetName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(targetSheetName))
            throw new InvalidOperationException("Vui lòng nhập tên Sheet (Sheet Name) muốn Push lên Google Sheet.");

        const string exportStartCol = "A";
        var exportColumnCount = Math.Max(1, headersAtoBB.Count);
        var exportEndCol = ToColumnLetter(exportColumnCount);

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var requiredLastRow = Math.Max(StartRow, StartRow + rows.Count - 1);
            var actualSheetTitle = await EnsureSheetDimensionsAndHeaderAsync(
                targetSpreadsheetId,
                targetSheetName,
                requiredLastRow,
                exportColumnCount,
                headersAtoBB.Cast<object>().ToList(),
                $"{exportStartCol}1:{exportEndCol}1",
                cancellationToken);

            // Xóa sạch toàn bộ dữ liệu cũ từ dòng A2 trở xuống trước khi đẩy dữ liệu mới
            var clearRange = $"'{EscapeSheetName(actualSheetTitle)}'!{exportStartCol}{StartRow}:{exportEndCol}";
            await _sheetsService.ltvClearSheetValuesAsync(
                targetSpreadsheetId,
                clearRange,
                cancellationToken);

            if (rows.Count == 0)
                return new GgsCheckerAppendResult(StartRow, StartRow, 0);

            var endRow = StartRow + rows.Count - 1;
            var values = rows
                .Select(row => (IList<object>)NormalizeValues(row, exportColumnCount))
                .ToList();

            var body = new ValueRange { Values = values };
            var writeRange = $"'{EscapeSheetName(actualSheetTitle)}'!{exportStartCol}{StartRow}:{exportEndCol}{endRow}";

            await _sheetsService.UpdateSheetValuesAsync(
                targetSpreadsheetId,
                writeRange,
                body,
                cancellationToken);

            return new GgsCheckerAppendResult(StartRow, endRow, rows.Count);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static string ExtractSpreadsheetId(string? rawIdOrUrl)
    {
        if (string.IsNullOrWhiteSpace(rawIdOrUrl))
            return string.Empty;

        var trimmed = rawIdOrUrl.Trim();
        var match = System.Text.RegularExpressions.Regex.Match(
            trimmed,
            @"/spreadsheets/d/([a-zA-Z0-9-_]+)");

        return match.Success ? match.Groups[1].Value : trimmed;
    }

    private async Task<string> EnsureSheetDimensionsAndHeaderAsync(
        string spreadsheetId,
        string sheetName,
        int requiredLastRow,
        int requiredColumnCount,
        IList<object> headers,
        string headerRange,
        CancellationToken cancellationToken)
    {
        var get = _sheetsService.Spreadsheets.Get(spreadsheetId);
        get.Fields = "sheets.properties(sheetId,title,gridProperties.rowCount,gridProperties.columnCount)";
        var spreadsheet = await get.ExecuteAsync(cancellationToken);

        var sheet = spreadsheet.Sheets?.FirstOrDefault(x =>
            string.Equals(x.Properties?.Title, sheetName, StringComparison.OrdinalIgnoreCase));

        if (sheet is null)
        {
            var addSheetBatch = new BatchUpdateSpreadsheetRequest
            {
                Requests = new List<Request>
                {
                    new()
                    {
                        AddSheet = new AddSheetRequest
                        {
                            Properties = new SheetProperties
                            {
                                Title = sheetName,
                                GridProperties = new GridProperties
                                {
                                    RowCount = Math.Max(1000, requiredLastRow + 100),
                                    ColumnCount = Math.Max(26, requiredColumnCount)
                                }
                            }
                        }
                    }
                }
            };

            await _sheetsService.Spreadsheets.BatchUpdate(addSheetBatch, spreadsheetId)
                .ExecuteAsync(cancellationToken);

            var headerBody = new ValueRange { Values = new List<IList<object>> { headers } };
            await _sheetsService.UpdateSheetValuesAsync(
                spreadsheetId,
                $"'{EscapeSheetName(sheetName)}'!{headerRange}",
                headerBody,
                cancellationToken);

            return sheetName;
        }

        if (sheet.Properties?.SheetId is not int sheetId)
            throw new InvalidOperationException($"Không tìm thấy Sheet '{sheetName}'.");

        var actualTitle = sheet.Properties.Title ?? sheetName;
        var currentRowCount = sheet.Properties.GridProperties?.RowCount ?? 0;
        var currentColCount = sheet.Properties.GridProperties?.ColumnCount ?? 0;

        var requests = new List<Request>();
        if (requiredLastRow > currentRowCount)
        {
            requests.Add(new Request
            {
                AppendDimension = new AppendDimensionRequest
                {
                    SheetId = sheetId,
                    Dimension = "ROWS",
                    Length = requiredLastRow - currentRowCount
                }
            });
        }

        if (requiredColumnCount > currentColCount)
        {
            requests.Add(new Request
            {
                AppendDimension = new AppendDimensionRequest
                {
                    SheetId = sheetId,
                    Dimension = "COLUMNS",
                    Length = requiredColumnCount - currentColCount
                }
            });
        }

        if (requests.Count > 0)
        {
            await _sheetsService.Spreadsheets.BatchUpdate(
                    new BatchUpdateSpreadsheetRequest { Requests = requests },
                    spreadsheetId)
                .ExecuteAsync(cancellationToken);
        }

        // Nếu dòng 1 của sheet đang trống hoặc chưa có cột BB ("Số tài"), điền tiêu đề chuẩn A1:BB1
        var existingHeader = await _sheetsService.ltvGetSheetValuesAsync(
            spreadsheetId,
            $"'{EscapeSheetName(actualTitle)}'!{headerRange}",
            cancellationToken);

        if (existingHeader.Count == 0 || !HasAnyValue(existingHeader[0]))
        {
            var headerBody = new ValueRange { Values = new List<IList<object>> { headers } };
            await _sheetsService.UpdateSheetValuesAsync(
                spreadsheetId,
                $"'{EscapeSheetName(actualTitle)}'!{headerRange}",
                headerBody,
                cancellationToken);
        }
        else if (existingHeader[0].Count < requiredColumnCount)
        {
            var lastCol = ToColumnLetter(requiredColumnCount);
            var lastHeader = new ValueRange { Values = new List<IList<object>> { new List<object> { headers[^1] } } };
            await _sheetsService.UpdateSheetValuesAsync(
                spreadsheetId,
                $"'{EscapeSheetName(actualTitle)}'!{lastCol}1:{lastCol}1",
                lastHeader,
                cancellationToken);
        }

        return actualTitle;
    }

    private static string ToColumnLetter(int columnNumber)
    {
        var dividend = columnNumber;
        var columnName = string.Empty;
        while (dividend > 0)
        {
            var modulo = (dividend - 1) % 26;
            columnName = Convert.ToChar('A' + modulo) + columnName;
            dividend = (dividend - modulo) / 26;
        }
        return string.IsNullOrEmpty(columnName) ? "A" : columnName;
    }

    public async Task<GgsCheckerAppendResult> ReplaceAppTripsSheetAsync(
        IReadOnlyList<IReadOnlyList<object?>> rows,
        string spreadsheetId = "14bKnC2HOWsRxveD2vSK6G2W5KGi1wxMYMyggiYU2w9Y",
        string sheetName = "Số Liệu Cuốc Khách",
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var targetSpreadsheetId = string.IsNullOrWhiteSpace(spreadsheetId)
            ? "14bKnC2HOWsRxveD2vSK6G2W5KGi1wxMYMyggiYU2w9Y"
            : spreadsheetId.Trim();
        var targetSheetName = string.IsNullOrWhiteSpace(sheetName)
            ? "Số Liệu Cuốc Khách"
            : sheetName.Trim();

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var requiredLastRow = Math.Max(StartRow, StartRow + rows.Count - 1);
            var actualSheetTitle = await EnsureSheetWithHeadersAsync(
                targetSpreadsheetId,
                targetSheetName,
                requiredLastRow,
                [
                    "Số tài", "Biển số", "App User", "Bắt đầu", "Kết thúc",
                    "KM khách", "KM rỗng", "Tổng KM", "Chờ (phút)", "Phí chờ",
                    "Cước", "Thực thu", "Trip ID", "Điểm đầu", "Điểm cuối", "Thời gian tạo"
                ],
                "A1:P1",
                cancellationToken);

            var clearRange = $"'{EscapeSheetName(actualSheetTitle)}'!{AppTripStartColumn}{StartRow}:{AppTripEndColumn}";
            await _sheetsService.ltvClearSheetValuesAsync(
                targetSpreadsheetId,
                clearRange,
                cancellationToken);

            if (rows.Count == 0)
                return new GgsCheckerAppendResult(StartRow, StartRow, 0);

            var endRow = StartRow + rows.Count - 1;
            var values = rows
                .Select(row => (IList<object>)NormalizeValues(row, AppTripColumnCount))
                .ToList();

            var body = new ValueRange { Values = values };
            var writeRange = $"'{EscapeSheetName(actualSheetTitle)}'!{AppTripStartColumn}{StartRow}:{AppTripEndColumn}{endRow}";

            await _sheetsService.UpdateSheetValuesAsync(
                targetSpreadsheetId,
                writeRange,
                body,
                cancellationToken);

            return new GgsCheckerAppendResult(StartRow, endRow, rows.Count);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> UpdateAsync(
        int rowNumber,
        IReadOnlyList<object?> values,
        CancellationToken cancellationToken = default)
    {
        ValidateRowNumber(rowNumber);
        ValidateInput(values);

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            if (!await RowHasDataAsync(rowNumber, cancellationToken))
                return false;

            var body = new ValueRange
            {
                Values = new List<IList<object>> { NormalizeValues(values) }
            };

            var range = $"'{EscapeSheetName(_options.SheetName)}'!{StartColumn}{rowNumber}:{EndColumn}{rowNumber}";
            await _sheetsService.UpdateSheetValuesAsync(
                _options.SpreadsheetId, range, body, cancellationToken);

            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> DeleteAsync(
        int rowNumber,
        CancellationToken cancellationToken = default)
    {
        ValidateRowNumber(rowNumber);

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            if (!await RowHasDataAsync(rowNumber, cancellationToken))
                return false;

            var range = $"'{EscapeSheetName(_options.SheetName)}'!{StartColumn}{rowNumber}:{EndColumn}{rowNumber}";
            await _sheetsService.ltvClearSheetValuesAsync(
                _options.SpreadsheetId, range, cancellationToken);

            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<string> EnsureRowCapacityAsync(
        string spreadsheetId,
        string sheetName,
        int requiredLastRow,
        bool createIfMissing,
        CancellationToken cancellationToken)
    {
        var get = _sheetsService.Spreadsheets.Get(spreadsheetId);
        get.Fields = "sheets.properties(sheetId,title,gridProperties.rowCount)";
        var spreadsheet = await get.ExecuteAsync(cancellationToken);

        var sheet = spreadsheet.Sheets?.FirstOrDefault(x =>
            string.Equals(x.Properties?.Title, sheetName, StringComparison.OrdinalIgnoreCase));

        if (sheet is null)
        {
            if (!createIfMissing)
                throw new InvalidOperationException($"Không tìm thấy Sheet '{sheetName}'.");

            var addSheetBatch = new BatchUpdateSpreadsheetRequest
            {
                Requests = new List<Request>
                {
                    new()
                    {
                        AddSheet = new AddSheetRequest
                        {
                            Properties = new SheetProperties
                            {
                                Title = sheetName,
                                GridProperties = new GridProperties
                                {
                                    RowCount = Math.Max(1000, requiredLastRow + 100),
                                    ColumnCount = 26
                                }
                            }
                        }
                    }
                }
            };

            await _sheetsService.Spreadsheets.BatchUpdate(addSheetBatch, spreadsheetId)
                .ExecuteAsync(cancellationToken);

            var headerBody = new ValueRange
            {
                Values = new List<IList<object>>
                {
                    new List<object>
                    {
                        "Vehicle ID", "Biển số", "Số tài", "Vehicle Code",
                        "Tín hiệu GPS", "Thời gian tạo", "GPS Date", "Update Date"
                    }
                }
            };

            await _sheetsService.UpdateSheetValuesAsync(
                spreadsheetId,
                $"'{EscapeSheetName(sheetName)}'!A1:H1",
                headerBody,
                cancellationToken);

            return sheetName;
        }

        if (sheet.Properties?.SheetId is not int sheetId)
            throw new InvalidOperationException($"Không tìm thấy Sheet '{sheetName}'.");

        var actualTitle = sheet.Properties.Title ?? sheetName;
        var currentRowCount = sheet.Properties.GridProperties?.RowCount ?? 0;
        if (requiredLastRow <= currentRowCount)
            return actualTitle;

        var body = new BatchUpdateSpreadsheetRequest
        {
            Requests = new List<Request>
            {
                new()
                {
                    AppendDimension = new AppendDimensionRequest
                    {
                        SheetId = sheetId,
                        Dimension = "ROWS",
                        Length = requiredLastRow - currentRowCount
                    }
                }
            }
        };

        await _sheetsService.Spreadsheets.BatchUpdate(body, spreadsheetId)
            .ExecuteAsync(cancellationToken);

        return actualTitle;
    }

    private async Task<string> EnsureSheetWithHeadersAsync(
        string spreadsheetId,
        string sheetName,
        int requiredLastRow,
        IList<object> headers,
        string headerRange,
        CancellationToken cancellationToken)
    {
        var get = _sheetsService.Spreadsheets.Get(spreadsheetId);
        get.Fields = "sheets.properties(sheetId,title,gridProperties.rowCount)";
        var spreadsheet = await get.ExecuteAsync(cancellationToken);

        var sheet = spreadsheet.Sheets?.FirstOrDefault(x =>
            string.Equals(x.Properties?.Title, sheetName, StringComparison.OrdinalIgnoreCase));

        if (sheet is null)
        {
            var addSheetBatch = new BatchUpdateSpreadsheetRequest
            {
                Requests = new List<Request>
                {
                    new()
                    {
                        AddSheet = new AddSheetRequest
                        {
                            Properties = new SheetProperties
                            {
                                Title = sheetName,
                                GridProperties = new GridProperties
                                {
                                    RowCount = Math.Max(1000, requiredLastRow + 100),
                                    ColumnCount = 26
                                }
                            }
                        }
                    }
                }
            };

            await _sheetsService.Spreadsheets.BatchUpdate(addSheetBatch, spreadsheetId)
                .ExecuteAsync(cancellationToken);

            var headerBody = new ValueRange
            {
                Values = new List<IList<object>> { headers }
            };

            await _sheetsService.UpdateSheetValuesAsync(
                spreadsheetId,
                $"'{EscapeSheetName(sheetName)}'!{headerRange}",
                headerBody,
                cancellationToken);

            return sheetName;
        }

        if (sheet.Properties?.SheetId is not int sheetId)
            throw new InvalidOperationException($"Không tìm thấy Sheet '{sheetName}'.");

        var actualTitle = sheet.Properties.Title ?? sheetName;
        var currentRowCount = sheet.Properties.GridProperties?.RowCount ?? 0;
        if (requiredLastRow <= currentRowCount)
            return actualTitle;

        var body = new BatchUpdateSpreadsheetRequest
        {
            Requests = new List<Request>
            {
                new()
                {
                    AppendDimension = new AppendDimensionRequest
                    {
                        SheetId = sheetId,
                        Dimension = "ROWS",
                        Length = requiredLastRow - currentRowCount
                    }
                }
            }
        };

        await _sheetsService.Spreadsheets.BatchUpdate(body, spreadsheetId)
            .ExecuteAsync(cancellationToken);

        return actualTitle;
    }

    private async Task<int> GetNextAppendRowAsync(CancellationToken cancellationToken)
    {
        var range = $"'{EscapeSheetName(_options.SheetName)}'!{StartColumn}{StartRow}:{EndColumn}";
        var values = await GetValuesIncludingFormulasAsync(range, cancellationToken);

        for (var index = values.Count - 1; index >= 0; index--)
        {
            if (HasAnyValue(values[index]))
                return StartRow + index + 1;
        }

        return StartRow;
    }

    private async Task<bool> RowHasDataAsync(
        int rowNumber,
        CancellationToken cancellationToken)
        => await RangeHasDataAsync(rowNumber, rowNumber, cancellationToken);

    private async Task<bool> RangeHasDataAsync(
        int startRow,
        int endRow,
        CancellationToken cancellationToken)
    {
        var range = $"'{EscapeSheetName(_options.SheetName)}'!{StartColumn}{startRow}:{EndColumn}{endRow}";
        var values = await GetValuesIncludingFormulasAsync(range, cancellationToken);
        return values.Any(HasAnyValue);
    }

    private async Task<IList<IList<object>>> GetValuesIncludingFormulasAsync(
        string range,
        CancellationToken cancellationToken)
    {
        var request = _sheetsService.Spreadsheets.Values.Get(_options.SpreadsheetId, range);
        request.ValueRenderOption =
            SpreadsheetsResource.ValuesResource.GetRequest.ValueRenderOptionEnum.FORMULA;

        var response = await request.ExecuteAsync(cancellationToken);
        return response.Values ?? new List<IList<object>>();
    }

    private static void ValidateOptions(GgsDashCheckerOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.SpreadsheetId))
            throw new InvalidOperationException("Chưa cấu hình GgsDashChecker:SpreadsheetId.");

        if (string.IsNullOrWhiteSpace(options.SheetName))
            throw new InvalidOperationException("Chưa cấu hình GgsDashChecker:SheetName.");
    }

    private static GoogleCredential LoadCredential(
        GgsDashCheckerOptions options,
        IWebHostEnvironment environment)
    {
        if (!string.IsNullOrWhiteSpace(options.ServiceAccountJson))
            return GoogleCredential.FromJson(options.ServiceAccountJson);

        if (!string.IsNullOrWhiteSpace(options.ServiceAccountJsonPath))
        {
            var configuredPath = options.ServiceAccountJsonPath.Trim();
            var path = Path.IsPathRooted(configuredPath)
                ? configuredPath
                : Path.GetFullPath(Path.Combine(environment.ContentRootPath, configuredPath));

            if (File.Exists(path))
                return GoogleCredential.FromFile(path);

            throw new FileNotFoundException(
                $"Không tìm thấy Google Service Account JSON tại: {path}", path);
        }

        // Fallback theo project mẫu Servers.zip.
        var legacyNames = new[]
        {
            Path.Combine(environment.ContentRootPath, "ltvggsheetaccount.json"),
            Path.Combine(AppContext.BaseDirectory, "ltvggsheetaccount.json")
        };

        var legacyPath = legacyNames.FirstOrDefault(File.Exists);
        if (legacyPath is not null)
            return GoogleCredential.FromFile(legacyPath);

        throw new InvalidOperationException(
            "Chưa cấu hình Service Account cho Google Sheet. " +
            "Hãy cấu hình GgsDashChecker:ServiceAccountJsonPath/ServiceAccountJson " +
            "hoặc đặt file ltvggsheetaccount.json trong thư mục ứng dụng.");
    }

    private static bool HasAnyValue(IList<object>? row)
        => row is not null && row.Any(value =>
            value is not null && !string.IsNullOrWhiteSpace(value.ToString()));

    private static List<object> NormalizeValues(IEnumerable<object?> values, int targetColumnCount = ColumnCount)
    {
        var normalized = values
            .Take(targetColumnCount)
            .Select(value => value ?? string.Empty)
            .Cast<object>()
            .ToList();

        while (normalized.Count < targetColumnCount)
            normalized.Add(string.Empty);

        return normalized;
    }

    private static void ValidateInput(IReadOnlyList<object?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count != ColumnCount)
        {
            throw new ArgumentException(
                $"Cuốc Xe Đồng Hồ (Thô) yêu cầu đúng {ColumnCount} giá trị tương ứng A:J.",
                nameof(values));
        }
    }

    private static void ValidateRowNumber(int rowNumber)
    {
        if (rowNumber < StartRow)
            throw new ArgumentOutOfRangeException(nameof(rowNumber), "Chỉ được thao tác từ dòng 2 trở xuống.");
    }

    private static string EscapeSheetName(string name) => name.Replace("'", "''");

    public void Dispose()
    {
        _writeLock.Dispose();
        _sheetsService.Dispose();
    }
}
