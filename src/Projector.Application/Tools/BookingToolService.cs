using System.Globalization;
using Microsoft.Extensions.Logging;
using Projector.ApiClient.Xml;
using Projector.Application.Auth;
using Projector.Application.Resources;
using Projector.Domain.Auth;
using Projector.Domain.Bookings;
using Projector.Domain.Engagements;
using Projector.Domain.Exceptions;
using Projector.Domain.Resources;
using Projector.Domain.Timecards;

namespace Projector.Application.Tools;

public sealed record BookingExtraDayInput(string Date, double Hours, string? Comment = null);

public sealed record BookingCommentInput(string Date, string Text);

public sealed record BookingSetDayInput(string Date, double Hours, string? Comment = null);

/// <summary>
/// save_booking: book one person on a project role for a date range (scheduler mode). Never requests, submits or
/// finalizes. Optional role create and task assignment when missing.
/// </summary>
public sealed class BookingToolService
{
    public const string WebServicesAccessViewOnly = TimeEntryToolService.WebServicesAccessViewOnly;

    private const string WriteOutcomeUnknown = ProjectorTimeEntryClient.WriteOutcomeUnknown;

    /// <summary>Error code when Projector has the project locked (open in Edit mode, or another save).</summary>
    public const string ProjectLocked = "project_locked";

    /// <summary>Error code when another save on the same project is still running after <see cref="SaveGateWait"/>.</summary>
    public const string ProjectBusy = "project_busy";

    /// <summary>How long a save waits for another save on the same project.</summary>
    internal static TimeSpan SaveGateWait { get; set; } = TimeSpan.FromSeconds(30);

    private readonly ProjectorConnectionService _connections;
    private readonly IProjectorBookingClient _bookings;
    private readonly IProjectorSoapClient _soap;
    private readonly IProjectorResourceClient _resources;
    private readonly ProjectSaveGate _gate;
    private readonly ILogger<BookingToolService> _logger;

    public BookingToolService(
        ProjectorConnectionService connections,
        IProjectorBookingClient bookings,
        IProjectorSoapClient soap,
        IProjectorResourceClient resources,
        ProjectSaveGate gate,
        ILogger<BookingToolService> logger)
    {
        _connections = connections;
        _bookings = bookings;
        _soap = soap;
        _resources = resources;
        _gate = gate;
        _logger = logger;
    }

    /// <param name="hours">
    /// Hours on each week (weekly) or each working day (daily); replaces the planned weeks. Null keeps the current
    /// amounts: extra days are added on top and comments change only the notes.
    /// </param>
    public async Task<object> SaveBookingAsync(
        string connectionId,
        string resource,
        string projectCode,
        string startDate,
        string endDate,
        double? hours,
        string schedulingMode,
        string? task,
        string? roleName,
        IReadOnlyList<BookingExtraDayInput>? extraDays,
        IReadOnlyList<BookingCommentInput>? comments,
        IReadOnlyList<BookingSetDayInput>? setDays,
        bool dryRun,
        CancellationToken ct,
        bool createTask = false,
        string? taskType = null,
        string? parentTask = null)
    {
        var audit = new SaveAudit
        {
            DryRun = dryRun,
            HoursGiven = hours is not null,
            ExtraDays = extraDays?.Count ?? 0,
            SetDays = setDays?.Count ?? 0,
            Comments = comments?.Count ?? 0
        };
        var taskOptions = new TaskOptions(createTask, taskType, parentTask);
        try
        {
            if (string.IsNullOrWhiteSpace(resource))
            {
                return audit.Done(Refused("resource is required (name, e-mail or id). A booking write never defaults to the signed-in user."));
            }

            if (string.IsNullOrWhiteSpace(projectCode))
            {
                return audit.Done(Refused("project_code is required."));
            }

            if (createTask && string.IsNullOrWhiteSpace(task))
            {
                return audit.Done(Refused("create_task needs task = the name of the new task."));
            }

            if (!createTask && (!string.IsNullOrWhiteSpace(taskType) || !string.IsNullOrWhiteSpace(parentTask)))
            {
                return audit.Done(Refused(
                    "task_type and parent_task are used only with create_task = true. To book on an existing task, " +
                    "pass only task."));
            }

            if (dryRun)
            {
                return audit.Done(await SaveBookingCoreAsync(
                    connectionId, resource, projectCode.Trim(), startDate, endDate, hours, schedulingMode, task,
                    roleName, extraDays, comments, setDays, dryRun, audit, taskOptions, ct));
            }

            // One save per project at a time: from reading the roles to the read-back.
            var waited = System.Diagnostics.Stopwatch.StartNew();
            using var slot = await _gate.TryEnterAsync(projectCode.Trim(), SaveGateWait, ct);
            audit.GateWaitMs = waited.ElapsedMilliseconds;
            if (slot is null)
            {
                throw new ProjectorApiException(
                    $"Another save on {projectCode.Trim()} is still running after {SaveGateWait.TotalSeconds:0} s. " +
                    "Nothing was written. Wait for it to finish, then read the bookings back before trying again.",
                    ProjectBusy);
            }

            return audit.Done(await SaveBookingCoreAsync(
                connectionId, resource, projectCode.Trim(), startDate, endDate, hours, schedulingMode, task,
                roleName, extraDays, comments, setDays, dryRun, audit, taskOptions, ct));
        }
        catch (Exception ex)
        {
            audit.Error = (ex as ProjectorApiException)?.ErrorCode ?? ex.GetType().Name;
            throw;
        }
        finally
        {
            LogAudit(audit);
        }
    }

    private async Task<object> SaveBookingCoreAsync(
        string connectionId,
        string resource,
        string code,
        string startDate,
        string endDate,
        double? hours,
        string schedulingMode,
        string? task,
        string? roleName,
        IReadOnlyList<BookingExtraDayInput>? extraDays,
        IReadOnlyList<BookingCommentInput>? comments,
        IReadOnlyList<BookingSetDayInput>? setDays,
        bool dryRun,
        SaveAudit audit,
        TaskOptions taskOptions,
        CancellationToken ct)
    {
        var connection = await RequireAsync(connectionId, ct);
        var person = await ResolvePersonAsync(connection, resource.Trim(), ct);

        var roles = await WithRefreshAsync(connection, c => _soap.ListProjectRolesAsync(c, [code], ct), ct);
        var plan = string.IsNullOrWhiteSpace(task)
            ? null
            : await WithRefreshAsync(connection, c => _soap.GetProjectTaskPlanAsync(c, code, ct), ct);

        ProjectPlanTask? matchedTask = null;
        NewTaskPlan? newTask = null;
        if (taskOptions.Create)
        {
            var (existing, planned, error, details) = PlanNewTask(plan, code, task!.Trim(), taskOptions);
            if (error is not null)
            {
                return Refused(error, details);
            }

            matchedTask = existing;
            newTask = planned;
        }
        else if (!string.IsNullOrWhiteSpace(task))
        {
            matchedTask = FindTask(plan, task.Trim());
        }

        if (!string.IsNullOrWhiteSpace(task) && newTask is null)
        {
            if (matchedTask is null)
            {
                var closest = ClosestTasks(plan, task.Trim());
                return Refused(
                    $"Task '{task.Trim()}' was not found on {code}." +
                    (closest.Count > 0 ? $" Closest: {string.Join("; ", closest)}." : string.Empty) +
                    " Pass the WBS code, or use list_project_roles with include_task_plan.",
                    new { project_code = code, task, closest_tasks = closest });
            }

            if (matchedTask.OpenForTime == false)
            {
                return Refused($"Task '{TaskLabel(matchedTask)}' is closed for time.", new { project_code = code, task = TaskLabel(matchedTask) });
            }

            var isSummary = plan!.Tasks.Any(t =>
                string.Equals(t.ParentTaskUid, matchedTask.TaskUid, StringComparison.Ordinal));
            if (isSummary)
            {
                return Refused(
                    $"Task '{TaskLabel(matchedTask)}' is a summary task (it has child tasks). Book a leaf task.",
                    new { project_code = code, task = TaskLabel(matchedTask) });
            }
        }

        var personRoles = roles.Roles
            .Where(r => MatchesPerson(r, person))
            .ToList();

        var (role, roleError, willCreateRole) = PickRole(
            personRoles, matchedTask, roleName, person.DisplayName, roles.Roles);
        if (roleError is not null)
        {
            return Refused(roleError, new
            {
                project_code = code,
                resource = person.DisplayName,
                roles = personRoles.Select(r => new { r.RoleUid, r.RoleName, r.DisplayName }).ToList()
            });
        }

        var willAssignTask = matchedTask is not null
            && role?.RoleUid is not null
            && matchedTask.Roles.All(r => !string.Equals(r.RoleUid, role.RoleUid, StringComparison.Ordinal))
            && !willCreateRole;

        // When creating a role or a task, assign the role to the task after create.
        if ((willCreateRole && matchedTask is not null) || newTask is not null)
        {
            willAssignTask = true;
        }

        // No hours, extra days, set days or comments: only the task part (create and/or assign) is written. The
        // planner, the schedule read, the day-off check and the hours call are skipped.
        var hoursGiven = hours is not null
            || (extraDays?.Count ?? 0) > 0
            || (setDays?.Count ?? 0) > 0
            || (comments?.Count ?? 0) > 0;
        var taskOnly = !hoursGiven && willAssignTask;
        if (!hoursGiven && !willAssignTask && matchedTask is not null && role?.RoleUid is not null)
        {
            return Refused(
                $"Nothing to change: task '{TaskLabel(matchedTask)}' exists and the role '{role.RoleName}' is " +
                "already on it. To book hours, give hours, extra_days, set_days or comments.",
                new { project_code = code, task = TaskLabel(matchedTask), role_name = role.RoleName });
        }

        // Projector returns weeks from the first Sunday on or after the requested start, so read from the Sunday of
        // start_date: a mid-week start would leave out its own week and the save would overwrite it as if empty.
        var readFrom = SundayOf(startDate);
        var weekCount = Math.Max(1, ProjectorDateHelpers.GetMinimumWeekCountForWindow(readFrom, endDate) + 1);
        IReadOnlyList<RoleScheduleState> schedules = [];
        if (!taskOnly && !willCreateRole && role?.RoleUid is not null)
        {
            schedules = await WithRefreshAsync(
                connection,
                c => _bookings.GetRoleSchedulesAsync(c, code, readFrom, weekCount, ct),
                ct);
        }

        var currentRole = schedules.FirstOrDefault(s =>
            string.Equals(s.RoleUid, role?.RoleUid, StringComparison.Ordinal));
        var currentByWeek = (currentRole?.Weeks ?? [])
            .ToDictionary(w => w.WeekStart!, w => w, StringComparer.Ordinal);

        var planResult = taskOnly
            ? new BookingPlanner.PlanResult([], [], [])
            : BookingPlanner.Plan(
                startDate,
                endDate,
                schedulingMode,
                hours,
                (extraDays ?? []).Select(e => new BookingPlanner.ExtraDay(e.Date, e.Hours, e.Comment)).ToList(),
                (comments ?? []).Select(c => new BookingPlanner.CommentDay(c.Date, c.Text)).ToList(),
                currentByWeek,
                (setDays ?? []).Select(d => new BookingPlanner.SetDay(d.Date, d.Hours, d.Comment)).ToList());

        if (planResult.Errors.Count > 0)
        {
            return Refused(string.Join(" ", planResult.Errors), new
            {
                project_code = code,
                start_date = startDate,
                end_date = endDate
            });
        }

        var weeksView = planResult.Weeks.Select(w => new
        {
            week_start = w.WeekStart,
            scheduling_mode = w.SchedulingMode == "D" ? "daily" : "weekly",
            previous_hours = RoundHours(w.PreviousMinutes),
            new_hours = RoundHours(w.NewMinutes),
            weekly_hours = w.WeeklyMinutes is null ? (double?)null : RoundHours(w.WeeklyMinutes.Value),
            daily_hours = w.DailyMinutes?.Select(RoundHours).ToList(),
            notes = w.Notes is null
                ? null
                : Enumerable.Range(0, 7)
                    .Where(i => !string.IsNullOrEmpty(w.Notes[i]))
                    .Select(i => new
                    {
                        day = ((DayOfWeek)i).ToString(),
                        date = DateTime.ParseExact(w.WeekStart, "yyyy-MM-dd", CultureInfo.InvariantCulture)
                            .AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        text = w.Notes[i]
                    }).ToList()
        }).ToList();

        var preview = new Dictionary<string, object?>
        {
            ["action"] = dryRun ? "dry_run" : "saved",
            ["project_code"] = code,
            ["resource"] = new
            {
                display_name = person.DisplayName,
                email = person.Email,
                resource_id = person.ReferenceSystemId,
                resource_uid = person.ResourceUid
            },
            ["role"] = new
            {
                role_uid = role?.RoleUid,
                role_name = role?.RoleName ?? person.DisplayName,
                create = willCreateRole
            },
            ["task"] = newTask is not null
                ? NewTaskView(newTask, taskUid: null)
                : matchedTask is null
                    ? null
                    : new Dictionary<string, object?>
                    {
                        ["task_uid"] = matchedTask.TaskUid,
                        ["task_name"] = matchedTask.TaskName,
                        ["wbs_code"] = matchedTask.WbsCode,
                        ["task_path"] = TaskLabel(matchedTask),
                        ["task_type"] = matchedTask.TaskTypeName,
                        ["create"] = false,
                        ["exists"] = taskOptions.Create ? true : null,
                        ["assign"] = willAssignTask
                    },
            ["start_date"] = startDate,
            ["end_date"] = endDate,
            ["scheduling_mode"] = schedulingMode.Trim().ToLowerInvariant(),
            ["hours_per_period"] = hours,
            ["hours_mode"] = taskOnly ? "none_task_only" : hours is null ? "keep_current_add_extras" : "replace",
            ["weeks"] = weeksView,
            ["skipped_weeks"] = planResult.SkippedWeeks,
            ["written"] = false,
            ["note"] = taskOnly
                ? "Only the task is written (no hours, extra_days, set_days or comments were given): " +
                  (newTask is not null ? "the task is created and the role is assigned to it. " : "the role is assigned to the task. ") +
                  "Bookings are not changed; start_date and end_date are not used."
                : "Hours are booked on the role (Resource Scheduling grid), not on the task plan. " +
                  "Task-plan effort is not changed."
        };

        if (newTask?.SimilarTasks.Count > 0)
        {
            preview["similar_tasks"] = newTask.SimilarTasks;
        }

        var (warnings, warningsNote) = taskOnly
            ? ([], null)
            : await DayOffWarningsAsync(connection, person, planResult.Weeks, ct);
        if (warnings.Count > 0)
        {
            preview["warnings"] = warnings;
        }

        if (warningsNote is not null)
        {
            preview["warnings_note"] = warningsNote;
        }

        audit.Warnings = warnings.Count;
        audit.Weeks = planResult.Weeks.Count;
        audit.PreviousMinutes = planResult.Weeks.Sum(w => w.PreviousMinutes);
        audit.NewMinutes = planResult.Weeks.Sum(w => w.NewMinutes);
        audit.CreateRole = willCreateRole;
        audit.AssignTask = willAssignTask;
        audit.CreateTask = newTask is not null;
        audit.TaskOnly = taskOnly;

        if (dryRun)
        {
            preview["note"] =
                (taskOnly
                    ? "Dry run: nothing was saved. Show the user the task (name, type, position) and the role; "
                    : "Dry run: nothing was saved. Show the user the weeks (previous and new hours, notes); ") +
                "to save, call again with the same arguments and dry_run = false after the user's explicit OK. " +
                preview["note"];
            return preview;
        }

        string? createdRoleUid = null;
        string? createdTaskUid = null;
        var assignedTask = false;
        try
        {
            if (newTask is not null)
            {
                createdTaskUid = await WithRefreshAsync(
                    connection,
                    c => _bookings.SaveProjectTaskAsync(c, new SaveProjectTaskRequest
                    {
                        ProjectCode = code,
                        TaskName = newTask.TaskName,
                        TaskTypeUid = newTask.TaskTypeUid,
                        FullWbsCode = newTask.WbsCode,
                        PlannedDate = newTask.PlannedDate,
                        ParentTaskUid = newTask.ParentTaskUid,
                        PreviousSiblingTaskUid = newTask.PreviousSiblingTaskUid,
                        OpenForTime = true
                    }, ct),
                    ct);
                matchedTask = new ProjectPlanTask
                {
                    TaskUid = createdTaskUid,
                    TaskName = newTask.TaskName,
                    WbsCode = newTask.WbsCode,
                    ParentTaskUid = newTask.ParentTaskUid,
                    TaskTypeUid = newTask.TaskTypeUid,
                    TaskTypeName = newTask.TaskTypeName,
                    OpenForTime = true
                };
                preview["task"] = NewTaskView(newTask, createdTaskUid);
            }

            if (willCreateRole)
            {
                var created = await WithRefreshAsync(
                    connection,
                    c => _bookings.SaveProjectRoleAsync(c, new SaveProjectRoleRequest
                    {
                        ProjectCode = code,
                        RoleName = (person.DisplayName ?? "Role").Trim(),
                        ResourceReferenceSystemId = person.ReferenceSystemId,
                        ResourceUid = person.ResourceUid,
                        DefaultSchedulingMode = "W"
                    }, ct),
                    ct);
                createdRoleUid = created.RoleUid;
                role = new ProjectRoleAssignment
                {
                    ProjectCode = code,
                    RoleUid = created.RoleUid,
                    RoleName = person.DisplayName,
                    ResourceId = person.ReferenceSystemId,
                    DisplayName = person.DisplayName,
                    Email = person.Email
                };
                preview["role"] = new
                {
                    role_uid = role.RoleUid,
                    role_name = role.RoleName,
                    create = true,
                    created = true
                };
            }

            if (willAssignTask && role?.RoleUid is not null && matchedTask?.TaskUid is not null)
            {
                await WithRefreshAsync(connection, async c =>
                {
                    await _bookings.SaveProjectTaskRoleAsync(c, new SaveProjectTaskRoleRequest
                    {
                        RoleUid = role.RoleUid,
                        TaskUid = matchedTask.TaskUid,
                        EffortMinutes = 0
                    }, ct);
                    return true;
                }, ct);
                assignedTask = true;
            }

            if (!taskOnly)
            {
                var hoursBuckets = planResult.Weeks.Select(w => new RoleHoursBucket
                {
                    WeekStart = w.WeekStart,
                    SchedulingMode = w.SchedulingMode,
                    WeeklyMinutes = w.WeeklyMinutes,
                    DailyMinutes = w.DailyMinutes,
                    Notes = null
                }).ToList();

                var notesBuckets = planResult.Weeks
                    .Where(w => w.NotesChanged && w.Notes is not null)
                    .Select(w => new RoleHoursBucket
                    {
                        WeekStart = w.WeekStart,
                        SchedulingMode = w.SchedulingMode,
                        Notes = w.Notes
                    }).ToList();

                await WithRefreshAsync(connection, async c =>
                {
                    await _bookings.BookRoleHoursAsync(c, new BookRoleHoursRequest
                    {
                        RoleUid = role!.RoleUid!,
                        HoursBuckets = hoursBuckets,
                        NotesBuckets = notesBuckets
                    }, ct);
                    return true;
                }, ct);
            }
        }
        catch (ProjectorApiException ex)
        {
            throw MapSaveError(ex, createdRoleUid, assignedTask, createdTaskUid);
        }

        preview["action"] = "saved";
        preview["written"] = true;
        preview["submitted"] = false;
        preview["finalized"] = false;
        var allMatch = true;

        // Read back the task plan when a task was created or a role assigned: every field that was sent.
        if (willAssignTask && matchedTask?.TaskUid is not null)
        {
            var taskReadBack = await ReadBackTaskAsync(connection, code, matchedTask, newTask, role?.RoleUid, ct);
            preview["task_read_back"] = taskReadBack.View;
            allMatch &= taskReadBack.Matches;
            if (!taskReadBack.Matches)
            {
                preview["task_warning"] =
                    "The task plan after the save does not match what was sent (see task_read_back). Check " +
                    "list_project_roles with include_task_plan.";
            }
        }

        if (!taskOnly)
        {
            var after = await WithRefreshAsync(
                connection,
                c => _bookings.GetRoleSchedulesAsync(c, code, readFrom, weekCount, ct),
                ct);
            var afterRole = after.FirstOrDefault(s => string.Equals(s.RoleUid, role!.RoleUid, StringComparison.Ordinal));
            var readBack = planResult.Weeks.Select(w =>
            {
                var week = afterRole?.Weeks.FirstOrDefault(x => x.WeekStart == w.WeekStart);
                var actual = week?.WeeklyMinutes ?? week?.DailyMinutes.Sum() ?? 0;
                return new
                {
                    week_start = w.WeekStart,
                    expected_hours = RoundHours(w.NewMinutes),
                    actual_hours = RoundHours(actual),
                    matches = actual == w.NewMinutes
                };
            }).ToList();

            preview["read_back"] = readBack;
            allMatch &= readBack.All(r => r.matches);
            if (readBack.Any(r => !r.matches))
            {
                preview["warning"] =
                    "Some weeks did not match the expected hours after save. Check list_proj_bookings.";
            }
        }

        audit.ReadBackMatches = allMatch;
        return preview;
    }

    /// <summary>Options for a task created by save_booking (create_task = true).</summary>
    internal sealed record TaskOptions(bool Create, string? TaskType, string? ParentTask);

    /// <summary>What a create_task save will write: name, type, position.</summary>
    internal sealed record NewTaskPlan(
        string TaskName,
        string TaskTypeUid,
        string TaskTypeName,
        string? ParentTaskUid,
        string? ParentLabel,
        string? PreviousSiblingTaskUid,
        string? PreviousSiblingLabel,
        IReadOnlyList<string> SimilarTasks,
        string? WbsCode,
        string? PlannedDate);

    private static Dictionary<string, object?> NewTaskView(NewTaskPlan task, string? taskUid) => new()
    {
        ["task_uid"] = taskUid,
        ["wbs_code"] = task.WbsCode,
        ["task_name"] = task.TaskName,
        ["task_type"] = task.TaskTypeName,
        ["parent_task"] = task.ParentLabel,
        ["after_task"] = task.PreviousSiblingLabel,
        ["open_for_time"] = true,
        ["create"] = true,
        ["created"] = taskUid is not null,
        ["assign"] = true
    };

    /// <summary>
    /// create_task: reuse a task with the same name (same words, any case or punctuation) under the same parent, or
    /// plan a new one. Never uses the loose matching of <see cref="FindTask"/>, so a similar name never redirects the
    /// booking to another task. The type must be one of the project's active task types.
    /// </summary>
    internal static (ProjectPlanTask? Existing, NewTaskPlan? New, string? Error, object? Details) PlanNewTask(
        ProjectTaskPlan? plan, string code, string taskName, TaskOptions options)
    {
        if (plan is null)
        {
            return (null, null, $"The task plan of {code} could not be read.", null);
        }

        if (taskName.Length > 255)
        {
            return (null, null, "The task name is longer than 255 characters.", null);
        }

        ProjectPlanTask? parent = null;
        if (!string.IsNullOrWhiteSpace(options.ParentTask))
        {
            parent = FindTask(plan, options.ParentTask.Trim());
            if (parent is null)
            {
                var closest = ClosestTasks(plan, options.ParentTask.Trim());
                return (null, null,
                    $"Parent task '{options.ParentTask.Trim()}' was not found on {code}." +
                    (closest.Count > 0 ? $" Closest: {string.Join("; ", closest)}." : string.Empty),
                    new { project_code = code, parent_task = options.ParentTask, closest_tasks = closest });
            }

            var parentIsLeaf = !plan.Tasks.Any(t => string.Equals(t.ParentTaskUid, parent.TaskUid, StringComparison.Ordinal));
            if (parentIsLeaf && parent.Roles.Count > 0)
            {
                return (null, null,
                    $"Parent task '{TaskLabel(parent)}' has roles assigned; a child task would turn it into a summary " +
                    "task. Pick a summary task as parent, or create the task at the top level.",
                    new { project_code = code, parent_task = TaskLabel(parent) });
            }
        }

        var parentUid = parent?.TaskUid;
        var siblings = plan.Tasks
            .Where(t => string.Equals(t.ParentTaskUid, parentUid, StringComparison.Ordinal))
            .ToList();
        var normalized = NormalizeTaskText(taskName);
        var sameName = siblings.Where(t => NormalizeTaskText(t.TaskName) == normalized).ToList();
        if (sameName.Count == 1)
        {
            // Already there (also after a retry): book on it, never create a second one.
            return (sameName[0], null, null, null);
        }

        if (sameName.Count > 1)
        {
            return (null, null,
                $"Several tasks are named '{taskName}' at this level. Pass the WBS code of one of them without create_task.",
                new { project_code = code, tasks = sameName.Select(TaskLabel).ToList() });
        }

        var activeTypes = plan.TaskTypes.Where(t => !t.Inactive && !string.IsNullOrWhiteSpace(t.TaskTypeUid)).ToList();
        var typeNames = activeTypes.Select(t => t.TaskTypeName).ToList();
        if (string.IsNullOrWhiteSpace(options.TaskType))
        {
            return (null, null,
                $"task_type is required to create a task. Task types of {code}: {string.Join("; ", typeNames)}.",
                new { project_code = code, task_types = typeNames });
        }

        var typeMatches = activeTypes
            .Where(t => string.Equals(t.TaskTypeName?.Trim(), options.TaskType.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (typeMatches.Count == 0)
        {
            typeMatches = activeTypes
                .Where(t => NormalizeTaskText(t.TaskTypeName) == NormalizeTaskText(options.TaskType))
                .ToList();
        }

        if (typeMatches.Count != 1)
        {
            var inactive = plan.TaskTypes.Any(t => t.Inactive
                && string.Equals(t.TaskTypeName?.Trim(), options.TaskType.Trim(), StringComparison.OrdinalIgnoreCase));
            return (null, null,
                $"Task type '{options.TaskType.Trim()}' is " + (inactive ? "inactive" : "not a task type") +
                $" of {code}. Task types: {string.Join("; ", typeNames)}.",
                new { project_code = code, task_type = options.TaskType, task_types = typeNames });
        }

        var last = LastSibling(siblings);
        return (null, new NewTaskPlan(
            taskName,
            typeMatches[0].TaskTypeUid!,
            typeMatches[0].TaskTypeName!,
            parentUid,
            parent is null ? null : TaskLabel(parent),
            last?.TaskUid,
            last is null ? null : TaskLabel(last),
            SimilarTasks(plan, taskName),
            // No code when the parent or a sibling was created minutes ago and has none yet: "highest + 1" would
            // repeat the newest task's code. Projector numbers the task itself in its background recalculation.
            (parent is not null && string.IsNullOrWhiteSpace(parent.WbsCode))
                || siblings.Any(s => string.IsNullOrWhiteSpace(s.WbsCode))
                ? null
                : NextWbsCode(parent?.WbsCode, siblings),
            plan.PlanStartDate), null, null);
    }

    /// <summary>
    /// The WBS code after the highest one at that level: top level "31" → "32", under "4" with "4.1", "4.2" → "4.3",
    /// first child of "4" → "4.1".
    /// </summary>
    internal static string NextWbsCode(string? parentWbs, IReadOnlyList<ProjectPlanTask> siblings)
    {
        var prefix = string.IsNullOrWhiteSpace(parentWbs) ? string.Empty : parentWbs.Trim() + ".";
        var highest = siblings
            .Select(s => s.WbsCode?.Trim() ?? string.Empty)
            .Select(w => w.Contains('.', StringComparison.Ordinal) ? w[(w.LastIndexOf('.') + 1)..] : w)
            .Select(last => int.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();
        return prefix + (highest + 1).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Existing tasks that share at least half of the new name's words (3 letters or more), up to three, so the user
    /// can check for a near duplicate before a create. Stricter than <see cref="ClosestTasks"/>.
    /// </summary>
    internal static IReadOnlyList<string> SimilarTasks(ProjectTaskPlan plan, string taskName)
    {
        var words = taskName.ToLowerInvariant()
            .Split([' ', ':', '-', '/', '.', ',', '(', ')', '&'], StringSplitOptions.RemoveEmptyEntries)
            .Select(NormalizeTaskText)
            .Where(w => w.Length >= 3)
            .Distinct()
            .ToList();
        if (words.Count == 0)
        {
            return [];
        }

        var needed = (words.Count + 1) / 2;
        return plan.Tasks
            .Where(t => !string.IsNullOrWhiteSpace(t.TaskName))
            .Select(t =>
            {
                var taskWords = t.TaskName!.ToLowerInvariant()
                    .Split([' ', ':', '-', '/', '.', ',', '(', ')', '&'], StringSplitOptions.RemoveEmptyEntries)
                    .Select(NormalizeTaskText)
                    .ToHashSet();
                return (Task: t, Score: words.Count(taskWords.Contains));
            })
            .Where(x => x.Score >= needed)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Task.WbsCode is null ? string.Empty : WbsSortKey(x.Task.WbsCode), StringComparer.Ordinal)
            .Take(3)
            .Select(x => TaskLabel(x.Task))
            .ToList();
    }

    /// <summary>
    /// The last task of a sibling list: the one no other sibling names as its previous sibling; if the chain is not
    /// readable, the highest WBS code.
    /// </summary>
    internal static ProjectPlanTask? LastSibling(IReadOnlyList<ProjectPlanTask> siblings)
    {
        if (siblings.Count == 0)
        {
            return null;
        }

        var referenced = siblings
            .Select(s => s.PreviousSiblingTaskUid)
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .ToHashSet(StringComparer.Ordinal);
        var ends = siblings.Where(s => s.TaskUid is not null && !referenced.Contains(s.TaskUid)).ToList();
        if (ends.Count == 1 && referenced.Count == siblings.Count - 1)
        {
            return ends[0];
        }

        return siblings
            .OrderBy(s => WbsSortKey(s.WbsCode), StringComparer.Ordinal)
            .Last();
    }

    /// <summary>"1.10" sorts after "1.9": each WBS part padded to 6 digits.</summary>
    private static string WbsSortKey(string? wbs) =>
        string.Join('.', (wbs ?? string.Empty).Split('.').Select(p => int.TryParse(p, out var n) ? n.ToString("D6", CultureInfo.InvariantCulture) : p));

    private async Task<(object View, bool Matches)> ReadBackTaskAsync(
        ProjectorConnection connection,
        string code,
        ProjectPlanTask expected,
        NewTaskPlan? newTask,
        string? roleUid,
        CancellationToken ct)
    {
        ProjectTaskPlan? plan;
        try
        {
            plan = await WithRefreshAsync(connection, c => _soap.GetProjectTaskPlanAsync(c, code, ct), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (new { found = (bool?)null, note = "The task plan could not be read back. Check list_project_roles with include_task_plan." }, false);
        }

        var actual = plan?.Tasks.FirstOrDefault(t => string.Equals(t.TaskUid, expected.TaskUid, StringComparison.Ordinal));
        if (actual is null)
        {
            return (new { found = false, task_uid = expected.TaskUid }, false);
        }

        var roleAssigned = roleUid is not null
            && actual.Roles.Any(r => string.Equals(r.RoleUid, roleUid, StringComparison.Ordinal));
        var checks = new Dictionary<string, bool> { ["role_assigned"] = roleAssigned };
        var pending = new List<string>();
        if (newTask is not null)
        {
            // Right after the save Projector shows no WBS code and no planned dates; its background plan
            // recalculation fills them a few minutes later (seen 2026-12-08). Empty = pending, not a mismatch.
            checks["name"] = string.Equals(actual.TaskName, newTask.TaskName, StringComparison.Ordinal);
            if (string.IsNullOrWhiteSpace(actual.WbsCode))
            {
                pending.Add("wbs_code");
            }
            else
            {
                checks["wbs_code"] = newTask.WbsCode is null
                    || string.Equals(actual.WbsCode, newTask.WbsCode, StringComparison.Ordinal);
            }

            if (actual.PlannedStartDate is null && actual.PlannedEndDate is null)
            {
                pending.Add("planned_dates");
            }
            else if (newTask.PlannedDate is not null)
            {
                checks["planned_dates"] = actual.PlannedStartDate == newTask.PlannedDate
                    && actual.PlannedEndDate == newTask.PlannedDate;
            }

            checks["task_type"] = string.Equals(actual.TaskTypeUid, newTask.TaskTypeUid, StringComparison.Ordinal);
            checks["open_for_time"] = actual.OpenForTime == true;
            checks["parent"] = string.Equals(actual.ParentTaskUid, newTask.ParentTaskUid, StringComparison.Ordinal);
            checks["position"] = string.Equals(actual.PreviousSiblingTaskUid, newTask.PreviousSiblingTaskUid, StringComparison.Ordinal);
        }

        var matches = checks.Values.All(v => v);
        return (new
        {
            found = true,
            task_uid = actual.TaskUid,
            wbs_code = actual.WbsCode,
            task_name = actual.TaskName,
            task_type = actual.TaskTypeName,
            open_for_time = actual.OpenForTime,
            role_assigned = roleAssigned,
            mismatches = checks.Where(c => !c.Value).Select(c => c.Key).ToList(),
            pending = pending.Count == 0 ? null : pending,
            pending_note = pending.Count == 0
                ? null
                : "Projector fills the WBS code and planned dates of a new task a few minutes after the save " +
                  "(background plan recalculation). The task is already open for time and the role is on it.",
            matches
        }, matches);
    }

    private async Task<BookingPerson> ResolvePersonAsync(
        ProjectorConnection connection, string input, CancellationToken ct)
    {
        // Prefer get_resource path (name / e-mail / uid) so people without an employee id still resolve.
        if (ResourceEmailResolver.LooksLikeEmail(input))
        {
            var match = await WithRefreshAsync(connection, c =>
                ResourceEmailResolver.FindAsync(_resources, c, input, ct), ct);
            if (match?.ResourceReferenceSystemId is null && match?.ResourceUid is null)
            {
                throw new ProjectorApiException($"No resource has the email '{input}'.", "AtLeastOneItemNotFound");
            }

            var byEmail = await WithRefreshAsync(connection, c =>
                _resources.GetResourceAsync(
                    c,
                    match.ResourceReferenceSystemId ?? match.ResourceUid!,
                    includeHistory: false,
                    includeUdfs: false,
                    ct), ct);
            return FromDetail(byEmail, match.ResourceReferenceSystemId, match.ResourceUid, match.DisplayName, match.EmailAddress);
        }

        try
        {
            var detail = await WithRefreshAsync(connection, c =>
                _resources.GetResourceAsync(c, input, includeHistory: false, includeUdfs: false, ct), ct);
            if (detail is not null)
            {
                return FromDetail(detail, detail.ResourceReferenceSystemId, detail.ResourceUid, detail.DisplayName, detail.EmailAddress);
            }
        }
        catch (ProjectorApiException)
        {
            // Fall through to list search.
        }

        var list = await WithRefreshAsync(connection, c =>
            _resources.ListResourcesAsync(c, input, includeInactive: false, maxRows: 50, ct), ct);
        var exact = list.Resources
            .Where(r => string.Equals(r.DisplayName?.Trim(), input, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var candidates = exact.Count > 0 ? exact : list.Resources
            .Where(r => r.DisplayName is not null && r.DisplayName.Contains(input, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0)
        {
            throw new ProjectorApiException($"Resource not found for '{input}'.", "AtLeastOneItemNotFound");
        }

        if (candidates.Count > 1)
        {
            throw new ProjectorApiException(
                $"Several people match '{input}': {string.Join(", ", candidates.Take(5).Select(r => r.DisplayName))}. " +
                "Pass the full name or e-mail.",
                "AmbiguousResource");
        }

        var summary = candidates[0];
        var loaded = string.IsNullOrWhiteSpace(summary.ResourceReferenceSystemId)
            && string.IsNullOrWhiteSpace(summary.ResourceUid)
            ? null
            : await WithRefreshAsync(connection, c =>
                _resources.GetResourceAsync(
                    c,
                    summary.ResourceReferenceSystemId ?? summary.ResourceUid!,
                    includeHistory: false,
                    includeUdfs: false,
                    ct), ct);
        return FromDetail(
            loaded,
            summary.ResourceReferenceSystemId ?? loaded?.ResourceReferenceSystemId,
            summary.ResourceUid ?? loaded?.ResourceUid,
            summary.DisplayName ?? loaded?.DisplayName,
            summary.EmailAddress ?? loaded?.EmailAddress);
    }

    private static BookingPerson FromDetail(
        ResourceDetail? detail,
        string? referenceSystemId,
        string? resourceUid,
        string? displayName,
        string? email)
    {
        var uid = resourceUid ?? detail?.ResourceUid;
        var refId = referenceSystemId ?? detail?.ResourceReferenceSystemId;
        if (string.IsNullOrWhiteSpace(uid) && string.IsNullOrWhiteSpace(refId))
        {
            throw new ProjectorApiException("The resource has no ResourceUid or employee id.", "InvalidResourceId");
        }

        return new BookingPerson(
            refId,
            uid,
            displayName ?? detail?.DisplayName,
            email ?? detail?.EmailAddress);
    }

    private static (ProjectRoleAssignment? Role, string? Error, bool Create) PickRole(
        IReadOnlyList<ProjectRoleAssignment> personRoles,
        ProjectPlanTask? task,
        string? roleName,
        string? displayName,
        IReadOnlyList<ProjectRoleAssignment> allRoles)
    {
        if (!string.IsNullOrWhiteSpace(roleName))
        {
            var named = personRoles
                .Where(r => string.Equals(r.RoleName?.Trim(), roleName.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (named.Count == 1)
            {
                return (named[0], null, false);
            }

            if (named.Count == 0)
            {
                return (null, $"No role named '{roleName.Trim()}' for this person on the project.", false);
            }

            return (null, $"Several roles are named '{roleName.Trim()}'.", false);
        }

        if (task is not null)
        {
            var onTask = personRoles
                .Where(r => task.Roles.Any(tr => string.Equals(tr.RoleUid, r.RoleUid, StringComparison.Ordinal)))
                .ToList();
            if (onTask.Count == 1)
            {
                return (onTask[0], null, false);
            }

            if (onTask.Count > 1)
            {
                return (null, "This person has several roles on the task. Pass role_name.", false);
            }
        }

        if (personRoles.Count == 1)
        {
            return (personRoles[0], null, false);
        }

        if (personRoles.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(displayName))
            {
                return (null, "This person is not on the project and has no display name to create a role.", false);
            }

            if (allRoles.Any(r => string.Equals(r.RoleName?.Trim(), displayName.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                return (null,
                    $"A role named '{displayName.Trim()}' already exists on the project (role_name_taken). " +
                    "Pass role_name of an existing role for this person, or rename in Projector.",
                    false);
            }

            return (null, null, true);
        }

        return (null, "This person has several roles on the project. Pass role_name.", false);
    }

    private static bool MatchesPerson(ProjectRoleAssignment role, BookingPerson person)
    {
        if (!string.IsNullOrWhiteSpace(person.ReferenceSystemId)
            && string.Equals(role.ResourceId, person.ReferenceSystemId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(person.Email)
            && string.Equals(role.Email, person.Email, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(person.DisplayName)
            && string.Equals(role.DisplayName, person.DisplayName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Days of a day-by-day week that get hours although they are a holiday or time off in the person's schedule.
    /// One schedule read per 8 weeks; a failed read gives a note, never a refusal.
    /// </summary>
    private async Task<(List<object> Warnings, string? Note)> DayOffWarningsAsync(
        ProjectorConnection connection,
        BookingPerson person,
        IReadOnlyList<BookingPlanner.PlannedWeek> weeks,
        CancellationToken ct)
    {
        var bookedDays = weeks
            .Where(w => w.DailyMinutes is not null)
            .SelectMany(w => w.DailyMinutes!.Select((minutes, i) => (Date: AddDays(w.WeekStart, i), Minutes: minutes)))
            .Where(d => d.Minutes > 0)
            .ToList();
        var personId = person.ReferenceSystemId ?? person.ResourceUid;
        if (bookedDays.Count == 0 || string.IsNullOrWhiteSpace(personId))
        {
            return ([], null);
        }

        var warnings = new List<object>();
        try
        {
            var first = bookedDays.Min(d => d.Date)!;
            var last = bookedDays.Max(d => d.Date)!;
            for (var from = first; string.CompareOrdinal(from, last) <= 0; from = AddDays(from, 56))
            {
                var to = AddDays(from, 55);
                if (string.CompareOrdinal(to, last) > 0)
                {
                    to = last;
                }

                var chunkFrom = from;
                var schedule = await WithRefreshAsync(connection, c =>
                    _soap.GetResourceScheduleAsync(c, personId, chunkFrom, to, ct), ct);
                foreach (var day in bookedDays.Where(d =>
                             string.CompareOrdinal(d.Date, chunkFrom) >= 0 && string.CompareOrdinal(d.Date, to) <= 0))
                {
                    var holiday = schedule.Holidays.FirstOrDefault(h => h.Date == day.Date);
                    if (holiday is not null)
                    {
                        warnings.Add(new
                        {
                            date = day.Date,
                            kind = "holiday",
                            name = holiday.HolidayName,
                            planned_hours = RoundHours(day.Minutes)
                        });
                        continue;
                    }

                    var timeOff = schedule.TimeOff.FirstOrDefault(t => t.Date == day.Date && t.TimeOffMinutes > 0);
                    if (timeOff is not null)
                    {
                        warnings.Add(new
                        {
                            date = day.Date,
                            kind = "time_off",
                            name = timeOff.TimeOffReason,
                            planned_hours = RoundHours(day.Minutes)
                        });
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogInformation(
                "save_booking day-off check skipped: {ErrorCode}", (ex as ProjectorApiException)?.ErrorCode ?? ex.GetType().Name);
            return ([], "Holidays and time off were not checked (the person's schedule could not be read).");
        }

        return (warnings, null);
    }

    private static string SundayOf(string date) =>
        DateTime.TryParseExact(
            date.Length >= 10 ? date[..10] : date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var d)
            ? d.AddDays(-(int)d.DayOfWeek).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : date;

    private static string AddDays(string date, int days) =>
        DateTime.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture)
            .AddDays(days)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Lowercase letters and digits only: "Northwind: User Migration" = "northwind user migration".</summary>
    internal static string NormalizeTaskText(string? text) =>
        new string((text ?? string.Empty).ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    /// <summary>Up to three task labels whose names share the most words with the query, for a "not found" answer.</summary>
    internal static IReadOnlyList<string> ClosestTasks(ProjectTaskPlan? plan, string query)
    {
        if (plan is null)
        {
            return [];
        }

        var words = query.ToLowerInvariant()
            .Split([' ', ':', '-', '/', '.', ',', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
            .Select(NormalizeTaskText)
            .Where(w => w.Length > 1)
            .Distinct()
            .ToList();
        return plan.Tasks
            .Where(t => !string.IsNullOrWhiteSpace(t.TaskName))
            .Select(t => (Task: t, Score: words.Count(w => NormalizeTaskText(t.TaskName).Contains(w, StringComparison.Ordinal))))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Task.TaskName, StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .Select(x => TaskLabel(x.Task))
            .ToList();
    }

    internal static ProjectPlanTask? FindTask(ProjectTaskPlan? plan, string query)
    {
        if (plan is null || plan.Tasks.Count == 0)
        {
            return null;
        }

        var paths = TaskPaths.Build(plan.Tasks
            .Where(t => !string.IsNullOrWhiteSpace(t.TaskUid))
            .Select(t => (t.TaskUid!, t.TaskName, t.ParentTaskUid)));
        var exactWbs = plan.Tasks.Where(t => string.Equals(t.WbsCode, query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exactWbs.Count == 1)
        {
            return exactWbs[0];
        }

        var exactPath = plan.Tasks.Where(t =>
            paths.TryGetValue(t.TaskUid ?? "", out var path)
            && string.Equals(path, query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exactPath.Count == 1)
        {
            return exactPath[0];
        }

        var exactName = plan.Tasks.Where(t => string.Equals(t.TaskName, query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exactName.Count == 1)
        {
            return exactName[0];
        }

        var contains = plan.Tasks.Where(t =>
            (t.TaskName is not null && t.TaskName.Contains(query, StringComparison.OrdinalIgnoreCase))
            || (paths.TryGetValue(t.TaskUid ?? "", out var path) && path.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (contains.Count == 1)
        {
            return contains[0];
        }

        // Same words, other punctuation or case: "Northwind user migration" = "Northwind: User Migration".
        var normalized = NormalizeTaskText(query);
        if (normalized.Length == 0)
        {
            return null;
        }

        var sameText = plan.Tasks.Where(t => NormalizeTaskText(t.TaskName) == normalized).ToList();
        return sameText.Count == 1 ? sameText[0] : null;
    }

    private static string TaskLabel(ProjectPlanTask task) =>
        string.IsNullOrWhiteSpace(task.WbsCode) ? task.TaskName ?? task.TaskUid ?? "task" : $"{task.WbsCode} {task.TaskName}";

    private static object Refused(string error, object? details = null) =>
        new Dictionary<string, object?>
        {
            ["action"] = "refused",
            ["error"] = error,
            ["written"] = false,
            ["details"] = details
        };

    private static double RoundHours(int minutes) => Math.Round(minutes / 60.0, 2);

    internal static ProjectorApiException MapSaveError(
        ProjectorApiException ex, string? createdRoleUid, bool assignedTask, string? createdTaskUid = null)
    {
        // What was already written before the failing call (task, role, assignment), so a retry is safe.
        var done = new List<string>();
        if (createdTaskUid is not null)
        {
            done.Add($"the task was created (task_uid {createdTaskUid})");
        }

        if (createdRoleUid is not null)
        {
            done.Add($"a role was created (role_uid {createdRoleUid})");
        }

        if (assignedTask)
        {
            done.Add("the role was assigned to the task");
        }

        var written = done.Count == 0
            ? "Nothing was saved: no task, role or assignment changed, and nothing was booked. "
            : char.ToUpperInvariant(done[0][0]) + string.Join(", ", done)[1..] +
              ", but the save stopped there: no hours were booked. A retry with the same arguments reuses what exists. ";

        if (string.Equals(ex.ErrorCode, "EntityAlreadyLocked", StringComparison.OrdinalIgnoreCase))
        {
            return new ProjectorApiException(
                "Projector has the project locked, usually because it is open in Edit mode in the Projector web " +
                "app, or another save is running. " + written +
                "Ask the user to close the project in Projector, then try again with the same arguments.",
                ProjectLocked,
                ex);
        }

        if (string.Equals(ex.ErrorCode, "UpdatePermissionDenied", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ex.ErrorCode, "NoPermissionToBookHours", StringComparison.OrdinalIgnoreCase))
        {
            return new ProjectorApiException(
                written +
                "Your Projector user needs Web Services Access U (Update) and permission to book hours or to " +
                "change the project's task plan. " +
                "Ask your Projector PSA administrator, then try again. Do not retry until the permission is changed.",
                string.Equals(ex.ErrorCode, "NoPermissionToBookHours", StringComparison.OrdinalIgnoreCase)
                    ? "no_permission_to_book_hours"
                    : WebServicesAccessViewOnly,
                ex);
        }

        if (string.Equals(ex.ErrorCode, WriteOutcomeUnknown, StringComparison.OrdinalIgnoreCase))
        {
            var note = done.Count == 0 ? string.Empty : " Already saved before: " + string.Join(", ", done) + ".";
            return new ProjectorApiException(ex.Message + note, WriteOutcomeUnknown, ex);
        }

        if (done.Count > 0)
        {
            return new ProjectorApiException(written + ex.Message, ex.ErrorCode, ex);
        }

        return ex;
    }

    private Task<ProjectorConnection> RequireAsync(string connectionId, CancellationToken ct) =>
        _connections.RequireConnectionAsync(connectionId, requiredScope: null, ct);

    private async Task<T> WithRefreshAsync<T>(
        ProjectorConnection connection,
        Func<ProjectorConnection, Task<T>> action,
        CancellationToken ct)
    {
        try
        {
            return await action(connection);
        }
        catch (ProjectorApiException ex) when (IsAuthFailure(ex))
        {
            connection = await _connections.RefreshConnectionAsync(connection, ct);
            return await action(connection);
        }
    }

    private static bool IsAuthFailure(ProjectorApiException ex) =>
        ex.IsSessionInvalid;

    private void LogAudit(SaveAudit a) =>
        _logger.LogInformation(
            "save_booking audit: {SaveAction} {Weeks} week(s), {PreviousHours} -> {NewHours} h, hours given {HoursGiven}, " +
            "{ExtraDays} extra day(s), {SetDays} set day(s), {CommentDays} comment(s), {DayOffWarnings} day-off warning(s), " +
            "create role {CreateRole}, assign task {AssignTask}, create task {CreateTask}, task only {TaskOnly}, " +
            "gate wait {GateWaitMs} ms, read-back match {ReadBackMatches}, error {SaveError}",
            a.Action, a.Weeks, Math.Round(a.PreviousMinutes / 60.0, 2), Math.Round(a.NewMinutes / 60.0, 2),
            a.HoursGiven, a.ExtraDays, a.SetDays, a.Comments, a.Warnings, a.CreateRole, a.AssignTask, a.CreateTask,
            a.TaskOnly, a.GateWaitMs, a.ReadBackMatches, a.Error);

    /// <summary>What the save_booking audit line reports: counts and flags only, no names, notes or comments.</summary>
    private sealed class SaveAudit
    {
        public bool DryRun { get; init; }

        public bool HoursGiven { get; init; }

        public int ExtraDays { get; init; }

        public int SetDays { get; init; }

        public int Comments { get; init; }

        public int Warnings { get; set; }

        public string Action { get; private set; } = "failed";

        public int Weeks { get; set; }

        public int PreviousMinutes { get; set; }

        public int NewMinutes { get; set; }

        public bool CreateRole { get; set; }

        public bool AssignTask { get; set; }

        public bool CreateTask { get; set; }

        public bool TaskOnly { get; set; }

        public long? GateWaitMs { get; set; }

        public bool? ReadBackMatches { get; set; }

        public string? Error { get; set; }

        public object Done(object result)
        {
            Action = result is IDictionary<string, object?> d && d.TryGetValue("action", out var a) && a is string s
                ? s
                : DryRun ? "dry_run" : "saved";
            if (Action == "refused")
            {
                Error = "refused";
            }

            return result;
        }
    }

    private sealed record BookingPerson(
        string? ReferenceSystemId,
        string? ResourceUid,
        string? DisplayName,
        string? Email);
}
