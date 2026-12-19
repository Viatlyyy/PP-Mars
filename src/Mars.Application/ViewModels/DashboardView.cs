namespace Mars.Application.ViewModels;

public sealed record DashboardView(DashboardPage? Data, string? Month, string? Error, string Title)
{
    public Mars.Application.Operations.BackupStatusSnapshot? Backup { get; init; }
    public string Scope { get; init; } = "";
}
public sealed record HelpPage(string Role, string RoleName, string Scope, string? Contact, string Version);
