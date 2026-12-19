using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.ViewModels;

namespace Mars.Application.RepairRegistry;

internal static class RepairResultRules
{
    public static bool CanReplay(AccountAccess account, RepairRequest repair, RepairResultAction action) =>
        account.ReadRepair(repair) && action switch
        {
            RepairResultAction.Submit => RepairWorkflowRules.Worker(account, repair),
            RepairResultAction.Accept or RepairResultAction.Return =>
                RepairWorkflowRules.IsCoordinator(account) || RepairWorkflowRules.Author(account, repair),
            RepairResultAction.Reopen => RepairWorkflowRules.IsCoordinator(account),
            _ => false
        };

    public static bool CanApply(AccountAccess account, RepairRequest repair, RepairResultAction action, bool independent) =>
        CanReplay(account, repair, action) && action switch
        {
            RepairResultAction.Submit => repair.Status is RepairStatus.InProgress or RepairStatus.Waiting,
            RepairResultAction.Accept or RepairResultAction.Return => independent && repair.Status == RepairStatus.Completed,
            RepairResultAction.Reopen => repair.Status == RepairStatus.Closed,
            _ => false
        };
}
