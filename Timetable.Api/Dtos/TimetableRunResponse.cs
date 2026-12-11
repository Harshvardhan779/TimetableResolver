using TimetableSolver;

namespace Timetable.Api.Dtos;

/// <summary>Represents a generated timetable run and its solver output.</summary>
public sealed record TimetableRunResponse(
    Guid Id,
    DateTimeOffset CreatedAt,
    string Status,
    bool Success,
    TimetableResult Result);

/// <summary>Reports timetable data availability, bell schedule metadata, and known data conflicts.</summary>
public sealed record TimetableDataResponse(
    int SectionsTotal,
    int SectionsSchedulable,
    int DataConflictCount,
    IReadOnlyList<DataConflict> DataConflicts,
    string AssignmentSource,
    bool HasUploadedWorkbook,
    int UnassignedPlaceholderRows,
    int ZeroWorkloadRows,
    BellSchedule BellSchedule);

/// <summary>Reports one section's scheduled weekly timetable.</summary>
public sealed record SectionTimetableResponse(
    string SectionId,
    string Section,
    IReadOnlyDictionary<string, List<SlotLesson>> Days);

/// <summary>Reports data quality conflicts and solver scheduling conflicts.</summary>
public sealed record ConflictsResponse(
    int DataConflictCount,
    IReadOnlyList<DataConflict> DataConflicts,
    IReadOnlyList<string> SchedulingConflicts,
    string? SolverStatus);
