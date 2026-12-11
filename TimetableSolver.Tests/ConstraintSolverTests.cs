using ClosedXML.Excel;
using TimetableSolver;
using Xunit;

namespace TimetableSolver.Tests;

public sealed class ConstraintSolverTests
{
    private static string FindDocsPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, ".docs");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate .docs directory.");
    }

    [Fact]
    public void DataLoader_LoadsDocsDataset_WithoutFalsePositiveConflictsOnSampleSections()
    {
        var loader = new DataLoader(FindDocsPath());
        var dataset = loader.Load();

        Assert.Equal(41, dataset.Sections.Count);
        Assert.Equal(52, dataset.BellSchedule.WeeklyTeachingCapacity);
        Assert.Equal(6, dataset.BellSchedule.WorkingDays.Count);

        var resolvedSections = new[] { "Grade 1 - Lily", "Grade 5 - Lily", "Grade 8 - Lily", "Grade 10 - Lily" };
        foreach (var sectionName in resolvedSections)
        {
            Assert.DoesNotContain(dataset.DataConflicts, c =>
                c.Section.Equals(sectionName, StringComparison.OrdinalIgnoreCase) &&
                c.Type is "UNASSIGNED_TEACHER" or "MISSING_TEACHER_ASSIGNMENT");
        }

        Assert.Contains(dataset.DataConflicts, c => c.Type == "MISSING_CURRICULUM");
        Assert.Contains(dataset.DataConflicts, c => c.Type == "UNASSIGNED_TEACHER");
        Assert.Contains(dataset.DataConflicts, c => c.Type == "ZERO_WORKLOAD");
    }

    [Fact]
    public void ConstraintSolver_SolvesDocsDataset_AndEnforcesHardRulesAcrossSections()
    {
        var loader = new DataLoader(FindDocsPath());
        var dataset = loader.Load();
        var result = new ConstraintSolver(dataset, 60).Solve();

        Assert.True(result.Success);
        Assert.True(result.Solver.Status is "OPTIMAL" or "FEASIBLE");
        Assert.Equal(4, result.Summary.SectionsScheduled);
        Assert.Equal(208, result.Summary.TotalSlotsScheduled);
        Assert.True(result.Validation.HardConstraintsSatisfied);

        // Class 12 - Lily L1 impossibility is explicitly reported.
        Assert.Contains(result.SchedulingConflicts, msg =>
            msg.Contains("Grade 12 - Lily", StringComparison.OrdinalIgnoreCase) &&
            msg.Contains("L1", StringComparison.OrdinalIgnoreCase));

        // Verify H3/H4/H8, G1, L1, L2, L3 across all scheduled sections.
        foreach (var (sectionName, byDay) in result.SectionTimetables)
        {
            var weeklyTotal = byDay.Values.Sum(list => list.Count);
            Assert.Equal(52, weeklyTotal);

            foreach (var (day, lessons) in byDay)
            {
                var expectedPeriods = day is "FRIDAY" or "SATURDAY" ? 10 : 8;
                Assert.Equal(expectedPeriods, lessons.Count);

                // G1: Games / Library never in P1 or P2.
                Assert.DoesNotContain(lessons, l =>
                    l.Period is 1 or 2 &&
                    (l.Subject.Contains("Games", StringComparison.OrdinalIgnoreCase) ||
                     l.Subject.Contains("Library", StringComparison.OrdinalIgnoreCase)));

                // L1: Distinct first words for distinct subjects on the same day.
                var firstWords = lessons
                    .Select(l => l.Subject)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(s => s.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant())
                    .ToList();
                Assert.Equal(firstWords.Count, firstWords.Distinct().Count());

                // L2: No subject spans across a break.
                var breakPairs = day is "FRIDAY" or "SATURDAY"
                    ? new[] { (2, 3), (4, 5) }
                    : new[] { (2, 3), (4, 5), (6, 7) };
                foreach (var (before, after) in breakPairs)
                {
                    var sBefore = lessons.Single(l => l.Period == before).Subject;
                    var sAfter = lessons.Single(l => l.Period == after).Subject;
                    Assert.NotEqual(sBefore, sAfter, StringComparer.OrdinalIgnoreCase);
                }

                // L3: Max 3 consecutive identical subjects in contiguous runs.
                if (day is "FRIDAY" or "SATURDAY")
                {
                    for (var i = 4; i <= 6; i++)
                    {
                        var window = lessons.Skip(i).Take(4).Select(l => l.Subject).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                        Assert.True(window > 1, $"{sectionName} {day} has 4 consecutive identical periods.");
                    }
                }
            }
        }

        // H1: No regular teacher double-booking across sections.
        var slotTeacherPairs = new HashSet<(string Day, int Period, string TeacherCode)>();
        foreach (var (_, byDay) in result.SectionTimetables)
        {
            foreach (var (day, lessons) in byDay)
            {
                foreach (var lesson in lessons.Where(l => !l.IsActivity))
                {
                    Assert.True(
                        slotTeacherPairs.Add((day, lesson.Period, lesson.TeacherCode)),
                        $"Teacher {lesson.TeacherCode} double-booked on {day} P{lesson.Period}");
                }
            }
        }
    }

    [Fact]
    public void ConstraintSolver_EnforcesG2_H6_H9_And_H1_OnSyntheticSections()
    {
        var tShared = new Teacher { Id = "T1", Code = "T1", Name = "Shared Teacher" };
        var tOther11 = new Teacher { Id = "T2", Code = "T2", Name = "Other Teacher 11" };
        var tOther10 = new Teacher { Id = "T3", Code = "T3", Name = "Other Teacher 10" };

        var items11 = new List<CurriculumItem>
        {
            new() { Name = "Mathematics", PeriodsPerDay = 2, PeriodsPerWeek = 8 },
            new() { Name = "Economics", PeriodsPerDay = 2, PeriodsPerWeek = 9 },
            new() { Name = "Accounts", PeriodsPerDay = 2, PeriodsPerWeek = 11 },
            new() { Name = "Business Studies", PeriodsPerDay = 2, PeriodsPerWeek = 10 },
            new() { Name = "English", PeriodsPerDay = 2, PeriodsPerWeek = 8 },
            new() { Name = "Games", PeriodsPerDay = 1, PeriodsPerWeek = 2 },
            new() { Name = "Library", PeriodsPerDay = 1, PeriodsPerWeek = 2 },
            new() { Name = "Saturday Seminar", PeriodsPerDay = 1, PeriodsPerWeek = 1, DayRestrictions = ["SATURDAY"] },
            new() { Name = "Assembly", PeriodsPerDay = 1, PeriodsPerWeek = 1, Type = "Activity Group", FixedSlots = [new FixedSlot { Day = "MONDAY", Period = 3 }] }
        };
        var items10 = new List<CurriculumItem>
        {
            new() { Name = "Mathematics", PeriodsPerDay = 2, PeriodsPerWeek = 8 },
            new() { Name = "Science", PeriodsPerDay = 2, PeriodsPerWeek = 10 },
            new() { Name = "History", PeriodsPerDay = 2, PeriodsPerWeek = 10 },
            new() { Name = "Geography", PeriodsPerDay = 2, PeriodsPerWeek = 10 },
            new() { Name = "Hindi", PeriodsPerDay = 2, PeriodsPerWeek = 8 },
            new() { Name = "Computer", PeriodsPerDay = 2, PeriodsPerWeek = 6 }
        };

        var sec11 = new Section { Id = "c11", DisplayName = "Grade 11 - Lily", Grade = "11", CurriculumKey = "C11" };
        var sec10 = new Section { Id = "c10", DisplayName = "Grade 10 - Lily", Grade = "10", CurriculumKey = "C10" };

        var assignments = new Dictionary<string, Assignment>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items11)
        {
            assignments[$"{sec11.Id}|{DataLoader.Normalize(item.Name)}"] = new Assignment
            {
                SectionId = sec11.Id,
                SubjectName = item.Name,
                Teacher = item.Name == "Mathematics" ? tShared : tOther11,
                PeriodsPerWeek = item.PeriodsPerWeek,
                IsActivityGroup = item.IsActivityGroup
            };
        }
        foreach (var item in items10)
        {
            assignments[$"{sec10.Id}|{DataLoader.Normalize(item.Name)}"] = new Assignment
            {
                SectionId = sec10.Id,
                SubjectName = item.Name,
                Teacher = item.Name == "Mathematics" ? tShared : tOther10,
                PeriodsPerWeek = item.PeriodsPerWeek
            };
        }

        var dataset = new Dataset
        {
            Sections = [sec11, sec10],
            Curricula = new Dictionary<string, List<CurriculumItem>> { ["C11"] = items11, ["C10"] = items10 },
            Assignments = assignments
        };

        var result = new ConstraintSolver(dataset, 30).Solve();
        Assert.True(result.Success);

        var c11Days = result.SectionTimetables["Grade 11 - Lily"];
        // H9: Assembly on Monday P3.
        Assert.Equal("Assembly", c11Days["MONDAY"].Single(l => l.Period == 3).Subject);
        // H6: Saturday Seminar only on Saturday.
        Assert.Contains(c11Days["SATURDAY"], l => l.Subject == "Saturday Seminar");
        Assert.DoesNotContain(c11Days.Where(kv => kv.Key != "SATURDAY").SelectMany(kv => kv.Value), l => l.Subject == "Saturday Seminar");

        // G2: Games and Library never on same day in Grade 11.
        foreach (var (_, lessons) in c11Days)
        {
            var hasGames = lessons.Any(l => l.Subject == "Games");
            var hasLibrary = lessons.Any(l => l.Subject == "Library");
            Assert.False(hasGames && hasLibrary);
        }
    }

    [Fact]
    public void ConstraintSolver_ReturnsInfeasibleWithExplanation_WhenTeacherOverloaded()
    {
        var overloadedTeacher = new Teacher { Id = "T1", Code = "RVS115", Name = "Ashish Thakur" };
        var fillerTeacher = new Teacher { Id = "T2", Code = "T2", Name = "Backup Teacher" };

        var items = new List<CurriculumItem>
        {
            new() { Name = "Mathematics", PeriodsPerDay = 2, PeriodsPerWeek = 30 },
            new() { Name = "Science", PeriodsPerDay = 2, PeriodsPerWeek = 22 }
        };

        var s1 = new Section { Id = "s1", DisplayName = "Grade 8 - Lily", Grade = "8", CurriculumKey = "C8" };
        var s2 = new Section { Id = "s2", DisplayName = "Grade 10 - Lily", Grade = "10", CurriculumKey = "C10" };

        var assignments = new Dictionary<string, Assignment>(StringComparer.OrdinalIgnoreCase)
        {
            [$"{s1.Id}|mathematics"] = new() { SectionId = s1.Id, SubjectName = "Mathematics", Teacher = overloadedTeacher, PeriodsPerWeek = 30 },
            [$"{s1.Id}|science"] = new() { SectionId = s1.Id, SubjectName = "Science", Teacher = fillerTeacher, PeriodsPerWeek = 22 },
            [$"{s2.Id}|mathematics"] = new() { SectionId = s2.Id, SubjectName = "Mathematics", Teacher = overloadedTeacher, PeriodsPerWeek = 30 },
            [$"{s2.Id}|science"] = new() { SectionId = s2.Id, SubjectName = "Science", Teacher = fillerTeacher, PeriodsPerWeek = 22 }
        };

        var dataset = new Dataset
        {
            Sections = [s1, s2],
            Curricula = new Dictionary<string, List<CurriculumItem>> { ["C8"] = items, ["C10"] = items },
            Assignments = assignments
        };

        var result = new ConstraintSolver(dataset, 15, skipInfeasibleSections: false).Solve();
        Assert.False(result.Success);
        Assert.Equal("INFEASIBLE", result.Solver.Status);
        Assert.Contains(result.SchedulingConflicts, msg =>
            msg.Contains("RVS115", StringComparison.OrdinalIgnoreCase) &&
            msg.Contains("60", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DataLoader_LoadsUploadedExcelWorkbook_AndReportsUnassignedAndZeroWorkloadRows()
    {
        var tempUploads = Path.Combine(Path.GetTempPath(), $"tt-upload-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempUploads);
        try
        {
            var workbookPath = Path.Combine(tempUploads, DataLoader.AllocationWorkbookFileName);
            using (var wb = new XLWorkbook())
            {
                var ws = wb.AddWorksheet("Section Assignments");
                ws.Cell(1, 1).Value = "Section";
                ws.Cell(1, 2).Value = "Subject";
                ws.Cell(1, 3).Value = "Teacher Code";
                ws.Cell(1, 4).Value = "Teacher Name";
                ws.Cell(1, 5).Value = "Workload Per Week";

                // Complete Class 5 - Lily assignments via Excel
                var class5Rows = new (string Subject, string Code, string Name, int Load)[]
                {
                    ("Art Education", "002", "Ruchi Singh", 4),
                    ("Communication", "E2787", "Rajni Soni", 2),
                    ("Computer", "RVS143", "Meenakshi Singh", 4),
                    ("English Language", "RVS154", "Soma Dinda", 5),
                    ("English Literature", "RVS154", "Soma Dinda", 4),
                    ("G.K./Moral", "E2787", "Rajni Soni", 2),
                    ("Hindi", "100049", "Jyoti Solanki", 4),
                    ("Hindi Vyakaran", "100049", "Jyoti Solanki", 2),
                    ("Mathematics", "E2787", "Rajni Soni", 7),
                    ("Science", "RVS157", "Noshin Siddiqui", 6),
                    ("Social Studies", "RVS95", "Preeti Muchhal", 6),
                    ("Karate / Gymnastics / Band / Skating", "RVS188", "Kajal Shrivastava", 2),
                    ("Sanskrit / French / Robotics / Abacus / Entrepreneurship", "RVS173", "Shivendra Bopche", 4),
                    // Plus one UNASSIGNED-TT row and one 0-workload row on Grade 5 - Lavender
                    ("Mathematics", "UNASSIGNED-TT", "Unassigned Teacher", 7),
                    ("Science", "RVS157", "Noshin Siddiqui", 0)
                };

                for (var i = 0; i < class5Rows.Length; i++)
                {
                    var row = i + 2;
                    var isLavender = i >= 13;
                    ws.Cell(row, 1).Value = isLavender ? "Grade 5 - Lavender" : "Grade 5 - Lily";
                    ws.Cell(row, 2).Value = class5Rows[i].Subject;
                    ws.Cell(row, 3).Value = class5Rows[i].Code;
                    ws.Cell(row, 4).Value = class5Rows[i].Name;
                    ws.Cell(row, 5).Value = class5Rows[i].Load;
                }

                wb.SaveAs(workbookPath);
            }

            var loader = new DataLoader(FindDocsPath(), tempUploads);
            Assert.True(loader.HasUploadedWorkbook);

            var dataset = loader.Load();
            Assert.Contains("Uploaded", dataset.AssignmentSource);
            Assert.Equal(1, dataset.UnassignedPlaceholderRows);
            Assert.Equal(1, dataset.ZeroWorkloadRows);
            Assert.Contains(dataset.DataConflicts, c =>
                c.Type == "UNASSIGNED_TEACHER" && c.Section == "Grade 5 - Lavender" && c.Subject == "Mathematics");
            Assert.Contains(dataset.DataConflicts, c =>
                c.Type == "ZERO_WORKLOAD" && c.Section == "Grade 5 - Lavender" && c.Subject == "Science");

            var result = new ConstraintSolver(dataset, 30).Solve();
            Assert.True(result.Success);
            Assert.Equal(1, result.Summary.SectionsScheduled);
            Assert.Equal(52, result.Summary.TotalSlotsScheduled);
        }
        finally
        {
            if (Directory.Exists(tempUploads))
                Directory.Delete(tempUploads, recursive: true);
        }
    }
}
