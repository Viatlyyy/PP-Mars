using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using Mars.Library;
using Mars.Application.Auth;
using Mars.Application.Dashboard;
using Mars.Application.Operations;
using Mars.Application.MaintenanceRegistry;
using Mars.Application.EquipmentRegistry;
using Mars.Application.Files;
using Mars.Application.RepairRegistry;
using Mars.Application.Reports;
using Mars.Application.Notifications;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

#if DEBUG
if (args.FirstOrDefault() == "prepare-demo")
{
    Environment.ExitCode = await PresentationSetup.RunAsync(args);
    return;
}
#endif

var bootstrap = args.FirstOrDefault() == "bootstrap-admin";
var builder = WebApplication.CreateBuilder(bootstrap ? [] : args);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<RequestCorrelation>();
builder.Services.AddScoped<CurrentAccount>();
builder.Services.AddScoped<AccountAccessReader>();
builder.Services.AddScoped<AccountTransactions>();
builder.Services.AddScoped<AccountSessions>();
builder.Services.AddScoped<AccountService>();
builder.Services.AddScoped<MarsCookieEvents>();
builder.Services.AddScoped<AdministratorBootstrap>();
builder.Services.AddScoped<AdminQueries>();
builder.Services.AddScoped<AdminCommands>();
builder.Services.AddScoped<EquipmentQueries>();
builder.Services.AddScoped<EquipmentCommands>();
builder.Services.AddScoped<EquipmentTransactions>();
builder.Services.AddScoped<EquipmentProof>();
builder.Services.AddScoped<EquipmentDocuments>();
builder.Services.AddScoped<RepairQueries>();
builder.Services.AddScoped<DashboardQueries>();
builder.Services.AddScoped<ReportQueries>();
builder.Services.AddOptions<ReportStorageOptions>().BindConfiguration("Reports:Storage")
    .Validate(options => options.SnapshotMiB is >= 1 and <= 128 && options.TotalMiB >= options.SnapshotMiB &&
        options.TotalMiB <= 512 && options.PerAccount is >= 1 and <= 12 && options.ParallelGenerations is >= 1 and <= 8,
        "Report storage limits are invalid.")
    .ValidateOnStart();
builder.Services.AddSingleton<ReportSnapshotStore>();
builder.Services.AddHostedService<ReportSnapshotCleanupService>();
builder.Services.AddNotifications();
builder.Services.AddSingleton<BackupStatusReader>();
builder.Services.AddScoped<RepairCommands>();
builder.Services.AddScoped<RepairWorkflowQueries>();
builder.Services.AddScoped<RepairWorkflowCommands>();
builder.Services.AddScoped<RepairResultCommands>();
builder.Services.AddScoped<RepairCommentCommands>();
builder.Services.AddScoped<RepairDiscussionQueries>();
builder.Services.AddScoped<RepairEventFiles>();
builder.Services.AddScoped<MaintenanceTransactions>();
builder.Services.AddScoped<MaintenanceFiles>();
builder.Services.AddScoped<MaintenanceDiscussion>();
builder.Services.AddScoped<MaintenanceDiscussionCommands>();
builder.Services.AddScoped<MaintenanceQueries>();
builder.Services.AddScoped<MaintenancePlanningCommands>();
builder.Services.AddScoped<MaintenancePlanningProofs>();
builder.Services.AddScoped<MaintenanceTemplateCommands>();
builder.Services.AddScoped<MaintenanceExecutionCommands>();
builder.Services.AddScoped<MaintenanceRepairOrigins>();
builder.Services.AddSingleton<PrivateFiles>();
builder.Services.AddHostedService<PrivateFileCleanupService>();
builder.Services.AddSingleton<DummyPasswordCheck>();
builder.Services.AddSingleton<LoginRateLimiter>();
var connection = builder.Configuration.GetConnectionString("Mars");
if (string.IsNullOrWhiteSpace(connection))
{
    StopStartup("Не задана строка подключения к базе данных. Укажите ConnectionStrings:Mars в секретах пользователя или ConnectionStrings__Mars в переменных среды.");
    return;
}
builder.Services.AddMarsData(connection);
builder.Services.Configure<IdentityOptions>(options =>
{
    options.Password.RequiredLength = 12;
    options.Password.RequiredUniqueChars = 1;
    options.Password.RequireDigit = false;
    options.Password.RequireLowercase = false;
    options.Password.RequireUppercase = false;
    options.Password.RequireNonAlphanumeric = false;
});
builder.Services.AddControllersWithViews(options => options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()));
builder.Services.AddAuthorization(MarsPolicies.Configure);
builder.Services.AddAntiforgery(options =>
{
    options.Cookie.Name = "__Host-mars-csrf";
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.Path = "/";
    options.HeaderName = "X-CSRF-TOKEN";
});
builder.Services.Configure<CookieTempDataProviderOptions>(options =>
{
    options.Cookie.Name = "__Host-mars-feedback";
    options.Cookie.Path = "/";
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.SameSite = SameSiteMode.Lax;
});

var keyDirectory = builder.Configuration["Auth:KeyDirectory"] ??
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mars", "keys");
if (!Path.IsPathFullyQualified(keyDirectory))
    throw new InvalidOperationException("Auth:KeyDirectory must be an absolute path.");
var protection = builder.Services.AddDataProtection().SetApplicationName("Mars.Equipment")
    .PersistKeysToFileSystem(new DirectoryInfo(keyDirectory));
if (OperatingSystem.IsWindows())
    protection.ProtectKeysWithDpapi();

builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.Name = "__Host-mars";
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.Path = "/";
    options.LoginPath = "/account/login";
    options.AccessDeniedPath = "/account/access-denied";
    options.ReturnUrlParameter = "ReturnUrl";
    options.ExpireTimeSpan = AccountSessions.MaximumAge;
    options.SlidingExpiration = false;
    options.EventsType = typeof(MarsCookieEvents);
});
builder.Services.AddOptions<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme)
    .Configure<TimeProvider>((options, time) => options.TimeProvider = time);

var proxyAddresses = builder.Configuration.GetSection("Auth:TrustedProxies").Get<string[]>() ?? [];
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = proxyAddresses.Length == 0
        ? ForwardedHeaders.None
        : ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
    options.RequireHeaderSymmetry = true;
    options.KnownProxies.Clear();
    options.KnownNetworks.Clear();
    foreach (var address in proxyAddresses)
        options.KnownProxies.Add(IPAddress.Parse(address));
});

builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.None);
builder.Logging.AddFilter("Npgsql", LogLevel.None);
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware", LogLevel.None);

var app = builder.Build();
var databaseError = await DatabaseStartup.CheckAsync(app.Services, bootstrap);
if (databaseError is not null)
{
    StopStartup(databaseError);
    await app.DisposeAsync();
    return;
}

if (bootstrap)
{
    Environment.ExitCode = await AdministratorBootstrap.RunCliAsync(app.Services, args);
    return;
}

app.Services.GetRequiredService<PrivateFiles>().ConfigureMultipartTemp();

if (proxyAddresses.Length > 0 && !builder.Configuration.GetValue<bool>("ForwardedHeaders_Enabled"))
    app.UseForwardedHeaders();

app.Use(async (context, next) =>
{
    var correlation = context.RequestServices.GetRequiredService<RequestCorrelation>().Id.ToString("N");
    context.Response.Headers["X-Correlation-Id"] = correlation;
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers["Referrer-Policy"] = context.Request.Path.StartsWithSegments("/reports") ? "no-referrer" : "same-origin";
    context.Response.Headers.ContentSecurityPolicy =
        "default-src 'self'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'; object-src 'none'";
    await next(context);
});

app.UseExceptionHandler(branch => branch.Run(async context =>
{
    var exception = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    var correlation = context.RequestServices.GetRequiredService<RequestCorrelation>().Id.ToString("N");
    var isDatabaseError = exception is NpgsqlException or DbUpdateException ||
                          exception?.GetBaseException() is NpgsqlException;
    context.Response.Headers["X-Correlation-Id"] = correlation;
    app.Logger.LogError("Request {Correlation} failed ({ErrorType}).", correlation, exception?.GetType().Name);
    await WriteErrorAsync(context, isDatabaseError ? 503 : 500, "Сервис временно недоступен",
        $"Попробуйте ещё раз позже. Код обращения {correlation}.");
}));

if (!app.Environment.IsDevelopment())
    app.UseHsts();
app.UseHttpsRedirection();
app.Use(async (context, next) =>
{
    if (!context.Request.IsHttps)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    await next(context);
});
app.UseStaticFiles();
app.UseRouting();

app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (context.GetEndpoint()?.Metadata.GetMetadata<LimitLoginAttribute>() is not null)
    {
        var rate = context.RequestServices.GetRequiredService<LoginRateLimiter>().Acquire(context.Connection.RemoteIpAddress);
        if (!rate.Allowed)
        {
            if (rate.Audit)
            {
                try
                {
                    await context.RequestServices.GetRequiredService<AccountService>().RecordRateLimitAsync(context.RequestAborted);
                }
                catch (Exception error) when (error is NpgsqlException or DbUpdateException)
                {
                    app.Logger.LogWarning("Could not audit a login rate limit ({ErrorType}).", error.GetType().Name);
                }
            }
            context.Response.Headers.RetryAfter = rate.RetryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await WriteErrorAsync(context, StatusCodes.Status429TooManyRequests, "Слишком много попыток входа",
                "Подождите минуту и попробуйте ещё раз.");
            return;
        }
    }
    await next(context);
});

app.UseAuthentication();
app.Use(async (context, next) =>
{
    var endpoint = context.GetEndpoint();
    var account = context.RequestServices.GetRequiredService<CurrentAccount>().Value;
    if (account is null && context.Request.Cookies.ContainsKey("__Host-mars") && !context.Response.Headers.ContainsKey("Set-Cookie"))
        await context.SignOutAsync(IdentityConstants.ApplicationScheme);

    if (account?.MustChangePassword == true &&
        endpoint?.Metadata.GetMetadata<AllowDuringPasswordChangeAttribute>() is null &&
        endpoint?.Metadata.GetMetadata<IAllowAnonymous>() is null)
    {
        if (BrowserRequests.IsBackground(context.Request))
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
        else
            context.Response.Redirect(context.Request.PathBase + "/account/change-password");
        return;
    }
    await next(context);
});
app.UseAuthorization();
app.MapControllers();

if (OperatingSystem.IsWindows() && app.Environment.IsDevelopment() &&
    app.Configuration.GetValue<bool>("Development:OpenBrowserOnStart"))
{
    app.Lifetime.ApplicationStarted.Register(() => OpenLocalLoginPage(app));
}

await app.RunAsync();

static void StopStartup(string message)
{
    Console.Error.WriteLine(message);
    Debug.WriteLine(message);
    Environment.ExitCode = 1;
}

static void OpenLocalLoginPage(WebApplication app)
{
    var endpoint = app.Urls
        .Select(address => Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri : null)
        .FirstOrDefault(uri => uri is { IsLoopback: true } && uri.Scheme == Uri.UriSchemeHttps);
    if (endpoint is null)
        return;

    var loginUrl = new Uri(endpoint, "/account/login");
    try
    {
        using var browser = Process.Start(new ProcessStartInfo(loginUrl.AbsoluteUri) { UseShellExecute = true });
    }
    catch (Win32Exception error)
    {
        app.Logger.LogWarning("Could not open {LoginUrl} in the default browser (Windows error {ErrorCode}).",
            loginUrl, error.NativeErrorCode);
    }
}

static Task WriteErrorAsync(HttpContext context, int status, string title, string message)
{
    context.Response.StatusCode = status;
    context.Response.Headers.CacheControl = "no-store";
    if (BrowserRequests.IsBackground(context.Request))
        return Task.CompletedTask;

    var pathBase = WebUtility.HtmlEncode(context.Request.PathBase.ToUriComponent());
    var safeTitle = WebUtility.HtmlEncode(title);
    var safeMessage = WebUtility.HtmlEncode(message);
    context.Response.ContentType = "text/html; charset=utf-8";
    return context.Response.WriteAsync($"""
        <!doctype html><html lang="ru"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <title>{safeTitle} — МАРС</title><link rel="stylesheet" href="{pathBase}/css/site.css">
        <script src="{pathBase}/js/scroll.js" defer></script>
        <link rel="icon" href="{pathBase}/img/favicon.svg" type="image/svg+xml"></head>
        <body><main class="auth-card service-error page-enter"><h1>{safeTitle}</h1>
        <p>{safeMessage}</p><p class="auth-links"><a href="{pathBase}/account/login">На страницу входа</a></p></main></body></html>
        """);
}

public partial class Program;
