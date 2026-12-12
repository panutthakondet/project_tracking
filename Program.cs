using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProjectTracking.Data;
using ProjectTracking.Models;
using ProjectTracking.Services;
using ProjectTracking.Middleware;
using DotNetEnv;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.CookiePolicy;
using Microsoft.AspNetCore.DataProtection;
using System.IO;
using Microsoft.Extensions.FileProviders;
using Microsoft.AspNetCore.Http.Features;
using QuestPDF.Infrastructure;
using ProjectTracking.Hubs;

var builder = WebApplication.CreateBuilder(args);

// ==================================================
// LOAD .env FILE
// ==================================================
var envPath = Path.Combine(builder.Environment.ContentRootPath, ".env");
if (File.Exists(envPath))
{
    Env.Load(envPath);
}

ProjectTracking.Services.Security.SecurityServerSettings.Load(builder.Configuration,
    Environment.GetEnvironmentVariable("PROJECTTRACKING_SERVER_CONFIG_FILE")
    ?? (OperatingSystem.IsWindows() ? ProjectTracking.Services.Security.SecurityServerSettings.DefaultPath : null));

// ==================================================
// ENV HELPERS
// ==================================================
string GetEnv(string key)
{
    var v = Environment.GetEnvironmentVariable(key);
    if (string.IsNullOrWhiteSpace(v))
        throw new InvalidOperationException($"❌ Missing environment variable: {key}");
    return v;
}

string? GetEnvOrNull(string key) => Environment.GetEnvironmentVariable(key);

int GetEnvIntOrDefault(string key, int defaultValue = 0)
{
    var raw = GetEnvOrNull(key);
    return int.TryParse(raw, out var n) ? n : defaultValue;
}

bool GetEnvBoolOrDefault(string key, bool defaultValue = false)
{
    var raw = GetEnvOrNull(key);
    if (string.IsNullOrWhiteSpace(raw)) return defaultValue;

    if (raw.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
    if (raw.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
    if (raw == "1") return true;
    if (raw == "0") return false;
    if (raw.Equals("yes", StringComparison.OrdinalIgnoreCase)) return true;
    if (raw.Equals("no", StringComparison.OrdinalIgnoreCase)) return false;

    return defaultValue;
}

// ==================================================
// Services
// ==================================================
builder.Services
    .AddControllersWithViews(options =>
    {
        options.MaxModelBindingCollectionSize = 10000;
    })
    .AddSessionStateTempDataProvider();

builder.Services.AddHttpContextAccessor();

// ==================================================
// File Upload Limit (รองรับ TOR / BRD ขนาดใหญ่)
// ==================================================
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 209715200; // 200 MB
    options.ValueCountLimit = 10000;
});

// ==================================================
// DataProtection (แก้ Session/Antiforgery พังหลังรีสตาร์ท IIS)
// ==================================================
// ✅ ทำให้ key ไม่หายทุกครั้งที่รีสตาร์ท (แก้ warning + Error unprotecting cookie)
var keyPath =
    GetEnvOrNull("DATAPROTECTION_KEYS_PATH")
    ?? (OperatingSystem.IsWindows()
        ? @"C:\inetpub\keys\ProjectTracking"
        : Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".aspnet", "DataProtection-Keys", "ProjectTracking"));
Directory.CreateDirectory(keyPath);

builder.Services
    .AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keyPath))
    .SetApplicationName("ProjectTracking");

// ==================================================
// Database (MySQL)
// ==================================================
var mysqlConnection = GetEnv("MYSQL_CONNECTION");

builder.Services.AddDbContextFactory<AppDbContext>(options =>
    options.UseMySql(
        mysqlConnection,
        ServerVersion.AutoDetect(mysqlConnection)
    )
);

builder.Services.AddScoped<AppDbContext>(sp =>
    sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext()
);

// ==================================================
// Session
// ==================================================
builder.Services.AddDistributedMemoryCache();

builder.Services.AddSession(options =>
{
    options.IdleTimeout = TimeSpan.FromHours(2);
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true;

    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
        ? CookieSecurePolicy.SameAsRequest
        : CookieSecurePolicy.Always;
});

builder.Services.Configure<CookiePolicyOptions>(options =>
{
    options.MinimumSameSitePolicy = SameSiteMode.Lax;
    options.Secure = builder.Environment.IsDevelopment()
        ? CookieSecurePolicy.SameAsRequest
        : CookieSecurePolicy.Always;

    options.HttpOnly = Microsoft.AspNetCore.CookiePolicy.HttpOnlyPolicy.Always;
});

// ==================================================
// HTTPS Redirection
// ==================================================
var httpsPort = 5001;
var httpsPortEnv = GetEnvOrNull("ASPNETCORE_HTTPS_PORT");
if (int.TryParse(httpsPortEnv, out var p) && p > 0) httpsPort = p;

builder.Services.AddHttpsRedirection(options =>
{
    options.HttpsPort = httpsPort;
});

// ==================================================
// Email (SMTP from env / .env) - ไม่ล่มถ้าขาด
// ==================================================
builder.Services.Configure<EmailSettings>(options =>
{
    options.SmtpServer = GetEnvOrNull("SMTP_SERVER") ?? "";
    options.Port       = GetEnvIntOrDefault("SMTP_PORT", 0);
    options.Username   = GetEnvOrNull("SMTP_USERNAME") ?? "";
    options.Password   = GetEnvOrNull("SMTP_PASSWORD") ?? "";
    options.EnableSsl  = GetEnvBoolOrDefault("SMTP_ENABLE_SSL", false);

    // รองรับทั้งสองชื่อ (คุณถามว่า SMTP_SENDER_EMAIL เหมือน SMTP_FROM ไหม)
    options.SenderEmail =
        GetEnvOrNull("SMTP_SENDER_EMAIL")
        ?? GetEnvOrNull("SMTP_FROM")
        ?? "";

    // ถ้าอยาก “บังคับ Production ต้องมีครบ” ให้เปิดบล็อคนี้
    /*
    if (!builder.Environment.IsDevelopment())
    {
        _ = GetEnv("SMTP_SERVER");
        _ = GetEnv("SMTP_PORT");
        _ = GetEnv("SMTP_USERNAME");
        _ = GetEnv("SMTP_PASSWORD");
        _ = GetEnv("SMTP_ENABLE_SSL");
        _ = GetEnv("SMTP_SENDER_EMAIL"); // หรือ SMTP_FROM
    }
    */
});

builder.Services.AddScoped<EmailService>();
builder.Services.AddScoped<WebNotificationService>();
builder.Services.AddHttpClient("WebPush", client => client.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
// Set false on development instances that point at production storage but do not share its key ring.
if (!string.Equals(GetEnvOrNull("WEB_PUSH_DISPATCH_ENABLED") ?? builder.Configuration["WEB_PUSH_DISPATCH_ENABLED"], "false", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddHostedService<WebPushDispatcher>();
builder.Services.AddHttpClient<TelegramMessagingService>();
builder.Services.AddScoped<TelegramNotificationSettingsService>();
builder.Services.AddScoped<StatusApprovalService>();
builder.Services.AddScoped<WorkflowStatusService>();
builder.Services.AddScoped<OverdueMailService>();
builder.Services.AddScoped<OverdueNotificationService>();
builder.Services.AddScoped<MeetingNotificationService>();
builder.Services.AddScoped<FieldServiceNotificationService>();
builder.Services.AddScoped<UserThemeService>();
builder.Services.AddScoped<ProjectTracking.Services.Security.SecurityStorage>();
builder.Services.AddScoped<ProjectTracking.Services.Security.SecurityLoginStore>();
builder.Services.AddScoped<ProjectTracking.Services.Security.SecurityScanService>();
builder.Services.AddScoped<AttendancePolicyService>();
builder.Services.AddSignalR(options =>
{
    options.EnableDetailedErrors = builder.Environment.IsDevelopment();
    options.MaximumReceiveMessageSize = 64 * 1024;
});
// Overdue email automation is disabled. We will replace it with in-app bell notifications.
// Keep OverdueMailService registered for existing manual flows and future reference.
builder.Services.AddHostedService<OverdueNotificationBackgroundService>();
builder.Services.AddHostedService<MeetingReminderBackgroundService>();
builder.Services.AddSingleton<ProjectTracking.Services.Security.SecurityUptimeWorker>();
builder.Services.AddHostedService(services => services.GetRequiredService<ProjectTracking.Services.Security.SecurityUptimeWorker>());

QuestPDF.Settings.License = LicenseType.Community;
var app = builder.Build();

var webRootPath = app.Environment.WebRootPath;
if (string.IsNullOrWhiteSpace(webRootPath))
{
    webRootPath = Path.Combine(app.Environment.ContentRootPath, "wwwroot");
}

Directory.CreateDirectory(webRootPath);
var uploadsPath = Path.Combine(webRootPath, "uploads");
Directory.CreateDirectory(uploadsPath);

await EnsureLoginUserProfileColumnAsync(app.Services);
await EnsureEmployeeLoginUserLinksAsync(app.Services);
await EnsureActivityCreatedAtColumnsAsync(app.Services);
await EnsureEmployeePositionTableAsync(app.Services);
await EnsureProjectDepartmentTableAsync(app.Services);
await EnsureWorkflowStatusTablesAsync(app.Services);
await EnsurePhaseAssignActualDateColumnsAsync(app.Services);
await EnsureProjectWarrantyDateColumnsAsync(app.Services);
await EnsureProjectTextColumnsAsync(app.Services);
await EnsureProjectDetailColumnsAsync(app.Services);
await EnsureTestTemplateGroupControlTableAsync(app.Services);
await EnsureMeetingGroupTablesAsync(app.Services);
await EnsureFieldServiceTablesAsync(app.Services);
await EnsureProjectPmEmpIdColumnAsync(app.Services);
await EnsureProjectTeamMemberTableAsync(app.Services);
await EnsureStatusApprovalRequestTableAsync(app.Services);
await EnsureMeetingStatusColumnAsync(app.Services);
await EnsureUserNotificationTableAsync(app.Services);
await EnsureNotificationSendLogTableAsync(app.Services);
await WebNotificationSchema.EnsureAsync(app.Services);
await EnsureProjectFollowupCreatedByColumnAsync(app.Services);
await EnsureProjectDocumentsTableAsync(app.Services);
await EnsureProjectDocumentTypeTableAsync(app.Services);
await EnsureEmployeeDocumentsTableAsync(app.Services);
await EnsureEmployeeDocumentTypeTableAsync(app.Services);
await EnsureEmployeeNotesTableAsync(app.Services);
await EnsureSystemConfigTableAsync(app.Services);
await EnsureSystemUpdateAnnouncementSchemaAsync(app.Services);
await EnsureAttendanceSchemaAsync(app.Services);
await EnsureThemePresetTablesAsync(app.Services);
await ProjectTracking.Services.Security.SecuritySchema.EnsureAsync(app.Services);
await EnsureMeetingRoomProfileTableAsync(app.Services);
await EnsureTelegramRecipientTableAsync(app.Services);
await EnsureWeeklyReportTablesAsync(app.Services);
await EnsureRequirementBoardTablesAsync(app.Services);
await EnsureIssueDevStatusValuesAsync(app.Services);
await EnsureProjectIssueNumbersAsync(app.Services);
await EnsureSupportOrderStatusValuesAsync(app.Services);
await EnsureTestScenarioReadyStatusValuesAsync(app.Services);
await EnsureTestScenarioTemplateRemarkColumnAsync(app.Services);
await EnsureTestScenarioTypeColumnAsync(app.Services);
await EnsureTestScenarioIndexesAsync(app.Services);
await EnsureDevGitHistoryTablesAsync(app.Services);

if (args.Contains("--cleanup-statuses", StringComparer.OrdinalIgnoreCase))
{
    await PrintStatusCleanupSummaryAsync(app.Services);
    Console.WriteLine("ProjectIssues and SupportOrders status cleanup completed.");
    return;
}

// allow large upload requests
app.Use(async (context, next) =>
{
    var maxBodySizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (maxBodySizeFeature != null && !maxBodySizeFeature.IsReadOnly)
    {
        maxBodySizeFeature.MaxRequestBodySize = 209715200; // 200 MB
    }
    await next();
});

// ==================================================
// Middleware
// ==================================================
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
    app.UseHttpsRedirection();
}

app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["Permissions-Policy"] = "geolocation=(self), microphone=(self), camera=(self), display-capture=(self)";

    context.Response.Headers["Content-Security-Policy"] =
        "default-src 'self'; " +
        "img-src 'self' data: blob: https://maps.gstatic.com https://maps.googleapis.com https://*.google.com https://images.unsplash.com https://plus.unsplash.com; " +
        "style-src 'self' 'unsafe-inline' https://fonts.googleapis.com https://maps.googleapis.com https://cdn.jsdelivr.net; " +
        "script-src 'self' 'unsafe-inline' https://maps.googleapis.com https://maps.gstatic.com https://cdn.jsdelivr.net https:; " +
        "font-src 'self' data: https://fonts.gstatic.com https:; " +
        "connect-src 'self' ws: wss: https://maps.googleapis.com https://maps.gstatic.com https://cdn.jsdelivr.net; " +
        "frame-src https://www.google.com https://maps.google.com;";

    await next();
});

var pwaContentTypes = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
pwaContentTypes.Mappings[".webmanifest"] = "application/manifest+json";
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = pwaContentTypes,
    OnPrepareResponse = context =>
    {
        if (context.File.Name is "sw.js" or "manifest.webmanifest" or "offline.html")
            context.Context.Response.Headers["Cache-Control"] = "no-cache";
    }
});
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(uploadsPath),
    RequestPath = "/uploads"
});
app.UseRouting();

app.UseCookiePolicy();
app.UseSession();

app.UseAuthentication();
app.UseAuthorization();

app.UseRequireLogin();

// ==================================================
// Route
// ==================================================
app.MapGet("/uploads/profiles/{**path}", () =>
    Results.Redirect(ProfileImagePathResolver.DefaultPath));
app.MapControllers();
app.MapHub<MeetingRoomHub>("/hubs/meeting-room");

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}"
);

app.Run();

static async Task EnsureFieldServiceTablesAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;
    if (shouldClose) await connection.OpenAsync();
    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `field_service_visits` (
              `visit_id` int NOT NULL AUTO_INCREMENT,
              `coop_id` int NOT NULL,
              `title` varchar(200) NOT NULL,
              `service_type` varchar(50) NOT NULL DEFAULT 'MA',
              `visit_date` date NOT NULL,
              `end_visit_date` date NULL,
              `start_time` time NULL,
              `end_time` time NULL,
              `location` varchar(255) NULL,
              `contact_name` varchar(150) NULL,
              `contact_phone` varchar(50) NULL,
              `description` text NULL,
              `service_result` text NULL,
              `status` varchar(30) NOT NULL DEFAULT 'PLANNED',
              `next_visit_date` date NULL,
              `created_by` int NULL,
              `created_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
              `updated_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
              PRIMARY KEY (`visit_id`),
              KEY `idx_field_service_coop` (`coop_id`),
              KEY `idx_field_service_date_status` (`visit_date`,`status`),
              CONSTRAINT `fk_field_service_coop` FOREIGN KEY (`coop_id`) REFERENCES `cnt_m_coop` (`coop_id`) ON DELETE RESTRICT
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8;

            CREATE TABLE IF NOT EXISTS `field_service_assignees` (
              `assignee_id` int NOT NULL AUTO_INCREMENT,
              `visit_id` int NOT NULL,
              `emp_id` int NOT NULL,
              PRIMARY KEY (`assignee_id`),
              UNIQUE KEY `uq_field_service_assignee` (`visit_id`,`emp_id`),
              KEY `idx_field_service_assignee_emp` (`emp_id`),
              CONSTRAINT `fk_field_service_assignee_visit` FOREIGN KEY (`visit_id`) REFERENCES `field_service_visits` (`visit_id`) ON DELETE CASCADE,
              CONSTRAINT `fk_field_service_assignee_emp` FOREIGN KEY (`emp_id`) REFERENCES `employee` (`emp_id`) ON DELETE RESTRICT
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8;

            CREATE TABLE IF NOT EXISTS `field_service_attachments` (
              `attachment_id` int NOT NULL AUTO_INCREMENT,
              `visit_id` int NOT NULL,
              `file_name` varchar(255) NOT NULL,
              `file_path` varchar(500) NOT NULL,
              `content_type` varchar(150) NULL,
              `file_size` bigint NOT NULL DEFAULT 0,
              `uploaded_by` int NULL,
              `uploaded_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
              PRIMARY KEY (`attachment_id`),
              KEY `idx_field_service_attachment_visit` (`visit_id`),
              KEY `idx_field_service_attachment_uploaded` (`uploaded_at`),
              CONSTRAINT `fk_field_service_attachment_visit` FOREIGN KEY (`visit_id`) REFERENCES `field_service_visits` (`visit_id`) ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'field_service_visits'
              AND COLUMN_NAME = 'end_visit_date';";
        var hasEndVisitDate = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!hasEndVisitDate)
        {
            command.CommandText = "ALTER TABLE `field_service_visits` ADD COLUMN `end_visit_date` date NULL AFTER `visit_date`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            UPDATE `field_service_visits`
            SET `end_visit_date` = `visit_date`
            WHERE `end_visit_date` IS NULL;";
        await command.ExecuteNonQueryAsync();
    }
    finally
    {
        if (shouldClose) await connection.CloseAsync();
    }
}

static async Task EnsureMeetingGroupTablesAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;
    if (shouldClose) await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `meeting_groups` (
              `group_id` int NOT NULL AUTO_INCREMENT,
              `group_name` varchar(150) NOT NULL,
              `sort_order` int NOT NULL DEFAULT 0,
              `is_active` tinyint(1) NOT NULL DEFAULT 1,
              `created_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
              `updated_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
              PRIMARY KEY (`group_id`),
              KEY `idx_meeting_groups_active_sort` (`is_active`,`sort_order`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8;

            CREATE TABLE IF NOT EXISTS `meeting_calendars` (
              `calendar_id` int NOT NULL AUTO_INCREMENT,
              `group_id` int NOT NULL,
              `calendar_name` varchar(150) NOT NULL,
              `cover_color` varchar(20) NOT NULL DEFAULT '#14b8a6',
              `sort_order` int NOT NULL DEFAULT 0,
              `is_active` tinyint(1) NOT NULL DEFAULT 1,
              `created_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
              `updated_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
              PRIMARY KEY (`calendar_id`),
              KEY `idx_meeting_calendars_group_sort` (`group_id`,`is_active`,`sort_order`),
              CONSTRAINT `fk_meeting_calendars_group` FOREIGN KEY (`group_id`)
                REFERENCES `meeting_groups` (`group_id`) ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            INSERT INTO `meeting_groups` (`group_name`,`sort_order`,`is_active`)
            SELECT 'General', 1, 1
            FROM DUAL
            WHERE NOT EXISTS (SELECT 1 FROM `meeting_groups`);

            INSERT INTO `meeting_calendars` (`group_id`,`calendar_name`,`cover_color`,`sort_order`,`is_active`)
            SELECT g.`group_id`, 'ปฏิทินประชุมหลัก', '#14b8a6', 1, 1
            FROM `meeting_groups` g
            WHERE NOT EXISTS (SELECT 1 FROM `meeting_calendars`)
            ORDER BY g.`group_id` LIMIT 1;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'meetings' AND COLUMN_NAME = 'calendar_id';";
        var exists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!exists)
        {
            command.CommandText = "ALTER TABLE `meetings` ADD COLUMN `calendar_id` int NULL;";
            await command.ExecuteNonQueryAsync();
        }

        // A normal startup must not take a meetings metadata/write lock when the
        // migration is already complete (another app or SQL client may be using it).
        command.CommandText = @"
            SELECT EXISTS(SELECT 1 FROM `meetings`
              WHERE `calendar_id` IS NULL OR `calendar_id` = 0);";
        var needsBackfill = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (needsBackfill)
        {
            command.CommandText = @"
                UPDATE `meetings`
                SET `calendar_id` = (SELECT `calendar_id` FROM `meeting_calendars` ORDER BY `calendar_id` LIMIT 1)
                WHERE `calendar_id` IS NULL OR `calendar_id` = 0;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'meetings' AND COLUMN_NAME = 'calendar_id';";
        var isNullable = string.Equals(Convert.ToString(await command.ExecuteScalarAsync()), "YES", StringComparison.OrdinalIgnoreCase);
        if (isNullable)
        {
            command.CommandText = "ALTER TABLE `meetings` MODIFY COLUMN `calendar_id` int NOT NULL;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS
            WHERE CONSTRAINT_SCHEMA = DATABASE() AND TABLE_NAME = 'meetings'
              AND CONSTRAINT_NAME = 'fk_meetings_calendar';";
        var hasFk = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!hasFk)
        {
            command.CommandText = @"
                ALTER TABLE `meetings` ADD CONSTRAINT `fk_meetings_calendar`
                FOREIGN KEY (`calendar_id`) REFERENCES `meeting_calendars` (`calendar_id`) ON DELETE RESTRICT;";
            await command.ExecuteNonQueryAsync();
        }
    }
    finally
    {
        if (shouldClose) await connection.CloseAsync();
    }
}

static async Task EnsureLoginUserProfileColumnAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'login_user'
              AND COLUMN_NAME = 'profile_image_path';";

        var exists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (exists > 0) return;

        command.CommandText = "ALTER TABLE login_user ADD COLUMN profile_image_path VARCHAR(500) NULL;";
        await command.ExecuteNonQueryAsync();
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureEmployeeLoginUserLinksAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            UPDATE employee AS employee_row
            INNER JOIN (
                SELECT
                    emp_id,
                    COALESCE(
                        MIN(CASE
                            WHEN profile_image_path IS NOT NULL
                             AND TRIM(profile_image_path) <> ''
                            THEN user_id
                        END),
                        MIN(user_id)
                    ) AS user_id
                FROM login_user
                WHERE emp_id IS NOT NULL
                GROUP BY emp_id
            ) AS matched_user
                ON matched_user.emp_id = employee_row.emp_id
            LEFT JOIN login_user AS linked_user
                ON linked_user.user_id = employee_row.login_user_id
            SET employee_row.login_user_id = matched_user.user_id
            WHERE employee_row.login_user_id IS NULL
               OR linked_user.user_id IS NULL;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            UPDATE login_user AS user_row
            INNER JOIN employee AS employee_row
                ON employee_row.login_user_id = user_row.user_id
            SET user_row.emp_id = employee_row.emp_id
            WHERE user_row.emp_id IS NULL;";
        await command.ExecuteNonQueryAsync();
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureActivityCreatedAtColumnsAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        foreach (var tableName in new[] { "project", "project_phase", "phase_assign" })
        {
            await EnsureCreatedAtColumnAsync(connection, tableName);
            await EnsureEntryIdColumnAsync(connection, tableName);
        }
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureCreatedAtColumnAsync(System.Data.Common.DbConnection connection, string tableName)
{
    using var command = connection.CreateCommand();
    command.CommandText = $@"
        SELECT COUNT(*)
        FROM INFORMATION_SCHEMA.COLUMNS
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = '{tableName}'
          AND COLUMN_NAME = 'created_at';";

    var exists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
    if (exists == 0)
    {
        command.CommandText = $"ALTER TABLE `{tableName}` ADD COLUMN created_at DATETIME NULL DEFAULT CURRENT_TIMESTAMP;";
        await command.ExecuteNonQueryAsync();
    }

}

static async Task EnsureEntryIdColumnAsync(System.Data.Common.DbConnection connection, string tableName)
{
    using var command = connection.CreateCommand();
    command.CommandText = $@"
        SELECT COUNT(*)
        FROM INFORMATION_SCHEMA.COLUMNS
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = '{tableName}'
          AND COLUMN_NAME = 'entry_id';";

    var exists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
    if (exists == 0)
    {
        command.CommandText = $"ALTER TABLE `{tableName}` ADD COLUMN entry_id INT NULL;";
        await command.ExecuteNonQueryAsync();
    }
}

static async Task EnsureProjectPmEmpIdColumnAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'project'
              AND COLUMN_NAME = 'pm_emp_id';";

        var exists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (exists == 0)
        {
            command.CommandText = "ALTER TABLE `project` ADD COLUMN `pm_emp_id` INT NULL AFTER `ba_emp_id`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.STATISTICS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'project'
              AND INDEX_NAME = 'idx_project_pm_emp_id';";

        var indexExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (indexExists == 0)
        {
            command.CommandText = "CREATE INDEX `idx_project_pm_emp_id` ON `project` (`pm_emp_id`);";
            await command.ExecuteNonQueryAsync();
        }
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureProjectTeamMemberTableAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `project_team_member` (
                `project_id` INT NOT NULL,
                `emp_id` INT NOT NULL,
                `member_role` VARCHAR(10) NOT NULL,
                `sort_order` INT NOT NULL DEFAULT 0,
                `created_at` DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
                PRIMARY KEY (`project_id`, `emp_id`, `member_role`),
                INDEX `idx_project_team_role_sort` (`project_id`, `member_role`, `sort_order`),
                INDEX `idx_project_team_employee_role` (`emp_id`, `member_role`),
                CONSTRAINT `fk_project_team_project`
                    FOREIGN KEY (`project_id`) REFERENCES `project` (`project_id`) ON DELETE CASCADE,
                CONSTRAINT `fk_project_team_employee`
                    FOREIGN KEY (`emp_id`) REFERENCES `employee` (`emp_id`) ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            INSERT IGNORE INTO `project_team_member`
                (`project_id`, `emp_id`, `member_role`, `sort_order`, `created_at`)
            SELECT `project_id`, `pm_emp_id`, 'PM', 1, COALESCE(`created_at`, NOW())
            FROM `project`
            WHERE `pm_emp_id` IS NOT NULL;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            INSERT IGNORE INTO `project_team_member`
                (`project_id`, `emp_id`, `member_role`, `sort_order`, `created_at`)
            SELECT `project_id`, `ba_emp_id`, 'BA', 1, COALESCE(`created_at`, NOW())
            FROM `project`
            WHERE `ba_emp_id` IS NOT NULL;";
        await command.ExecuteNonQueryAsync();
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureTestTemplateGroupControlTableAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `test_template_group_controls` (
              `control_id` INT NOT NULL AUTO_INCREMENT,
              `department_id` INT NULL,
              `control_name` VARCHAR(200) NOT NULL,
              `sort_order` INT NOT NULL DEFAULT 0,
              `is_active` TINYINT(1) NOT NULL DEFAULT 1,
              `created_at` DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
              PRIMARY KEY (`control_id`),
              KEY `idx_template_group_controls_active_sort` (`is_active`, `sort_order`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'test_template_group_controls'
              AND COLUMN_NAME = 'department_id';";
        var departmentColumnExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (departmentColumnExists == 0)
        {
            command.CommandText = "ALTER TABLE `test_template_group_controls` ADD COLUMN `department_id` INT NULL AFTER `control_id`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.STATISTICS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'test_template_group_controls'
              AND INDEX_NAME = 'idx_template_group_controls_department_sort';";
        var departmentIndexExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (departmentIndexExists == 0)
        {
            command.CommandText = "CREATE INDEX `idx_template_group_controls_department_sort` ON `test_template_group_controls` (`department_id`, `sort_order`);";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS
            WHERE CONSTRAINT_SCHEMA = DATABASE()
              AND TABLE_NAME = 'test_template_group_controls'
              AND CONSTRAINT_NAME = 'fk_template_group_controls_department';";
        var departmentForeignKeyExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (departmentForeignKeyExists == 0)
        {
            command.CommandText = @"
                ALTER TABLE `test_template_group_controls`
                ADD CONSTRAINT `fk_template_group_controls_department`
                FOREIGN KEY (`department_id`) REFERENCES `project_departments` (`department_id`)
                ON UPDATE CASCADE ON DELETE SET NULL;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'test_template_groups'
              AND COLUMN_NAME = 'control_id';";
        var columnExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (columnExists == 0)
        {
            command.CommandText = "ALTER TABLE `test_template_groups` ADD COLUMN `control_id` INT NULL AFTER `group_id`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.STATISTICS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'test_template_groups'
              AND INDEX_NAME = 'idx_test_template_groups_control_id';";
        var indexExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (indexExists == 0)
        {
            command.CommandText = "CREATE INDEX `idx_test_template_groups_control_id` ON `test_template_groups` (`control_id`);";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS
            WHERE CONSTRAINT_SCHEMA = DATABASE()
              AND TABLE_NAME = 'test_template_groups'
              AND CONSTRAINT_NAME = 'fk_test_template_groups_control';";
        var foreignKeyExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (foreignKeyExists == 0)
        {
            command.CommandText = @"
                ALTER TABLE `test_template_groups`
                ADD CONSTRAINT `fk_test_template_groups_control`
                FOREIGN KEY (`control_id`) REFERENCES `test_template_group_controls` (`control_id`)
                ON UPDATE CASCADE ON DELETE SET NULL;";
            await command.ExecuteNonQueryAsync();
        }

    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureProjectDepartmentTableAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `project_departments` (
              `department_id` INT NOT NULL AUTO_INCREMENT,
              `department_code` VARCHAR(50) NOT NULL,
              `department_name` VARCHAR(150) NOT NULL,
              `sort_order` INT NOT NULL DEFAULT 0,
              `is_active` TINYINT(1) NOT NULL DEFAULT 1,
              PRIMARY KEY (`department_id`),
              UNIQUE KEY `ux_project_departments_code` (`department_code`),
              KEY `idx_project_departments_active_sort` (`is_active`, `sort_order`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            INSERT INTO `project_departments`
                (`department_code`, `department_name`, `sort_order`, `is_active`)
            VALUES
                ('BUSINESS_DEVELOPMENT', 'Business Development', 10, 1),
                ('CUSTOMER_SERVICE', 'Customer Service', 20, 1),
                ('SYSTEM_INSTALLATION', 'System Installation', 30, 1),
                ('CUSTOM', 'Custom', 40, 1)
            ON DUPLICATE KEY UPDATE
                `department_name` = VALUES(`department_name`),
                `sort_order` = VALUES(`sort_order`);";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `project_department_link` (
              `project_id` INT NOT NULL,
              `department_id` INT NOT NULL,
              `sort_order` INT NOT NULL DEFAULT 0,
              `created_at` DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
              PRIMARY KEY (`project_id`, `department_id`),
              KEY `idx_project_department_link_department` (`department_id`, `project_id`),
              CONSTRAINT `fk_project_department_link_project`
                FOREIGN KEY (`project_id`) REFERENCES `project` (`project_id`)
                ON UPDATE CASCADE ON DELETE CASCADE,
              CONSTRAINT `fk_project_department_link_department`
                FOREIGN KEY (`department_id`) REFERENCES `project_departments` (`department_id`)
                ON UPDATE CASCADE ON DELETE RESTRICT
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'project'
              AND COLUMN_NAME = 'department_id';";
        var columnExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (columnExists == 0)
        {
            command.CommandText = "ALTER TABLE `project` ADD COLUMN `department_id` INT NULL AFTER `coop_id`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.STATISTICS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'project'
              AND INDEX_NAME = 'idx_project_department_id';";
        var indexExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (indexExists == 0)
        {
            command.CommandText = "CREATE INDEX `idx_project_department_id` ON `project` (`department_id`);";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS
            WHERE CONSTRAINT_SCHEMA = DATABASE()
              AND TABLE_NAME = 'project'
              AND CONSTRAINT_NAME = 'fk_project_department';";
        var foreignKeyExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (foreignKeyExists == 0)
        {
            command.CommandText = @"
                ALTER TABLE `project`
                ADD CONSTRAINT `fk_project_department`
                FOREIGN KEY (`department_id`) REFERENCES `project_departments` (`department_id`)
                ON UPDATE CASCADE ON DELETE RESTRICT;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            INSERT IGNORE INTO `project_department_link`
                (`project_id`, `department_id`, `sort_order`, `created_at`)
            SELECT `project_id`, `department_id`, 1, COALESCE(`created_at`, NOW())
            FROM `project`
            WHERE `department_id` IS NOT NULL;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'employee'
              AND COLUMN_NAME = 'department_id';";
        var employeeDepartmentColumnExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (employeeDepartmentColumnExists == 0)
        {
            command.CommandText = "ALTER TABLE `employee` ADD COLUMN `department_id` INT NULL AFTER `emp_name`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.STATISTICS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'employee'
              AND INDEX_NAME = 'idx_employee_department_id';";
        var employeeDepartmentIndexExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (employeeDepartmentIndexExists == 0)
        {
            command.CommandText = "CREATE INDEX `idx_employee_department_id` ON `employee` (`department_id`);";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS
            WHERE CONSTRAINT_SCHEMA = DATABASE()
              AND TABLE_NAME = 'employee'
              AND CONSTRAINT_NAME = 'fk_employee_department';";
        var employeeDepartmentForeignKeyExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (employeeDepartmentForeignKeyExists == 0)
        {
            command.CommandText = @"
                ALTER TABLE `employee`
                ADD CONSTRAINT `fk_employee_department`
                FOREIGN KEY (`department_id`) REFERENCES `project_departments` (`department_id`)
                ON UPDATE CASCADE ON DELETE SET NULL;";
            await command.ExecuteNonQueryAsync();
        }
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureEmployeePositionTableAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var logger = scope.ServiceProvider
        .GetRequiredService<ILoggerFactory>()
        .CreateLogger("EmployeePositionMigration");
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `employee_positions` (
              `position_id` INT NOT NULL AUTO_INCREMENT,
              `position_name` VARCHAR(150) NOT NULL,
              `sort_order` INT NOT NULL DEFAULT 0,
              `is_active` TINYINT(1) NOT NULL DEFAULT 1,
              PRIMARY KEY (`position_id`),
              UNIQUE KEY `ux_employee_positions_name` (`position_name`),
              KEY `idx_employee_positions_active_sort` (`is_active`, `sort_order`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'employee'
              AND COLUMN_NAME = 'position';";
        var legacyColumnExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (legacyColumnExists)
        {
            command.CommandText = @"
                INSERT IGNORE INTO `employee_positions`
                    (`position_name`, `sort_order`, `is_active`)
                SELECT DISTINCT TRIM(`position`), 100, 1
                FROM `employee`
                WHERE `position` IS NOT NULL
                  AND TRIM(`position`) <> '';";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'employee'
              AND COLUMN_NAME = 'position_id';";
        var columnExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (columnExists == 0)
        {
            command.CommandText = "ALTER TABLE `employee` ADD COLUMN `position_id` INT NULL AFTER `emp_name`;";
            await command.ExecuteNonQueryAsync();
        }

        if (legacyColumnExists)
        {
            command.CommandText = @"
                UPDATE `employee` AS employee_row
                INNER JOIN `employee_positions` AS position_row
                    ON position_row.`position_name` = TRIM(employee_row.`position`)
                SET employee_row.`position_id` = position_row.`position_id`
                WHERE employee_row.`position_id` IS NULL
                  AND employee_row.`position` IS NOT NULL
                  AND TRIM(employee_row.`position`) <> '';";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.STATISTICS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'employee'
              AND INDEX_NAME = 'idx_employee_position_id';";
        var indexExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (indexExists == 0)
        {
            try
            {
                command.CommandText = "CREATE INDEX `idx_employee_position_id` ON `employee` (`position_id`);";
                await command.ExecuteNonQueryAsync();
            }
            catch (Exception ex)
            {
                // Index ช่วยเรื่องประสิทธิภาพ แต่ไม่ควรทำให้เว็บไซต์เปิดไม่ได้
                // ในกรณี IIS หลาย process เริ่มพร้อมกัน หรือฐานข้อมูลมี index ชื่ออื่นอยู่แล้ว
                logger.LogWarning(ex, "Unable to create employee position index; startup will continue.");
            }
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS
            WHERE CONSTRAINT_SCHEMA = DATABASE()
              AND TABLE_NAME = 'employee'
              AND CONSTRAINT_NAME = 'fk_employee_position';";
        var foreignKeyExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (foreignKeyExists == 0)
        {
            try
            {
                command.CommandText = @"
                    ALTER TABLE `employee`
                    ADD CONSTRAINT `fk_employee_position`
                    FOREIGN KEY (`position_id`) REFERENCES `employee_positions` (`position_id`)
                    ON UPDATE CASCADE ON DELETE SET NULL;";
                await command.ExecuteNonQueryAsync();
            }
            catch (Exception ex)
            {
                // FK เป็นตัวป้องกันข้อมูลระดับฐานข้อมูล แต่ตัวแอปยังทำงานได้โดยไม่มี FK
                // จึงไม่ควรทำให้ IIS เกิด 500.30 จาก schema/engine เก่าที่ไม่รองรับ constraint
                logger.LogWarning(ex, "Unable to create employee position foreign key; startup will continue.");
            }
        }

        if (legacyColumnExists)
        {
            command.CommandText = @"
                SELECT COUNT(*)
                FROM `employee`
                WHERE `position` IS NOT NULL
                  AND TRIM(`position`) <> ''
                  AND `position_id` IS NULL;";
            var unmigratedCount = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);

            if (unmigratedCount == 0)
            {
                try
                {
                    command.CommandText = "ALTER TABLE `employee` DROP COLUMN `position`;";
                    await command.ExecuteNonQueryAsync();
                }
                catch (Exception ex)
                {
                    // คอลัมน์เดิมไม่ถูก map ในโมเดลแล้ว การเก็บไว้ชั่วคราวไม่กระทบการทำงาน
                    // และปลอดภัยกว่าการทำให้ทั้งเว็บเริ่มระบบไม่ได้เพราะ DROP COLUMN ไม่สำเร็จ
                    logger.LogWarning(ex, "Unable to drop legacy employee.position column; startup will continue.");
                }
            }
            else
            {
                logger.LogWarning(
                    "Legacy employee.position was not dropped because {Count} row(s) were not migrated.",
                    unmigratedCount);
            }
        }
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureStatusApprovalRequestTableAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `status_approval_requests` (
                `request_id` INT NOT NULL AUTO_INCREMENT,
                `target_type` VARCHAR(30) NOT NULL,
                `target_id` INT NOT NULL,
                `project_id` INT NULL,
                `project_name` VARCHAR(255) NULL,
                `target_title` VARCHAR(500) NULL,
                `current_status` VARCHAR(100) NULL,
                `requested_status` VARCHAR(100) NOT NULL,
                `request_status` VARCHAR(20) NOT NULL DEFAULT 'PENDING',
                `request_note` VARCHAR(1000) NULL,
                `requested_by_user_id` INT NULL,
                `requested_by_emp_id` INT NULL,
                `requested_at` DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
                `reviewed_by_user_id` INT NULL,
                `reviewed_by_emp_id` INT NULL,
                `reviewed_at` DATETIME NULL,
                `review_note` VARCHAR(1000) NULL,
                `updated_at` DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
                PRIMARY KEY (`request_id`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            ALTER TABLE `status_approval_requests`
              MODIFY COLUMN `current_status` VARCHAR(100) NULL,
              MODIFY COLUMN `requested_status` VARCHAR(100) NOT NULL;";
        await command.ExecuteNonQueryAsync();

        await EnsureStatusApprovalIndexAsync(
            connection,
            "idx_status_approval_target_status",
            "CREATE INDEX `idx_status_approval_target_status` ON `status_approval_requests` (`target_type`, `target_id`, `request_status`);");

        await EnsureStatusApprovalIndexAsync(
            connection,
            "idx_status_approval_project_status",
            "CREATE INDEX `idx_status_approval_project_status` ON `status_approval_requests` (`project_id`, `request_status`);");

        await EnsureStatusApprovalIndexAsync(
            connection,
            "idx_status_approval_requested_at",
            "CREATE INDEX `idx_status_approval_requested_at` ON `status_approval_requests` (`requested_at`);");
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureStatusApprovalIndexAsync(
    System.Data.Common.DbConnection connection,
    string indexName,
    string createSql)
{
    using var command = connection.CreateCommand();
    command.CommandText = $@"
        SELECT COUNT(*)
        FROM INFORMATION_SCHEMA.STATISTICS
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = 'status_approval_requests'
          AND INDEX_NAME = '{indexName}';";

    var exists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
    if (exists > 0) return;

    command.CommandText = createSql;
    await command.ExecuteNonQueryAsync();
}

static async Task EnsureMeetingStatusColumnAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'meetings'
              AND COLUMN_NAME = 'status';";

        var exists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (exists == 0)
        {
            command.CommandText = "ALTER TABLE `meetings` ADD COLUMN `status` varchar(20) NOT NULL DEFAULT 'ACTIVE';";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            UPDATE `meetings`
            SET `status` = 'ACTIVE'
            WHERE `status` IS NULL OR `status` = '';";
        await command.ExecuteNonQueryAsync();
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureUserNotificationTableAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `user_notifications` (
              `notification_id` int(11) NOT NULL AUTO_INCREMENT,
              `recipient_user_id` int(11) DEFAULT NULL,
              `recipient_emp_id` int(11) DEFAULT NULL,
              `source_type` varchar(50) NOT NULL,
              `source_id` int(11) NOT NULL,
              `title` varchar(255) NOT NULL,
              `message` text DEFAULT NULL,
              `target_url` varchar(500) DEFAULT NULL,
              `severity` varchar(20) NOT NULL DEFAULT 'WARNING',
              `is_read` tinyint(1) NOT NULL DEFAULT 0,
              `read_at` datetime DEFAULT NULL,
              `is_resolved` tinyint(1) NOT NULL DEFAULT 0,
              `resolved_at` datetime DEFAULT NULL,
              `created_at` datetime NOT NULL DEFAULT current_timestamp(),
              `updated_at` datetime NOT NULL DEFAULT current_timestamp() ON UPDATE current_timestamp(),
              PRIMARY KEY (`notification_id`),
              UNIQUE KEY `uq_user_notifications_source_emp` (`source_type`,`source_id`,`recipient_emp_id`),
              KEY `idx_user_notifications_recipient` (`recipient_user_id`,`is_read`,`is_resolved`,`created_at`),
              KEY `idx_user_notifications_emp` (`recipient_emp_id`),
              KEY `idx_user_notifications_source` (`source_type`,`source_id`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8 COLLATE=utf8_general_ci;";

        await command.ExecuteNonQueryAsync();
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureNotificationSendLogTableAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `notification_send_logs` (
              `log_id` bigint(20) NOT NULL AUTO_INCREMENT,
              `channel` varchar(20) NOT NULL,
              `recipient_emp_id` int(11) DEFAULT NULL,
              `recipient_address` varchar(255) DEFAULT NULL,
              `title` varchar(255) NOT NULL,
              `message` text DEFAULT NULL,
              `target_url` varchar(500) DEFAULT NULL,
              `sent_at` datetime NOT NULL DEFAULT current_timestamp(),
              PRIMARY KEY (`log_id`),
              KEY `idx_notification_send_logs_channel_sent` (`channel`,`sent_at`),
              KEY `idx_notification_send_logs_emp` (`recipient_emp_id`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8 COLLATE=utf8_general_ci;";

        await command.ExecuteNonQueryAsync();
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureProjectFollowupCreatedByColumnAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'project_followups';";

        var tableExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!tableExists) return;

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'project_followups'
              AND COLUMN_NAME = 'created_by_emp_id';";

        var hasCreatedBy = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!hasCreatedBy)
        {
            command.CommandText = @"
                ALTER TABLE `project_followups`
                  ADD COLUMN `created_by_emp_id` int(11) NULL AFTER `owner_emp_id`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            UPDATE `project_followups`
            SET `status` = 'OPEN'
            WHERE `status` = 'IN_PROGRESS';";
        await command.ExecuteNonQueryAsync();
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureProjectDocumentsTableAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `project_documents` (
              `document_id` int(11) NOT NULL AUTO_INCREMENT,
              `project_id` int(11) NOT NULL,
              `document_type` varchar(20) NOT NULL DEFAULT 'OTHER',
              `file_name` varchar(255) NULL,
              `description` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL,
              `file_path` varchar(500) NOT NULL,
              `uploaded_by` varchar(100) NULL,
              `uploaded_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
              PRIMARY KEY (`document_id`),
              KEY `idx_project_documents_project` (`project_id`),
              KEY `idx_project_documents_project_type` (`project_id`, `document_type`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";
        await command.ExecuteNonQueryAsync();

        async Task<bool> ColumnExistsAsync(string columnName)
        {
            command.CommandText = $@"
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = 'project_documents'
                  AND COLUMN_NAME = '{columnName}';";

            return Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        }

        async Task EnsureColumnAsync(string columnName, string addColumnSql)
        {
            if (await ColumnExistsAsync(columnName)) return;

            command.CommandText = addColumnSql;
            await command.ExecuteNonQueryAsync();
        }

        async Task EnsureIndexAsync(string indexName, string createIndexSql)
        {
            command.CommandText = $@"
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.STATISTICS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = 'project_documents'
                  AND INDEX_NAME = '{indexName}';";

            var exists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
            if (exists) return;

            command.CommandText = createIndexSql;
            await command.ExecuteNonQueryAsync();
        }

        await EnsureColumnAsync(
            "project_id",
            "ALTER TABLE `project_documents` ADD COLUMN `project_id` int(11) NOT NULL DEFAULT 0 AFTER `document_id`;");

        await EnsureColumnAsync(
            "document_type",
            "ALTER TABLE `project_documents` ADD COLUMN `document_type` varchar(20) NOT NULL DEFAULT 'OTHER' AFTER `project_id`;");

        await EnsureColumnAsync(
            "file_name",
            "ALTER TABLE `project_documents` ADD COLUMN `file_name` varchar(255) NULL AFTER `document_type`;");

        await EnsureColumnAsync(
            "description",
            "ALTER TABLE `project_documents` ADD COLUMN `description` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL AFTER `file_name`;");

        await EnsureColumnAsync(
            "file_path",
            "ALTER TABLE `project_documents` ADD COLUMN `file_path` varchar(500) NOT NULL DEFAULT '' AFTER `file_name`;");

        await EnsureColumnAsync(
            "uploaded_by",
            "ALTER TABLE `project_documents` ADD COLUMN `uploaded_by` varchar(100) NULL AFTER `file_path`;");

        await EnsureColumnAsync(
            "uploaded_at",
            "ALTER TABLE `project_documents` ADD COLUMN `uploaded_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP AFTER `uploaded_by`;");

        command.CommandText = @"
            UPDATE `project_documents`
            SET `document_type` = 'OTHER'
            WHERE `document_type` IS NULL OR TRIM(`document_type`) = '';";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            UPDATE `project_documents`
            SET `file_path` = ''
            WHERE `file_path` IS NULL;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            UPDATE `project_documents`
            SET `uploaded_at` = CURRENT_TIMESTAMP
            WHERE `uploaded_at` IS NULL;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            ALTER TABLE `project_documents`
              MODIFY COLUMN `document_type` varchar(20) NOT NULL DEFAULT 'OTHER',
              MODIFY COLUMN `file_name` varchar(255) NULL,
              MODIFY COLUMN `file_path` varchar(500) NOT NULL,
              MODIFY COLUMN `uploaded_by` varchar(100) NULL,
              MODIFY COLUMN `uploaded_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP;";
        await command.ExecuteNonQueryAsync();

        await EnsureIndexAsync(
            "idx_project_documents_project",
            "CREATE INDEX `idx_project_documents_project` ON `project_documents` (`project_id`);");

        await EnsureIndexAsync(
            "idx_project_documents_project_type",
            "CREATE INDEX `idx_project_documents_project_type` ON `project_documents` (`project_id`, `document_type`);");
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureProjectDocumentTypeTableAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `project_document_types` (
              `document_type_id` INT NOT NULL AUTO_INCREMENT,
              `document_type_code` VARCHAR(20) NOT NULL,
              `document_type_name` VARCHAR(100) NOT NULL,
              `sort_order` INT NOT NULL DEFAULT 0,
              `is_active` TINYINT(1) NOT NULL DEFAULT 1,
              `created_at` DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
              `updated_at` DATETIME NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
              PRIMARY KEY (`document_type_id`),
              UNIQUE KEY `uq_project_document_types_code` (`document_type_code`),
              KEY `idx_project_document_types_active_sort` (`is_active`, `sort_order`, `document_type_name`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";
        await command.ExecuteNonQueryAsync();

        // Seed only missing defaults. Existing names, order, and active status remain untouched.
        command.CommandText = @"
            INSERT IGNORE INTO `project_document_types`
                (`document_type_code`, `document_type_name`, `sort_order`, `is_active`)
            VALUES
                ('BRD', 'BRD', 10, 1),
                ('TOR', 'TOR', 20, 1),
                ('DESIGN', 'Design', 30, 1),
                ('BOOKIN', 'BOOKIN', 40, 1),
                ('BOOKOUT', 'BOOKOUT', 50, 1),
                ('OTHER', 'Other', 999, 1);";
        await command.ExecuteNonQueryAsync();

        // Preserve any legacy document types that were already stored before this master table existed.
        command.CommandText = @"
            INSERT IGNORE INTO `project_document_types`
                (`document_type_code`, `document_type_name`, `sort_order`, `is_active`)
            SELECT DISTINCT
                UPPER(TRIM(`document_type`)),
                TRIM(`document_type`),
                1000,
                1
            FROM `project_documents`
            WHERE `document_type` IS NOT NULL
              AND TRIM(`document_type`) <> '';";
        await command.ExecuteNonQueryAsync();
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureEmployeeDocumentsTableAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `employee_documents` (
              `employee_document_id` int(11) NOT NULL AUTO_INCREMENT,
              `emp_id` int(11) NOT NULL,
              `document_type` varchar(20) NOT NULL DEFAULT 'OTHER',
              `file_name` varchar(255) NULL,
              `description` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL,
              `file_path` varchar(500) NOT NULL,
              `uploaded_by` varchar(100) NULL,
              `uploaded_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
              PRIMARY KEY (`employee_document_id`),
              KEY `idx_employee_documents_employee` (`emp_id`),
              KEY `idx_employee_documents_employee_type` (`emp_id`, `document_type`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";
        await command.ExecuteNonQueryAsync();

        async Task<bool> ColumnExistsAsync(string columnName)
        {
            command.CommandText = $@"
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = 'employee_documents'
                  AND COLUMN_NAME = '{columnName}';";

            return Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        }

        async Task EnsureColumnAsync(string columnName, string addColumnSql)
        {
            if (await ColumnExistsAsync(columnName)) return;

            command.CommandText = addColumnSql;
            await command.ExecuteNonQueryAsync();
        }

        async Task EnsureIndexAsync(string indexName, string createIndexSql)
        {
            command.CommandText = $@"
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.STATISTICS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = 'employee_documents'
                  AND INDEX_NAME = '{indexName}';";

            if (Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0) return;

            command.CommandText = createIndexSql;
            await command.ExecuteNonQueryAsync();
        }

        await EnsureColumnAsync(
            "emp_id",
            "ALTER TABLE `employee_documents` ADD COLUMN `emp_id` int(11) NOT NULL DEFAULT 0 AFTER `employee_document_id`;");
        await EnsureColumnAsync(
            "document_type",
            "ALTER TABLE `employee_documents` ADD COLUMN `document_type` varchar(20) NOT NULL DEFAULT 'OTHER' AFTER `emp_id`;");
        await EnsureColumnAsync(
            "file_name",
            "ALTER TABLE `employee_documents` ADD COLUMN `file_name` varchar(255) NULL AFTER `document_type`;");
        await EnsureColumnAsync(
            "file_path",
            "ALTER TABLE `employee_documents` ADD COLUMN `file_path` varchar(500) NOT NULL DEFAULT '' AFTER `file_name`;");
        await EnsureColumnAsync(
            "uploaded_by",
            "ALTER TABLE `employee_documents` ADD COLUMN `uploaded_by` varchar(100) NULL AFTER `file_path`;");
        await EnsureColumnAsync(
            "description",
            "ALTER TABLE `employee_documents` ADD COLUMN `description` text CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL AFTER `file_name`;");
        await EnsureColumnAsync(
            "uploaded_at",
            "ALTER TABLE `employee_documents` ADD COLUMN `uploaded_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP AFTER `uploaded_by`;");

        command.CommandText = @"
            UPDATE `employee_documents`
            SET `document_type` = 'OTHER'
            WHERE `document_type` IS NULL OR TRIM(`document_type`) = '';";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            UPDATE `employee_documents`
            SET `file_path` = ''
            WHERE `file_path` IS NULL;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            UPDATE `employee_documents`
            SET `uploaded_at` = CURRENT_TIMESTAMP
            WHERE `uploaded_at` IS NULL;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            ALTER TABLE `employee_documents`
              MODIFY COLUMN `document_type` varchar(20) NOT NULL DEFAULT 'OTHER',
              MODIFY COLUMN `file_name` varchar(255) NULL,
              MODIFY COLUMN `file_path` varchar(500) NOT NULL,
              MODIFY COLUMN `uploaded_by` varchar(100) NULL,
              MODIFY COLUMN `uploaded_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP;";
        await command.ExecuteNonQueryAsync();

        await EnsureIndexAsync(
            "idx_employee_documents_employee",
            "CREATE INDEX `idx_employee_documents_employee` ON `employee_documents` (`emp_id`);");
        await EnsureIndexAsync(
            "idx_employee_documents_employee_type",
            "CREATE INDEX `idx_employee_documents_employee_type` ON `employee_documents` (`emp_id`, `document_type`);");
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureEmployeeNotesTableAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `employee_notes` (
              `employee_note_id` int(11) NOT NULL AUTO_INCREMENT,
              `emp_id` int(11) NOT NULL,
              `is_pinned` tinyint(1) NOT NULL DEFAULT 0,
              `is_rich_text` tinyint(1) NOT NULL DEFAULT 0,
              `group_name` varchar(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL,
              `title` varchar(255) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL DEFAULT 'บันทึกใหม่',
              `content` longtext CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL,
              `created_by` varchar(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL,
              `updated_by` varchar(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL,
              `created_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
              `updated_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
              PRIMARY KEY (`employee_note_id`),
              KEY `idx_employee_notes_employee_updated` (`emp_id`, `updated_at`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'employee_notes'
              AND COLUMN_NAME = 'is_pinned';";
        if (Convert.ToInt32(await command.ExecuteScalarAsync()) == 0)
        {
            command.CommandText = "ALTER TABLE `employee_notes` ADD COLUMN `is_pinned` tinyint(1) NOT NULL DEFAULT 0 AFTER `emp_id`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'employee_notes'
              AND COLUMN_NAME = 'is_rich_text';";
        if (Convert.ToInt32(await command.ExecuteScalarAsync()) == 0)
        {
            command.CommandText = "ALTER TABLE `employee_notes` ADD COLUMN `is_rich_text` tinyint(1) NOT NULL DEFAULT 0 AFTER `is_pinned`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'employee_notes'
              AND COLUMN_NAME = 'group_name';";
        if (Convert.ToInt32(await command.ExecuteScalarAsync()) == 0)
        {
            command.CommandText = "ALTER TABLE `employee_notes` ADD COLUMN `group_name` varchar(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL;";
            await command.ExecuteNonQueryAsync();
        }

        // แปลงเฉพาะตารางเดิมที่ยังไม่รองรับ Emoji เพื่อไม่ ALTER ทุกครั้งที่เริ่มระบบ
        command.CommandText = @"
            SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'employee_notes'
              AND COLUMN_NAME IN ('title', 'content', 'created_by', 'updated_by')
              AND CHARACTER_SET_NAME <> 'utf8mb4';";
        var columnsToConvert = Convert.ToInt32(await command.ExecuteScalarAsync());
        if (columnsToConvert > 0)
        {
            command.CommandText = @"
            ALTER TABLE `employee_notes`
              DEFAULT CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci,
              MODIFY COLUMN `title` varchar(255) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL DEFAULT 'บันทึกใหม่',
              MODIFY COLUMN `content` longtext CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NOT NULL,
              MODIFY COLUMN `created_by` varchar(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL,
              MODIFY COLUMN `updated_by` varchar(100) CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci NULL;";
            await command.ExecuteNonQueryAsync();
        }
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureEmployeeDocumentTypeTableAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'employee_document_types';";
        var tableAlreadyExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `employee_document_types` (
              `document_type_id` int(11) NOT NULL AUTO_INCREMENT,
              `document_type_code` varchar(20) NOT NULL,
              `document_type_name` varchar(100) NOT NULL,
              `sort_order` int(11) NOT NULL DEFAULT 0,
              `is_active` tinyint(1) NOT NULL DEFAULT 1,
              `created_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
              `updated_at` datetime NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
              PRIMARY KEY (`document_type_id`),
              UNIQUE KEY `uq_employee_document_types_code` (`document_type_code`),
              KEY `idx_employee_document_types_active_sort` (`is_active`, `sort_order`, `document_type_name`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";
        await command.ExecuteNonQueryAsync();

        // Seed only when the table is first created. Subsequent starts must preserve
        // additions, edits, deactivations, and deletions made through System Configs.
        if (!tableAlreadyExists)
        {
            command.CommandText = @"
                INSERT IGNORE INTO `employee_document_types`
                    (`document_type_code`, `document_type_name`, `sort_order`, `is_active`)
                VALUES
                    ('ID_CARD', 'บัตรประชาชน', 10, 1),
                    ('EMPLOYMENT', 'สัญญาจ้าง / เอกสารการจ้าง', 20, 1),
                    ('CERTIFICATE', 'วุฒิการศึกษา / ใบรับรอง', 30, 1),
                    ('BANK', 'เอกสารบัญชีธนาคาร', 40, 1),
                    ('OTHER', 'อื่น ๆ', 999, 1);";
            await command.ExecuteNonQueryAsync();

            command.CommandText = @"
                INSERT IGNORE INTO `employee_document_types`
                    (`document_type_code`, `document_type_name`, `sort_order`, `is_active`)
                SELECT DISTINCT
                    UPPER(TRIM(`document_type`)),
                    TRIM(`document_type`),
                    1000,
                    1
                FROM `employee_documents`
                WHERE `document_type` IS NOT NULL
                  AND TRIM(`document_type`) <> '';";
            await command.ExecuteNonQueryAsync();
        }
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureTelegramRecipientTableAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `telegram_recipients` (
              `telegram_recipient_id` int(11) NOT NULL AUTO_INCREMENT,
              `user_id` int(11) DEFAULT NULL,
              `emp_id` int(11) DEFAULT NULL,
              `recipient_type` varchar(20) NOT NULL DEFAULT 'USER',
              `telegram_user_id` varchar(100) DEFAULT NULL,
              `telegram_chat_id` varchar(100) DEFAULT NULL,
              `telegram_display_name` varchar(255) DEFAULT NULL,
              `is_active` tinyint(1) NOT NULL DEFAULT 1,
              `last_started_at` datetime DEFAULT NULL,
              `last_webhook_at` datetime DEFAULT NULL,
              `created_at` datetime NOT NULL DEFAULT current_timestamp(),
              `updated_at` datetime NOT NULL DEFAULT current_timestamp() ON UPDATE current_timestamp(),
              PRIMARY KEY (`telegram_recipient_id`),
              UNIQUE KEY `uq_telegram_recipients_user_id` (`telegram_user_id`),
              UNIQUE KEY `uq_telegram_recipients_chat_id` (`telegram_chat_id`),
              KEY `idx_telegram_recipients_user` (`user_id`,`is_active`),
              KEY `idx_telegram_recipients_emp` (`emp_id`,`is_active`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8 COLLATE=utf8_general_ci;";

        await command.ExecuteNonQueryAsync();
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureSystemConfigTableAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `system_config` (
              `config_key` varchar(100) NOT NULL,
              `config_value` varchar(500) DEFAULT NULL,
              `description` varchar(500) DEFAULT NULL,
              `updated_at` datetime DEFAULT NULL,
              PRIMARY KEY (`config_key`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8 COLLATE=utf8_general_ci;";

        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            INSERT INTO `system_config` (`config_key`, `config_value`, `description`, `updated_at`)
            VALUES
              ('EMAIL_NOTIFICATION_ENABLED', 'true', 'เปิดการส่งอีเมลของระบบ รวมถึงอีเมลยืนยันบัญชี', NOW()),
              ('WEB_NOTIFICATION_ENABLED', 'true', 'เปิดการแจ้งเตือนบนเว็บและเข้าคิว Push สำหรับรายการใหม่', NOW()),
              ('WEBSITE_MONITOR_ENABLED', 'true', 'เปิดการตรวจเว็บไซต์อัตโนมัติใน Website Monitor', NOW()),
              ('MEETING_NOTIFICATION_RUN_AT', '06:00', 'Meeting Auto - เวลาส่งแจ้งเตือนประชุมอัตโนมัติ เวลาไทย', NOW()),
              ('MEETING_NOTIFICATION_LEAD_DAYS', '3', 'Meeting Auto - จำนวนวันแจ้งเตือนประชุมล่วงหน้า', NOW()),
              ('ATTENDANCE_WORK_START_TIME', '09:00', 'Attendance - เวลาเริ่มงานปกติ', NOW()),
              ('ATTENDANCE_LATE_GRACE_MINUTES', '0', 'Attendance - นาทีผ่อนผันก่อนนับว่ามาสาย (0 = ไม่เกินเวลาเริ่มงาน)', NOW()),
              ('ATTENDANCE_TARGET_PERCENT', '95', 'Attendance - เป้าหมายอัตราเข้างานรายเดือน (เปอร์เซ็นต์)', NOW()),
              ('ATTENDANCE_MAX_CHECKOUT_DISTANCE_KM', '5', 'Attendance - ระยะห่างสูงสุดระหว่างจุดเช็คเข้าและเช็คออก (กิโลเมตร)', NOW()),
              ('ATTENDANCE_MAX_GPS_ACCURACY_M', '200', 'Attendance - ค่าความคลาดเคลื่อน GPS สูงสุดที่ยอมรับ (เมตร)', NOW()),
              ('ATTENDANCE_MAX_REPORT_DAYS', '366', 'Attendance - จำนวนวันสูงสุดต่อการเปิดรายงานหนึ่งครั้ง', NOW()),
              ('OVERDUE_NOTIFICATION_RISK_DAYS', '7', 'Overdue Auto - จำนวนวันล่วงหน้าที่ถือว่าเสี่ยงล่าช้า', NOW()),
              ('OVERDUE_NOTIFICATION_RUN_AT', '07:00', 'Overdue Auto - เวลาส่งแจ้งเตือนงานล่าช้า/เสี่ยงล่าช้า เวลาไทย', NOW())
            ON DUPLICATE KEY UPDATE `config_key` = VALUES(`config_key`);";

        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            INSERT INTO `system_config` (`config_key`, `config_value`, `description`, `updated_at`)
            SELECT interval_keys.new_key,
                   CASE WHEN TRIM(legacy.config_value) REGEXP '^[+]?0*[0-9]{1,4}$'
                         AND CAST(TRIM(legacy.config_value) AS UNSIGNED) BETWEEN 1 AND 1440
                        THEN CAST(TRIM(legacy.config_value) AS UNSIGNED) * 60
                        ELSE interval_keys.default_seconds END,
                   interval_keys.description, NOW()
            FROM (
                SELECT 'WEBSITE_MONITOR_FULL_ROUND_MINUTES' AS old_key,
                       'WEBSITE_MONITOR_FULL_ROUND_SECONDS' AS new_key,
                       300 AS default_seconds, 'ระยะพักหลังตรวจครบทุก URL ใน Host (วินาที)' AS description
                UNION ALL
                SELECT 'WEBSITE_MONITOR_RETRY_MINUTES', 'WEBSITE_MONITOR_RETRY_SECONDS',
                       60, 'ระยะห่างระหว่างการตรวจซ้ำ URL ที่มีปัญหา (วินาที)'
            ) interval_keys
            LEFT JOIN `system_config` legacy ON legacy.config_key = interval_keys.old_key
            ON DUPLICATE KEY UPDATE `config_key` = VALUES(`config_key`);";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            UPDATE `system_config`
            SET `config_value` = '0',
                `description` = 'Attendance - นาทีผ่อนผันก่อนนับว่ามาสาย (0 = ไม่เกินเวลาเริ่มงาน)',
                `updated_at` = NOW()
            WHERE `config_key` = 'ATTENDANCE_LATE_GRACE_MINUTES'
              AND `config_value` = '15'
              AND `description` = 'Attendance - จำนวนนาทีผ่อนผันก่อนนับว่ามาสาย';";

        await command.ExecuteNonQueryAsync();
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureSystemUpdateAnnouncementSchemaAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        async Task<bool> ColumnExistsAsync(string tableName, string columnName)
        {
            using var check = connection.CreateCommand();
            check.CommandText = @"
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = @tableName
                  AND COLUMN_NAME = @columnName;";
            var tableParameter = check.CreateParameter();
            tableParameter.ParameterName = "@tableName";
            tableParameter.Value = tableName;
            check.Parameters.Add(tableParameter);
            var columnParameter = check.CreateParameter();
            columnParameter.ParameterName = "@columnName";
            columnParameter.Value = columnName;
            check.Parameters.Add(columnParameter);
            return Convert.ToInt32(await check.ExecuteScalarAsync()) > 0;
        }

        async Task<bool> TableUsesUtf8Mb4Async(string tableName)
        {
            using var check = connection.CreateCommand();
            check.CommandText = @"
                SELECT COALESCE(TABLE_COLLATION, '')
                FROM INFORMATION_SCHEMA.TABLES
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = @tableName
                LIMIT 1;";
            var tableParameter = check.CreateParameter();
            tableParameter.ParameterName = "@tableName";
            tableParameter.Value = tableName;
            check.Parameters.Add(tableParameter);
            var collation = Convert.ToString(await check.ExecuteScalarAsync());
            return collation?.StartsWith("utf8mb4", StringComparison.OrdinalIgnoreCase) == true;
        }

        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `system_update_announcements` (
              `update_id` int NOT NULL AUTO_INCREMENT,
              `version` varchar(50) DEFAULT NULL,
              `title` varchar(255) NOT NULL,
              `summary` varchar(500) DEFAULT NULL,
              `details` text DEFAULT NULL,
              `published_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
              `start_date` date NOT NULL,
              `end_date` date DEFAULT NULL,
              `max_displays_per_day` int NOT NULL DEFAULT 1,
              `is_active` tinyint(1) NOT NULL DEFAULT 1,
              PRIMARY KEY (`update_id`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;";
        await command.ExecuteNonQueryAsync();

        // MySQL's legacy `utf8` charset stores only 3-byte characters and rejects
        // emoji. Upgrade existing installations as well as using utf8mb4 for new ones.
        if (!await TableUsesUtf8Mb4Async("system_update_announcements"))
        {
            command.CommandText = @"
                ALTER TABLE `system_update_announcements`
                CONVERT TO CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;";
            await command.ExecuteNonQueryAsync();
        }

        if (!await ColumnExistsAsync("system_update_announcements", "image_path"))
        {
            command.CommandText = "ALTER TABLE `system_update_announcements` ADD COLUMN `image_path` varchar(255) NULL;";
            await command.ExecuteNonQueryAsync();
        }

        if (!await ColumnExistsAsync("system_update_announcements", "start_date"))
        {
            command.CommandText = "ALTER TABLE `system_update_announcements` ADD COLUMN `start_date` date NULL AFTER `published_at`;";
            await command.ExecuteNonQueryAsync();
            command.CommandText = "UPDATE `system_update_announcements` SET `start_date` = DATE(`published_at`) WHERE `start_date` IS NULL;";
            await command.ExecuteNonQueryAsync();
            command.CommandText = "ALTER TABLE `system_update_announcements` MODIFY COLUMN `start_date` date NOT NULL;";
            await command.ExecuteNonQueryAsync();
        }

        if (!await ColumnExistsAsync("system_update_announcements", "end_date"))
        {
            command.CommandText = "ALTER TABLE `system_update_announcements` ADD COLUMN `end_date` date NULL AFTER `start_date`;";
            await command.ExecuteNonQueryAsync();
        }

        if (!await ColumnExistsAsync("system_update_announcements", "max_displays_per_day"))
        {
            command.CommandText = "ALTER TABLE `system_update_announcements` ADD COLUMN `max_displays_per_day` int NOT NULL DEFAULT 1 AFTER `end_date`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `system_update_announcement_departments` (
              `update_id` int NOT NULL,
              `department_id` int NOT NULL,
              PRIMARY KEY (`update_id`, `department_id`),
              KEY `idx_system_update_announcement_departments_department` (`department_id`),
              CONSTRAINT `fk_system_update_announcement_departments_update`
                FOREIGN KEY (`update_id`) REFERENCES `system_update_announcements` (`update_id`) ON DELETE CASCADE,
              CONSTRAINT `fk_system_update_announcement_departments_department`
                FOREIGN KEY (`department_id`) REFERENCES `project_departments` (`department_id`) ON DELETE RESTRICT
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

            CREATE TABLE IF NOT EXISTS `system_update_reads` (
              `read_id` int NOT NULL AUTO_INCREMENT,
              `update_id` int NOT NULL,
              `user_id` int NOT NULL,
              `read_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
              PRIMARY KEY (`read_id`),
              UNIQUE KEY `uq_system_update_reads_update_user` (`update_id`, `user_id`),
              KEY `idx_system_update_reads_user` (`user_id`),
              CONSTRAINT `fk_system_update_reads_announcement`
                FOREIGN KEY (`update_id`) REFERENCES `system_update_announcements` (`update_id`)
                ON DELETE CASCADE,
              CONSTRAINT `fk_system_update_reads_user`
                FOREIGN KEY (`user_id`) REFERENCES `login_user` (`user_id`)
                ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;

            CREATE TABLE IF NOT EXISTS `system_update_displays` (
              `display_id` int NOT NULL AUTO_INCREMENT,
              `update_id` int NOT NULL,
              `user_id` int NOT NULL,
              `displayed_on` date NOT NULL,
              `display_count` int NOT NULL DEFAULT 0,
              `last_displayed_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
              PRIMARY KEY (`display_id`),
              UNIQUE KEY `uq_system_update_displays_daily` (`update_id`, `user_id`, `displayed_on`),
              KEY `idx_system_update_displays_user_date` (`user_id`, `displayed_on`),
              CONSTRAINT `fk_system_update_displays_update`
                FOREIGN KEY (`update_id`) REFERENCES `system_update_announcements` (`update_id`) ON DELETE CASCADE,
              CONSTRAINT `fk_system_update_displays_user`
                FOREIGN KEY (`user_id`) REFERENCES `login_user` (`user_id`) ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;";
        await command.ExecuteNonQueryAsync();
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureAttendanceSchemaAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;
    if (shouldClose) await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        async Task<bool> ColumnExistsAsync(string columnName)
        {
            command.CommandText = $@"
                SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = 'attendance'
                  AND COLUMN_NAME = '{columnName}';";
            return Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        }

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `attendance_holiday` (
              `holiday_date` date NOT NULL,
              `holiday_name` varchar(200) NOT NULL,
              `is_active` tinyint(1) NOT NULL DEFAULT 1,
              `created_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
              PRIMARY KEY (`holiday_date`),
              KEY `idx_attendance_holiday_active_date` (`is_active`,`holiday_date`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8 COLLATE=utf8_general_ci;";
        await command.ExecuteNonQueryAsync();

        // Company holidays for B.E. 2569 (2026). Keep an administrator's
        // active/inactive choice when the application starts again.
        command.CommandText = @"
            INSERT INTO `attendance_holiday` (`holiday_date`, `holiday_name`, `is_active`)
            VALUES
              ('2026-01-01', 'วันขึ้นปีใหม่', 1),
              ('2026-01-02', 'วันหยุดทำการเพิ่มเติมกรณีพิเศษ', 1),
              ('2026-03-03', 'วันมาฆบูชา', 1),
              ('2026-04-13', 'วันสงกรานต์', 1),
              ('2026-04-14', 'วันสงกรานต์', 1),
              ('2026-04-15', 'วันสงกรานต์', 1),
              ('2026-05-01', 'วันแรงงานแห่งชาติ', 1),
              ('2026-06-01', 'ชดเชยวันวิสาขบูชา (วันอาทิตย์ที่ 31 พฤษภาคม 2569)', 1),
              ('2026-06-03', 'วันเฉลิมพระชนมพรรษาสมเด็จพระนางเจ้าสุทิดา พัชรสุธาพิมลลักษณ พระบรมราชินี', 1),
              ('2026-07-28', 'วันเฉลิมพระชนมพรรษาพระบาทสมเด็จพระเจ้าอยู่หัว', 1),
              ('2026-07-29', 'วันอาสาฬหบูชา', 1),
              ('2026-08-12', 'วันเฉลิมพระชนมพรรษาสมเด็จพระนางเจ้าสิริกิติ์ พระบรมราชินีนาถ พระบรมราชชนนีพันปีหลวง และวันแม่แห่งชาติ', 1),
              ('2026-10-23', 'วันปิยมหาราช', 1),
              ('2026-12-07', 'ชดเชยวันคล้ายวันพระราชสมภพพระบาทสมเด็จพระบรมชนกาธิเบศร มหาภูมิพลอดุลยเดชมหาราช บรมนาถบพิตร วันชาติ และวันพ่อแห่งชาติ (วันเสาร์ที่ 5 ธันวาคม 2569)', 1),
              ('2026-12-31', 'วันสิ้นปี', 1)
            ON DUPLICATE KEY UPDATE
              `holiday_name` = VALUES(`holiday_name`);";
        await command.ExecuteNonQueryAsync();

        if (!await ColumnExistsAsync("checkin_accuracy_m"))
        {
            command.CommandText = "ALTER TABLE `attendance` ADD COLUMN `checkin_accuracy_m` decimal(8,2) DEFAULT NULL AFTER `checkin_lng`;";
            await command.ExecuteNonQueryAsync();
        }
        if (!await ColumnExistsAsync("checkout_accuracy_m"))
        {
            command.CommandText = "ALTER TABLE `attendance` ADD COLUMN `checkout_accuracy_m` decimal(8,2) DEFAULT NULL AFTER `checkout_lng`;";
            await command.ExecuteNonQueryAsync();
        }
    }
    finally
    {
        if (shouldClose) await connection.CloseAsync();
    }
}

static async Task EnsureThemePresetTablesAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `theme_presets` (
              `theme_id` int NOT NULL AUTO_INCREMENT,
              `theme_key` varchar(80) NOT NULL,
              `theme_name` varchar(120) NOT NULL,
              `is_system` tinyint(1) NOT NULL DEFAULT 1,
              `is_default` tinyint(1) NOT NULL DEFAULT 0,
              `is_active` tinyint(1) NOT NULL DEFAULT 1,
              `sort_order` int NOT NULL DEFAULT 0,
              `accent_hex` varchar(7) NOT NULL DEFAULT '#1F4889',
              `accent_dark_hex` varchar(7) NOT NULL DEFAULT '#193B70',
              `accent_deep_hex` varchar(7) NOT NULL DEFAULT '#163260',
              `sidebar_hex` varchar(7) NOT NULL DEFAULT '#081c42',
              `sidebar_deep_hex` varchar(7) NOT NULL DEFAULT '#031934',
              `profile_panel_hex` varchar(7) NOT NULL DEFAULT '#0D2A52',
              `body_bg_hex` varchar(7) NOT NULL DEFAULT '#eef3f9',
              `chart_panel_hex` varchar(7) NOT NULL DEFAULT '#041F4E',
              `menu_panel_hex` varchar(7) NOT NULL DEFAULT '#041F4E',
              `surface_hex` varchar(7) NOT NULL DEFAULT '#ffffff',
              `text_hex` varchar(7) NOT NULL DEFAULT '#0f172a',
              `muted_hex` varchar(7) NOT NULL DEFAULT '#64748b',
              `contrast_hex` varchar(7) NOT NULL DEFAULT '#FFFFFF',
              `created_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
              `updated_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
              PRIMARY KEY (`theme_id`),
              UNIQUE KEY `uq_theme_presets_key` (`theme_key`),
              KEY `idx_theme_presets_active_sort` (`is_active`, `sort_order`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'theme_presets'
              AND COLUMN_NAME = 'chart_panel_hex';";

        var hasPresetChartPanelHex = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!hasPresetChartPanelHex)
        {
            command.CommandText = @"
                ALTER TABLE `theme_presets`
                ADD COLUMN `chart_panel_hex` varchar(7) NOT NULL DEFAULT '#041F4E' AFTER `body_bg_hex`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'theme_presets'
              AND COLUMN_NAME = 'menu_panel_hex';";

        var hasPresetMenuPanelHex = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!hasPresetMenuPanelHex)
        {
            command.CommandText = @"
                ALTER TABLE `theme_presets`
                ADD COLUMN `menu_panel_hex` varchar(7) NOT NULL DEFAULT '#041F4E' AFTER `chart_panel_hex`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'theme_presets'
              AND COLUMN_NAME = 'profile_panel_hex';";

        var hasPresetProfilePanelHex = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!hasPresetProfilePanelHex)
        {
            command.CommandText = @"
                ALTER TABLE `theme_presets`
                ADD COLUMN `profile_panel_hex` varchar(7) NOT NULL DEFAULT '#0D2A52' AFTER `sidebar_deep_hex`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            INSERT INTO `theme_presets`
                (`theme_key`, `theme_name`, `is_system`, `is_default`, `is_active`, `sort_order`,
                 `accent_hex`, `accent_dark_hex`, `accent_deep_hex`, `sidebar_hex`, `sidebar_deep_hex`, `profile_panel_hex`,
                 `body_bg_hex`, `chart_panel_hex`, `menu_panel_hex`, `surface_hex`, `text_hex`, `muted_hex`, `contrast_hex`, `created_at`, `updated_at`)
            VALUES
                ('projecttracking-default', 'ProjectTracking Default', 1, 1, 1, 10,
                 '#1F4889', '#193B70', '#163260', '#081c42', '#031934', '#0D2A52',
                 '#eef3f9', '#041F4E', '#041F4E', '#ffffff', '#0f172a', '#64748b', '#FFFFFF', NOW(), NOW()),
                ('ocean-focus', 'Ocean Focus', 1, 0, 1, 20,
                 '#0ea5e9', '#0369a1', '#075985', '#082f49', '#031a2c', '#0B5275',
                 '#eef7ff', '#082f49', '#082f49', '#ffffff', '#0f172a', '#475569', '#ffffff', NOW(), NOW()),
                ('forest-calm', 'Forest Calm', 1, 0, 1, 30,
                 '#22c55e', '#15803d', '#166534', '#10351f', '#081d11', '#1B5A33',
                 '#effaf2', '#10351f', '#10351f', '#ffffff', '#102015', '#5f7468', '#06210f', NOW(), NOW()),
                ('violet-night', 'Violet Night', 1, 0, 1, 40,
                 '#8b5cf6', '#6d28d9', '#5b21b6', '#22133f', '#12091f', '#43256D',
                 '#f5f3ff', '#22133f', '#22133f', '#ffffff', '#17122a', '#6b617d', '#ffffff', NOW(), NOW()),
                ('rose-board', 'Rose Board', 1, 0, 1, 50,
                 '#f43f5e', '#be123c', '#9f1239', '#3d1020', '#220813', '#6B2038',
                 '#fff1f4', '#3d1020', '#3d1020', '#ffffff', '#29131a', '#7f5d67', '#ffffff', NOW(), NOW()),
                ('amber-work', 'Amber Work', 1, 0, 1, 60,
                 '#f59e0b', '#b45309', '#92400e', '#3a2509', '#211303', '#654512',
                 '#fff8e7', '#3a2509', '#3a2509', '#ffffff', '#24170a', '#765f36', '#422006', NOW(), NOW()),
                ('slate-pro', 'Slate Pro', 1, 0, 1, 70,
                 '#475569', '#334155', '#1e293b', '#111827', '#030712', '#334155',
                 '#f8fafc', '#111827', '#111827', '#ffffff', '#0f172a', '#64748b', '#ffffff', NOW(), NOW()),
                ('royal-blue', 'Royal Blue', 1, 0, 1, 80,
                 '#2563eb', '#1d4ed8', '#1e40af', '#111f4d', '#070f2f', '#25427A',
                 '#eef4ff', '#111f4d', '#111f4d', '#ffffff', '#0f172a', '#5b6b85', '#ffffff', NOW(), NOW()),
                ('cyan-mint', 'Cyan Mint', 1, 0, 1, 90,
                 '#06b6d4', '#0891b2', '#0e7490', '#083344', '#04202a', '#0D5B70',
                 '#ecfeff', '#083344', '#083344', '#ffffff', '#0c1f27', '#5a7280', '#062b2f', NOW(), NOW()),
                ('coral-sprint', 'Coral Sprint', 1, 0, 1, 100,
                 '#fb7185', '#e11d48', '#be123c', '#40111d', '#21070e', '#76243A',
                 '#fff1f3', '#40111d', '#40111d', '#ffffff', '#2a1217', '#7b5961', '#ffffff', NOW(), NOW()),
                ('lime-pulse', 'Lime Pulse', 1, 0, 1, 110,
                 '#84cc16', '#4d7c0f', '#3f6212', '#1d2e0b', '#0f1905', '#46651A',
                 '#f7fee7', '#1d2e0b', '#1d2e0b', '#ffffff', '#18230c', '#63704f', '#1a2e05', NOW(), NOW()),
                ('graphite-gold', 'Graphite Gold', 1, 0, 1, 120,
                 '#eab308', '#a16207', '#854d0e', '#171717', '#0a0a0a', '#3F3B2D',
                 '#fafaf5', '#171717', '#171717', '#ffffff', '#18181b', '#71717a', '#422006', NOW(), NOW()),
                ('orange-energy', 'Orange Energy · ส้มสด', 1, 0, 1, 130,
                 '#F97316', '#C2410C', '#9A3412', '#431B0B', '#271006', '#713015',
                 '#FFF7ED', '#431B0B', '#431B0B', '#FFFFFF', '#29170E', '#785C4A', '#271006', NOW(), NOW()),
                ('terracotta-studio', 'Terracotta Studio · ส้มอิฐ', 1, 0, 1, 140,
                 '#B9472B', '#963820', '#762B19', '#3B201A', '#24120E', '#63362B',
                 '#FCF3EF', '#3B201A', '#3B201A', '#FFFFFF', '#2D1D18', '#796058', '#FFFFFF', NOW(), NOW()),
                ('teal-harbor', 'Teal Harbor · เขียวน้ำทะเล', 1, 0, 1, 150,
                 '#0F766E', '#115E59', '#134E4A', '#0B302E', '#061D1C', '#15544F',
                 '#F0FDFA', '#0B302E', '#0B302E', '#FFFFFF', '#12302D', '#526E69', '#FFFFFF', NOW(), NOW()),
                ('coffee-house', 'Coffee House · น้ำตาลกาแฟ', 1, 0, 1, 160,
                 '#8B5E3C', '#70482C', '#573620', '#30231C', '#1D1511', '#564032',
                 '#FAF6F0', '#30231C', '#30231C', '#FFFFFF', '#30251E', '#77685B', '#FFFFFF', NOW(), NOW()),
                ('lavender-bloom', 'Lavender Bloom · ลาเวนเดอร์', 1, 0, 1, 170,
                 '#A78BFA', '#7C3AED', '#6D28D9', '#2D2147', '#1A122C', '#514070',
                 '#FAF7FF', '#2D2147', '#2D2147', '#FFFFFF', '#291F3D', '#736680', '#241334', NOW(), NOW())
            ON DUPLICATE KEY UPDATE
              `theme_name` = VALUES(`theme_name`),
              `is_system` = VALUES(`is_system`),
              `is_active` = VALUES(`is_active`),
              `sort_order` = VALUES(`sort_order`),
              `accent_hex` = VALUES(`accent_hex`),
              `accent_dark_hex` = VALUES(`accent_dark_hex`),
              `accent_deep_hex` = VALUES(`accent_deep_hex`),
              `sidebar_hex` = VALUES(`sidebar_hex`),
              `sidebar_deep_hex` = VALUES(`sidebar_deep_hex`),
              `profile_panel_hex` = VALUES(`profile_panel_hex`),
              `body_bg_hex` = VALUES(`body_bg_hex`),
              `chart_panel_hex` = VALUES(`chart_panel_hex`),
              `menu_panel_hex` = VALUES(`menu_panel_hex`),
              `surface_hex` = VALUES(`surface_hex`),
              `text_hex` = VALUES(`text_hex`),
              `muted_hex` = VALUES(`muted_hex`),
              `contrast_hex` = VALUES(`contrast_hex`);";
        await command.ExecuteNonQueryAsync();

        command.CommandText = "SELECT COUNT(*) FROM `theme_presets` WHERE `is_default` = 1;";
        var defaultCount = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0);
        if (defaultCount == 0)
        {
            command.CommandText = @"
                UPDATE `theme_presets`
                SET `is_default` = CASE WHEN `theme_key` = 'projecttracking-default' THEN 1 ELSE 0 END;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `user_theme_preferences` (
              `user_id` int NOT NULL,
              `theme_id` int NOT NULL,
              `use_custom` tinyint(1) NOT NULL DEFAULT 0,
              `custom_accent_hex` varchar(7) DEFAULT NULL,
              `custom_sidebar_hex` varchar(7) DEFAULT NULL,
              `custom_profile_panel_hex` varchar(7) DEFAULT NULL,
              `custom_body_bg_hex` varchar(7) DEFAULT NULL,
              `custom_chart_panel_hex` varchar(7) DEFAULT NULL,
              `custom_menu_panel_hex` varchar(7) DEFAULT NULL,
              `font_scale` decimal(4,2) NOT NULL DEFAULT 1.00,
              `updated_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
              PRIMARY KEY (`user_id`),
              KEY `idx_user_theme_preferences_theme` (`theme_id`),
              CONSTRAINT `fk_user_theme_preferences_user`
                FOREIGN KEY (`user_id`) REFERENCES `login_user` (`user_id`) ON DELETE CASCADE,
              CONSTRAINT `fk_user_theme_preferences_theme`
                FOREIGN KEY (`theme_id`) REFERENCES `theme_presets` (`theme_id`) ON DELETE RESTRICT
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'user_theme_preferences'
              AND COLUMN_NAME = 'custom_chart_panel_hex';";

        var hasCustomChartPanelHex = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!hasCustomChartPanelHex)
        {
            command.CommandText = @"
                ALTER TABLE `user_theme_preferences`
                ADD COLUMN `custom_chart_panel_hex` varchar(7) DEFAULT NULL AFTER `custom_body_bg_hex`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'user_theme_preferences'
              AND COLUMN_NAME = 'custom_menu_panel_hex';";

        var hasCustomMenuPanelHex = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!hasCustomMenuPanelHex)
        {
            command.CommandText = @"
                ALTER TABLE `user_theme_preferences`
                ADD COLUMN `custom_menu_panel_hex` varchar(7) DEFAULT NULL AFTER `custom_chart_panel_hex`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'user_theme_preferences'
              AND COLUMN_NAME = 'custom_profile_panel_hex';";

        var hasCustomProfilePanelHex = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!hasCustomProfilePanelHex)
        {
            command.CommandText = @"
                ALTER TABLE `user_theme_preferences`
                ADD COLUMN `custom_profile_panel_hex` varchar(7) DEFAULT NULL AFTER `custom_sidebar_hex`;";
            await command.ExecuteNonQueryAsync();
        }

    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureMeetingRoomProfileTableAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `meeting_room_profiles` (
              `user_id` int NOT NULL,
              `display_name` varchar(50) DEFAULT NULL,
              `status` varchar(20) NOT NULL DEFAULT 'AVAILABLE',
              `status_text` varchar(120) DEFAULT NULL,
              `character_preset` varchar(30) NOT NULL DEFAULT 'human',
              `avatar_color` varchar(20) NOT NULL DEFAULT '#3b82f6',
              `skin_tone` varchar(20) NOT NULL DEFAULT '#f2c19b',
              `hair_style` varchar(30) NOT NULL DEFAULT 'short',
              `hair_color` varchar(20) NOT NULL DEFAULT '#2f3137',
              `facial_hair_style` varchar(30) NOT NULL DEFAULT 'none',
              `top_style` varchar(30) NOT NULL DEFAULT 'shirt',
              `top_color` varchar(20) NOT NULL DEFAULT '#3b82f6',
              `jacket_style` varchar(30) NOT NULL DEFAULT 'none',
              `jacket_color` varchar(20) NOT NULL DEFAULT '#111827',
              `bottom_style` varchar(30) NOT NULL DEFAULT 'pants',
              `bottom_color` varchar(20) NOT NULL DEFAULT '#1f2937',
              `shoes_style` varchar(30) NOT NULL DEFAULT 'sneakers',
              `shoes_color` varchar(20) NOT NULL DEFAULT '#e5e7eb',
              `hat_style` varchar(30) NOT NULL DEFAULT 'none',
              `hat_color` varchar(20) NOT NULL DEFAULT '#3b82f6',
              `glasses_style` varchar(30) NOT NULL DEFAULT 'none',
              `glasses_color` varchar(20) NOT NULL DEFAULT '#111827',
              `other_style` varchar(30) NOT NULL DEFAULT 'none',
              `other_color` varchar(20) NOT NULL DEFAULT '#ef4444',
              `desk_x` int NOT NULL DEFAULT 50,
              `desk_y` int NOT NULL DEFAULT 50,
              `current_x` int DEFAULT NULL,
              `current_y` int DEFAULT NULL,
              `home_zone` varchar(80) NOT NULL DEFAULT 'Lobby',
              `updated_at` datetime NOT NULL DEFAULT current_timestamp() ON UPDATE current_timestamp(),
              PRIMARY KEY (`user_id`),
              KEY `idx_meeting_room_profiles_status` (`status`),
              CONSTRAINT `fk_meeting_room_profiles_user`
                FOREIGN KEY (`user_id`) REFERENCES `login_user` (`user_id`)
                ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";

        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'meeting_room_profiles'
              AND COLUMN_NAME = 'display_name';";

        var hasDisplayName = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!hasDisplayName)
        {
            command.CommandText = @"
                ALTER TABLE `meeting_room_profiles`
                ADD COLUMN `display_name` varchar(50) DEFAULT NULL AFTER `user_id`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'meeting_room_profiles'
              AND COLUMN_NAME = 'avatar_color';";

        var hasAvatarColor = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!hasAvatarColor)
        {
            command.CommandText = @"
                ALTER TABLE `meeting_room_profiles`
                ADD COLUMN `avatar_color` varchar(20) NOT NULL DEFAULT '#3b82f6' AFTER `character_preset`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            ALTER TABLE `meeting_room_profiles`
            MODIFY COLUMN `character_preset` varchar(30) NOT NULL DEFAULT 'human';";
        await command.ExecuteNonQueryAsync();

        async Task EnsureProfileColumnAsync(string columnName, string addColumnSql)
        {
            command.CommandText = $@"
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = 'meeting_room_profiles'
                  AND COLUMN_NAME = '{columnName}';";

            var hasColumn = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
            if (hasColumn)
                return;

            command.CommandText = addColumnSql;
            await command.ExecuteNonQueryAsync();
        }

        await EnsureProfileColumnAsync("skin_tone", @"
            ALTER TABLE `meeting_room_profiles`
            ADD COLUMN `skin_tone` varchar(20) NOT NULL DEFAULT '#f2c19b' AFTER `avatar_color`;");
        await EnsureProfileColumnAsync("hair_style", @"
            ALTER TABLE `meeting_room_profiles`
            ADD COLUMN `hair_style` varchar(30) NOT NULL DEFAULT 'short' AFTER `skin_tone`;");
        await EnsureProfileColumnAsync("hair_color", @"
            ALTER TABLE `meeting_room_profiles`
            ADD COLUMN `hair_color` varchar(20) NOT NULL DEFAULT '#2f3137' AFTER `hair_style`;");
        await EnsureProfileColumnAsync("facial_hair_style", @"
            ALTER TABLE `meeting_room_profiles`
            ADD COLUMN `facial_hair_style` varchar(30) NOT NULL DEFAULT 'none' AFTER `hair_color`;");
        await EnsureProfileColumnAsync("top_style", @"
            ALTER TABLE `meeting_room_profiles`
            ADD COLUMN `top_style` varchar(30) NOT NULL DEFAULT 'shirt' AFTER `facial_hair_style`;");
        await EnsureProfileColumnAsync("top_color", @"
            ALTER TABLE `meeting_room_profiles`
            ADD COLUMN `top_color` varchar(20) NOT NULL DEFAULT '#3b82f6' AFTER `top_style`;");
        await EnsureProfileColumnAsync("jacket_style", @"
            ALTER TABLE `meeting_room_profiles`
            ADD COLUMN `jacket_style` varchar(30) NOT NULL DEFAULT 'none' AFTER `top_color`;");
        await EnsureProfileColumnAsync("jacket_color", @"
            ALTER TABLE `meeting_room_profiles`
            ADD COLUMN `jacket_color` varchar(20) NOT NULL DEFAULT '#111827' AFTER `jacket_style`;");
        await EnsureProfileColumnAsync("bottom_style", @"
            ALTER TABLE `meeting_room_profiles`
            ADD COLUMN `bottom_style` varchar(30) NOT NULL DEFAULT 'pants' AFTER `jacket_color`;");
        await EnsureProfileColumnAsync("bottom_color", @"
            ALTER TABLE `meeting_room_profiles`
            ADD COLUMN `bottom_color` varchar(20) NOT NULL DEFAULT '#1f2937' AFTER `bottom_style`;");
        await EnsureProfileColumnAsync("shoes_style", @"
            ALTER TABLE `meeting_room_profiles`
            ADD COLUMN `shoes_style` varchar(30) NOT NULL DEFAULT 'sneakers' AFTER `bottom_color`;");
        await EnsureProfileColumnAsync("shoes_color", @"
            ALTER TABLE `meeting_room_profiles`
            ADD COLUMN `shoes_color` varchar(20) NOT NULL DEFAULT '#e5e7eb' AFTER `shoes_style`;");
        await EnsureProfileColumnAsync("hat_style", @"
            ALTER TABLE `meeting_room_profiles`
            ADD COLUMN `hat_style` varchar(30) NOT NULL DEFAULT 'none' AFTER `shoes_color`;");
        await EnsureProfileColumnAsync("hat_color", @"
            ALTER TABLE `meeting_room_profiles`
            ADD COLUMN `hat_color` varchar(20) NOT NULL DEFAULT '#3b82f6' AFTER `hat_style`;");
        await EnsureProfileColumnAsync("glasses_style", @"
            ALTER TABLE `meeting_room_profiles`
            ADD COLUMN `glasses_style` varchar(30) NOT NULL DEFAULT 'none' AFTER `hat_color`;");
        await EnsureProfileColumnAsync("glasses_color", @"
            ALTER TABLE `meeting_room_profiles`
            ADD COLUMN `glasses_color` varchar(20) NOT NULL DEFAULT '#111827' AFTER `glasses_style`;");
        await EnsureProfileColumnAsync("other_style", @"
            ALTER TABLE `meeting_room_profiles`
            ADD COLUMN `other_style` varchar(30) NOT NULL DEFAULT 'none' AFTER `glasses_color`;");
        await EnsureProfileColumnAsync("other_color", @"
            ALTER TABLE `meeting_room_profiles`
            ADD COLUMN `other_color` varchar(20) NOT NULL DEFAULT '#ef4444' AFTER `other_style`;");

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'meeting_room_profiles'
              AND COLUMN_NAME = 'current_x';";

        var hasCurrentX = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!hasCurrentX)
        {
            command.CommandText = @"
                ALTER TABLE `meeting_room_profiles`
                ADD COLUMN `current_x` int DEFAULT NULL AFTER `desk_y`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'meeting_room_profiles'
              AND COLUMN_NAME = 'current_y';";

        var hasCurrentY = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!hasCurrentY)
        {
            command.CommandText = @"
                ALTER TABLE `meeting_room_profiles`
                ADD COLUMN `current_y` int DEFAULT NULL AFTER `current_x`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `meeting_room_areas` (
              `area_id` int NOT NULL AUTO_INCREMENT,
              `area_key` varchar(80) NOT NULL,
              `title` varchar(100) NOT NULL,
              `area_type` varchar(30) NOT NULL DEFAULT 'MEETING',
              `tone` varchar(20) NOT NULL DEFAULT 'teal',
              `x` int NOT NULL DEFAULT 10,
              `y` int NOT NULL DEFAULT 10,
              `w` int NOT NULL DEFAULT 20,
              `h` int NOT NULL DEFAULT 15,
              `is_active` tinyint(1) NOT NULL DEFAULT 1,
              `sort_order` int NOT NULL DEFAULT 0,
              `created_by_user_id` int DEFAULT NULL,
              `created_at` datetime NOT NULL DEFAULT current_timestamp(),
              `updated_at` datetime NOT NULL DEFAULT current_timestamp() ON UPDATE current_timestamp(),
              PRIMARY KEY (`area_id`),
              UNIQUE KEY `uq_meeting_room_areas_key` (`area_key`),
              KEY `idx_meeting_room_areas_active` (`is_active`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `meeting_room_objects` (
              `object_id` int NOT NULL AUTO_INCREMENT,
              `object_key` varchar(80) NOT NULL DEFAULT 'desk-basic',
              `object_type` varchar(30) NOT NULL DEFAULT 'DESK',
              `title` varchar(100) NOT NULL DEFAULT 'Desk',
              `tone` varchar(20) NOT NULL DEFAULT 'wood',
              `x` int NOT NULL DEFAULT 20,
              `y` int NOT NULL DEFAULT 20,
              `w` int NOT NULL DEFAULT 8,
              `h` int NOT NULL DEFAULT 6,
              `rotation` int NOT NULL DEFAULT 0,
              `is_obstacle` tinyint(1) NOT NULL DEFAULT 1,
              `is_active` tinyint(1) NOT NULL DEFAULT 1,
              `sort_order` int NOT NULL DEFAULT 0,
              `created_by_user_id` int DEFAULT NULL,
              `created_at` datetime NOT NULL DEFAULT current_timestamp(),
              `updated_at` datetime NOT NULL DEFAULT current_timestamp() ON UPDATE current_timestamp(),
              PRIMARY KEY (`object_id`),
              KEY `idx_meeting_room_objects_active_type` (`is_active`, `object_type`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `meeting_room_file_shares` (
              `share_id` int NOT NULL AUTO_INCREMENT,
              `area_key` varchar(80) NOT NULL,
              `area_title` varchar(100) NOT NULL,
              `original_file_name` varchar(255) NOT NULL,
              `stored_file_name` varchar(120) NOT NULL,
              `content_type` varchar(120) NOT NULL DEFAULT 'application/octet-stream',
              `file_size` bigint NOT NULL DEFAULT 0,
              `file_path` varchar(500) NOT NULL,
              `uploaded_by_user_id` int NOT NULL,
              `uploaded_by_name` varchar(100) NOT NULL,
              `uploaded_at` datetime NOT NULL DEFAULT current_timestamp(),
              `is_deleted` tinyint(1) NOT NULL DEFAULT 0,
              PRIMARY KEY (`share_id`),
              KEY `idx_meeting_room_file_shares_area` (`area_key`, `is_deleted`, `uploaded_at`),
              KEY `idx_meeting_room_file_shares_user` (`uploaded_by_user_id`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";
        await command.ExecuteNonQueryAsync();
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureWeeklyReportTablesAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `weekly_reports` (
              `report_id` int(11) NOT NULL AUTO_INCREMENT,
              `week_start` date DEFAULT NULL,
              `week_end` date DEFAULT NULL,
              `subject` varchar(255) NOT NULL,
              `summary` text DEFAULT NULL,
              `status` varchar(30) NOT NULL DEFAULT 'DRAFT',
              `created_by_user_id` int(11) DEFAULT NULL,
              `created_by_emp_id` int(11) DEFAULT NULL,
              `created_at` datetime NOT NULL DEFAULT current_timestamp(),
              `updated_at` datetime NOT NULL DEFAULT current_timestamp() ON UPDATE current_timestamp(),
              `sent_to_pm_at` datetime DEFAULT NULL,
              `sent_to_bdm_at` datetime DEFAULT NULL,
              PRIMARY KEY (`report_id`),
              KEY `idx_weekly_reports_creator` (`created_by_user_id`,`status`,`created_at`),
              KEY `idx_weekly_reports_emp` (`created_by_emp_id`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8 COLLATE=utf8_general_ci;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `weekly_report_attachments` (
              `attachment_id` int(11) NOT NULL AUTO_INCREMENT,
              `report_id` int(11) NOT NULL,
              `file_name` varchar(255) NOT NULL,
              `file_path` varchar(500) NOT NULL,
              `content_type` varchar(150) DEFAULT NULL,
              `file_size` bigint NOT NULL DEFAULT 0,
              `uploaded_by_user_id` int(11) DEFAULT NULL,
              `uploaded_at` datetime NOT NULL DEFAULT current_timestamp(),
              PRIMARY KEY (`attachment_id`),
              KEY `idx_weekly_report_attachments_report` (`report_id`),
              CONSTRAINT `fk_weekly_report_attachments_report`
                FOREIGN KEY (`report_id`) REFERENCES `weekly_reports` (`report_id`)
                ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8 COLLATE=utf8_general_ci;";
        await command.ExecuteNonQueryAsync();

    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureSupportOrderStatusValuesAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'project_support_order';";

        var tableExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!tableExists) return;

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'project_support_order'
              AND COLUMN_NAME = 'dev_detail';";

        var hasDevDetail = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!hasDevDetail)
        {
            command.CommandText = @"
                ALTER TABLE `project_support_order`
                  ADD COLUMN `dev_detail` text NULL AFTER `dev_status`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'project_support_order'
              AND COLUMN_NAME = 'is_reopen';";

        var hasIsReopen = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!hasIsReopen)
        {
            command.CommandText = @"
                ALTER TABLE `project_support_order`
                  ADD COLUMN `is_reopen` tinyint(1) NOT NULL DEFAULT 0 AFTER `dev_detail`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'project_support_order'
              AND COLUMN_NAME = 'reopen_count';";

        var hasReopenCount = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!hasReopenCount)
        {
            command.CommandText = @"
                ALTER TABLE `project_support_order`
                  ADD COLUMN `reopen_count` int NOT NULL DEFAULT 0 AFTER `is_reopen`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            ALTER TABLE `project_support_order`
              MODIFY COLUMN `status` varchar(20) NULL DEFAULT 'OPEN',
              MODIFY COLUMN `dev_status` varchar(20) NULL DEFAULT 'WIP';";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            UPDATE `project_support_order`
            SET `status` = CASE
                WHEN `status` IN ('OPEN', 'PASS', 'FAIL', 'REJECT') THEN `status`
                WHEN `status` IN ('WAIT_TEST', 'WIP', 'FIXED', 'IN_PROGRESS', 'TODO', 'DOING', 'BLOCK') THEN 'OPEN'
                WHEN `status` IN ('DONE', 'CLOSE', 'CLOSED', 'RESOLVED') THEN 'PASS'
                WHEN `status` IS NULL OR `status` = '' THEN 'OPEN'
                ELSE 'OPEN'
            END;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            UPDATE `project_support_order`
            SET `dev_status` = CASE
                WHEN `dev_status` = 'FIXED' THEN 'FIXED'
                WHEN `dev_status` IN ('TODO', 'DOING', 'BLOCK', 'IN_PROGRESS', 'OPEN', 'FAIL', 'PASS', 'REJECT') THEN 'WIP'
                WHEN `dev_status` IS NULL OR `dev_status` = '' THEN 'WIP'
                ELSE 'WIP'
            END;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            UPDATE `project_support_order`
            SET `is_reopen` = CASE
                    WHEN COALESCE(`reopen_count`, 0) > 0 THEN 1
                    ELSE COALESCE(`is_reopen`, 0)
                END,
                `reopen_count` = COALESCE(`reopen_count`, 0);";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            UPDATE `project_support_order`
            SET `dev_status` = 'FIXED'
            WHERE `status` = 'PASS'
              AND `dev_status` <> 'FIXED';";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            UPDATE `project_support_order`
            SET `dev_status` = 'WIP'
            WHERE `status` = 'FAIL'
              AND `dev_status` <> 'WIP';";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            ALTER TABLE `project_support_order`
              MODIFY COLUMN `status` varchar(20) NOT NULL DEFAULT 'OPEN',
              MODIFY COLUMN `dev_status` varchar(20) NOT NULL DEFAULT 'WIP';";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `project_support_order_status_histories` (
              `id` int NOT NULL AUTO_INCREMENT,
              `order_id` int NOT NULL,
              `old_status` varchar(20) NULL,
              `new_status` varchar(20) NOT NULL DEFAULT 'OPEN',
              `is_reopen` tinyint(1) NOT NULL DEFAULT 0,
              `reopen_count` int NOT NULL DEFAULT 0,
              `changed_at` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
              `changed_by_emp_id` int NULL,
              PRIMARY KEY (`id`),
              KEY `IX_project_support_order_status_histories_order_id` (`order_id`),
              KEY `IX_project_support_order_status_histories_changed_at` (`changed_at`),
              KEY `IX_project_support_order_status_histories_order_id_changed_at` (`order_id`, `changed_at`),
              CONSTRAINT `FK_support_order_status_histories_order`
                FOREIGN KEY (`order_id`) REFERENCES `project_support_order` (`order_id`)
                ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            INSERT INTO `project_support_order_status_histories`
                (`order_id`, `old_status`, `new_status`, `is_reopen`, `reopen_count`, `changed_at`, `changed_by_emp_id`)
            SELECT
                o.`order_id`,
                NULL,
                COALESCE(o.`status`, 'OPEN'),
                COALESCE(o.`is_reopen`, 0),
                COALESCE(o.`reopen_count`, 0),
                COALESCE(o.`created_at`, NOW()),
                o.`created_by`
            FROM `project_support_order` o
            WHERE NOT EXISTS (
                SELECT 1
                FROM `project_support_order_status_histories` h
                WHERE h.`order_id` = o.`order_id`
            );";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            UPDATE `project_support_order` o
            LEFT JOIN (
                SELECT `order_id`, COUNT(*) AS `fail_count`
                FROM `project_support_order_status_histories`
                WHERE `new_status` = 'FAIL'
                GROUP BY `order_id`
            ) h ON h.`order_id` = o.`order_id`
            SET o.`reopen_count` = COALESCE(h.`fail_count`, 0),
                o.`is_reopen` = CASE WHEN COALESCE(h.`fail_count`, 0) > 0 THEN 1 ELSE 0 END;";
        await command.ExecuteNonQueryAsync();
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureRequirementBoardTablesAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();

        async Task<bool> ColumnExistsAsync(string tableName, string columnName)
        {
            command.CommandText = $@"
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = '{tableName}'
                  AND COLUMN_NAME = '{columnName}';";

            return Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        }

        async Task<bool> ConstraintExistsAsync(string constraintName)
        {
            command.CommandText = $@"
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND CONSTRAINT_NAME = '{constraintName}';";

            return Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        }

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `requirement_board_groups` (
              `group_id` int(11) NOT NULL AUTO_INCREMENT,
              `group_name` varchar(150) NOT NULL,
              `sort_order` int(11) NOT NULL DEFAULT 0,
              `is_active` tinyint(1) NOT NULL DEFAULT 1,
              `created_by_user_id` int(11) DEFAULT NULL,
              `created_by_emp_id` int(11) DEFAULT NULL,
              `created_at` datetime DEFAULT current_timestamp(),
              `updated_at` datetime DEFAULT current_timestamp() ON UPDATE current_timestamp(),
              PRIMARY KEY (`group_id`),
              KEY `idx_requirement_board_groups_active_sort` (`is_active`,`sort_order`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8 COLLATE=utf8_general_ci;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `requirement_boards` (
              `board_id` int(11) NOT NULL AUTO_INCREMENT,
              `group_id` int(11) NOT NULL,
              `board_name` varchar(150) NOT NULL,
              `cover_image_path` varchar(500) DEFAULT NULL,
              `cover_color` varchar(20) NOT NULL DEFAULT '#22c7b8',
              `sort_order` int(11) NOT NULL DEFAULT 0,
              `is_active` tinyint(1) NOT NULL DEFAULT 1,
              `created_by_user_id` int(11) DEFAULT NULL,
              `created_by_emp_id` int(11) DEFAULT NULL,
              `created_at` datetime DEFAULT current_timestamp(),
              `updated_at` datetime DEFAULT current_timestamp() ON UPDATE current_timestamp(),
              PRIMARY KEY (`board_id`),
              KEY `idx_requirement_boards_group_sort` (`group_id`,`sort_order`),
              KEY `idx_requirement_boards_active_sort` (`is_active`,`sort_order`),
              CONSTRAINT `fk_requirement_boards_group`
                FOREIGN KEY (`group_id`) REFERENCES `requirement_board_groups` (`group_id`) ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8 COLLATE=utf8_general_ci;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            INSERT INTO `requirement_board_groups` (`group_name`, `sort_order`)
            SELECT 'Project Boards', 1
            FROM DUAL
            WHERE NOT EXISTS (
                SELECT 1 FROM `requirement_board_groups`
                WHERE `group_name` = 'Project Boards'
            );";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            INSERT INTO `requirement_boards` (`group_id`, `board_name`, `cover_color`, `sort_order`)
            SELECT g.`group_id`, 'Default Project Board', '#22c7b8', 1
            FROM `requirement_board_groups` g
            WHERE g.`group_name` = 'Project Boards'
              AND NOT EXISTS (
                  SELECT 1 FROM `requirement_boards`
                  WHERE `board_name` = 'Default Project Board'
              )
            LIMIT 1;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `requirement_board_columns` (
              `column_id` int(11) NOT NULL AUTO_INCREMENT,
              `board_id` int(11) NOT NULL,
              `column_name` varchar(150) NOT NULL,
              `sort_order` int(11) NOT NULL DEFAULT 0,
              `is_active` tinyint(1) NOT NULL DEFAULT 1,
              `created_by_user_id` int(11) DEFAULT NULL,
              `created_by_emp_id` int(11) DEFAULT NULL,
              `created_at` datetime DEFAULT current_timestamp(),
              `updated_at` datetime DEFAULT current_timestamp() ON UPDATE current_timestamp(),
              PRIMARY KEY (`column_id`),
              KEY `idx_requirement_columns_sort` (`sort_order`),
              KEY `idx_requirement_columns_board_sort` (`board_id`,`sort_order`),
              CONSTRAINT `fk_requirement_columns_board`
                FOREIGN KEY (`board_id`) REFERENCES `requirement_boards` (`board_id`) ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8 COLLATE=utf8_general_ci;";
        await command.ExecuteNonQueryAsync();

        if (!await ColumnExistsAsync("requirement_board_columns", "board_id"))
        {
            command.CommandText = @"
                ALTER TABLE `requirement_board_columns`
                  ADD COLUMN `board_id` int(11) NULL AFTER `column_id`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            UPDATE `requirement_board_columns`
            SET `board_id` = (
                SELECT `board_id`
                FROM `requirement_boards`
                WHERE `board_name` = 'Default Project Board'
                ORDER BY `board_id`
                LIMIT 1
            )
            WHERE `board_id` IS NULL OR `board_id` = 0;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            ALTER TABLE `requirement_board_columns`
              MODIFY COLUMN `board_id` int(11) NOT NULL;";
        await command.ExecuteNonQueryAsync();

        if (!await ConstraintExistsAsync("fk_requirement_columns_board"))
        {
            command.CommandText = @"
                ALTER TABLE `requirement_board_columns`
                  ADD CONSTRAINT `fk_requirement_columns_board`
                  FOREIGN KEY (`board_id`) REFERENCES `requirement_boards` (`board_id`)
                  ON DELETE CASCADE;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `requirement_cards` (
              `card_id` int(11) NOT NULL AUTO_INCREMENT,
              `column_id` int(11) NOT NULL,
              `title` varchar(255) NOT NULL,
              `detail` text DEFAULT NULL,
              `cover_image_path` varchar(500) DEFAULT NULL,
              `cover_image_name` varchar(255) DEFAULT NULL,
              `sort_order` int(11) NOT NULL DEFAULT 0,
              `is_archived` tinyint(1) NOT NULL DEFAULT 0,
              `created_by_user_id` int(11) DEFAULT NULL,
              `created_by_emp_id` int(11) DEFAULT NULL,
              `created_at` datetime DEFAULT current_timestamp(),
              `updated_at` datetime DEFAULT current_timestamp() ON UPDATE current_timestamp(),
              PRIMARY KEY (`card_id`),
              KEY `idx_requirement_cards_column_sort` (`column_id`,`sort_order`),
              KEY `idx_requirement_cards_created_by_user` (`created_by_user_id`),
              KEY `idx_requirement_cards_created_by_emp` (`created_by_emp_id`),
              CONSTRAINT `fk_requirement_cards_column`
                FOREIGN KEY (`column_id`) REFERENCES `requirement_board_columns` (`column_id`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8 COLLATE=utf8_general_ci;";
        await command.ExecuteNonQueryAsync();

        if (!await ColumnExistsAsync("requirement_cards", "cover_image_path"))
        {
            command.CommandText = @"
                ALTER TABLE `requirement_cards`
                  ADD COLUMN `cover_image_path` varchar(500) DEFAULT NULL AFTER `detail`,
                  ADD COLUMN `cover_image_name` varchar(255) DEFAULT NULL AFTER `cover_image_path`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `requirement_card_attachments` (
              `attachment_id` int(11) NOT NULL AUTO_INCREMENT,
              `card_id` int(11) NOT NULL,
              `file_name` varchar(255) NOT NULL,
              `stored_file_name` varchar(255) NOT NULL,
              `file_path` varchar(500) NOT NULL,
              `content_type` varchar(150) DEFAULT NULL,
              `file_size` bigint DEFAULT 0,
              `uploaded_by_user_id` int(11) DEFAULT NULL,
              `uploaded_by_emp_id` int(11) DEFAULT NULL,
              `uploaded_at` datetime DEFAULT current_timestamp(),
              PRIMARY KEY (`attachment_id`),
              KEY `idx_requirement_attachments_card` (`card_id`),
              KEY `idx_requirement_attachments_user` (`uploaded_by_user_id`),
              KEY `idx_requirement_attachments_emp` (`uploaded_by_emp_id`),
              CONSTRAINT `fk_requirement_attachments_card`
                FOREIGN KEY (`card_id`) REFERENCES `requirement_cards` (`card_id`) ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8 COLLATE=utf8_general_ci;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `requirement_board_labels` (
              `label_id` int(11) NOT NULL AUTO_INCREMENT,
              `label_name` varchar(100) NOT NULL,
              `color_hex` varchar(20) NOT NULL DEFAULT '#22c7b8',
              `sort_order` int(11) NOT NULL DEFAULT 0,
              `is_active` tinyint(1) NOT NULL DEFAULT 1,
              `created_by_user_id` int(11) DEFAULT NULL,
              `created_by_emp_id` int(11) DEFAULT NULL,
              `created_at` datetime DEFAULT current_timestamp(),
              `updated_at` datetime DEFAULT current_timestamp() ON UPDATE current_timestamp(),
              PRIMARY KEY (`label_id`),
              KEY `idx_requirement_labels_active_sort` (`is_active`,`sort_order`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8 COLLATE=utf8_general_ci;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `requirement_card_labels` (
              `card_id` int(11) NOT NULL,
              `label_id` int(11) NOT NULL,
              `created_at` datetime DEFAULT current_timestamp(),
              PRIMARY KEY (`card_id`,`label_id`),
              KEY `idx_requirement_card_labels_label` (`label_id`),
              CONSTRAINT `fk_requirement_card_labels_card`
                FOREIGN KEY (`card_id`) REFERENCES `requirement_cards` (`card_id`) ON DELETE CASCADE,
              CONSTRAINT `fk_requirement_card_labels_label`
                FOREIGN KEY (`label_id`) REFERENCES `requirement_board_labels` (`label_id`) ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8 COLLATE=utf8_general_ci;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS `requirement_card_phase_items` (
              `item_id` int(11) NOT NULL AUTO_INCREMENT,
              `card_id` int(11) NOT NULL,
              `phase_name` varchar(500) NOT NULL,
              `phase_type` varchar(20) NOT NULL DEFAULT 'MAIN',
              `phase_order` int(11) NOT NULL DEFAULT 1,
              `period_order` int(11) NOT NULL DEFAULT 1,
              `phase_sort` int(11) NOT NULL DEFAULT 0,
              `phase_status` varchar(50) DEFAULT 'วางแผน',
              `plan_start` date DEFAULT NULL,
              `plan_end` date DEFAULT NULL,
              `period_end_date` date DEFAULT NULL,
              `created_by_user_id` int(11) DEFAULT NULL,
              `created_by_emp_id` int(11) DEFAULT NULL,
              `created_at` datetime DEFAULT current_timestamp(),
              `updated_at` datetime DEFAULT current_timestamp() ON UPDATE current_timestamp(),
              PRIMARY KEY (`item_id`),
              KEY `idx_requirement_card_phase_card_sort` (`card_id`,`phase_sort`),
              CONSTRAINT `fk_requirement_card_phase_card`
                FOREIGN KEY (`card_id`) REFERENCES `requirement_cards` (`card_id`) ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8 COLLATE=utf8_general_ci;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            INSERT INTO `requirement_board_columns` (`board_id`, `column_name`, `sort_order`)
            SELECT b.`board_id`, 'To Do', 1
            FROM `requirement_boards` b
            WHERE b.`board_name` = 'Default Project Board'
              AND NOT EXISTS (
                  SELECT 1 FROM `requirement_board_columns` c
                  WHERE c.`board_id` = b.`board_id`
                    AND c.`column_name` = 'To Do'
              )
            LIMIT 1;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            INSERT INTO `requirement_board_columns` (`board_id`, `column_name`, `sort_order`)
            SELECT b.`board_id`, 'Complete', 2
            FROM `requirement_boards` b
            WHERE b.`board_name` = 'Default Project Board'
              AND NOT EXISTS (
                  SELECT 1 FROM `requirement_board_columns` c
                  WHERE c.`board_id` = b.`board_id`
                    AND c.`column_name` = 'Complete'
              )
            LIMIT 1;";
        await command.ExecuteNonQueryAsync();
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureProjectIssueNumbersAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;
    if (shouldClose) await connection.OpenAsync();

    using var command = connection.CreateCommand();
    var lockAcquired = false;
    try
    {
        async Task<bool> ExistsAsync(string query)
        {
            command.CommandText = query;
            return Convert.ToInt32(await command.ExecuteScalarAsync()) > 0;
        }

        async Task ExecuteAsync(string sql)
        {
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }

        if (!await ExistsAsync("SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'ProjectIssues';"))
            return;

        lockAcquired = await ExistsAsync("SELECT GET_LOCK(SHA2(CONCAT(DATABASE(), ':project_issue_numbers'), 256), 30);");
        if (!lockAcquired)
            throw new InvalidOperationException("Could not acquire the project issue numbering schema lock.");

        if (await ExistsAsync("SELECT COUNT(*) FROM INFORMATION_SCHEMA.TRIGGERS WHERE TRIGGER_SCHEMA = DATABASE() AND TRIGGER_NAME = 'trg_projectissues_number';"))
            return;

        if (!await ExistsAsync("SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'ProjectIssues' AND COLUMN_NAME = 'project_issue_number';"))
            await ExecuteAsync("ALTER TABLE `ProjectIssues` ADD COLUMN `project_issue_number` int NULL;");

        if (!await ExistsAsync("SELECT COUNT(*) FROM INFORMATION_SCHEMA.STATISTICS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'ProjectIssues' AND INDEX_NAME = 'uq_projectissues_project_number';"))
            await ExecuteAsync("CREATE UNIQUE INDEX `uq_projectissues_project_number` ON `ProjectIssues` (`ProjectId`, `project_issue_number`);");

        await ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS `project_issue_counters` (
                `project_id` int NOT NULL PRIMARY KEY,
                `last_number` int NOT NULL
            ) ENGINE=InnoDB;
            """);

        await ExecuteAsync("""
            UPDATE `ProjectIssues` AS issue
            JOIN (
                SELECT pending.`IssueId`,
                       COALESCE(existing.last_number, 0) +
                           ROW_NUMBER() OVER (PARTITION BY pending.`ProjectId` ORDER BY pending.`IssueId`) AS issue_number
                FROM `ProjectIssues` AS pending
                LEFT JOIN (
                    SELECT `ProjectId`, MAX(`project_issue_number`) AS last_number
                    FROM `ProjectIssues`
                    GROUP BY `ProjectId`
                ) AS existing ON existing.`ProjectId` = pending.`ProjectId`
                WHERE pending.`project_issue_number` IS NULL
            ) AS numbered ON numbered.`IssueId` = issue.`IssueId`
            SET issue.`project_issue_number` = numbered.issue_number
            WHERE issue.`project_issue_number` IS NULL;
            """);

        await ExecuteAsync("""
            INSERT INTO `project_issue_counters` (`project_id`, `last_number`)
            SELECT `ProjectId`, MAX(`project_issue_number`)
            FROM `ProjectIssues`
            GROUP BY `ProjectId`
            ON DUPLICATE KEY UPDATE `last_number` = GREATEST(`last_number`, VALUES(`last_number`));
            """);

        await ExecuteAsync("""
            CREATE TRIGGER `trg_projectissues_number`
            BEFORE INSERT ON `ProjectIssues`
            FOR EACH ROW
            BEGIN
                INSERT INTO `project_issue_counters` (`project_id`, `last_number`)
                VALUES (NEW.`ProjectId`, 1)
                ON DUPLICATE KEY UPDATE `last_number` = `last_number` + 1;

                SET NEW.`project_issue_number` = (
                    SELECT `last_number` FROM `project_issue_counters` WHERE `project_id` = NEW.`ProjectId`
                );
            END;
            """);
    }
    finally
    {
        try
        {
            if (lockAcquired)
            {
                command.CommandText = "SELECT RELEASE_LOCK(SHA2(CONCAT(DATABASE(), ':project_issue_numbers'), 256));";
                await command.ExecuteScalarAsync();
            }
        }
        finally
        {
            if (shouldClose) await connection.CloseAsync();
        }
    }
}

static async Task EnsureIssueDevStatusValuesAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'ProjectIssues';";

        var tableExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!tableExists) return;

        command.CommandText = @"
            ALTER TABLE `ProjectIssues`
              MODIFY COLUMN `IssueStatus` varchar(20) NULL DEFAULT 'OPEN',
              MODIFY COLUMN `DevStatus` varchar(20) NULL DEFAULT 'WIP';";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            UPDATE `ProjectIssues`
            SET `IssueStatus` = CASE
                WHEN `IssueStatus` IN ('OPEN', 'PASS', 'FAIL', 'REJECT') THEN `IssueStatus`
                WHEN `IssueStatus` IN ('WAIT_TEST', 'WIP', 'FIXED', 'IN_PROGRESS', 'TODO', 'DOING', 'BLOCK') THEN 'OPEN'
                WHEN `IssueStatus` IN ('DONE', 'CLOSE', 'CLOSED', 'RESOLVED') THEN 'PASS'
                WHEN `IssueStatus` IS NULL OR `IssueStatus` = '' THEN 'OPEN'
                ELSE 'OPEN'
            END;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            UPDATE `ProjectIssues`
            SET `DevStatus` = CASE
                WHEN `DevStatus` = 'FIXED' THEN 'FIXED'
                WHEN `DevStatus` IN ('TODO', 'DOING', 'BLOCK', 'IN_PROGRESS', 'OPEN', 'FAIL', 'PASS', 'REJECT') THEN 'WIP'
                WHEN `DevStatus` IS NULL OR `DevStatus` = '' THEN 'WIP'
                ELSE 'WIP'
            END;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            UPDATE `ProjectIssues`
            SET `DevStatus` = 'FIXED'
            WHERE `IssueStatus` = 'PASS'
              AND `DevStatus` <> 'FIXED';";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            UPDATE `ProjectIssues`
            SET `DevStatus` = 'WIP'
            WHERE `IssueStatus` = 'FAIL'
              AND `DevStatus` <> 'WIP';";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            INSERT INTO `ProjectIssueStatusHistories`
                (`IssueId`, `OldStatus`, `NewStatus`, `IsReopen`, `ReopenCount`, `ChangedAt`, `ChangedByEmpId`)
            SELECT
                i.`IssueId`,
                NULL,
                COALESCE(i.`IssueStatus`, 'OPEN'),
                COALESCE(i.`IsReopen`, 0),
                COALESCE(i.`ReopenCount`, 0),
                COALESCE(i.`CreatedAt`, NOW()),
                i.`created_by`
            FROM `ProjectIssues` i
            WHERE NOT EXISTS (
                SELECT 1
                FROM `ProjectIssueStatusHistories` h
                WHERE h.`IssueId` = i.`IssueId`
            );";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            UPDATE `ProjectIssues` i
            LEFT JOIN (
                SELECT `IssueId`, COUNT(*) AS `fail_count`
                FROM `ProjectIssueStatusHistories`
                WHERE `NewStatus` = 'FAIL'
                GROUP BY `IssueId`
            ) h ON h.`IssueId` = i.`IssueId`
            SET i.`ReopenCount` = COALESCE(h.`fail_count`, 0),
                i.`IsReopen` = CASE WHEN COALESCE(h.`fail_count`, 0) > 0 THEN 1 ELSE 0 END;";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            ALTER TABLE `ProjectIssues`
              MODIFY COLUMN `IssueStatus` varchar(20) NOT NULL DEFAULT 'OPEN',
              MODIFY COLUMN `DevStatus` varchar(20) NOT NULL DEFAULT 'WIP';";
        await command.ExecuteNonQueryAsync();
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureTestScenarioReadyStatusValuesAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();

        async Task<bool> TableExistsAsync(string tableName)
        {
            command.CommandText = $@"
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.TABLES
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = '{tableName}';";

            return Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        }

        async Task<bool> ColumnExistsAsync(string tableName, string columnName)
        {
            command.CommandText = $@"
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = '{tableName}'
                  AND COLUMN_NAME = '{columnName}';";

            return Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        }

        if (await TableExistsAsync("project_test_scenarios") &&
            await ColumnExistsAsync("project_test_scenarios", "status"))
        {
            command.CommandText = @"
                UPDATE `project_test_scenarios`
                SET `status` = 'READY'
                WHERE UPPER(COALESCE(`status`, '')) = 'DRAFT'
                   OR TRIM(COALESCE(`status`, '')) = '';";
            await command.ExecuteNonQueryAsync();

            command.CommandText = @"
                ALTER TABLE `project_test_scenarios`
                MODIFY COLUMN `status` varchar(20) NOT NULL DEFAULT 'READY';";
            await command.ExecuteNonQueryAsync();
        }

        if (await TableExistsAsync("test_scenario_templates") &&
            await ColumnExistsAsync("test_scenario_templates", "status_default"))
        {
            command.CommandText = @"
                UPDATE `test_scenario_templates`
                SET `status_default` = 'READY'
                WHERE UPPER(COALESCE(`status_default`, '')) = 'DRAFT'
                   OR TRIM(COALESCE(`status_default`, '')) = '';";
            await command.ExecuteNonQueryAsync();

            command.CommandText = @"
                ALTER TABLE `test_scenario_templates`
                MODIFY COLUMN `status_default` varchar(20) NOT NULL DEFAULT 'READY';";
            await command.ExecuteNonQueryAsync();
        }
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task EnsureTestScenarioTemplateRemarkColumnAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;
    if (shouldClose) await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT COUNT(*) FROM information_schema.columns
            WHERE table_schema = DATABASE()
              AND table_name = 'test_scenario_templates'
              AND column_name = 'remark';";

        if (Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) == 0)
        {
            command.CommandText = @"
                ALTER TABLE `test_scenario_templates`
                ADD COLUMN `remark` TEXT NULL AFTER `expected_result`;";
            await command.ExecuteNonQueryAsync();
        }
    }
    finally
    {
        if (shouldClose) await connection.CloseAsync();
    }
}

static async Task EnsureTestScenarioIndexesAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;
    if (shouldClose) await connection.OpenAsync();

    try
    {
        await EnsureIndexAsync(
            connection,
            "test_scenario_templates",
            "idx_test_scenario_templates_group_template",
            "group_id,template_id",
            "CREATE INDEX `idx_test_scenario_templates_group_template` ON `test_scenario_templates` (`group_id`, `template_id`);");

        await EnsureIndexAsync(
            connection,
            "test_template_group_controls",
            "idx_test_template_group_controls_department_active_sort",
            "department_id,is_active,sort_order",
            "CREATE INDEX `idx_test_template_group_controls_department_active_sort` ON `test_template_group_controls` (`department_id`, `is_active`, `sort_order`);");

        await EnsureIndexAsync(
            connection,
            "test_template_groups",
            "idx_test_template_groups_control_active_sort",
            "control_id,is_active,sort_order",
            "CREATE INDEX `idx_test_template_groups_control_active_sort` ON `test_template_groups` (`control_id`, `is_active`, `sort_order`);");

        await EnsureIndexAsync(
            connection,
            "project_test_scenarios",
            "idx_project_test_scenarios_project_type_status_sort",
            "project_id,scenario_type,status,sort_order",
            "CREATE INDEX `idx_project_test_scenarios_project_type_status_sort` ON `project_test_scenarios` (`project_id`, `scenario_type`, `status`, `sort_order`);");

        await EnsureIndexAsync(
            connection,
            "project_test_scenarios",
            "idx_project_test_scenarios_project_group_type",
            "project_id,group_id,scenario_type",
            "CREATE INDEX `idx_project_test_scenarios_project_group_type` ON `project_test_scenarios` (`project_id`, `group_id`, `scenario_type`);");

        await EnsureIndexAsync(
            connection,
            "test_scenario_attachments",
            "idx_test_scenario_attachments_scenario_uploaded",
            "scenario_id,uploaded_at",
            "CREATE INDEX `idx_test_scenario_attachments_scenario_uploaded` ON `test_scenario_attachments` (`scenario_id`, `uploaded_at`);");
    }
    finally
    {
        if (shouldClose) await connection.CloseAsync();
    }
}

static async Task EnsureIndexAsync(
    System.Data.Common.DbConnection connection,
    string tableName,
    string indexName,
    string columnPrefix,
    string createSql)
{
    using var command = connection.CreateCommand();
    command.CommandText = $@"
        SELECT COUNT(*)
        FROM INFORMATION_SCHEMA.TABLES
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = '{tableName}';";
    var tableExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
    if (!tableExists) return;

    command.CommandText = $@"
        SELECT COUNT(*)
        FROM (
            SELECT INDEX_NAME
            FROM INFORMATION_SCHEMA.STATISTICS
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = '{tableName}'
            GROUP BY INDEX_NAME
            HAVING INDEX_NAME = '{indexName}'
                OR GROUP_CONCAT(COLUMN_NAME ORDER BY SEQ_IN_INDEX)
                   LIKE '{columnPrefix}%'
        ) AS matching_indexes;";
    var indexExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
    if (indexExists) return;

    command.CommandText = createSql;
    await command.ExecuteNonQueryAsync();
}

static async Task EnsureWorkflowStatusTablesAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;
    if (shouldClose) await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        async Task CreateStatusMasterAsync(string tableName, string uniqueIndexName, string activeIndexName)
        {
            command.CommandText = $@"
                CREATE TABLE IF NOT EXISTS `{tableName}` (
                  `status_id` int NOT NULL AUTO_INCREMENT,
                  `status_code` varchar(50) NOT NULL,
                  `status_desc` varchar(100) NOT NULL,
                  `sort_order` int NOT NULL DEFAULT 0,
                  `is_active` tinyint(1) NOT NULL DEFAULT 1,
                  PRIMARY KEY (`status_id`),
                  UNIQUE KEY `{uniqueIndexName}` (`status_code`),
                  KEY `{activeIndexName}` (`is_active`, `sort_order`)
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;";
            await command.ExecuteNonQueryAsync();
        }

        await CreateStatusMasterAsync("project_status", "uq_project_status_code", "idx_project_status_active_sort");
        await CreateStatusMasterAsync("project_phase_status", "uq_project_phase_status_code", "idx_project_phase_status_active_sort");
        await CreateStatusMasterAsync("phase_assign_status", "uq_phase_assign_status_code", "idx_phase_assign_status_active_sort");

        async Task SeedStatusesAsync(string tableName, string valuesSql)
        {
            command.CommandText = $@"
                INSERT INTO `{tableName}` (`status_code`, `status_desc`, `sort_order`, `is_active`)
                VALUES {valuesSql}
                ON DUPLICATE KEY UPDATE
                    `status_desc` = VALUES(`status_desc`),
                    `sort_order` = VALUES(`sort_order`);";
            await command.ExecuteNonQueryAsync();
        }

        await SeedStatusesAsync("project_status", @"
            ('IN_PROGRESS', 'กำลังดำเนินการ', 10, 1),
            ('DONE', 'เสร็จสิ้น', 20, 1)");
        await SeedStatusesAsync("project_phase_status", @"
            ('IN_PROGRESS', 'กำลังดำเนินการ', 10, 1),
            ('SUBMITTED', 'ส่งงวดงานแล้ว', 20, 1)");
        await SeedStatusesAsync("phase_assign_status", @"
            ('IN_PROGRESS', 'กำลังดำเนินการ', 10, 1),
            ('DONE', 'เสร็จสิ้น', 20, 1)");

        async Task<bool> TableExistsAsync(string tableName)
        {
            command.CommandText = $@"
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.TABLES
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = '{tableName}';";
            return Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        }

        async Task<bool> ColumnExistsAsync(string tableName, string columnName)
        {
            command.CommandText = $@"
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = '{tableName}'
                  AND COLUMN_NAME = '{columnName}';";
            return Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        }

        async Task<string?> ColumnTypeAsync(string tableName, string columnName)
        {
            command.CommandText = $@"
                SELECT DATA_TYPE
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = '{tableName}'
                  AND COLUMN_NAME = '{columnName}'
                LIMIT 1;";
            return (await command.ExecuteScalarAsync())?.ToString();
        }

        async Task EnsureStatusColumnAsync(
            string tableName,
            string legacyColumn,
            string modifyLegacySql,
            string addStatusIdSql)
        {
            if (!await TableExistsAsync(tableName)) return;

            if (string.Equals(await ColumnTypeAsync(tableName, legacyColumn), "enum", StringComparison.OrdinalIgnoreCase))
            {
                command.CommandText = modifyLegacySql;
                await command.ExecuteNonQueryAsync();
            }

            if (!await ColumnExistsAsync(tableName, "status_id"))
            {
                command.CommandText = addStatusIdSql;
                await command.ExecuteNonQueryAsync();
            }
        }

        await EnsureStatusColumnAsync(
            "project",
            "status",
            "ALTER TABLE `project` MODIFY COLUMN `status` varchar(100) NOT NULL DEFAULT 'IN_PROGRESS';",
            "ALTER TABLE `project` ADD COLUMN `status_id` int NULL AFTER `status`;");
        await EnsureStatusColumnAsync(
            "project_phase",
            "phase_status",
            "ALTER TABLE `project_phase` MODIFY COLUMN `phase_status` varchar(100) NULL DEFAULT 'กำลังดำเนินการ';",
            "ALTER TABLE `project_phase` ADD COLUMN `status_id` int NULL AFTER `phase_status`;");
        await EnsureStatusColumnAsync(
            "phase_assign",
            "work_status",
            "ALTER TABLE `phase_assign` MODIFY COLUMN `work_status` varchar(100) NULL;",
            "ALTER TABLE `phase_assign` ADD COLUMN `status_id` int NULL AFTER `work_status`;");

        async Task EnsureLegacyDefaultAsync(
            string tableName,
            string columnName,
            string expectedDefault,
            string alterSql)
        {
            if (!await TableExistsAsync(tableName) || !await ColumnExistsAsync(tableName, columnName)) return;

            command.CommandText = $@"
                SELECT COLUMN_DEFAULT
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = '{tableName}'
                  AND COLUMN_NAME = '{columnName}'
                LIMIT 1;";
            var currentDefault = (await command.ExecuteScalarAsync())?.ToString() ?? string.Empty;
            if (string.Equals(currentDefault, expectedDefault, StringComparison.OrdinalIgnoreCase)) return;

            command.CommandText = alterSql;
            await command.ExecuteNonQueryAsync();
        }

        await EnsureLegacyDefaultAsync(
            "project",
            "status",
            "กำลังดำเนินการ",
            "ALTER TABLE `project` ALTER COLUMN `status` SET DEFAULT 'กำลังดำเนินการ';");
        await EnsureLegacyDefaultAsync(
            "project_phase",
            "phase_status",
            "กำลังดำเนินการ",
            "ALTER TABLE `project_phase` ALTER COLUMN `phase_status` SET DEFAULT 'กำลังดำเนินการ';");
        await EnsureLegacyDefaultAsync(
            "phase_assign",
            "work_status",
            "กำลังดำเนินการ",
            "ALTER TABLE `phase_assign` ALTER COLUMN `work_status` SET DEFAULT 'กำลังดำเนินการ';");

        async Task RemovePlanningStatusAsync(
            string tableName,
            string legacyColumn,
            string masterTable,
            bool keepThaiDescriptionInLegacyColumn)
        {
            if (!await TableExistsAsync(tableName)) return;

            command.CommandText = $@"
                UPDATE `{tableName}` target
                INNER JOIN `{masterTable}` in_progress
                    ON in_progress.`status_code` = 'IN_PROGRESS'
                LEFT JOIN `{masterTable}` current_status
                    ON current_status.`status_id` = target.`status_id`
                SET target.`status_id` = in_progress.`status_id`,
                    target.`{legacyColumn}` = {(keepThaiDescriptionInLegacyColumn ? "in_progress.`status_desc`" : "in_progress.`status_code`")}
                WHERE UPPER(TRIM(COALESCE(target.`{legacyColumn}`, ''))) = 'PLAN'
                   OR TRIM(COALESCE(target.`{legacyColumn}`, '')) = 'วางแผน'
                   OR UPPER(TRIM(COALESCE(current_status.`status_code`, ''))) = 'PLAN'
                   OR TRIM(COALESCE(current_status.`status_desc`, '')) = 'วางแผน';";
            await command.ExecuteNonQueryAsync();

            command.CommandText = $@"
                DELETE FROM `{masterTable}`
                WHERE UPPER(TRIM(`status_code`)) = 'PLAN'
                   OR TRIM(`status_desc`) = 'วางแผน';";
            await command.ExecuteNonQueryAsync();
        }

        await RemovePlanningStatusAsync("project", "status", "project_status", true);
        await RemovePlanningStatusAsync("project_phase", "phase_status", "project_phase_status", true);
        await RemovePlanningStatusAsync("phase_assign", "work_status", "phase_assign_status", true);

        if (await TableExistsAsync("status_approval_requests"))
        {
            command.CommandText = @"
                UPDATE `status_approval_requests`
                SET `current_status` = CASE
                        WHEN `target_type` = 'PROJECT_PHASE' THEN 'กำลังดำเนินการ'
                        ELSE 'IN_PROGRESS'
                    END
                WHERE UPPER(TRIM(COALESCE(`current_status`, ''))) = 'PLAN'
                   OR TRIM(COALESCE(`current_status`, '')) = 'วางแผน';

                UPDATE `status_approval_requests`
                SET `requested_status` = CASE
                        WHEN `target_type` = 'PROJECT_PHASE' THEN 'กำลังดำเนินการ'
                        ELSE 'IN_PROGRESS'
                    END
                WHERE UPPER(TRIM(COALESCE(`requested_status`, ''))) = 'PLAN'
                   OR TRIM(COALESCE(`requested_status`, '')) = 'วางแผน';";
            await command.ExecuteNonQueryAsync();
        }

        async Task ImportLegacyStatusesAsync(
            string tableName,
            string legacyColumn,
            string masterTable,
            bool keepThaiDescriptionInLegacyColumn)
        {
            if (!await TableExistsAsync(tableName)) return;

            command.CommandText = $@"
                INSERT INTO `{masterTable}`
                    (`status_code`, `status_desc`, `sort_order`, `is_active`)
                SELECT LEFT(TRIM(src.`legacy_status`), 50), LEFT(TRIM(src.`legacy_status`), 100), 900, 1
                FROM (
                    SELECT DISTINCT `{legacyColumn}` AS `legacy_status`
                    FROM `{tableName}`
                    WHERE `{legacyColumn}` IS NOT NULL AND TRIM(`{legacyColumn}`) <> ''
                ) src
                WHERE NOT EXISTS (
                    SELECT 1
                    FROM `{masterTable}` status_master
                    WHERE UPPER(TRIM(status_master.`status_code`)) = UPPER(TRIM(src.`legacy_status`))
                       OR UPPER(TRIM(status_master.`status_desc`)) = UPPER(TRIM(src.`legacy_status`))
                );";
            await command.ExecuteNonQueryAsync();

            command.CommandText = $@"
                UPDATE `{tableName}` target
                INNER JOIN `{masterTable}` status_master
                    ON UPPER(TRIM(status_master.`status_code`)) = UPPER(TRIM(target.`{legacyColumn}`))
                    OR UPPER(TRIM(status_master.`status_desc`)) = UPPER(TRIM(target.`{legacyColumn}`))
                SET target.`status_id` = status_master.`status_id`,
                    target.`{legacyColumn}` = {(keepThaiDescriptionInLegacyColumn ? "status_master.`status_desc`" : "status_master.`status_code`")};";
            await command.ExecuteNonQueryAsync();
        }

        await ImportLegacyStatusesAsync("project", "status", "project_status", true);
        await ImportLegacyStatusesAsync("project_phase", "phase_status", "project_phase_status", true);
        await ImportLegacyStatusesAsync("phase_assign", "work_status", "phase_assign_status", true);

        async Task BackfillDefaultStatusAsync(
            string tableName,
            string legacyColumn,
            string masterTable,
            string defaultStatusCode,
            bool keepThaiDescriptionInLegacyColumn)
        {
            if (!await TableExistsAsync(tableName)) return;

            command.CommandText = $@"
                UPDATE `{tableName}` target
                INNER JOIN `{masterTable}` status_master
                    ON status_master.`status_code` = '{defaultStatusCode}'
                SET target.`status_id` = status_master.`status_id`,
                    target.`{legacyColumn}` = {(keepThaiDescriptionInLegacyColumn ? "status_master.`status_desc`" : "status_master.`status_code`")}
                WHERE target.`status_id` IS NULL;";
            await command.ExecuteNonQueryAsync();
        }

        await BackfillDefaultStatusAsync("project", "status", "project_status", "IN_PROGRESS", true);
        await BackfillDefaultStatusAsync("project_phase", "phase_status", "project_phase_status", "IN_PROGRESS", true);
        await BackfillDefaultStatusAsync("phase_assign", "work_status", "phase_assign_status", "IN_PROGRESS", true);

        // Requirement Board keeps draft project phases outside project_phase.
        // Normalize those drafts too so an import cannot reintroduce PLAN or an English code.
        if (await TableExistsAsync("requirement_card_phase_items"))
        {
            command.CommandText = @"
                UPDATE `requirement_card_phase_items` draft
                INNER JOIN `project_phase_status` in_progress
                    ON in_progress.`status_code` = 'IN_PROGRESS'
                SET draft.`phase_status` = in_progress.`status_desc`
                WHERE UPPER(TRIM(COALESCE(draft.`phase_status`, ''))) = 'PLAN'
                   OR TRIM(COALESCE(draft.`phase_status`, '')) = 'วางแผน'
                   OR TRIM(COALESCE(draft.`phase_status`, '')) = '';

                UPDATE `requirement_card_phase_items` draft
                INNER JOIN `project_phase_status` status_master
                    ON UPPER(TRIM(status_master.`status_code`)) = UPPER(TRIM(draft.`phase_status`))
                    OR UPPER(TRIM(status_master.`status_desc`)) = UPPER(TRIM(draft.`phase_status`))
                SET draft.`phase_status` = status_master.`status_desc`;";
            await command.ExecuteNonQueryAsync();
        }

        async Task EnsureIndexAsync(string tableName, string indexName)
        {
            if (!await TableExistsAsync(tableName)) return;
            command.CommandText = $@"
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.STATISTICS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = '{tableName}'
                  AND INDEX_NAME = '{indexName}';";
            if (Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0) return;
            command.CommandText = $"CREATE INDEX `{indexName}` ON `{tableName}` (`status_id`);";
            await command.ExecuteNonQueryAsync();
        }

        async Task EnsureForeignKeyAsync(string tableName, string masterTable, string constraintName)
        {
            if (!await TableExistsAsync(tableName)) return;
            command.CommandText = $@"
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS
                WHERE CONSTRAINT_SCHEMA = DATABASE()
                  AND TABLE_NAME = '{tableName}'
                  AND CONSTRAINT_NAME = '{constraintName}';";
            if (Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0) return;
            command.CommandText = $@"
                ALTER TABLE `{tableName}`
                ADD CONSTRAINT `{constraintName}` FOREIGN KEY (`status_id`)
                REFERENCES `{masterTable}` (`status_id`) ON DELETE RESTRICT ON UPDATE CASCADE;";
            await command.ExecuteNonQueryAsync();
        }

        await EnsureIndexAsync("project", "idx_project_status_id");
        await EnsureIndexAsync("project_phase", "idx_project_phase_status_id");
        await EnsureIndexAsync("phase_assign", "idx_phase_assign_status_id");
        await EnsureForeignKeyAsync("project", "project_status", "fk_project_status");
        await EnsureForeignKeyAsync("project_phase", "project_phase_status", "fk_project_phase_status");
        await EnsureForeignKeyAsync("phase_assign", "phase_assign_status", "fk_phase_assign_status");
    }
    finally
    {
        if (shouldClose) await connection.CloseAsync();
    }
}

static async Task EnsurePhaseAssignActualDateColumnsAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;
    if (shouldClose) await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'phase_assign';";
        var tableExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!tableExists) return;

        async Task<bool> EnsureColumnAsync(string columnName, string alterSql)
        {
            command.CommandText = $@"
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = 'phase_assign'
                  AND COLUMN_NAME = '{columnName}';";
            var exists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
            if (exists) return false;

            command.CommandText = alterSql;
            await command.ExecuteNonQueryAsync();
            return true;
        }

        var actualStartAdded = await EnsureColumnAsync("actual_start", @"
            ALTER TABLE `phase_assign`
            ADD COLUMN `actual_start` date NULL AFTER `plan_end`;");

        var actualEndAdded = await EnsureColumnAsync("actual_end", @"
            ALTER TABLE `phase_assign`
            ADD COLUMN `actual_end` date NULL AFTER `actual_start`;");

        // Backfill ครั้งเดียวเฉพาะตอนสร้างคอลัมน์ เพื่อไม่เขียนทับ Actual ของงานใหม่ทุกครั้งที่เปิดระบบ
        if (actualStartAdded)
        {
            command.CommandText = @"
                UPDATE `phase_assign`
                SET `actual_start` = `plan_start`;";
            await command.ExecuteNonQueryAsync();
        }

        if (actualEndAdded)
        {
            command.CommandText = @"
                UPDATE `phase_assign`
                SET `actual_end` = `plan_end`;";
            await command.ExecuteNonQueryAsync();
        }
    }
    finally
    {
        if (shouldClose) await connection.CloseAsync();
    }
}

static async Task EnsureProjectWarrantyDateColumnsAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;
    if (shouldClose) await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'project';";
        var tableExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!tableExists) return;

        async Task EnsureColumnAsync(string columnName, string alterSql)
        {
            command.CommandText = $@"
                SELECT COUNT(*)
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = 'project'
                  AND COLUMN_NAME = '{columnName}';";
            var exists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
            if (exists) return;

            command.CommandText = alterSql;
            await command.ExecuteNonQueryAsync();
        }

        await EnsureColumnAsync("warranty_start_date", @"
            ALTER TABLE `project`
            ADD COLUMN `warranty_start_date` date NULL AFTER `end_date`;");

        await EnsureColumnAsync("warranty_end_date", @"
            ALTER TABLE `project`
            ADD COLUMN `warranty_end_date` date NULL AFTER `warranty_start_date`;");
    }
    finally
    {
        if (shouldClose) await connection.CloseAsync();
    }
}

static async Task EnsureProjectTextColumnsAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;
    if (shouldClose) await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT COUNT(*)
            FROM INFORMATION_SCHEMA.TABLES
            WHERE TABLE_SCHEMA = DATABASE()
              AND TABLE_NAME = 'project';";
        var tableExists = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;
        if (!tableExists) return;

        foreach (var columnName in new[] { "link_name", "test_account" })
        {
            command.CommandText = @"
                SELECT DATA_TYPE
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_SCHEMA = DATABASE()
                  AND TABLE_NAME = 'project'
                  AND COLUMN_NAME = @columnName
                LIMIT 1;";
            var columnParameter = command.CreateParameter();
            columnParameter.ParameterName = "@columnName";
            columnParameter.Value = columnName;
            command.Parameters.Add(columnParameter);
            var dataType = Convert.ToString(await command.ExecuteScalarAsync());

            command.Parameters.Clear();

            if (string.IsNullOrWhiteSpace(dataType))
            {
                command.CommandText = $@"
                    ALTER TABLE `project`
                    ADD COLUMN `{columnName}` text NULL;";
                await command.ExecuteNonQueryAsync();
            }
            else if (!dataType.Equals("text", StringComparison.OrdinalIgnoreCase)
                     && !dataType.Equals("mediumtext", StringComparison.OrdinalIgnoreCase)
                     && !dataType.Equals("longtext", StringComparison.OrdinalIgnoreCase))
            {
                command.CommandText = $@"
                    ALTER TABLE `project`
                    MODIFY COLUMN `{columnName}` text NULL;";
                await command.ExecuteNonQueryAsync();
            }
        }
    }
    finally
    {
        if (shouldClose) await connection.CloseAsync();
    }
}

static async Task EnsureTestScenarioTypeColumnAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;
    if (shouldClose) await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT COUNT(*) FROM information_schema.columns
            WHERE table_schema = DATABASE()
              AND table_name = 'project_test_scenarios'
              AND column_name = 'scenario_type';";
        if (Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) == 0)
        {
            command.CommandText = @"
                ALTER TABLE `project_test_scenarios`
                ADD COLUMN `scenario_type` varchar(10) NOT NULL DEFAULT 'BA' AFTER `priority`;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            UPDATE `project_test_scenarios`
            SET `scenario_type` = 'BA'
            WHERE UPPER(TRIM(COALESCE(`scenario_type`, ''))) NOT IN ('BA', 'DEV');";
        await command.ExecuteNonQueryAsync();

        command.CommandText = @"
            ALTER TABLE `project_test_scenarios`
            ADD COLUMN IF NOT EXISTS `log_response` LONGTEXT NULL AFTER `remark`;";
        await command.ExecuteNonQueryAsync();
    }
    finally
    {
        if (shouldClose) await connection.CloseAsync();
    }
}

static async Task EnsureDevGitHistoryTablesAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();

        command.CommandText = @"
            SELECT COUNT(*)
            FROM information_schema.tables
            WHERE table_schema = DATABASE()
              AND table_name = 'ProjectIssues';";
        var hasProjectIssues = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;

        if (hasProjectIssues)
        {
            command.CommandText = @"
                CREATE TABLE IF NOT EXISTS `project_issue_git_histories` (
                  `id` int NOT NULL AUTO_INCREMENT,
                  `issue_id` int NOT NULL,
                  `git_type` varchar(10) NOT NULL,
                  `git_id` varchar(80) NOT NULL,
                  `entry_date` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
                  `created_by_emp_id` int NULL,
                  PRIMARY KEY (`id`),
                  KEY `IX_project_issue_git_histories_issue_id` (`issue_id`),
                  KEY `IX_project_issue_git_histories_entry_date` (`entry_date`),
                  KEY `IX_project_issue_git_histories_issue_id_entry_date` (`issue_id`, `entry_date`),
                  CONSTRAINT `FK_project_issue_git_histories_issue`
                    FOREIGN KEY (`issue_id`) REFERENCES `ProjectIssues` (`IssueId`)
                    ON DELETE CASCADE
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = @"
            SELECT COUNT(*)
            FROM information_schema.tables
            WHERE table_schema = DATABASE()
              AND table_name = 'project_support_order';";
        var hasSupportOrders = Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0;

        if (hasSupportOrders)
        {
            command.CommandText = @"
                CREATE TABLE IF NOT EXISTS `project_support_order_git_histories` (
                  `id` int NOT NULL AUTO_INCREMENT,
                  `order_id` int NOT NULL,
                  `git_type` varchar(10) NOT NULL,
                  `git_id` varchar(80) NOT NULL,
                  `entry_date` datetime NOT NULL DEFAULT CURRENT_TIMESTAMP,
                  `created_by_emp_id` int NULL,
                  PRIMARY KEY (`id`),
                  KEY `IX_project_support_order_git_histories_order_id` (`order_id`),
                  KEY `IX_project_support_order_git_histories_entry_date` (`entry_date`),
                  KEY `IX_project_support_order_git_histories_order_id_entry_date` (`order_id`, `entry_date`),
                  CONSTRAINT `FK_project_support_order_git_histories_order`
                    FOREIGN KEY (`order_id`) REFERENCES `project_support_order` (`order_id`)
                    ON DELETE CASCADE
                ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;";
            await command.ExecuteNonQueryAsync();
        }
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}

static async Task PrintStatusCleanupSummaryAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;

    if (shouldClose)
        await connection.OpenAsync();

    try
    {
        using var command = connection.CreateCommand();

        command.CommandText = @"
            SELECT
                (SELECT COUNT(*) FROM `ProjectIssues`
                 WHERE `IssueStatus` NOT IN ('OPEN', 'PASS', 'FAIL', 'REJECT')
                    OR `IssueStatus` IS NULL
                    OR `IssueStatus` = '') AS InvalidIssueStatus,
                (SELECT COUNT(*) FROM `ProjectIssues`
                 WHERE `DevStatus` NOT IN ('WIP', 'FIXED')
                    OR `DevStatus` IS NULL
                    OR `DevStatus` = '') AS InvalidIssueDevStatus,
                (SELECT COUNT(*) FROM `project_support_order`
                 WHERE `status` NOT IN ('OPEN', 'PASS', 'FAIL', 'REJECT')
                    OR `status` IS NULL
                    OR `status` = '') AS InvalidSupportStatus,
                (SELECT COUNT(*) FROM `project_support_order`
                 WHERE `dev_status` NOT IN ('WIP', 'FIXED')
                    OR `dev_status` IS NULL
                    OR `dev_status` = '') AS InvalidSupportDevStatus,
                (SELECT COUNT(*) FROM `project_support_order_status_histories`) AS SupportStatusHistoryRows,
                (SELECT COUNT(*) FROM `project_support_order` o
                 WHERE NOT EXISTS (
                    SELECT 1
                    FROM `project_support_order_status_histories` h
                    WHERE h.`order_id` = o.`order_id`
                 )) AS SupportOrdersWithoutHistory,
                (SELECT COUNT(*) FROM `ProjectIssues` i
                 WHERE NOT EXISTS (
                    SELECT 1
                    FROM `ProjectIssueStatusHistories` h
                    WHERE h.`IssueId` = i.`IssueId`
                 )) AS ProjectIssuesWithoutHistory,
                (SELECT COUNT(*) FROM `ProjectIssues`
                 WHERE `IssueStatus` = 'PASS'
                   AND `DevStatus` <> 'FIXED') AS ProjectIssuesPassDevNotFixed,
                (SELECT COUNT(*) FROM `ProjectIssues`
                 WHERE `IssueStatus` = 'FAIL'
                   AND `DevStatus` <> 'WIP') AS ProjectIssuesFailDevNotWip,
                (SELECT COUNT(*) FROM `project_support_order`
                 WHERE `status` = 'PASS'
                   AND `dev_status` <> 'FIXED') AS SupportOrdersPassDevNotFixed,
                (SELECT COUNT(*) FROM `project_support_order`
                 WHERE `status` = 'FAIL'
                   AND `dev_status` <> 'WIP') AS SupportOrdersFailDevNotWip,
                (SELECT COUNT(*) FROM `ProjectIssues` i
                 WHERE COALESCE(i.`ReopenCount`, 0) <> (
                    SELECT COUNT(*)
                    FROM `ProjectIssueStatusHistories` h
                    WHERE h.`IssueId` = i.`IssueId`
                      AND h.`NewStatus` = 'FAIL'
                 )) AS ProjectIssuesFailCountMismatch,
                (SELECT COUNT(*) FROM `project_support_order` o
                 WHERE COALESCE(o.`reopen_count`, 0) <> (
                    SELECT COUNT(*)
                    FROM `project_support_order_status_histories` h
                    WHERE h.`order_id` = o.`order_id`
                      AND h.`new_status` = 'FAIL'
                 )) AS SupportOrdersFailCountMismatch,
                (SELECT COUNT(*) FROM `ProjectIssues`
                 WHERE COALESCE(`IsReopen`, 0) <> CASE WHEN COALESCE(`ReopenCount`, 0) > 0 THEN 1 ELSE 0 END
                ) AS ProjectIssuesIsReopenMismatch,
                (SELECT COUNT(*) FROM `project_support_order`
                 WHERE COALESCE(`is_reopen`, 0) <> CASE WHEN COALESCE(`reopen_count`, 0) > 0 THEN 1 ELSE 0 END
                ) AS SupportOrdersIsReopenMismatch;";

        await using var reader = await command.ExecuteReaderAsync();
        if (await reader.ReadAsync())
        {
            Console.WriteLine($"Invalid ProjectIssues.IssueStatus: {reader.GetInt64(0)}");
            Console.WriteLine($"Invalid ProjectIssues.DevStatus: {reader.GetInt64(1)}");
            Console.WriteLine($"Invalid SupportOrders.Status: {reader.GetInt64(2)}");
            Console.WriteLine($"Invalid SupportOrders.DevStatus: {reader.GetInt64(3)}");
            Console.WriteLine($"SupportOrders status history rows: {reader.GetInt64(4)}");
            Console.WriteLine($"SupportOrders without status history: {reader.GetInt64(5)}");
            Console.WriteLine($"ProjectIssues without status history: {reader.GetInt64(6)}");
            Console.WriteLine($"ProjectIssues PASS but DevStatus not FIXED: {reader.GetInt64(7)}");
            Console.WriteLine($"ProjectIssues FAIL but DevStatus not WIP: {reader.GetInt64(8)}");
            Console.WriteLine($"SupportOrders PASS but DevStatus not FIXED: {reader.GetInt64(9)}");
            Console.WriteLine($"SupportOrders FAIL but DevStatus not WIP: {reader.GetInt64(10)}");
            Console.WriteLine($"ProjectIssues FAIL count mismatch: {reader.GetInt64(11)}");
            Console.WriteLine($"SupportOrders FAIL count mismatch: {reader.GetInt64(12)}");
            Console.WriteLine($"ProjectIssues IsReopen mismatch: {reader.GetInt64(13)}");
            Console.WriteLine($"SupportOrders IsReopen mismatch: {reader.GetInt64(14)}");
        }
    }
    finally
    {
        if (shouldClose)
            await connection.CloseAsync();
    }
}


static async Task EnsureProjectDetailColumnsAsync(IServiceProvider services)
{
    using var scope = services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var connection = db.Database.GetDbConnection();
    var shouldClose = connection.State != System.Data.ConnectionState.Open;
    if (shouldClose) await connection.OpenAsync();
    try
    {
        using var command = connection.CreateCommand();
        foreach (var column in new[] { "tor_detail", "extra_tor_detail", "production_installation_plan" })
        {
            command.CommandText = $"SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='project' AND COLUMN_NAME='{column}';";
            if (Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) == 0)
            {
                command.CommandText = $"ALTER TABLE `project` ADD COLUMN `{column}` longtext NULL;";
                await command.ExecuteNonQueryAsync();
            }
        }

        command.CommandText = "SELECT DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='phase_assign' AND COLUMN_NAME='role';";
        if (await command.ExecuteScalarAsync() is string roleType && !roleType.Equals("longtext", StringComparison.OrdinalIgnoreCase))
        {
            command.CommandText = "ALTER TABLE `phase_assign` MODIFY COLUMN `role` LONGTEXT NULL;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='phase_assign' AND COLUMN_NAME='work_type';";
        if (Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) == 0)
        {
            command.CommandText = "ALTER TABLE `phase_assign` ADD COLUMN `work_type` VARCHAR(20) NULL;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='phase_assign' AND COLUMN_NAME='work_detail';";
        if (Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) == 0)
        {
            command.CommandText = "ALTER TABLE `phase_assign` ADD COLUMN `work_detail` LONGTEXT NULL;";
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='phase_assign' AND COLUMN_NAME='role_formatting';";
        if (Convert.ToInt32(await command.ExecuteScalarAsync() ?? 0) > 0)
        {
            command.CommandText = """
                UPDATE `phase_assign` SET `work_detail` = CONCAT('PT-RICH-1:', `role_formatting`)
                WHERE `work_detail` IS NULL AND NULLIF(TRIM(`role_formatting`), '') IS NOT NULL;
                """;
            await command.ExecuteNonQueryAsync();
        }

        command.CommandText = """
            UPDATE `phase_assign` SET `work_detail` = `role`
            WHERE `work_detail` IS NULL AND (LOCATE(CHAR(10), `role`) > 0 OR LOCATE(CHAR(13), `role`) > 0);
            """;
        await command.ExecuteNonQueryAsync();
    }
    finally { if (shouldClose) await connection.CloseAsync(); }
}
