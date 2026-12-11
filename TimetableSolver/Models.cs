namespace TimetableSolver;

public sealed class Section
{
    public string Id { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Grade { get; init; } = "";
    public string SectionName { get; init; } = "";
    public string CurriculumKey { get; init; } = "";
    public int Capacity { get; init; }
}

public sealed class FixedSlot
{
    public string Day { get; init; } = "";
    public int? Period { get; init; }
}

public sealed class CurriculumItem
{
    public string Name { get; init; } = "";
    public int PeriodsPerDay { get; init; }
    public int PeriodsPerWeek { get; init; }
    public string Type { get; init; } = "Subject";
    public bool IsActivityGroup => Type.Contains("Activity", StringComparison.OrdinalIgnoreCase);
    public List<string> DayRestrictions { get; init; } = [];
    public List<FixedSlot> FixedSlots { get; init; } = [];
    public List<int> RestrictedPeriods { get; init; } = [];
}

public sealed class Teacher
{
    public string Id { get; init; } = "";
    public string Code { get; init; } = "";
    public string Name { get; init; } = "";
    public int? MaxPeriodsPerDay { get; init; }
    public int? MaxPeriodsPerWeek { get; init; }
    public HashSet<string> OffDays { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class Assignment
{
    public string SectionId { get; init; } = "";
    public string SubjectName { get; init; } = "";
    public Teacher Teacher { get; init; } = new();
    public int PeriodsPerWeek { get; init; }
    public bool IsActivityGroup { get; init; }
}

public sealed class TeachingPeriodInfo
{
    public int Period { get; init; }
    public string Slot { get; init; } = "";
    public string Start { get; init; } = "";
    public string End { get; init; } = "";
}

public sealed class BreakPeriodInfo
{
    public string Slot { get; init; } = "";
    public string Start { get; init; } = "";
    public string End { get; init; } = "";
    public int AfterPeriod { get; init; }
}

public sealed class DaySchedule
{
    public string Day { get; init; } = "";
    public int TeachingPeriodsPerDay { get; init; }
    public List<TeachingPeriodInfo> TeachingPeriods { get; init; } = [];
    public List<BreakPeriodInfo> BreakPeriods { get; init; } = [];
    public List<int> MorningPeriods { get; init; } = [];
    public List<int> AfterLunchPeriods { get; init; } = [];
    public List<(int First, int Second)> SlotPairs { get; init; } = [];
    public List<(int Before, int After)> BreakCrossingPairs { get; init; } = [];
    public List<List<int>> ContiguousRuns { get; init; } = [];
}

public sealed class BellSchedule
{
    public string ScheduleName { get; init; } = "Schedule-1";
    public List<string> WorkingDays { get; init; } = [];
    public int WeeklyTeachingCapacity { get; init; } = 52;
    public Dictionary<string, DaySchedule> DaySchedules { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class SchedulingRulesConfig
{
    public int MathMorningPenaltyWeight { get; init; } = 10;
    public bool EnforceMaxOneGamesPerDay { get; init; } = true;
    public bool EnforceMaxOneLibraryPerDay { get; init; } = true;
    public bool EnforceMaxTwoConsecutiveGames { get; init; } = true;
    public bool ExcludePrePrimary { get; init; } = true;
    public bool BookActivityInstructors { get; init; } = false;
}

public sealed class Dataset
{
    public List<Section> Sections { get; init; } = [];
    public Dictionary<string, List<CurriculumItem>> Curricula { get; init; } = [];
    public Dictionary<string, Assignment> Assignments { get; init; } = [];
    public List<DataConflict> DataConflicts { get; init; } = [];
    public BellSchedule BellSchedule { get; init; } = new();
    public SchedulingRulesConfig Rules { get; init; } = new();
    public int UnassignedPlaceholderRows { get; init; }
    public int ZeroWorkloadRows { get; init; }
    public string AssignmentSource { get; init; } = "";
}

public sealed class DataConflict
{
    public string Type { get; init; } = "";
    public string Section { get; init; } = "";
    public string Subject { get; init; } = "";
    public string Message { get; init; } = "";
}

public sealed class TimetableResult
{
    public bool Success { get; init; }
    public SolverInfo Solver { get; init; } = new();
    public SummaryInfo Summary { get; init; } = new();
    public List<DataConflict> DataConflicts { get; init; } = [];
    public List<string> SchedulingConflicts { get; init; } = [];
    public Dictionary<string, Dictionary<string, List<SlotLesson>>> SectionTimetables { get; init; } = [];
    public Dictionary<string, Dictionary<string, List<TeacherLesson>>> TeacherTimetables { get; init; } = [];
    public ValidationInfo Validation { get; init; } = new();
}

public sealed class SolverInfo
{
    public string Engine { get; init; } = "Google OR-Tools CP-SAT";
    public string Status { get; init; } = "";
    public long WallTimeMs { get; init; }
    public int TimeLimitSeconds { get; init; }
    public long ObjectiveValue { get; init; }
}

public sealed class SummaryInfo
{
    public int SectionsTotal { get; init; }
    public int SectionsScheduled { get; init; }
    public int TotalSlotsScheduled { get; init; }
    public int TeachersInvolved { get; init; }
    public int UnassignedPlaceholderRows { get; init; }
    public int ZeroWorkloadRows { get; init; }
    public string AssignmentSource { get; init; } = "";
}

public sealed class SlotLesson
{
    public int Period { get; init; }
    public string Slot { get; init; } = "";
    public string Start { get; init; } = "";
    public string End { get; init; } = "";
    public string Subject { get; init; } = "";
    public string TeacherCode { get; init; } = "";
    public string TeacherName { get; init; } = "";
    public bool IsActivity { get; init; }
}

public sealed class TeacherLesson
{
    public int Period { get; init; }
    public string Slot { get; init; } = "";
    public string Section { get; init; } = "";
    public string Subject { get; init; } = "";
    public bool IsActivity { get; init; }
}

public sealed class ValidationInfo
{
    public bool HardConstraintsSatisfied { get; init; }
    public long SoftConstraintPenalty { get; init; }
    public List<string> ViolatedSoftConstraints { get; init; } = [];
    public List<string> EnforcedRules { get; init; } = [];
    public List<string> DocumentedAssumptions { get; init; } = [];
}
