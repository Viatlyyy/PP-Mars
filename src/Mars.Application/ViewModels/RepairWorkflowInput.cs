using System.Globalization;
using Mars.Library.Model;

namespace Mars.Application.ViewModels;

public enum RepairAction { Assign, Deadline, Priority, Description, Category, Start, Wait, Resume, Cancel }

public abstract class RepairWorkflowInput
{
    public uint? Version { get; set; }
    public Guid CommandId { get; set; }
}

public sealed class RepairAssignmentInput : RepairWorkflowInput
{
    public long? AssigneeId { get; set; }
    public string? Deadline { get; set; }
    public string? AssignmentReason { get; set; }
    public string? DeadlineReason { get; set; }
}

public sealed class RepairDeadlineInput : RepairWorkflowInput
{
    public string? Deadline { get; set; }
    public string? DeadlineReason { get; set; }
}

public sealed class RepairPriorityInput : RepairWorkflowInput
{
    public RepairPriority? Priority { get; set; }
    public string? Reason { get; set; }
}

public sealed class RepairDescriptionInput : RepairWorkflowInput
{
    public string? Subject { get; set; }
    public string? Description { get; set; }
}

public sealed class RepairCategoryInput : RepairWorkflowInput
{
    public long? CategoryId { get; set; }
    public string? CategoryNotes { get; set; }
    public string? Reason { get; set; }
}

public class RepairStartInput : RepairWorkflowInput
{
    public long? ActualAssigneeId { get; set; }
    public string? ActingReason { get; set; }
    public string? DifferenceReason { get; set; }
}

public sealed class RepairWaitInput : RepairStartInput
{
    public WaitingReason? WaitingReason { get; set; }
    public string? Explanation { get; set; }
}

public sealed class RepairResumeInput : RepairStartInput
{
    public string? Explanation { get; set; }
}

public sealed class RepairCancelInput : RepairWorkflowInput
{
    public string? Reason { get; set; }
}

public static class RepairWorkflowText
{
    public static string Route(RepairAction action) => action.ToString().ToLowerInvariant();

    public static bool TryAction(string? key, out RepairAction action)
    {
        foreach (var candidate in Enum.GetValues<RepairAction>())
        {
            if (!string.Equals(Route(candidate), key, StringComparison.Ordinal)) continue;
            action = candidate;
            return true;
        }
        action = default;
        return false;
    }

    public static string Action(RepairAction action) => action switch
    {
        RepairAction.Assign => "Назначить или изменить назначение",
        RepairAction.Deadline => "Установить или перенести срок",
        RepairAction.Priority => "Изменить приоритет",
        RepairAction.Description => "Редактировать тему и описание",
        RepairAction.Category => "Подтвердить или изменить категорию",
        RepairAction.Start => "Начать работу",
        RepairAction.Wait => "Перевести в ожидание",
        RepairAction.Resume => "Возобновить работу",
        RepairAction.Cancel => "Отменить заявку",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    public static string Waiting(WaitingReason? reason) => reason switch
    {
        WaitingReason.Parts => "Запчасти", WaitingReason.ExternalWork => "Внешние работы",
        WaitingReason.Approval => "Согласование", WaitingReason.EquipmentAccess => "Доступ к оборудованию",
        WaitingReason.Other => "Другое", _ => "Причина не указана"
    };

    public static string LocalDeadline(DateTime? time) => time is { } at
        ? TimeZoneInfo.ConvertTimeFromUtc(at, EquipmentText.Moscow)
            .ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture)
        : "";

    public static string Duration(TimeSpan value)
    {
        var minutes = (long)Math.Max(0, value.TotalMinutes);
        if (minutes < 1) return "меньше минуты";
        return minutes < 60 ? $"{minutes} мин" : $"{minutes / 60} ч {minutes % 60} мин";
    }
}

public sealed record RepairWaitPeriod(long Id, WaitingReason? Reason, string? Explanation, DateTime Started,
    DateTime? Finished, TimeSpan Duration);
public sealed record RepairEpisode(int Number, DateTime Started, DateTime? Finished, string? Outcome,
    IReadOnlyList<string> Participants, IReadOnlyList<RepairWaitPeriod> Periods, int WaitPages)
{
    public IReadOnlyList<string> Assignments { get; init; } = [];
}
public sealed record RepairWorkflowState(IReadOnlyList<RepairAction> Actions, RepairAction? Primary,
    IReadOnlyList<string> StartBlockers, int? Episode, RepairWaitPeriod? CurrentWait, string? CategoryNotes,
    bool CategoryInactive, RepairEpisode? SelectedEpisode, int EpisodePage, int EpisodePages, string Tab)
{
    public string? CategoryConfirmer { get; init; }
    public string? CategoryCode { get; init; }
    public int WaitPage { get; init; } = 1;
}
public sealed record RepairWorkflowForm(RepairAction Action, RepairWorkflowInput Input, IReadOnlyList<RepairOption> People,
    IReadOnlyList<RepairOption> Categories, long? Assigned, bool CanDelegate, bool RequiresDelegation,
    bool HasEpisode, bool Conflict, string StatusUrl, string CommandUrl, long ActorId)
{
    public long? OtherCategoryId { get; init; }
    public bool CanSubmit { get; init; } = true;
}
