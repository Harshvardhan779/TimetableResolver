"use client";

import { useCallback, useEffect, useMemo, useRef, useState, type ChangeEvent } from "react";
import styles from "./page.module.css";

type BreakPeriodInfo = { slot: string; start: string; end: string; afterPeriod: number };
type DaySchedule = {
  day: string;
  teachingPeriodsPerDay: number;
  breakPeriods: BreakPeriodInfo[];
};
type BellSchedule = {
  scheduleName: string;
  workingDays: string[];
  weeklyTeachingCapacity: number;
  daySchedules: Record<string, DaySchedule>;
};

type DataConflict = { type: string; section: string; subject: string; message: string };

type DataSummary = {
  sectionsTotal: number;
  sectionsSchedulable: number;
  dataConflictCount: number;
  dataConflicts: DataConflict[];
  assignmentSource?: string;
  hasUploadedWorkbook?: boolean;
  unassignedPlaceholderRows?: number;
  zeroWorkloadRows?: number;
  bellSchedule?: BellSchedule;
};

type Lesson = {
  period: number;
  slot?: string;
  start?: string;
  end?: string;
  subject: string;
  teacherCode: string;
  teacherName: string;
  isActivity?: boolean;
};

type TeacherLesson = {
  period: number;
  slot?: string;
  section: string;
  subject: string;
  isActivity?: boolean;
};

type TimetableResult = {
  success: boolean;
  solver: { engine: string; status: string; wallTimeMs: number; timeLimitSeconds: number; objectiveValue?: number };
  summary: {
    sectionsTotal: number;
    sectionsScheduled: number;
    totalSlotsScheduled: number;
    teachersInvolved: number;
    unassignedPlaceholderRows: number;
    zeroWorkloadRows: number;
    assignmentSource?: string;
  };
  dataConflicts: DataConflict[];
  schedulingConflicts?: string[];
  sectionTimetables: Record<string, Record<string, Lesson[]>>;
  teacherTimetables: Record<string, Record<string, TeacherLesson[]>>;
  validation?: {
    hardConstraintsSatisfied: boolean;
    softConstraintPenalty: number;
    violatedSoftConstraints?: string[];
    enforcedRules?: string[];
    documentedAssumptions?: string[];
  };
};

type RunResponse = {
  id: string;
  createdAt: string;
  status: string;
  success: boolean;
  result: TimetableResult;
};

const DEFAULT_WEEKDAYS = ["MONDAY", "TUESDAY", "WEDNESDAY", "THURSDAY", "FRIDAY", "SATURDAY"];
const apiBase = process.env.NEXT_PUBLIC_API_URL ?? "http://localhost:5242";

export default function Home() {
  const [data, setData] = useState<DataSummary | null>(null);
  const [run, setRun] = useState<RunResponse | null>(null);
  const [loading, setLoading] = useState(true);
  const [generating, setGenerating] = useState(false);
  const [uploading, setUploading] = useState(false);
  const [error, setError] = useState("");
  const [uploadNotice, setUploadNotice] = useState("");
  const [viewMode, setViewMode] = useState<"section" | "teacher">("section");
  const [activeItem, setActiveItem] = useState("");
  const [activeNav, setActiveNav] = useState<"overview" | "timetable" | "conflicts">("overview");
  const [conflictTypeFilter, setConflictTypeFilter] = useState("ALL");
  const [conflictQuery, setConflictQuery] = useState("");
  const [showAllConflicts, setShowAllConflicts] = useState(false);
  const fileInputRef = useRef<HTMLInputElement>(null);

  const load = useCallback(async () => {
    setLoading(true);
    setError("");
    try {
      const [dataResponse, runResponse] = await Promise.all([
        fetch(`${apiBase}/api/timetable/data`, { cache: "no-store" }),
        fetch(`${apiBase}/api/timetable/current`, { cache: "no-store" }),
      ]);
      if (!dataResponse.ok) throw new Error(`Could not load dataset summary (${dataResponse.status}).`);
      setData((await dataResponse.json()) as DataSummary);
      if (runResponse.ok) setRun((await runResponse.json()) as RunResponse);
      else if (runResponse.status === 404) setRun(null);
      else throw new Error(`Could not load latest timetable (${runResponse.status}).`);
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : "The API could not be reached.");
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    void load();
  }, [load]);

  const weekdays = useMemo(() => {
    const configured = data?.bellSchedule?.workingDays;
    return configured && configured.length > 0 ? configured : DEFAULT_WEEKDAYS;
  }, [data]);

  const sectionNames = useMemo(
    () => Object.keys(run?.result.sectionTimetables ?? {}),
    [run],
  );
  const teacherNames = useMemo(
    () => Object.keys(run?.result.teacherTimetables ?? {}),
    [run],
  );
  const timetableNames = viewMode === "section" ? sectionNames : teacherNames;
  const selectedItem = timetableNames.includes(activeItem)
    ? activeItem
    : timetableNames[0] ?? "";
  const days: Record<string, Array<Lesson | TeacherLesson>> = viewMode === "section"
    ? run?.result.sectionTimetables[selectedItem] ?? {}
    : run?.result.teacherTimetables[selectedItem] ?? {};

  const allConflicts = useMemo(
    () => data?.dataConflicts ?? run?.result.dataConflicts ?? [],
    [data, run],
  );

  const conflictCountsByType = useMemo(() => {
    const counts: Record<string, number> = { ALL: allConflicts.length };
    for (const conflict of allConflicts) {
      counts[conflict.type] = (counts[conflict.type] ?? 0) + 1;
    }
    return counts;
  }, [allConflicts]);

  const filteredConflicts = useMemo(() => {
    const q = conflictQuery.trim().toLowerCase();
    return allConflicts.filter((c) => {
      if (conflictTypeFilter !== "ALL" && c.type !== conflictTypeFilter) return false;
      if (!q) return true;
      return (
        c.section.toLowerCase().includes(q) ||
        c.subject.toLowerCase().includes(q) ||
        c.message.toLowerCase().includes(q) ||
        c.type.toLowerCase().includes(q)
      );
    });
  }, [allConflicts, conflictTypeFilter, conflictQuery]);

  const visibleConflicts = showAllConflicts ? filteredConflicts : filteredConflicts.slice(0, 10);
  const schedulingConflicts = run?.result.schedulingConflicts ?? [];

  async function generateTimetable() {
    setGenerating(true);
    setError("");
    setUploadNotice("");
    try {
      const response = await fetch(`${apiBase}/api/timetable/generate`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ timeLimitSeconds: 300 }),
      });
      if (!response.ok) {
        const detail = await response.text();
        throw new Error(detail || `Generation failed (${response.status}).`);
      }
      setRun((await response.json()) as RunResponse);
      await load();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : "Timetable generation failed.");
    } finally {
      setGenerating(false);
    }
  }

  async function handleWorkbookUpload(event: ChangeEvent<HTMLInputElement>) {
    const file = event.target.files?.[0];
    event.target.value = "";
    if (!file) return;

    setUploading(true);
    setError("");
    setUploadNotice("");
    try {
      const formData = new FormData();
      formData.append("file", file);
      const response = await fetch(`${apiBase}/api/timetable/upload-allocations`, {
        method: "POST",
        body: formData,
      });
      if (!response.ok) {
        const detail = await response.text();
        throw new Error(detail || `Upload failed (${response.status}).`);
      }
      const updated = (await response.json()) as DataSummary;
      setData(updated);
      setConflictTypeFilter("ALL");
      setShowAllConflicts(false);
      setUploadNotice(
        `Loaded "${file.name}" — ${updated.sectionsSchedulable} of ${updated.sectionsTotal} sections ready. Click Generate timetable to solve.`,
      );
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : "Workbook upload failed.");
    } finally {
      setUploading(false);
    }
  }

  async function handleResetWorkbook() {
    setUploading(true);
    setError("");
    setUploadNotice("");
    try {
      const response = await fetch(`${apiBase}/api/timetable/allocations`, { method: "DELETE" });
      if (!response.ok) {
        const detail = await response.text();
        throw new Error(detail || `Reset failed (${response.status}).`);
      }
      const updated = (await response.json()) as DataSummary;
      setData(updated);
      setConflictTypeFilter("ALL");
      setShowAllConflicts(false);
      setUploadNotice("Reverted to default .docs dataset files.");
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : "Could not reset uploaded workbook.");
    } finally {
      setUploading(false);
    }
  }

  function findDaySchedule(day: string): DaySchedule | undefined {
    const map = data?.bellSchedule?.daySchedules;
    if (!map) return undefined;
    return map[day] ?? map[day.toUpperCase()] ?? Object.entries(map).find(([k]) => k.toUpperCase() === day.toUpperCase())?.[1];
  }

  return (
    <main className={styles.shell}>
      <aside className={styles.sidebar}>
        <div className={styles.brand}>
          <span className={styles.brandMark}>R</span>
          <div>
            <strong>RDPL</strong>
            <span>Timetable Studio</span>
          </div>
        </div>
        <div className={styles.navLabel}>WORKSPACE</div>
        <a
          className={`${styles.navItem} ${activeNav === "overview" ? styles.navActive : ""}`}
          href="#overview"
          onClick={() => setActiveNav("overview")}
        >
          <span>◫</span> Overview
        </a>
        <a
          className={`${styles.navItem} ${activeNav === "timetable" ? styles.navActive : ""}`}
          href="#timetable"
          onClick={() => setActiveNav("timetable")}
        >
          <span>▦</span> Timetables
        </a>
        <a
          className={`${styles.navItem} ${activeNav === "conflicts" ? styles.navActive : ""}`}
          href="#conflicts"
          onClick={() => setActiveNav("conflicts")}
        >
          <span>⚑</span> Data conflicts
        </a>
        <div className={styles.sidebarBottom}>
          <div className={styles.schoolBadge}>RS</div>
          <div><strong>Raj School</strong><span>Academic year 2026–27</span></div>
        </div>
      </aside>

      <section className={styles.content}>
        <header className={styles.topbar}>
          <div className={styles.breadcrumb}>Workspace <span>/</span> Timetable generation</div>
          <div className={styles.profile}><span className={styles.statusDot} /> Solver service <span className={styles.avatar}>A</span></div>
        </header>

        <div className={styles.pageBody}>
          <div className={styles.titleRow} id="overview">
            <div>
              <div className={styles.eyebrow}>SCHOOL OPERATIONS / SCHEDULING</div>
              <h1>Timetable generation</h1>
              <p>Build and review weekly schedules across your school.</p>
            </div>
            <div className={styles.titleActions}>
              <input
                ref={fileInputRef}
                id="allocationWorkbookInput"
                name="file"
                type="file"
                accept=".xlsx"
                className={styles.hiddenFileInput}
                onChange={handleWorkbookUpload}
              />
              <button
                type="button"
                className={styles.uploadButton}
                onClick={() => fileInputRef.current?.click()}
                disabled={uploading || generating || loading}
              >
                {uploading ? "Uploading…" : "Upload .xlsx"}
              </button>
              <button className={styles.generateButton} onClick={generateTimetable} disabled={generating || uploading || loading}>
                {generating ? <span className={styles.spinner} /> : <span>✦</span>}
                {generating ? "Generating…" : "Generate timetable"}
              </button>
            </div>
          </div>

          {error && <div className={styles.errorBanner} role="alert">{error}</div>}
          {uploadNotice && <div className={styles.successBanner} role="status">{uploadNotice}</div>}

          <div className={styles.metrics}>
            <Metric label="Active sections" value={data?.sectionsTotal ?? "—"} detail="Across all grade levels" icon="▦" />
            <Metric label="Schedulable sections" value={data?.sectionsSchedulable ?? "—"} detail="Complete 52-period curriculum & assignments" icon="✓" accent />
            <Metric label="Data conflicts" value={allConflicts.length || data?.dataConflictCount || 0} detail="Require attention before full run" icon="⚑" warning />
            <Metric label="Last solver status" value={run?.status ?? "Not run"} detail={run ? `${run.result.solver.wallTimeMs} ms runtime` : "No timetable generated"} icon="◷" />
          </div>

          {schedulingConflicts.length > 0 && (
            <section className={styles.schedulingAlert} role="status">
              <strong>Scheduling constraint notice ({schedulingConflicts.length})</strong>
              <ul>
                {schedulingConflicts.map((msg, idx) => (
                  <li key={idx}>{msg}</li>
                ))}
              </ul>
            </section>
          )}

          <section className={styles.panel} id="timetable">
            <div className={styles.panelHeader}>
              <div>
                <h2>Weekly timetable</h2>
                <p>
                  {run
                    ? `${run.result.summary.sectionsScheduled} of ${run.result.summary.sectionsTotal} sections · ${run.result.summary.totalSlotsScheduled.toLocaleString()} periods · ${run.result.summary.teachersInvolved} teachers`
                    : "Generate a schedule to inspect section and teacher views."}
                </p>
              </div>
              <div className={styles.headerBadges}>
                {run?.result.validation && (
                  <span className={styles.penaltyBadge}>
                    Penalty: {run.result.validation.softConstraintPenalty}
                  </span>
                )}
                {run && (
                  <div className={`${styles.statusPill} ${run.success ? styles.statusGood : styles.statusWarn}`}>
                    <span />
                    {run.status}
                  </div>
                )}
              </div>
            </div>
            {sectionNames.length > 0 ? (
              <>
                <div className={styles.tableToolbar}>
                  <div className={styles.viewTabs} role="group" aria-label="Timetable view">
                    <button className={viewMode === "section" ? styles.viewTabActive : styles.viewTab} onClick={() => { setViewMode("section"); setActiveItem(""); }}>Sections ({sectionNames.length})</button>
                    <button className={viewMode === "teacher" ? styles.viewTabActive : styles.viewTab} onClick={() => { setViewMode("teacher"); setActiveItem(""); }}>Teachers ({teacherNames.length})</button>
                  </div>
                  <label htmlFor="timetableSelect">{viewMode === "section" ? "Section" : "Teacher"}</label>
                  <select id="timetableSelect" value={selectedItem} onChange={(event) => setActiveItem(event.target.value)}>
                    {timetableNames.map((name) => <option key={name}>{name}</option>)}
                  </select>
                  <span className={styles.runDate}>Generated {new Date(run!.createdAt).toLocaleString()}</span>
                </div>
                <div className={styles.weekGrid}>
                  {weekdays.map((day) => {
                    const lessons = (days[day] ?? []).slice().sort((a, b) => a.period - b.period);
                    const breakPeriods = findDaySchedule(day)?.breakPeriods ?? [];
                    return (
                      <div className={styles.dayColumn} key={day}>
                        <div className={styles.dayHeading}>{day.slice(0, 3)}</div>
                        {lessons.length === 0 ? (
                          <div className={styles.freeDay}>No scheduled classes</div>
                        ) : (
                          lessons.map((lesson) => {
                            const brk = viewMode === "section"
                              ? breakPeriods.find((b) => b.afterPeriod === lesson.period)
                              : undefined;
                            return (
                              <div key={`${day}-${lesson.period}`}>
                                <article className={`${styles.lesson} ${lesson.isActivity ? styles.lessonActivity : ""}`}>
                                  <div className={styles.lessonMeta}>
                                    <span className={styles.period}>
                                      P{lesson.period}{lesson.slot ? ` · ${lesson.slot}` : ""}
                                    </span>
                                    {"start" in lesson && lesson.start && lesson.end && (
                                      <span className={styles.timeRange}>{lesson.start}–{lesson.end}</span>
                                    )}
                                  </div>
                                  <strong title={lesson.subject}>{lesson.subject}</strong>
                                  <small>{"section" in lesson ? lesson.section : lesson.teacherName}</small>
                                </article>
                                {brk && (
                                  <div className={styles.breakRow}>
                                    <span>{brk.slot}</span>
                                    <small>{brk.start}–{brk.end}</small>
                                  </div>
                                )}
                              </div>
                            );
                          })
                        )}
                      </div>
                    );
                  })}
                </div>
                {run?.result.validation?.enforcedRules && run.result.validation.enforcedRules.length > 0 && (
                  <div className={styles.validationBar}>
                    <span>Enforced rules:</span>
                    <div className={styles.ruleTags}>
                      {run.result.validation.enforcedRules.map((rule) => (
                        <code key={rule}>{rule}</code>
                      ))}
                    </div>
                  </div>
                )}
              </>
            ) : (
              <div className={styles.emptyState}>
                <div className={styles.emptyIcon}>▦</div>
                <strong>{loading ? "Connecting to timetable service…" : "No complete timetable available"}</strong>
                <p>{loading ? "Loading source data and latest solver run." : "The supplied assignment data has gaps. Review conflicts, then provide the section-level workbook to schedule more sections."}</p>
              </div>
            )}
          </section>

          <section className={styles.panel} id="conflicts">
            <div className={styles.panelHeader}>
              <div>
                <h2>Data quality</h2>
                <p>
                  {data?.assignmentSource ? `Source: ${data.assignmentSource}` : "Items that currently limit generation coverage."}
                </p>
              </div>
              <div className={styles.headerBadges}>
                {data?.hasUploadedWorkbook && (
                  <button
                    type="button"
                    className={styles.resetButton}
                    onClick={handleResetWorkbook}
                    disabled={uploading}
                  >
                    Reset to .docs
                  </button>
                )}
                <span className={styles.conflictCount}>{allConflicts.length} issues</span>
              </div>
            </div>

            {allConflicts.length > 0 && (
              <div className={styles.conflictToolbar}>
                <div className={styles.filterPills}>
                  {Object.entries(conflictCountsByType).map(([type, count]) => (
                    <button
                      key={type}
                      className={conflictTypeFilter === type ? styles.filterPillActive : styles.filterPill}
                      onClick={() => { setConflictTypeFilter(type); setShowAllConflicts(false); }}
                    >
                      {type === "ALL" ? "All" : type.replaceAll("_", " ")} ({count})
                    </button>
                  ))}
                </div>
                <input
                  id="conflictSearch"
                  name="conflictSearch"
                  aria-label="Filter data conflicts"
                  type="search"
                  className={styles.conflictSearch}
                  placeholder="Filter section or subject…"
                  value={conflictQuery}
                  onChange={(e) => setConflictQuery(e.target.value)}
                />
              </div>
            )}

            <div className={styles.conflictList}>
              {visibleConflicts.map((conflict, index) => (
                <div className={styles.conflictRow} key={`${conflict.type}-${conflict.section}-${conflict.subject}-${index}`}>
                  <span className={styles.conflictIcon}>!</span>
                  <div><strong>{conflict.type.replaceAll("_", " ")}</strong><p>{conflict.section}{conflict.subject ? ` · ${conflict.subject}` : ""}</p></div>
                  <span className={styles.conflictMessage}>{conflict.message}</span>
                </div>
              ))}
              {filteredConflicts.length > 10 && (
                <div className={styles.moreConflicts}>
                  <span>Showing {visibleConflicts.length} of {filteredConflicts.length} matching conflicts</span>
                  <button className={styles.toggleButton} onClick={() => setShowAllConflicts((prev) => !prev)}>
                    {showAllConflicts ? "Show fewer" : `Show all ${filteredConflicts.length}`}
                  </button>
                </div>
              )}
              {!loading && filteredConflicts.length === 0 && <div className={styles.emptyConflicts}>No matching data conflicts.</div>}
            </div>
          </section>
          <footer className={styles.footer}>RDPL Timetable Studio <span>•</span> Google OR-Tools CP-SAT <span>•</span> PostgreSQL</footer>
        </div>
      </section>
    </main>
  );
}

function Metric({ label, value, detail, icon, accent = false, warning = false }: {
  label: string;
  value: string | number;
  detail: string;
  icon: string;
  accent?: boolean;
  warning?: boolean;
}) {
  return (
    <article className={styles.metric}>
      <div className={`${styles.metricIcon} ${accent ? styles.iconAccent : ""} ${warning ? styles.iconWarning : ""}`}>{icon}</div>
      <div className={styles.metricValue}>{value}</div>
      <div className={styles.metricLabel}>{label}</div>
      <div className={styles.metricDetail}>{detail}</div>
    </article>
  );
}
