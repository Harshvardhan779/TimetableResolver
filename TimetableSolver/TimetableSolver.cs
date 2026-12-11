using Google.OrTools.Sat;

namespace TimetableSolver;

public sealed class ConstraintSolver
{
    private readonly Dataset _dataset;
    private readonly int _timeLimitSeconds;
    private readonly bool _skipInfeasibleSections;

    public ConstraintSolver(Dataset dataset, int timeLimitSeconds, bool skipInfeasibleSections = true)
    {
        _dataset = dataset;
        _timeLimitSeconds = timeLimitSeconds;
        _skipInfeasibleSections = skipInfeasibleSections;
    }

    public TimetableResult Solve()
    {
        var bell = _dataset.BellSchedule.WorkingDays.Count > 0
            ? _dataset.BellSchedule
            : CreateDefaultBellSchedule();
        var days = bell.WorkingDays;
        var weeklyCapacity = bell.WeeklyTeachingCapacity > 0 ? bell.WeeklyTeachingCapacity : 52;

        var candidateSections = new List<(Section Section, List<CurriculumItem> Items)>();
        var dataConflicts = _dataset.DataConflicts.ToList();
        var schedulingConflicts = new List<string>();

        foreach (var section in _dataset.Sections)
        {
            if (!_dataset.Curricula.TryGetValue(section.CurriculumKey, out var items))
                continue;

            var activeItems = items.Where(i => i.PeriodsPerWeek > 0).ToList();
            var complete = activeItems.All(i =>
                _dataset.Assignments.ContainsKey($"{section.Id}|{DataLoader.Normalize(i.Name)}"));
            var total = activeItems.Sum(i => i.PeriodsPerWeek);
            if (!complete || total != weeklyCapacity)
                continue;

            var sectionIssues = ValidateIntrinsicSectionRules(section, activeItems, days.Count);
            if (sectionIssues.Count > 0)
            {
                schedulingConflicts.AddRange(sectionIssues);
                foreach (var issue in sectionIssues)
                {
                    dataConflicts.Add(new DataConflict
                    {
                        Type = "CURRICULUM_RULE_CONFLICT",
                        Section = section.DisplayName,
                        Subject = "",
                        Message = issue
                    });
                }
                if (_skipInfeasibleSections)
                    continue;
            }

            candidateSections.Add((section, activeItems));
        }

        // Pre-solve teacher capacity diagnostics (excluding simultaneous activity groups per T6/AC8).
        var teacherLoads = new Dictionary<string, (Teacher Teacher, int Periods, HashSet<string> Sections)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (section, items) in candidateSections)
        {
            foreach (var item in items)
            {
                if (!_dataset.Assignments.TryGetValue($"{section.Id}|{DataLoader.Normalize(item.Name)}", out var assignment))
                    continue;
                if (assignment.IsActivityGroup && !_dataset.Rules.BookActivityInstructors)
                    continue;

                var code = assignment.Teacher.Code;
                if (!teacherLoads.TryGetValue(code, out var entry))
                    entry = (assignment.Teacher, 0, new HashSet<string>());
                entry.Periods += item.PeriodsPerWeek;
                entry.Sections.Add(section.DisplayName);
                teacherLoads[code] = entry;
            }
        }

        foreach (var (_, entry) in teacherLoads)
        {
            var maxCap = Math.Min(weeklyCapacity, entry.Teacher.MaxPeriodsPerWeek ?? weeklyCapacity);
            if (entry.Periods > maxCap)
            {
                schedulingConflicts.Add(
                    $"Teacher {entry.Teacher.Code} ({entry.Teacher.Name}): {entry.Periods} periods required across {string.Join(", ", entry.Sections)} but max capacity is {maxCap}.");
            }
        }

        var model = new CpModel();
        var vars = new Dictionary<(string SectionId, string Subject, string Day, int Period), IntVar>();
        var objectiveTerms = new List<LinearExpr>();

        foreach (var (section, items) in candidateSections)
        {
            foreach (var item in items)
            {
                foreach (var day in days)
                {
                    var daySchedule = bell.DaySchedules[day];
                    foreach (var tp in daySchedule.TeachingPeriods)
                    {
                        var key = (section.Id, item.Name, day, tp.Period);
                        vars[key] = model.NewBoolVar($"{section.Id}_{DataLoader.Normalize(item.Name)}_{day}_{tp.Period}");
                    }
                }
            }
        }

        // H3 & H4: Exactly one curriculum lesson in every valid teaching slot (breaks have no variables).
        foreach (var (section, items) in candidateSections)
        {
            if (items.Count == 0)
                continue;

            foreach (var day in days)
            {
                var daySchedule = bell.DaySchedules[day];
                foreach (var tp in daySchedule.TeachingPeriods)
                {
                    var slotVars = items
                        .Select(item => vars[(section.Id, item.Name, day, tp.Period)])
                        .Cast<ILiteral>()
                        .ToArray();
                    model.AddExactlyOne(slotVars);
                }
            }
        }

        foreach (var (section, items) in candidateSections)
        {
            foreach (var item in items)
            {
                // H8: Weekly curriculum totals met.
                var weekVars = (from day in days
                                from tp in bell.DaySchedules[day].TeachingPeriods
                                select vars[(section.Id, item.Name, day, tp.Period)]).ToArray();
                model.Add(LinearExpr.Sum(weekVars) == item.PeriodsPerWeek);

                // H7 & B3b: Daily period cap strictly enforced.
                foreach (var day in days)
                {
                    var dayVars = bell.DaySchedules[day].TeachingPeriods
                        .Select(tp => vars[(section.Id, item.Name, day, tp.Period)])
                        .ToArray();
                    model.Add(LinearExpr.Sum(dayVars) <= item.PeriodsPerDay);

                    // H6: Day restrictions honored.
                    if (item.DayRestrictions.Count > 0 &&
                        !item.DayRestrictions.Contains(day, StringComparer.OrdinalIgnoreCase))
                    {
                        foreach (var v in dayVars)
                            model.Add(v == 0);
                    }

                    // H9: Activity fixedSlots honored.
                    if (item.FixedSlots.Count > 0)
                    {
                        var dayFixed = item.FixedSlots
                            .Where(fs => fs.Day.Equals(day, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        if (dayFixed.Count == 0)
                        {
                            foreach (var v in dayVars)
                                model.Add(v == 0);
                        }
                        else if (dayFixed.All(fs => fs.Period.HasValue))
                        {
                            var allowedPeriods = dayFixed.Select(fs => fs.Period!.Value).ToHashSet();
                            foreach (var tp in bell.DaySchedules[day].TeachingPeriods)
                            {
                                if (!allowedPeriods.Contains(tp.Period))
                                    model.Add(vars[(section.Id, item.Name, day, tp.Period)] == 0);
                            }
                        }
                    }
                }

                // G1: Games and Library cannot use first pair (periods 1 and 2).
                if (IsGamesOrLibrary(item.Name) || item.RestrictedPeriods.Count > 0)
                {
                    var blocked = item.RestrictedPeriods.Count > 0 ? item.RestrictedPeriods : [1, 2];
                    foreach (var day in days)
                    foreach (var period in blocked)
                    {
                        if (vars.TryGetValue((section.Id, item.Name, day, period), out var v))
                            model.Add(v == 0);
                    }
                }

                // H2: Teacher off-days honored when populated.
                if (_dataset.Assignments.TryGetValue($"{section.Id}|{DataLoader.Normalize(item.Name)}", out var itemAssignment) &&
                    itemAssignment.Teacher.OffDays.Count > 0)
                {
                    foreach (var offDay in itemAssignment.Teacher.OffDays)
                    {
                        if (!bell.DaySchedules.TryGetValue(offDay, out var offSchedule))
                            continue;
                        foreach (var tp in offSchedule.TeachingPeriods)
                            model.Add(vars[(section.Id, item.Name, offDay.ToUpperInvariant(), tp.Period)] == 0);
                    }
                }

                // H5 & B1: Block subjects (PeriodsPerDay >= 2) occupy consecutive non-break slot pairs.
                if (item.PeriodsPerDay >= 2)
                {
                    var singletonSlots = new List<IntVar>();
                    foreach (var day in days)
                    {
                        var daySchedule = bell.DaySchedules[day];
                        var pairedPeriods = new HashSet<int>();
                        foreach (var (first, second) in daySchedule.SlotPairs)
                        {
                            pairedPeriods.Add(first);
                            pairedPeriods.Add(second);
                            var left = vars[(section.Id, item.Name, day, first)];
                            var right = vars[(section.Id, item.Name, day, second)];
                            var pair = model.NewBoolVar($"pair_{section.Id}_{DataLoader.Normalize(item.Name)}_{day}_{first}");
                            var leftSingle = model.NewBoolVar($"single_l_{section.Id}_{DataLoader.Normalize(item.Name)}_{day}_{first}");
                            var rightSingle = model.NewBoolVar($"single_r_{section.Id}_{DataLoader.Normalize(item.Name)}_{day}_{second}");
                            model.Add(left + right == 2 * pair + leftSingle + rightSingle);
                            singletonSlots.Add(leftSingle);
                            singletonSlots.Add(rightSingle);
                        }

                        foreach (var tp in daySchedule.TeachingPeriods)
                        {
                            if (!pairedPeriods.Contains(tp.Period))
                                singletonSlots.Add(vars[(section.Id, item.Name, day, tp.Period)]);
                        }
                    }
                    model.Add(LinearExpr.Sum(singletonSlots) == item.PeriodsPerWeek % 2);
                }

                // PR-MATH: Prefer Mathematics in morning periods (periods 1-4 on Mon-Thu).
                if (item.Name.Equals("Mathematics", StringComparison.OrdinalIgnoreCase) &&
                    _dataset.Rules.MathMorningPenaltyWeight > 0)
                {
                    foreach (var day in days.Where(d => !d.Equals("FRIDAY", StringComparison.OrdinalIgnoreCase) &&
                                                        !d.Equals("SATURDAY", StringComparison.OrdinalIgnoreCase)))
                    {
                        var daySchedule = bell.DaySchedules[day];
                        var morningSet = daySchedule.MorningPeriods.ToHashSet();
                        foreach (var tp in daySchedule.TeachingPeriods)
                        {
                            if (!morningSet.Contains(tp.Period))
                                objectiveTerms.Add(vars[(section.Id, item.Name, day, tp.Period)] * _dataset.Rules.MathMorningPenaltyWeight);
                        }
                    }
                }
            }

            // L1 & B4: Same-first-word subjects cannot appear on the same day for the same section.
            foreach (var group in items
                         .GroupBy(i => i.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant())
                         .Where(g => g.Count() > 1))
            {
                foreach (var day in days)
                {
                    var presenceVars = new List<IntVar>();
                    foreach (var item in group)
                    {
                        var dayVars = bell.DaySchedules[day].TeachingPeriods
                            .Select(tp => vars[(section.Id, item.Name, day, tp.Period)])
                            .ToArray();
                        var presence = model.NewBoolVar($"l1_{section.Id}_{DataLoader.Normalize(item.Name)}_{day}");
                        model.Add(LinearExpr.Sum(dayVars) <= item.PeriodsPerDay * presence);
                        model.Add(LinearExpr.Sum(dayVars) >= presence);
                        presenceVars.Add(presence);
                    }
                    model.Add(LinearExpr.Sum(presenceVars) <= 1);
                }
            }

            // G2 & DB-RULE: Class 11/12 Games+Library same-day ban, max 1/day soft/hard, max 2 consecutive Games.
            foreach (var day in days)
            {
                var daySchedule = bell.DaySchedules[day];
                var gamesItems = items.Where(i => i.Name.Contains("Games", StringComparison.OrdinalIgnoreCase)).ToList();
                var libraryItems = items.Where(i => i.Name.Contains("Library", StringComparison.OrdinalIgnoreCase)).ToList();

                if (section.Grade is "11" or "12")
                {
                    var exclusiveGames = gamesItems
                        .Where(i => !i.Name.Contains("Library", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    var exclusiveLibrary = libraryItems
                        .Where(i => !i.Name.Contains("Games", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (exclusiveGames.Count > 0 && exclusiveLibrary.Count > 0)
                    {
                        var gPresence = BuildDayPresence(model, vars, section.Id, exclusiveGames, daySchedule, day, "g2g");
                        var lPresence = BuildDayPresence(model, vars, section.Id, exclusiveLibrary, daySchedule, day, "g2l");
                        model.Add(gPresence + lPresence <= 1);
                    }
                }

                foreach (var gItem in gamesItems)
                {
                    var dayVars = daySchedule.TeachingPeriods
                        .Select(tp => vars[(section.Id, gItem.Name, day, tp.Period)])
                        .ToArray();
                    if (_dataset.Rules.EnforceMaxOneGamesPerDay && gItem.PeriodsPerDay == 1)
                        model.Add(LinearExpr.Sum(dayVars) <= 1);

                    if (_dataset.Rules.EnforceMaxTwoConsecutiveGames)
                    {
                        foreach (var run in daySchedule.ContiguousRuns.Where(r => r.Count >= 3))
                        {
                            for (var i = 0; i + 2 < run.Count; i++)
                            {
                                model.Add(vars[(section.Id, gItem.Name, day, run[i])] +
                                          vars[(section.Id, gItem.Name, day, run[i + 1])] +
                                          vars[(section.Id, gItem.Name, day, run[i + 2])] <= 2);
                            }
                        }
                    }
                }

                foreach (var lItem in libraryItems)
                {
                    if (_dataset.Rules.EnforceMaxOneLibraryPerDay && lItem.PeriodsPerDay == 1)
                    {
                        var dayVars = daySchedule.TeachingPeriods
                            .Select(tp => vars[(section.Id, lItem.Name, day, tp.Period)])
                            .ToArray();
                        model.Add(LinearExpr.Sum(dayVars) <= 1);
                    }
                }
            }

            // L2: Subject cannot span last slot before break AND first slot after break.
            foreach (var item in items)
            foreach (var day in days)
            {
                foreach (var (before, after) in bell.DaySchedules[day].BreakCrossingPairs)
                {
                    model.Add(vars[(section.Id, item.Name, day, before)] +
                              vars[(section.Id, item.Name, day, after)] <= 1);
                }
            }

            // L3: Max 3 consecutive slots with the same subject (breaks interrupt count).
            foreach (var item in items)
            foreach (var day in days)
            {
                foreach (var run in bell.DaySchedules[day].ContiguousRuns.Where(r => r.Count >= 4))
                {
                    for (var i = 0; i + 3 < run.Count; i++)
                    {
                        model.Add(vars[(section.Id, item.Name, day, run[i])] +
                                  vars[(section.Id, item.Name, day, run[i + 1])] +
                                  vars[(section.Id, item.Name, day, run[i + 2])] +
                                  vars[(section.Id, item.Name, day, run[i + 3])] <= 3);
                    }
                }
            }
        }

        // H1 & T2: Formal assigned teacher cannot be double-booked across sections (T6/AC8 excludes activity groups).
        var activeTeacherKeys = _dataset.Assignments
            .Where(a => candidateSections.Any(s => s.Section.Id == a.Value.SectionId) &&
                        (_dataset.Rules.BookActivityInstructors || !a.Value.IsActivityGroup))
            .GroupBy(a => a.Value.Teacher.Code)
            .ToList();

        foreach (var teacherGroup in activeTeacherKeys)
        {
            var teacherInfo = teacherGroup.First().Value.Teacher;
            var allTeacherWeekVars = new List<IntVar>();

            foreach (var day in days)
            {
                var dayTeacherVars = new List<IntVar>();
                foreach (var tp in bell.DaySchedules[day].TeachingPeriods)
                {
                    var slotTeacherVars = new List<IntVar>();
                    foreach (var entry in teacherGroup)
                    {
                        var key = (entry.Value.SectionId, entry.Value.SubjectName, day, tp.Period);
                        if (vars.TryGetValue(key, out var v))
                            slotTeacherVars.Add(v);
                    }

                    if (slotTeacherVars.Count > 1)
                        model.AddAtMostOne(slotTeacherVars.Cast<ILiteral>());

                    dayTeacherVars.AddRange(slotTeacherVars);
                }

                if (teacherInfo.MaxPeriodsPerDay is int maxPerDay && dayTeacherVars.Count > 0)
                    model.Add(LinearExpr.Sum(dayTeacherVars) <= maxPerDay);

                allTeacherWeekVars.AddRange(dayTeacherVars);
            }

            if (teacherInfo.MaxPeriodsPerWeek is int maxPerWeek && allTeacherWeekVars.Count > 0)
                model.Add(LinearExpr.Sum(allTeacherWeekVars) <= maxPerWeek);
        }

        if (objectiveTerms.Count > 0)
            model.Minimize(LinearExpr.Sum(objectiveTerms.ToArray()));

        var solver = new CpSolver();
        solver.StringParameters = $"max_time_in_seconds:{_timeLimitSeconds} num_search_workers:8";
        var start = DateTimeOffset.UtcNow;
        var status = candidateSections.Count > 0 ? solver.Solve(model) : CpSolverStatus.Infeasible;
        var wallTime = (long)(DateTimeOffset.UtcNow - start).TotalMilliseconds;

        var statusName = status.ToString();
        var sectionTimetables = new Dictionary<string, Dictionary<string, List<SlotLesson>>>();
        var teacherTimetables = new Dictionary<string, Dictionary<string, List<TeacherLesson>>>();
        var resultIsFeasible = candidateSections.Count > 0 && status is CpSolverStatus.Feasible or CpSolverStatus.Optimal;

        if (resultIsFeasible)
        {
            foreach (var (section, items) in candidateSections)
            {
                var byDay = new Dictionary<string, List<SlotLesson>>();
                foreach (var day in days)
                {
                    var list = new List<SlotLesson>();
                    foreach (var tp in bell.DaySchedules[day].TeachingPeriods)
                    {
                        var selectedItem = items.First(item =>
                            solver.Value(vars[(section.Id, item.Name, day, tp.Period)]) == 1);
                        var assignment = _dataset.Assignments[$"{section.Id}|{DataLoader.Normalize(selectedItem.Name)}"];
                        list.Add(new SlotLesson
                        {
                            Period = tp.Period,
                            Slot = tp.Slot,
                            Start = tp.Start,
                            End = tp.End,
                            Subject = selectedItem.Name,
                            TeacherCode = assignment.Teacher.Code,
                            TeacherName = assignment.Teacher.Name,
                            IsActivity = selectedItem.IsActivityGroup
                        });

                        if (!teacherTimetables.TryGetValue(assignment.Teacher.Name, out var teacherDays))
                        {
                            teacherDays = [];
                            teacherTimetables[assignment.Teacher.Name] = teacherDays;
                        }
                        if (!teacherDays.TryGetValue(day, out var lessons))
                        {
                            lessons = [];
                            teacherDays[day] = lessons;
                        }
                        lessons.Add(new TeacherLesson
                        {
                            Period = tp.Period,
                            Slot = tp.Slot,
                            Section = section.DisplayName,
                            Subject = selectedItem.Name,
                            IsActivity = selectedItem.IsActivityGroup
                        });
                    }
                    byDay[day] = list;
                }
                sectionTimetables[section.DisplayName] = byDay;
            }
        }
        else if (schedulingConflicts.Count == 0)
        {
            schedulingConflicts.Add(
                statusName.Equals("INFEASIBLE", StringComparison.OrdinalIgnoreCase)
                    ? "No feasible timetable satisfies the formal assignments and mandatory CP-SAT constraints."
                    : $"Solver ended with status {statusName}; increase the time limit or review data conflicts.");
        }

        var totalSlots = sectionTimetables.Values.Sum(d => d.Values.Sum(v => v.Count));
        var objective = resultIsFeasible && objectiveTerms.Count > 0 ? (long)solver.ObjectiveValue : 0;

        var violatedSoft = new List<string>();
        if (resultIsFeasible && objective > 0)
        {
            var nonMorningMath = objective / Math.Max(1, _dataset.Rules.MathMorningPenaltyWeight);
            violatedSoft.Add($"PR-MATH: {nonMorningMath} Mathematics period(s) placed outside Mon–Thu morning periods 1–4 (penalty {objective}).");
        }

        return new TimetableResult
        {
            Success = resultIsFeasible,
            Solver = new SolverInfo
            {
                Status = statusName.ToUpperInvariant(),
                WallTimeMs = wallTime,
                TimeLimitSeconds = _timeLimitSeconds,
                ObjectiveValue = objective
            },
            Summary = new SummaryInfo
            {
                SectionsTotal = _dataset.Sections.Count,
                SectionsScheduled = sectionTimetables.Count,
                TotalSlotsScheduled = totalSlots,
                TeachersInvolved = teacherTimetables.Count,
                UnassignedPlaceholderRows = _dataset.UnassignedPlaceholderRows,
                ZeroWorkloadRows = _dataset.ZeroWorkloadRows,
                AssignmentSource = _dataset.AssignmentSource
            },
            DataConflicts = dataConflicts,
            SchedulingConflicts = schedulingConflicts,
            SectionTimetables = sectionTimetables,
            TeacherTimetables = teacherTimetables,
            Validation = new ValidationInfo
            {
                HardConstraintsSatisfied = resultIsFeasible,
                SoftConstraintPenalty = objective,
                ViolatedSoftConstraints = violatedSoft,
                EnforcedRules =
                [
                    "H1", "H2", "H3", "H4", "H5", "H6", "H7", "H8", "H9", "H10",
                    "G1", "G2", "L1", "L2", "L3", "B1", "B3b", "B4", "T2", "DATA-1", "PR-MATH"
                ],
                DocumentedAssumptions =
                [
                    "T6/AC8: Activity group instructors are not teacher-booked across sections (simultaneous school-wide activities).",
                    "H2: Teacher availability dataset is empty; teachers are treated as available unless offDays are configured.",
                    "R1/R2/R5: Specialist lab rooms are empty in the dataset; room-type rules are inactive.",
                    "P4: Pre-Primary/KG sections without curriculum in CLASS_WISE_SUBJECTS.md are reported as MISSING_CURRICULUM."
                ]
            }
        };
    }

    public static List<string> ValidateIntrinsicSectionRules(Section section, List<CurriculumItem> items, int workingDaysCount)
    {
        var issues = new List<string>();
        foreach (var group in items
                     .GroupBy(i => i.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant())
                     .Where(g => g.Count() > 1))
        {
            var minDaysNeeded = group.Sum(i => (int)Math.Ceiling(i.PeriodsPerWeek / (double)Math.Max(1, i.PeriodsPerDay)));
            if (minDaysNeeded > workingDaysCount)
            {
                var breakdown = string.Join(", ", group.Select(i => $"{i.Name}: {i.PeriodsPerWeek} ppw / {i.PeriodsPerDay} ppd"));
                issues.Add(
                    $"Section {section.DisplayName}: L1 same-first-word rule ({breakdown}) requires {minDaysNeeded} exclusive days in a {workingDaysCount}-day week.");
            }
        }

        // H5/B1 + H7 parity check: each ppd=1 subject needs singleton partners from other subjects to fill 2-slot pairs.
        var totalSingletonCapacity = items.Sum(i => i.PeriodsPerDay >= 2 ? i.PeriodsPerWeek % 2 : i.PeriodsPerWeek);
        foreach (var single in items.Where(i => i.PeriodsPerDay == 1 && i.PeriodsPerWeek > 0))
        {
            var partnerSingletons = totalSingletonCapacity - single.PeriodsPerWeek;
            if (partnerSingletons < single.PeriodsPerWeek)
            {
                issues.Add(
                    $"Section {section.DisplayName}: H5/B1 block parity + H7 daily cap conflict — {single.Name} ({single.PeriodsPerWeek} ppw, max 1/day) requires {single.PeriodsPerWeek} partner singleton slot(s) from other subjects, but only {partnerSingletons} exist.");
            }
        }

        return issues;
    }

    private static IntVar BuildDayPresence(
        CpModel model,
        Dictionary<(string SectionId, string Subject, string Day, int Period), IntVar> vars,
        string sectionId,
        List<CurriculumItem> items,
        DaySchedule daySchedule,
        string day,
        string prefix)
    {
        var allDayVars = items
            .SelectMany(item => daySchedule.TeachingPeriods.Select(tp => vars[(sectionId, item.Name, day, tp.Period)]))
            .ToArray();
        var presence = model.NewBoolVar($"{prefix}_{sectionId}_{day}");
        var maxSum = items.Sum(i => i.PeriodsPerDay);
        model.Add(LinearExpr.Sum(allDayVars) <= maxSum * presence);
        model.Add(LinearExpr.Sum(allDayVars) >= presence);
        return presence;
    }

    private static bool IsGamesOrLibrary(string name) =>
        name.Contains("Games", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Library", StringComparison.OrdinalIgnoreCase);

    private static BellSchedule CreateDefaultBellSchedule()
    {
        var days = new List<string> { "MONDAY", "TUESDAY", "WEDNESDAY", "THURSDAY", "FRIDAY", "SATURDAY" };
        var daySchedules = new Dictionary<string, DaySchedule>(StringComparer.OrdinalIgnoreCase);
        foreach (var day in days)
        {
            var isLong = day is "FRIDAY" or "SATURDAY";
            var count = isLong ? 10 : 8;
            var periods = Enumerable.Range(1, count).Select(p => new TeachingPeriodInfo
            {
                Period = p,
                Slot = $"{(p + 1) / 2}{(p % 2 == 1 ? "A" : "B")}"
            }).ToList();
            var pairs = new List<(int, int)>();
            for (var p = 1; p < count; p += 2)
                pairs.Add((p, p + 1));

            daySchedules[day] = new DaySchedule
            {
                Day = day,
                TeachingPeriodsPerDay = count,
                TeachingPeriods = periods,
                MorningPeriods = [1, 2, 3, 4],
                AfterLunchPeriods = Enumerable.Range(5, count - 4).ToList(),
                SlotPairs = pairs,
                BreakCrossingPairs = isLong ? [(2, 3), (4, 5)] : [(2, 3), (4, 5), (6, 7)],
                ContiguousRuns = isLong
                    ? [[1, 2], [3, 4], [5, 6, 7, 8, 9, 10]]
                    : [[1, 2], [3, 4], [5, 6], [7, 8]]
            };
        }

        return new BellSchedule
        {
            ScheduleName = "Schedule-1",
            WorkingDays = days,
            WeeklyTeachingCapacity = 52,
            DaySchedules = daySchedules
        };
    }
}
