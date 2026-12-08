using System.Xml.Linq;
using FluentAssertions;
using Projector.ApiClient.Xml;
using Projector.Application.Tools;
using Projector.Domain.Bookings;
using Projector.Domain.Engagements;
using Projector.Domain.Exceptions;

namespace Projector.UnitTests;

/// <summary>
/// save_booking create_task: the PwsSaveProjectTask body (order, namespaces, no lock stealing), the reuse-or-create
/// rule, task type and parent checks, the position of a new task, and the error text after a partial save.
/// </summary>
public class BookingTaskTests
{
    private const string Com = "http://projectorpsa.com/DataContracts/Shared/Common/";
    private const string Sch = "http://projectorpsa.com/DataContracts/Shared/Scheduling/";

    [Fact]
    public void SaveProjectTaskEnvelope_DocumentedOrder_CommonDetail_NoLockSteal_NoWbs()
    {
        var body = ProjectorBookingEnvelopes.SaveProjectTask("ticket", new SaveProjectTaskRequest
        {
            ProjectCode = "C000123-001",
            TaskName = "Northwind: Onboarding",
            TaskTypeUid = "2300000000000000001",
            FullWbsCode = "2.11",
            PlannedDate = "2026-10-05",
            ParentTaskUid = "2400000000000000002",
            PreviousSiblingTaskUid = "2400000000000000010"
        });
        var xml = body.ToString(SaveOptions.DisableFormatting);

        var request = body.Elements().Single(e => e.Name.LocalName == "serviceRequest");
        request.Elements().Select(e => e.Name.LocalName).Should().Equal("SessionTicket", "ProjectIdentity", "ProjectTask");
        request.Elements().Single(e => e.Name.LocalName == "ProjectIdentity").Name.NamespaceName.Should().Be(Sch);

        var detail = request.Elements().Single(e => e.Name.LocalName == "ProjectTask");
        detail.Name.NamespaceName.Should().Be(Sch);
        detail.Elements().Select(e => e.Name.LocalName).Should().Equal(
            "CompletedFlag", "FullWbsCode", "OpenForTimeFlag", "ParentTaskIdentity", "PlannedEndDateTime",
            "PlannedStartDateTime", "PreviousSiblingTaskIdentity", "ProjectTaskTypeIdentity", "TaskName",
            "InheritPurchaseOrderNumberFlag");
        detail.Elements().Should().OnlyContain(e => e.Name.NamespaceName == Com);
        detail.Elements().Single(e => e.Name.LocalName == "OpenForTimeFlag").Value.Should().Be("true");
        detail.Elements().Single(e => e.Name.LocalName == "TaskName").Value.Should().Be("Northwind: Onboarding");

        detail.Elements().Single(e => e.Name.LocalName == "FullWbsCode").Value.Should().Be("2.11");
        detail.Elements().Single(e => e.Name.LocalName == "PlannedStartDateTime").Value.Should().StartWith("2026-10-05");

        // Insert only (no uid of its own); never steals a lock.
        xml.Should().NotContain("ProjectTaskUid>2300");
        xml.Should().NotContain("LocksToSteal");
        xml.Should().NotContain("StealLockFlag");
        xml.Should().NotContain("ClearFlag");
    }

    [Fact]
    public void SaveProjectTaskEnvelope_TopLevelFirstTask_LeavesOutParentAndSibling()
    {
        var body = ProjectorBookingEnvelopes.SaveProjectTask("ticket", new SaveProjectTaskRequest
        {
            ProjectCode = "C000123-001",
            TaskName = "Support",
            TaskTypeUid = "2300000000000000001",
            FullWbsCode = "1"
        });
        var detail = body.Descendants().Single(e => e.Name.LocalName == "ProjectTask");
        detail.Elements().Select(e => e.Name.LocalName).Should().Equal(
            "CompletedFlag", "FullWbsCode", "OpenForTimeFlag", "ProjectTaskTypeIdentity", "TaskName",
            "InheritPurchaseOrderNumberFlag");
    }

    [Fact]
    public void ParseSaveProjectTask_ReturnsTaskUid()
    {
        var doc = XDocument.Parse("""
            <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body>
            <PwsSaveProjectTaskResponse xmlns="http://projectorpsa.com/PwsProjectorServices/">
            <PwsSaveProjectTaskResult xmlns:a="http://projectorpsa.com/DataContracts/Shared/Scheduling/" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
            <Status xmlns="http://projectorpsa.com/CommonServices/">Ok</Status>
            <a:ProjectTaskIdentity xmlns:b="http://projectorpsa.com/DataContracts/Shared/Common/">
            <b:ExternalSystemIdentifier i:nil="true"/><b:ProjectTaskId i:nil="true"/>
            <b:ProjectTaskUid>2400000000000000099</b:ProjectTaskUid>
            </a:ProjectTaskIdentity></PwsSaveProjectTaskResult></PwsSaveProjectTaskResponse></s:Body></s:Envelope>
            """);
        ProjectorBookingParsers.ParseSaveProjectTask(doc).Should().Be("2400000000000000099");
    }

    [Fact]
    public void PlanNewTask_SameNameAtSameLevel_IsReused_NeverDuplicated()
    {
        var plan = Plan();
        var (existing, planned, error, _) = BookingToolService.PlanNewTask(
            plan, "C000123-001", "northwind   user migration", Options("Northwind"));

        error.Should().BeNull();
        planned.Should().BeNull();
        existing!.WbsCode.Should().Be("3");
    }

    [Fact]
    public void PlanNewTask_SimilarName_DoesNotRedirect_CreatesAtEndWithSimilarList()
    {
        // FindTask would match "Audit" to the only task containing it; create_task must not.
        var plan = Plan();
        var (existing, planned, error, _) = BookingToolService.PlanNewTask(
            plan, "C000123-001", "Audit", Options("Northwind"));

        error.Should().BeNull();
        existing.Should().BeNull();
        planned!.TaskName.Should().Be("Audit");
        planned.TaskTypeUid.Should().Be("T1");
        planned.ParentTaskUid.Should().BeNull();
        planned.PreviousSiblingTaskUid.Should().Be("U5", "a new top-level task goes after the last top-level task");
        planned.WbsCode.Should().Be("6");
        planned.PlannedDate.Should().Be("2026-10-05", "tasks without predecessors start on the plan start date");
        planned.SimilarTasks.Should().Equal("1 Northwind: Security Audit", "2 Northwind: License Audit");
    }

    [Fact]
    public void SimilarTasks_NeedHalfTheLongWords_ShortWordsIgnored()
    {
        var plan = Plan();
        BookingToolService.SimilarTasks(plan, "Test task - delete me 1").Should().BeEmpty(
            "'me' and '1' are too short, 'test' alone is one of three words");
        BookingToolService.SimilarTasks(plan, "Northwind Activities").Should().Equal(
            "1 Northwind: Security Audit", "2 Northwind: License Audit", "3 Northwind: User Migration");
    }

    [Fact]
    public void PlanNewTask_SameNameUnderOtherParent_IsNotReused()
    {
        var plan = Plan();
        var (existing, planned, error, _) = BookingToolService.PlanNewTask(
            plan, "C000123-001", "Design", Options("Northwind", parent: "4"));

        error.Should().BeNull();
        existing.Should().BeNull("'Design' exists only under another parent");
        planned!.ParentTaskUid.Should().Be("U4");
        planned.PreviousSiblingTaskUid.Should().Be("U42", "4.2 is the last child of 4");
        planned.WbsCode.Should().Be("4.3");
    }

    [Theory]
    [InlineData(null, "task_type is required")]
    [InlineData("Old Support", "is inactive")]
    [InlineData("Nothing like it", "is not a task type")]
    public void PlanNewTask_TaskType_MustBeAnActiveProjectType(string? type, string expected)
    {
        var (_, planned, error, _) = BookingToolService.PlanNewTask(
            Plan(), "C000123-001", "New work", Options(type));

        planned.Should().BeNull();
        error.Should().Contain(expected).And.Contain("Northwind");
    }

    [Fact]
    public void PlanNewTask_TaskType_IgnoresCaseAndPunctuation()
    {
        var (_, planned, error, _) = BookingToolService.PlanNewTask(
            Plan(), "C000123-001", "New work", Options("integration reporting"));

        error.Should().BeNull();
        planned!.TaskTypeName.Should().Be("Integration & Reporting");
    }

    [Fact]
    public void PlanNewTask_LeafParentWithRoles_IsRefused()
    {
        var (_, planned, error, _) = BookingToolService.PlanNewTask(
            Plan(), "C000123-001", "Sub task", Options("Northwind", parent: "1"));

        planned.Should().BeNull();
        error.Should().Contain("would turn it into a summary task");
    }

    [Fact]
    public void PlanNewTask_UnknownParent_IsRefused()
    {
        var (_, planned, error, _) = BookingToolService.PlanNewTask(
            Plan(), "C000123-001", "Sub task", Options("Northwind", parent: "No such parent"));

        planned.Should().BeNull();
        error.Should().Contain("was not found");
    }

    [Fact]
    public void NextWbsCode_AfterHighestAtThatLevel()
    {
        BookingToolService.NextWbsCode(null, [Task("A", "9", "A"), Task("B", "31", "B"), Task("C", "10", "C")])
            .Should().Be("32");
        BookingToolService.NextWbsCode("4", [Task("A", "4.1", "A"), Task("B", "4.10", "B"), Task("C", "4.2", "C")])
            .Should().Be("4.11");
        BookingToolService.NextWbsCode("4", []).Should().Be("4.1");
        BookingToolService.NextWbsCode(null, []).Should().Be("1");
    }

    [Fact]
    public void PlanNewTask_ParentWithoutWbsYet_LeavesTheWbsToProjector()
    {
        // A parent created minutes ago has no WBS code yet (Projector fills it later): "1" would be wrong.
        var plan = Plan();
        var fresh = new ProjectTaskPlan
        {
            ProjectCode = plan.ProjectCode,
            PlanStartDate = plan.PlanStartDate,
            TaskTypes = plan.TaskTypes,
            Tasks = [.. plan.Tasks, Task("U6", null!, "Fresh parent", previous: "U5")]
        };
        var (_, planned, error, _) = BookingToolService.PlanNewTask(
            fresh, "C000123-001", "Child", Options("Northwind", parent: "Fresh parent"));

        error.Should().BeNull();
        planned!.WbsCode.Should().BeNull();

        var body = ProjectorBookingEnvelopes.SaveProjectTask("ticket", new SaveProjectTaskRequest
        {
            ProjectCode = "C000123-001",
            TaskName = "Child",
            TaskTypeUid = "T1",
            ParentTaskUid = "U6"
        });
        body.Descendants().Any(e => e.Name.LocalName == "FullWbsCode").Should().BeFalse();
    }

    [Fact]
    public void PlanNewTask_SiblingWithoutWbsYet_LeavesTheWbsToProjector()
    {
        // Two creates in a row: the first new task has no WBS code yet, so "highest + 1" would repeat its code.
        var plan = Plan();
        var fresh = new ProjectTaskPlan
        {
            ProjectCode = plan.ProjectCode,
            PlanStartDate = plan.PlanStartDate,
            TaskTypes = plan.TaskTypes,
            Tasks = [.. plan.Tasks, Task("U6", null!, "Created a minute ago", previous: "U5")]
        };
        var (_, planned, error, _) = BookingToolService.PlanNewTask(
            fresh, "C000123-001", "Second new task", Options("Northwind"));

        error.Should().BeNull();
        planned!.WbsCode.Should().BeNull();
        planned.PreviousSiblingTaskUid.Should().Be("U6", "the position still follows the newest task");
    }

    [Fact]
    public void LastSibling_FollowsChain_ElseHighestWbs()
    {
        var chained = new List<ProjectPlanTask>
        {
            Task("U1", "1", "A"),
            Task("U3", "3", "C", previous: "U2"),
            Task("U2", "2", "B", previous: "U1")
        };
        BookingToolService.LastSibling(chained)!.TaskUid.Should().Be("U3");

        // No previous-sibling data: highest WBS, "1.10" after "1.9".
        var noChain = new List<ProjectPlanTask>
        {
            Task("A", "1.9", "A", parent: "P"),
            Task("B", "1.10", "B", parent: "P"),
            Task("C", "1.2", "C", parent: "P")
        };
        BookingToolService.LastSibling(noChain)!.TaskUid.Should().Be("B");
        BookingToolService.LastSibling([]).Should().BeNull();
    }

    [Fact]
    public void MapSaveError_AfterTaskCreated_SaysWhatWasSaved()
    {
        var locked = BookingToolService.MapSaveError(
            new ProjectorApiException("locked", "EntityAlreadyLocked"), null, false, "2400000000000000099");
        locked.ErrorCode.Should().Be(BookingToolService.ProjectLocked);
        locked.Message.Should().Contain("The task was created (task_uid 2400000000000000099)");
        locked.Message.Should().Contain("reuses what exists");

        var other = BookingToolService.MapSaveError(
            new ProjectorApiException("Something else.", "SomeError"), null, false, "2400000000000000099");
        other.ErrorCode.Should().Be("SomeError");
        other.Message.Should().StartWith("The task was created");

        var nothing = BookingToolService.MapSaveError(
            new ProjectorApiException("locked", "EntityAlreadyLocked"), null, false);
        nothing.Message.Should().Contain("Nothing was saved").And.Contain("nothing was booked");
    }

    private static BookingToolService.TaskOptions Options(string? type, string? parent = null) =>
        new(true, type, parent);

    private static ProjectTaskPlan Plan() => new()
    {
        ProjectCode = "C000123-001",
        PlanStartDate = "2026-10-05",
        TaskTypes =
        [
            new ProjectPlanTaskType { TaskTypeUid = "T1", TaskTypeName = "Northwind" },
            new ProjectPlanTaskType { TaskTypeUid = "T2", TaskTypeName = "Integration & Reporting" },
            new ProjectPlanTaskType { TaskTypeUid = "T3", TaskTypeName = "Old Support", Inactive = true }
        ],
        Tasks =
        [
            Task("U1", "1", "Northwind: Security Audit", roles: true),
            Task("U2", "2", "Northwind: License Audit", previous: "U1", roles: true),
            Task("U3", "3", "Northwind: User Migration", previous: "U2"),
            Task("U4", "4", "Build", previous: "U3"),
            Task("U41", "4.1", "Plan", parent: "U4"),
            Task("U42", "4.2", "Test", parent: "U4", previous: "U41"),
            Task("U5", "5", "Run", previous: "U4"),
            Task("U51", "5.1", "Design", parent: "U5")
        ]
    };

    private static ProjectPlanTask Task(
        string uid, string wbs, string name, string? parent = null, string? previous = null, bool roles = false) => new()
    {
        TaskUid = uid,
        WbsCode = wbs,
        TaskName = name,
        ParentTaskUid = parent,
        PreviousSiblingTaskUid = previous,
        OpenForTime = true,
        Roles = roles ? [new ProjectPlanTaskRole { RoleUid = "R1", RoleName = "Analyst" }] : []
    };
}
