using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DashChecker.Data;
using DashChecker.Entities;
using DashChecker.Models;
using ExcelDataReader;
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

    private List<GsmLinkConfig> _cachedAccounts = [];

    public event Action? AuthChanged;
    public event Action<string>? ProgressChanged;
    public event Action? LocalDataChanged;

    public IReadOnlyList<GsmLinkConfig> Accounts => _cachedAccounts;

    public int ConnectedCount =>
        _cachedAccounts.Count(x => x.IsConnected && !string.IsNullOrWhiteSpace(x.AccessToken));

    public bool HasSavedConfig =>
        _cachedAccounts.Any(x => !string.IsNullOrWhiteSpace(x.Email));

    public bool IsConnected => ConnectedCount > 0;

    private GsmLinkConfig? PrimaryAccount =>
        _cachedAccounts.FirstOrDefault(x => x.IsConnected && !string.IsNullOrWhiteSpace(x.AccessToken))
        ?? _cachedAccounts.FirstOrDefault();

    public string ConnectedEmail
    {
        get
        {
            var connected = _cachedAccounts
                .Where(x => x.IsConnected && !string.IsNullOrWhiteSpace(x.AccessToken))
                .Select(x => x.Email)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToList();

            if (connected.Count == 1)
                return connected[0];
            if (connected.Count > 1)
                return $"{connected.Count} TK ({string.Join(", ", connected)})";

            var firstEmail = _cachedAccounts.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Email))?.Email;
            return !string.IsNullOrWhiteSpace(firstEmail) ? firstEmail : "Chưa có tài khoản";
        }
    }

    public string PartnerId => PrimaryAccount?.PartnerId ?? string.Empty;
    public string AccessToken => PrimaryAccount?.AccessToken ?? string.Empty;
    public DateTime? LastConnectedAt =>
        _cachedAccounts.Where(x => x.LastConnectedAt.HasValue).Select(x => x.LastConnectedAt).Max();

    public string StatusMessage =>
        IsConnected
            ? $"Đã kết nối {ConnectedCount}/{_cachedAccounts.Count} tài khoản XANH SM"
            : "Chưa kết nối";

    public GsmService(
        IDbContextFactory<LocalDbContext> dbFactory,
        SkySoftLinkService linkService,
        ILogger<GsmService> logger)
    {
        _dbFactory = dbFactory;
        _linkService = linkService;
        _logger = logger;
        _ = LoadAccountsAsync();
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

    // ========================= 1. QUẢN LÝ DANH SÁCH TÀI KHOẢN XANH SM TRONG LIÊN KẾT =========================

    public async Task<IReadOnlyList<GsmLinkConfig>> LoadAccountsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var accounts = await db.GsmLinkConfigs.OrderBy(x => x.Id).ToListAsync(cancellationToken);
        var changed = false;

        if (accounts.Count == 0)
        {
            var seed = new GsmLinkConfig
            {
                AccountName = "Tài khoản XANH SM #1",
                Email = "cskh.ntst@namthanggroup.vn",
                Password = "o9M%i6H[",
                PartnerId = string.Empty,
                AccessToken = string.Empty,
                BaseUrl = DefaultBaseUrl,
                OriginUrl = DefaultOriginUrl,
                IsConnected = false,
                ConnectionState = "Chưa kết nối",
                RequestLog = string.Empty,
                LastStatusMessage = "Chưa kết nối",
                UpdatedAt = VietnamClock.Now
            };
            db.GsmLinkConfigs.Add(seed);
            await db.SaveChangesAsync(cancellationToken);
            accounts.Add(seed);
        }
        else
        {
            foreach (var acc in accounts)
            {
                var actuallyConnected = acc.IsConnected && !string.IsNullOrWhiteSpace(acc.AccessToken);
                if (!actuallyConnected)
                {
                    if (acc.IsConnected)
                    {
                        acc.IsConnected = false;
                        changed = true;
                    }
                    // Chỉ hiển thị PartnerId khi đã lấy tự động từ phiên kết nối thật
                    if (!string.IsNullOrWhiteSpace(acc.PartnerId))
                    {
                        acc.PartnerId = string.Empty;
                        changed = true;
                    }
                    if (string.IsNullOrWhiteSpace(acc.ConnectionState) || acc.ConnectionState == "Đã kết nối")
                    {
                        acc.ConnectionState = "Chưa kết nối";
                        changed = true;
                    }
                }
                else
                {
                    if (acc.ConnectionState != "Đã kết nối")
                    {
                        acc.ConnectionState = "Đã kết nối";
                        changed = true;
                    }
                    if (!string.IsNullOrEmpty(acc.RequestLog))
                    {
                        acc.RequestLog = string.Empty;
                        changed = true;
                    }
                }
            }

            if (changed)
                await db.SaveChangesAsync(cancellationToken);
        }

        _cachedAccounts = accounts;
        AuthChanged?.Invoke();
        return _cachedAccounts;
    }

    public async Task<GsmLinkConfig> LoadOrSeedConfigAsync(CancellationToken cancellationToken = default)
    {
        var list = await LoadAccountsAsync(cancellationToken);
        return list.FirstOrDefault(x => x.IsConnected && !string.IsNullOrWhiteSpace(x.AccessToken))
               ?? list.First();
    }

    public async Task<GsmLinkConfig> AddAccountAsync(
        string? email = null,
        string? password = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var count = await db.GsmLinkConfigs.CountAsync(cancellationToken);
        var now = VietnamClock.Now;

        var entity = new GsmLinkConfig
        {
            AccountName = $"Tài khoản XANH SM #{count + 1}",
            Email = (email ?? string.Empty).Trim(),
            Password = password ?? string.Empty,
            PartnerId = string.Empty,
            AccessToken = string.Empty,
            BaseUrl = DefaultBaseUrl,
            OriginUrl = DefaultOriginUrl,
            IsConnected = false,
            ConnectionState = "Chưa kết nối",
            RequestLog = string.Empty,
            LastStatusMessage = "Chưa kết nối",
            UpdatedAt = now
        };

        db.GsmLinkConfigs.Add(entity);
        await db.SaveChangesAsync(cancellationToken);
        await LoadAccountsAsync(cancellationToken);
        return entity;
    }

    public async Task<GsmLinkConfig> SaveAccountCredentialsAsync(
        int accountId,
        string email,
        string password,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var config = await db.GsmLinkConfigs.FirstOrDefaultAsync(x => x.Id == accountId, cancellationToken)
                     ?? throw new InvalidOperationException($"Không tìm thấy tài khoản XANH SM #{accountId}.");

        var trimmedEmail = (email ?? string.Empty).Trim();
        var emailChanged = !string.Equals(config.Email, trimmedEmail, StringComparison.OrdinalIgnoreCase);

        config.Email = trimmedEmail;
        config.Password = password ?? string.Empty;

        if (emailChanged && config.IsConnected)
        {
            config.IsConnected = false;
            config.AccessToken = string.Empty;
            config.PartnerId = string.Empty;
            config.ConnectionState = "Chưa kết nối";
            config.LastStatusMessage = "Chưa kết nối (Đã đổi Email)";
        }

        config.UpdatedAt = VietnamClock.Now;
        await db.SaveChangesAsync(cancellationToken);
        await LoadAccountsAsync(cancellationToken);
        return config;
    }

    public async Task DeleteAccountAsync(int accountId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await db.GsmLinkConfigs.Where(x => x.Id == accountId).ExecuteDeleteAsync(cancellationToken);
        _cachedAccounts = await db.GsmLinkConfigs.OrderBy(x => x.Id).ToListAsync(cancellationToken);
        AuthChanged?.Invoke();
    }

    public async Task<GsmLinkConfig> SaveConfigAsync(
        GsmConfigInputModel input,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        GsmLinkConfig? config = null;

        if (input.Id > 0)
            config = await db.GsmLinkConfigs.FirstOrDefaultAsync(x => x.Id == input.Id, cancellationToken);
        if (config is null && !string.IsNullOrWhiteSpace(input.Email))
            config = await db.GsmLinkConfigs.FirstOrDefaultAsync(x => x.Email == input.Email.Trim(), cancellationToken);
        config ??= await db.GsmLinkConfigs.OrderBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);

        var now = VietnamClock.Now;
        if (config is null)
        {
            config = new GsmLinkConfig { UpdatedAt = now };
            db.GsmLinkConfigs.Add(config);
        }

        config.AccountName = string.IsNullOrWhiteSpace(input.AccountName)
            ? "Tài khoản XANH SM"
            : input.AccountName.Trim();
        config.Email = (input.Email ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(input.Password))
            config.Password = input.Password;

        if (!string.IsNullOrWhiteSpace(input.AccessToken))
        {
            var bearer = NormalizeBearerToken(input.AccessToken);
            var resolvedPartner = !string.IsNullOrWhiteSpace(input.PartnerId)
                ? input.PartnerId.Trim()
                : await ResolvePartnerIdAutomaticallyAsync(string.Empty, bearer, cancellationToken);

            config.AccessToken = bearer;
            config.PartnerId = resolvedPartner;
            config.IsConnected = true;
            config.ConnectionState = "Đã kết nối";
            config.RequestLog = string.Empty; // Tự động clear log khi Đã kết nối
            config.LastConnectedAt = now;
            config.LastStatusMessage = $"Đã kết nối ({config.Email}) lúc {now:HH:mm:ss}";
        }
        else
        {
            config.LastStatusMessage = config.IsConnected && !string.IsNullOrWhiteSpace(config.AccessToken)
                ? $"Đã kết nối ({config.Email})"
                : "Chưa kết nối";
        }

        config.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        await LoadAccountsAsync(cancellationToken);
        return config;
    }

    /// <summary>
    /// Kết nối trực tiếp bằng chuỗi Authen / Bearer Token dán tay (không cần qua Gửi OTP / Verify OTP):
    /// - Chuẩn hóa chuỗi Bearer Token.
    /// - Kiểm tra hạn JWT (nếu là JWT có claim exp).
    /// - Tự động trích xuất Email (nếu chưa nhập) và Partner ID từ Token / Profile API.
    /// - Chuyển trạng thái sang "Đã kết nối" và tự động clear RequestLog.
    /// </summary>
    public async Task<GsmApiActionResult> ConnectWithManualTokenForAccountAsync(
        int accountId,
        string? email,
        string? password,
        string rawToken,
        CancellationToken cancellationToken = default)
    {
        var trimmedEmail = (email ?? string.Empty).Trim();
        var cleanedToken = CleanPastedAuthString(rawToken);

        if (string.IsNullOrWhiteSpace(cleanedToken))
        {
            const string msg = "LỖI DÁN TOKEN: Chuỗi Authen / Bearer Token đang trống.";
            await UpdateAccountStateAndLogAsync(
                accountId,
                trimmedEmail,
                password,
                connectionState: "Chưa kết nối",
                newLog: $"[{NowTimeText()}] [{msg}]",
                clearExistingLog: true,
                resetConnection: false,
                cancellationToken: cancellationToken);
            return new GsmApiActionResult(false, 400, msg);
        }

        var bearer = NormalizeBearerToken(cleanedToken);

        // Kiểm tra hạn JWT (exp) và tự động lấy Email từ JWT nếu ô Email đang trống
        var (isExpired, expiredAtText, jwtEmail) = InspectJwtExpirationAndEmail(bearer);
        if (string.IsNullOrWhiteSpace(trimmedEmail) && !string.IsNullOrWhiteSpace(jwtEmail))
            trimmedEmail = jwtEmail;

        if (isExpired)
        {
            var expMsg = $"LỖI TOKEN DÁN TAY: Token đã hết hạn lúc {expiredAtText}. Vui lòng dán chuỗi Authen mới hoặc dùng Gửi OTP.";
            await UpdateAccountStateAndLogAsync(
                accountId,
                trimmedEmail,
                password,
                connectionState: "Chưa kết nối",
                newLog: $"[{NowTimeText()}] [{expMsg}]",
                clearExistingLog: true,
                resetConnection: true,
                cancellationToken: cancellationToken);
            return new GsmApiActionResult(false, 401, expMsg);
        }

        await UpdateAccountStateAndLogAsync(
            accountId,
            trimmedEmail,
            password,
            connectionState: "Đang xác thực Token...",
            newLog: $"[{NowTimeText()}] [DÁN TOKEN] Đang tự động lấy Partner ID từ chuỗi Authen...",
            clearExistingLog: true,
            resetConnection: false,
            cancellationToken: cancellationToken);

        var partnerId = await ResolvePartnerIdAutomaticallyAsync(string.Empty, bearer, cancellationToken);
        var finalEmail = string.IsNullOrWhiteSpace(trimmedEmail) ? "Tài khoản Token XANH SM" : trimmedEmail;

        await CompleteAccountConnectedAsync(accountId, finalEmail, password, bearer, partnerId, cancellationToken);

        return new GsmApiActionResult(
            true,
            200,
            $"Đã kết nối trực tiếp bằng Token cho tài khoản XANH SM ({finalEmail}) — không cần Verify OTP!",
            bearer,
            partnerId);
    }

    private static string CleanPastedAuthString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var s = raw.Trim().Trim('"', '\'');
        if (s.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
            s = s["Authorization:".Length..].Trim();
        return s;
    }

    private static (bool IsExpired, string ExpiredAtText, string? Email) InspectJwtExpirationAndEmail(string bearerToken)
    {
        try
        {
            var rawToken = bearerToken.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? bearerToken[7..].Trim()
                : bearerToken.Trim();

            var parts = rawToken.Split('.');
            if (parts.Length < 2)
                return (false, string.Empty, null);

            var payloadBase64 = parts[1].Replace('-', '+').Replace('_', '/');
            switch (payloadBase64.Length % 4)
            {
                case 2: payloadBase64 += "=="; break;
                case 3: payloadBase64 += "="; break;
            }

            var payloadJson = Encoding.UTF8.GetString(Convert.FromBase64String(payloadBase64));
            using var doc = JsonDocument.Parse(payloadJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (false, string.Empty, null);

            string? email = null;
            foreach (var key in new[] { "email", "upn", "preferred_username", "username" })
            {
                if (TryGetString(root, key, out var candidate) && !string.IsNullOrWhiteSpace(candidate) && candidate.Contains('@'))
                {
                    email = candidate.Trim();
                    break;
                }
            }

            if (root.TryGetProperty("exp", out var expProp))
            {
                long expUnix = 0;
                if (expProp.ValueKind == JsonValueKind.Number && expProp.TryGetInt64(out var n))
                    expUnix = n;
                else if (expProp.ValueKind == JsonValueKind.String && long.TryParse(expProp.GetString(), out var parsed))
                    expUnix = parsed;

                if (expUnix > 0)
                {
                    var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    if (expUnix < nowUnix - 60)
                    {
                        var vnTime = DateTimeOffset.FromUnixTimeSeconds(expUnix).ToOffset(TimeSpan.FromHours(7));
                        return (true, vnTime.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture), email);
                    }
                }
            }

            return (false, string.Empty, email);
        }
        catch
        {
            return (false, string.Empty, null);
        }
    }

    /// <summary>
    /// Gửi OTP cho một tài khoản XANH SM theo Id:
    /// - Tự động clear RequestLog cũ ngay khi bấm Gửi OTP lại.
    /// - Ghi nhận từng giai đoạn gửi request & bắt response (Gửi OTP / LỖI KHÔNG LẤY ĐƯỢC OTP...).
    /// </summary>
    public async Task<GsmApiActionResult> SendOtpForAccountAsync(
        int accountId,
        string email,
        string password,
        CancellationToken cancellationToken = default)
    {
        var trimmedEmail = (email ?? string.Empty).Trim();

        // Bước 0: Tự động clear log cũ ngay khi bấm Gửi OTP (hoặc Gửi OTP lại)
        await UpdateAccountStateAndLogAsync(
            accountId,
            trimmedEmail,
            password,
            connectionState: "Đang gửi OTP...",
            newLog: string.Empty,
            clearExistingLog: true,
            resetConnection: true,
            cancellationToken: cancellationToken);

        if (string.IsNullOrWhiteSpace(trimmedEmail) || string.IsNullOrWhiteSpace(password))
        {
            const string msg = "LỖI KHÔNG LẤY ĐƯỢC OTP: Chưa nhập đầy đủ Email và Mật khẩu.";
            await UpdateAccountStateAndLogAsync(
                accountId,
                trimmedEmail,
                password,
                connectionState: "Chưa kết nối",
                newLog: $"[{NowTimeText()}] {msg}",
                clearExistingLog: false,
                resetConnection: true,
                cancellationToken: cancellationToken);
            return new GsmApiActionResult(false, 400, msg);
        }

        var url = $"{DefaultBaseUrl}/auth/v1/public/admin/login/otp/send";
        await UpdateAccountStateAndLogAsync(
            accountId,
            trimmedEmail,
            password,
            connectionState: "Đang gửi OTP...",
            newLog: $"[{NowTimeText()}] [1. GỬI OTP] POST /login/otp/send ({trimmedEmail}) → Đang chờ phản hồi...",
            clearExistingLog: false,
            resetConnection: false,
            cancellationToken: cancellationToken);

        var payload = new
        {
            email = trimmedEmail,
            password,
            platform = "website",
            aud = "admin_portal"
        };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("Origin", DefaultOriginUrl);
            req.Headers.TryAddWithoutValidation("Referer", DefaultOriginUrl + "/");

            using var res = await Http.SendAsync(req, cancellationToken);
            var body = await res.Content.ReadAsStringAsync(cancellationToken);
            var code = (int)res.StatusCode;
            var (apiOk, apiMessage) = InspectGsmApiResponse(res.IsSuccessStatusCode, code, body);

            if (apiOk)
            {
                // Trường hợp đặc biệt nếu API trả thẳng access_token không cần bước OTP
                var directToken = ExtractAccessTokenFromJson(body);
                if (!string.IsNullOrWhiteSpace(directToken))
                {
                    var bearer = NormalizeBearerToken(directToken);
                    var partnerId = await ResolvePartnerIdAutomaticallyAsync(body, bearer, cancellationToken);
                    await CompleteAccountConnectedAsync(accountId, trimmedEmail, password, bearer, partnerId, cancellationToken);
                    return new GsmApiActionResult(true, code, $"Đã kết nối tự động tài khoản {trimmedEmail}!", bearer, partnerId);
                }

                var okLog = $"[{NowTimeText()}] [GỬI OTP THÀNH CÔNG] HTTP {code} — {apiMessage} → Chờ nhập OTP & bấm Verify.";
                await UpdateAccountStateAndLogAsync(
                    accountId,
                    trimmedEmail,
                    password,
                    connectionState: "Chờ Verify OTP",
                    newLog: okLog,
                    clearExistingLog: false,
                    resetConnection: false,
                    cancellationToken: cancellationToken);

                return new GsmApiActionResult(true, code, $"Đã gửi mã OTP tới {trimmedEmail}. Vui lòng nhập mã OTP 6 số để Verify.");
            }

            var errDetail = $"LỖI KHÔNG LẤY ĐƯỢC OTP (HTTP {code}): {apiMessage}";
            await UpdateAccountStateAndLogAsync(
                accountId,
                trimmedEmail,
                password,
                connectionState: "Chưa kết nối",
                newLog: $"[{NowTimeText()}] [{errDetail}]",
                clearExistingLog: false,
                resetConnection: true,
                cancellationToken: cancellationToken);

            return new GsmApiActionResult(false, code, errDetail);
        }
        catch (Exception ex)
        {
            var exMsg = $"LỖI KHÔNG LẤY ĐƯỢC OTP (Lỗi mạng/Timeout): {ex.Message}";
            await UpdateAccountStateAndLogAsync(
                accountId,
                trimmedEmail,
                password,
                connectionState: "Chưa kết nối",
                newLog: $"[{NowTimeText()}] [{exMsg}]",
                clearExistingLog: false,
                resetConnection: true,
                cancellationToken: cancellationToken);

            return new GsmApiActionResult(false, 0, exMsg);
        }
    }

    /// <summary>
    /// Verify OTP cho một tài khoản XANH SM theo Id:
    /// - Ghi nhận giai đoạn gửi Verify OTP & bắt response.
    /// - Khi thành công: Tự động lấy Token + Partner ID, chuyển sang "Đã kết nối" và tự động clear RequestLog.
    /// </summary>
    public async Task<GsmApiActionResult> VerifyOtpForAccountAsync(
        int accountId,
        string email,
        string otp,
        string? password = null,
        CancellationToken cancellationToken = default)
    {
        var trimmedEmail = (email ?? string.Empty).Trim();
        var trimmedOtp = (otp ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(trimmedEmail) || string.IsNullOrWhiteSpace(trimmedOtp))
        {
            const string msg = "LỖI VERIFY OTP: Vui lòng nhập Email và mã OTP.";
            await UpdateAccountStateAndLogAsync(
                accountId,
                trimmedEmail,
                password,
                connectionState: "Chưa kết nối",
                newLog: $"[{NowTimeText()}] [{msg}]",
                clearExistingLog: false,
                resetConnection: false,
                cancellationToken: cancellationToken);
            return new GsmApiActionResult(false, 400, msg);
        }

        var url = $"{DefaultBaseUrl}/auth/v1/public/admin/login/otp/verify";
        await UpdateAccountStateAndLogAsync(
            accountId,
            trimmedEmail,
            password,
            connectionState: "Đang Verify OTP...",
            newLog: $"[{NowTimeText()}] [2. VERIFY OTP] POST /login/otp/verify (OTP: {trimmedOtp}) → Đang xác thực...",
            clearExistingLog: false,
            resetConnection: false,
            cancellationToken: cancellationToken);

        var payload = new
        {
            email = trimmedEmail,
            otp = trimmedOtp,
            platform = "website",
            aud = "admin_portal"
        };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("Origin", DefaultOriginUrl);
            req.Headers.TryAddWithoutValidation("Referer", DefaultOriginUrl + "/");

            using var res = await Http.SendAsync(req, cancellationToken);
            var body = await res.Content.ReadAsStringAsync(cancellationToken);
            var code = (int)res.StatusCode;
            var (apiOk, apiMessage) = InspectGsmApiResponse(res.IsSuccessStatusCode, code, body);

            if (!apiOk)
            {
                var errMsg = $"LỖI VERIFY OTP (HTTP {code}): {apiMessage}";
                await UpdateAccountStateAndLogAsync(
                    accountId,
                    trimmedEmail,
                    password,
                    connectionState: "Chưa kết nối",
                    newLog: $"[{NowTimeText()}] [{errMsg}]",
                    clearExistingLog: false,
                    resetConnection: false,
                    cancellationToken: cancellationToken);
                return new GsmApiActionResult(false, code, errMsg);
            }

            var token = ExtractAccessTokenFromJson(body);
            if (string.IsNullOrWhiteSpace(token))
            {
                var noTokenMsg = $"LỖI KHÔNG LẤY ĐƯỢC TOKEN (HTTP {code}): Response không chứa access_token ({apiMessage})";
                await UpdateAccountStateAndLogAsync(
                    accountId,
                    trimmedEmail,
                    password,
                    connectionState: "Chưa kết nối",
                    newLog: $"[{NowTimeText()}] [{noTokenMsg}]",
                    clearExistingLog: false,
                    resetConnection: false,
                    cancellationToken: cancellationToken);
                return new GsmApiActionResult(false, code, noTokenMsg);
            }

            var bearer = NormalizeBearerToken(token);
            await UpdateAccountStateAndLogAsync(
                accountId,
                trimmedEmail,
                password,
                connectionState: "Đang lấy Partner ID...",
                newLog: $"[{NowTimeText()}] [VERIFY OTP OK] Đã lấy Token → Đang tự động trích xuất Partner ID...",
                clearExistingLog: false,
                resetConnection: false,
                cancellationToken: cancellationToken);

            var partnerId = await ResolvePartnerIdAutomaticallyAsync(body, bearer, cancellationToken);

            // Chốt trạng thái Đã kết nối & tự động clear RequestLog
            await CompleteAccountConnectedAsync(accountId, trimmedEmail, password, bearer, partnerId, cancellationToken);

            return new GsmApiActionResult(
                true,
                code,
                $"Đã kết nối tài khoản XANH SM ({trimmedEmail}) thành công! Partner ID & Token đã được cập nhật tự động.",
                bearer,
                partnerId);
        }
        catch (Exception ex)
        {
            var exMsg = $"LỖI VERIFY OTP (Lỗi mạng/Timeout): {ex.Message}";
            await UpdateAccountStateAndLogAsync(
                accountId,
                trimmedEmail,
                password,
                connectionState: "Chưa kết nối",
                newLog: $"[{NowTimeText()}] [{exMsg}]",
                clearExistingLog: false,
                resetConnection: false,
                cancellationToken: cancellationToken);
            return new GsmApiActionResult(false, 0, exMsg);
        }
    }

    /// <summary>
    /// Đăng nhập trực tiếp (không qua OTP nếu tài khoản hỗ trợ) cho một tài khoản theo Id.
    /// </summary>
    public async Task<GsmApiActionResult> DirectLoginForAccountAsync(
        int accountId,
        string email,
        string password,
        CancellationToken cancellationToken = default)
    {
        var trimmedEmail = (email ?? string.Empty).Trim();

        await UpdateAccountStateAndLogAsync(
            accountId,
            trimmedEmail,
            password,
            connectionState: "Đang kết nối...",
            newLog: string.Empty,
            clearExistingLog: true,
            resetConnection: true,
            cancellationToken: cancellationToken);

        if (string.IsNullOrWhiteSpace(trimmedEmail) || string.IsNullOrWhiteSpace(password))
        {
            const string msg = "LỖI LOGIN: Chưa nhập đầy đủ Email và Mật khẩu.";
            await UpdateAccountStateAndLogAsync(
                accountId,
                trimmedEmail,
                password,
                connectionState: "Chưa kết nối",
                newLog: $"[{NowTimeText()}] [{msg}]",
                clearExistingLog: false,
                resetConnection: true,
                cancellationToken: cancellationToken);
            return new GsmApiActionResult(false, 400, msg);
        }

        var url = $"{DefaultBaseUrl}/auth/v1/public/admin/login";
        await UpdateAccountStateAndLogAsync(
            accountId,
            trimmedEmail,
            password,
            connectionState: "Đang kết nối...",
            newLog: $"[{NowTimeText()}] [LOGIN TRỰC TIẾP] POST /auth/v1/public/admin/login ({trimmedEmail})...",
            clearExistingLog: false,
            resetConnection: false,
            cancellationToken: cancellationToken);

        var payload = new
        {
            email = trimmedEmail,
            password,
            platform = "website"
        };

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("Origin", DefaultOriginUrl);
            req.Headers.TryAddWithoutValidation("Referer", DefaultOriginUrl + "/");

            using var res = await Http.SendAsync(req, cancellationToken);
            var body = await res.Content.ReadAsStringAsync(cancellationToken);
            var code = (int)res.StatusCode;
            var (apiOk, apiMessage) = InspectGsmApiResponse(res.IsSuccessStatusCode, code, body);

            if (!apiOk)
            {
                var errMsg = $"LỖI LOGIN TRỰC TIẾP (HTTP {code}): {apiMessage} → Vui lòng dùng nút 'Gửi OTP'.";
                await UpdateAccountStateAndLogAsync(
                    accountId,
                    trimmedEmail,
                    password,
                    connectionState: "Chưa kết nối",
                    newLog: $"[{NowTimeText()}] [{errMsg}]",
                    clearExistingLog: false,
                    resetConnection: true,
                    cancellationToken: cancellationToken);
                return new GsmApiActionResult(false, code, errMsg);
            }

            var token = ExtractAccessTokenFromJson(body);
            if (string.IsNullOrWhiteSpace(token))
            {
                var needOtpMsg = $"YÊU CẦU XÁC THỰC OTP (HTTP {code}): {apiMessage} → Hãy bấm 'Gửi OTP'.";
                await UpdateAccountStateAndLogAsync(
                    accountId,
                    trimmedEmail,
                    password,
                    connectionState: "Chưa kết nối",
                    newLog: $"[{NowTimeText()}] [{needOtpMsg}]",
                    clearExistingLog: false,
                    resetConnection: true,
                    cancellationToken: cancellationToken);
                return new GsmApiActionResult(false, code, needOtpMsg);
            }

            var bearer = NormalizeBearerToken(token);
            var partnerId = await ResolvePartnerIdAutomaticallyAsync(body, bearer, cancellationToken);
            await CompleteAccountConnectedAsync(accountId, trimmedEmail, password, bearer, partnerId, cancellationToken);

            return new GsmApiActionResult(true, code, $"Đã kết nối trực tiếp tài khoản {trimmedEmail} thành công!", bearer, partnerId);
        }
        catch (Exception ex)
        {
            var exMsg = $"LỖI LOGIN TRỰC TIẾP (Lỗi mạng/Timeout): {ex.Message}";
            await UpdateAccountStateAndLogAsync(
                accountId,
                trimmedEmail,
                password,
                connectionState: "Chưa kết nối",
                newLog: $"[{NowTimeText()}] [{exMsg}]",
                clearExistingLog: false,
                resetConnection: true,
                cancellationToken: cancellationToken);
            return new GsmApiActionResult(false, 0, exMsg);
        }
    }

    // Các overload tương thích ngược cho GsmIntegrationPanel
    public async Task<GsmApiActionResult> SendOtpAsync(
        string email,
        string password,
        string? partnerId = null,
        CancellationToken cancellationToken = default)
    {
        var acc = await ResolveOrCreateAccountByEmailAsync(email, password, cancellationToken);
        return await SendOtpForAccountAsync(acc.Id, email, password, cancellationToken);
    }

    public async Task<GsmApiActionResult> VerifyOtpAndConnectAsync(
        string email,
        string otp,
        string? password = null,
        string? partnerId = null,
        CancellationToken cancellationToken = default)
    {
        var acc = await ResolveOrCreateAccountByEmailAsync(email, password, cancellationToken);
        return await VerifyOtpForAccountAsync(acc.Id, email, otp, password, cancellationToken);
    }

    public async Task<GsmApiActionResult> DirectLoginAndConnectAsync(
        string email,
        string password,
        string? partnerId = null,
        CancellationToken cancellationToken = default)
    {
        var acc = await ResolveOrCreateAccountByEmailAsync(email, password, cancellationToken);
        return await DirectLoginForAccountAsync(acc.Id, email, password, cancellationToken);
    }

    public async Task DisconnectAccountAsync(int accountId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var config = await db.GsmLinkConfigs.FirstOrDefaultAsync(x => x.Id == accountId, cancellationToken);
        if (config is not null)
        {
            config.AccessToken = string.Empty;
            config.PartnerId = string.Empty;
            config.IsConnected = false;
            config.ConnectionState = "Chưa kết nối";
            config.RequestLog = string.Empty;
            config.LastStatusMessage = "Chưa kết nối";
            config.UpdatedAt = VietnamClock.Now;
            await db.SaveChangesAsync(cancellationToken);
        }
        await LoadAccountsAsync(cancellationToken);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var configs = await db.GsmLinkConfigs.ToListAsync(cancellationToken);
        var now = VietnamClock.Now;
        foreach (var config in configs)
        {
            config.AccessToken = string.Empty;
            config.PartnerId = string.Empty;
            config.IsConnected = false;
            config.ConnectionState = "Chưa kết nối";
            config.RequestLog = string.Empty;
            config.LastStatusMessage = "Chưa kết nối";
            config.UpdatedAt = now;
        }
        await db.SaveChangesAsync(cancellationToken);
        await LoadAccountsAsync(cancellationToken);
    }

    private async Task<GsmLinkConfig> ResolveOrCreateAccountByEmailAsync(
        string email,
        string? password,
        CancellationToken cancellationToken)
    {
        var trimmed = (email ?? string.Empty).Trim();
        var list = _cachedAccounts.Count > 0 ? _cachedAccounts : await LoadAccountsAsync(cancellationToken);

        var match = list.FirstOrDefault(x => string.Equals(x.Email, trimmed, StringComparison.OrdinalIgnoreCase))
                    ?? list.FirstOrDefault(x => string.IsNullOrWhiteSpace(x.Email))
                    ?? list.FirstOrDefault();

        if (match is not null)
            return match;

        return await AddAccountAsync(trimmed, password, cancellationToken);
    }

    private async Task UpdateAccountStateAndLogAsync(
        int accountId,
        string email,
        string? password,
        string connectionState,
        string newLog,
        bool clearExistingLog,
        bool resetConnection,
        CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var config = await db.GsmLinkConfigs.FirstOrDefaultAsync(x => x.Id == accountId, cancellationToken);
        if (config is null)
            return;

        if (!string.IsNullOrWhiteSpace(email))
            config.Email = email.Trim();
        if (!string.IsNullOrEmpty(password))
            config.Password = password;

        if (resetConnection)
        {
            config.IsConnected = false;
            config.AccessToken = string.Empty;
            config.PartnerId = string.Empty;
        }

        config.ConnectionState = connectionState;

        if (clearExistingLog)
        {
            config.RequestLog = string.IsNullOrWhiteSpace(newLog) ? string.Empty : newLog;
        }
        else if (!string.IsNullOrWhiteSpace(newLog))
        {
            config.RequestLog = string.IsNullOrWhiteSpace(config.RequestLog)
                ? newLog
                : $"{config.RequestLog}\n{newLog}";
        }

        config.LastStatusMessage = string.IsNullOrWhiteSpace(newLog) ? connectionState : newLog;
        config.UpdatedAt = VietnamClock.Now;

        await db.SaveChangesAsync(cancellationToken);
        _cachedAccounts = await db.GsmLinkConfigs.OrderBy(x => x.Id).ToListAsync(cancellationToken);
        AuthChanged?.Invoke();
    }

    private async Task CompleteAccountConnectedAsync(
        int accountId,
        string email,
        string? password,
        string bearerToken,
        string partnerId,
        CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var config = await db.GsmLinkConfigs.FirstOrDefaultAsync(x => x.Id == accountId, cancellationToken);
        if (config is null)
            return;

        var now = VietnamClock.Now;
        config.Email = email.Trim();
        if (!string.IsNullOrEmpty(password))
            config.Password = password;

        config.AccessToken = bearerToken;
        config.PartnerId = partnerId;
        config.IsConnected = true;
        config.ConnectionState = "Đã kết nối";
        config.RequestLog = string.Empty; // Tự động clear log khi Đã kết nối
        config.LastConnectedAt = now;
        config.LastStatusMessage = $"Đã kết nối lúc {now:dd/MM/yyyy HH:mm:ss}";
        config.UpdatedAt = now;

        await db.SaveChangesAsync(cancellationToken);
        _cachedAccounts = await db.GsmLinkConfigs.OrderBy(x => x.Id).ToListAsync(cancellationToken);
        AuthChanged?.Invoke();
    }

    private static string NowTimeText() => VietnamClock.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private static (bool IsSuccess, string Detail) InspectGsmApiResponse(bool httpSuccess, int statusCode, string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return httpSuccess
                ? (true, $"OK (HTTP {statusCode})")
                : (false, $"Không có nội dung phản hồi từ máy chủ (HTTP {statusCode})");
        }

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                var extractedMsg = ExtractMessageFromJsonElement(root);

                // Một số endpoint trả HTTP 200 nhưng body báo lỗi logic {"code": 400, ...} hoặc {"success": false}
                if (root.TryGetProperty("success", out var succProp) && succProp.ValueKind == JsonValueKind.False)
                {
                    return (false, !string.IsNullOrWhiteSpace(extractedMsg) ? extractedMsg : Truncate(rawBody, 220));
                }

                if (root.TryGetProperty("code", out var codeProp))
                {
                    if (codeProp.ValueKind == JsonValueKind.Number && codeProp.TryGetInt32(out var apiCode) && apiCode >= 400)
                    {
                        return (false, !string.IsNullOrWhiteSpace(extractedMsg) ? $"Code {apiCode}: {extractedMsg}" : Truncate(rawBody, 220));
                    }
                    if (codeProp.ValueKind == JsonValueKind.String)
                    {
                        var codeText = codeProp.GetString() ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(codeText) &&
                            !string.Equals(codeText, "0", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(codeText, "200", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(codeText, "SUCCESS", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(codeText, "OK", StringComparison.OrdinalIgnoreCase) &&
                            !httpSuccess)
                        {
                            return (false, !string.IsNullOrWhiteSpace(extractedMsg) ? $"{codeText}: {extractedMsg}" : Truncate(rawBody, 220));
                        }
                    }
                }

                var finalDetail = !string.IsNullOrWhiteSpace(extractedMsg)
                    ? extractedMsg
                    : (httpSuccess ? "Phản hồi hợp lệ" : Truncate(rawBody, 220));

                return (httpSuccess, finalDetail);
            }
        }
        catch
        {
            // Raw text / HTML error body
        }

        return (httpSuccess, Truncate(rawBody, 220));
    }

    private static string ExtractMessageFromJsonElement(JsonElement el)
    {
        string[] keys = ["message", "msg", "error_description", "error", "detail", "title"];
        foreach (var k in keys)
        {
            if (el.TryGetProperty(k, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.String)
                {
                    var s = prop.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(s))
                        return s;
                }
                else if (prop.ValueKind == JsonValueKind.Object)
                {
                    var nested = ExtractMessageFromJsonElement(prop);
                    if (!string.IsNullOrWhiteSpace(nested))
                        return nested;
                }
            }
        }

        if (el.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
        {
            var metaMsg = ExtractMessageFromJsonElement(meta);
            if (!string.IsNullOrWhiteSpace(metaMsg))
                return metaMsg;
        }

        if (el.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            var dataMsg = ExtractMessageFromJsonElement(data);
            if (!string.IsNullOrWhiteSpace(dataMsg))
                return dataMsg;
        }

        return string.Empty;
    }

    /// <summary>
    /// Tự động lấy Partner ID theo thứ tự ưu tiên:
    /// 1. JSON response trả về từ Verify OTP / Login.
    /// 2. Giải mã payload JWT của Bearer Access Token (claims: partner_id, partnerId, partner_ids, org_id...).
    /// 3. Gọi endpoint profile của GSM Admin Portal bằng Bearer Token vừa nhận.
    /// 4. Fallback về DefaultPartnerId của hệ thống nhượng quyền Nam Thắng nếu tài khoản dùng chung Partner ID tổng.
    /// </summary>
    private async Task<string> ResolvePartnerIdAutomaticallyAsync(
        string authResponseBody,
        string bearerToken,
        CancellationToken cancellationToken)
    {
        // 1. Tìm trực tiếp trong JSON response của Verify OTP / Login
        var fromAuthBody = TryExtractPartnerIdFromJson(authResponseBody);
        if (!string.IsNullOrWhiteSpace(fromAuthBody))
            return fromAuthBody;

        // 2. Giải mã JWT payload của Access Token
        var fromJwt = TryExtractPartnerIdFromJwt(bearerToken);
        if (!string.IsNullOrWhiteSpace(fromJwt))
            return fromJwt;

        // 3. Thử truy vấn nhanh profile Admin từ GSM API
        string[] profilePaths =
        [
            "/auth/v1/public/admin/profile",
            "/auth/v1/public/admin/me",
            "/user/v1/public/admin/profile"
        ];

        foreach (var path in profilePaths)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(4));

                using var req = new HttpRequestMessage(HttpMethod.Get, $"{DefaultBaseUrl}{path}");
                req.Headers.TryAddWithoutValidation("Accept", "application/json");
                req.Headers.TryAddWithoutValidation("Authorization", bearerToken);
                req.Headers.TryAddWithoutValidation("Origin", DefaultOriginUrl);
                req.Headers.TryAddWithoutValidation("Referer", DefaultOriginUrl + "/");

                using var res = await Http.SendAsync(req, cts.Token);
                if (!res.IsSuccessStatusCode)
                    continue;

                var profileBody = await res.Content.ReadAsStringAsync(cts.Token);
                var fromProfile = TryExtractPartnerIdFromJson(profileBody);
                if (!string.IsNullOrWhiteSpace(fromProfile))
                    return fromProfile;
            }
            catch
            {
                // Bỏ qua nếu endpoint profile không mở hoặc timeout
            }
        }

        // 4. Fallback Partner ID nhượng quyền mặc định của hệ thống Xanh SM Nam Thắng
        return DefaultPartnerId;
    }

    private static string? TryExtractPartnerIdFromJwt(string bearerToken)
    {
        try
        {
            var rawToken = bearerToken.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? bearerToken[7..].Trim()
                : bearerToken.Trim();

            var parts = rawToken.Split('.');
            if (parts.Length < 2)
                return null;

            var payloadBase64 = parts[1]
                .Replace('-', '+')
                .Replace('_', '/');

            switch (payloadBase64.Length % 4)
            {
                case 2: payloadBase64 += "=="; break;
                case 3: payloadBase64 += "="; break;
            }

            var jsonBytes = Convert.FromBase64String(payloadBase64);
            var payloadJson = Encoding.UTF8.GetString(jsonBytes);
            return TryExtractPartnerIdFromJson(payloadJson);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryExtractPartnerIdFromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            return FindPartnerIdRecursive(doc.RootElement, depth: 0);
        }
        catch
        {
            return null;
        }
    }

    private static string? FindPartnerIdRecursive(JsonElement element, int depth)
    {
        if (depth > 5)
            return null;

        if (element.ValueKind == JsonValueKind.Object)
        {
            string[] exactKeys = ["partner_id", "partnerId", "partner_uuid", "partnerUuid", "organization_id", "org_id"];
            foreach (var key in exactKeys)
            {
                if (element.TryGetProperty(key, out var val))
                {
                    if (val.ValueKind == JsonValueKind.String)
                    {
                        var str = val.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(str) && str.Length >= 8)
                            return str;
                    }
                }
            }

            string[] arrayKeys = ["partner_ids", "partnerIds", "partners"];
            foreach (var key in arrayKeys)
            {
                if (element.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            var str = item.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(str) && str.Length >= 8)
                                return str;
                        }
                        else if (item.ValueKind == JsonValueKind.Object)
                        {
                            if (TryGetString(item, "partner_id", out var pid1) && pid1 is { Length: >= 8 }) return pid1;
                            if (TryGetString(item, "id", out var pid2) && pid2 is { Length: >= 8 }) return pid2;
                        }
                    }
                }
            }

            if (element.TryGetProperty("partner", out var partnerObj) && partnerObj.ValueKind == JsonValueKind.Object)
            {
                if (TryGetString(partnerObj, "partner_id", out var p1) && p1 is { Length: >= 8 }) return p1;
                if (TryGetString(partnerObj, "id", out var p2) && p2 is { Length: >= 8 }) return p2;
            }

            foreach (var prop in element.EnumerateObject())
            {
                if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    var found = FindPartnerIdRecursive(prop.Value, depth + 1);
                    if (!string.IsNullOrWhiteSpace(found))
                        return found;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var found = FindPartnerIdRecursive(item, depth + 1);
                if (!string.IsNullOrWhiteSpace(found))
                    return found;
            }
        }

        return null;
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

    private async Task<List<GsmLinkConfig>> EnsureConnectedAccountsAsync(CancellationToken cancellationToken)
    {
        var accounts = _cachedAccounts.Count > 0
            ? _cachedAccounts
            : (await LoadAccountsAsync(cancellationToken)).ToList();

        var connected = accounts
            .Where(x => x.IsConnected && !string.IsNullOrWhiteSpace(x.AccessToken))
            .ToList();

        if (connected.Count == 0)
        {
            throw new InvalidOperationException(
                "Chưa có Tài khoản XANH SM nào ở trạng thái Đã kết nối. Vui lòng Gửi OTP & Verify tại mục Quản lý Liên kết (/link-management).");
        }

        return connected;
    }

    private async Task MarkAccountTokenExpiredAsync(int accountId, int statusCode, string detail, CancellationToken cancellationToken)
    {
        await UpdateAccountStateAndLogAsync(
            accountId,
            email: string.Empty,
            password: null,
            connectionState: "Chưa kết nối",
            newLog: $"[{NowTimeText()}] [PHIÊN HẾT HẠN - HTTP {statusCode}] {detail} → Vui lòng Gửi OTP kết nối lại.",
            clearExistingLog: true,
            resetConnection: true,
            cancellationToken: cancellationToken);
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
        var connectedAccounts = await EnsureConnectedAccountsAsync(cancellationToken);
        var accountsByPartner = connectedAccounts
            .GroupBy(x => string.IsNullOrWhiteSpace(x.PartnerId) ? DefaultPartnerId : x.PartnerId.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToList();

        var fromTs = ToVietnamUnixSeconds(startTime);
        var toTs = ToVietnamUnixSeconds(endTime);
        const int limit = 100;
        var rawItems = new List<(string OrderId, decimal Amount, long CreatedAtUnix)>();

        foreach (var partnerGroup in accountsByPartner)
        {
            Exception? lastGroupError = null;
            foreach (var acc in partnerGroup)
            {
                var token = NormalizeBearerToken(acc.AccessToken);
                var page = 1;
                var succeeded = true;

                while (!cancellationToken.IsCancellationRequested)
                {
                    ReportProgress($"Đang tải GSM Transactions (Tip) [{acc.Email}] - trang {page}...");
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
                    var statusCode = (int)res.StatusCode;
                    if (!res.IsSuccessStatusCode)
                    {
                        var (_, detail) = InspectGsmApiResponse(false, statusCode, body);
                        if (statusCode is 401 or 403)
                            await MarkAccountTokenExpiredAsync(acc.Id, statusCode, detail, cancellationToken);

                        lastGroupError = new InvalidOperationException($"Lỗi gọi GSM Transactions ({acc.Email}) HTTP {statusCode}: {detail}");
                        succeeded = false;
                        break;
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

                if (succeeded)
                {
                    lastGroupError = null;
                    break;
                }
            }

            if (lastGroupError is not null)
                throw lastGroupError;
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
    /// 2. ORDER.gs: Lấy danh sách đơn hàng GSM theo mảng trạng thái truyền vào (mặc định COMPLETED, IN PROCESS, SCHEDULING; hoặc COMPLETED khi lọc Cuốc hoàn thành),
    /// tự động convert Đặt cuốc bắt đầu / Đặt cuốc kết thúc sang Unix seconds (GMT+7, Asia/Saigon),
    /// ghép Số Tài (từ biển số trong SQLite), Khu vực (LEFT(Số Tài, 2)) và tiền Tip (từ GsmTransactions),
    /// sắp xếp theo Số Tài tăng dần và lưu vào bảng SQLite GsmOrders.
    /// </summary>
    public async Task<List<GsmOrderRecord>> FetchAndSaveOrdersAsync(
        DateTime startTime,
        DateTime endTime,
        CancellationToken cancellationToken = default,
        string[]? orderStatuses = null)
    {
        ValidateDateRange(startTime, endTime);
        var connectedAccounts = await EnsureConnectedAccountsAsync(cancellationToken);
        var accountsByPartner = connectedAccounts
            .GroupBy(x => string.IsNullOrWhiteSpace(x.PartnerId) ? DefaultPartnerId : x.PartnerId.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToList();

        var effectiveStatuses = orderStatuses is { Length: > 0 }
            ? orderStatuses
            : ["COMPLETED", "IN PROCESS", "SCHEDULING"];
        var baseFilter = BuildOrderFilterPayload(startTime, endTime, statusFilter: null, overrideOrderStatuses: effectiveStatuses);
        var fromTs = ConvertOrderDateTimeToUnixSeconds(startTime);
        var toTs = ConvertOrderDateTimeToUnixSeconds(endTime);
        var statusSummary = string.Join(", ", effectiveStatuses);
        const int limit = 100;

        var plateToVehicleNo = await BuildPlateToVehicleNoLookupAsync(cancellationToken);
        var tipByOrderId = await BuildTipLookupByOrderIdAsync(cancellationToken);

        var fetchedOrders = new List<GsmOrderRecord>();
        var now = VietnamClock.Now;

        foreach (var partnerGroup in accountsByPartner)
        {
            var partnerId = partnerGroup.Key;
            Exception? lastGroupError = null;

            foreach (var acc in partnerGroup)
            {
                var token = NormalizeBearerToken(acc.AccessToken);
                string? lastOrderId = null;
                var batchNumber = 1;
                var succeeded = true;

                while (!cancellationToken.IsCancellationRequested)
                {
                    ReportProgress(
                        $"Đang Search GSM Orders [{acc.Email}] - lượt {batchNumber} (statuses=[{statusSummary}], from={fromTs}, to={toTs}, đã lấy {fetchedOrders.Count:N0} đơn)...");

                    var payloadObj = new Dictionary<string, object?>(baseFilter)
                    {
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
                    var statusCode = (int)res.StatusCode;
                    if (!res.IsSuccessStatusCode)
                    {
                        var (_, detail) = InspectGsmApiResponse(false, statusCode, body);
                        if (statusCode is 401 or 403)
                            await MarkAccountTokenExpiredAsync(acc.Id, statusCode, detail, cancellationToken);

                        lastGroupError = new InvalidOperationException($"Lỗi gọi GSM Orders ({acc.Email}) HTTP {statusCode}: {detail}");
                        succeeded = false;
                        break;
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
                        var customerName = FirstNonEmpty(
                            GetNestedString(o, "customer", "name"),
                            GetNestedString(o, "customer", "full_name"),
                            GetJsonString(o, "customer_name"));
                        var driverName = GetNestedString(o, "driver", "name");
                        var driverPhone = NormalizePhone(GetNestedString(o, "driver", "phone_number"));
                        var rawPlate = GetNestedString(o, "vehicle", "license_plate");
                        var formattedPlate = FormatLicensePlate(rawPlate);

                        var status = GetJsonString(o, "status");
                        var distance = GetJsonDecimal(o, "distance");
                        var totalFee = ConvertStringToCurrency(GetJsonString(o, "total_fee_display"));
                        var totalPay = ConvertStringToCurrency(GetJsonString(o, "total_pay_display"));
                        var paymentMethod = GetJsonString(o, "payment_method");
                        var pickUpAddress = FirstNonEmpty(
                            GetJsonString(o, "pick_up_address"),
                            GetJsonString(o, "pickup_address"),
                            GetNestedString(o, "pick_up", "address"),
                            GetNestedString(o, "pickup", "address"));
                        var dropOffAddress = FirstNonEmpty(
                            GetJsonString(o, "drop_off_address"),
                            GetJsonString(o, "dropoff_address"),
                            GetNestedString(o, "drop_off", "address"),
                            GetNestedString(o, "dropoff", "address"));
                        var serviceName = FirstNonEmpty(
                            GetJsonString(o, "service_name"),
                            GetJsonString(o, "service_type"),
                            GetNestedString(o, "service", "name"));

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
                            CustomerName = customerName,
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
                            PickUpAddress = pickUpAddress,
                            DropOffAddress = dropOffAddress,
                            ServiceName = serviceName,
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

                if (succeeded)
                {
                    lastGroupError = null;
                    break;
                }
            }

            if (lastGroupError is not null)
                throw lastGroupError;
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
        CancellationToken cancellationToken = default,
        string[]? orderStatuses = null)
    {
        ValidateDateRange(startTime, endTime);
        var connectedAccounts = await EnsureConnectedAccountsAsync(cancellationToken);
        var accountsByPartner = connectedAccounts
            .GroupBy(x => string.IsNullOrWhiteSpace(x.PartnerId) ? DefaultPartnerId : x.PartnerId.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToList();

        var effectiveStatuses = orderStatuses is { Length: > 0 }
            ? orderStatuses
            : ["CANCELLED"];
        var baseFilter = BuildOrderFilterPayload(startTime, endTime, statusFilter: "cancelled", overrideOrderStatuses: effectiveStatuses);
        var fromTs = ConvertOrderDateTimeToUnixSeconds(startTime);
        var toTs = ConvertOrderDateTimeToUnixSeconds(endTime);
        var statusSummary = string.Join(", ", effectiveStatuses);
        const int limit = 100;

        var plateToVehicleNo = await BuildPlateToVehicleNoLookupAsync(cancellationToken);
        var fetchedCancels = new List<GsmCancelOrderRecord>();
        var now = VietnamClock.Now;

        foreach (var partnerGroup in accountsByPartner)
        {
            var partnerId = partnerGroup.Key;
            Exception? lastGroupError = null;

            foreach (var acc in partnerGroup)
            {
                var token = NormalizeBearerToken(acc.AccessToken);
                string? lastOrderId = null;
                var batchNumber = 1;
                var succeeded = true;

                while (!cancellationToken.IsCancellationRequested)
                {
                    ReportProgress(
                        $"Đang Search GSM CancelOrders [{acc.Email}] - lượt {batchNumber} (statuses=[{statusSummary}], from={fromTs}, to={toTs}, đã lấy {fetchedCancels.Count:N0} đơn hủy)...");

                    var payloadObj = new Dictionary<string, object?>(baseFilter)
                    {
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
                    var statusCode = (int)res.StatusCode;
                    if (!res.IsSuccessStatusCode)
                    {
                        var (_, detail) = InspectGsmApiResponse(false, statusCode, body);
                        if (statusCode is 401 or 403)
                            await MarkAccountTokenExpiredAsync(acc.Id, statusCode, detail, cancellationToken);

                        lastGroupError = new InvalidOperationException($"Lỗi gọi GSM CancelOrders ({acc.Email}) HTTP {statusCode}: {detail}");
                        succeeded = false;
                        break;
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
                        var customerName = FirstNonEmpty(
                            GetNestedString(o, "customer", "name"),
                            GetNestedString(o, "customer", "full_name"),
                            GetJsonString(o, "customer_name"));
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
                        var pickUpAddress = FirstNonEmpty(
                            GetJsonString(o, "pick_up_address"),
                            GetJsonString(o, "pickup_address"),
                            GetNestedString(o, "pick_up", "address"),
                            GetNestedString(o, "pickup", "address"));
                        var dropOffAddress = FirstNonEmpty(
                            GetJsonString(o, "drop_off_address"),
                            GetJsonString(o, "dropoff_address"),
                            GetNestedString(o, "drop_off", "address"),
                            GetNestedString(o, "dropoff", "address"));
                        var cancelReason = GetJsonString(o, "cancel_reason");
                        var serviceName = FirstNonEmpty(
                            GetJsonString(o, "service_name"),
                            GetJsonString(o, "service_type"),
                            GetNestedString(o, "service", "name"));

                        var createTime = FromUnixSecondsToVietnamText(GetJsonLong(o, "create_time"));
                        var orderTime = FromUnixSecondsToVietnamText(GetJsonLong(o, "order_time"));
                        var completedTime = FromUnixSecondsToVietnamText(GetJsonLong(o, "completed_time"));

                        var (vehicleNo, areaCode) = ResolveVehicleFromGpsMap(plateToVehicleNo, formattedPlate, rawPlate);

                        fetchedCancels.Add(new GsmCancelOrderRecord
                        {
                            AreaCode = areaCode,
                            OrderId = orderId,
                            CustomerPhone = customerPhone,
                            CustomerName = customerName,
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
                            ServiceName = serviceName,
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

                if (succeeded)
                {
                    lastGroupError = null;
                    break;
                }
            }

            if (lastGroupError is not null)
                throw lastGroupError;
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

    /// <summary>
    /// 54 tiêu đề cột chuẩn A1:BB1 (A1:BA1 từ orders.xlsx + BB1 là Số tài).
    /// </summary>
    public static readonly IReadOnlyList<string> ExportHeadersAtoBB =
    [
        "Order ID", "Status", "Source", "Platform", "Service Type", "Service Name", "Travel Mode",
        "Create Time", "Order Time", "Completed Time", "Customer Phone Number", "Corporate ID",
        "Partner Id", "Partner Trip Id", "Partner Discount", "Partner Voucher Code",
        "Driver Phone Number", "Vehicle", "Driver Vehicle Plate", "Sap Contract Type",
        "Sap Profile Id", "Depot", "Hub", "Pickup City", "Pick Up Address", "Drop Off Address",
        "Drop off count", "Distance", "Insurance Provider Code", "Payment Method", "COD",
        "Base Fee", "Surcharge Fee", "Discount", "Tip Amount", "Applicable Fee",
        "Total Delivery Fee", "Total Item Amount", "Total Promo Amount", "Subtotal Cart Items",
        "Total Order Paid", "Total Fee Display", "Total Pay Display", "Item", "Store ID",
        "Store Name", "Brand ID", "Brand Name", "Cancel Reason", "Cancel Code", "Cancel Key",
        "Detail Reason", "Cancel By",
        "Số tài"
    ];

    private static readonly string[] ExportDisplayFields =
    [
        "order_id", "status", "food_statuses", "source", "platform", "service_type",
        "service_name", "travel_mode", "create_time", "order_time", "completed_time",
        "customer_phone_number", "corporate_id", "partner_id", "partner_trip_id",
        "partner_discount", "partner_voucher_code", "driver_phone_number", "vehicle",
        "driver_vehicle_plate", "driver_sap_contract_type", "sap_profile_id",
        "driver_depot", "driver_hub", "pickup_city", "pick_up_address",
        "drop_off_address", "drop_off_count", "distance", "insurance_provider_code",
        "payment_method", "cod_value", "base_fee", "surcharge_fee", "discount",
        "tip_amount", "applicable_fee", "total_delivery_fee", "total_item_amount",
        "total_promo_amount", "subtotal_cart_items", "total_order_paid",
        "total_fee_display", "total_pay_display", "item", "food_codes", "store_id",
        "store_name", "brand_id", "brand_name", "cancel_reason", "cancel_code",
        "cancel_key", "detail_reason", "cancel_by", "staff_email", "rating",
        "rating_comment", "shuttle_pricing_mode", "drop_off_city", "seat_quantity",
        "pickup_address_note"
    ];

    /// <summary>
    /// Tìm kiếm nhanh cuốc xe trên /app-management/xanh-sm (không gọi Transactions/Tip vì Tip chạy tách biệt):
    /// - Đặt cuốc bắt đầu (startTime)
    /// - Đặt cuốc kết thúc (endTime, tối đa 30 ngày)
    /// - Trạng thái: "all" (Lấy toàn bộ), "completed" (Cuốc hoàn thành), "cancelled" (Cuốc Hủy)
    /// </summary>
    public async Task<List<XanhSmTripRow>> SearchXanhSmTripsAsync(
        DateTime startTime,
        DateTime endTime,
        string statusFilter = "all",
        CancellationToken cancellationToken = default)
    {
        ValidateDateRange(startTime, endTime);
        var normalizedFilter = NormalizeStatusFilterKey(statusFilter);

        // Kiểm tra danh sách GPS Online: nếu chưa có danh sách cập nhật mới trong ngày hôm nay thì tự động run trước để map Biển số → Số tài
        await EnsureDailyGpsOnlineUpdatedAsync(cancellationToken);

        List<GsmOrderRecord> orders = [];
        List<GsmCancelOrderRecord> cancels = [];

        if (normalizedFilter == "completed")
        {
            var completedStatuses = ConvertStatusFilterToOrderStatuses("completed") ?? ["COMPLETED"];
            ReportProgress("Đang tải Cuốc hoàn thành (order_statuses=[COMPLETED]) từ GSM API & map Số tài từ GPS Online...");
            orders = await FetchAndSaveOrdersAsync(startTime, endTime, cancellationToken, completedStatuses);
        }
        else if (normalizedFilter == "cancelled")
        {
            var cancelledStatuses = ConvertStatusFilterToOrderStatuses("cancelled") ?? ["CANCELLED"];
            ReportProgress("Đang tải Cuốc Hủy (order_statuses=[CANCELLED]) từ GSM API & map Số tài từ GPS Online...");
            cancels = await FetchAndSaveCancelOrdersAsync(startTime, endTime, cancellationToken, cancelledStatuses);
        }
        else
        {
            ReportProgress("Đang tải toàn bộ Cuốc xe (Orders + CancelOrders) từ GSM API & map Số tài từ GPS Online...");
            orders = await FetchAndSaveOrdersAsync(
                startTime,
                endTime,
                cancellationToken,
                ["COMPLETED", "IN PROCESS", "SCHEDULING"]);
            cancels = await FetchAndSaveCancelOrdersAsync(
                startTime,
                endTime,
                cancellationToken,
                ["CANCELLED"]);
        }

        return BuildUnifiedXanhSmRows(orders, cancels, normalizedFilter);
    }

    /// <summary>
    /// Search dữ liệu đã được đồng bộ về Local SQLite (GsmExportCurrents) từ nút "Đồng bộ (GSM)":
    /// - Nếu có Mã chuyến đi (orderIdQuery): tìm trực tiếp theo OrderId trong dữ liệu local đã đồng bộ.
    /// - Nếu Mã chuyến đi trống: lọc dữ liệu local theo khoảng [startTime, endTime] và Trạng thái (all / completed / cancelled).
    /// </summary>
    public async Task<List<XanhSmTripRow>> SearchLocalSyncedTripsAsync(
        DateTime startTime,
        DateTime endTime,
        string statusFilter = "all",
        string? orderIdQuery = null,
        CancellationToken cancellationToken = default)
    {
        var cleanOrderId = orderIdQuery?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(cleanOrderId))
            ValidateDateRange(startTime, endTime);

        var normalizedFilter = NormalizeStatusFilterKey(statusFilter);
        var plateToVehicleNo = await BuildPlateToVehicleNoLookupAsync(cancellationToken);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureArchiveTableReadyAsync(db, cancellationToken);
        var records = await db.GsmExportCurrents
            .OrderBy(x => x.RowOrder)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);

        var updatedSoHieuInDb = false;
        foreach (var r in records)
        {
            var curSoHieu = FirstNonEmpty(r.SoHieu == "-" ? null : r.SoHieu, r.VehicleNo == "-" ? null : r.VehicleNo);
            if (string.IsNullOrWhiteSpace(curSoHieu) && !string.IsNullOrWhiteSpace(r.LicensePlate))
            {
                var (mappedVeh, mappedArea) = ResolveVehicleFromGpsMap(plateToVehicleNo, r.LicensePlate, r.LicensePlate);
                if (!string.IsNullOrWhiteSpace(mappedVeh))
                {
                    r.SoHieu = mappedVeh;
                    r.VehicleNo = mappedVeh;
                    if (!string.IsNullOrWhiteSpace(mappedArea))
                        r.AreaCode = mappedArea;
                    r.CellsAtoBBJson = PatchCellsJsonVehicleNo(r.CellsAtoBBJson, mappedVeh);
                    updatedSoHieuInDb = true;
                }
            }
        }
        if (updatedSoHieuInDb)
            await db.SaveChangesAsync(cancellationToken);

        IEnumerable<GsmExportCurrentRecord> filtered = records;

        if (!string.IsNullOrWhiteSpace(cleanOrderId))
        {
            filtered = filtered.Where(r =>
                !string.IsNullOrWhiteSpace(r.OrderId) &&
                r.OrderId.Contains(cleanOrderId, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            if (normalizedFilter == "completed")
            {
                filtered = filtered.Where(r =>
                    string.Equals(r.Status?.Trim(), "COMPLETED", StringComparison.OrdinalIgnoreCase));
            }
            else if (normalizedFilter == "cancelled")
            {
                filtered = filtered.Where(r =>
                    string.Equals(r.Status?.Trim(), "CANCELLED", StringComparison.OrdinalIgnoreCase));
            }

            filtered = filtered.Where(r => IsLocalRecordWithinDateRange(r, startTime, endTime));
        }

        var matchedList = filtered.ToList();
        var result = new List<XanhSmTripRow>(matchedList.Count);
        for (var i = 0; i < matchedList.Count; i++)
        {
            var r = matchedList[i];
            var vehicleNo = r.VehicleNo;
            var areaCode = r.AreaCode;
            if ((string.IsNullOrWhiteSpace(vehicleNo) || vehicleNo == "-") && !string.IsNullOrWhiteSpace(r.LicensePlate))
            {
                var (mappedVeh, mappedArea) = ResolveVehicleFromGpsMap(plateToVehicleNo, r.LicensePlate, r.LicensePlate);
                if (!string.IsNullOrWhiteSpace(mappedVeh))
                {
                    vehicleNo = mappedVeh;
                    areaCode = mappedArea;
                }
            }

            result.Add(MapExportRecordToTripRow(r, i + 1, vehicleNo, areaCode));
        }

        return result;
    }

    private static bool IsLocalRecordWithinDateRange(GsmExportCurrentRecord r, DateTime startTime, DateTime endTime)
    {
        var timeCandidate = !string.IsNullOrWhiteSpace(r.CreateTime) ? r.CreateTime : r.OrderTime;
        if (TryParseOrderDateTime(timeCandidate, out var rowTime))
            return rowTime >= startTime && rowTime <= endTime;

        if (r.FromDate != default && r.ToDate != default)
            return r.FromDate < endTime && r.ToDate > startTime;

        return true;
    }

    /// <summary>
    /// Đồng bộ 1 chuyến đi theo Mã chuyến đi (Order ID):
    /// 1. Gọi GET https://admin-api.vn.gsm-api.net/order-statistic/v1/public/admin/order-detail/cancelled-driver/{orderId}
    /// 2. Kết hợp tra cứu thông tin đầy đủ của đơn hàng theo mốc thời gian ULID (nếu API cancelled-driver trả mảng rỗng cho đơn khách hủy / đơn hoàn thành),
    ///    map Biển số → Số tài từ GPS Online và lưu/cập nhật vào bảng SQLite local GsmExportCurrents.
    /// </summary>
    public async Task<GsmOrderByIdSyncResult> SyncOrderByIdToDataCurrentAsync(
        string orderId,
        CancellationToken cancellationToken = default)
    {
        var cleanOrderId = (orderId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleanOrderId))
            throw new InvalidOperationException("Vui lòng nhập Mã chuyến đi cần đồng bộ.");

        var connectedAccounts = await EnsureConnectedAccountsAsync(cancellationToken);
        await EnsureDailyGpsOnlineUpdatedAsync(cancellationToken);
        var plateToVehicleNo = await BuildPlateToVehicleNoLookupAsync(cancellationToken);
        var driverNameByPhone = await BuildDriverNameByPhoneLookupAsync(cancellationToken);

        var cancelledDriversJson = new List<string>();
        JsonElement? matchedOrderElement = null;
        JsonElement? firstCancelledDriverObj = null;
        var cancelledDriverHttpOk = false;
        Exception? lastApiError = null;

        foreach (var acc in connectedAccounts)
        {
            var token = NormalizeBearerToken(acc.AccessToken);
            var partnerId = string.IsNullOrWhiteSpace(acc.PartnerId) ? DefaultPartnerId : acc.PartnerId.Trim();

            try
            {
                // 1. Gửi request GET /order-statistic/v1/public/admin/order-detail/cancelled-driver/{orderId}
                var detailPath = $"/order-statistic/v1/public/admin/order-detail/cancelled-driver/{Uri.EscapeDataString(cleanOrderId)}";
                ReportProgress($"🔍 Đang gửi GET {detailPath} ({acc.Email})...");

                using var detailReq = new HttpRequestMessage(HttpMethod.Get, $"{DefaultBaseUrl}{detailPath}");
                AddGsmPortalHeaders(detailReq, token);

                using var detailRes = await Http.SendAsync(detailReq, cancellationToken);
                var detailBody = await detailRes.Content.ReadAsStringAsync(cancellationToken);
                var detailCode = (int)detailRes.StatusCode;

                if (!detailRes.IsSuccessStatusCode)
                {
                    var (_, errDetail) = InspectGsmApiResponse(false, detailCode, detailBody);
                    if (detailCode is 401 or 403)
                        await MarkAccountTokenExpiredAsync(acc.Id, detailCode, errDetail, cancellationToken);

                    lastApiError = new InvalidOperationException(
                        $"Lỗi gọi GET {detailPath} ({acc.Email}) HTTP {detailCode}: {errDetail}");
                    continue;
                }

                cancelledDriverHttpOk = true;
                using (var doc = JsonDocument.Parse(detailBody))
                {
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var dataProp))
                    {
                        if (dataProp.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in dataProp.EnumerateArray())
                            {
                                cancelledDriversJson.Add(item.GetRawText());
                                firstCancelledDriverObj ??= item.Clone();
                            }
                        }
                        else if (dataProp.ValueKind == JsonValueKind.Object)
                        {
                            cancelledDriversJson.Add(dataProp.GetRawText());
                            firstCancelledDriverObj ??= dataProp.Clone();
                        }
                    }
                }

                // 2. Lấy thêm thông tin gốc đầy đủ của chuyến đi theo ULID timestamp window trên /list-orders (nếu có)
                if (TryDecodeUlidUnixSeconds(cleanOrderId, out var ulidTs))
                {
                    var lookupPayload = new Dictionary<string, object?>
                    {
                        ["from_date"] = ulidTs - 120,
                        ["to_date"] = ulidTs + 120,
                        ["time_zone"] = 7,
                        ["tz"] = "Asia/Saigon",
                        ["limit"] = 100,
                        ["partner_id"] = partnerId
                    };

                    using var listReq = new HttpRequestMessage(HttpMethod.Post, $"{DefaultBaseUrl}/order-statistic/v2/public/list-orders")
                    {
                        Content = new StringContent(JsonSerializer.Serialize(lookupPayload), Encoding.UTF8, "application/json")
                    };
                    AddGsmPortalHeaders(listReq, token);

                    using var listRes = await Http.SendAsync(listReq, cancellationToken);
                    if (listRes.IsSuccessStatusCode)
                    {
                        var listBody = await listRes.Content.ReadAsStringAsync(cancellationToken);
                        using var listDoc = JsonDocument.Parse(listBody);
                        if (listDoc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var el in arr.EnumerateArray())
                            {
                                if (string.Equals(GetJsonString(el, "order_id"), cleanOrderId, StringComparison.OrdinalIgnoreCase))
                                {
                                    matchedOrderElement = el.Clone();
                                    break;
                                }
                            }
                        }
                    }
                }

                if (matchedOrderElement.HasValue || firstCancelledDriverObj.HasValue)
                {
                    lastApiError = null;
                    break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastApiError = ex;
            }
        }

        if (!cancelledDriverHttpOk && lastApiError is not null)
            throw lastApiError;

        if (!matchedOrderElement.HasValue && !firstCancelledDriverObj.HasValue)
        {
            var currentCount = await GetExportCurrentCountAsync(cancellationToken);
            return new GsmOrderByIdSyncResult(
                Found: false,
                OrderId: cleanOrderId,
                CancelledDriverCount: 0,
                TotalCurrentCount: currentCount,
                Message: $"Đã gọi GET /order-statistic/v1/public/admin/order-detail/cancelled-driver/{cleanOrderId} (HTTP 200 · data: []) — không tìm thấy dữ liệu cho mã chuyến đi '{cleanOrderId}'.");
        }

        var now = VietnamClock.Now;
        var syncedRecord = BuildExportRecordFromSingleOrderApi(
            cleanOrderId,
            matchedOrderElement,
            firstCancelledDriverObj,
            cancelledDriversJson,
            plateToVehicleNo,
            driverNameByPhone,
            now);

        int totalAfterSave;
        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            await EnsureArchiveTableReadyAsync(db, cancellationToken);

            var existing = await db.GsmExportCurrents
                .FirstOrDefaultAsync(x => x.OrderId == cleanOrderId, cancellationToken);

            if (existing is not null)
            {
                CopyAllGsmExportColumns(syncedRecord, existing, now, preserveManualTollAndSoHieu: true);
            }
            else
            {
                var maxOrder = await db.GsmExportCurrents
                    .Select(x => (int?)x.RowOrder)
                    .MaxAsync(cancellationToken) ?? 0;
                syncedRecord.RowOrder = maxOrder + 1;
                db.GsmExportCurrents.Add(syncedRecord);
            }

            // Đồng thời Upsert ngay bản ghi đồng bộ theo ID vào bảng Kho lưu trữ (GsmExportArchives) với đúng các cột tương ứng
            var existingArch = await db.GsmExportArchives
                .FirstOrDefaultAsync(x => x.OrderId == cleanOrderId, cancellationToken);
            if (existingArch is not null)
            {
                CopyAllGsmExportColumns(syncedRecord, existingArch, now, preserveManualTollAndSoHieu: true);
            }
            else
            {
                var maxArchOrder = await db.GsmExportArchives
                    .Select(x => (int?)x.RowOrder)
                    .MaxAsync(cancellationToken) ?? 0;
                var newArch = new GsmExportArchiveRecord { RowOrder = maxArchOrder + 1 };
                CopyAllGsmExportColumns(syncedRecord, newArch, now, preserveManualTollAndSoHieu: false);
                db.GsmExportArchives.Add(newArch);
            }

            await db.SaveChangesAsync(cancellationToken);
            totalAfterSave = await db.GsmExportCurrents.CountAsync(cancellationToken);
        }

        LocalDataChanged?.Invoke();

        var tripRow = MapExportRecordToTripRow(syncedRecord, 1, syncedRecord.SoHieu, syncedRecord.AreaCode);
        var msg =
            $"✅ Đã đồng bộ mã chuyến đi '{cleanOrderId}' qua GET /order-detail/cancelled-driver/{cleanOrderId} " +
            $"(ghi nhận {cancelledDriversJson.Count} lượt tài xế hủy · Trạng thái: {syncedRecord.Status} · Số hiệu: {syncedRecord.SoHieu}) vào cả Current & Kho lưu trữ.";

        return new GsmOrderByIdSyncResult(
            Found: true,
            OrderId: cleanOrderId,
            CancelledDriverCount: cancelledDriversJson.Count,
            TotalCurrentCount: totalAfterSave,
            Message: msg,
            TripRow: tripRow);
    }

    private static GsmExportCurrentRecord BuildExportRecordFromSingleOrderApi(
        string cleanOrderId,
        JsonElement? orderJson,
        JsonElement? cancelledDriverObj,
        IReadOnlyList<string> cancelledDriversRawJson,
        Dictionary<string, (string VehicleNo, string AreaCode)> plateToVehicleNo,
        Dictionary<string, string> driverNameByPhone,
        DateTime now)
    {
        var cells = new string[54];
        for (var i = 0; i < cells.Length; i++)
            cells[i] = string.Empty;

        string status = "CANCELLED";
        string source = string.Empty;
        string platform = string.Empty;
        string serviceType = string.Empty;
        string serviceName = string.Empty;
        string travelMode = string.Empty;
        string createTime = string.Empty;
        string orderTime = string.Empty;
        string completedTime = string.Empty;
        string customerPhone = string.Empty;
        string partnerId = string.Empty;
        string driverPhone = string.Empty;
        string driverName = string.Empty;
        string vehicleModel = string.Empty;
        string rawPlate = string.Empty;
        string sapContractType = string.Empty;
        string sapProfileId = string.Empty;
        string depot = string.Empty;
        string pickupCity = string.Empty;
        string pickUpAddress = string.Empty;
        string dropOffAddress = string.Empty;
        string dropOffCount = string.Empty;
        decimal distance = 0m;
        string paymentMethod = string.Empty;
        string codDisplay = string.Empty;
        decimal tipAmount = 0m;
        string totalFeeDisplay = string.Empty;
        string totalPayDisplay = string.Empty;
        decimal totalFee = 0m;
        decimal totalPay = 0m;
        string cancelReason = string.Empty;
        string cancelCode = string.Empty;
        string cancelBy = string.Empty;

        if (orderJson is { ValueKind: JsonValueKind.Object } o)
        {
            status = FirstNonEmpty(GetJsonString(o, "status"), "CANCELLED");
            source = GetJsonString(o, "source");
            platform = GetJsonString(o, "platform");
            serviceType = FirstNonEmpty(GetNestedString(o, "service", "service_type"), GetJsonString(o, "service_type"));
            serviceName = FirstNonEmpty(GetNestedString(o, "service", "display_name"), GetNestedString(o, "service", "name"), GetJsonString(o, "service_name"));
            travelMode = GetJsonString(o, "travel_mode");
            createTime = FromUnixSecondsToExportDashText(GetJsonLong(o, "create_time"));
            orderTime = FromUnixSecondsToExportDashText(GetJsonLong(o, "order_time"));
            completedTime = FromUnixSecondsToExportDashText(GetJsonLong(o, "completed_time"));
            customerPhone = NormalizePhone(FirstNonEmpty(GetNestedString(o, "customer", "phone_number"), GetJsonString(o, "customer_phone_number")));
            partnerId = FirstNonEmpty(GetJsonString(o, "driver_partner_id"), GetJsonString(o, "partner_id"));
            driverPhone = NormalizePhone(FirstNonEmpty(GetNestedString(o, "driver", "phone_number"), GetJsonString(o, "driver_phone_number")));
            driverName = FirstNonEmpty(GetNestedString(o, "driver", "name"), GetJsonString(o, "driver_name"));
            vehicleModel = FirstNonEmpty(GetNestedString(o, "vehicle", "model"), GetJsonString(o, "vehicle"));
            rawPlate = FirstNonEmpty(GetNestedString(o, "vehicle", "license_plate"), GetJsonString(o, "driver_vehicle_plate"));
            sapContractType = FirstNonEmpty(GetNestedString(o, "driver", "driver_sap_contract_type"), GetJsonString(o, "driver_sap_contract_type"));
            sapProfileId = FirstNonEmpty(GetNestedString(o, "driver", "sap_profile_id"), GetJsonString(o, "sap_profile_id"));
            depot = GetJsonString(o, "driver_depot");
            pickupCity = GetJsonString(o, "pickup_city");
            pickUpAddress = FirstNonEmpty(GetJsonString(o, "pick_up_address"), GetJsonString(o, "pickup_address"));
            dropOffAddress = FirstNonEmpty(GetJsonString(o, "drop_off_address"), GetJsonString(o, "dropoff_address"));
            dropOffCount = GetJsonString(o, "drop_off_count");
            distance = GetJsonDecimal(o, "distance");
            paymentMethod = GetJsonString(o, "payment_method");
            codDisplay = GetJsonString(o, "cod_value_display");
            tipAmount = GetJsonDecimal(o, "tip_amount");
            totalFeeDisplay = GetJsonString(o, "total_fee_display");
            totalPayDisplay = GetJsonString(o, "total_pay_display");
            totalFee = ConvertStringToCurrency(totalFeeDisplay);
            totalPay = ConvertStringToCurrency(totalPayDisplay);
            cancelReason = GetJsonString(o, "cancel_reason");
            cancelCode = FirstNonEmpty(GetNestedString(o, "cancel_code", "code"), GetJsonString(o, "cancel_code"));
            cancelBy = GetJsonString(o, "cancel_by");
        }

        if (cancelledDriverObj is { ValueKind: JsonValueKind.Object } cd)
        {
            driverName = FirstNonEmpty(driverName, GetJsonString(cd, "driver_name"), GetJsonString(cd, "name"), GetNestedString(cd, "driver", "name"));
            driverPhone = FirstNonEmpty(driverPhone, NormalizePhone(FirstNonEmpty(GetJsonString(cd, "driver_phone"), GetJsonString(cd, "phone_number"), GetNestedString(cd, "driver", "phone_number"))));
            rawPlate = FirstNonEmpty(rawPlate, GetJsonString(cd, "license_plate"), GetJsonString(cd, "driver_vehicle_plate"), GetNestedString(cd, "vehicle", "license_plate"));
            sapProfileId = FirstNonEmpty(sapProfileId, GetJsonString(cd, "sap_profile_id"), GetNestedString(cd, "driver", "sap_profile_id"));
            cancelReason = FirstNonEmpty(cancelReason, GetJsonString(cd, "cancel_reason"), GetJsonString(cd, "reason"));
            cancelBy = FirstNonEmpty(cancelBy, "DRIVER");
            if (string.IsNullOrWhiteSpace(createTime))
            {
                var cdTs = GetJsonLong(cd, "created_at");
                if (cdTs <= 0) cdTs = GetJsonLong(cd, "cancel_time");
                createTime = FromUnixSecondsToExportDashText(cdTs);
            }
        }

        if (string.IsNullOrWhiteSpace(driverName) && !string.IsNullOrWhiteSpace(driverPhone) &&
            driverNameByPhone.TryGetValue(driverPhone, out var foundName))
        {
            driverName = foundName;
        }

        var formattedPlate = FormatLicensePlate(rawPlate);
        var finalPlate = string.IsNullOrWhiteSpace(formattedPlate) ? rawPlate : formattedPlate;
        var (mappedVeh, mappedArea) = ResolveVehicleFromGpsMap(plateToVehicleNo, formattedPlate, rawPlate);
        var soTaiBB = string.IsNullOrWhiteSpace(mappedVeh) ? "-" : mappedVeh;

        var detailReasonNote = cancelledDriversRawJson.Count > 0
            ? $"cancelled-driver ({cancelledDriversRawJson.Count}): {Truncate(string.Join(" | ", cancelledDriversRawJson), 500)}"
            : string.Empty;

        cells[0] = cleanOrderId;
        cells[1] = status;
        cells[2] = source;
        cells[3] = platform;
        cells[4] = serviceType;
        cells[5] = serviceName;
        cells[6] = travelMode;
        cells[7] = createTime;
        cells[8] = orderTime;
        cells[9] = completedTime;
        cells[10] = customerPhone;
        cells[12] = partnerId;
        cells[16] = driverPhone;
        cells[17] = vehicleModel;
        cells[18] = finalPlate;
        cells[19] = sapContractType;
        cells[20] = sapProfileId;
        cells[21] = depot;
        cells[23] = pickupCity;
        cells[24] = pickUpAddress;
        cells[25] = dropOffAddress;
        cells[26] = dropOffCount;
        cells[27] = distance > 0 ? distance.ToString("0.####", CultureInfo.InvariantCulture) : "0";
        cells[29] = paymentMethod;
        cells[30] = codDisplay;
        cells[34] = tipAmount > 0 ? tipAmount.ToString("0.####", CultureInfo.InvariantCulture) : "0";
        cells[41] = totalFee > 0 ? totalFee.ToString("0.####", CultureInfo.InvariantCulture) : totalFeeDisplay;
        cells[42] = totalPay > 0 ? totalPay.ToString("0.####", CultureInfo.InvariantCulture) : totalPayDisplay;
        cells[48] = cancelReason;
        cells[49] = cancelCode;
        cells[51] = detailReasonNote;
        cells[52] = cancelBy;
        cells[53] = soTaiBB;

        var rowTime = TryParseOrderDateTime(createTime, out var parsedDt) ? parsedDt : now;
        var parsedDropCount = int.TryParse(dropOffCount, NumberStyles.Any, CultureInfo.InvariantCulture, out var dcVal) ? dcVal : 0;
        var parsedCod = ConvertStringToCurrency(codDisplay);

        return new GsmExportCurrentRecord
        {
            AreaCode = mappedArea,
            SoHieu = soTaiBB,
            VehicleNo = soTaiBB,
            OrderId = cleanOrderId,
            Status = status,
            Source = source,
            Platform = platform,
            ServiceType = serviceType,
            ServiceName = serviceName,
            TravelMode = travelMode,
            CreateTime = createTime,
            OrderTime = orderTime,
            CompletedTime = completedTime,
            CustomerPhone = customerPhone,
            PartnerId = partnerId,
            DriverPhone = driverPhone,
            DriverName = driverName,
            VehicleModel = vehicleModel,
            LicensePlate = finalPlate,
            SapContractType = sapContractType,
            SapProfileId = sapProfileId,
            Depot = depot,
            PickupCity = pickupCity,
            PickUpAddress = pickUpAddress,
            DropOffAddress = dropOffAddress,
            DropOffCount = parsedDropCount,
            Distance = distance,
            PaymentMethod = paymentMethod,
            CodValue = parsedCod,
            BaseFee = totalFee,
            TipAmount = tipAmount,
            TotalFee = totalFee,
            TotalPay = totalPay,
            CancelReason = cancelReason,
            CancelCode = cancelCode,
            DetailReason = detailReasonNote,
            CancelBy = cancelBy,
            CellsAtoBBJson = JsonSerializer.Serialize(cells),
            ExportS3Key = $"cancelled-driver/{cleanOrderId}",
            FromDate = rowTime,
            ToDate = rowTime,
            CreatedAt = now
        };
    }

    private static string FromUnixSecondsToExportDashText(long unixSeconds)
    {
        if (unixSeconds <= 0)
            return string.Empty;
        var dto = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToOffset(TimeSpan.FromHours(7));
        return dto.ToString("dd-MM-yyyy HH:mm:ss", CultureInfo.InvariantCulture);
    }

    private static bool TryDecodeUlidUnixSeconds(string? ulid, out long unixSeconds)
    {
        unixSeconds = 0;
        if (string.IsNullOrWhiteSpace(ulid) || ulid.Trim().Length < 10)
            return false;

        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        var prefix = ulid.Trim()[..10].ToUpperInvariant();
        long ms = 0;
        foreach (var ch in prefix)
        {
            var idx = alphabet.IndexOf(ch);
            if (idx < 0)
                return false;
            ms = (ms * 32) + idx;
        }

        unixSeconds = ms / 1000;
        return unixSeconds > 1_500_000_000L && unixSeconds < 4_102_444_800L;
    }

    /// <summary>
    /// Luồng Export chuẩn GSM:
    /// 1. Kiểm tra GPS Online hôm nay (chưa cập nhật trong ngày thì tự động gọi trước để map Biển số → Số tài).
    /// 2. Convert Ngày tháng (from_date, to_date theo Asia/Saigon GMT+7) &amp; Trạng thái (order_statuses) vào payload filter rồi POST /order-statistic/v2/public/order/export.
    /// 3. Poll GET /order-statistic/v1/public/export/history và thông báo liên tục trạng thái đóng gói file (chỉ đọc khi status == SUCCESS &amp; có s3_key để tránh sót/thiếu dữ liệu).
    /// 4. POST /order-statistic/v1/public/generate-presigned-url → tải file ZIP trực tiếp trong bộ nhớ → đọc file Excel bên trong từ cột A2:BA (53 cột) + gán cột Số tài vào cột BB (cột 54, không có để "-").
    /// 5. Lưu toàn bộ vào bảng SQLite Data Current (GsmExportCurrents).
    /// </summary>
    public async Task<GsmExportZipResult> ExportZipToDataCurrentAsync(
        DateTime startTime,
        DateTime endTime,
        string statusFilter = "all",
        CancellationToken cancellationToken = default)
    {
        ValidateDateRange(startTime, endTime);
        var normalizedFilter = NormalizeStatusFilterKey(statusFilter);
        var connectedAccounts = await EnsureConnectedAccountsAsync(cancellationToken);
        var accountsByPartner = connectedAccounts
            .GroupBy(x => string.IsNullOrWhiteSpace(x.PartnerId) ? DefaultPartnerId : x.PartnerId.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToList();

        await EnsureDailyGpsOnlineUpdatedAsync(cancellationToken);
        var plateToVehicleNo = await BuildPlateToVehicleNoLookupAsync(cancellationToken);
        var driverNameByPhone = await BuildDriverNameByPhoneLookupAsync(cancellationToken);

        var fromTs = ConvertOrderDateTimeToUnixSeconds(startTime);
        var toTs = ConvertOrderDateTimeToUnixSeconds(endTime);
        var mappedStatuses = ConvertStatusFilterToOrderStatuses(normalizedFilter);
        var statusSummary = mappedStatuses is { Length: > 0 }
            ? $"order_statuses=[{string.Join(", ", mappedStatuses)}]"
            : "Toàn bộ (bỏ order_statuses)";
        var now = VietnamClock.Now;

        var allParsedRecords = new List<GsmExportCurrentRecord>();
        var lastJobId = string.Empty;
        var lastS3Key = string.Empty;

        foreach (var partnerGroup in accountsByPartner)
        {
            Exception? lastGroupError = null;
            foreach (var acc in partnerGroup)
            {
                var token = NormalizeBearerToken(acc.AccessToken);
                var exportNote = $"DC_{VietnamClock.Now:ddHHmmss}_{Random.Shared.Next(100, 999)}";

                try
                {
                    // BƯỚC 1: Yêu cầu tạo file ZIP Đồng bộ (GSM) với filter đã convert (Toàn bộ: bỏ order_statuses, Cuốc hủy: ["CANCELLED"], Hoàn thành: ["COMPLETED"])
                    ReportProgress(
                        $"🔄 [1/4] Đang gửi yêu cầu Đồng bộ (GSM) ({acc.Email} · {statusSummary} · from_date={fromTs} · to_date={toTs})...");
                    var (createdJobId, createErrorStatus, createErrorDetail) = await RequestOrderExportJobAsync(
                        token,
                        exportNote,
                        startTime,
                        endTime,
                        normalizedFilter,
                        cancellationToken);

                    if (createErrorStatus.HasValue)
                    {
                        if (createErrorStatus.Value is 401 or 403)
                            await MarkAccountTokenExpiredAsync(acc.Id, createErrorStatus.Value, createErrorDetail ?? "Unauthorized", cancellationToken);

                        lastGroupError = new InvalidOperationException(
                            $"Lỗi tạo yêu cầu Export ({acc.Email}) HTTP {createErrorStatus.Value}: {createErrorDetail}");
                        continue;
                    }

                    // BƯỚC 2: Kiểm tra lịch sử đóng gói file (/export/history) - CHỈ đọc khi đóng gói xong 100% (status == SUCCESS)
                    var (jobId, s3Key) = await WaitForExportPackageSuccessAsync(
                        token,
                        exportNote,
                        createdJobId,
                        cancellationToken);

                    lastJobId = jobId;
                    lastS3Key = s3Key;

                    // BƯỚC 3: Lấy Presigned URL & tải file ZIP trực tiếp trong RAM
                    ReportProgress($"🔗 [3/4] Đóng gói file #{jobId} đã hoàn tất (SUCCESS) → Đang lấy link tải file ZIP ({s3Key})...");
                    var presignedUrl = await GenerateExportPresignedUrlAsync(token, s3Key, cancellationToken);

                    ReportProgress($"⬇️ [3/4] Đang tải và giải nén trực tiếp file ZIP ({s3Key}) trong bộ nhớ...");
                    var zipBytes = await DownloadExportZipBytesAsync(presignedUrl, cancellationToken);

                    // BƯỚC 4: Đọc trực tiếp file Excel bên trong từ cột A2:BA + bổ sung Số tài ở cột BB
                    ReportProgress($"📊 [4/4] Đang đọc file Excel (vùng A2:BA) & map Số tài (cột BB) từ GPS Online...");
                    var parsedBatch = ParseZipExcelA2ToBAWithVehicleNoBB(
                        zipBytes,
                        s3Key,
                        startTime,
                        endTime,
                        now,
                        plateToVehicleNo,
                        driverNameByPhone);

                    allParsedRecords.AddRange(parsedBatch);
                    lastGroupError = null;
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lastGroupError = ex;
                }
            }

            if (lastGroupError is not null)
                throw lastGroupError;
        }

        // Lọc trùng theo OrderId (cột A) & đánh lại RowOrder lưu vào bảng SQLite Data Current (GsmExportCurrents)
        var deduped = allParsedRecords
            .GroupBy(
                x => string.IsNullOrWhiteSpace(x.OrderId)
                    ? $"{x.LicensePlate}|{x.CreateTime}|{x.RowOrder}"
                    : x.OrderId,
                StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last())
            .Select((x, idx) =>
            {
                x.RowOrder = idx + 1;
                return x;
            })
            .ToList();

        var mappedCount = deduped.Count(x => !string.IsNullOrWhiteSpace(x.SoHieu) && x.SoHieu != "-");

        ReportProgress($"💾 Đang lưu {deduped.Count:N0} dòng (đầy đủ cột GSM + Số hiệu) vào Table Current & Upsert vào Kho lưu trữ...");
        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            await EnsureArchiveTableReadyAsync(db, cancellationToken);

            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            await db.GsmExportCurrents.ExecuteDeleteAsync(cancellationToken);
            if (deduped.Count > 0)
            {
                db.GsmExportCurrents.AddRange(deduped);
                await db.SaveChangesAsync(cancellationToken);

                // Tự động Upsert toàn bộ dữ liệu vừa đồng bộ (kèm Số hiệu) vào bảng Kho lưu trữ (GsmExportArchives) theo OrderId
                await UpsertRecordsIntoArchiveCoreAsync(db, deduped, plateToVehicleNo, now, cancellationToken);
            }
            await tx.CommitAsync(cancellationToken);
        }

        LocalDataChanged?.Invoke();

        return new GsmExportZipResult(
            deduped.Count,
            mappedCount,
            lastJobId,
            lastS3Key,
            startTime,
            endTime,
            now);
    }

    public async Task<int> GetExportCurrentCountAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureArchiveTableReadyAsync(db, cancellationToken);
        return await db.GsmExportCurrents.CountAsync(cancellationToken);
    }

    public async Task<List<XanhSmTripRow>> GetExportCurrentTripRowsAsync(CancellationToken cancellationToken = default)
    {
        var plateToVehicleNo = await BuildPlateToVehicleNoLookupAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureArchiveTableReadyAsync(db, cancellationToken);
        var records = await db.GsmExportCurrents
            .OrderBy(x => x.RowOrder)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);

        var updatedSoHieu = false;
        var result = new List<XanhSmTripRow>(records.Count);
        for (var i = 0; i < records.Count; i++)
        {
            var r = records[i];
            var curSoHieu = FirstNonEmpty(r.SoHieu == "-" ? null : r.SoHieu, r.VehicleNo == "-" ? null : r.VehicleNo);
            if (string.IsNullOrWhiteSpace(curSoHieu) && !string.IsNullOrWhiteSpace(r.LicensePlate))
            {
                var (mappedVeh, mappedArea) = ResolveVehicleFromGpsMap(plateToVehicleNo, r.LicensePlate, r.LicensePlate);
                if (!string.IsNullOrWhiteSpace(mappedVeh))
                {
                    r.SoHieu = mappedVeh;
                    r.VehicleNo = mappedVeh;
                    if (!string.IsNullOrWhiteSpace(mappedArea))
                        r.AreaCode = mappedArea;
                    r.CellsAtoBBJson = PatchCellsJsonVehicleNo(r.CellsAtoBBJson, mappedVeh);
                    curSoHieu = mappedVeh;
                    updatedSoHieu = true;
                }
            }
            result.Add(MapExportRecordToTripRow(r, i + 1, string.IsNullOrWhiteSpace(curSoHieu) ? "-" : curSoHieu, r.AreaCode));
        }

        if (updatedSoHieu)
            await db.SaveChangesAsync(cancellationToken);

        return result;
    }

    private static XanhSmTripRow MapExportRecordToTripRow(
        GsmExportCurrentRecord r,
        int rowNo,
        string? resolvedVehicleNo,
        string? resolvedAreaCode)
    {
        return MapGsmBaseRecordToTripRow(r, rowNo, isArchive: false, resolvedVehicleNo, resolvedAreaCode);
    }

    private static XanhSmTripRow MapGsmBaseRecordToTripRow(
        GsmExportRecordBase r,
        int rowNo,
        bool isArchive,
        string? resolvedVehicleNo,
        string? resolvedAreaCode)
    {
        var isCancel = string.Equals(r.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase);
        var (jsonBaseFee, jsonSurchargeFee, jsonDiscount, jsonTip, jsonToll) = ExtractFeeBreakdownFromCellsJson(r.CellsAtoBBJson);
        var effectiveSoHieu = FirstNonEmpty(
            resolvedVehicleNo == "-" ? null : resolvedVehicleNo,
            r.SoHieu == "-" ? null : r.SoHieu,
            r.VehicleNo == "-" ? null : r.VehicleNo);

        var effectiveBaseFee = r.BaseFee > 0 ? r.BaseFee : jsonBaseFee;
        var effectiveSurcharge = r.SurchargeFee > 0 ? r.SurchargeFee : jsonSurchargeFee;
        var effectiveDiscount = r.Discount > 0
            ? r.Discount
            : (r.TotalPromoAmount + r.PartnerDiscount > 0 ? r.TotalPromoAmount + r.PartnerDiscount : jsonDiscount);
        var effectiveTip = r.TipAmount > 0 ? r.TipAmount : jsonTip;
        var effectiveToll = r.TollFee > 0 ? r.TollFee : jsonToll;

        return new XanhSmTripRow
        {
            ExportRecordId = isArchive ? 0 : r.Id,
            ArchiveRecordId = isArchive ? r.Id : 0,
            IsArchiveRecord = isArchive,
            SavedCreatedAt = r.CreatedAt,
            RowNo = rowNo,
            AreaCode = resolvedAreaCode ?? r.AreaCode,
            OrderId = r.OrderId,
            VehicleNo = effectiveSoHieu,
            LicensePlate = r.LicensePlate,
            DriverName = r.DriverName,
            DriverPhone = r.DriverPhone,
            CustomerPhone = r.CustomerPhone,
            ServiceName = r.ServiceName,
            Status = r.Status,
            IsCancelled = isCancel,
            Distance = r.Distance,
            BaseFee = effectiveBaseFee,
            TotalFee = r.TotalFee,
            TotalPay = r.TotalPay,
            TollFee = effectiveToll,
            DiscountAmount = effectiveDiscount,
            Tip = effectiveTip,
            SurchargeFee = effectiveSurcharge,
            PaymentMethod = r.PaymentMethod,
            CreateTime = r.CreateTime,
            OrderTime = r.OrderTime,
            CompletedTime = r.CompletedTime,
            CancelBy = r.CancelBy,
            CancelReason = r.CancelReason,
            PickUpAddress = r.PickUpAddress,
            DropOffAddress = r.DropOffAddress,
            VehicleModel = r.VehicleModel,
            SapProfileId = r.SapProfileId,
            Depot = r.Depot,
            PickupCity = r.PickupCity,
            ExtraExportFields = ExtractExtraPairsFromAtoBBJson(r.CellsAtoBBJson)
        };
    }

    /// <summary>
    /// Lấy danh sách dòng 54 cột (A2:BB) tương ứng đúng với toàn bộ tập dữ liệu đang được filter trên GridView để Push lên Google Sheet.
    /// </summary>
    public async Task<List<IReadOnlyList<object?>>> GetFilteredRowsForGoogleSheetAsync(
        IReadOnlyList<XanhSmTripRow> filteredTrips,
        CancellationToken cancellationToken = default)
    {
        if (filteredTrips.Count == 0)
            return [];

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureArchiveTableReadyAsync(db, cancellationToken);

        var currentRecords = await db.GsmExportCurrents.AsNoTracking()
            .OrderBy(x => x.RowOrder)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);

        var archiveRecords = filteredTrips.Any(x => x.IsArchiveRecord || x.ArchiveRecordId > 0)
            ? await db.GsmExportArchives.AsNoTracking()
                .OrderBy(x => x.RowOrder)
                .ThenBy(x => x.Id)
                .ToListAsync(cancellationToken)
            : [];

        var currentById = new Dictionary<long, GsmExportCurrentRecord>(currentRecords.Count);
        var currentByOrderId = new Dictionary<string, GsmExportCurrentRecord>(currentRecords.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var rec in currentRecords)
        {
            if (rec.Id > 0) currentById[rec.Id] = rec;
            if (!string.IsNullOrWhiteSpace(rec.OrderId)) currentByOrderId[rec.OrderId] = rec;
        }

        var archiveById = new Dictionary<long, GsmExportArchiveRecord>(archiveRecords.Count);
        var archiveByOrderId = new Dictionary<string, GsmExportArchiveRecord>(archiveRecords.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var rec in archiveRecords)
        {
            if (rec.Id > 0) archiveById[rec.Id] = rec;
            if (!string.IsNullOrWhiteSpace(rec.OrderId)) archiveByOrderId[rec.OrderId] = rec;
        }

        var sheetRows = new List<IReadOnlyList<object?>>(filteredTrips.Count);
        foreach (var trip in filteredTrips)
        {
            if (trip.IsArchiveRecord || trip.ArchiveRecordId > 0)
            {
                GsmExportArchiveRecord? matchedArch = null;
                if (trip.ArchiveRecordId > 0 && archiveById.TryGetValue(trip.ArchiveRecordId, out var foundArchId))
                    matchedArch = foundArchId;
                else if (!string.IsNullOrWhiteSpace(trip.OrderId) && archiveByOrderId.TryGetValue(trip.OrderId, out var foundArchOrder))
                    matchedArch = foundArchOrder;

                if (matchedArch is not null)
                {
                    var effVeh = !string.IsNullOrWhiteSpace(trip.VehicleNo) && trip.VehicleNo != "-"
                        ? trip.VehicleNo
                        : matchedArch.VehicleNo;
                    sheetRows.Add(BuildSheetRow54FromCellsJson(matchedArch.CellsAtoBBJson, effVeh));
                    continue;
                }
            }

            GsmExportCurrentRecord? matched = null;
            if (trip.ExportRecordId > 0 && currentById.TryGetValue(trip.ExportRecordId, out var foundById))
                matched = foundById;
            else if (!string.IsNullOrWhiteSpace(trip.OrderId) && currentByOrderId.TryGetValue(trip.OrderId, out var foundByOrderId))
                matched = foundByOrderId;

            if (matched is not null)
            {
                var effectiveVehicleNo = !string.IsNullOrWhiteSpace(trip.VehicleNo) && trip.VehicleNo != "-"
                    ? trip.VehicleNo
                    : matched.VehicleNo;
                sheetRows.Add(BuildSheetRow54FromCellsJson(matched.CellsAtoBBJson, effectiveVehicleNo));
            }
            else
            {
                sheetRows.Add(BuildFallbackSheetRow54FromTripRow(trip));
            }
        }

        return sheetRows;
    }

    // ========================= KHO LƯU TRỮ (GsmExportArchives) & THAO TÁC SỬA / XÓA =========================

    private volatile bool _archiveTableEnsured;
    private readonly SemaphoreSlim _schemaInitLock = new(1, 1);

    private static readonly (string Col, string Def)[] FullGsmExportTableColumns =
    [
        ("SoHieu", "TEXT NOT NULL DEFAULT '-'"),
        ("Source", "TEXT NOT NULL DEFAULT ''"),
        ("Platform", "TEXT NOT NULL DEFAULT ''"),
        ("ServiceType", "TEXT NOT NULL DEFAULT ''"),
        ("TravelMode", "TEXT NOT NULL DEFAULT ''"),
        ("CorporateId", "TEXT NOT NULL DEFAULT ''"),
        ("PartnerId", "TEXT NOT NULL DEFAULT ''"),
        ("PartnerTripId", "TEXT NOT NULL DEFAULT ''"),
        ("PartnerDiscount", "TEXT NOT NULL DEFAULT '0'"),
        ("PartnerVoucherCode", "TEXT NOT NULL DEFAULT ''"),
        ("SapContractType", "TEXT NOT NULL DEFAULT ''"),
        ("Hub", "TEXT NOT NULL DEFAULT ''"),
        ("DropOffCount", "INTEGER NOT NULL DEFAULT 0"),
        ("InsuranceProviderCode", "TEXT NOT NULL DEFAULT ''"),
        ("CodValue", "TEXT NOT NULL DEFAULT '0'"),
        ("BaseFee", "TEXT NOT NULL DEFAULT '0'"),
        ("SurchargeFee", "TEXT NOT NULL DEFAULT '0'"),
        ("Discount", "TEXT NOT NULL DEFAULT '0'"),
        ("ApplicableFee", "TEXT NOT NULL DEFAULT '0'"),
        ("TotalDeliveryFee", "TEXT NOT NULL DEFAULT '0'"),
        ("TotalItemAmount", "TEXT NOT NULL DEFAULT '0'"),
        ("TotalPromoAmount", "TEXT NOT NULL DEFAULT '0'"),
        ("SubtotalCartItems", "TEXT NOT NULL DEFAULT '0'"),
        ("TotalOrderPaid", "TEXT NOT NULL DEFAULT '0'"),
        ("TollFee", "TEXT NOT NULL DEFAULT '0'"),
        ("Item", "TEXT NOT NULL DEFAULT ''"),
        ("StoreId", "TEXT NOT NULL DEFAULT ''"),
        ("StoreName", "TEXT NOT NULL DEFAULT ''"),
        ("BrandId", "TEXT NOT NULL DEFAULT ''"),
        ("BrandName", "TEXT NOT NULL DEFAULT ''"),
        ("CancelCode", "TEXT NOT NULL DEFAULT ''"),
        ("CancelKey", "TEXT NOT NULL DEFAULT ''"),
        ("DetailReason", "TEXT NOT NULL DEFAULT ''"),
        ("StaffEmail", "TEXT NOT NULL DEFAULT ''"),
        ("Rating", "TEXT NOT NULL DEFAULT ''"),
        ("RatingComment", "TEXT NOT NULL DEFAULT ''"),
        ("ShuttlePricingMode", "TEXT NOT NULL DEFAULT ''"),
        ("DropOffCity", "TEXT NOT NULL DEFAULT ''"),
        ("SeatQuantity", "TEXT NOT NULL DEFAULT ''"),
        ("PickupAddressNote", "TEXT NOT NULL DEFAULT ''")
    ];

    private async Task EnsureArchiveTableReadyAsync(LocalDbContext db, CancellationToken cancellationToken)
    {
        if (_archiveTableEnsured)
            return;

        await _schemaInitLock.WaitAsync(cancellationToken);
        try
        {
            if (_archiveTableEnsured)
                return;

            await db.Database.ExecuteSqlRawAsync(@"
CREATE TABLE IF NOT EXISTS GsmExportArchives (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    RowOrder INTEGER NOT NULL DEFAULT 0,
    AreaCode TEXT NOT NULL DEFAULT '',
    SoHieu TEXT NOT NULL DEFAULT '-',
    VehicleNo TEXT NOT NULL DEFAULT '-',
    OrderId TEXT NOT NULL DEFAULT '',
    Status TEXT NOT NULL DEFAULT '',
    Source TEXT NOT NULL DEFAULT '',
    Platform TEXT NOT NULL DEFAULT '',
    ServiceType TEXT NOT NULL DEFAULT '',
    ServiceName TEXT NOT NULL DEFAULT '',
    TravelMode TEXT NOT NULL DEFAULT '',
    CreateTime TEXT NOT NULL DEFAULT '',
    OrderTime TEXT NOT NULL DEFAULT '',
    CompletedTime TEXT NOT NULL DEFAULT '',
    CustomerPhone TEXT NOT NULL DEFAULT '',
    CorporateId TEXT NOT NULL DEFAULT '',
    PartnerId TEXT NOT NULL DEFAULT '',
    PartnerTripId TEXT NOT NULL DEFAULT '',
    PartnerDiscount TEXT NOT NULL DEFAULT '0',
    PartnerVoucherCode TEXT NOT NULL DEFAULT '',
    DriverPhone TEXT NOT NULL DEFAULT '',
    DriverName TEXT NOT NULL DEFAULT '',
    VehicleModel TEXT NOT NULL DEFAULT '',
    LicensePlate TEXT NOT NULL DEFAULT '',
    SapContractType TEXT NOT NULL DEFAULT '',
    SapProfileId TEXT NOT NULL DEFAULT '',
    Depot TEXT NOT NULL DEFAULT '',
    Hub TEXT NOT NULL DEFAULT '',
    PickupCity TEXT NOT NULL DEFAULT '',
    PickUpAddress TEXT NOT NULL DEFAULT '',
    DropOffAddress TEXT NOT NULL DEFAULT '',
    DropOffCount INTEGER NOT NULL DEFAULT 0,
    Distance TEXT NOT NULL DEFAULT '0',
    InsuranceProviderCode TEXT NOT NULL DEFAULT '',
    PaymentMethod TEXT NOT NULL DEFAULT '',
    CodValue TEXT NOT NULL DEFAULT '0',
    BaseFee TEXT NOT NULL DEFAULT '0',
    SurchargeFee TEXT NOT NULL DEFAULT '0',
    Discount TEXT NOT NULL DEFAULT '0',
    TipAmount TEXT NOT NULL DEFAULT '0',
    ApplicableFee TEXT NOT NULL DEFAULT '0',
    TotalDeliveryFee TEXT NOT NULL DEFAULT '0',
    TotalItemAmount TEXT NOT NULL DEFAULT '0',
    TotalPromoAmount TEXT NOT NULL DEFAULT '0',
    SubtotalCartItems TEXT NOT NULL DEFAULT '0',
    TotalOrderPaid TEXT NOT NULL DEFAULT '0',
    TotalFee TEXT NOT NULL DEFAULT '0',
    TotalPay TEXT NOT NULL DEFAULT '0',
    TollFee TEXT NOT NULL DEFAULT '0',
    Item TEXT NOT NULL DEFAULT '',
    StoreId TEXT NOT NULL DEFAULT '',
    StoreName TEXT NOT NULL DEFAULT '',
    BrandId TEXT NOT NULL DEFAULT '',
    BrandName TEXT NOT NULL DEFAULT '',
    CancelReason TEXT NOT NULL DEFAULT '',
    CancelCode TEXT NOT NULL DEFAULT '',
    CancelKey TEXT NOT NULL DEFAULT '',
    DetailReason TEXT NOT NULL DEFAULT '',
    CancelBy TEXT NOT NULL DEFAULT '',
    StaffEmail TEXT NOT NULL DEFAULT '',
    Rating TEXT NOT NULL DEFAULT '',
    RatingComment TEXT NOT NULL DEFAULT '',
    ShuttlePricingMode TEXT NOT NULL DEFAULT '',
    DropOffCity TEXT NOT NULL DEFAULT '',
    SeatQuantity TEXT NOT NULL DEFAULT '',
    PickupAddressNote TEXT NOT NULL DEFAULT '',
    CellsAtoBBJson TEXT NOT NULL DEFAULT '[]',
    ExportS3Key TEXT NOT NULL DEFAULT '',
    FromDate TEXT NOT NULL,
    ToDate TEXT NOT NULL,
    CreatedAt TEXT NOT NULL
);
", cancellationToken);

            // Đảm bảo cả 2 bảng GsmExportCurrents và GsmExportArchives đều có đủ 100% các cột giống hệt nhau
            var conn = db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open)
                await conn.OpenAsync(cancellationToken);

            foreach (var tableName in new[] { "GsmExportCurrents", "GsmExportArchives" })
            {
                var existingCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = $"PRAGMA table_info(\"{tableName}\")";
                    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                        existingCols.Add(reader.GetString(1));
                }

                foreach (var (col, def) in FullGsmExportTableColumns)
                {
                    if (!existingCols.Contains(col))
                    {
                        await using var alter = conn.CreateCommand();
                        alter.CommandText = $"ALTER TABLE \"{tableName}\" ADD COLUMN \"{col}\" {def}";
                        await alter.ExecuteNonQueryAsync(cancellationToken);
                    }
                }
            }

            await db.Database.ExecuteSqlRawAsync(@"
CREATE INDEX IF NOT EXISTS IX_GsmExportCurrents_SoHieu ON GsmExportCurrents(SoHieu);
CREATE INDEX IF NOT EXISTS IX_GsmExportArchives_OrderId ON GsmExportArchives(OrderId);
CREATE INDEX IF NOT EXISTS IX_GsmExportArchives_RowOrder ON GsmExportArchives(RowOrder);
CREATE INDEX IF NOT EXISTS IX_GsmExportArchives_SoHieu ON GsmExportArchives(SoHieu);
CREATE INDEX IF NOT EXISTS IX_GsmExportArchives_VehicleNo ON GsmExportArchives(VehicleNo);
CREATE INDEX IF NOT EXISTS IX_GsmExportArchives_Status ON GsmExportArchives(Status);
CREATE INDEX IF NOT EXISTS IX_GsmExportArchives_LicensePlate ON GsmExportArchives(LicensePlate);
CREATE INDEX IF NOT EXISTS IX_GsmExportArchives_SapProfileId ON GsmExportArchives(SapProfileId);
CREATE INDEX IF NOT EXISTS IX_GsmExportArchives_CreatedAt ON GsmExportArchives(CreatedAt);
", cancellationToken);

            // Backfill tự động cho các bản ghi cũ trong Current & Kho (cập nhật SoHieu từ VehicleNo/GPS + bung toàn bộ cột từ CellsAtoBBJson)
            var plateLookup = await BuildPlateToVehicleNoLookupAsync(cancellationToken);
            await BackfillLegacyRecordsInTableAsync(db.GsmExportCurrents, plateLookup, cancellationToken);
            await BackfillLegacyRecordsInTableAsync(db.GsmExportArchives, plateLookup, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);

            _archiveTableEnsured = true;
        }
        finally
        {
            _schemaInitLock.Release();
        }
    }

    private static async Task BackfillLegacyRecordsInTableAsync<TEntity>(
        DbSet<TEntity> set,
        Dictionary<string, (string VehicleNo, string AreaCode)> plateLookup,
        CancellationToken cancellationToken)
        where TEntity : GsmExportRecordBase
    {
        var legacyRows = await set
            .Where(x => (x.SoHieu == "-" && x.VehicleNo != "-") || (x.Source == "" && x.BaseFee == 0 && x.CellsAtoBBJson != "[]"))
            .ToListAsync(cancellationToken);

        foreach (var row in legacyRows)
        {
            HydrateAllColumnsFromCellsJson(row, row.CellsAtoBBJson);

            var resolved = FirstNonEmpty(
                row.SoHieu == "-" ? null : row.SoHieu,
                row.VehicleNo == "-" ? null : row.VehicleNo);

            if (string.IsNullOrWhiteSpace(resolved) && !string.IsNullOrWhiteSpace(row.LicensePlate))
            {
                var (mappedVeh, mappedArea) = ResolveVehicleFromGpsMap(plateLookup, row.LicensePlate, row.LicensePlate);
                if (!string.IsNullOrWhiteSpace(mappedVeh))
                {
                    resolved = mappedVeh;
                    if (!string.IsNullOrWhiteSpace(mappedArea))
                        row.AreaCode = mappedArea;
                }
            }

            var finalSoHieu = string.IsNullOrWhiteSpace(resolved) ? "-" : resolved;
            row.SoHieu = finalSoHieu;
            row.VehicleNo = finalSoHieu;
        }
    }

    private static void HydrateAllColumnsFromCellsJson(GsmExportRecordBase rec, string? cellsJson)
    {
        if (string.IsNullOrWhiteSpace(cellsJson))
            return;

        string[]? c;
        try
        {
            c = JsonSerializer.Deserialize<string[]>(cellsJson);
        }
        catch
        {
            return;
        }

        if (c is null || c.Length == 0)
            return;

        string At(int idx) => idx < c.Length ? (c[idx] ?? string.Empty).Trim() : string.Empty;

        if (string.IsNullOrWhiteSpace(rec.OrderId)) rec.OrderId = At(0);
        if (string.IsNullOrWhiteSpace(rec.Status)) rec.Status = At(1);
        if (string.IsNullOrWhiteSpace(rec.Source)) rec.Source = At(2);
        if (string.IsNullOrWhiteSpace(rec.Platform)) rec.Platform = At(3);
        if (string.IsNullOrWhiteSpace(rec.ServiceType)) rec.ServiceType = At(4);
        if (string.IsNullOrWhiteSpace(rec.ServiceName)) rec.ServiceName = At(5);
        if (string.IsNullOrWhiteSpace(rec.TravelMode)) rec.TravelMode = At(6);
        if (string.IsNullOrWhiteSpace(rec.CorporateId)) rec.CorporateId = At(11);
        if (string.IsNullOrWhiteSpace(rec.PartnerId)) rec.PartnerId = At(12);
        if (string.IsNullOrWhiteSpace(rec.PartnerTripId)) rec.PartnerTripId = At(13);
        if (rec.PartnerDiscount == 0m) rec.PartnerDiscount = ParseExportDecimal(At(14));
        if (string.IsNullOrWhiteSpace(rec.PartnerVoucherCode)) rec.PartnerVoucherCode = At(15);
        if (string.IsNullOrWhiteSpace(rec.SapContractType)) rec.SapContractType = At(19);
        if (string.IsNullOrWhiteSpace(rec.Hub)) rec.Hub = At(22);
        if (rec.DropOffCount == 0 && int.TryParse(At(26), NumberStyles.Any, CultureInfo.InvariantCulture, out var dc)) rec.DropOffCount = dc;
        if (string.IsNullOrWhiteSpace(rec.InsuranceProviderCode)) rec.InsuranceProviderCode = At(28);
        if (rec.CodValue == 0m) rec.CodValue = ParseExportDecimal(At(30));
        if (rec.BaseFee == 0m) rec.BaseFee = ParseExportDecimal(At(31));
        if (rec.SurchargeFee == 0m) rec.SurchargeFee = ParseExportDecimal(At(32));
        if (rec.Discount == 0m) rec.Discount = ParseExportDecimal(At(33));
        if (rec.TipAmount == 0m) rec.TipAmount = ParseExportDecimal(At(34));
        if (rec.ApplicableFee == 0m) rec.ApplicableFee = ParseExportDecimal(At(35));
        if (rec.TotalDeliveryFee == 0m) rec.TotalDeliveryFee = ParseExportDecimal(At(36));
        if (rec.TotalItemAmount == 0m) rec.TotalItemAmount = ParseExportDecimal(At(37));
        if (rec.TotalPromoAmount == 0m) rec.TotalPromoAmount = ParseExportDecimal(At(38));
        if (rec.SubtotalCartItems == 0m) rec.SubtotalCartItems = ParseExportDecimal(At(39));
        if (rec.TotalOrderPaid == 0m) rec.TotalOrderPaid = ParseExportDecimal(At(40));
        if (rec.TotalFee == 0m) rec.TotalFee = ParseExportDecimal(At(41));
        if (rec.TotalPay == 0m) rec.TotalPay = ParseExportDecimal(At(42));
        if (string.IsNullOrWhiteSpace(rec.Item)) rec.Item = At(43);
        if (string.IsNullOrWhiteSpace(rec.StoreId)) rec.StoreId = At(44);
        if (string.IsNullOrWhiteSpace(rec.StoreName)) rec.StoreName = At(45);
        if (string.IsNullOrWhiteSpace(rec.BrandId)) rec.BrandId = At(46);
        if (string.IsNullOrWhiteSpace(rec.BrandName)) rec.BrandName = At(47);
        if (string.IsNullOrWhiteSpace(rec.CancelCode)) rec.CancelCode = At(49);
        if (string.IsNullOrWhiteSpace(rec.CancelKey)) rec.CancelKey = At(50);
        if (string.IsNullOrWhiteSpace(rec.DetailReason)) rec.DetailReason = At(51);
        if (rec.TollFee == 0m && c.Length > 54) rec.TollFee = ParseExportDecimal(At(54));
    }

    public async Task<int> GetArchiveCountAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureArchiveTableReadyAsync(db, cancellationToken);
        return await db.GsmExportArchives.CountAsync(cancellationToken);
    }

    /// <summary>
    /// Chốt &amp; Lưu Kho: Đẩy toàn bộ dữ liệu từ Current (GsmExportCurrents) vào Kho lưu trữ (GsmExportArchives).
    /// - Upsert theo ID cuốc xe (OrderId) với toàn bộ các cột tương ứng + Số hiệu (SoHieu) + CreatedAt.
    /// </summary>
    public async Task<GsmArchiveCommitResult> CommitCurrentToArchiveAsync(CancellationToken cancellationToken = default)
    {
        var plateToVehicleNo = await BuildPlateToVehicleNoLookupAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureArchiveTableReadyAsync(db, cancellationToken);

        var currentRows = await db.GsmExportCurrents.AsNoTracking()
            .OrderBy(x => x.RowOrder)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);

        if (currentRows.Count == 0)
            throw new InvalidOperationException("Bảng Current hiện đang trống. Vui lòng chạy 'Đồng bộ (GSM)' trước khi Chốt & Lưu Kho.");

        var savedAt = VietnamClock.Now;

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var (processed, inserted, updated) = await UpsertRecordsIntoArchiveCoreAsync(
            db,
            currentRows,
            plateToVehicleNo,
            savedAt,
            cancellationToken);
        await tx.CommitAsync(cancellationToken);

        var totalInArchive = await db.GsmExportArchives.CountAsync(cancellationToken);
        LocalDataChanged?.Invoke();

        return new GsmArchiveCommitResult(
            TotalProcessed: processed,
            InsertedCount: inserted,
            UpdatedCount: updated,
            TotalArchiveCount: totalInArchive,
            SavedAt: savedAt);
    }

    private async Task<(int Processed, int Inserted, int Updated)> UpsertRecordsIntoArchiveCoreAsync(
        LocalDbContext db,
        IReadOnlyList<GsmExportCurrentRecord> sourceRows,
        Dictionary<string, (string VehicleNo, string AreaCode)> plateToVehicleNo,
        DateTime savedAt,
        CancellationToken cancellationToken)
    {
        var dedupedCurrent = sourceRows
            .GroupBy(
                x => string.IsNullOrWhiteSpace(x.OrderId)
                    ? $"__NO_ID__|{x.LicensePlate}|{x.CreateTime}|{x.Id}"
                    : x.OrderId.Trim(),
                StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last())
            .ToList();

        var incomingIds = dedupedCurrent
            .Where(x => !string.IsNullOrWhiteSpace(x.OrderId))
            .Select(x => x.OrderId.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        ReportProgress($"📥 Đang Upsert {dedupedCurrent.Count:N0} cuốc xe (đầy đủ cột GSM + Số hiệu) vào Kho lưu trữ...");

        var existingByOrderId = new Dictionary<string, GsmExportArchiveRecord>(StringComparer.OrdinalIgnoreCase);
        const int chunkSize = 500;
        for (var offset = 0; offset < incomingIds.Count; offset += chunkSize)
        {
            var chunk = incomingIds.Skip(offset).Take(chunkSize).ToList();
            var foundChunk = await db.GsmExportArchives
                .Where(x => chunk.Contains(x.OrderId))
                .ToListAsync(cancellationToken);

            foreach (var arch in foundChunk)
            {
                if (!string.IsNullOrWhiteSpace(arch.OrderId))
                    existingByOrderId[arch.OrderId.Trim()] = arch;
            }
        }

        var maxRowOrder = await db.GsmExportArchives
            .Select(x => (int?)x.RowOrder)
            .MaxAsync(cancellationToken) ?? 0;

        var inserted = 0;
        var updated = 0;

        foreach (var cur in dedupedCurrent)
        {
            var cleanOrderId = cur.OrderId?.Trim() ?? string.Empty;
            var curSoHieu = FirstNonEmpty(cur.SoHieu == "-" ? null : cur.SoHieu, cur.VehicleNo == "-" ? null : cur.VehicleNo);

            if (string.IsNullOrWhiteSpace(curSoHieu) && !string.IsNullOrWhiteSpace(cur.LicensePlate))
            {
                var (mappedVeh, mappedArea) = ResolveVehicleFromGpsMap(plateToVehicleNo, cur.LicensePlate, cur.LicensePlate);
                if (!string.IsNullOrWhiteSpace(mappedVeh))
                {
                    cur.SoHieu = mappedVeh;
                    cur.VehicleNo = mappedVeh;
                    if (!string.IsNullOrWhiteSpace(mappedArea))
                        cur.AreaCode = mappedArea;
                    cur.CellsAtoBBJson = PatchCellsJsonVehicleNo(cur.CellsAtoBBJson, mappedVeh);
                }
            }

            if (!string.IsNullOrWhiteSpace(cleanOrderId) &&
                existingByOrderId.TryGetValue(cleanOrderId, out var existing))
            {
                CopyAllGsmExportColumns(cur, existing, savedAt, preserveManualTollAndSoHieu: true);
                updated++;
            }
            else
            {
                maxRowOrder++;
                var newArch = new GsmExportArchiveRecord { RowOrder = maxRowOrder };
                CopyAllGsmExportColumns(cur, newArch, savedAt, preserveManualTollAndSoHieu: false);
                db.GsmExportArchives.Add(newArch);
                if (!string.IsNullOrWhiteSpace(cleanOrderId))
                    existingByOrderId[cleanOrderId] = newArch;
                inserted++;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return (dedupedCurrent.Count, inserted, updated);
    }

    /// <summary>
    /// Sao chép đồng nhất 100% toàn bộ các cột tương ứng giữa Current và Kho lưu trữ.
    /// </summary>
    private static void CopyAllGsmExportColumns(
        GsmExportRecordBase src,
        GsmExportRecordBase dest,
        DateTime savedAt,
        bool preserveManualTollAndSoHieu)
    {
        var incomingSoHieu = FirstNonEmpty(src.SoHieu == "-" ? null : src.SoHieu, src.VehicleNo == "-" ? null : src.VehicleNo);
        var existingSoHieu = FirstNonEmpty(dest.SoHieu == "-" ? null : dest.SoHieu, dest.VehicleNo == "-" ? null : dest.VehicleNo);
        var finalSoHieu = !string.IsNullOrWhiteSpace(incomingSoHieu)
            ? incomingSoHieu
            : (preserveManualTollAndSoHieu && !string.IsNullOrWhiteSpace(existingSoHieu) ? existingSoHieu : "-");

        var (_, _, _, _, existingJsonToll) = ExtractFeeBreakdownFromCellsJson(dest.CellsAtoBBJson);
        var (_, _, _, _, incomingJsonToll) = ExtractFeeBreakdownFromCellsJson(src.CellsAtoBBJson);
        var existingToll = dest.TollFee > 0 ? dest.TollFee : existingJsonToll;
        var incomingToll = src.TollFee > 0 ? src.TollFee : incomingJsonToll;
        var finalToll = incomingToll > 0 ? incomingToll : (preserveManualTollAndSoHieu ? existingToll : 0m);

        var cellsJson = src.CellsAtoBBJson;
        if (finalSoHieu != "-")
            cellsJson = PatchCellsJsonVehicleNo(cellsJson, finalSoHieu);
        if (finalToll > 0)
            cellsJson = PatchCellsJsonTollFee(cellsJson, finalToll);

        dest.AreaCode = !string.IsNullOrWhiteSpace(src.AreaCode) ? src.AreaCode : dest.AreaCode;
        dest.SoHieu = finalSoHieu;
        dest.VehicleNo = finalSoHieu;
        dest.OrderId = src.OrderId?.Trim() ?? string.Empty;
        dest.Status = src.Status;
        dest.Source = src.Source;
        dest.Platform = src.Platform;
        dest.ServiceType = src.ServiceType;
        dest.ServiceName = src.ServiceName;
        dest.TravelMode = src.TravelMode;
        dest.CreateTime = src.CreateTime;
        dest.OrderTime = src.OrderTime;
        dest.CompletedTime = src.CompletedTime;
        dest.CustomerPhone = src.CustomerPhone;
        dest.CorporateId = src.CorporateId;
        dest.PartnerId = src.PartnerId;
        dest.PartnerTripId = src.PartnerTripId;
        dest.PartnerDiscount = src.PartnerDiscount;
        dest.PartnerVoucherCode = src.PartnerVoucherCode;
        dest.DriverPhone = src.DriverPhone;
        if (!string.IsNullOrWhiteSpace(src.DriverName) || string.IsNullOrWhiteSpace(dest.DriverName))
            dest.DriverName = src.DriverName;
        dest.VehicleModel = src.VehicleModel;
        dest.LicensePlate = src.LicensePlate;
        dest.SapContractType = src.SapContractType;
        dest.SapProfileId = src.SapProfileId;
        dest.Depot = src.Depot;
        dest.Hub = src.Hub;
        dest.PickupCity = src.PickupCity;
        dest.PickUpAddress = src.PickUpAddress;
        dest.DropOffAddress = src.DropOffAddress;
        dest.DropOffCount = src.DropOffCount;
        dest.Distance = src.Distance;
        dest.InsuranceProviderCode = src.InsuranceProviderCode;
        dest.PaymentMethod = src.PaymentMethod;
        dest.CodValue = src.CodValue;
        dest.BaseFee = src.BaseFee;
        dest.SurchargeFee = src.SurchargeFee;
        dest.Discount = src.Discount;
        dest.TipAmount = src.TipAmount;
        dest.ApplicableFee = src.ApplicableFee;
        dest.TotalDeliveryFee = src.TotalDeliveryFee;
        dest.TotalItemAmount = src.TotalItemAmount;
        dest.TotalPromoAmount = src.TotalPromoAmount;
        dest.SubtotalCartItems = src.SubtotalCartItems;
        dest.TotalOrderPaid = src.TotalOrderPaid;
        dest.TotalFee = src.TotalFee;
        dest.TotalPay = src.TotalPay;
        dest.TollFee = finalToll;
        dest.Item = src.Item;
        dest.StoreId = src.StoreId;
        dest.StoreName = src.StoreName;
        dest.BrandId = src.BrandId;
        dest.BrandName = src.BrandName;
        dest.CancelReason = src.CancelReason;
        dest.CancelCode = src.CancelCode;
        dest.CancelKey = src.CancelKey;
        dest.DetailReason = src.DetailReason;
        dest.CancelBy = src.CancelBy;
        dest.StaffEmail = src.StaffEmail;
        dest.Rating = src.Rating;
        dest.RatingComment = src.RatingComment;
        dest.ShuttlePricingMode = src.ShuttlePricingMode;
        dest.DropOffCity = src.DropOffCity;
        dest.SeatQuantity = src.SeatQuantity;
        dest.PickupAddressNote = src.PickupAddressNote;
        dest.CellsAtoBBJson = cellsJson;
        dest.ExportS3Key = src.ExportS3Key;
        dest.FromDate = src.FromDate;
        dest.ToDate = src.ToDate;
        dest.CreatedAt = savedAt;
    }

    public async Task<List<XanhSmTripRow>> GetArchiveTripRowsAsync(CancellationToken cancellationToken = default)
    {
        return await SearchArchiveTripsAsync(
            startTime: null,
            endTime: null,
            statusFilter: "all",
            orderIdQuery: null,
            filterByDateRange: false,
            cancellationToken: cancellationToken);
    }

    public async Task<List<XanhSmTripRow>> SearchArchiveTripsAsync(
        DateTime? startTime,
        DateTime? endTime,
        string statusFilter = "all",
        string? orderIdQuery = null,
        bool filterByDateRange = true,
        CancellationToken cancellationToken = default)
    {
        var cleanOrderId = orderIdQuery?.Trim() ?? string.Empty;
        if (filterByDateRange && string.IsNullOrWhiteSpace(cleanOrderId) && startTime.HasValue && endTime.HasValue)
            ValidateDateRange(startTime.Value, endTime.Value);

        var normalizedFilter = NormalizeStatusFilterKey(statusFilter);
        var plateToVehicleNo = await BuildPlateToVehicleNoLookupAsync(cancellationToken);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureArchiveTableReadyAsync(db, cancellationToken);

        var records = await db.GsmExportArchives
            .OrderByDescending(x => x.CreatedAt)
            .ThenBy(x => x.RowOrder)
            .ThenByDescending(x => x.Id)
            .ToListAsync(cancellationToken);

        var updatedArchSoHieu = false;
        foreach (var r in records)
        {
            var curSoHieu = FirstNonEmpty(r.SoHieu == "-" ? null : r.SoHieu, r.VehicleNo == "-" ? null : r.VehicleNo);
            if (string.IsNullOrWhiteSpace(curSoHieu) && !string.IsNullOrWhiteSpace(r.LicensePlate))
            {
                var (mappedVeh, mappedArea) = ResolveVehicleFromGpsMap(plateToVehicleNo, r.LicensePlate, r.LicensePlate);
                if (!string.IsNullOrWhiteSpace(mappedVeh))
                {
                    r.SoHieu = mappedVeh;
                    r.VehicleNo = mappedVeh;
                    if (!string.IsNullOrWhiteSpace(mappedArea))
                        r.AreaCode = mappedArea;
                    r.CellsAtoBBJson = PatchCellsJsonVehicleNo(r.CellsAtoBBJson, mappedVeh);
                    updatedArchSoHieu = true;
                }
            }
        }
        if (updatedArchSoHieu)
            await db.SaveChangesAsync(cancellationToken);

        IEnumerable<GsmExportArchiveRecord> filtered = records;

        if (!string.IsNullOrWhiteSpace(cleanOrderId))
        {
            filtered = filtered.Where(r =>
                !string.IsNullOrWhiteSpace(r.OrderId) &&
                r.OrderId.Contains(cleanOrderId, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            if (normalizedFilter == "completed")
            {
                filtered = filtered.Where(r =>
                    string.Equals(r.Status?.Trim(), "COMPLETED", StringComparison.OrdinalIgnoreCase));
            }
            else if (normalizedFilter == "cancelled")
            {
                filtered = filtered.Where(r =>
                    string.Equals(r.Status?.Trim(), "CANCELLED", StringComparison.OrdinalIgnoreCase));
            }

            if (filterByDateRange && startTime.HasValue && endTime.HasValue)
            {
                var s = startTime.Value;
                var e = endTime.Value;
                filtered = filtered.Where(r => IsArchiveRecordWithinDateRange(r, s, e));
            }
        }

        var matchedList = filtered.ToList();
        var result = new List<XanhSmTripRow>(matchedList.Count);
        for (var i = 0; i < matchedList.Count; i++)
        {
            var r = matchedList[i];
            var vehicleNo = r.VehicleNo;
            var areaCode = r.AreaCode;
            if ((string.IsNullOrWhiteSpace(vehicleNo) || vehicleNo == "-") && !string.IsNullOrWhiteSpace(r.LicensePlate))
            {
                var (mappedVeh, mappedArea) = ResolveVehicleFromGpsMap(plateToVehicleNo, r.LicensePlate, r.LicensePlate);
                if (!string.IsNullOrWhiteSpace(mappedVeh))
                {
                    vehicleNo = mappedVeh;
                    areaCode = mappedArea;
                }
            }

            result.Add(MapArchiveRecordToTripRow(r, i + 1, vehicleNo, areaCode));
        }

        return result;
    }

    private static bool IsArchiveRecordWithinDateRange(GsmExportArchiveRecord r, DateTime startTime, DateTime endTime)
    {
        var timeCandidate = !string.IsNullOrWhiteSpace(r.CreateTime) ? r.CreateTime : r.OrderTime;
        if (TryParseOrderDateTime(timeCandidate, out var rowTime))
            return rowTime >= startTime && rowTime <= endTime;

        if (r.FromDate != default && r.ToDate != default)
            return r.FromDate < endTime && r.ToDate > startTime;

        return true;
    }

    private static XanhSmTripRow MapArchiveRecordToTripRow(
        GsmExportArchiveRecord r,
        int rowNo,
        string? resolvedVehicleNo,
        string? resolvedAreaCode)
    {
        return MapGsmBaseRecordToTripRow(r, rowNo, isArchive: true, resolvedVehicleNo, resolvedAreaCode);
    }

    /// <summary>
    /// Đọc chi tiết các khoản phí từ mảng JSON 54 cột của Excel GSM:
    /// - BaseFee: cột AF (index 31)
    /// - SurchargeFee: cột AG (index 32)
    /// - DiscountAmount (Tiền khuyến mãi): cột AH (index 33, hoặc cột AM=38 + cột O=14)
    /// - TipAmount (Tiền Tiếp): cột AI (index 34)
    /// - TollFee (Phí cầu đường): slot mở rộng index 54 (khi chỉnh sửa/lưu)
    /// </summary>
    private static (decimal BaseFee, decimal SurchargeFee, decimal DiscountAmount, decimal TipAmount, decimal TollFee)
        ExtractFeeBreakdownFromCellsJson(string? cellsJson)
    {
        if (string.IsNullOrWhiteSpace(cellsJson))
            return (0m, 0m, 0m, 0m, 0m);

        try
        {
            var arr = JsonSerializer.Deserialize<string[]>(cellsJson);
            if (arr is null || arr.Length == 0)
                return (0m, 0m, 0m, 0m, 0m);

            var baseFee = arr.Length > 31 ? ParseExportDecimal(arr[31]) : 0m;
            var surchargeFee = arr.Length > 32 ? ParseExportDecimal(arr[32]) : 0m;
            var discount = arr.Length > 33 ? ParseExportDecimal(arr[33]) : 0m;
            if (discount <= 0m)
            {
                var promo = arr.Length > 38 ? ParseExportDecimal(arr[38]) : 0m;
                var partnerDisc = arr.Length > 14 ? ParseExportDecimal(arr[14]) : 0m;
                discount = promo + partnerDisc;
            }
            var tip = arr.Length > 34 ? ParseExportDecimal(arr[34]) : 0m;
            var toll = arr.Length > 54 ? ParseExportDecimal(arr[54]) : 0m;

            return (baseFee, surchargeFee, discount, tip, toll);
        }
        catch
        {
            return (0m, 0m, 0m, 0m, 0m);
        }
    }

    /// <summary>
    /// Sửa trực tiếp 1 dòng cuốc xe trên GridView (hỗ trợ cả Tab Current lẫn Tab Kho lưu trữ),
    /// đồng thời cập nhật đồng bộ mảng 54 cột CellsAtoBBJson để khi Push GoogleSheet luôn lấy dữ liệu đã sửa.
    /// </summary>
    public async Task UpdateTripRecordAsync(
        XanhSmTripEditModel edit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(edit);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureArchiveTableReadyAsync(db, cancellationToken);

        var formattedPlate = FormatLicensePlate(edit.LicensePlate);
        var cleanPlate = string.IsNullOrWhiteSpace(formattedPlate) ? (edit.LicensePlate?.Trim() ?? string.Empty) : formattedPlate;
        var cleanVehicleNo = string.IsNullOrWhiteSpace(edit.VehicleNo) || edit.VehicleNo.Trim() == "-"
            ? "-"
            : edit.VehicleNo.Trim().ToUpperInvariant();
        var cleanStatus = string.IsNullOrWhiteSpace(edit.Status) ? "COMPLETED" : edit.Status.Trim().ToUpperInvariant();
        var derivedArea = cleanVehicleNo != "-" && cleanVehicleNo.Length >= 2
            ? cleanVehicleNo[..2].ToUpperInvariant()
            : string.Empty;

        if (edit.IsArchive)
        {
            GsmExportArchiveRecord? target = null;
            if (edit.RecordId > 0)
                target = await db.GsmExportArchives.FirstOrDefaultAsync(x => x.Id == edit.RecordId, cancellationToken);
            if (target is null && !string.IsNullOrWhiteSpace(edit.OrderId))
                target = await db.GsmExportArchives.FirstOrDefaultAsync(x => x.OrderId == edit.OrderId.Trim(), cancellationToken);

            if (target is null)
                throw new InvalidOperationException("Không tìm thấy bản ghi trong Kho lưu trữ để cập nhật.");

            ApplyEditToGsmRecord(target, edit, derivedArea, cleanVehicleNo, cleanPlate, cleanStatus, updateTimestamp: true);
            await db.SaveChangesAsync(cancellationToken);
        }
        else
        {
            GsmExportCurrentRecord? target = null;
            if (edit.RecordId > 0)
                target = await db.GsmExportCurrents.FirstOrDefaultAsync(x => x.Id == edit.RecordId, cancellationToken);
            if (target is null && !string.IsNullOrWhiteSpace(edit.OrderId))
                target = await db.GsmExportCurrents.FirstOrDefaultAsync(x => x.OrderId == edit.OrderId.Trim(), cancellationToken);

            if (target is null)
                throw new InvalidOperationException("Không tìm thấy bản ghi trong Current để cập nhật.");

            ApplyEditToGsmRecord(target, edit, derivedArea, cleanVehicleNo, cleanPlate, cleanStatus, updateTimestamp: false);
            await db.SaveChangesAsync(cancellationToken);
        }

        LocalDataChanged?.Invoke();
    }

    private static void ApplyEditToGsmRecord(
        GsmExportRecordBase target,
        XanhSmTripEditModel edit,
        string derivedArea,
        string cleanVehicleNo,
        string cleanPlate,
        string cleanStatus,
        bool updateTimestamp)
    {
        if (!string.IsNullOrWhiteSpace(derivedArea))
            target.AreaCode = derivedArea;
        target.SoHieu = cleanVehicleNo;
        target.VehicleNo = cleanVehicleNo;
        target.LicensePlate = cleanPlate;
        target.Status = cleanStatus;
        target.Distance = edit.Distance;
        target.TotalFee = edit.TotalFee;
        target.TotalPay = edit.TotalPay;
        target.TollFee = edit.TollFee;
        target.Discount = edit.DiscountAmount;
        target.TipAmount = edit.Tip;
        target.SurchargeFee = edit.SurchargeFee;
        target.PaymentMethod = edit.PaymentMethod?.Trim() ?? string.Empty;
        target.DriverName = edit.DriverName?.Trim() ?? string.Empty;
        target.DriverPhone = NormalizePhone(edit.DriverPhone);
        target.SapProfileId = edit.SapProfileId?.Trim() ?? string.Empty;
        target.CustomerPhone = NormalizePhone(edit.CustomerPhone);
        target.PickUpAddress = edit.PickUpAddress?.Trim() ?? string.Empty;
        target.DropOffAddress = edit.DropOffAddress?.Trim() ?? string.Empty;
        target.CreateTime = edit.CreateTime?.Trim() ?? string.Empty;
        target.CompletedTime = edit.CompletedTime?.Trim() ?? string.Empty;
        target.CancelBy = edit.CancelBy?.Trim() ?? string.Empty;
        target.CancelReason = edit.CancelReason?.Trim() ?? string.Empty;
        target.CellsAtoBBJson = PatchEditedCellsAtoBBJson(target.CellsAtoBBJson, edit, cleanPlate, cleanVehicleNo, cleanStatus);
        if (updateTimestamp)
            target.CreatedAt = VietnamClock.Now;
    }

    /// <summary>
    /// Xóa 1 dòng cuốc xe khỏi bảng Current hoặc Kho lưu trữ.
    /// </summary>
    public async Task<bool> DeleteTripRecordAsync(
        long recordId,
        string? orderId,
        bool isArchive,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureArchiveTableReadyAsync(db, cancellationToken);

        var deleted = 0;
        if (isArchive)
        {
            if (recordId > 0)
                deleted = await db.GsmExportArchives.Where(x => x.Id == recordId).ExecuteDeleteAsync(cancellationToken);
            if (deleted == 0 && !string.IsNullOrWhiteSpace(orderId))
                deleted = await db.GsmExportArchives.Where(x => x.OrderId == orderId.Trim()).ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            if (recordId > 0)
                deleted = await db.GsmExportCurrents.Where(x => x.Id == recordId).ExecuteDeleteAsync(cancellationToken);
            if (deleted == 0 && !string.IsNullOrWhiteSpace(orderId))
                deleted = await db.GsmExportCurrents.Where(x => x.OrderId == orderId.Trim()).ExecuteDeleteAsync(cancellationToken);
        }

        if (deleted > 0)
            LocalDataChanged?.Invoke();

        return deleted > 0;
    }

    private static string PatchCellsJsonVehicleNo(string? cellsJson, string vehicleNo)
    {
        try
        {
            var arr = string.IsNullOrWhiteSpace(cellsJson)
                ? new string[54]
                : JsonSerializer.Deserialize<string[]>(cellsJson) ?? new string[54];
            if (arr.Length < 54)
                Array.Resize(ref arr, 54);
            arr[53] = string.IsNullOrWhiteSpace(vehicleNo) ? "-" : vehicleNo;
            return JsonSerializer.Serialize(arr);
        }
        catch
        {
            return cellsJson ?? "[]";
        }
    }

    private static string PatchCellsJsonTollFee(string? cellsJson, decimal tollFee)
    {
        try
        {
            var arr = string.IsNullOrWhiteSpace(cellsJson)
                ? new string[55]
                : JsonSerializer.Deserialize<string[]>(cellsJson) ?? new string[55];
            if (arr.Length < 55)
                Array.Resize(ref arr, 55);
            for (var i = 0; i < arr.Length; i++)
                arr[i] ??= string.Empty;
            arr[54] = tollFee > 0 ? tollFee.ToString("0.####", CultureInfo.InvariantCulture) : "0";
            return JsonSerializer.Serialize(arr);
        }
        catch
        {
            return cellsJson ?? "[]";
        }
    }

    private static string PatchEditedCellsAtoBBJson(
        string? existingJson,
        XanhSmTripEditModel edit,
        string cleanPlate,
        string cleanVehicleNo,
        string cleanStatus)
    {
        string[] arr;
        try
        {
            arr = string.IsNullOrWhiteSpace(existingJson)
                ? new string[55]
                : JsonSerializer.Deserialize<string[]>(existingJson) ?? new string[55];
        }
        catch
        {
            arr = new string[55];
        }

        if (arr.Length < 55)
            Array.Resize(ref arr, 55);
        for (var i = 0; i < arr.Length; i++)
            arr[i] ??= string.Empty;

        if (!string.IsNullOrWhiteSpace(edit.OrderId)) arr[0] = edit.OrderId.Trim();
        arr[1] = cleanStatus;
        arr[7] = edit.CreateTime?.Trim() ?? string.Empty;
        arr[9] = edit.CompletedTime?.Trim() ?? string.Empty;
        arr[10] = NormalizePhone(edit.CustomerPhone);
        arr[16] = NormalizePhone(edit.DriverPhone);
        arr[18] = cleanPlate;
        arr[20] = edit.SapProfileId?.Trim() ?? string.Empty;
        arr[24] = edit.PickUpAddress?.Trim() ?? string.Empty;
        arr[25] = edit.DropOffAddress?.Trim() ?? string.Empty;
        arr[27] = edit.Distance.ToString("0.####", CultureInfo.InvariantCulture);
        arr[29] = edit.PaymentMethod?.Trim() ?? string.Empty;
        arr[32] = edit.SurchargeFee.ToString("0.####", CultureInfo.InvariantCulture);
        arr[33] = edit.DiscountAmount.ToString("0.####", CultureInfo.InvariantCulture);
        arr[34] = edit.Tip.ToString("0.####", CultureInfo.InvariantCulture);
        arr[41] = edit.TotalFee.ToString("0.####", CultureInfo.InvariantCulture);
        arr[42] = edit.TotalPay.ToString("0.####", CultureInfo.InvariantCulture);
        arr[48] = edit.CancelReason?.Trim() ?? string.Empty;
        arr[52] = edit.CancelBy?.Trim() ?? string.Empty;
        arr[53] = cleanVehicleNo;
        arr[54] = edit.TollFee.ToString("0.####", CultureInfo.InvariantCulture);

        return JsonSerializer.Serialize(arr);
    }

    /// <summary>
    /// Lấy toàn bộ dữ liệu 54 cột (A2:BB) đang lưu trong Database Current để Push lên Google Sheet.
    /// </summary>
    public async Task<List<IReadOnlyList<object?>>> GetExportCurrentRowsForGoogleSheetAsync(
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureArchiveTableReadyAsync(db, cancellationToken);
        var records = await db.GsmExportCurrents.AsNoTracking()
            .OrderBy(x => x.RowOrder)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);

        var sheetRows = new List<IReadOnlyList<object?>>(records.Count);
        foreach (var rec in records)
        {
            var effSoHieu = FirstNonEmpty(rec.SoHieu == "-" ? null : rec.SoHieu, rec.VehicleNo == "-" ? null : rec.VehicleNo);
            sheetRows.Add(BuildSheetRow54FromCellsJson(rec.CellsAtoBBJson, string.IsNullOrWhiteSpace(effSoHieu) ? "-" : effSoHieu));
        }

        return sheetRows;
    }

    private static object?[] BuildSheetRow54FromCellsJson(string? cellsJson, string? resolvedVehicleNo)
    {
        string[]? cells = null;
        try
        {
            cells = JsonSerializer.Deserialize<string[]>(cellsJson ?? "[]");
        }
        catch
        {
            // Fallback nếu JSON lỗi
        }

        var rowObj = new object?[54];
        for (var col = 0; col < 53; col++)
        {
            var raw = cells is not null && col < cells.Length ? cells[col] ?? string.Empty : string.Empty;
            rowObj[col] = SanitizeCellForGoogleSheet(raw, col);
        }

        // Cột thứ 54 (BB): Số tài (không tìm thấy để dấu "-")
        rowObj[53] = string.IsNullOrWhiteSpace(resolvedVehicleNo) || resolvedVehicleNo == "-"
            ? "-"
            : resolvedVehicleNo.Trim();
        return rowObj;
    }

    private static object?[] BuildFallbackSheetRow54FromTripRow(XanhSmTripRow trip)
    {
        var rowObj = new object?[54];
        for (var i = 0; i < 54; i++)
            rowObj[i] = string.Empty;

        rowObj[0] = SanitizeCellForGoogleSheet(trip.OrderId, 0);
        rowObj[1] = SanitizeCellForGoogleSheet(trip.Status, 1);
        rowObj[5] = SanitizeCellForGoogleSheet(trip.ServiceName, 5);
        rowObj[7] = SanitizeCellForGoogleSheet(trip.CreateTime, 7);
        rowObj[8] = SanitizeCellForGoogleSheet(trip.OrderTime, 8);
        rowObj[9] = SanitizeCellForGoogleSheet(trip.CompletedTime, 9);
        rowObj[10] = SanitizeCellForGoogleSheet(trip.CustomerPhone, 10);
        rowObj[16] = SanitizeCellForGoogleSheet(trip.DriverPhone, 16);
        rowObj[17] = SanitizeCellForGoogleSheet(trip.VehicleModel, 17);
        rowObj[18] = SanitizeCellForGoogleSheet(trip.LicensePlate, 18);
        rowObj[20] = SanitizeCellForGoogleSheet(trip.SapProfileId, 20);
        rowObj[21] = SanitizeCellForGoogleSheet(trip.Depot, 21);
        rowObj[23] = SanitizeCellForGoogleSheet(trip.PickupCity, 23);
        rowObj[24] = SanitizeCellForGoogleSheet(trip.PickUpAddress, 24);
        rowObj[25] = SanitizeCellForGoogleSheet(trip.DropOffAddress, 25);
        rowObj[27] = trip.Distance;
        rowObj[29] = SanitizeCellForGoogleSheet(trip.PaymentMethod, 29);
        rowObj[34] = trip.Tip;
        rowObj[41] = trip.TotalFee;
        rowObj[42] = trip.TotalPay;
        rowObj[48] = SanitizeCellForGoogleSheet(trip.CancelReason, 48);
        rowObj[52] = SanitizeCellForGoogleSheet(trip.CancelBy, 52);
        rowObj[53] = string.IsNullOrWhiteSpace(trip.VehicleNo) || trip.VehicleNo == "-" ? "-" : trip.VehicleNo.Trim();
        return rowObj;
    }

    private static object SanitizeCellForGoogleSheet(string raw, int colIndex)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        // Các cột SĐT (K=10, Q=16): bỏ dấu '+' đầu để Google Sheet USER_ENTERED không hiểu nhầm thành công thức
        if (colIndex is 10 or 16)
            return NormalizePhone(raw);

        // Các cột số tiền/khoảng cách: chuyển sang số nếu parse chuẩn để Google Sheet tính toán được ngay
        if (colIndex is 26 or 27 or 30 or 31 or 32 or 33 or 34 or 35 or 36 or 37 or 38 or 39 or 40 or 41 or 42)
        {
            if (decimal.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var num))
                return num;
        }

        // Tránh chuỗi bắt đầu bằng '=' hoặc '+' gây lỗi #ERROR! trên Google Sheet
        if (raw.StartsWith('=') || raw.StartsWith('+'))
            return "'" + raw;

        return raw;
    }

    private static IReadOnlyList<KeyValuePair<string, string>> ExtractExtraPairsFromAtoBBJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            var arr = JsonSerializer.Deserialize<string[]>(json);
            if (arr is null || arr.Length == 0)
                return [];

            var list = new List<KeyValuePair<string, string>>(ExportHeadersAtoBB.Count);
            var max = Math.Min(arr.Length, ExportHeadersAtoBB.Count);
            for (var i = 0; i < max; i++)
            {
                var val = arr[i];
                if (!string.IsNullOrWhiteSpace(val))
                    list.Add(new KeyValuePair<string, string>(ExportHeadersAtoBB[i], val));
            }
            return list;
        }
        catch
        {
            return [];
        }
    }

    private async Task<(string? CreatedJobId, int? ErrorStatus, string? ErrorDetail)> RequestOrderExportJobAsync(
        string bearerToken,
        string exportNote,
        DateTime startTime,
        DateTime endTime,
        string normalizedFilter,
        CancellationToken cancellationToken)
    {
        var statuses = ConvertStatusFilterToOrderStatuses(normalizedFilter);

        return await SendOrderExportHttpAsync(
            bearerToken,
            exportNote,
            startTime,
            endTime,
            normalizedFilter,
            statuses,
            cancellationToken);
    }

    private static async Task<(string? CreatedJobId, int? ErrorStatus, string? ErrorDetail)> SendOrderExportHttpAsync(
        string bearerToken,
        string exportNote,
        DateTime startTime,
        DateTime endTime,
        string normalizedFilter,
        string[]? overrideOrderStatuses,
        CancellationToken cancellationToken)
    {
        var filterObj = BuildOrderFilterPayload(
            startTime,
            endTime,
            normalizedFilter,
            overrideOrderStatuses);

        var payload = new Dictionary<string, object?>
        {
            ["note"] = exportNote,
            ["display_fields"] = ExportDisplayFields,
            ["filter"] = filterObj
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{DefaultBaseUrl}/order-statistic/v2/public/order/export")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        AddGsmPortalHeaders(req, bearerToken);

        using var res = await Http.SendAsync(req, cancellationToken);
        var body = await res.Content.ReadAsStringAsync(cancellationToken);
        var code = (int)res.StatusCode;
        var (ok, detail) = InspectGsmApiResponse(res.IsSuccessStatusCode, code, body);

        if (!ok)
            return (null, code, detail);

        string? createdId = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (TryGetString(root, "id", out var id1)) createdId = id1;
                else if (root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object && TryGetString(d, "id", out var id2))
                    createdId = id2;
            }
        }
        catch
        {
            // Response có thể chỉ là {"code":200} (28 bytes)
        }

        return (createdId, null, null);
    }

    private async Task<(string JobId, string S3Key)> WaitForExportPackageSuccessAsync(
        string bearerToken,
        string exportNote,
        string? createdJobId,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 60;
        var lastSeenStatus = "CHƯA KHỞI TẠO";
        var lastSeenId = createdJobId ?? "—";

        await Task.Delay(1500, cancellationToken);

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{DefaultBaseUrl}/order-statistic/v1/public/export/history");
            AddGsmPortalHeaders(req, bearerToken);

            using var res = await Http.SendAsync(req, cancellationToken);
            var body = await res.Content.ReadAsStringAsync(cancellationToken);
            if (!res.IsSuccessStatusCode)
            {
                var (_, detail) = InspectGsmApiResponse(false, (int)res.StatusCode, body);
                throw new InvalidOperationException($"Lỗi kiểm tra lịch sử đóng gói file (/export/history) HTTP {(int)res.StatusCode}: {detail}");
            }

            JsonElement? matchedItem = null;
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in dataArr.EnumerateArray())
                {
                    var note = GetJsonString(item, "note");
                    var id = GetJsonString(item, "id");

                    if ((!string.IsNullOrWhiteSpace(exportNote) && string.Equals(note, exportNote, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrWhiteSpace(createdJobId) && string.Equals(id, createdJobId, StringComparison.OrdinalIgnoreCase)))
                    {
                        matchedItem = item.Clone();
                        break;
                    }
                }
            }

            if (matchedItem is null)
            {
                ReportProgress(
                    $"⏳ [2/4 - Đang chờ đóng gói file Excel] Hệ thống Xanh SM đang khởi tạo file (Mã phiên: {exportNote}) — Chưa đóng gói xong, đang kiểm tra lần {attempt}/{maxAttempts}...");
            }
            else
            {
                var item = matchedItem.Value;
                var jobId = GetJsonString(item, "id");
                var status = GetJsonString(item, "status").Trim();
                var s3Key = GetJsonString(item, "s3_key").Trim();

                if (!string.IsNullOrWhiteSpace(jobId))
                    lastSeenId = jobId;
                if (!string.IsNullOrWhiteSpace(status))
                    lastSeenStatus = status;

                if (status.Equals("FAILED", StringComparison.OrdinalIgnoreCase) ||
                    status.Equals("ERROR", StringComparison.OrdinalIgnoreCase) ||
                    status.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase) ||
                    status.Equals("CANCELED", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Quá trình đóng gói file Excel trên Xanh SM báo lỗi (File ID: #{lastSeenId} · Trạng thái: {status}). Hệ thống dừng đọc để tránh thiếu dữ liệu.");
                }

                if (status.Equals("SUCCESS", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(s3Key))
                {
                    ReportProgress(
                        $"✅ [2/4 - Đóng gói file hoàn tất] File #{lastSeenId} đã đóng gói xong 100% (Trạng thái: SUCCESS · {s3Key}). Bắt đầu đọc file...");
                    await Task.Delay(400, cancellationToken);
                    return (lastSeenId, s3Key);
                }

                var displayState = string.IsNullOrWhiteSpace(status) ? "ĐANG ĐÓNG GÓI" : status;
                ReportProgress(
                    $"⏳ [2/4 - Chưa đóng gói xong] File #{lastSeenId} đang đóng gói trên Xanh SM (Trạng thái: {displayState}) — Chờ đóng gói hoàn tất (SUCCESS) trước khi đọc để tránh sót dữ liệu (lần {attempt}/{maxAttempts})...");
            }

            await Task.Delay(2000, cancellationToken);
        }

        throw new InvalidOperationException(
            $"Quá trình đóng gói file Excel trên Xanh SM chưa hoàn tất (File ID: #{lastSeenId} · Trạng thái hiện tại: {lastSeenStatus}). Hệ thống tạm dừng chưa tải file để tránh sót/thiếu dữ liệu — vui lòng thử lại sau ít giây.");
    }

    private static async Task<string> GenerateExportPresignedUrlAsync(
        string bearerToken,
        string s3Key,
        CancellationToken cancellationToken)
    {
        var payload = new { key = s3Key };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{DefaultBaseUrl}/order-statistic/v1/public/generate-presigned-url")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        AddGsmPortalHeaders(req, bearerToken);

        using var res = await Http.SendAsync(req, cancellationToken);
        var body = await res.Content.ReadAsStringAsync(cancellationToken);
        if (!res.IsSuccessStatusCode)
        {
            var (_, detail) = InspectGsmApiResponse(false, (int)res.StatusCode, body);
            throw new InvalidOperationException($"Lỗi lấy link tải file (/generate-presigned-url) HTTP {(int)res.StatusCode}: {detail}");
        }

        var url = TryExtractUrlFromPresignedResponse(body);
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new InvalidOperationException($"Không tìm thấy đường dẫn tải file ZIP trong phản hồi generate-presigned-url: {Truncate(body, 220)}");
        }

        return url;
    }

    private static string? TryExtractUrlFromPresignedResponse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return FindFirstHttpUrlRecursive(doc.RootElement, depth: 0);
        }
        catch
        {
            var trimmed = json.Trim().Trim('"');
            return trimmed.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? trimmed : null;
        }
    }

    private static string? FindFirstHttpUrlRecursive(JsonElement el, int depth)
    {
        if (depth > 5) return null;

        if (el.ValueKind == JsonValueKind.String)
        {
            var s = el.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(s) &&
                (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                 s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
            {
                return s;
            }
            return null;
        }

        if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "url", "presigned_url", "presignedUrl", "download_url", "downloadUrl", "signed_url", "link", "data" })
            {
                if (el.TryGetProperty(key, out var prop))
                {
                    var found = FindFirstHttpUrlRecursive(prop, depth + 1);
                    if (!string.IsNullOrWhiteSpace(found))
                        return found;
                }
            }

            foreach (var prop in el.EnumerateObject())
            {
                var found = FindFirstHttpUrlRecursive(prop.Value, depth + 1);
                if (!string.IsNullOrWhiteSpace(found))
                    return found;
            }
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                var found = FindFirstHttpUrlRecursive(item, depth + 1);
                if (!string.IsNullOrWhiteSpace(found))
                    return found;
            }
        }

        return null;
    }

    private static async Task<byte[]> DownloadExportZipBytesAsync(
        string presignedUrl,
        CancellationToken cancellationToken)
    {
        // Lưu ý: Không gắn header Authorization của GSM khi gọi S3 Presigned URL để tránh lỗi chữ ký AWS S3
        using var req = new HttpRequestMessage(HttpMethod.Get, presignedUrl);
        using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!res.IsSuccessStatusCode)
        {
            var errText = await res.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"Tải file ZIP từ S3 thất bại (HTTP {(int)res.StatusCode}): {Truncate(errText, 200)}");
        }

        var bytes = await res.Content.ReadAsByteArrayAsync(cancellationToken);
        if (bytes.Length < 4 || bytes[0] != (byte)'P' || bytes[1] != (byte)'K')
        {
            throw new InvalidOperationException("File tải về chưa phải định dạng ZIP hợp lệ (có thể quá trình đóng gói chưa hoàn tất).");
        }

        return bytes;
    }

    private List<GsmExportCurrentRecord> ParseZipExcelA2ToBAWithVehicleNoBB(
        byte[] zipBytes,
        string s3Key,
        DateTime fromDate,
        DateTime toDate,
        DateTime createdAt,
        Dictionary<string, (string VehicleNo, string AreaCode)> plateToVehicleNo,
        Dictionary<string, string> driverNameByPhone)
    {
        using var zipMem = new MemoryStream(zipBytes, writable: false);
        using var archive = new ZipArchive(zipMem, ZipArchiveMode.Read);

        var excelEntry = archive.Entries.FirstOrDefault(e =>
                             e.Name.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) ||
                             e.Name.EndsWith(".xls", StringComparison.OrdinalIgnoreCase))
                         ?? archive.Entries.FirstOrDefault(e => e.Length > 0)
                         ?? throw new InvalidOperationException("File ZIP tải về không chứa file Excel nào bên trong.");

        using var excelMem = new MemoryStream();
        using (var entryStream = excelEntry.Open())
        {
            entryStream.CopyTo(excelMem);
        }
        excelMem.Position = 0;

        using var reader = ExcelReaderFactory.CreateReader(excelMem);
        var records = new List<GsmExportCurrentRecord>();
        var excelRowNumber = 0;

        while (reader.Read())
        {
            excelRowNumber++;
            if (excelRowNumber == 1)
            {
                // Bỏ qua dòng tiêu đề A1:BA1, bắt đầu lấy dữ liệu từ dòng A2
                continue;
            }

            // Đọc đầy đủ toàn bộ 60 cột gốc A..BH (index 0..59) từ file Excel GSM
            var rawExcelCols = new string[60];
            var cellsAtoBB = new string[54];
            var hasAnyValue = false;
            var availableCols = Math.Min(60, reader.FieldCount);

            for (var col = 0; col < 60; col++)
            {
                var cellText = col < availableCols ? FormatExcelCellText(reader.GetValue(col)) : string.Empty;
                if (!string.IsNullOrWhiteSpace(cellText))
                    hasAnyValue = true;
                rawExcelCols[col] = cellText;
                if (col < 53)
                    cellsAtoBB[col] = cellText;
            }

            if (!hasAnyValue)
                continue;

            var orderId = rawExcelCols[0];
            var status = rawExcelCols[1];
            var source = rawExcelCols[2];
            var platform = rawExcelCols[3];
            var serviceType = rawExcelCols[4];
            var serviceName = rawExcelCols[5];
            var travelMode = rawExcelCols[6];
            var createTime = NormalizeExportDateTimeText(rawExcelCols[7]);
            var orderTime = NormalizeExportDateTimeText(rawExcelCols[8]);
            var completedTime = NormalizeExportDateTimeText(rawExcelCols[9]);
            var customerPhone = NormalizePhone(rawExcelCols[10]);
            var corporateId = rawExcelCols[11];
            var partnerId = rawExcelCols[12];
            var partnerTripId = rawExcelCols[13];
            var partnerDiscount = ParseExportDecimal(rawExcelCols[14]);
            var partnerVoucherCode = rawExcelCols[15];
            var driverPhone = NormalizePhone(rawExcelCols[16]);
            var vehicleModel = rawExcelCols[17];
            var rawPlate = rawExcelCols[18];
            var formattedPlate = FormatLicensePlate(rawPlate);
            var sapContractType = rawExcelCols[19];
            var sapProfileId = rawExcelCols[20];
            var depot = rawExcelCols[21];
            var hub = rawExcelCols[22];
            var pickupCity = rawExcelCols[23];
            var pickUpAddress = rawExcelCols[24];
            var dropOffAddress = rawExcelCols[25];
            var dropOffCount = int.TryParse(rawExcelCols[26], NumberStyles.Any, CultureInfo.InvariantCulture, out var dcVal) ? dcVal : 0;
            var distance = ParseExportDecimal(rawExcelCols[27]);
            var insuranceProviderCode = rawExcelCols[28];
            var paymentMethod = rawExcelCols[29];
            var codValue = ParseExportDecimal(rawExcelCols[30]);
            var baseFee = ParseExportDecimal(rawExcelCols[31]);
            var surchargeFee = ParseExportDecimal(rawExcelCols[32]);
            var discount = ParseExportDecimal(rawExcelCols[33]);
            var tipAmount = ParseExportDecimal(rawExcelCols[34]);
            var applicableFee = ParseExportDecimal(rawExcelCols[35]);
            var totalDeliveryFee = ParseExportDecimal(rawExcelCols[36]);
            var totalItemAmount = ParseExportDecimal(rawExcelCols[37]);
            var totalPromoAmount = ParseExportDecimal(rawExcelCols[38]);
            var subtotalCartItems = ParseExportDecimal(rawExcelCols[39]);
            var totalOrderPaid = ParseExportDecimal(rawExcelCols[40]);
            var totalFee = ParseExportDecimal(rawExcelCols[41]);
            var totalPay = ParseExportDecimal(rawExcelCols[42]);
            var itemText = rawExcelCols[43];
            var storeId = rawExcelCols[44];
            var storeName = rawExcelCols[45];
            var brandId = rawExcelCols[46];
            var brandName = rawExcelCols[47];
            var cancelReason = rawExcelCols[48];
            var cancelCode = rawExcelCols[49];
            var cancelKey = rawExcelCols[50];
            var detailReason = rawExcelCols[51];
            var cancelBy = rawExcelCols[52];
            var staffEmail = rawExcelCols[53];
            var rating = rawExcelCols[54];
            var ratingComment = rawExcelCols[55];
            var shuttlePricingMode = rawExcelCols[56];
            var dropOffCity = rawExcelCols[57];
            var seatQuantity = rawExcelCols[58];
            var pickupAddressNote = rawExcelCols[59];

            // Tự động tra cứu Số hiệu xe từ Biển số bên GPS Online và lưu trực tiếp vào DB (không tìm thấy để dấu "-")
            var (mappedVehicleNo, mappedAreaCode) = ResolveVehicleFromGpsMap(plateToVehicleNo, formattedPlate, rawPlate);
            var soHieuForDb = string.IsNullOrWhiteSpace(mappedVehicleNo) ? "-" : mappedVehicleNo;
            cellsAtoBB[53] = soHieuForDb;

            var driverName = string.Empty;
            if (!string.IsNullOrWhiteSpace(driverPhone) && driverNameByPhone.TryGetValue(driverPhone, out var foundDriverName))
                driverName = foundDriverName;

            records.Add(new GsmExportCurrentRecord
            {
                RowOrder = records.Count + 1,
                AreaCode = mappedAreaCode,
                SoHieu = soHieuForDb,
                VehicleNo = soHieuForDb,
                OrderId = orderId,
                Status = status,
                Source = source,
                Platform = platform,
                ServiceType = serviceType,
                ServiceName = serviceName,
                TravelMode = travelMode,
                CreateTime = createTime,
                OrderTime = orderTime,
                CompletedTime = completedTime,
                CustomerPhone = customerPhone,
                CorporateId = corporateId,
                PartnerId = partnerId,
                PartnerTripId = partnerTripId,
                PartnerDiscount = partnerDiscount,
                PartnerVoucherCode = partnerVoucherCode,
                DriverPhone = driverPhone,
                DriverName = driverName,
                VehicleModel = vehicleModel,
                LicensePlate = string.IsNullOrWhiteSpace(formattedPlate) ? rawPlate : formattedPlate,
                SapContractType = sapContractType,
                SapProfileId = sapProfileId,
                Depot = depot,
                Hub = hub,
                PickupCity = pickupCity,
                PickUpAddress = pickUpAddress,
                DropOffAddress = dropOffAddress,
                DropOffCount = dropOffCount,
                Distance = distance,
                InsuranceProviderCode = insuranceProviderCode,
                PaymentMethod = paymentMethod,
                CodValue = codValue,
                BaseFee = baseFee,
                SurchargeFee = surchargeFee,
                Discount = discount,
                TipAmount = tipAmount,
                ApplicableFee = applicableFee,
                TotalDeliveryFee = totalDeliveryFee,
                TotalItemAmount = totalItemAmount,
                TotalPromoAmount = totalPromoAmount,
                SubtotalCartItems = subtotalCartItems,
                TotalOrderPaid = totalOrderPaid,
                TotalFee = totalFee,
                TotalPay = totalPay,
                TollFee = 0m,
                Item = itemText,
                StoreId = storeId,
                StoreName = storeName,
                BrandId = brandId,
                BrandName = brandName,
                CancelReason = cancelReason,
                CancelCode = cancelCode,
                CancelKey = cancelKey,
                DetailReason = detailReason,
                CancelBy = cancelBy,
                StaffEmail = staffEmail,
                Rating = rating,
                RatingComment = ratingComment,
                ShuttlePricingMode = shuttlePricingMode,
                DropOffCity = dropOffCity,
                SeatQuantity = seatQuantity,
                PickupAddressNote = pickupAddressNote,
                CellsAtoBBJson = JsonSerializer.Serialize(cellsAtoBB),
                ExportS3Key = s3Key,
                FromDate = fromDate,
                ToDate = toDate,
                CreatedAt = createdAt
            });
        }

        return records;
    }

    private async Task<Dictionary<string, string>> BuildDriverNameByPhoneLookupAsync(CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var fromOrders = await db.GsmOrders.AsNoTracking()
            .Where(x => x.DriverPhone != "" && x.DriverName != "")
            .Select(x => new { x.DriverPhone, x.DriverName })
            .ToListAsync(cancellationToken);
        foreach (var item in fromOrders)
            map[NormalizePhone(item.DriverPhone)] = item.DriverName.Trim();

        var fromCancels = await db.GsmCancelOrders.AsNoTracking()
            .Where(x => x.DriverPhone != "" && x.DriverName != "")
            .Select(x => new { x.DriverPhone, x.DriverName })
            .ToListAsync(cancellationToken);
        foreach (var item in fromCancels)
            map.TryAdd(NormalizePhone(item.DriverPhone), item.DriverName.Trim());

        var fromShifts = await db.ShiftCurrents.AsNoTracking()
            .Where(x => x.DriverPhone != "" && x.DriverName != "")
            .Select(x => new { x.DriverPhone, x.DriverName })
            .ToListAsync(cancellationToken);
        foreach (var item in fromShifts)
            map.TryAdd(NormalizePhone(item.DriverPhone), item.DriverName.Trim());

        var fromAliOnline = await db.AliOnlineApps.AsNoTracking()
            .Where(x => x.DriverPhoneNumber != "" && x.DriverName != "")
            .Select(x => new { x.DriverPhoneNumber, x.DriverName })
            .ToListAsync(cancellationToken);
        foreach (var item in fromAliOnline)
            map.TryAdd(NormalizePhone(item.DriverPhoneNumber), item.DriverName.Trim());

        return map;
    }

    private static void AddGsmPortalHeaders(HttpRequestMessage req, string bearerToken)
    {
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        req.Headers.TryAddWithoutValidation("accept-language", "en");
        req.Headers.TryAddWithoutValidation("Authorization", bearerToken);
        req.Headers.TryAddWithoutValidation("Origin", DefaultOriginUrl);
        req.Headers.TryAddWithoutValidation("Referer", DefaultOriginUrl + "/");
        req.Headers.TryAddWithoutValidation("x-region-code-iso3", "VNM");
        req.Headers.TryAddWithoutValidation("x-user-country", "VNM");
    }

    private static string FormatExcelCellText(object? value)
    {
        if (value is null || value == DBNull.Value)
            return string.Empty;
        if (value is DateTime dt)
            return dt.ToString("dd-MM-yyyy HH:mm:ss", CultureInfo.InvariantCulture);
        if (value is double d)
            return d.ToString("0.####", CultureInfo.InvariantCulture);
        if (value is decimal dec)
            return dec.ToString("0.####", CultureInfo.InvariantCulture);
        return value.ToString()?.Trim() ?? string.Empty;
    }

    private static string NormalizeExportDateTimeText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        if (DateTime.TryParseExact(
                raw.Trim(),
                ["yyyy-MM-dd HH:mm:ss", "yyyy/MM/dd HH:mm:ss", "dd-MM-yyyy HH:mm:ss", "dd/MM/yyyy HH:mm:ss"],
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var dt))
        {
            return dt.ToString("dd-MM-yyyy HH:mm:ss", CultureInfo.InvariantCulture);
        }

        return raw.Trim();
    }

    private static decimal ParseExportDecimal(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return 0m;
        if (decimal.TryParse(raw.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var val))
            return val;
        return ConvertStringToCurrency(raw);
    }

    public async Task<bool> IsGpsOnlineUpdatedTodayAsync(CancellationToken cancellationToken = default)
    {
        var todayStart = VietnamClock.Now.Date;
        var todayEnd = todayStart.AddDays(1);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.OnlineVehicleCurrents.AnyAsync(
            x => x.CreatedAt >= todayStart && x.CreatedAt < todayEnd,
            cancellationToken);
    }

    /// <summary>
    /// Nếu danh sách GPS Online chưa được cập nhật mới trong ngày hôm nay, tự động chạy lấy GPS Online trước
    /// từ toàn bộ các tài khoản liên kết để map chính xác Biển số → Số tài.
    /// </summary>
    public async Task<bool> EnsureDailyGpsOnlineUpdatedAsync(CancellationToken cancellationToken = default)
    {
        if (await IsGpsOnlineUpdatedTodayAsync(cancellationToken))
            return false;

        ReportProgress("Chưa có danh sách GPS Online cập nhật mới trong ngày → Đang tự động cập nhật GPS Online trước để map Số tài...");
        try
        {
            await _linkService.FetchAndSyncAllLinkedGpsVehiclesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Không thể tự động cập nhật GPS Online mới trong ngày, dùng dữ liệu GPS local gần nhất.");
            return false;
        }
    }

    public async Task<List<XanhSmTripRow>> GetLocalXanhSmTripsAsync(
        string statusFilter = "all",
        bool autoSyncTodayGpsIfMissing = false,
        CancellationToken cancellationToken = default)
    {
        if (autoSyncTodayGpsIfMissing && !await IsGpsOnlineUpdatedTodayAsync(cancellationToken))
        {
            try
            {
                await RefreshGpsAndRemapExistingGsmAsync(cancellationToken);
            }
            catch
            {
                // Giữ dữ liệu local hiện có nếu chưa có tài khoản GPS nào kết nối
            }
        }

        var normalizedFilter = (statusFilter ?? "all").Trim().ToLowerInvariant();
        var orders = normalizedFilter is "all" or "completed"
            ? await GetLocalOrdersAsync(cancellationToken)
            : [];
        var cancels = normalizedFilter is "all" or "cancelled"
            ? await GetLocalCancelOrdersAsync(cancellationToken)
            : [];

        return BuildUnifiedXanhSmRows(orders, cancels, normalizedFilter);
    }

    private static string FirstNonEmpty(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c))
                return c.Trim();
        }
        return string.Empty;
    }

    private static List<XanhSmTripRow> BuildUnifiedXanhSmRows(
        IReadOnlyList<GsmOrderRecord> orders,
        IReadOnlyList<GsmCancelOrderRecord> cancels,
        string normalizedFilter)
    {
        var combined = new List<XanhSmTripRow>(orders.Count + cancels.Count);

        if (normalizedFilter is "all" or "completed")
        {
            var filteredOrders = normalizedFilter == "completed"
                ? orders.Where(x => string.Equals(x.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase))
                : orders;

            foreach (var o in filteredOrders)
            {
                combined.Add(new XanhSmTripRow
                {
                    AreaCode = o.AreaCode,
                    OrderId = o.OrderId,
                    VehicleNo = o.VehicleNo,
                    LicensePlate = o.LicensePlate,
                    DriverName = o.DriverName,
                    DriverPhone = o.DriverPhone,
                    CustomerName = o.CustomerName,
                    CustomerPhone = o.CustomerPhone,
                    ServiceName = o.ServiceName,
                    Status = o.Status,
                    IsCancelled = false,
                    Distance = o.Distance,
                    TotalFee = o.TotalFee,
                    TotalPay = o.TotalPay,
                    Tip = o.Tip,
                    PaymentMethod = o.PaymentMethod,
                    CreateTime = o.CreateTime,
                    OrderTime = o.OrderTime,
                    CompletedTime = o.CompletedTime,
                    PickUpAddress = o.PickUpAddress,
                    DropOffAddress = o.DropOffAddress
                });
            }
        }

        if (normalizedFilter is "all" or "cancelled")
        {
            foreach (var c in cancels)
            {
                combined.Add(new XanhSmTripRow
                {
                    AreaCode = c.AreaCode,
                    OrderId = c.OrderId,
                    VehicleNo = c.VehicleNo,
                    LicensePlate = c.LicensePlate,
                    DriverName = c.DriverName,
                    DriverPhone = c.DriverPhone,
                    CustomerName = c.CustomerName,
                    CustomerPhone = c.CustomerPhone,
                    ServiceName = c.ServiceName,
                    Status = string.IsNullOrWhiteSpace(c.Status) ? "CANCELLED" : c.Status,
                    IsCancelled = true,
                    Distance = c.Distance,
                    TotalFee = c.TotalFee,
                    TotalPay = c.TotalPay,
                    Tip = 0m,
                    PaymentMethod = c.PaymentMethod,
                    CreateTime = c.CreateTime,
                    OrderTime = c.OrderTime,
                    CompletedTime = c.CompletedTime,
                    CancelBy = c.CancelBy,
                    CancelReason = c.CancelReason,
                    PickUpAddress = c.PickUpAddress,
                    DropOffAddress = c.DropOffAddress
                });
            }
        }

        var sorted = combined
            .OrderBy(x => string.IsNullOrWhiteSpace(x.VehicleNo) ? 1 : 0)
            .ThenBy(x => x.VehicleNo, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.IsCancelled ? 1 : 0)
            .ThenBy(x => x.OrderTime, StringComparer.OrdinalIgnoreCase)
            .ToList();

        for (var i = 0; i < sorted.Count; i++)
            sorted[i].RowNo = i + 1;

        return sorted;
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

    // ========================= 7. CÁC HÀM CONVERT NGÀY THÁNG, TRẠNG THÁI & TIỆN ÍCH CONFIG.gs =========================

    private static readonly string[] SupportedVietnamDateTimeFormats =
    [
        "dd/MM/yyyy HH:mm:ss",
        "d/M/yyyy H:mm:ss",
        "dd/MM/yyyy H:mm:ss",
        "d/M/yyyy HH:mm:ss",
        "dd/MM/yyyy HH:mm",
        "d/M/yyyy H:mm",
        "dd-MM-yyyy HH:mm:ss",
        "d-M-yyyy H:mm:ss",
        "dd-MM-yyyy HH:mm",
        "d-M-yyyy H:mm",
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-MM-dd HH:mm",
        "HH:mm:ss dd/MM/yyyy",
        "HH:mm dd/MM/yyyy",
        "dd/MM/yyyy",
        "d/M/yyyy",
        "dd-MM-yyyy",
        "yyyy-MM-dd"
    ];

    /// <summary>
    /// Parse chuỗi thời gian Đặt cuốc bắt đầu / Đặt cuốc kết thúc (chuẩn Việt Nam dd/MM/yyyy HH:mm:ss, không bao giờ đảo tháng/ngày kiểu MM/dd/yyyy).
    /// </summary>
    public static bool TryParseOrderDateTime(string? text, out DateTime vnDateTime)
    {
        vnDateTime = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var cleaned = Regex.Replace(text.Trim(), @"\s+", " ");
        return DateTime.TryParseExact(
            cleaned,
            SupportedVietnamDateTimeFormats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces,
            out vnDateTime);
    }

    /// <summary>
    /// Convert tham số Đặt cuốc bắt đầu / Đặt cuốc kết thúc (DateTime giờ Việt Nam GMT+7, Asia/Saigon) sang Unix timestamp (giây) để truyền vào from_date / to_date.
    /// </summary>
    public static long ConvertOrderDateTimeToUnixSeconds(DateTime vnDateTime)
    {
        var dto = new DateTimeOffset(
            vnDateTime.Year, vnDateTime.Month, vnDateTime.Day,
            vnDateTime.Hour, vnDateTime.Minute, vnDateTime.Second,
            TimeSpan.FromHours(7));
        return dto.ToUnixTimeSeconds();
    }

    /// <summary>
    /// Convert trực tiếp chuỗi thời gian "dd/MM/yyyy HH:mm:ss" sang Unix timestamp (giây, Asia/Saigon GMT+7).
    /// </summary>
    public static long ConvertOrderDateTextToUnixSeconds(string orderDateText)
    {
        if (!TryParseOrderDateTime(orderDateText, out var vnDateTime))
            throw new InvalidOperationException($"Thời gian '{orderDateText}' không đúng định dạng dd/MM/yyyy HH:mm:ss.");
        return ConvertOrderDateTimeToUnixSeconds(vnDateTime);
    }

    /// <summary>
    /// Chuẩn hóa khóa chọn Trạng thái trên UI về "all" | "completed" | "cancelled".
    /// </summary>
    public static string NormalizeStatusFilterKey(string? statusFilter)
    {
        if (string.IsNullOrWhiteSpace(statusFilter))
            return "all";

        return statusFilter.Trim().ToLowerInvariant() switch
        {
            "completed" or "cuốc hoàn thành" => "completed",
            "cancelled" or "canceled" or "cuốc hủy" => "cancelled",
            _ => "all"
        };
    }

    /// <summary>
    /// Convert tham số Trạng thái trên UI sang mảng order_statuses chuẩn của GSM API:
    /// - "all"       (Lấy toàn bộ)     => null (loại bỏ dòng order_statuses khỏi payload filter)
    /// - "completed" (Cuốc hoàn thành) => ["COMPLETED"]
    /// - "cancelled" (Cuốc Hủy)        => ["CANCELLED"]
    /// </summary>
    public static string[]? ConvertStatusFilterToOrderStatuses(string? statusFilter)
    {
        return NormalizeStatusFilterKey(statusFilter) switch
        {
            "completed" => ["COMPLETED"],
            "cancelled" => ["CANCELLED"],
            _ => null
        };
    }

    /// <summary>
    /// Tạo object "filter" chuẩn cho payload Đồng bộ (GSM) (/order/export):
    /// - Khi Toàn bộ ("all"): loại bỏ dòng "order_statuses"
    /// - Khi Cuốc hủy ("cancelled"): "order_statuses": ["CANCELLED"]
    /// - Khi Hoàn thành ("completed"): "order_statuses": ["COMPLETED"]
    /// </summary>
    public static Dictionary<string, object?> BuildOrderFilterPayload(
        DateTime startTime,
        DateTime endTime,
        string? statusFilter,
        string[]? overrideOrderStatuses = null)
    {
        var statuses = overrideOrderStatuses ?? ConvertStatusFilterToOrderStatuses(statusFilter);
        var filter = new Dictionary<string, object?>();
        if (statuses is { Length: > 0 })
            filter["order_statuses"] = statuses;

        filter["from_date"] = ConvertOrderDateTimeToUnixSeconds(startTime);
        filter["to_date"] = ConvertOrderDateTimeToUnixSeconds(endTime);
        filter["time_zone"] = 7;
        filter["tz"] = "Asia/Saigon";
        return filter;
    }

    /// <summary>
    /// Chuyển DateTime giờ Việt Nam (GMT+7) sang Unix timestamp (giây) giống vnTimeToTimestamp() trong CONFIG.gs.
    /// </summary>
    public static long ToVietnamUnixSeconds(DateTime vnDateTime) =>
        ConvertOrderDateTimeToUnixSeconds(vnDateTime);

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
