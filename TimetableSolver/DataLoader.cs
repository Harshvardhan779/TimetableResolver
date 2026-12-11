using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClosedXML.Excel;

namespace TimetableSolver;

public sealed class DataLoader
{
    public const string AllocationWorkbookFileName = "TEACHER_CLASS_ALLOCATION.xlsx";
    private readonly string _docsPath;
    private readonly string? _uploadsPath;

    public DataLoader(string docsPath, string? uploadsPath = null)
    {
        _docsPath = docsPath;
        _uploadsPath = uploadsPath;
    }

    public string? UploadedWorkbookPath =>
        string.IsNullOrWhiteSpace(_uploadsPath)
            ? null
            : Path.Combine(_uploadsPath, AllocationWorkbookFileName);

    public bool HasUploadedWorkbook =>
        UploadedWorkbookPath is string path && File.Exists(path);

    public Dataset Load()
    {
        var sections = LoadSections(Path.Combine(_docsPath, "datasets", "sections.json"));
        var bellSchedule = LoadBellSchedule(Path.Combine(_docsPath, "datasets", "bell-schedule.json"));
        var rules = LoadSchedulingRules(Path.Combine(_docsPath, "datasets", "scheduling-rules.json"));

        var curricula = ParseCurriculum(
            File.ReadAllText(Path.Combine(_docsPath, "CLASS_WISE_SUBJECTS.md")));

        var teachersTextPath = Path.Combine(_docsPath, "TEACHER_CLASS_ASSIGNMENTS.md");
        var teachersMarkdown = File.ReadAllText(teachersTextPath);
        var assignmentLookups = ParseTeacherAssignments(teachersMarkdown);
        var placeholderByClass = ParsePlaceholderClasses(teachersMarkdown);
        var zeroWorkloadEntries = ParseZeroWorkloadRows(teachersMarkdown);
        var (summaryUnassigned, summaryZeroWorkload) = ParseAssignmentSummaryCounts(teachersMarkdown);

        var conflicts = new List<DataConflict>();
        var assignments = new Dictionary<string, Assignment>(StringComparer.OrdinalIgnoreCase);

        var excelPath = FindExcelPath();
        var assignmentSource = excelPath is not null
            ? (excelPath.Equals(UploadedWorkbookPath, StringComparison.OrdinalIgnoreCase)
                ? $"Uploaded {Path.GetFileName(excelPath)}"
                : Path.GetFileName(excelPath))
            : "TEACHER_CLASS_ASSIGNMENTS.md + school-sample.json (TEACHER_CLASS_ALLOCATION.xlsx missing)";

        var excelUnassignedCount = 0;
        var excelZeroWorkloadCount = 0;
        var excelAssignments = new Dictionary<string, Assignment>(StringComparer.OrdinalIgnoreCase);
        var excelUnassignedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (excelPath is not null)
        {
            LoadExcelAssignments(
                excelPath,
                sections,
                excelAssignments,
                excelUnassignedKeys,
                conflicts,
                out excelUnassignedCount,
                out excelZeroWorkloadCount);
        }

        var sampleAssignments = LoadSampleAssignments(
            Path.Combine(_docsPath, "datasets", "school-sample.json"));

        foreach (var section in sections)
        {
            if (!curricula.TryGetValue(section.CurriculumKey, out var items))
            {
                conflicts.Add(new DataConflict
                {
                    Type = "MISSING_CURRICULUM",
                    Section = section.DisplayName,
                    Subject = "",
                    Message = "No curriculum found for this section; production P4 excludes Pre-Primary/KG."
                });
                continue;
            }

            foreach (var item in items)
            {
                var normalizedSubject = Normalize(item.Name);
                var key = $"{section.Id}|{normalizedSubject}";

                if (excelPath is not null)
                {
                    if (excelAssignments.TryGetValue(key, out var excelAssignment) ||
                        TryResolveAliasedAssignment(section.Id, item.Name, excelAssignments, out excelAssignment))
                    {
                        assignments[key] = new Assignment
                        {
                            SectionId = section.Id,
                            SubjectName = item.Name,
                            Teacher = excelAssignment.Teacher,
                            PeriodsPerWeek = item.PeriodsPerWeek,
                            IsActivityGroup = item.IsActivityGroup
                        };
                        continue;
                    }

                    if (!excelUnassignedKeys.Contains(key))
                    {
                        conflicts.Add(new DataConflict
                        {
                            Type = "MISSING_TEACHER_ASSIGNMENT",
                            Section = section.DisplayName,
                            Subject = item.Name,
                            Message = "No formal teaching assignment was found in TEACHER_CLASS_ALLOCATION.xlsx."
                        });
                    }
                    continue;
                }

                if (sampleAssignments.TryGetValue(key, out var sample) ||
                    TryResolveAliasedAssignment(section.Id, item.Name, sampleAssignments, out sample))
                {
                    assignments[key] = new Assignment
                    {
                        SectionId = section.Id,
                        SubjectName = item.Name,
                        Teacher = sample.Teacher,
                        PeriodsPerWeek = item.PeriodsPerWeek,
                        IsActivityGroup = item.IsActivityGroup
                    };
                    continue;
                }

                var classKey = $"Class {section.Grade}";
                var isPlaceholder = placeholderByClass.Any(p =>
                    p.ClassKey.Equals(classKey, StringComparison.OrdinalIgnoreCase) &&
                    SubjectMatches(item.Name, p.Subject));

                if (!isPlaceholder &&
                    (assignmentLookups.TryGetValue((classKey, normalizedSubject), out var teacher) ||
                     TryResolveAliasedLookup(classKey, item.Name, assignmentLookups, out teacher)))
                {
                    assignments[key] = new Assignment
                    {
                        SectionId = section.Id,
                        SubjectName = item.Name,
                        Teacher = teacher,
                        PeriodsPerWeek = item.PeriodsPerWeek,
                        IsActivityGroup = item.IsActivityGroup
                    };
                    continue;
                }

                conflicts.Add(new DataConflict
                {
                    Type = isPlaceholder ? "UNASSIGNED_TEACHER" : "MISSING_TEACHER_ASSIGNMENT",
                    Section = section.DisplayName,
                    Subject = item.Name,
                    Message = isPlaceholder
                        ? "Formal assignment uses UNASSIGNED-TT; cannot schedule until a teacher is assigned."
                        : "No formal teaching assignment was found for this section-subject."
                });
            }
        }

        if (excelPath is null)
        {
            foreach (var zero in zeroWorkloadEntries)
            {
                conflicts.Add(new DataConflict
                {
                    Type = "ZERO_WORKLOAD",
                    Section = zero.ClassKey,
                    Subject = zero.Subject,
                    Message = $"Teacher {zero.TeacherCode} ({zero.TeacherName}) has 0 periods/week assigned; excluded per H10."
                });
            }
        }

        return new Dataset
        {
            Sections = sections,
            Curricula = curricula,
            Assignments = assignments,
            DataConflicts = conflicts,
            BellSchedule = bellSchedule,
            Rules = rules,
            UnassignedPlaceholderRows = excelPath is not null ? excelUnassignedCount : summaryUnassigned,
            ZeroWorkloadRows = excelPath is not null ? excelZeroWorkloadCount : summaryZeroWorkload,
            AssignmentSource = assignmentSource
        };
    }

    private string? FindExcelPath()
    {
        var candidates = new List<string>();
        if (UploadedWorkbookPath is string uploadedPath)
            candidates.Add(uploadedPath);
        candidates.Add(Path.Combine(_docsPath, AllocationWorkbookFileName));
        candidates.Add(Path.Combine(_docsPath, "datasets", AllocationWorkbookFileName));
        return candidates.FirstOrDefault(File.Exists);
    }

    public static string? ValidateAllocationWorkbook(Stream stream)
    {
        try
        {
            using var workbook = new XLWorkbook(stream);
            if (workbook.Worksheets.Count == 0)
                return "Workbook contains no worksheets.";

            var worksheet = workbook.Worksheets.FirstOrDefault(ws =>
                ws.Name.Contains("Section", StringComparison.OrdinalIgnoreCase)) ?? workbook.Worksheet(1);
            var headerRow = worksheet.FirstRowUsed();
            if (headerRow is null)
                return "Worksheet is empty; expected a header row with Section and Subject columns.";

            var headers = headerRow.CellsUsed()
                .Select(c => c.GetString().Trim())
                .Where(h => !string.IsNullOrEmpty(h))
                .ToList();

            var hasSection = headers.Any(h =>
                h.Replace("_", " ").Contains("section", StringComparison.OrdinalIgnoreCase) ||
                h.Replace("_", " ").Contains("display", StringComparison.OrdinalIgnoreCase));
            var hasSubject = headers.Any(h =>
                h.Replace("_", " ").Contains("subject", StringComparison.OrdinalIgnoreCase) ||
                h.Replace("_", " ").Contains("activity", StringComparison.OrdinalIgnoreCase));

            if (!hasSection || !hasSubject)
                return "Worksheet header must include Section and Subject/Activity columns.";

            return null;
        }
        catch (Exception ex)
        {
            return $"Invalid Excel (.xlsx) workbook: {ex.Message}";
        }
    }

    private static List<Section> LoadSections(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var sections = new List<Section>();
        foreach (var item in doc.RootElement.GetProperty("sections").EnumerateArray())
        {
            sections.Add(new Section
            {
                Id = item.GetProperty("id").GetString() ?? "",
                DisplayName = item.GetProperty("displayName").GetString() ?? "",
                Grade = item.GetProperty("grade").GetString() ?? "",
                SectionName = item.GetProperty("section").GetString() ?? "",
                CurriculumKey = item.GetProperty("curriculumKey").GetString() ?? "",
                Capacity = item.TryGetProperty("capacity", out var cap) ? cap.GetInt32() : 40
            });
        }
        return sections;
    }

    private static BellSchedule LoadBellSchedule(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        var scheduleName = root.GetProperty("scheduleName").GetString() ?? "Schedule-1";
        var weeklyCapacity = root.GetProperty("weeklyTeachingCapacity").GetInt32();
        var workingDays = root.GetProperty("workingDays")
            .EnumerateArray()
            .Select(d => d.GetString() ?? "")
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .ToList();

        var monToThu = ParseDayTemplate(root.GetProperty("mondayToThursday"));
        var friAndSat = ParseDayTemplate(root.GetProperty("fridayAndSaturday"));

        var daySchedules = new Dictionary<string, DaySchedule>(StringComparer.OrdinalIgnoreCase);
        foreach (var day in workingDays)
        {
            var template = day.Equals("FRIDAY", StringComparison.OrdinalIgnoreCase) ||
                           day.Equals("SATURDAY", StringComparison.OrdinalIgnoreCase)
                ? friAndSat
                : monToThu;

            daySchedules[day] = new DaySchedule
            {
                Day = day,
                TeachingPeriodsPerDay = template.TeachingPeriodsPerDay,
                TeachingPeriods = template.TeachingPeriods,
                BreakPeriods = template.BreakPeriods,
                MorningPeriods = template.MorningPeriods,
                AfterLunchPeriods = template.AfterLunchPeriods,
                SlotPairs = template.SlotPairs,
                BreakCrossingPairs = template.BreakCrossingPairs,
                ContiguousRuns = template.ContiguousRuns
            };
        }

        return new BellSchedule
        {
            ScheduleName = scheduleName,
            WorkingDays = workingDays,
            WeeklyTeachingCapacity = weeklyCapacity,
            DaySchedules = daySchedules
        };
    }

    private static DaySchedule ParseDayTemplate(JsonElement element)
    {
        var teachingPeriods = element.GetProperty("teachingPeriods").EnumerateArray()
            .Select(p => new TeachingPeriodInfo
            {
                Period = p.GetProperty("period").GetInt32(),
                Slot = p.GetProperty("slot").GetString() ?? "",
                Start = p.GetProperty("start").GetString() ?? "",
                End = p.GetProperty("end").GetString() ?? ""
            })
            .OrderBy(p => p.Period)
            .ToList();

        var rawBreaks = element.GetProperty("breakPeriods").EnumerateArray()
            .Select(b => (
                Slot: b.GetProperty("slot").GetString() ?? "",
                Start: b.GetProperty("start").GetString() ?? "",
                End: b.GetProperty("end").GetString() ?? ""))
            .ToList();

        var breakPeriods = new List<BreakPeriodInfo>();
        var breakAfterSet = new HashSet<int>();
        foreach (var brk in rawBreaks)
        {
            var before = teachingPeriods.LastOrDefault(tp => string.CompareOrdinal(tp.End, brk.Start) <= 0);
            var afterPeriod = before?.Period ?? 0;
            if (afterPeriod > 0)
                breakAfterSet.Add(afterPeriod);
            breakPeriods.Add(new BreakPeriodInfo
            {
                Slot = brk.Slot,
                Start = brk.Start,
                End = brk.End,
                AfterPeriod = afterPeriod
            });
        }

        var breakCrossingPairs = new List<(int Before, int After)>();
        var contiguousRuns = new List<List<int>>();
        var currentRun = new List<int>();
        foreach (var tp in teachingPeriods)
        {
            currentRun.Add(tp.Period);
            if (breakAfterSet.Contains(tp.Period))
            {
                var next = teachingPeriods.FirstOrDefault(n => n.Period == tp.Period + 1);
                if (next is not null)
                    breakCrossingPairs.Add((tp.Period, next.Period));
                contiguousRuns.Add(currentRun);
                currentRun = [];
            }
        }
        if (currentRun.Count > 0)
            contiguousRuns.Add(currentRun);

        var slotPairs = new List<(int First, int Second)>();
        foreach (var run in contiguousRuns)
        {
            for (var i = 0; i + 1 < run.Count; i += 2)
                slotPairs.Add((run[i], run[i + 1]));
        }

        return new DaySchedule
        {
            TeachingPeriodsPerDay = element.GetProperty("teachingPeriodsPerDay").GetInt32(),
            TeachingPeriods = teachingPeriods,
            BreakPeriods = breakPeriods,
            MorningPeriods = element.GetProperty("morningPeriods").EnumerateArray().Select(x => x.GetInt32()).ToList(),
            AfterLunchPeriods = element.GetProperty("afterLunchPeriods").EnumerateArray().Select(x => x.GetInt32()).ToList(),
            SlotPairs = slotPairs,
            BreakCrossingPairs = breakCrossingPairs,
            ContiguousRuns = contiguousRuns
        };
    }

    private static SchedulingRulesConfig LoadSchedulingRules(string path)
    {
        if (!File.Exists(path))
            return new SchedulingRulesConfig();

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var mathWeight = 10;
        var maxOneGames = true;
        var maxOneLibrary = true;
        var maxTwoConsecGames = true;

        if (doc.RootElement.TryGetProperty("soft", out var softRules))
        {
            foreach (var rule in softRules.EnumerateArray())
            {
                var code = rule.TryGetProperty("code", out var c) ? c.GetString() : "";
                if (code == "math_morning_preference" && rule.TryGetProperty("penaltyWeight", out var w))
                    mathWeight = w.GetInt32();
                else if (code == "max_one_games_per_day")
                    maxOneGames = true;
                else if (code == "max_one_library_per_day")
                    maxOneLibrary = true;
                else if (code == "max_two_consecutive_games")
                    maxTwoConsecGames = true;
            }
        }

        return new SchedulingRulesConfig
        {
            MathMorningPenaltyWeight = mathWeight,
            EnforceMaxOneGamesPerDay = maxOneGames,
            EnforceMaxOneLibraryPerDay = maxOneLibrary,
            EnforceMaxTwoConsecutiveGames = maxTwoConsecGames,
            ExcludePrePrimary = true,
            BookActivityInstructors = false
        };
    }

    private static void LoadExcelAssignments(
        string excelPath,
        List<Section> sections,
        Dictionary<string, Assignment> excelAssignments,
        HashSet<string> excelUnassignedKeys,
        List<DataConflict> conflicts,
        out int unassignedCount,
        out int zeroWorkloadCount)
    {
        unassignedCount = 0;
        zeroWorkloadCount = 0;

        using var workbook = new XLWorkbook(excelPath);
        var worksheet = workbook.Worksheets.FirstOrDefault(ws =>
            ws.Name.Contains("Section", StringComparison.OrdinalIgnoreCase)) ?? workbook.Worksheet(1);

        var headerRow = worksheet.FirstRowUsed();
        if (headerRow is null)
            return;

        var headers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var cell in headerRow.CellsUsed())
        {
            var text = cell.GetString().Trim();
            if (!string.IsNullOrEmpty(text))
                headers[text] = cell.Address.ColumnNumber;
        }

        int Col(params string[] names)
        {
            foreach (var name in names)
            {
                var match = headers.FirstOrDefault(h =>
                    h.Key.Replace("_", " ").Contains(name, StringComparison.OrdinalIgnoreCase));
                if (match.Value > 0)
                    return match.Value;
            }
            return -1;
        }

        var sectionCol = Col("section", "display");
        var subjectCol = Col("subject", "activity");
        var codeCol = Col("code", "employee");
        var nameCol = Col("teacher name", "teacher", "staff");
        var workloadCol = Col("workload", "periods");

        if (sectionCol <= 0 || subjectCol <= 0)
            return;

        var sectionByName = sections.ToDictionary(s => Normalize(s.DisplayName), s => s);
        var sectionById = sections.ToDictionary(s => s.Id, s => s, StringComparer.OrdinalIgnoreCase);

        foreach (var row in worksheet.RowsUsed().Skip(1))
        {
            var rawSection = row.Cell(sectionCol).GetString().Trim();
            var subject = row.Cell(subjectCol).GetString().Trim();
            if (string.IsNullOrWhiteSpace(rawSection) || string.IsNullOrWhiteSpace(subject))
                continue;

            Section? matchedSection = null;
            if (!sectionById.TryGetValue(rawSection, out matchedSection))
                sectionByName.TryGetValue(Normalize(rawSection), out matchedSection);
            if (matchedSection is null)
            {
                var normalizedAlt = Normalize(rawSection.Replace("Class ", "Grade ", StringComparison.OrdinalIgnoreCase));
                sectionByName.TryGetValue(normalizedAlt, out matchedSection);
            }
            if (matchedSection is null)
                continue;

            var teacherCode = codeCol > 0 ? row.Cell(codeCol).GetString().Trim() : "";
            var teacherName = nameCol > 0 ? row.Cell(nameCol).GetString().Trim() : "";
            var workload = 0;
            if (workloadCol > 0)
            {
                var rawW = row.Cell(workloadCol).GetString().Trim();
                int.TryParse(rawW, NumberStyles.Integer, CultureInfo.InvariantCulture, out workload);
            }

            var key = $"{matchedSection.Id}|{Normalize(subject)}";

            if (teacherCode.Equals("UNASSIGNED-TT", StringComparison.OrdinalIgnoreCase) ||
                teacherName.Contains("UNASSIGNED", StringComparison.OrdinalIgnoreCase) ||
                (string.IsNullOrWhiteSpace(teacherCode) && string.IsNullOrWhiteSpace(teacherName)))
            {
                unassignedCount++;
                excelUnassignedKeys.Add(key);
                conflicts.Add(new DataConflict
                {
                    Type = "UNASSIGNED_TEACHER",
                    Section = matchedSection.DisplayName,
                    Subject = subject,
                    Message = "Assignment row uses UNASSIGNED-TT — cannot schedule until teacher assigned."
                });
                continue;
            }

            if (workload <= 0)
            {
                zeroWorkloadCount++;
                conflicts.Add(new DataConflict
                {
                    Type = "ZERO_WORKLOAD",
                    Section = matchedSection.DisplayName,
                    Subject = subject,
                    Message = $"Teacher {teacherCode} ({teacherName}) has 0 periods/week assigned; excluded per H10."
                });
                continue;
            }

            excelAssignments[key] = new Assignment
            {
                SectionId = matchedSection.Id,
                SubjectName = subject,
                Teacher = new Teacher
                {
                    Id = teacherCode,
                    Code = teacherCode,
                    Name = string.IsNullOrWhiteSpace(teacherName) ? teacherCode : teacherName
                },
                PeriodsPerWeek = workload
            };
        }
    }

    private static Dictionary<string, List<CurriculumItem>> ParseCurriculum(string markdown)
    {
        var result = new Dictionary<string, List<CurriculumItem>>(StringComparer.OrdinalIgnoreCase);
        string? classKey = null;
        foreach (var line in markdown.Split('\n'))
        {
            var trimmed = line.Trim();
            var heading = Regex.Match(trimmed, @"^### (Class \d+) \[C\d+\]");
            if (heading.Success)
            {
                classKey = heading.Groups[1].Value;
                result[classKey] = [];
                continue;
            }

            if (classKey == null || !trimmed.StartsWith("|"))
                continue;

            var fields = trimmed.Split('|', StringSplitOptions.TrimEntries)
                .Where(v => v.Length > 0).ToArray();
            if (fields.Length != 4 ||
                fields[0].Equals("Type", StringComparison.OrdinalIgnoreCase) ||
                fields[0].StartsWith("---"))
                continue;

            if (!int.TryParse(fields[2], out var ppd) ||
                !int.TryParse(fields[3], out var ppw))
                continue;

            result[classKey].Add(new CurriculumItem
            {
                Type = fields[0],
                Name = fields[1],
                PeriodsPerDay = ppd,
                PeriodsPerWeek = ppw
            });
        }
        return result;
    }

    private static Dictionary<(string, string), Teacher> ParseTeacherAssignments(string markdown)
    {
        var result = new Dictionary<(string, string), Teacher>();
        string? code = null;
        string? name = null;

        foreach (var rawLine in markdown.Split('\n'))
        {
            var line = rawLine.Trim();
            var heading = Regex.Match(line, @"^### `([^`]+)` — (.+)$");
            if (heading.Success)
            {
                code = heading.Groups[1].Value;
                name = heading.Groups[2].Value;
                continue;
            }

            if (code == null || name == null)
                continue;

            var fields = line.Split('|', StringSplitOptions.TrimEntries)
                .Where(v => v.Length > 0).ToArray();
            if (fields.Length != 4 ||
                !fields[0].StartsWith("Class ", StringComparison.OrdinalIgnoreCase) ||
                fields[0].Contains(':'))
                continue;

            var classKey = fields[0];
            var subject = fields[2];
            if (int.TryParse(fields[3], out var workload) && workload > 0)
            {
                result[(classKey, Normalize(subject))] = new Teacher
                {
                    Id = code,
                    Code = code,
                    Name = name
                };
            }
        }
        return result;
    }

    private static List<(string ClassKey, string Subject)> ParsePlaceholderClasses(string markdown)
    {
        var result = new List<(string, string)>();
        var inUnassigned = false;
        foreach (var rawLine in markdown.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("### `UNASSIGNED-TT`", StringComparison.OrdinalIgnoreCase))
            {
                inUnassigned = true;
                continue;
            }
            if (inUnassigned && line.StartsWith("---"))
                break;
            if (!inUnassigned)
                continue;

            var fields = line.Split('|', StringSplitOptions.TrimEntries)
                .Where(v => v.Length > 0).ToArray();
            if (fields.Length == 3 && fields[0].StartsWith("Class ", StringComparison.OrdinalIgnoreCase))
                result.Add((fields[0], fields[2]));
        }
        return result;
    }

    private static List<(string TeacherCode, string TeacherName, string ClassKey, string Subject)> ParseZeroWorkloadRows(string markdown)
    {
        var result = new List<(string, string, string, string)>();
        string? code = null;
        string? name = null;

        foreach (var rawLine in markdown.Split('\n'))
        {
            var line = rawLine.Trim();
            var heading = Regex.Match(line, @"^### `([^`]+)` — (.+)$");
            if (heading.Success)
            {
                code = heading.Groups[1].Value;
                name = heading.Groups[2].Value;
                continue;
            }

            if (code is null || name is null)
                continue;

            var fields = line.Split('|', StringSplitOptions.TrimEntries)
                .Where(v => v.Length > 0).ToArray();
            if (fields.Length == 4 &&
                fields[0].StartsWith("Class ", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(fields[3], out var workload) &&
                workload <= 0)
            {
                result.Add((code, name, fields[0], fields[2]));
            }
        }
        return result;
    }

    private static (int Unassigned, int ZeroWorkload) ParseAssignmentSummaryCounts(string markdown)
    {
        var unassigned = 92;
        var zero = 142;

        var uMatch = Regex.Match(markdown, @"\|\s*Placeholder rows \(`UNASSIGNED-TT`\)\s*\|\s*(\d+)\s*\|");
        if (uMatch.Success && int.TryParse(uMatch.Groups[1].Value, out var u))
            unassigned = u;

        var zMatch = Regex.Match(markdown, @"\|\s*Zero-workload active rows\s*\|\s*(\d+)\s*\|");
        if (zMatch.Success && int.TryParse(zMatch.Groups[1].Value, out var z))
            zero = z;

        return (unassigned, zero);
    }

    private static Dictionary<string, Assignment> LoadSampleAssignments(string path)
    {
        var result = new Dictionary<string, Assignment>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path))
            return result;

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var teachersById = new Dictionary<string, Teacher>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in doc.RootElement.GetProperty("teachers").EnumerateArray())
        {
            var id = t.GetProperty("id").GetString() ?? "";
            teachersById[id] = new Teacher
            {
                Id = id,
                Code = t.GetProperty("code").GetString() ?? "",
                Name = t.GetProperty("name").GetString() ?? "",
                MaxPeriodsPerDay = t.TryGetProperty("maxPeriodsPerDay", out var mpd) ? mpd.GetInt32() : null,
                MaxPeriodsPerWeek = t.TryGetProperty("maxPeriodsPerWeek", out var mpw) ? mpw.GetInt32() : null
            };
        }

        foreach (var section in doc.RootElement.GetProperty("classSections").EnumerateArray())
        {
            var id = section.GetProperty("id").GetString() ?? "";
            foreach (var item in section.GetProperty("curriculum").EnumerateArray())
            {
                var name = item.GetProperty("name").GetString() ?? "";
                var teacherId = item.GetProperty("teacherId").GetString() ?? "";
                if (!teachersById.TryGetValue(teacherId, out var teacher))
                    continue;

                result[$"{id}|{Normalize(name)}"] = new Assignment
                {
                    SectionId = id,
                    SubjectName = name,
                    Teacher = teacher,
                    PeriodsPerWeek = item.GetProperty("periodsPerWeek").GetInt32()
                };
            }
        }
        return result;
    }

    private static bool SubjectMatches(string curriculumSubject, string targetSubject)
    {
        if (Normalize(curriculumSubject) == Normalize(targetSubject))
            return true;

        return curriculumSubject.Split(['/', '&'], StringSplitOptions.TrimEntries)
            .Any(part => Normalize(part) == Normalize(targetSubject));
    }

    private static bool TryResolveAliasedAssignment(
        string sectionId,
        string subjectName,
        Dictionary<string, Assignment> assignments,
        out Assignment assignment)
    {
        foreach (var part in subjectName.Split(['/', '&'], StringSplitOptions.TrimEntries))
        {
            if (assignments.TryGetValue($"{sectionId}|{Normalize(part)}", out var found))
            {
                assignment = found;
                return true;
            }
        }
        assignment = new Assignment();
        return false;
    }

    private static bool TryResolveAliasedLookup(
        string classKey,
        string subjectName,
        Dictionary<(string, string), Teacher> assignmentLookups,
        out Teacher teacher)
    {
        foreach (var part in subjectName.Split(['/', '&'], StringSplitOptions.TrimEntries))
        {
            if (assignmentLookups.TryGetValue((classKey, Normalize(part)), out var found))
            {
                teacher = found;
                return true;
            }
        }
        teacher = new Teacher();
        return false;
    }

    public static string Normalize(string value)
    {
        value = value.Replace("/", " ").Replace("&", " ");
        value = Regex.Replace(value, @"\s+", " ").Trim();
        return value.ToLowerInvariant();
    }
}
