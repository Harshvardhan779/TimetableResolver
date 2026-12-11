using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Timetable.Api.Data;
using Timetable.Api.Endpoints;
using Timetable.Api.Services;
using TimetableSolver;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("PostgreSql")
    ?? "";
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("Set ConnectionStrings__PostgreSql before starting the API.");
var docsPath = builder.Configuration["Data:DocsPath"];
if (string.IsNullOrWhiteSpace(docsPath))
    docsPath = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", ".docs"));
var uploadsPath = Path.Combine(builder.Environment.ContentRootPath, "App_Data");

builder.Services.AddDbContext<TimetableDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.AddScoped<ITimetableService, TimetableService>();
builder.Services.AddSingleton(new DataLoader(docsPath, uploadsPath));
builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNameCaseInsensitive = false;
    options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    options.SerializerOptions.AllowDuplicateProperties = false;
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

var frontendOrigin = builder.Configuration["Frontend:Origin"] ?? "http://localhost:3000";
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
    policy.WithOrigins(frontendOrigin)
        .AllowAnyHeader()
        .AllowAnyMethod()));

var app = builder.Build();
await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<TimetableDbContext>();
    await db.Database.EnsureCreatedAsync();
}

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseCors();

if (app.Environment.IsDevelopment())
    app.MapOpenApi();

app.MapGet("/api/health", async (TimetableDbContext db, CancellationToken cancellationToken) =>
    TypedResults.Ok(new HealthResponse(
        "healthy",
        await db.Database.CanConnectAsync(cancellationToken))))
    .WithName("GetHealth")
    .WithSummary("Check API and PostgreSQL availability")
    .Produces<HealthResponse>();

app.MapTimetableEndpoints();
app.Run();

/// <summary>Reports application and database readiness.</summary>
public sealed record HealthResponse(string Api, bool PostgreSql);
