using Mars.Library;
using Mars.Library.Model;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.Auth;

public sealed class DummyPasswordCheck
{
    private readonly Employee dummy = new() { FullName = "Dummy" };
    private readonly PasswordHasher<Employee> hasher = new();
    private readonly string hash;

    public DummyPasswordCheck() => hash = hasher.HashPassword(dummy, Guid.NewGuid().ToString("N"));

    public void Check(string password) => hasher.VerifyHashedPassword(dummy, hash, password);
}

public enum PasswordChangeResult { Succeeded, Denied, SessionExpired }

public sealed class AccountService(MarsDbContext db, UserManager<Employee> users, SignInManager<Employee> signIn,
    AccountAccessReader accessReader, AccountSessions sessions, AccountTransactions transactions,
    DummyPasswordCheck dummy, TimeProvider time, RequestCorrelation correlation)
{
    public Task<LoginSession?> LogInAsync(string? login, string? password, CancellationToken cancellation) =>
        transactions.RunAsync<LoginSession?>(async () =>
        {
            if (login is null || password is null)
            {
                transactions.Audit("Login", "Denied", correlation.Id);
                return null;
            }

            var normalized = users.NormalizeName(login);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT id FROM mars.users WHERE normalized_user_name = {normalized} FOR UPDATE", cancellation);
            var user = await users.FindByNameAsync(login);
            var access = user is null ? null : await accessReader.ReadAsync(user.Id, cancellation);
            if (user is null || access is null || await users.IsLockedOutAsync(user) ||
                string.IsNullOrEmpty(user.PasswordHash))
            {
                dummy.Check(password);
                transactions.Audit("Login", "Denied", correlation.Id, user);
                return null;
            }

            var result = await signIn.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);
            if (!result.Succeeded)
            {
                transactions.Audit("Login", "Denied", correlation.Id, user);
                if (result.IsLockedOut)
                    transactions.Audit("Lockout", "Succeeded", correlation.Id, user);
                return null;
            }

            var now = time.GetUtcNow();
            user.LastSuccessfulLoginAt = now.UtcDateTime;
            var session = await sessions.CreateAsync(access with { Stamp = user.SecurityStamp }, now, cancellation);
            transactions.Audit("Login", "Succeeded", correlation.Id, user);
            return session;
        }, cancellation);

    public Task<PasswordChangeResult> ChangePasswordAsync(AccountAccess signedIn, string key, long started,
        string currentPassword, string newPassword, CancellationToken cancellation) =>
        transactions.RunAsync(async () =>
        {
            await transactions.LockUserAsync(signedIn.Id, cancellation);
            var access = await accessReader.ReadAsync(signedIn.Id, cancellation);
            if (access is null || access.Stamp != signedIn.Stamp || access.ScopeFingerprint() != signedIn.ScopeFingerprint() ||
                !await sessions.ValidateAsync(signedIn.Id, key, started, time.GetUtcNow(), false, cancellation))
                return PasswordChangeResult.SessionExpired;

            var employee = await users.FindByIdAsync(signedIn.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (employee is null)
                return PasswordChangeResult.SessionExpired;

            employee.MustChangePassword = false;
            var result = await users.ChangePasswordAsync(employee, currentPassword, newPassword);
            if (!result.Succeeded)
            {
                db.ChangeTracker.Clear();
                transactions.Audit("ChangePassword", "Denied", correlation.Id, employee);
                return PasswordChangeResult.Denied;
            }

            await sessions.RevokeAsync(employee.Id, null, cancellation);
            transactions.Audit("ChangePassword", "Succeeded", correlation.Id, employee);
            return PasswordChangeResult.Succeeded;
        }, cancellation);

    public Task<bool> LogOutAsync(AccountAccess account, string key, CancellationToken cancellation) =>
        transactions.RunAsync(async () =>
        {
            await transactions.LockUserAsync(account.Id, cancellation);
            if (await sessions.RevokeAsync(account.Id, key, cancellation) != 0)
                transactions.Audit("Logout", "Succeeded", correlation.Id, account.Id, account.FullName);
            return true;
        }, cancellation);

    public async Task RecordRateLimitAsync(CancellationToken cancellation)
    {
        transactions.Audit("Login", "RateLimited", correlation.Id);
        await db.SaveChangesAsync(cancellation);
    }
}
