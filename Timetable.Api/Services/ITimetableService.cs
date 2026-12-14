using Timetable.Api.Dtos;
using TimetableSolver;

namespace Timetable.Api.Services;

public interface ITimetableService
{
    Task<TimetableRunResponse> GenerateAsync(int timeLimitSeconds, CancellationToken cancellationToken);
    Task<TimetableRunResponse?> GetCurrentAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<TimetableRunSummaryDto>> GetRunsAsync(CancellationToken cancellationToken);
    Task<TimetableRunResponse?> GetRunByIdAsync(Guid id, CancellationToken cancellationToken);
    Task<bool> DeleteRunAsync(Guid id, CancellationToken cancellationToken);
    Task<ClearRunsResponse> ClearRunsAsync(CancellationToken cancellationToken);
    Task<TimetableDataResponse> GetDataSummaryAsync(CancellationToken cancellationToken);
    Task<TimetableDataResponse> UploadAllocationWorkbookAsync(Stream fileStream, string fileName, long length, CancellationToken cancellationToken);
    Task<TimetableDataResponse> ClearUploadedAllocationWorkbookAsync(CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<string, Dictionary<string, List<SlotLesson>>>?> GetSectionsAsync(CancellationToken cancellationToken);
    Task<SectionTimetableResponse?> GetSectionByIdAsync(string id, CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<string, Dictionary<string, List<TeacherLesson>>>?> GetTeachersAsync(CancellationToken cancellationToken);
    Task<ConflictsResponse> GetConflictsAsync(CancellationToken cancellationToken);
}
