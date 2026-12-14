using Microsoft.AspNetCore.Http.HttpResults;
using Timetable.Api.Dtos;
using Timetable.Api.Services;
using TimetableSolver;

namespace Timetable.Api.Endpoints;

public static class TimetableEndpoints
{
    public static WebApplication MapTimetableEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/timetable").WithTags("Timetable");

        group.MapGet("/data", async (ITimetableService service, CancellationToken cancellationToken) =>
                TypedResults.Ok(await service.GetDataSummaryAsync(cancellationToken)))
            .WithName("GetTimetableData")
            .WithSummary("Summarize input sections, bell schedule, and data conflicts")
            .Produces<TimetableDataResponse>();

        group.MapPost("/load-data", async (ITimetableService service, CancellationToken cancellationToken) =>
                TypedResults.Ok(await service.GetDataSummaryAsync(cancellationToken)))
            .WithName("LoadTimetableData")
            .WithSummary("Load and validate dataset; return summary and conflicts")
            .Produces<TimetableDataResponse>();

        group.MapPost("/upload-allocations", async Task<Results<Ok<TimetableDataResponse>, BadRequest<string>>> (
                IFormFile file,
                ITimetableService service,
                CancellationToken cancellationToken) =>
            {
                try
                {
                    await using var stream = file.OpenReadStream();
                    var summary = await service.UploadAllocationWorkbookAsync(
                        stream,
                        file.FileName,
                        file.Length,
                        cancellationToken);
                    return TypedResults.Ok(summary);
                }
                catch (ArgumentException ex)
                {
                    return TypedResults.BadRequest(ex.Message);
                }
            })
            .DisableAntiforgery()
            .WithName("UploadAllocationWorkbook")
            .WithSummary("Upload TEACHER_CLASS_ALLOCATION.xlsx and refresh dataset conflicts")
            .Produces<TimetableDataResponse>()
            .Produces<string>(StatusCodes.Status400BadRequest);

        group.MapDelete("/allocations", async (ITimetableService service, CancellationToken cancellationToken) =>
                TypedResults.Ok(await service.ClearUploadedAllocationWorkbookAsync(cancellationToken)))
            .WithName("ClearUploadedAllocationWorkbook")
            .WithSummary("Remove uploaded allocation workbook and revert to .docs baseline")
            .Produces<TimetableDataResponse>();

        group.MapPost("/generate", async Task<Results<Ok<TimetableRunResponse>, BadRequest<string>>> (
                GenerateTimetableRequest request,
                ITimetableService service,
                CancellationToken cancellationToken) =>
            {
                if (request.TimeLimitSeconds is < 1 or > 1800)
                    return TypedResults.BadRequest("TimeLimitSeconds must be between 1 and 1800.");

                var response = await service.GenerateAsync(request.TimeLimitSeconds, cancellationToken);
                return TypedResults.Ok(response);
            })
            .WithName("GenerateTimetable")
            .WithSummary("Generate and persist a timetable using CP-SAT")
            .WithDescription("Runs the constraint solver and stores its result in PostgreSQL.")
            .Produces<TimetableRunResponse>()
            .Produces<string>(StatusCodes.Status400BadRequest);

        group.MapGet("/current", async Task<Results<Ok<TimetableRunResponse>, NotFound>> (
                ITimetableService service,
                CancellationToken cancellationToken) =>
            {
                var current = await service.GetCurrentAsync(cancellationToken);
                return current is null ? TypedResults.NotFound() : TypedResults.Ok(current);
            })
            .WithName("GetCurrentTimetable")
            .WithSummary("Get the most recent timetable run")
            .Produces<TimetableRunResponse>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/runs", async (ITimetableService service, CancellationToken cancellationToken) =>
                TypedResults.Ok(await service.GetRunsAsync(cancellationToken)))
            .WithName("GetTimetableRuns")
            .WithSummary("List persisted solver run summaries newest-first")
            .Produces<IReadOnlyList<TimetableRunSummaryDto>>();

        group.MapGet("/runs/{id:guid}", async Task<Results<Ok<TimetableRunResponse>, NotFound>> (
                Guid id,
                ITimetableService service,
                CancellationToken cancellationToken) =>
            {
                var run = await service.GetRunByIdAsync(id, cancellationToken);
                return run is null ? TypedResults.NotFound() : TypedResults.Ok(run);
            })
            .WithName("GetTimetableRunById")
            .WithSummary("Get one persisted solver run by ID")
            .Produces<TimetableRunResponse>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapDelete("/runs/{id:guid}", async Task<Results<NoContent, NotFound>> (
                Guid id,
                ITimetableService service,
                CancellationToken cancellationToken) =>
            {
                var deleted = await service.DeleteRunAsync(id, cancellationToken);
                return deleted ? TypedResults.NoContent() : TypedResults.NotFound();
            })
            .WithName("DeleteTimetableRun")
            .WithSummary("Delete a single persisted solver run")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status404NotFound);

        group.MapDelete("/runs", async (ITimetableService service, CancellationToken cancellationToken) =>
                TypedResults.Ok(await service.ClearRunsAsync(cancellationToken)))
            .WithName("ClearTimetableRuns")
            .WithSummary("Delete all persisted solver runs from PostgreSQL")
            .Produces<ClearRunsResponse>();

        group.MapGet("/sections", async Task<Results<Ok<IReadOnlyDictionary<string, Dictionary<string, List<SlotLesson>>>>, NotFound>> (
                ITimetableService service,
                CancellationToken cancellationToken) =>
            {
                var sections = await service.GetSectionsAsync(cancellationToken);
                return sections is null ? TypedResults.NotFound() : TypedResults.Ok(sections);
            })
            .WithName("GetSectionTimetables")
            .WithSummary("Get all section timetables from the latest solver run")
            .Produces<IReadOnlyDictionary<string, Dictionary<string, List<SlotLesson>>>>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/sections/{id}", async Task<Results<Ok<SectionTimetableResponse>, NotFound>> (
                string id,
                ITimetableService service,
                CancellationToken cancellationToken) =>
            {
                var section = await service.GetSectionByIdAsync(id, cancellationToken);
                return section is null ? TypedResults.NotFound() : TypedResults.Ok(section);
            })
            .WithName("GetSectionTimetableById")
            .WithSummary("Get one section timetable by section ID or display name")
            .Produces<SectionTimetableResponse>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/teachers", async Task<Results<Ok<IReadOnlyDictionary<string, Dictionary<string, List<TeacherLesson>>>>, NotFound>> (
                ITimetableService service,
                CancellationToken cancellationToken) =>
            {
                var teachers = await service.GetTeachersAsync(cancellationToken);
                return teachers is null ? TypedResults.NotFound() : TypedResults.Ok(teachers);
            })
            .WithName("GetTeacherTimetables")
            .WithSummary("Get all teacher timetables from the latest solver run")
            .Produces<IReadOnlyDictionary<string, Dictionary<string, List<TeacherLesson>>>>()
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/conflicts", async (ITimetableService service, CancellationToken cancellationToken) =>
                TypedResults.Ok(await service.GetConflictsAsync(cancellationToken)))
            .WithName("GetTimetableConflicts")
            .WithSummary("Get data quality gaps and solver scheduling conflicts")
            .Produces<ConflictsResponse>();

        return app;
    }
}

/// <summary>Options used when generating a timetable.</summary>
public sealed record GenerateTimetableRequest
{
    /// <summary>Maximum solver runtime in seconds, from 1 through 1800.</summary>
    public int TimeLimitSeconds { get; init; } = 300;
}
