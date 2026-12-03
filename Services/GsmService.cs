using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DashChecker.Data;
using DashChecker.Entities;
using DashChecker.Models;
using Microsoft.EntityFrameworkCore;

namespace DashChecker.Services;

/// <summary>
/// Dịch vụ tích hợp dự án Apps Script CheckerGSM (Xanh SM Admin Portal - admin-api.vn.gsm-api.net) vào DashChecker:
/// 1. Quản lý Login/Config đơn giản (Send OTP / Verify OTP / Direct Login / Bearer Token) lưu trực tiếp vào Quản lý Liên kết (GsmLinkConfigs).
///    Nếu đã có thông tin kết nối trong Quản lý Liên kết thì tái sử dụng ngay, không cần add lại.
/// 2. Cho phép chọn khoảng thời gian lấy cuốc linh hoạt tối đa không quá 30 ngày.
/// 3. Thay vì ghi lên Google Sheet (Orders, CancelOrders, Transactions), lưu trực tiếp vào các bảng SQLite cục bộ
///    (GsmOrders, GsmCancelOrders, GsmTransactions) và đồng bộ sang các bảng điều hướng tại /app-management.
/// </summary>
public sealed class GsmService
{
    public const int MaxAllowedDays = 30;
    public const string DefaultPartnerId = "468924b5-2f17-4173-8995-52a1abf9a114";
    public const string DefaultBaseUrl = "https://admin-api.vn.gsm-api.net";
    public const string DefaultOriginUrl = "https://admin-customer.xanhsm.com";

    private static readonly HttpClient Http = CreateHttpClient();

    private readonly IDbContextFactory<LocalDbContext> _dbFactory;
    private readonly SkySoftLinkService _linkService;
    private readonly ILogger<GsmService> _logger;

    private GsmLinkConfig? _cachedConfig;

    public event Action? AuthChanged;
    public event Action<string>? ProgressChanged;
    public event Action? LocalDataChanged;

    public bool HasSavedConfig =>
        _cachedConfig is not null &&
        !string.IsNullOrWhiteSpace(_cachedConfig.Email) &&
        !string.IsNullOrWhiteSpace(_cachedConfig.PartnerId);

    public bool IsConnected =>
        _cachedConfig is not null &&
        _cachedConfig.IsConnected &&
        !string.IsNullOrWhiteSpace(_cachedConfig.AccessToken);

    public string ConnectedEmail => _cachedConfig?.Email ?? "cskh.ntst@namthanggroup.vn";
    public string PartnerId => _cachedConfig?.PartnerId ?? DefaultPartnerId;
    public string AccessToken => _cachedConfig?.AccessToken ?? string.Empty;
    public DateTime? LastConnectedAt => _cachedConfig?.LastConnectedAt;
    public string StatusMessage => _cachedConfig?.LastStatusMessage ?? "Chưa cấu hình liên kết GSM";

    public GsmService(
        IDbContextFactory<LocalDbContext> dbFactory,
        SkySoftLinkService linkService,
        ILogger<GsmService> logger)
    {
        _dbFactory = dbFactory;
        _linkService = linkService;
        _logger = logger;
        _ = LoadOrSeedConfigAsync();
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(3)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        return client;
    }

    private void ReportProgress(string message) => ProgressChanged?.Invoke(message);

    // ========================= 1. QUẢN LÝ LOGIN / CONFIG TRONG LIÊN KẾT =========================

    public async Task<GsmLinkConfig> LoadOrSeedConfigAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var config = await db.GsmLinkConfigs.OrderBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);
        if (config is null)
        {
            config = new GsmLinkConfig
            {
                AccountName = "Xanh SM Admin (Nam Thắng Nhượng Quyền)",
                Email = "cskh.ntst@namthanggroup.vn",
                Password = "o9M%i6H[",
                PartnerId = DefaultPartnerId,
                AccessToken = string.Empty,
                BaseUrl = DefaultBaseUrl,
                OriginUrl = DefaultOriginUrl,
                IsConnected = false,
                LastStatusMessage = "Đã tạo sẵn thông tin cấu hình GSM mặc định (Chờ lấy OTP hoặc dán Bearer Token)",
                UpdatedAt = VietnamClock.Now
            };
            db.GsmLinkConfigs.Add(config);
            await db.SaveChangesAsync(cancellationToken);
        }

        _cachedConfig = config;
        AuthChanged?.Invoke();
        return config;
    }

    public async Task<GsmLinkConfig> SaveConfigAsync(
        GsmConfigInputModel input,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var config = await db.GsmLinkConfigs.OrderBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);
        var now = VietnamClock.Now;

        if (config is null)
        {
            config = new GsmLinkConfig { UpdatedAt = now };
            db.GsmLinkConfigs.Add(config);
        }

        config.AccountName = string.IsNullOrWhiteSpace(input.AccountName)
            ? "Xanh SM Admin (Nam Thắng Nhượng Quyền)"
            : input.AccountName.Trim();
        config.Email = (input.Email ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(input.Password))
            config.Password = input.Password;
        config.PartnerId = string.IsNullOrWhiteSpace(input.PartnerId)
            ? DefaultPartnerId
            : input.PartnerId.Trim();

        if (!string.IsNullOrWhiteSpace(input.AccessToken))
        {
            config.AccessToken = NormalizeBearerToken(input.AccessToken);
            config.IsConnected = true;
            config.LastConnectedAt = now;
            config.LastStatusMessage = $"Đã lưu Bearer Token & kết nối GSM ({config.Email}) lúc {now:HH:mm:ss}";
        }
        else
        {
            config.LastStatusMessage = config.IsConnected && !string.IsNullOrWhiteSpace(config.AccessToken)
                ? $"Đã cập nhật cấu hình ({config.Email}) · Đang giữ phiên Token"
                : $"Đã lưu cấu hình ({config.Email}) · Chưa có Bearer Token";
        }

        config.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        _cachedConfig = config;
        AuthChanged?.Invoke();
        return config;
    }

    public async Task<GsmApiActionResult> SendOtpAsync(
        string email,
        string password,
        string? partnerId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
            return new GsmApiActionResult(false, 400, "Vui lòng nhập Email và Password tài khoản Xanh SM Admin.");

        await SaveConfigAsync(new GsmConfigInputModel
        {
            Email = email.Trim(),
            Password = password,
            PartnerId = string.IsNullOrWhiteSpace(partnerId) ? PartnerId : partnerId.Trim()
        }, cancellationToken);

        var url = $"{DefaultBaseUrl}/auth/v1/public/admin/login/otp/send";
        var payload = new
        {
            email = email.Trim(),
            password,
            platform = "website",
            aud = "admin_portal"
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.TryAddWithoutValidation("Origin", DefaultOriginUrl);
        req.Headers.TryAddWithoutValidation("Referer", DefaultOriginUrl + "/");

        using var res = await Http.SendAsync(req, cancellationToken);
        var body = await res.Content.ReadAsStringAsync(cancellationToken);
        var code = (int)res.StatusCode;

        if (res.IsSuccessStatusCode)
        {
            return new GsmApiActionResult(true, code, $"Đã gửi mã OTP tới email {email.Trim()}. Vui lòng nhập mã OTP 6 số để xác thực.");
        }

        return new GsmApiActionResult(false, code, $"Gửi OTP thất bại (HTTP {code}): {Truncate(body, 300)}");
    }

    public async Task<GsmApiActionResult> VerifyOtpAndConnectAsync(
        string email,
        string otp,
        string? password = null,
        string? partnerId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(otp))
            return new GsmApiActionResult(false, 400, "Vui lòng nhập Email và mã OTP 6 số.");

        var url = $"{DefaultBaseUrl}/auth/v1/public/admin/login/otp/verify";
        var payload = new
        {
            email = email.Trim(),
            otp = otp.Trim(),
            platform = "website",
            aud = "admin_portal"
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.TryAddWithoutValidation("Origin", DefaultOriginUrl);
        req.Headers.TryAddWithoutValidation("Referer", DefaultOriginUrl + "/");

        using var res = await Http.SendAsync(req, cancellationToken);
        var body = await res.Content.ReadAsStringAsync(cancellationToken);
        var code = (int)res.StatusCode;

        if (!res.IsSuccessStatusCode)
            return new GsmApiActionResult(false, code, $"Xác thực OTP thất bại (HTTP {code}): {Truncate(body, 300)}");

        var token = ExtractAccessTokenFromJson(body);
        if (string.IsNullOrWhiteSpace(token))
            return new GsmApiActionResult(false, code, $"Xác thực OTP không trả về access_token: {Truncate(body, 300)}");

        var bearer = NormalizeBearerToken(token);
        await SaveConfigAsync(new GsmConfigInputModel
        {
            Email = email.Trim(),
            Password = password ?? _cachedConfig?.Password ?? string.Empty,
            PartnerId = string.IsNullOrWhiteSpace(partnerId) ? PartnerId : partnerId.Trim(),
            AccessToken = bearer
        }, cancellationToken);

        return new GsmApiActionResult(true, code, $"Đăng nhập & lưu kết nối GSM ({email.Trim()}) vào Quản lý Liên kết thành công!", bearer);
    }

    public async Task<GsmApiActionResult> DirectLoginAndConnectAsync(
        string email,
        string password,
        string? partnerId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
            return new GsmApiActionResult(false, 400, "Vui lòng nhập Email và Password.");

        var url = $"{DefaultBaseUrl}/auth/v1/public/admin/login";
        var payload = new
        {
            email = email.Trim(),
            password,
            platform = "website"
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.TryAddWithoutValidation("Origin", DefaultOriginUrl);
        req.Headers.TryAddWithoutValidation("Referer", DefaultOriginUrl + "/");

        using var res = await Http.SendAsync(req, cancellationToken);
        var body = await res.Content.ReadAsStringAsync(cancellationToken);
        var code = (int)res.StatusCode;

        if (!res.IsSuccessStatusCode)
            return new GsmApiActionResult(false, code, $"Đăng nhập trực tiếp thất bại (HTTP {code}). Hãy sử dụng Gửi OTP hoặc dán Bearer Token. Chi tiết: {Truncate(body, 250)}");

        var token = ExtractAccessTokenFromJson(body);
        if (string.IsNullOrWhiteSpace(token))
            return new GsmApiActionResult(false, code, $"API yêu cầu xác thực OTP. Vui lòng bấm 'Gửi OTP' để nhận mã xác thực.");

        var bearer = NormalizeBearerToken(token);
        await SaveConfigAsync(new GsmConfigInputModel
        {
            Email = email.Trim(),
            Password = password,
            PartnerId = string.IsNullOrWhiteSpace(partnerId) ? PartnerId : partnerId.Trim(),
            AccessToken = bearer
        }, cancellationToken);

        return new GsmApiActionResult(true, code, $"Đăng nhập trực tiếp & lưu kết nối GSM ({email.Trim()}) thành công!", bearer);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var config = await db.GsmLinkConfigs.OrderBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);
        if (config is not null)
        {
            config.AccessToken = string.Empty;
            config.IsConnected = false;
            config.LastStatusMessage = $"Đã xóa Token / ngắt kết nối lúc {VietnamClock.Now:HH:mm:ss}";
            config.UpdatedAt = VietnamClock.Now;
            await db.SaveChangesAsync(cancellationToken);
            _cachedConfig = config;
        }
        AuthChanged?.Invoke();
    }

    private static string NormalizeBearerToken(string raw)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return string.Empty;
        return trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? "Bearer " + trimmed[7..].Trim()
            : $"Bearer {trimmed}";
    }

    private static string? ExtractAccessTokenFromJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                if (TryGetString(data, "access_token", out var t1)) return t1;
                if (TryGetString(data, "token", out var t2)) return t2;
                if (TryGetString(data, "accessToken", out var t3)) return t3;
            }
            if (TryGetString(root, "access_token", out var r1)) return r1;
            if (TryGetString(root, "token", out var r2)) return r2;
            if (TryGetString(root, "accessToken", out var r3)) return r3;
        }
        catch
        {
            // Ignore parse errors
        }
        return null;
    }

    // ========================= 2. KIỂM TRA ĐIỀU KIỆN THỜI GIAN (TỐI ĐA 30 NGÀY) =========================

    public static void ValidateDateRange(DateTime startTime, DateTime endTime)
    {
        if (endTime <= startTime)
        {
            throw new InvalidOperationException("Thời điểm kết thúc phải lớn hơn thời điểm bắt đầu.");
        }

        var totalDays = (endTime - startTime).TotalDays;
        if (totalDays > MaxAllowedDays + 0.001)
        {
            throw new InvalidOperationException(
                $"Khoảng thời gian lấy cuốc GSM tối đa không quá {MaxAllowedDays} ngày (khoảng đang chọn: {totalDays:N1} ngày). Vui lòng chọn lại!");
        }
    }

    private async Task<(string BearerToken, string PartnerId)> EnsureConnectedConfigAsync(CancellationToken cancellationToken)
    {
        var config = _cachedConfig ?? await LoadOrSeedConfigAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(config.AccessToken))
        {
            throw new InvalidOperationException(
                "Tài khoản CheckerGSM (Xanh SM Admin) chưa có Bearer Token kết nối. Vui lòng xác thực OTP hoặc dán Bearer Token tại mục Quản lý Liên kết (hoặc khung cấu hình bên dưới).");
        }

        var partnerId = string.IsNullOrWhiteSpace(config.PartnerId) ? DefaultPartnerId : config.PartnerId.Trim();
        return (NormalizeBearerToken(config.AccessToken), partnerId);
    }

    // ========================= 3. GỌI API GSM & LƯU VÀO DATABASE SQLITE CỤC BỘ =========================

    /// <summary>
    /// Chạy đồng bộ toàn bộ:
    /// 0. Gọi Bảng định vị GPS tổng từ tất cả các tài khoản liên kết SkySoft để lấy danh sách Biển số -> Số Tài chuẩn nhất.
    /// 1. Transactions -> 2. Orders -> 3. CancelOrders vào SQLite cục bộ.
    /// </summary>
    public async Task<GsmSyncResult> SyncAllToLocalSqliteAsync(
        DateTime startTime,
        DateTime endTime,
        CancellationToken cancellationToken = default)
    {
        ValidateDateRange(startTime, endTime);

        ReportProgress("[0/3] Đang gọi Bảng định vị GPS Tổng từ tất cả tài khoản liên kết để chuẩn bị map Biển số → Số Tài...");
        await EnsureMasterGpsTableReadyAsync(forceRefreshFromApi: true, cancellationToken);

        ReportProgress("[1/3] Đang tải Giao dịch Tip (Transactions) từ GSM API → Lưu SQLite...");
        var transactions = await FetchAndSaveTransactionsAsync(startTime, endTime, cancellationToken);

        ReportProgress("[2/3] Đang tải Đơn hoàn thành / Đang xử lý (Orders) từ GSM API → Map Biển số GPS sang Số Tài & Tip → Lưu SQLite...");
        var orders = await FetchAndSaveOrdersAsync(startTime, endTime, cancellationToken);

        ReportProgress("[3/3] Đang tải Đơn hủy (CancelOrders) từ GSM API → Map Biển số GPS sang Số Tài → Lưu SQLite...");
        var cancelOrders = await FetchAndSaveCancelOrdersAsync(startTime, endTime, cancellationToken);

        return new GsmSyncResult(
            transactions.Count,
            orders.Count,
            cancelOrders.Count,
            startTime,
            endTime,
            VietnamClock.Now);
    }

    /// <summary>
    /// 1. TRANSACTION.gs: Lấy danh sách giao dịch Tip (wallet_type=gsm_driver, type=tips) và lưu vào bảng SQLite GsmTransactions.
    /// </summary>
    public async Task<List<GsmTransactionRecord>> FetchAndSaveTransactionsAsync(
        DateTime startTime,
        DateTime endTime,
        CancellationToken cancellationToken = default)
    {
        ValidateDateRange(startTime, endTime);
        var (token, _) = await EnsureConnectedConfigAsync(cancellationToken);

        var fromTs = ToVietnamUnixSeconds(startTime);
        var toTs = ToVietnamUnixSeconds(endTime);
        const int limit = 100;
        var page = 1;
        var rawItems = new List<(string OrderId, decimal Amount, long CreatedAtUnix)>();

        while (!cancellationToken.IsCancellationRequested)
        {
            ReportProgress($"Đang tải GSM Transactions (Tip) - trang {page}...");
            var url =
                $"{DefaultBaseUrl}/wallet/v1/public/api/admin/transaction" +
                $"?wallet_type=gsm_driver&country_code=VNM&end_date={toTs}&start_date={fromTs}&status=success&type=tips&limit={limit}&page={page}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            req.Headers.TryAddWithoutValidation("Authorization", token);
            req.Headers.TryAddWithoutValidation("Origin", DefaultOriginUrl);
            req.Headers.TryAddWithoutValidation("Referer", DefaultOriginUrl + "/");

            using var res = await Http.SendAsync(req, cancellationToken);
            var body = await res.Content.ReadAsStringAsync(cancellationToken);
            if (!res.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"Lỗi gọi GSM Transactions HTTP {(int)res.StatusCode}: {Truncate(body, 300)}");
            }

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var dataArr) || dataArr.ValueKind != JsonValueKind.Array)
                break;

            var countInPage = 0;
            foreach (var item in dataArr.EnumerateArray())
            {
                countInPage++;
                var orderId = GetJsonString(item, "order_id");
                var amount = GetJsonDecimal(item, "amount");
                var createdUnix = GetJsonLong(item, "created_at");
                rawItems.Add((orderId, amount, createdUnix));
            }

            if (countInPage < limit)
                break;

            page++;
        }

        var now = VietnamClock.Now;
        var dayStart = now.Date;
        var dayEnd = dayStart.AddDays(1);

        var deduped = rawItems
            .GroupBy(x => $"{x.OrderId}|{x.CreatedAtUnix}", StringComparer.OrdinalIgnoreCase)
            .Select((g, i) =>
            {
                var x = g.Last();
                return new GsmTransactionRecord
                {
                    RowOrder = i + 1,
                    OrderId = x.OrderId,
                    Amount = x.Amount,
                    TransactionTime = FromUnixSecondsToVietnamText(x.CreatedAtUnix),
                    FromDate = startTime,
                    ToDate = endTime,
                    CreatedAt = now
                };
            })
            .ToList();

        var incomingOrderIds = deduped
            .Select(x => x.OrderId)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

            // Kiểm tra ngày tạo & mã đơn nguồn: nếu chạy 2 lần thì xóa/cập nhật lại chứ không lưu chồng
            await db.GsmTransactions
                .Where(x => (x.CreatedAt >= dayStart && x.CreatedAt < dayEnd) ||
                            (incomingOrderIds.Count > 0 && incomingOrderIds.Contains(x.OrderId)))
                .ExecuteDeleteAsync(cancellationToken);

            if (deduped.Count > 0)
            {
                db.GsmTransactions.AddRange(deduped);
                await db.SaveChangesAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
        }

        await SyncTransactionsToAppManagementAsync(deduped, cancellationToken);
        LocalDataChanged?.Invoke();
        return deduped;
    }

    /// <summary>
    /// 2. ORDER.gs: Lấy danh sách đơn hàng GSM (COMPLETED, IN PROCESS, SCHEDULING),
    /// tự động ghép Số Tài (từ biển số trong SQLite), Khu vực (LEFT(Số Tài, 2)) và tiền Tip (từ GsmTransactions),
    /// sắp xếp theo Số Tài tăng dần và lưu vào bảng SQLite GsmOrders.
    /// </summary>
    public async Task<List<GsmOrderRecord>> FetchAndSaveOrdersAsync(
        DateTime startTime,
        DateTime endTime,
        CancellationToken cancellationToken = default)
    {
        ValidateDateRange(startTime, endTime);
        var (token, partnerId) = await EnsureConnectedConfigAsync(cancellationToken);

        var fromTs = ToVietnamUnixSeconds(startTime);
        var toTs = ToVietnamUnixSeconds(endTime);
        const int limit = 100;
        string? lastOrderId = null;
        var batchNumber = 1;

        var plateToVehicleNo = await BuildPlateToVehicleNoLookupAsync(cancellationToken);
        var tipByOrderId = await BuildTipLookupByOrderIdAsync(cancellationToken);

        var fetchedOrders = new List<GsmOrderRecord>();
        var now = VietnamClock.Now;

        while (!cancellationToken.IsCancellationRequested)
        {
            ReportProgress($"Đang tải GSM Orders (COMPLETED / IN PROCESS / SCHEDULING) - lượt {batchNumber} (đã lấy {fetchedOrders.Count:N0} đơn)...");

            var payloadObj = new Dictionary<string, object?>
            {
                ["order_statuses"] = new[] { "COMPLETED", "IN PROCESS", "SCHEDULING" },
                ["from_date"] = fromTs,
                ["to_date"] = toTs,
                ["limit"] = limit,
                ["partner_id"] = partnerId
            };
            if (!string.IsNullOrWhiteSpace(lastOrderId))
                payloadObj["last_order_id"] = lastOrderId;

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{DefaultBaseUrl}/order-statistic/v2/public/list-orders")
            {
                Content = new StringContent(JsonSerializer.Serialize(payloadObj), Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("Authorization", token);
            req.Headers.TryAddWithoutValidation("accept-language", "vi");
            req.Headers.TryAddWithoutValidation("Origin", DefaultOriginUrl);
            req.Headers.TryAddWithoutValidation("Referer", DefaultOriginUrl + "/");

            using var res = await Http.SendAsync(req, cancellationToken);
            var body = await res.Content.ReadAsStringAsync(cancellationToken);
            if (!res.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"Lỗi gọi GSM Orders HTTP {(int)res.StatusCode}: {Truncate(body, 300)}");
            }

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var dataArr) || dataArr.ValueKind != JsonValueKind.Array)
                break;

            var countInBatch = 0;
            string? currentLastId = null;

            foreach (var o in dataArr.EnumerateArray())
            {
                countInBatch++;
                var orderId = GetJsonString(o, "order_id");
                currentLastId = orderId;

                var customerPhone = NormalizePhone(GetNestedString(o, "customer", "phone_number"));
                var driverName = GetNestedString(o, "driver", "name");
                var driverPhone = NormalizePhone(GetNestedString(o, "driver", "phone_number"));
                var rawPlate = GetNestedString(o, "vehicle", "license_plate");
                var formattedPlate = FormatLicensePlate(rawPlate);

                var status = GetJsonString(o, "status");
                var distance = GetJsonDecimal(o, "distance");
                var totalFee = ConvertStringToCurrency(GetJsonString(o, "total_fee_display"));
                var totalPay = ConvertStringToCurrency(GetJsonString(o, "total_pay_display"));
                var paymentMethod = GetJsonString(o, "payment_method");

                var createTime = FromUnixSecondsToVietnamText(GetJsonLong(o, "create_time"));
                var orderTime = FromUnixSecondsToVietnamText(GetJsonLong(o, "order_time"));
                var completedTime = FromUnixSecondsToVietnamText(GetJsonLong(o, "completed_time"));

                var (vehicleNo, areaCode) = ResolveVehicleFromGpsMap(plateToVehicleNo, formattedPlate, rawPlate);
                var tip = !string.IsNullOrWhiteSpace(orderId) && tipByOrderId.TryGetValue(orderId, out var tipVal) ? tipVal : 0m;

                fetchedOrders.Add(new GsmOrderRecord
                {
                    AreaCode = areaCode,
                    OrderId = orderId,
                    CustomerPhone = customerPhone,
                    DriverName = driverName,
                    Status = status,
                    Distance = distance,
                    DriverPhone = driverPhone,
                    VehicleNo = vehicleNo,
                    TotalFee = totalFee,
                    TotalPay = totalPay,
                    Tip = tip,
                    CreateTime = createTime,
                    OrderTime = orderTime,
                    CompletedTime = completedTime,
                    PaymentMethod = paymentMethod,
                    LicensePlate = formattedPlate,
                    FromDate = startTime,
                    ToDate = endTime,
                    CreatedAt = now
                });
            }

            if (countInBatch == 0 || countInBatch < limit || string.IsNullOrWhiteSpace(currentLastId) || currentLastId == lastOrderId)
                break;

            lastOrderId = currentLastId;
            batchNumber++;
        }

        // Lọc trùng theo OrderId & sắp xếp theo Số Tài (column 8) tăng dần giống sortOrdersSheet() trong CheckerGSM
        var sorted = fetchedOrders
            .GroupBy(x => string.IsNullOrWhiteSpace(x.OrderId) ? $"{x.LicensePlate}|{x.CreateTime}|{x.OrderTime}" : x.OrderId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last())
            .OrderBy(x => string.IsNullOrWhiteSpace(x.VehicleNo) ? 1 : 0)
            .ThenBy(x => x.VehicleNo, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.LicensePlate, StringComparer.OrdinalIgnoreCase)
            .Select((x, idx) =>
            {
                x.RowOrder = idx + 1;
                return x;
            })
            .ToList();

        var dayStart = now.Date;
        var dayEnd = dayStart.AddDays(1);
        var incomingOrderIds = sorted
            .Select(x => x.OrderId)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

            await db.GsmOrders
                .Where(x => (x.CreatedAt >= dayStart && x.CreatedAt < dayEnd) ||
                            (incomingOrderIds.Count > 0 && incomingOrderIds.Contains(x.OrderId)))
                .ExecuteDeleteAsync(cancellationToken);

            if (sorted.Count > 0)
            {
                db.GsmOrders.AddRange(sorted);
                await db.SaveChangesAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
        }

        await SyncOrdersToAppManagementAsync(sorted, cancellationToken);
        LocalDataChanged?.Invoke();
        return sorted;
    }

    /// <summary>
    /// 3. CANCELORDER.gs: Lấy danh sách đơn hủy GSM (CANCELLED),
    /// tự động ghép Số Tài (từ biển số trong SQLite), Khu vực (LEFT(Số Tài, 2)),
    /// sắp xếp theo Số Tài tăng dần và lưu vào bảng SQLite GsmCancelOrders.
    /// </summary>
    public async Task<List<GsmCancelOrderRecord>> FetchAndSaveCancelOrdersAsync(
        DateTime startTime,
        DateTime endTime,
        CancellationToken cancellationToken = default)
    {
        ValidateDateRange(startTime, endTime);
        var (token, partnerId) = await EnsureConnectedConfigAsync(cancellationToken);

        var fromTs = ToVietnamUnixSeconds(startTime);
        var toTs = ToVietnamUnixSeconds(endTime);
        const int limit = 100;
        string? lastOrderId = null;
        var batchNumber = 1;

        var plateToVehicleNo = await BuildPlateToVehicleNoLookupAsync(cancellationToken);
        var fetchedCancels = new List<GsmCancelOrderRecord>();
        var now = VietnamClock.Now;

        while (!cancellationToken.IsCancellationRequested)
        {
            ReportProgress($"Đang tải GSM CancelOrders (CANCELLED) - lượt {batchNumber} (đã lấy {fetchedCancels.Count:N0} đơn hủy)...");

            var payloadObj = new Dictionary<string, object?>
            {
                ["order_statuses"] = new[] { "CANCELLED" },
                ["from_date"] = fromTs,
                ["to_date"] = toTs,
                ["limit"] = limit,
                ["partner_id"] = partnerId
            };
            if (!string.IsNullOrWhiteSpace(lastOrderId))
                payloadObj["last_order_id"] = lastOrderId;

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{DefaultBaseUrl}/order-statistic/v2/public/list-orders")
            {
                Content = new StringContent(JsonSerializer.Serialize(payloadObj), Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("Authorization", token);
            req.Headers.TryAddWithoutValidation("accept-language", "vi");
            req.Headers.TryAddWithoutValidation("Origin", DefaultOriginUrl);
            req.Headers.TryAddWithoutValidation("Referer", DefaultOriginUrl + "/");

            using var res = await Http.SendAsync(req, cancellationToken);
            var body = await res.Content.ReadAsStringAsync(cancellationToken);
            if (!res.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"Lỗi gọi GSM CancelOrders HTTP {(int)res.StatusCode}: {Truncate(body, 300)}");
            }

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var dataArr) || dataArr.ValueKind != JsonValueKind.Array)
                break;

            var countInBatch = 0;
            string? currentLastId = null;

            foreach (var o in dataArr.EnumerateArray())
            {
                countInBatch++;
                var orderId = GetJsonString(o, "order_id");
                currentLastId = orderId;

                var customerPhone = NormalizePhone(GetNestedString(o, "customer", "phone_number"));
                var driverName = GetNestedString(o, "driver", "name");
                var driverPhone = NormalizePhone(GetNestedString(o, "driver", "phone_number"));
                var rawPlate = GetNestedString(o, "vehicle", "license_plate");
                var formattedPlate = FormatLicensePlate(rawPlate);

                var status = GetJsonString(o, "status");
                var cancelBy = GetJsonString(o, "cancel_by");
                var distance = GetJsonDecimal(o, "distance");
                var totalFee = ConvertStringToCurrency(GetJsonString(o, "total_fee_display"));
                var totalPay = ConvertStringToCurrency(GetJsonString(o, "total_pay_display"));
                var paymentMethod = GetJsonString(o, "payment_method");
                var pickUpAddress = GetJsonString(o, "pick_up_address");
                var dropOffAddress = GetJsonString(o, "drop_off_address");
                var cancelReason = GetJsonString(o, "cancel_reason");

                var createTime = FromUnixSecondsToVietnamText(GetJsonLong(o, "create_time"));
                var orderTime = FromUnixSecondsToVietnamText(GetJsonLong(o, "order_time"));
                var completedTime = FromUnixSecondsToVietnamText(GetJsonLong(o, "completed_time"));

                var (vehicleNo, areaCode) = ResolveVehicleFromGpsMap(plateToVehicleNo, formattedPlate, rawPlate);

                fetchedCancels.Add(new GsmCancelOrderRecord
                {
                    AreaCode = areaCode,
                    OrderId = orderId,
                    CustomerPhone = customerPhone,
                    DriverName = driverName,
                    Status = status,
                    CancelBy = cancelBy,
                    Distance = distance,
                    DriverPhone = driverPhone,
                    VehicleNo = vehicleNo,
                    TotalFee = totalFee,
                    TotalPay = totalPay,
                    CreateTime = createTime,
                    OrderTime = orderTime,
                    CompletedTime = completedTime,
                    PaymentMethod = paymentMethod,
                    LicensePlate = formattedPlate,
                    PickUpAddress = pickUpAddress,
                    DropOffAddress = dropOffAddress,
                    CancelReason = cancelReason,
                    FromDate = startTime,
                    ToDate = endTime,
                    CreatedAt = now
                });
            }

            if (countInBatch == 0 || countInBatch < limit || string.IsNullOrWhiteSpace(currentLastId) || currentLastId == lastOrderId)
                break;

            lastOrderId = currentLastId;
            batchNumber++;
        }

        // Lọc trùng theo OrderId & sắp xếp theo Số Tài (column 9) tăng dần giống sortCancelOrdersSheet()
        var sorted = fetchedCancels
            .GroupBy(x => string.IsNullOrWhiteSpace(x.OrderId) ? $"{x.LicensePlate}|{x.CreateTime}|{x.OrderTime}" : x.OrderId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last())
            .OrderBy(x => string.IsNullOrWhiteSpace(x.VehicleNo) ? 1 : 0)
            .ThenBy(x => x.VehicleNo, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.LicensePlate, StringComparer.OrdinalIgnoreCase)
            .Select((x, idx) =>
            {
                x.RowOrder = idx + 1;
                return x;
            })
            .ToList();

        var dayStart = now.Date;
        var dayEnd = dayStart.AddDays(1);
        var incomingOrderIds = sorted
            .Select(x => x.OrderId)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

            await db.GsmCancelOrders
                .Where(x => (x.CreatedAt >= dayStart && x.CreatedAt < dayEnd) ||
                            (incomingOrderIds.Count > 0 && incomingOrderIds.Contains(x.OrderId)))
                .ExecuteDeleteAsync(cancellationToken);

            if (sorted.Count > 0)
            {
                db.GsmCancelOrders.AddRange(sorted);
                await db.SaveChangesAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
        }

        await SyncCancelOrdersToAppManagementAsync(sorted, cancellationToken);
        LocalDataChanged?.Invoke();
        return sorted;
    }

    // ========================= 4. ĐỌC DỮ LIỆU TỪ DATABASE SQLITE CỤC BỘ =========================

    public async Task<List<GsmOrderRecord>> GetLocalOrdersAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.GsmOrders.AsNoTracking()
            .OrderBy(x => x.RowOrder)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<List<GsmCancelOrderRecord>> GetLocalCancelOrdersAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.GsmCancelOrders.AsNoTracking()
            .OrderBy(x => x.RowOrder)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<List<GsmTransactionRecord>> GetLocalTransactionsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.GsmTransactions.AsNoTracking()
            .OrderBy(x => x.RowOrder)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);
    }

    // ========================= 5. ĐỒNG BỘ SANG BẢNG ĐIỀU HƯỚNG /APP-MANAGEMENT =========================

    private async Task<List<AreaContext>> ResolveTargetAreaContextsAsync(CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var accounts = await db.SkySoftLinkAccounts.AsNoTracking()
            .OrderByDescending(x => x.IsConnected)
            .ThenBy(x => x.Id)
            .Select(x => new { x.UserName, x.ApiUserName, x.AreaCode, x.AreaName })
            .ToListAsync(cancellationToken);

        var result = accounts
            .GroupBy(x => x.AreaCode, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var first = g.First();
                var user = !string.IsNullOrWhiteSpace(first.UserName) ? first.UserName : first.ApiUserName;
                return new AreaContext(user, first.AreaCode, first.AreaName);
            })
            .ToList();

        if (result.Count == 0)
            result.Add(new AreaContext("gsm-admin", "BL", "Bạc Liêu"));

        return result;
    }

    public async Task SyncOrdersToAppManagementAsync(
        IReadOnlyList<GsmOrderRecord> orders,
        CancellationToken cancellationToken = default)
    {
        var store = new AppManagementStoreService(_dbFactory);
        var areas = await ResolveTargetAreaContextsAsync(cancellationToken);

        var gsmOrdersDict = orders.Select(x => (IReadOnlyDictionary<string, string>)new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AreaCode"] = x.AreaCode,
            ["OrderId"] = x.OrderId,
            ["CustomerPhone"] = x.CustomerPhone,
            ["DriverName"] = x.DriverName,
            ["Status"] = x.Status,
            ["Distance"] = x.Distance.ToString("0.##", CultureInfo.InvariantCulture),
            ["DriverPhone"] = x.DriverPhone,
            ["VehicleNo"] = x.VehicleNo,
            ["TotalFee"] = x.TotalFee.ToString("0", CultureInfo.InvariantCulture),
            ["TotalPay"] = x.TotalPay.ToString("0", CultureInfo.InvariantCulture),
            ["Tip"] = x.Tip.ToString("0", CultureInfo.InvariantCulture),
            ["CreateTime"] = x.CreateTime,
            ["OrderTime"] = x.OrderTime,
            ["CompletedTime"] = x.CompletedTime,
            ["PaymentMethod"] = x.PaymentMethod,
            ["LicensePlate"] = x.LicensePlate
        }).ToList();

        var xanhSmDict = orders.Select(x => (IReadOnlyDictionary<string, string>)new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Id"] = x.OrderId,
            ["CustomerPhone"] = x.CustomerPhone,
            ["Depot"] = x.AreaCode,
            ["Status"] = x.Status,
            ["Distance"] = x.Distance.ToString("0.##", CultureInfo.InvariantCulture),
            ["DriverPhone"] = x.DriverPhone,
            ["VehicleNo"] = x.VehicleNo,
            ["TotalFeeDisplay"] = x.TotalFee.ToString("0", CultureInfo.InvariantCulture),
            ["TotalPayDisplay"] = x.TotalPay.ToString("0", CultureInfo.InvariantCulture),
            ["TipAmount"] = x.Tip.ToString("0", CultureInfo.InvariantCulture),
            ["CreateTime"] = x.CreateTime,
            ["OrderTime"] = x.OrderTime,
            ["CompletedTime"] = x.CompletedTime,
            ["PaymentMethod"] = x.PaymentMethod,
            ["Note"] = $"{x.DriverName} · {x.LicensePlate}".Trim(' ', '·'),
            ["DataStatus"] = x.CreatedAt.ToString("dd/MM/yyyy HH:mm:ss")
        }).ToList();

        foreach (var area in areas)
        {
            await store.ReplaceCurrentRowsAsync(area, "gsm-orders", gsmOrdersDict, cancellationToken);
            await store.ReplaceCurrentRowsAsync(area, "xanh-sm", xanhSmDict, cancellationToken);
        }
    }

    public async Task SyncCancelOrdersToAppManagementAsync(
        IReadOnlyList<GsmCancelOrderRecord> cancelOrders,
        CancellationToken cancellationToken = default)
    {
        var store = new AppManagementStoreService(_dbFactory);
        var areas = await ResolveTargetAreaContextsAsync(cancellationToken);

        var gsmCancelsDict = cancelOrders.Select(x => (IReadOnlyDictionary<string, string>)new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AreaCode"] = x.AreaCode,
            ["OrderId"] = x.OrderId,
            ["CustomerPhone"] = x.CustomerPhone,
            ["DriverName"] = x.DriverName,
            ["Status"] = x.Status,
            ["CancelBy"] = x.CancelBy,
            ["Distance"] = x.Distance.ToString("0.##", CultureInfo.InvariantCulture),
            ["DriverPhone"] = x.DriverPhone,
            ["VehicleNo"] = x.VehicleNo,
            ["TotalFee"] = x.TotalFee.ToString("0", CultureInfo.InvariantCulture),
            ["TotalPay"] = x.TotalPay.ToString("0", CultureInfo.InvariantCulture),
            ["CreateTime"] = x.CreateTime,
            ["OrderTime"] = x.OrderTime,
            ["CompletedTime"] = x.CompletedTime,
            ["PaymentMethod"] = x.PaymentMethod,
            ["LicensePlate"] = x.LicensePlate,
            ["PickUpAddress"] = x.PickUpAddress,
            ["DropOffAddress"] = x.DropOffAddress,
            ["CancelReason"] = x.CancelReason
        }).ToList();

        foreach (var area in areas)
        {
            await store.ReplaceCurrentRowsAsync(area, "gsm-cancel-orders", gsmCancelsDict, cancellationToken);
        }
    }

    public async Task SyncTransactionsToAppManagementAsync(
        IReadOnlyList<GsmTransactionRecord> transactions,
        CancellationToken cancellationToken = default)
    {
        var store = new AppManagementStoreService(_dbFactory);
        var areas = await ResolveTargetAreaContextsAsync(cancellationToken);

        var gsmTxDict = transactions.Select(x => (IReadOnlyDictionary<string, string>)new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["OrderId"] = x.OrderId,
            ["Amount"] = x.Amount.ToString("0", CultureInfo.InvariantCulture),
            ["TransactionTime"] = x.TransactionTime
        }).ToList();

        foreach (var area in areas)
        {
            await store.ReplaceCurrentRowsAsync(area, "gsm-transactions", gsmTxDict, cancellationToken);
        }
    }

    // ========================= 6. LẤY BẢNG ĐỊNH VỊ GPS TỔNG & MAP BIỂN SỐ → SỐ TÀI CHO CUỐC GSM =========================

    private async Task<int> EnsureMasterGpsTableReadyAsync(
        bool forceRefreshFromApi,
        CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var currentGpsCount = await db.OnlineVehicleCurrents.CountAsync(cancellationToken);

        if (forceRefreshFromApi || currentGpsCount == 0)
        {
            try
            {
                var summary = await _linkService.FetchAndSyncAllLinkedGpsVehiclesAsync(cancellationToken);
                return summary.UniqueVehiclesStored;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Không thể tự động làm mới GPS tổng từ API, sử dụng dữ liệu GPS local hiện có.");
            }
        }

        return currentGpsCount;
    }

    /// <summary>
    /// Gọi tổng thể các tài khoản liên kết để lấy Bảng định vị GPS tổng mới nhất,
    /// sau đó map lại Biển số xe → Số Tài &amp; Khu vực cho toàn bộ cuốc xe GSM (GsmOrders &amp; GsmCancelOrders) đang lưu trong SQLite.
    /// </summary>
    public async Task<(int TotalGpsVehicles, int MappedOrders, int TotalOrders, int MappedCancels, int TotalCancels)> RefreshGpsAndRemapExistingGsmAsync(
        CancellationToken cancellationToken = default)
    {
        ReportProgress("Đang gọi tổng thể các tài khoản liên kết để cập nhật Bảng định vị GPS Tổng...");
        var summary = await _linkService.FetchAndSyncAllLinkedGpsVehiclesAsync(cancellationToken);
        var gpsMap = await BuildPlateToVehicleNoLookupAsync(cancellationToken);
        var tipMap = await BuildTipLookupByOrderIdAsync(cancellationToken);

        List<GsmOrderRecord> updatedOrders;
        List<GsmCancelOrderRecord> updatedCancels;
        var mappedOrdersCount = 0;
        var mappedCancelsCount = 0;

        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var orders = await db.GsmOrders.ToListAsync(cancellationToken);
            foreach (var o in orders)
            {
                var (vNo, area) = ResolveVehicleFromGpsMap(gpsMap, o.LicensePlate, o.LicensePlate);
                if (!string.IsNullOrWhiteSpace(vNo))
                {
                    o.VehicleNo = vNo;
                    o.AreaCode = area;
                    mappedOrdersCount++;
                }
                if (!string.IsNullOrWhiteSpace(o.OrderId) && tipMap.TryGetValue(o.OrderId, out var tipVal))
                {
                    o.Tip = tipVal;
                }
            }

            updatedOrders = orders
                .OrderBy(x => string.IsNullOrWhiteSpace(x.VehicleNo) ? 1 : 0)
                .ThenBy(x => x.VehicleNo, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.LicensePlate, StringComparer.OrdinalIgnoreCase)
                .ToList();

            for (var i = 0; i < updatedOrders.Count; i++)
                updatedOrders[i].RowOrder = i + 1;

            var cancels = await db.GsmCancelOrders.ToListAsync(cancellationToken);
            foreach (var c in cancels)
            {
                var (vNo, area) = ResolveVehicleFromGpsMap(gpsMap, c.LicensePlate, c.LicensePlate);
                if (!string.IsNullOrWhiteSpace(vNo))
                {
                    c.VehicleNo = vNo;
                    c.AreaCode = area;
                    mappedCancelsCount++;
                }
            }

            updatedCancels = cancels
                .OrderBy(x => string.IsNullOrWhiteSpace(x.VehicleNo) ? 1 : 0)
                .ThenBy(x => x.VehicleNo, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.LicensePlate, StringComparer.OrdinalIgnoreCase)
                .ToList();

            for (var i = 0; i < updatedCancels.Count; i++)
                updatedCancels[i].RowOrder = i + 1;

            await db.SaveChangesAsync(cancellationToken);
        }

        if (updatedOrders.Count > 0)
            await SyncOrdersToAppManagementAsync(updatedOrders, cancellationToken);
        if (updatedCancels.Count > 0)
            await SyncCancelOrdersToAppManagementAsync(updatedCancels, cancellationToken);

        LocalDataChanged?.Invoke();

        return (
            summary.UniqueVehiclesStored,
            mappedOrdersCount,
            updatedOrders.Count,
            mappedCancelsCount,
            updatedCancels.Count);
    }

    private async Task<Dictionary<string, (string VehicleNo, string AreaCode)>> BuildPlateToVehicleNoLookupAsync(
        CancellationToken cancellationToken)
    {
        await EnsureMasterGpsTableReadyAsync(forceRefreshFromApi: false, cancellationToken);

        var map = new Dictionary<string, (string VehicleNo, string AreaCode)>(StringComparer.OrdinalIgnoreCase);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        // 1. ƯU TIÊN SỐ 1: Bảng định vị GPS tổng (OnlineVehicleCurrents) từ tất cả các tài khoản liên kết
        var onlineCurrents = await db.OnlineVehicleCurrents.AsNoTracking()
            .Where(x => x.PlateNo != "" && x.VehicleNo != "")
            .OrderByDescending(x => x.GpsDate)
            .ThenByDescending(x => x.UpdateDate)
            .Select(x => new { x.PlateNo, x.VehicleNo, x.AreaCode })
            .ToListAsync(cancellationToken);
        foreach (var item in onlineCurrents)
            AddPlateMapping(map, item.PlateNo, item.VehicleNo, item.AreaCode);

        // 2. ƯU TIÊN SỐ 2: Bảng danh mục xe chung từ các tài khoản liên kết (SharedVehicleRegistries)
        var shared = await db.SharedVehicleRegistries.AsNoTracking()
            .Where(x => !x.IsExcluded && x.PlateNo != "" && x.VehicleNo != "")
            .OrderByDescending(x => x.GpsDate)
            .ThenByDescending(x => x.UpdateDate)
            .Select(x => new { x.PlateNo, x.VehicleNo, AreaCode = x.PrimaryAreaCode })
            .ToListAsync(cancellationToken);
        foreach (var item in shared)
            AddPlateMapping(map, item.PlateNo, item.VehicleNo, item.AreaCode);

        // 3. ƯU TIÊN SỐ 3: Kho GPS Online (OnlineVehicleArchives)
        var onlineArchives = await db.OnlineVehicleArchives.AsNoTracking()
            .Where(x => x.PlateNo != "" && x.VehicleNo != "")
            .OrderByDescending(x => x.SavedAt)
            .Select(x => new { x.PlateNo, x.VehicleNo, x.AreaCode })
            .ToListAsync(cancellationToken);
        foreach (var item in onlineArchives)
            AddPlateMapping(map, item.PlateNo, item.VehicleNo, item.AreaCode);

        // 4. Fallback: Bảng lên xuống ca (ShiftCurrents) & AliOnlineApps
        var shifts = await db.ShiftCurrents.AsNoTracking()
            .Where(x => x.BienKiemSoat != "" && x.SoTai != "")
            .Select(x => new { PlateNo = x.BienKiemSoat, VehicleNo = x.SoTai, x.AreaCode })
            .ToListAsync(cancellationToken);
        foreach (var item in shifts)
            AddPlateMapping(map, item.PlateNo, item.VehicleNo, item.AreaCode);

        var aliOnline = await db.AliOnlineApps.AsNoTracking()
            .Where(x => x.DrivePlate != "" && x.DriveNo != "")
            .Select(x => new { PlateNo = x.DrivePlate, VehicleNo = x.DriveNo })
            .ToListAsync(cancellationToken);
        foreach (var item in aliOnline)
            AddPlateMapping(map, item.PlateNo, item.VehicleNo, null);

        return map;
    }

    private static void AddPlateMapping(
        Dictionary<string, (string VehicleNo, string AreaCode)> map,
        string? plate,
        string? vehicleNo,
        string? fallbackAreaCode)
    {
        if (string.IsNullOrWhiteSpace(plate) || string.IsNullOrWhiteSpace(vehicleNo))
            return;

        var vNo = vehicleNo.Trim().ToUpperInvariant();
        var area = ExtractAreaPrefix(vNo, fallbackAreaCode);
        var entry = (vNo, area);

        var rawUpper = Regex.Replace(plate.ToUpperInvariant(), @"[^A-Z0-9]", "");
        var core = NormalizePlateAlphanumeric(plate);
        var formatted = FormatLicensePlate(plate);

        if (!string.IsNullOrWhiteSpace(formatted))
            map.TryAdd(formatted, entry);
        if (!string.IsNullOrWhiteSpace(core))
            map.TryAdd(core, entry);
        if (!string.IsNullOrWhiteSpace(rawUpper))
            map.TryAdd(rawUpper, entry);
    }

    private static (string VehicleNo, string AreaCode) ResolveVehicleFromGpsMap(
        Dictionary<string, (string VehicleNo, string AreaCode)> map,
        string formattedPlate,
        string rawPlate)
    {
        if (!string.IsNullOrWhiteSpace(formattedPlate) && map.TryGetValue(formattedPlate, out var v1))
            return v1;

        var core = NormalizePlateAlphanumeric(rawPlate);
        if (!string.IsNullOrWhiteSpace(core) && map.TryGetValue(core, out var v2))
            return v2;

        var rawUpper = Regex.Replace((rawPlate ?? string.Empty).ToUpperInvariant(), @"[^A-Z0-9]", "");
        if (!string.IsNullOrWhiteSpace(rawUpper) && map.TryGetValue(rawUpper, out var v3))
            return v3;

        return (string.Empty, string.Empty);
    }

    private static string ExtractAreaPrefix(string? vehicleNo, string? fallbackAreaCode = null)
    {
        if (!string.IsNullOrWhiteSpace(vehicleNo))
        {
            var trimmed = vehicleNo.Trim().ToUpperInvariant();
            if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && char.IsLetter(trimmed[1]))
                return trimmed[..2];
        }

        return !string.IsNullOrWhiteSpace(fallbackAreaCode)
            ? fallbackAreaCode.Trim().ToUpperInvariant()
            : string.Empty;
    }

    private async Task<Dictionary<string, decimal>> BuildTipLookupByOrderIdAsync(CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.GsmTransactions.AsNoTracking()
            .Where(x => x.OrderId != "")
            .Select(x => new { x.OrderId, x.Amount })
            .ToListAsync(cancellationToken);

        var dict = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
        {
            dict[r.OrderId] = r.Amount;
        }
        return dict;
    }

    // ========================= 7. CÁC HÀM TIỆN ÍCH CHUẨN CONFIG.gs =========================

    /// <summary>
    /// Chuyển DateTime giờ Việt Nam (GMT+7) sang Unix timestamp (giây) giống vnTimeToTimestamp() trong CONFIG.gs.
    /// </summary>
    public static long ToVietnamUnixSeconds(DateTime vnDateTime)
    {
        var dto = new DateTimeOffset(
            vnDateTime.Year, vnDateTime.Month, vnDateTime.Day,
            vnDateTime.Hour, vnDateTime.Minute, vnDateTime.Second,
            TimeSpan.FromHours(7));
        return dto.ToUnixTimeSeconds();
    }

    /// <summary>
    /// Chuyển Unix timestamp (giây) sang chuỗi giờ Việt Nam chuẩn 24h "dd/MM/yyyy HH:mm:ss" giống timestampToVNTime().
    /// </summary>
    public static string FromUnixSecondsToVietnamText(long unixSeconds)
    {
        if (unixSeconds <= 0)
            return string.Empty;
        var dto = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToOffset(TimeSpan.FromHours(7));
        return dto.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Chuẩn hóa SĐT: bỏ dấu '+' ở đầu giống normalizePhone().
    /// </summary>
    public static string NormalizePhone(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
            return string.Empty;
        return phone.Trim().TrimStart('+');
    }

    /// <summary>
    /// Chuyển chuỗi tiền tệ "20.000đ" => 20000 giống convertStringToCurrency() trong CONFIG.gs.
    /// </summary>
    public static decimal ConvertStringToCurrency(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return 0m;
        var digits = Regex.Replace(raw, @"[^\d]", "");
        return decimal.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var val) ? val : 0m;
    }

    /// <summary>
    /// Chuẩn hóa biển số "83G00025" -> "83G-000.25" giống formatLicensePlate() trong CONFIG.gs.
    /// </summary>
    public static string FormatLicensePlate(string? plate)
    {
        if (string.IsNullOrWhiteSpace(plate))
            return string.Empty;

        var upper = plate.ToUpperInvariant().Trim();
        if (Regex.IsMatch(upper, @"^\d{2}[A-Z]-\d{3}\.\d{2}$"))
            return upper;

        var clean = NormalizePlateAlphanumeric(upper);
        var match = Regex.Match(clean, @"^(\d{2})([A-Z])(\d{3})(\d{2})$");
        if (match.Success)
            return $"{match.Groups[1].Value}{match.Groups[2].Value}-{match.Groups[3].Value}.{match.Groups[4].Value}";

        return upper;
    }

    private static string NormalizePlateAlphanumeric(string? plate)
    {
        if (string.IsNullOrWhiteSpace(plate))
            return string.Empty;
        var clean = Regex.Replace(plate.ToUpperInvariant(), @"[^A-Z0-9]", "");
        // Nếu biển số bên GPS có hậu tố chữ cái cuối sau dãy số (ví dụ: 83G00025V, 94H01234V, 64A1234V) thì cắt hậu tố để khớp chính xác với biển số cuốc GSM
        var m = Regex.Match(clean, @"^(\d{2}[A-Z]{1,2}\d{4,5})[A-Z]$");
        if (m.Success)
            return m.Groups[1].Value;
        if (clean.EndsWith("V", StringComparison.OrdinalIgnoreCase) && clean.Length >= 8)
            clean = clean[..^1];
        return clean;
    }

    private static bool TryGetString(JsonElement obj, string prop, out string? value)
    {
        value = null;
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
        {
            value = el.GetString();
            return !string.IsNullOrWhiteSpace(value);
        }
        return false;
    }

    private static string GetJsonString(JsonElement obj, string prop)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el))
        {
            return el.ValueKind switch
            {
                JsonValueKind.String => el.GetString() ?? string.Empty,
                JsonValueKind.Number => el.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => string.Empty
            };
        }
        return string.Empty;
    }

    private static string GetNestedString(JsonElement obj, string parentProp, string childProp)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(parentProp, out var parent) &&
            parent.ValueKind == JsonValueKind.Object)
        {
            return GetJsonString(parent, childProp);
        }
        return string.Empty;
    }

    private static decimal GetJsonDecimal(JsonElement obj, string prop)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el))
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out var d))
                return d;
            if (el.ValueKind == JsonValueKind.String &&
                decimal.TryParse(el.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
        }
        return 0m;
    }

    private static long GetJsonLong(JsonElement obj, string prop)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el))
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var l))
                return l;
            if (el.ValueKind == JsonValueKind.String &&
                long.TryParse(el.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
        }
        return 0L;
    }

    private static string Truncate(string? text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        return text.Length <= maxLen ? text : text[..maxLen] + "...";
    }
}
