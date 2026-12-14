using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Timetable.Api.Data;
using Timetable.Api.Dtos;
using TimetableSolver;

namespace Timetable.Api.Services;

public sealed class TimetableService(
    TimetableDbContext db,
    DataLoader dataLoader,
    ILogger<TimetableService> logger) : ITimetableService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<TimetableRunResponse> GenerateAsync(
        int timeLimitSeconds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dataset = dataLoader.Load();
        var result = await Task.Run(
            () => new ConstraintSolver(dataset, timeLimitSeconds).Solve(),
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var createdAt = DateTimeOffset.UtcNow;
        var entity = new TimetableRunEntity
        {
            Id = Guid.NewGuid(),
            CreatedAt = createdAt,
            Status = result.Solver.Status,
            Success = result.Success,
            Payload = JsonSerializer.Serialize(result, JsonOptions)
        };
        db.TimetableRuns.Add(entity);
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Stored timetable run {RunId} with status {Status} and {SectionCount} scheduled sections",
            entity.Id,
            entity.Status,
            result.Summary.SectionsScheduled);

        return new TimetableRunResponse(
            entity.Id,
            entity.CreatedAt,
            entity.Status,
            entity.Success,
            result);
    }

    public async Task<TimetableRunResponse?> GetCurrentAsync(CancellationToken cancellationToken)
    {
        var entity = await db.TimetableRuns
            .AsNoTracking()
            .OrderByDescending(run => run.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        return entity is null ? null : ToRunResponse(entity);
    }

    public async Task<IReadOnlyList<TimetableRunSummaryDto>> GetRunsAsync(CancellationToken cancellationToken)
    {
        var entities = await db.TimetableRuns
            .AsNoTracking()
            .OrderByDescending(run => run.CreatedAt)
            .Take(50)
            .ToListAsync(cancellationToken);

        var summaries = new List<TimetableRunSummaryDto>(entities.Count);
        foreach (var entity in entities)
        {
            var result = JsonSerializer.Deserialize<TimetableResult>(entity.Payload, JsonOptions);
            summaries.Add(new TimetableRunSummaryDto(
                entity.Id,
                entity.CreatedAt,
                entity.Status,
                entity.Success,
                result?.Solver.WallTimeMs ?? 0,
                result?.Solver.ObjectiveValue ?? 0,
                result?.Summary.SectionsTotal ?? 0,
                result?.Summary.SectionsScheduled ?? 0,
                result?.Summary.TotalSlotsScheduled ?? 0,
                result?.Summary.TeachersInvolved ?? 0,
                result?.DataConflicts.Count ?? 0,
                result?.SchedulingConflicts.Count ?? 0,
                result?.Summary.AssignmentSource ?? ""));
        }
        return summaries;
    }

    public async Task<TimetableRunResponse?> GetRunByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        var entity = await db.TimetableRuns
            .AsNoTracking()
            .FirstOrDefaultAsync(run => run.Id == id, cancellationToken);
        return entity is null ? null : ToRunResponse(entity);
    }

    public async Task<bool> DeleteRunAsync(Guid id, CancellationToken cancellationToken)
    {
        var entity = await db.TimetableRuns.FirstOrDefaultAsync(run => run.Id == id, cancellationToken);
        if (entity is null)
            return false;

        db.TimetableRuns.Remove(entity);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<ClearRunsResponse> ClearRunsAsync(CancellationToken cancellationToken)
    {
        var deleted = await db.TimetableRuns.ExecuteDeleteAsync(cancellationToken);
        logger.LogInformation("Cleared {Count} persisted timetable runs", deleted);
        return new ClearRunsResponse(deleted);
    }

    private static TimetableRunResponse ToRunResponse(TimetableRunEntity entity)
    {
        var result = JsonSerializer.Deserialize<TimetableResult>(entity.Payload, JsonOptions)
            ?? throw new InvalidOperationException("Stored timetable run payload is invalid.");
        return new TimetableRunResponse(
            entity.Id,
            entity.CreatedAt,
            entity.Status,
            entity.Success,
            result);
    }

    public Task<TimetableDataResponse> GetDataSummaryAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dataset = dataLoader.Load();
        var weeklyCapacity = dataset.BellSchedule.WeeklyTeachingCapacity > 0
            ? dataset.BellSchedule.WeeklyTeachingCapacity
            : 52;
        var dayCount = dataset.BellSchedule.WorkingDays.Count > 0
            ? dataset.BellSchedule.WorkingDays.Count
            : 6;

        var conflicts = dataset.DataConflicts.ToList();
        var schedulableCount = 0;

        foreach (var section in dataset.Sections)
        {
            if (!dataset.Curricula.TryGetValue(section.CurriculumKey, out var curriculum))
                continue;

            var active = curriculum.Where(item => item.PeriodsPerWeek > 0).ToList();
            var complete = active.All(item =>
                dataset.Assignments.ContainsKey($"{section.Id}|{DataLoader.Normalize(item.Name)}"));
            var total = active.Sum(item => item.PeriodsPerWeek);
            if (!complete || total != weeklyCapacity)
                continue;

            var ruleConflicts = ConstraintSolver.ValidateIntrinsicSectionRules(section, active, dayCount);
            if (ruleConflicts.Count > 0)
            {
                foreach (var ruleConflict in ruleConflicts)
                {
                    conflicts.Add(new DataConflict
                    {
                        Type = "CURRICULUM_RULE_CONFLICT",
                        Section = section.DisplayName,
                        Subject = "",
                        Message = ruleConflict
                    });
                }
                continue;
            }

            schedulableCount++;
        }

        return Task.FromResult(new TimetableDataResponse(
            dataset.Sections.Count,
            schedulableCount,
            conflicts.Count,
            conflicts,
            dataset.AssignmentSource,
            dataLoader.HasUploadedWorkbook,
            dataset.UnassignedPlaceholderRows,
            dataset.ZeroWorkloadRows,
            dataset.BellSchedule));
    }

    public async Task<TimetableDataResponse> UploadAllocationWorkbookAsync(
        Stream fileStream,
        string fileName,
        long length,
        CancellationToken cancellationToken)
    {
        const long maxFileBytes = 15 * 1024 * 1024;
        if (length <= 0)
            throw new ArgumentException("Uploaded file is empty.");
        if (length > maxFileBytes)
            throw new ArgumentException("Uploaded workbook exceeds the 15 MB limit.");
        if (!Path.GetExtension(fileName).Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only .xlsx Excel workbooks are supported.");

        var targetPath = dataLoader.UploadedWorkbookPath
            ?? throw new InvalidOperationException("Upload directory is not configured.");

        using var buffer = new MemoryStream();
        await fileStream.CopyToAsync(buffer, cancellationToken);
        buffer.Position = 0;

        var validationError = DataLoader.ValidateAllocationWorkbook(buffer);
        if (validationError is not null)
            throw new ArgumentException(validationError);

        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        buffer.Position = 0;
        await using (var output = File.Create(targetPath))
        {
            await buffer.CopyToAsync(output, cancellationToken);
        }

        logger.LogInformation("Stored uploaded allocation workbook at {Path}", targetPath);
        return await GetDataSummaryAsync(cancellationToken);
    }

    public Task<TimetableDataResponse> ClearUploadedAllocationWorkbookAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (dataLoader.UploadedWorkbookPath is string path && File.Exists(path))
        {
            File.Delete(path);
            logger.LogInformation("Removed uploaded allocation workbook at {Path}", path);
        }
        return GetDataSummaryAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, Dictionary<string, List<SlotLesson>>>?> GetSectionsAsync(
        CancellationToken cancellationToken)
    {
        var current = await GetCurrentAsync(cancellationToken);
        return current?.Result.SectionTimetables;
    }

    public async Task<SectionTimetableResponse?> GetSectionByIdAsync(string id, CancellationToken cancellationToken)
    {
        var current = await GetCurrentAsync(cancellationToken);
        if (current is null)
            return null;

        var dataset = dataLoader.Load();
        var sectionMeta = dataset.Sections.FirstOrDefault(s =>
            s.Id.Equals(id, StringComparison.OrdinalIgnoreCase) ||
            s.DisplayName.Equals(id, StringComparison.OrdinalIgnoreCase));

        var lookupName = sectionMeta?.DisplayName ?? id;
        var match = current.Result.SectionTimetables.FirstOrDefault(kv =>
            kv.Key.Equals(lookupName, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(match.Key))
            return null;

        return new SectionTimetableResponse(sectionMeta?.Id ?? match.Key, match.Key, match.Value);
    }

    public async Task<IReadOnlyDictionary<string, Dictionary<string, List<TeacherLesson>>>?> GetTeachersAsync(
        CancellationToken cancellationToken)
    {
        var current = await GetCurrentAsync(cancellationToken);
        return current?.Result.TeacherTimetables;
    }

    public async Task<ConflictsResponse> GetConflictsAsync(CancellationToken cancellationToken)
    {
        var current = await GetCurrentAsync(cancellationToken);
        if (current is not null)
        {
            return new ConflictsResponse(
                current.Result.DataConflicts.Count,
                current.Result.DataConflicts,
                current.Result.SchedulingConflicts,
                current.Status);
        }

        var dataSummary = await GetDataSummaryAsync(cancellationToken);
        return new ConflictsResponse(
            dataSummary.DataConflictCount,
            dataSummary.DataConflicts,
            [],
            null);
    }
}
