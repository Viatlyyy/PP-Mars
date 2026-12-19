using System.Globalization;
using System.Security.Claims;
using Mars.Library;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.Auth;

[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class AllowDuringPasswordChangeAttribute : Attribute;

[AttributeUsage(AttributeTargets.Method)]
public sealed class SessionActivityAttribute : Attribute;

public static class BrowserRequests
{
    public static bool IsBackground(HttpRequest request) =>
        request.Headers["X-Requested-With"] == "XMLHttpRequest" ||
        (request.Headers.ContainsKey("Sec-Fetch-Mode") && request.Headers["Sec-Fetch-Mode"] != "navigate") ||
        request.GetTypedHeaders().Accept?.Any(value => value.MediaType.Value == "application/json") == true;

    public static bool IsUserNavigation(HttpRequest request) =>
        HttpMethods.IsGet(request.Method) &&
        request.HttpContext.GetEndpoint()?.Metadata.GetMetadata<SessionActivityAttribute>() is not null &&
        request.Headers["Sec-Fetch-Mode"] == "navigate" && request.Headers["Sec-Fetch-Dest"] == "document" &&
        request.Headers["Sec-Fetch-User"] == "?1" &&
        (request.Headers["Sec-Fetch-Site"] == "same-origin" || request.Headers["Sec-Fetch-Site"] == "none");
}

public sealed record LoginSession(AccountAccess Access, string Key, DateTimeOffset Started)
{
    public AuthenticationProperties Ticket() => new(new Dictionary<string, string?>
    {
        ["session"] = Key,
        ["started"] = AccountSessions.Format(Started.UtcTicks),
        ["stamp"] = Access.Stamp,
        ["scope"] = Access.ScopeFingerprint()
    })
    {
        IssuedUtc = Started,
        ExpiresUtc = CookieEnvelopeExpiry(),
        AllowRefresh = false
    };

    private DateTimeOffset CookieEnvelopeExpiry()
    {
        var exact = Started + AccountSessions.MaximumAge;
        var fraction = exact.Ticks % TimeSpan.TicksPerSecond;
        return fraction == 0 ? exact : exact.AddTicks(TimeSpan.TicksPerSecond - fraction);
    }
}

public sealed class AccountSessions(MarsDbContext db)
{
    public const string Provider = "Mars.Session";
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan MaximumAge = TimeSpan.FromHours(8);

    public static string Format(long ticks) => ticks.ToString("D19", CultureInfo.InvariantCulture);
    public static bool Parse(string? value, out long ticks) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ticks);

    public async Task<LoginSession> CreateAsync(AccountAccess account, DateTimeOffset now, CancellationToken cancellation)
    {
        var cutoff = Format((now - IdleTimeout).UtcTicks);
        await db.UserTokens.Where(token => token.UserId == account.Id && token.LoginProvider == Provider &&
            string.Compare(token.Value, cutoff) <= 0).ExecuteDeleteAsync(cancellation);
        var key = Guid.NewGuid().ToString("N");
        db.UserTokens.Add(new IdentityUserToken<long>
        {
            UserId = account.Id, LoginProvider = Provider, Name = key, Value = Format(now.UtcTicks)
        });
        return new(account, key, now);
    }

    public async Task<bool> ValidateAsync(long id, string key, long started, DateTimeOffset now,
        bool activity, CancellationToken cancellation)
    {
        if (started > now.UtcTicks || now.UtcTicks - started >= MaximumAge.Ticks)
            return false;

        var token = db.UserTokens.Where(row => row.UserId == id && row.LoginProvider == Provider && row.Name == key);
        var last = await token.Select(row => row.Value).SingleOrDefaultAsync(cancellation);
        if (!Parse(last, out var ticks) || ticks < started || now.UtcTicks - ticks >= IdleTimeout.Ticks)
            return false;

        if (activity && now.UtcTicks > ticks)
        {
            var current = Format(now.UtcTicks);
            var changed = await token.Where(row => string.Compare(row.Value, current) < 0)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Value, current), cancellation);
            if (changed == 0)
                return await token.AnyAsync(cancellation);
        }
        return true;
    }

    public Task<int> RevokeAsync(long id, string? key, CancellationToken cancellation) =>
        db.UserTokens.Where(row => row.UserId == id && row.LoginProvider == Provider &&
            (key == null || row.Name == key)).ExecuteDeleteAsync(cancellation);

    public Task<int> RevokeAsync(long[] ids, CancellationToken cancellation) =>
        db.UserTokens.Where(row => ids.Contains(row.UserId) && row.LoginProvider == Provider)
            .ExecuteDeleteAsync(cancellation);
}

public sealed class MarsCookieEvents(AccountAccessReader accounts, AccountSessions sessions,
    AccountTransactions transactions, RequestCorrelation correlation, CurrentAccount current, TimeProvider time)
    : CookieAuthenticationEvents
{
    public override async Task ValidatePrincipal(CookieValidatePrincipalContext context)
    {
        var now = time.GetUtcNow();
        var cancellation = context.HttpContext.RequestAborted;
        var properties = context.Properties;
        var key = properties.GetString("session");
        if (!long.TryParse(context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ||
            key is null || !AccountSessions.Parse(properties.GetString("started"), out var started) ||
            started > now.UtcTicks || now.UtcTicks - started >= AccountSessions.MaximumAge.Ticks)
        {
            await RejectAsync(context);
            return;
        }

        var access = await accounts.ReadAsync(id, cancellation);
        if (access is null || access.Stamp != properties.GetString("stamp") ||
            access.ScopeFingerprint() != properties.GetString("scope"))
        {
            await transactions.RunAsync(async () =>
            {
                if (await sessions.RevokeAsync(id, key, cancellation) != 0)
                    transactions.Audit("SessionRevoked", "Succeeded", correlation.Id, id,
                        access?.FullName ?? context.Principal?.Identity?.Name);
                return true;
            }, cancellation);
            await RejectAsync(context);
            return;
        }

        if (!await sessions.ValidateAsync(id, key, started, now,
                BrowserRequests.IsUserNavigation(context.Request) &&
                (!access.MustChangePassword || context.HttpContext.GetEndpoint()?.Metadata
                    .GetMetadata<AllowDuringPasswordChangeAttribute>() is not null), cancellation))
        {
            await RejectAsync(context);
            return;
        }

        current.Value = access;
        context.ReplacePrincipal(access.Principal());
    }

    public override Task RedirectToLogin(RedirectContext<CookieAuthenticationOptions> context) =>
        RedirectAsync(context, StatusCodes.Status401Unauthorized);

    public override Task RedirectToAccessDenied(RedirectContext<CookieAuthenticationOptions> context) =>
        context.Request.Path.StartsWithSegments("/requests")
            ? DeniedAsync(context) : RedirectAsync(context, StatusCodes.Status403Forbidden);

    private static Task DeniedAsync(RedirectContext<CookieAuthenticationOptions> context)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }

    private static Task RejectAsync(CookieValidatePrincipalContext context)
    {
        context.RejectPrincipal();
        return context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
    }

    private static Task RedirectAsync(RedirectContext<CookieAuthenticationOptions> context, int status)
    {
        if (BrowserRequests.IsBackground(context.Request))
            context.Response.StatusCode = status;
        else
            context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    }
}
