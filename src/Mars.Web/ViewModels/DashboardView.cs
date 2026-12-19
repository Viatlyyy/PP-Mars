namespace Mars.Web.ViewModels;

public sealed record DashboardView(DashboardPage? Data, string? Month, string? Error, string Title)
{
    public Mars.Web.Operations.BackupStatusSnapshot? Backup { get; init; }
    public string Scope { get; init; } = "";
}
public sealed record HelpPage(string Role, string RoleName, string Scope, string? Contact, string Version);
