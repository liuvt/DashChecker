using Microsoft.AspNetCore.DataProtection;
using System.Text;
using Microsoft.EntityFrameworkCore;
using MudBlazor.Services;
using DashChecker.Components;
using DashChecker.Data;
using DashChecker.Models;
using DashChecker.Services;
using DashChecker.Servers.Interfaces;
using DashChecker.Servers;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddRazorComponents()
    .AddInteractiveServerComponents();

// MudBlazor UI services (dialog, snackbar, popover, theme).
builder.Services.AddMudServices();

builder.Services.Configure<SkySoftOptions>(
    builder.Configuration.GetSection("SkySoft"));
builder.Services.Configure<GoogleShiftOptions>(
    builder.Configuration.GetSection("GoogleShift"));
builder.Services.Configure<GgsDashCheckerOptions>(
    builder.Configuration.GetSection("GgsDashChecker"));
builder.Services.Configure<SkySoftAppOptions>(
    builder.Configuration.GetSection("SkySoftApp"));

var appDataFolder = Path.Combine(builder.Environment.ContentRootPath, "App_Data");
var keyFolder = Path.Combine(appDataFolder, "Keys");
Directory.CreateDirectory(appDataFolder);
Directory.CreateDirectory(keyFolder);

builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keyFolder))
    .SetApplicationName("DashChecker");

var localDbPath = Path.Combine(appDataFolder, "skysoft-trips.db");
builder.Services.AddDbContextFactory<LocalDbContext>(options =>
    options.UseSqlite($"Data Source={localDbPath}"));

builder.Services.AddScoped<CredentialStoreService>();
builder.Services.AddScoped<AreaAccountService>();
builder.Services.AddScoped<TaxiTripStoreService>();
builder.Services.AddScoped<ShiftStoreService>();
builder.Services.AddScoped<TripDriverMatcherService>();
builder.Services.AddScoped<AppSessionService>();
builder.Services.AddSingleton<SkySoftLinkService>();
builder.Services.AddHttpClient<GoogleShiftService>();
builder.Services.AddHttpClient<SkySoftAppService>();
builder.Services.AddScoped<OnlineAppStoreService>();
builder.Services.AddScoped<AppManagementStoreService>();
// Một instance toàn app để khóa thao tác ghi F:O giữa nhiều Blazor circuit.
builder.Services.AddSingleton<IGgsCheckerServer, GgsCheckerServer>();
builder.Services.AddSingleton<AliGgSheetServer>();
builder.Services.AddSingleton<AliService>();
builder.Services.AddSingleton<AliWorkerService>();
builder.Services.AddSingleton<GsmService>();

// Mỗi Blazor circuit có CookieContainer SkySoft riêng.
builder.Services.AddScoped<SkySoftReportService>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseAntiforgery();

await using (var scope = app.Services.CreateAsyncScope())
{
    var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<LocalDbContext>>();
    await using var db = await factory.CreateDbContextAsync();
    await db.Database.EnsureCreatedAsync();

    // EnsureCreated không bổ sung table vào database SQLite đã tồn tại,
    // vì vậy luôn đảm bảo các table Area / Current / Archive tồn tại khi nâng cấp từ bản cũ.
    await db.Database.ExecuteSqlRawAsync(@"
PRAGMA foreign_keys = ON;

CREATE TABLE IF NOT EXISTS AreaAccounts (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    UserName TEXT NOT NULL,
    AreaCode TEXT NOT NULL,
    AreaName TEXT NOT NULL,
    IsActive INTEGER NOT NULL DEFAULT 1,
    UpdatedAt TEXT NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS IX_AreaAccounts_UserName ON AreaAccounts(UserName);
CREATE INDEX IF NOT EXISTS IX_AreaAccounts_AreaCode ON AreaAccounts(AreaCode);

CREATE TABLE IF NOT EXISTS TaxiTripCurrentSyncs (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    AreaCode TEXT NOT NULL,
    AreaName TEXT NOT NULL,
    SourceUserName TEXT NOT NULL,
    FileId TEXT NOT NULL,
    ReportId INTEGER NOT NULL,
    FromDate TEXT NOT NULL,
    ToDate TEXT NOT NULL,
    FromTime TEXT NOT NULL,
    ToTime TEXT NOT NULL,
    RowCount INTEGER NOT NULL,
    CreatedAt TEXT NOT NULL,
    SavedAt TEXT NULL
);
CREATE INDEX IF NOT EXISTS IX_TaxiTripCurrentSyncs_AreaCode_CreatedAt
ON TaxiTripCurrentSyncs(AreaCode, CreatedAt);

CREATE TABLE IF NOT EXISTS TaxiTripCurrents (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    SyncId INTEGER NOT NULL,
    AreaCode TEXT NOT NULL,
    RowOrder INTEGER NOT NULL,
    SoHieu TEXT NOT NULL,
    BienSo TEXT NOT NULL,
    BatDau TEXT NOT NULL,
    KetThuc TEXT NOT NULL,
    KmCoKhach TEXT NOT NULL,
    KmRong TEXT NOT NULL,
    TongKm TEXT NOT NULL,
    ThanhTien TEXT NOT NULL,
    DiemDau TEXT NOT NULL,
    DiemCuoi TEXT NOT NULL,
    CreatedAt TEXT NOT NULL,
    CONSTRAINT FK_TaxiTripCurrents_CurrentSyncs_SyncId
        FOREIGN KEY (SyncId) REFERENCES TaxiTripCurrentSyncs(Id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS IX_TaxiTripCurrents_AreaCode_CreatedAt ON TaxiTripCurrents(AreaCode, CreatedAt);
CREATE INDEX IF NOT EXISTS IX_TaxiTripCurrents_SyncId_RowOrder ON TaxiTripCurrents(SyncId, RowOrder);
CREATE INDEX IF NOT EXISTS IX_TaxiTripCurrents_SyncId_SoHieu_BatDau ON TaxiTripCurrents(SyncId, SoHieu, BatDau);
CREATE INDEX IF NOT EXISTS IX_TaxiTripCurrents_SyncId_BienSo ON TaxiTripCurrents(SyncId, BienSo);

CREATE TABLE IF NOT EXISTS TaxiTripArchiveSyncs (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    LegacySyncId INTEGER NULL,
    AreaCode TEXT NOT NULL,
    AreaName TEXT NOT NULL,
    SourceUserName TEXT NOT NULL,
    FileId TEXT NOT NULL,
    ReportId INTEGER NOT NULL,
    FromDate TEXT NOT NULL,
    ToDate TEXT NOT NULL,
    FromTime TEXT NOT NULL,
    ToTime TEXT NOT NULL,
    RowCount INTEGER NOT NULL,
    CreatedAt TEXT NOT NULL,
    SavedAt TEXT NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS IX_TaxiTripArchiveSyncs_LegacySyncId ON TaxiTripArchiveSyncs(LegacySyncId);
CREATE INDEX IF NOT EXISTS IX_TaxiTripArchiveSyncs_AreaCode_CreatedAt ON TaxiTripArchiveSyncs(AreaCode, CreatedAt);
CREATE INDEX IF NOT EXISTS IX_TaxiTripArchiveSyncs_AreaCode_FromDate_ToDate ON TaxiTripArchiveSyncs(AreaCode, FromDate, ToDate);

CREATE TABLE IF NOT EXISTS TaxiTripArchives (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    SyncId INTEGER NOT NULL,
    AreaCode TEXT NOT NULL,
    RowOrder INTEGER NOT NULL,
    SoHieu TEXT NOT NULL,
    BienSo TEXT NOT NULL,
    BatDau TEXT NOT NULL,
    KetThuc TEXT NOT NULL,
    KmCoKhach TEXT NOT NULL,
    KmRong TEXT NOT NULL,
    TongKm TEXT NOT NULL,
    ThanhTien TEXT NOT NULL,
    DiemDau TEXT NOT NULL,
    DiemCuoi TEXT NOT NULL,
    CreatedAt TEXT NOT NULL,
    SavedAt TEXT NOT NULL,
    CONSTRAINT FK_TaxiTripArchives_ArchiveSyncs_SyncId
        FOREIGN KEY (SyncId) REFERENCES TaxiTripArchiveSyncs(Id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS IX_TaxiTripArchives_AreaCode_CreatedAt ON TaxiTripArchives(AreaCode, CreatedAt);
CREATE INDEX IF NOT EXISTS IX_TaxiTripArchives_SyncId_RowOrder ON TaxiTripArchives(SyncId, RowOrder);
CREATE INDEX IF NOT EXISTS IX_TaxiTripArchives_AreaCode_SoHieu_BatDau ON TaxiTripArchives(AreaCode, SoHieu, BatDau);
CREATE INDEX IF NOT EXISTS IX_TaxiTripArchives_AreaCode_BienSo ON TaxiTripArchives(AreaCode, BienSo);

CREATE TABLE IF NOT EXISTS ShiftCurrentSyncs (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    AreaCode TEXT NOT NULL, AreaName TEXT NOT NULL, SourceUserName TEXT NOT NULL,
    SpreadsheetId TEXT NOT NULL, SheetName TEXT NOT NULL, SourceDate TEXT NOT NULL,
    RowCount INTEGER NOT NULL, CreatedAt TEXT NOT NULL, SavedAt TEXT NULL
);
CREATE INDEX IF NOT EXISTS IX_ShiftCurrentSyncs_AreaCode_CreatedAt ON ShiftCurrentSyncs(AreaCode, CreatedAt);
CREATE INDEX IF NOT EXISTS IX_ShiftCurrentSyncs_AreaCode_SourceDate ON ShiftCurrentSyncs(AreaCode, SourceDate);

CREATE TABLE IF NOT EXISTS ShiftCurrents (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, SyncId INTEGER NOT NULL, AreaCode TEXT NOT NULL,
    SourceRow INTEGER NOT NULL, SourceDate TEXT NOT NULL, SoTai TEXT NOT NULL, SoCho TEXT NOT NULL,
    BienKiemSoat TEXT NOT NULL, BienKiemSoatNormalized TEXT NOT NULL, HoTenMsnv TEXT NOT NULL,
    DriverName TEXT NOT NULL, EmployeeCode TEXT NOT NULL, DriverPhone TEXT NOT NULL,
    TrangThaiLenXuongCa TEXT NOT NULL, LoaiHinhHopTac TEXT NOT NULL, HinhThucKinhDoanh TEXT NOT NULL,
    LyDoXuongCa TEXT NOT NULL, GhiChu TEXT NOT NULL, SourceTime TEXT NOT NULL, SourceAt TEXT NOT NULL,
    HinhThucLuong TEXT NOT NULL, IsActive INTEGER NOT NULL, CreatedAt TEXT NOT NULL,
    CONSTRAINT FK_ShiftCurrents_CurrentSyncs_SyncId FOREIGN KEY (SyncId) REFERENCES ShiftCurrentSyncs(Id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS IX_ShiftCurrents_AreaCode_SourceDate ON ShiftCurrents(AreaCode, SourceDate);
CREATE INDEX IF NOT EXISTS IX_ShiftCurrents_AreaCode_Plate ON ShiftCurrents(AreaCode, BienKiemSoatNormalized);
CREATE INDEX IF NOT EXISTS IX_ShiftCurrents_AreaCode_SoTai ON ShiftCurrents(AreaCode, SoTai);
CREATE INDEX IF NOT EXISTS IX_ShiftCurrents_SyncId_SourceRow ON ShiftCurrents(SyncId, SourceRow);

CREATE TABLE IF NOT EXISTS ShiftArchiveSyncs (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    AreaCode TEXT NOT NULL, AreaName TEXT NOT NULL, SourceUserName TEXT NOT NULL,
    SpreadsheetId TEXT NOT NULL, SheetName TEXT NOT NULL, SourceDate TEXT NOT NULL,
    RowCount INTEGER NOT NULL, CreatedAt TEXT NOT NULL, SavedAt TEXT NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS IX_ShiftArchiveSyncs_AreaCode_SourceDate ON ShiftArchiveSyncs(AreaCode, SourceDate);
CREATE INDEX IF NOT EXISTS IX_ShiftArchiveSyncs_AreaCode_CreatedAt ON ShiftArchiveSyncs(AreaCode, CreatedAt);

CREATE TABLE IF NOT EXISTS ShiftArchives (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, SyncId INTEGER NOT NULL, AreaCode TEXT NOT NULL,
    SourceRow INTEGER NOT NULL, SourceDate TEXT NOT NULL, SoTai TEXT NOT NULL, SoCho TEXT NOT NULL,
    BienKiemSoat TEXT NOT NULL, BienKiemSoatNormalized TEXT NOT NULL, HoTenMsnv TEXT NOT NULL,
    DriverName TEXT NOT NULL, EmployeeCode TEXT NOT NULL, DriverPhone TEXT NOT NULL,
    TrangThaiLenXuongCa TEXT NOT NULL, LoaiHinhHopTac TEXT NOT NULL, HinhThucKinhDoanh TEXT NOT NULL,
    LyDoXuongCa TEXT NOT NULL, GhiChu TEXT NOT NULL, SourceTime TEXT NOT NULL, SourceAt TEXT NOT NULL,
    HinhThucLuong TEXT NOT NULL, IsActive INTEGER NOT NULL, CreatedAt TEXT NOT NULL, SavedAt TEXT NOT NULL,
    CONSTRAINT FK_ShiftArchives_ArchiveSyncs_SyncId FOREIGN KEY (SyncId) REFERENCES ShiftArchiveSyncs(Id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS IX_ShiftArchives_AreaCode_SourceDate ON ShiftArchives(AreaCode, SourceDate);
CREATE INDEX IF NOT EXISTS IX_ShiftArchives_AreaCode_Plate ON ShiftArchives(AreaCode, BienKiemSoatNormalized);
CREATE INDEX IF NOT EXISTS IX_ShiftArchives_AreaCode_SoTai ON ShiftArchives(AreaCode, SoTai);
CREATE INDEX IF NOT EXISTS IX_ShiftArchives_SyncId_SourceRow ON ShiftArchives(SyncId, SourceRow);

INSERT INTO AreaAccounts(UserName, AreaCode, AreaName, IsActive, UpdatedAt)
VALUES ('namthangbl', 'BL', 'Bạc Liêu', 1, datetime('now'))
ON CONFLICT(UserName) DO UPDATE SET AreaCode='BL', AreaName='Bạc Liêu', IsActive=1, UpdatedAt=datetime('now');

INSERT INTO AreaAccounts(UserName, AreaCode, AreaName, IsActive, UpdatedAt)
VALUES ('namthangvl', 'VL', 'Vĩnh Long', 1, datetime('now'))
ON CONFLICT(UserName) DO UPDATE SET AreaCode='VL', AreaName='Vĩnh Long', IsActive=1, UpdatedAt=datetime('now');

INSERT INTO AreaAccounts(UserName, AreaCode, AreaName, IsActive, UpdatedAt)
VALUES ('namthangvinhlong', 'VL', 'Vĩnh Long', 1, datetime('now'))
ON CONFLICT(UserName) DO UPDATE SET AreaCode='VL', AreaName='Vĩnh Long', IsActive=1, UpdatedAt=datetime('now');
" );

    // data.skysoft.vn: tách riêng Xe online và Báo cáo cuốc khách thành Current/Kho.
    await db.Database.ExecuteSqlRawAsync(@"
CREATE TABLE IF NOT EXISTS OnlineVehicleCurrents (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    AreaCode TEXT NOT NULL, VehicleId TEXT NOT NULL, PlateNo TEXT NOT NULL, VehicleNo TEXT NOT NULL,
    VehicleCode TEXT NOT NULL, GpsDate TEXT NULL, UpdateDate TEXT NULL, CreatedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_OnlineVehicleCurrents_AreaCode_CreatedAt ON OnlineVehicleCurrents(AreaCode, CreatedAt);
CREATE INDEX IF NOT EXISTS IX_OnlineVehicleCurrents_AreaCode_VehicleNo ON OnlineVehicleCurrents(AreaCode, VehicleNo);
CREATE INDEX IF NOT EXISTS IX_OnlineVehicleCurrents_AreaCode_PlateNo ON OnlineVehicleCurrents(AreaCode, PlateNo);

CREATE TABLE IF NOT EXISTS OnlineVehicleArchives (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    AreaCode TEXT NOT NULL, VehicleId TEXT NOT NULL, PlateNo TEXT NOT NULL, VehicleNo TEXT NOT NULL,
    VehicleCode TEXT NOT NULL, GpsDate TEXT NULL, UpdateDate TEXT NULL, CreatedAt TEXT NOT NULL, SavedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_OnlineVehicleArchives_AreaCode_CreatedAt ON OnlineVehicleArchives(AreaCode, CreatedAt);
CREATE INDEX IF NOT EXISTS IX_OnlineVehicleArchives_AreaCode_VehicleNo ON OnlineVehicleArchives(AreaCode, VehicleNo);
CREATE INDEX IF NOT EXISTS IX_OnlineVehicleArchives_AreaCode_PlateNo ON OnlineVehicleArchives(AreaCode, PlateNo);

CREATE TABLE IF NOT EXISTS AppTripCurrents (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, AreaCode TEXT NOT NULL, RowOrder INTEGER NOT NULL,
    VehicleNo TEXT NOT NULL, PlateNo TEXT NOT NULL, UserName TEXT NOT NULL,
    PickupDate TEXT NOT NULL, DropOffDate TEXT NULL, Km TEXT NOT NULL, EmptyKm TEXT NOT NULL, TotalKm TEXT NOT NULL,
    WaitTimeMinutes TEXT NOT NULL, WaitCharge TEXT NOT NULL, Charge TEXT NOT NULL, RealCharge TEXT NOT NULL,
    TripId TEXT NOT NULL, FromPlaceName TEXT NOT NULL, ToPlaceName TEXT NOT NULL, CreatedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_AppTripCurrents_AreaCode_CreatedAt ON AppTripCurrents(AreaCode, CreatedAt);
CREATE INDEX IF NOT EXISTS IX_AppTripCurrents_AreaCode_VehicleNo_PickupDate ON AppTripCurrents(AreaCode, VehicleNo, PickupDate);
CREATE INDEX IF NOT EXISTS IX_AppTripCurrents_AreaCode_PlateNo_PickupDate ON AppTripCurrents(AreaCode, PlateNo, PickupDate);

CREATE TABLE IF NOT EXISTS AppTripArchives (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, AreaCode TEXT NOT NULL, RowOrder INTEGER NOT NULL,
    VehicleNo TEXT NOT NULL, PlateNo TEXT NOT NULL, UserName TEXT NOT NULL,
    PickupDate TEXT NOT NULL, DropOffDate TEXT NULL, Km TEXT NOT NULL, EmptyKm TEXT NOT NULL, TotalKm TEXT NOT NULL,
    WaitTimeMinutes TEXT NOT NULL, WaitCharge TEXT NOT NULL, Charge TEXT NOT NULL, RealCharge TEXT NOT NULL,
    TripId TEXT NOT NULL, FromPlaceName TEXT NOT NULL, ToPlaceName TEXT NOT NULL, CreatedAt TEXT NOT NULL, SavedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_AppTripArchives_AreaCode_CreatedAt ON AppTripArchives(AreaCode, CreatedAt);
CREATE INDEX IF NOT EXISTS IX_AppTripArchives_AreaCode_VehicleNo_PickupDate ON AppTripArchives(AreaCode, VehicleNo, PickupDate);
CREATE INDEX IF NOT EXISTS IX_AppTripArchives_AreaCode_PlateNo_PickupDate ON AppTripArchives(AreaCode, PlateNo, PickupDate);

CREATE TABLE IF NOT EXISTS AppManagedRecords (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    AreaCode TEXT NOT NULL,
    ModuleKey TEXT NOT NULL,
    RowOrder INTEGER NOT NULL,
    DataJson TEXT NOT NULL,
    CreatedAt TEXT NOT NULL,
    IsArchived INTEGER NOT NULL DEFAULT 0,
    SavedAt TEXT NULL
);
CREATE INDEX IF NOT EXISTS IX_AppManagedRecords_Area_Module_Archive_Order
ON AppManagedRecords(AreaCode, ModuleKey, IsArchived, RowOrder);
CREATE INDEX IF NOT EXISTS IX_AppManagedRecords_Area_Module_CreatedAt
ON AppManagedRecords(AreaCode, ModuleKey, CreatedAt);

CREATE TABLE IF NOT EXISTS SkySoftLinkAccounts (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    AreaCode TEXT NOT NULL,
    AreaName TEXT NOT NULL,
    AppBaseUrl TEXT NOT NULL DEFAULT 'https://go.skysoft.vn/',
    UserName TEXT NOT NULL DEFAULT '',
    ProtectedPassword TEXT NOT NULL DEFAULT '',
    DeviceId TEXT NOT NULL DEFAULT '',
    DeviceName TEXT NOT NULL DEFAULT 'chrome',
    DeviceBrand TEXT NOT NULL DEFAULT 'Google Inc.',
    DeviceModel TEXT NOT NULL DEFAULT '',
    AppOs TEXT NOT NULL DEFAULT 'web',
    OsVersion TEXT NOT NULL DEFAULT '',
    AppVersion TEXT NOT NULL DEFAULT '1.0.58',
    ApiBaseUrl TEXT NOT NULL DEFAULT 'https://data.skysoft.vn/rest/api/',
    ApiUserName TEXT NOT NULL DEFAULT '',
    ApiKey TEXT NOT NULL DEFAULT '',
    ProtectedApiToken TEXT NOT NULL DEFAULT '',
    TimeoutSeconds INTEGER NOT NULL DEFAULT 300,
    MinOccupiedKm TEXT NOT NULL DEFAULT '19.49',
    MatchToleranceMinutes INTEGER NOT NULL DEFAULT 15,
    Notes TEXT NOT NULL DEFAULT '',
    FilterCrossProvinceDuplicates INTEGER NOT NULL DEFAULT 1,
    IsConnected INTEGER NOT NULL DEFAULT 0,
    LastConnectedAt TEXT NULL,
    LastStatusMessage TEXT NOT NULL DEFAULT 'Chưa kết nối',
    UpdatedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_SkySoftLinkAccounts_AreaCode ON SkySoftLinkAccounts(AreaCode);
CREATE INDEX IF NOT EXISTS IX_SkySoftLinkAccounts_UserName ON SkySoftLinkAccounts(UserName);

CREATE TABLE IF NOT EXISTS SharedVehicleRegistries (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    PlateNo TEXT NOT NULL,
    PlateNoNormalized TEXT NOT NULL,
    VehicleNo TEXT NOT NULL,
    VehicleNoNormalized TEXT NOT NULL,
    VehicleKeyComposite TEXT NOT NULL,
    VehicleId TEXT NOT NULL DEFAULT '',
    VehicleCode TEXT NOT NULL DEFAULT '',
    PrimaryAreaCode TEXT NOT NULL DEFAULT '',
    SourceAreas TEXT NOT NULL DEFAULT '',
    DuplicateCount INTEGER NOT NULL DEFAULT 1,
    GpsDate TEXT NULL,
    UpdateDate TEXT NULL,
    IsExcluded INTEGER NOT NULL DEFAULT 0,
    ExcludeReason TEXT NOT NULL DEFAULT '',
    FetchedAt TEXT NOT NULL,
    UpdatedAt TEXT NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS IX_SharedVehicleRegistries_VehicleKeyComposite ON SharedVehicleRegistries(VehicleKeyComposite);
CREATE INDEX IF NOT EXISTS IX_SharedVehicleRegistries_PlateNoNormalized ON SharedVehicleRegistries(PlateNoNormalized);
CREATE INDEX IF NOT EXISTS IX_SharedVehicleRegistries_VehicleNoNormalized ON SharedVehicleRegistries(VehicleNoNormalized);
CREATE INDEX IF NOT EXISTS IX_SharedVehicleRegistries_PrimaryAreaCode ON SharedVehicleRegistries(PrimaryAreaCode);

CREATE TABLE IF NOT EXISTS AliOrders (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    RowOrder INTEGER NOT NULL DEFAULT 0,
    OrderId TEXT NOT NULL DEFAULT '',
    CustomerPhoneNumber TEXT NOT NULL DEFAULT '',
    CustomerFullName TEXT NOT NULL DEFAULT '',
    Status TEXT NOT NULL DEFAULT '',
    Distance TEXT NOT NULL DEFAULT '',
    DriverPhoneNumber TEXT NOT NULL DEFAULT '',
    DriveNo TEXT NOT NULL DEFAULT '',
    Price TEXT NOT NULL DEFAULT '',
    Location TEXT NOT NULL DEFAULT '',
    BookingTime TEXT NOT NULL DEFAULT '',
    Note TEXT NOT NULL DEFAULT '',
    ProvinceName TEXT NOT NULL DEFAULT '',
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_AliOrders_RowOrder ON AliOrders(RowOrder);
CREATE INDEX IF NOT EXISTS IX_AliOrders_ProvinceName ON AliOrders(ProvinceName);

CREATE TABLE IF NOT EXISTS AliPromotes (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    RowOrder INTEGER NOT NULL DEFAULT 0,
    PromoteId TEXT NOT NULL DEFAULT '',
    PartnerCode TEXT NOT NULL DEFAULT '',
    DriverPhoneNumber TEXT NOT NULL DEFAULT '',
    PriceTrip TEXT NOT NULL DEFAULT '',
    PromotionPrice TEXT NOT NULL DEFAULT '',
    VoucherPrice TEXT NOT NULL DEFAULT '',
    ReturnDiscount TEXT NOT NULL DEFAULT '',
    ExtraFee TEXT NOT NULL DEFAULT '',
    CustomerPay TEXT NOT NULL DEFAULT '',
    PaymentMethod TEXT NOT NULL DEFAULT '',
    SourceCreatedAt TEXT NOT NULL DEFAULT '',
    ProvinceName TEXT NOT NULL DEFAULT '',
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_AliPromotes_RowOrder ON AliPromotes(RowOrder);
CREATE INDEX IF NOT EXISTS IX_AliPromotes_ProvinceName ON AliPromotes(ProvinceName);

CREATE TABLE IF NOT EXISTS AliCancelOrders (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    RowOrder INTEGER NOT NULL DEFAULT 0,
    OrderId TEXT NOT NULL DEFAULT '',
    CustomerPhoneNumber TEXT NOT NULL DEFAULT '',
    CustomerFullName TEXT NOT NULL DEFAULT '',
    Status TEXT NOT NULL DEFAULT '',
    Distance TEXT NOT NULL DEFAULT '',
    DriverPhoneNumber TEXT NOT NULL DEFAULT '',
    DriveNo TEXT NOT NULL DEFAULT '',
    Price TEXT NOT NULL DEFAULT '',
    Location TEXT NOT NULL DEFAULT '',
    BookingTime TEXT NOT NULL DEFAULT '',
    Note TEXT NOT NULL DEFAULT '',
    Type TEXT NOT NULL DEFAULT '',
    ProvinceName TEXT NOT NULL DEFAULT '',
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_AliCancelOrders_RowOrder ON AliCancelOrders(RowOrder);
CREATE INDEX IF NOT EXISTS IX_AliCancelOrders_ProvinceName ON AliCancelOrders(ProvinceName);

CREATE TABLE IF NOT EXISTS AliSwitchboards (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    RowOrder INTEGER NOT NULL DEFAULT 0,
    OrderId TEXT NOT NULL DEFAULT '',
    CustomerPhoneNumber TEXT NOT NULL DEFAULT '',
    CustomerFullName TEXT NOT NULL DEFAULT '',
    Status TEXT NOT NULL DEFAULT '',
    Distance TEXT NOT NULL DEFAULT '',
    DriverPhoneNumber TEXT NOT NULL DEFAULT '',
    DriveNo TEXT NOT NULL DEFAULT '',
    Price TEXT NOT NULL DEFAULT '',
    Location TEXT NOT NULL DEFAULT '',
    BookingTime TEXT NOT NULL DEFAULT '',
    Note TEXT NOT NULL DEFAULT '',
    ProvinceName TEXT NOT NULL DEFAULT '',
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_AliSwitchboards_RowOrder ON AliSwitchboards(RowOrder);
CREATE INDEX IF NOT EXISTS IX_AliSwitchboards_ProvinceName ON AliSwitchboards(ProvinceName);

CREATE TABLE IF NOT EXISTS AliPartnerGsms (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    RowOrder INTEGER NOT NULL DEFAULT 0,
    IdPartner TEXT NOT NULL DEFAULT '',
    IdAli TEXT NOT NULL DEFAULT '',
    TripTime TEXT NOT NULL DEFAULT '',
    CustomerPhoneNumber TEXT NOT NULL DEFAULT '',
    CustomerFullName TEXT NOT NULL DEFAULT '',
    Distance TEXT NOT NULL DEFAULT '',
    Price TEXT NOT NULL DEFAULT '',
    PaymentMethod TEXT NOT NULL DEFAULT '',
    PaymentStatus TEXT NOT NULL DEFAULT '',
    DriverPhoneNumber TEXT NOT NULL DEFAULT '',
    DriverId TEXT NOT NULL DEFAULT '',
    DriveNo TEXT NOT NULL DEFAULT '',
    TripStatus TEXT NOT NULL DEFAULT '',
    PickupLocation TEXT NOT NULL DEFAULT '',
    DropoffLocation TEXT NOT NULL DEFAULT '',
    TypeService TEXT NOT NULL DEFAULT '',
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_AliPartnerGsms_RowOrder ON AliPartnerGsms(RowOrder);

CREATE TABLE IF NOT EXISTS AliPartnerVnPays (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    RowOrder INTEGER NOT NULL DEFAULT 0,
    IdDoiTac TEXT NOT NULL DEFAULT '',
    IdCongTy TEXT NOT NULL DEFAULT '',
    IdHeThong TEXT NOT NULL DEFAULT '',
    ThoiDiemPhatSinhCuocDi TEXT NOT NULL DEFAULT '',
    SdtKhachHang TEXT NOT NULL DEFAULT '',
    TenKhachHang TEXT NOT NULL DEFAULT '',
    QuangDuong TEXT NOT NULL DEFAULT '',
    TienCuoc TEXT NOT NULL DEFAULT '',
    HinhThucThanhToan TEXT NOT NULL DEFAULT '',
    TrangThaiThanhToan TEXT NOT NULL DEFAULT '',
    DienThoaiLaiXe TEXT NOT NULL DEFAULT '',
    MaLaiXe TEXT NOT NULL DEFAULT '',
    SoTai TEXT NOT NULL DEFAULT '',
    BienSoXe TEXT NOT NULL DEFAULT '',
    TrangThaiChuyenDi TEXT NOT NULL DEFAULT '',
    DiemDon TEXT NOT NULL DEFAULT '',
    DiemTra TEXT NOT NULL DEFAULT '',
    DichVu TEXT NOT NULL DEFAULT '',
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_AliPartnerVnPays_RowOrder ON AliPartnerVnPays(RowOrder);

CREATE TABLE IF NOT EXISTS AliOnlineApps (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    RowOrder INTEGER NOT NULL DEFAULT 0,
    DriverRecordId TEXT NOT NULL DEFAULT '',
    DriverName TEXT NOT NULL DEFAULT '',
    DriverPhoneNumber TEXT NOT NULL DEFAULT '',
    DriveNo TEXT NOT NULL DEFAULT '',
    DrivePlate TEXT NOT NULL DEFAULT '',
    Team TEXT NOT NULL DEFAULT '',
    OnlineTime TEXT NOT NULL DEFAULT '',
    ProvinceName TEXT NOT NULL DEFAULT '',
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_AliOnlineApps_RowOrder ON AliOnlineApps(RowOrder);
CREATE INDEX IF NOT EXISTS IX_AliOnlineApps_ProvinceName ON AliOnlineApps(ProvinceName);

CREATE TABLE IF NOT EXISTS GsmLinkConfigs (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    AccountName TEXT NOT NULL DEFAULT 'Tài khoản XANH SM',
    Email TEXT NOT NULL DEFAULT '',
    Password TEXT NOT NULL DEFAULT '',
    PartnerId TEXT NOT NULL DEFAULT '',
    AccessToken TEXT NOT NULL DEFAULT '',
    BaseUrl TEXT NOT NULL DEFAULT 'https://admin-api.vn.gsm-api.net',
    OriginUrl TEXT NOT NULL DEFAULT 'https://admin-customer.xanhsm.com',
    IsConnected INTEGER NOT NULL DEFAULT 0,
    ConnectionState TEXT NOT NULL DEFAULT 'Chưa kết nối',
    RequestLog TEXT NOT NULL DEFAULT '',
    LastConnectedAt TEXT NULL,
    LastStatusMessage TEXT NOT NULL DEFAULT 'Chưa kết nối',
    UpdatedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_GsmLinkConfigs_Email ON GsmLinkConfigs(Email);

CREATE TABLE IF NOT EXISTS GsmOrders (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    RowOrder INTEGER NOT NULL DEFAULT 0,
    AreaCode TEXT NOT NULL DEFAULT '',
    OrderId TEXT NOT NULL DEFAULT '',
    CustomerPhone TEXT NOT NULL DEFAULT '',
    DriverName TEXT NOT NULL DEFAULT '',
    Status TEXT NOT NULL DEFAULT '',
    Distance TEXT NOT NULL DEFAULT '0',
    DriverPhone TEXT NOT NULL DEFAULT '',
    VehicleNo TEXT NOT NULL DEFAULT '',
    TotalFee TEXT NOT NULL DEFAULT '0',
    TotalPay TEXT NOT NULL DEFAULT '0',
    Tip TEXT NOT NULL DEFAULT '0',
    CreateTime TEXT NOT NULL DEFAULT '',
    OrderTime TEXT NOT NULL DEFAULT '',
    CompletedTime TEXT NOT NULL DEFAULT '',
    PaymentMethod TEXT NOT NULL DEFAULT '',
    LicensePlate TEXT NOT NULL DEFAULT '',
    FromDate TEXT NOT NULL,
    ToDate TEXT NOT NULL,
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_GsmOrders_RowOrder ON GsmOrders(RowOrder);
CREATE INDEX IF NOT EXISTS IX_GsmOrders_OrderId ON GsmOrders(OrderId);
CREATE INDEX IF NOT EXISTS IX_GsmOrders_AreaCode ON GsmOrders(AreaCode);
CREATE INDEX IF NOT EXISTS IX_GsmOrders_VehicleNo ON GsmOrders(VehicleNo);
CREATE INDEX IF NOT EXISTS IX_GsmOrders_CreatedAt ON GsmOrders(CreatedAt);

CREATE TABLE IF NOT EXISTS GsmCancelOrders (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    RowOrder INTEGER NOT NULL DEFAULT 0,
    AreaCode TEXT NOT NULL DEFAULT '',
    OrderId TEXT NOT NULL DEFAULT '',
    CustomerPhone TEXT NOT NULL DEFAULT '',
    DriverName TEXT NOT NULL DEFAULT '',
    Status TEXT NOT NULL DEFAULT '',
    CancelBy TEXT NOT NULL DEFAULT '',
    Distance TEXT NOT NULL DEFAULT '0',
    DriverPhone TEXT NOT NULL DEFAULT '',
    VehicleNo TEXT NOT NULL DEFAULT '',
    TotalFee TEXT NOT NULL DEFAULT '0',
    TotalPay TEXT NOT NULL DEFAULT '0',
    CreateTime TEXT NOT NULL DEFAULT '',
    OrderTime TEXT NOT NULL DEFAULT '',
    CompletedTime TEXT NOT NULL DEFAULT '',
    PaymentMethod TEXT NOT NULL DEFAULT '',
    LicensePlate TEXT NOT NULL DEFAULT '',
    PickUpAddress TEXT NOT NULL DEFAULT '',
    DropOffAddress TEXT NOT NULL DEFAULT '',
    CancelReason TEXT NOT NULL DEFAULT '',
    FromDate TEXT NOT NULL,
    ToDate TEXT NOT NULL,
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_GsmCancelOrders_RowOrder ON GsmCancelOrders(RowOrder);
CREATE INDEX IF NOT EXISTS IX_GsmCancelOrders_OrderId ON GsmCancelOrders(OrderId);
CREATE INDEX IF NOT EXISTS IX_GsmCancelOrders_AreaCode ON GsmCancelOrders(AreaCode);
CREATE INDEX IF NOT EXISTS IX_GsmCancelOrders_VehicleNo ON GsmCancelOrders(VehicleNo);
CREATE INDEX IF NOT EXISTS IX_GsmCancelOrders_CreatedAt ON GsmCancelOrders(CreatedAt);

CREATE TABLE IF NOT EXISTS GsmTransactions (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    RowOrder INTEGER NOT NULL DEFAULT 0,
    OrderId TEXT NOT NULL DEFAULT '',
    Amount TEXT NOT NULL DEFAULT '0',
    TransactionTime TEXT NOT NULL DEFAULT '',
    FromDate TEXT NOT NULL,
    ToDate TEXT NOT NULL,
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_GsmTransactions_RowOrder ON GsmTransactions(RowOrder);
CREATE INDEX IF NOT EXISTS IX_GsmTransactions_OrderId ON GsmTransactions(OrderId);
CREATE INDEX IF NOT EXISTS IX_GsmTransactions_CreatedAt ON GsmTransactions(CreatedAt);

CREATE TABLE IF NOT EXISTS GsmExportCurrents (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    RowOrder INTEGER NOT NULL DEFAULT 0,
    AreaCode TEXT NOT NULL DEFAULT '',
    OrderId TEXT NOT NULL DEFAULT '',
    Status TEXT NOT NULL DEFAULT '',
    ServiceName TEXT NOT NULL DEFAULT '',
    CreateTime TEXT NOT NULL DEFAULT '',
    OrderTime TEXT NOT NULL DEFAULT '',
    CompletedTime TEXT NOT NULL DEFAULT '',
    CustomerPhone TEXT NOT NULL DEFAULT '',
    DriverPhone TEXT NOT NULL DEFAULT '',
    DriverName TEXT NOT NULL DEFAULT '',
    VehicleModel TEXT NOT NULL DEFAULT '',
    LicensePlate TEXT NOT NULL DEFAULT '',
    VehicleNo TEXT NOT NULL DEFAULT '-',
    SapProfileId TEXT NOT NULL DEFAULT '',
    Depot TEXT NOT NULL DEFAULT '',
    PickupCity TEXT NOT NULL DEFAULT '',
    PickUpAddress TEXT NOT NULL DEFAULT '',
    DropOffAddress TEXT NOT NULL DEFAULT '',
    Distance TEXT NOT NULL DEFAULT '0',
    PaymentMethod TEXT NOT NULL DEFAULT '',
    TipAmount TEXT NOT NULL DEFAULT '0',
    TotalFee TEXT NOT NULL DEFAULT '0',
    TotalPay TEXT NOT NULL DEFAULT '0',
    CancelReason TEXT NOT NULL DEFAULT '',
    CancelBy TEXT NOT NULL DEFAULT '',
    CellsAtoBBJson TEXT NOT NULL DEFAULT '[]',
    ExportS3Key TEXT NOT NULL DEFAULT '',
    FromDate TEXT NOT NULL,
    ToDate TEXT NOT NULL,
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_GsmExportCurrents_RowOrder ON GsmExportCurrents(RowOrder);
CREATE INDEX IF NOT EXISTS IX_GsmExportCurrents_OrderId ON GsmExportCurrents(OrderId);
CREATE INDEX IF NOT EXISTS IX_GsmExportCurrents_VehicleNo ON GsmExportCurrents(VehicleNo);
CREATE INDEX IF NOT EXISTS IX_GsmExportCurrents_Status ON GsmExportCurrents(Status);

CREATE TABLE IF NOT EXISTS GsmExportArchives (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
    RowOrder INTEGER NOT NULL DEFAULT 0,
    AreaCode TEXT NOT NULL DEFAULT '',
    OrderId TEXT NOT NULL DEFAULT '',
    Status TEXT NOT NULL DEFAULT '',
    ServiceName TEXT NOT NULL DEFAULT '',
    CreateTime TEXT NOT NULL DEFAULT '',
    OrderTime TEXT NOT NULL DEFAULT '',
    CompletedTime TEXT NOT NULL DEFAULT '',
    CustomerPhone TEXT NOT NULL DEFAULT '',
    DriverPhone TEXT NOT NULL DEFAULT '',
    DriverName TEXT NOT NULL DEFAULT '',
    VehicleModel TEXT NOT NULL DEFAULT '',
    LicensePlate TEXT NOT NULL DEFAULT '',
    VehicleNo TEXT NOT NULL DEFAULT '-',
    SapProfileId TEXT NOT NULL DEFAULT '',
    Depot TEXT NOT NULL DEFAULT '',
    PickupCity TEXT NOT NULL DEFAULT '',
    PickUpAddress TEXT NOT NULL DEFAULT '',
    DropOffAddress TEXT NOT NULL DEFAULT '',
    Distance TEXT NOT NULL DEFAULT '0',
    PaymentMethod TEXT NOT NULL DEFAULT '',
    TipAmount TEXT NOT NULL DEFAULT '0',
    TotalFee TEXT NOT NULL DEFAULT '0',
    TotalPay TEXT NOT NULL DEFAULT '0',
    CancelReason TEXT NOT NULL DEFAULT '',
    CancelBy TEXT NOT NULL DEFAULT '',
    CellsAtoBBJson TEXT NOT NULL DEFAULT '[]',
    ExportS3Key TEXT NOT NULL DEFAULT '',
    FromDate TEXT NOT NULL,
    ToDate TEXT NOT NULL,
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_GsmExportArchives_OrderId ON GsmExportArchives(OrderId);
CREATE INDEX IF NOT EXISTS IX_GsmExportArchives_RowOrder ON GsmExportArchives(RowOrder);
CREATE INDEX IF NOT EXISTS IX_GsmExportArchives_VehicleNo ON GsmExportArchives(VehicleNo);
CREATE INDEX IF NOT EXISTS IX_GsmExportArchives_Status ON GsmExportArchives(Status);
CREATE INDEX IF NOT EXISTS IX_GsmExportArchives_LicensePlate ON GsmExportArchives(LicensePlate);
CREATE INDEX IF NOT EXISTS IX_GsmExportArchives_SapProfileId ON GsmExportArchives(SapProfileId);
CREATE INDEX IF NOT EXISTS IX_GsmExportArchives_CreatedAt ON GsmExportArchives(CreatedAt);
" );

    // Nâng cấp database cũ: bổ sung cột ghép tài xế cho bảng cuốc mà không làm mất dữ liệu.
    await EnsureColumnAsync(db, "TaxiTripCurrents", "DriverNames", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripCurrents", "DriverEmployeeCodes", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripCurrents", "DriverPhones", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripCurrents", "ShiftSoTai", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripCurrents", "DriverCount", "INTEGER NOT NULL DEFAULT 0");
    await EnsureColumnAsync(db, "TaxiTripCurrents", "DriverMatchStatus", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripCurrents", "DriverShiftStartAt", "TEXT NULL");
    await EnsureColumnAsync(db, "TaxiTripCurrents", "DriverShiftNextAt", "TEXT NULL");
    await EnsureColumnAsync(db, "TaxiTripCurrents", "AppUserName", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripCurrents", "AppVehicleNo", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripCurrents", "AppVehicleCode", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripCurrents", "AppTripId", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripCurrents", "AppMatchStatus", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripArchives", "DriverNames", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripArchives", "DriverEmployeeCodes", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripArchives", "DriverPhones", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripArchives", "ShiftSoTai", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripArchives", "DriverCount", "INTEGER NOT NULL DEFAULT 0");
    await EnsureColumnAsync(db, "TaxiTripArchives", "DriverMatchStatus", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripArchives", "DriverShiftStartAt", "TEXT NULL");
    await EnsureColumnAsync(db, "TaxiTripArchives", "DriverShiftNextAt", "TEXT NULL");
    await EnsureColumnAsync(db, "TaxiTripArchives", "AppUserName", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripArchives", "AppVehicleNo", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripArchives", "AppVehicleCode", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripArchives", "AppTripId", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "TaxiTripArchives", "AppMatchStatus", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "GsmLinkConfigs", "ConnectionState", "TEXT NOT NULL DEFAULT 'Chưa kết nối'");
    await EnsureColumnAsync(db, "GsmLinkConfigs", "RequestLog", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "GsmOrders", "CreateTime", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "GsmOrders", "OrderTime", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "GsmOrders", "CompletedTime", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "GsmOrders", "PickUpAddress", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "GsmOrders", "DropOffAddress", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "GsmOrders", "CustomerName", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "GsmOrders", "ServiceName", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "GsmCancelOrders", "CreateTime", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "GsmCancelOrders", "OrderTime", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "GsmCancelOrders", "CompletedTime", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "GsmCancelOrders", "CustomerName", "TEXT NOT NULL DEFAULT ''");
    await EnsureColumnAsync(db, "GsmCancelOrders", "ServiceName", "TEXT NOT NULL DEFAULT ''");

    // Đảm bảo cả 2 bảng GsmExportCurrents (Current) và GsmExportArchives (Kho) có cấu trúc cột giống hệt nhau (đầy đủ 60 cột GSM + SoHieu + TollFee).
    (string Col, string Def)[] gsmFullColumns =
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
    foreach (var tbl in new[] { "GsmExportCurrents", "GsmExportArchives" })
    {
        foreach (var (col, def) in gsmFullColumns)
        {
            await EnsureColumnAsync(db, tbl, col, def);
        }
    }
    await db.Database.ExecuteSqlRawAsync("CREATE INDEX IF NOT EXISTS IX_GsmExportCurrents_SoHieu ON GsmExportCurrents(SoHieu);");
    await db.Database.ExecuteSqlRawAsync("CREATE INDEX IF NOT EXISTS IX_GsmExportArchives_SoHieu ON GsmExportArchives(SoHieu);");
    await MigrateAppTripTablesIfNeededAsync(db);
    await db.Database.ExecuteSqlRawAsync("CREATE INDEX IF NOT EXISTS IX_TaxiTripCurrents_AreaCode_DriverShiftStartAt ON TaxiTripCurrents(AreaCode, DriverShiftStartAt);");
    await db.Database.ExecuteSqlRawAsync("CREATE INDEX IF NOT EXISTS IX_TaxiTripArchives_AreaCode_DriverShiftStartAt ON TaxiTripArchives(AreaCode, DriverShiftStartAt);");

    // Dữ liệu của các phiên bản cũ chưa có khái niệm khu vực.
    // Migrate đúng MỘT LẦN sang Kho Bạc Liêu để giữ các ngày cũ.
    await db.Database.ExecuteSqlRawAsync(@"
CREATE TABLE IF NOT EXISTS AppMigrations (
    MigrationKey TEXT NOT NULL PRIMARY KEY,
    AppliedAt TEXT NOT NULL
);

INSERT INTO TaxiTripArchiveSyncs
    (LegacySyncId, AreaCode, AreaName, SourceUserName, FileId, ReportId,
     FromDate, ToDate, FromTime, ToTime, RowCount, CreatedAt, SavedAt)
SELECT s.Id, 'BL', 'Bạc Liêu', 'legacy', s.FileId, s.ReportId,
       s.FromDate, s.ToDate, s.FromTime, s.ToTime, s.RowCount, s.CreatedAt, s.CreatedAt
FROM TaxiTripSyncs s
WHERE NOT EXISTS (SELECT 1 FROM AppMigrations WHERE MigrationKey = 'LegacyTripsToBLArchiveV1')
  AND NOT EXISTS (SELECT 1 FROM TaxiTripArchiveSyncs a WHERE a.LegacySyncId = s.Id);

INSERT INTO TaxiTripArchives
    (SyncId, AreaCode, RowOrder, SoHieu, BienSo, BatDau, KetThuc,
     KmCoKhach, KmRong, TongKm, ThanhTien, DiemDau, DiemCuoi, CreatedAt, SavedAt)
SELECT a.Id, 'BL', t.RowOrder, t.SoHieu, t.BienSo, t.BatDau, t.KetThuc,
       t.KmCoKhach, t.KmRong, t.TongKm, t.ThanhTien, t.DiemDau, t.DiemCuoi,
       t.CreatedAt, t.CreatedAt
FROM TaxiTrips t
JOIN TaxiTripArchiveSyncs a ON a.LegacySyncId = t.SyncId
WHERE NOT EXISTS (SELECT 1 FROM AppMigrations WHERE MigrationKey = 'LegacyTripsToBLArchiveV1')
  AND NOT EXISTS (
      SELECT 1 FROM TaxiTripArchives x
      WHERE x.SyncId = a.Id AND x.RowOrder = t.RowOrder
  );

INSERT OR IGNORE INTO AppMigrations(MigrationKey, AppliedAt)
VALUES ('LegacyTripsToBLArchiveV1', datetime('now'));
" );
}

static async Task EnsureColumnAsync(LocalDbContext db, string tableName, string columnName, string definition)
{
    var connection = db.Database.GetDbConnection();
    if (connection.State != System.Data.ConnectionState.Open)
        await connection.OpenAsync();

    await using var check = connection.CreateCommand();
    check.CommandText = $"PRAGMA table_info(\"{tableName}\")";
    await using var reader = await check.ExecuteReaderAsync();
    var exists = false;
    while (await reader.ReadAsync())
    {
        if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
        {
            exists = true;
            break;
        }
    }
    await reader.DisposeAsync();

    if (exists) return;
    await using var alter = connection.CreateCommand();
    alter.CommandText = $"ALTER TABLE \"{tableName}\" ADD COLUMN \"{columnName}\" {definition}";
    await alter.ExecuteNonQueryAsync();
}

static async Task MigrateAppTripTablesIfNeededAsync(LocalDbContext db)
{
    var connection = db.Database.GetDbConnection();
    if (connection.State != System.Data.ConnectionState.Open)
        await connection.OpenAsync();

    var hasLegacyColumn = false;
    await using (var check = connection.CreateCommand())
    {
        check.CommandText = "PRAGMA table_info(\"AppTripCurrents\")";
        await using var reader = await check.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var col = reader.GetString(1);
            if (string.Equals(col, "GeneratedId", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(col, "VehicleDateKey", StringComparison.OrdinalIgnoreCase))
            {
                hasLegacyColumn = true;
                break;
            }
        }
    }

    if (!hasLegacyColumn)
        return;

    await db.Database.ExecuteSqlRawAsync(@"
CREATE TABLE AppTripCurrents_New (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, AreaCode TEXT NOT NULL, RowOrder INTEGER NOT NULL,
    VehicleNo TEXT NOT NULL, PlateNo TEXT NOT NULL, UserName TEXT NOT NULL,
    PickupDate TEXT NOT NULL, DropOffDate TEXT NULL, Km TEXT NOT NULL, EmptyKm TEXT NOT NULL, TotalKm TEXT NOT NULL,
    WaitTimeMinutes TEXT NOT NULL, WaitCharge TEXT NOT NULL, Charge TEXT NOT NULL, RealCharge TEXT NOT NULL,
    TripId TEXT NOT NULL, FromPlaceName TEXT NOT NULL, ToPlaceName TEXT NOT NULL, CreatedAt TEXT NOT NULL
);
INSERT INTO AppTripCurrents_New (Id, AreaCode, RowOrder, VehicleNo, PlateNo, UserName, PickupDate, DropOffDate, Km, EmptyKm, TotalKm, WaitTimeMinutes, WaitCharge, Charge, RealCharge, TripId, FromPlaceName, ToPlaceName, CreatedAt)
SELECT Id, AreaCode, RowOrder, VehicleNo, PlateNo, UserName, PickupDate, DropOffDate, Km, EmptyKm, TotalKm, WaitTimeMinutes, WaitCharge, Charge, RealCharge, TripId, FromPlaceName, ToPlaceName, CreatedAt FROM AppTripCurrents;
DROP TABLE AppTripCurrents;
ALTER TABLE AppTripCurrents_New RENAME TO AppTripCurrents;
CREATE INDEX IF NOT EXISTS IX_AppTripCurrents_AreaCode_CreatedAt ON AppTripCurrents(AreaCode, CreatedAt);
CREATE INDEX IF NOT EXISTS IX_AppTripCurrents_AreaCode_VehicleNo_PickupDate ON AppTripCurrents(AreaCode, VehicleNo, PickupDate);
CREATE INDEX IF NOT EXISTS IX_AppTripCurrents_AreaCode_PlateNo_PickupDate ON AppTripCurrents(AreaCode, PlateNo, PickupDate);

CREATE TABLE AppTripArchives_New (
    Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, AreaCode TEXT NOT NULL, RowOrder INTEGER NOT NULL,
    VehicleNo TEXT NOT NULL, PlateNo TEXT NOT NULL, UserName TEXT NOT NULL,
    PickupDate TEXT NOT NULL, DropOffDate TEXT NULL, Km TEXT NOT NULL, EmptyKm TEXT NOT NULL, TotalKm TEXT NOT NULL,
    WaitTimeMinutes TEXT NOT NULL, WaitCharge TEXT NOT NULL, Charge TEXT NOT NULL, RealCharge TEXT NOT NULL,
    TripId TEXT NOT NULL, FromPlaceName TEXT NOT NULL, ToPlaceName TEXT NOT NULL, CreatedAt TEXT NOT NULL, SavedAt TEXT NOT NULL
);
INSERT INTO AppTripArchives_New (Id, AreaCode, RowOrder, VehicleNo, PlateNo, UserName, PickupDate, DropOffDate, Km, EmptyKm, TotalKm, WaitTimeMinutes, WaitCharge, Charge, RealCharge, TripId, FromPlaceName, ToPlaceName, CreatedAt, SavedAt)
SELECT Id, AreaCode, RowOrder, VehicleNo, PlateNo, UserName, PickupDate, DropOffDate, Km, EmptyKm, TotalKm, WaitTimeMinutes, WaitCharge, Charge, RealCharge, TripId, FromPlaceName, ToPlaceName, CreatedAt, SavedAt FROM AppTripArchives;
DROP TABLE AppTripArchives;
ALTER TABLE AppTripArchives_New RENAME TO AppTripArchives;
CREATE INDEX IF NOT EXISTS IX_AppTripArchives_AreaCode_CreatedAt ON AppTripArchives(AreaCode, CreatedAt);
CREATE INDEX IF NOT EXISTS IX_AppTripArchives_AreaCode_VehicleNo_PickupDate ON AppTripArchives(AreaCode, VehicleNo, PickupDate);
CREATE INDEX IF NOT EXISTS IX_AppTripArchives_AreaCode_PlateNo_PickupDate ON AppTripArchives(AreaCode, PlateNo, PickupDate);
");
}

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

