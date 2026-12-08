namespace Projector.Domain.Bookings;

/// <summary>One week of booked hours and notes for a project role (scheduler mode).</summary>
public sealed class RoleHoursBucket
{
    public required string WeekStart { get; init; }

    /// <summary>D = daily (seven minute values), W = weekly total.</summary>
    public required string SchedulingMode { get; init; }

    public int? WeeklyMinutes { get; init; }

    /// <summary>Sunday first when SchedulingMode is D. Null for weekly.</summary>
    public IReadOnlyList<int>? DailyMinutes { get; init; }

    /// <summary>Seven note strings, Sunday first. Null when notes are not being written.</summary>
    public IReadOnlyList<string>? Notes { get; init; }
}

/// <summary>Current booked week on a role, from PwsGetResourceSchedulingRoleData.</summary>
public sealed class RoleWeekState
{
    public required string WeekStart { get; init; }

    public string? SchedulingMode { get; init; }

    public int WeeklyMinutes { get; init; }

    public IReadOnlyList<int> DailyMinutes { get; init; } = [0, 0, 0, 0, 0, 0, 0];

    public IReadOnlyList<string> Notes { get; init; } = ["", "", "", "", "", "", ""];
}

public sealed class RoleScheduleState
{
    public required string RoleUid { get; init; }

    public string? RoleName { get; init; }

    public string? ResourceId { get; init; }

    public string? ResourceUid { get; init; }

    public string? DisplayName { get; init; }

    public string? Email { get; init; }

    public IReadOnlyList<RoleWeekState> Weeks { get; init; } = [];
}

public sealed class SaveProjectRoleRequest
{
    public required string ProjectCode { get; init; }

    public required string RoleName { get; init; }

    /// <summary>ResourceReferenceSystemId when known; else ResourceUid.</summary>
    public string? ResourceReferenceSystemId { get; init; }

    public string? ResourceUid { get; init; }

    public string DefaultSchedulingMode { get; init; } = "W";
}

public sealed class SaveProjectRoleResult
{
    public required string RoleUid { get; init; }

    public string? RoleName { get; init; }
}

/// <summary>A new task in a project's task plan (PwsSaveProjectTask, insert only).</summary>
public sealed class SaveProjectTaskRequest
{
    public required string ProjectCode { get; init; }

    public required string TaskName { get; init; }

    public required string TaskTypeUid { get; init; }

    /// <summary>
    /// The task's WBS code, e.g. "32" or "4.3": the next code at that level when it is known, as in Projector's own
    /// examples; null = left to Projector. Right after the save Projector shows no WBS code and no planned dates; its
    /// background plan recalculation fills both a few minutes later (seen 2026-12-08).
    /// </summary>
    public string? FullWbsCode { get; init; }

    /// <summary>yyyy-MM-dd for planned start and end (duration 0): the plan start date, as on existing tasks without
    /// predecessors.</summary>
    public string? PlannedDate { get; init; }

    /// <summary>Null = top-level task.</summary>
    public string? ParentTaskUid { get; init; }

    /// <summary>The last task under the same parent, so the new task goes to the end; null = first.</summary>
    public string? PreviousSiblingTaskUid { get; init; }

    public bool OpenForTime { get; init; } = true;
}

public sealed class SaveProjectTaskRoleRequest
{
    public required string RoleUid { get; init; }

    public required string TaskUid { get; init; }

    public int EffortMinutes { get; init; }
}

public sealed class BookRoleHoursRequest
{
    public required string RoleUid { get; init; }

    public IReadOnlyList<RoleHoursBucket> HoursBuckets { get; init; } = [];

    public IReadOnlyList<RoleHoursBucket> NotesBuckets { get; init; } = [];
}
