# RDPL Timetable Studio

**RDPL Timetable Studio** is a full-stack, constraint-based school timetable generator built for the RDPL technical assessment. It models a school's bell schedule, 52-period weekly curriculum, cross-section teacher assignments, block periods, and layout rules using **Google OR-Tools CP-SAT**, persists generated runs in **PostgreSQL**, exposes a **.NET 10 Minimal API**, and provides an interactive **Next.js** dashboard for inspecting section schedules, teacher schedules, and data quality gaps.

---

## Table of Contents

1. [Project Explanation & Architecture](#project-explanation--architecture)
2. [Constraint Model Design](#constraint-model-design)
3. [Option 1: Run Everything with Docker Compose (Recommended)](#option-1-run-everything-with-docker-compose-recommended)
4. [Option 2: Run Locally (DB + Backend + Frontend)](#option-2-run-locally-db--backend--frontend)
5. [Testing & Sample Excel Upload](#testing--sample-excel-upload)
6. [REST API Endpoints](#rest-api-endpoints)
7. [Rule Mapping (`Timetable-Engine-Rules.md` → CP-SAT)](#rule-mapping-timetable-engine-rulesmd--cp-sat)
8. [Dataset Coverage, Assumptions & Limitations](#dataset-coverage-assumptions--limitations)
9. [Continuous Integration (GitHub Actions)](#continuous-integration-github-actions)

---

## Project Explanation & Architecture

### The Problem
Scheduling an entire school (`41` active sections across Pre-Nursery through Grade 12, `52` teaching periods/week per section = `2,132` slots) cannot be solved reliably with greedy placement because:
- Teachers are shared across multiple sections and grades (no double-booking at the same day and period).
- Multi-period block subjects (`periodsPerDay >= 2`) must occupy consecutive non-break slots.
- Layout rules restrict where subjects can land (e.g., no break-crossing, no same-first-word subjects on the same day, no Games/Library in early periods).
- Real school exports contain incomplete data (`UNASSIGNED-TT` placeholders, zero-workload rows, missing Pre-Primary curricula) that must be surfaced transparently rather than silently skipped or fabricated.

### How the System Works

```text
  .docs/ (sections.json, bell-schedule.json, scheduling-rules.json,
          CLASS_WISE_SUBJECTS.md, TEACHER_CLASS_ASSIGNMENTS.md, school-sample.json)
      + optional uploaded TEACHER_CLASS_ALLOCATION.xlsx (App_Data/)
                                    │
                                    ▼
                        DataLoader (TimetableSolver)
          - Normalizes sections, curricula, bell schedule & teachers
          - Flags UNASSIGNED_TEACHER, ZERO_WORKLOAD & MISSING_CURRICULUM
                                    │
                                    ▼
              Pre-Solve Validator & ConstraintSolver (CP-SAT)
          - Detects intrinsic rule/capacity impossibilities up front
          - Solves feasible sections simultaneously with OR-Tools CpModel
                                    │
                                    ▼
               Timetable.Api (.NET 10) + PostgreSQL (jsonb)
          - Stores every run in timetable_runs and serves REST JSON
                                    │
                                    ▼
                     Next.js Web Dashboard (localhost:3000)
          - Chronological MON–SAT Section & Teacher views + break markers
          - Filterable Data quality conflict explorer + .xlsx upload/reset
```

### Technology Stack

| Layer | Technology | Role |
|---|---|---|
| **Constraint Engine** | C# / .NET 8 library + `Google.OrTools` (CP-SAT) + `ClosedXML` | Dataset loading, pre-solve diagnostics, CP-SAT modeling, and validation |
| **Backend API** | .NET 10 / ASP.NET Core Minimal API + EF Core (`Npgsql`) | REST endpoints, Excel upload validation, and PostgreSQL persistence |
| **Database** | PostgreSQL 16 (`jsonb`) | Stores historical solver runs (`timetable_runs`) |
| **Frontend UI** | Next.js 15 / React 19 / TypeScript | Interactive dashboard for generating, inspecting, and auditing timetables |
| **Automated Tests** | xUnit (`TimetableSolver.Tests`) | Verifies Excel/Markdown loading, CP-SAT hard rules, and `INFEASIBLE` reporting |
| **Container & CI** | Docker, Docker Compose, GitHub Actions | Reproducible multi-service deployment and automated CI checks on `main` |

### Project Structure

```text
.github/workflows/ci.yml              GitHub Actions CI (backend tests, frontend checks, Docker build)
TimetableSolver/                      DataLoader, domain models, CP-SAT solver & diagnostics
TimetableSolver.Tests/                xUnit test suite for DataLoader and CP-SAT rules
Timetable.Api/                        ASP.NET Core Minimal API, EF Core PostgreSQL persistence, Dockerfile
web/                                  Next.js dashboard, Dockerfile, .env.local.example
.docs/                                Assessment rules, curriculum, teacher roster, and JSON datasets
docker-compose.yml                    Multi-container setup (PostgreSQL + API + Web)
.env.example                          Template for local Docker/DB environment variables (never commit .env)
TEACHER_CLASS_ALLOCATION.sample.xlsx  Sample Excel input for testing UI upload
```

---

## Constraint Model Design

Inside [`TimetableSolver/TimetableSolver.cs`](./TimetableSolver/TimetableSolver.cs):

1. **Decision Variables (`H4`):** For every schedulable `(section, curriculumItem, day, period)` in `bell-schedule.json` teaching slots, a Boolean variable $x_{s,c,d,p} \in \{0,1\}$ is created. Break periods (`Short Break`, `Lunch Break`) have no variables and can never be scheduled.
2. **Slot & Quota Constraints (`H3`, `H7`, `H8`):**
   - `AddExactlyOne` across all curriculum items for each `(section, day, teachingPeriod)`.
   - Weekly sum equals `PeriodsPerWeek` (`52` per section); daily sum is `<= PeriodsPerDay`.
3. **Shared-Teacher Collision Avoidance (`H1`, `T2`, `T6`/`AC8`):**
   - `AddAtMostOne` across all sections taught by the same teacher at each `(day, period)`.
   - Following production rule `T6`/`AC8`, `Activity Group` instructors are excluded from `H1` collision checks so whole-school simultaneous activities do not cause false infeasibility.
4. **Block-Pair Modeling (`H5`, `B1`):**
   - For subjects with `PeriodsPerDay >= 2`, consecutive non-break slot pairs (`1A–1B`, `2A–2B`, `3A–3B`, `4A–4B`, `5A–5B`) are linked via Boolean `pair` and `singleton` variables: `left + right == 2 * pair + leftSingle + rightSingle`, constrained by `sum(singletons) == PeriodsPerWeek % 2`. Even weekly totals form pure 2-period blocks; odd totals produce blocks plus exactly one singleton.
5. **Layout & Subject Rules (`G1`, `G2`, `L1`, `L2`, `L3`, `H6`, `H9`):**
   - `G1`: `Games`, `Library`, and `Games / Library` are fixed to `0` in periods `1` and `2`.
   - `G2`: In Grades 11–12, `Games` and `Library` cannot appear on the same day.
   - `L1`: Same-first-word subjects (e.g., `English Language` + `English Literature`, `Hindi` + `Hindi Vyakaran`) have daily presence variables constrained to `<= 1` per section per day.
   - `L2`: Adjacent break-crossing slots (`P2–P3`, `P4–P5`, `P6–P7`) cannot hold the same subject.
   - `L3`: Sliding 4-slot windows within contiguous non-break runs are constrained to `<= 3` periods of the same subject.
6. **Soft Objective (`PR-MATH`):**
   - Minimizes `10 × x` for `Mathematics` periods scheduled outside Mon–Thu morning periods (`1–4`).
7. **Pre-Solve Diagnostics (`AC-7`):**
   - Before invoking CP-SAT, `ValidateIntrinsicSectionRules` and teacher capacity checks identify impossible setups (such as `L1` requiring `7` exclusive days in a `6`-day week, `H5`/`H7` singleton-partner deadlocks, or teachers exceeding `52` periods/week) and surface clear explanations in `schedulingConflicts[]`.

---

## Option 1: Run Everything with Docker Compose (Recommended)

Create a local `.env` file from [`.env.example`](./.env.example) and set your database password (`.env` is gitignored):

```powershell
Copy-Item .env.example .env
# Edit .env and set POSTGRES_PASSWORD
docker compose up --build
```

Services started:

| Service | URL / Port | Container |
|---|---|---|
| **Web Dashboard (Next.js)** | `http://localhost:3000` | `timetable-web` |
| **Backend API (.NET 10)** | `http://localhost:5242` (`GET /api/health`) | `timetable-api` |
| **Database (PostgreSQL 16)** | `localhost:5432` (configured via `.env`) | `timetable-postgres` |

Useful Docker Compose commands:

```powershell
# Run in background
docker compose up --build -d

# Stop containers (keeps database & uploaded workbooks)
docker compose down

# Stop containers AND wipe PostgreSQL data + uploaded workbooks
docker compose down -v
```

---

## Option 2: Run Locally (DB + Backend + Frontend)

### Prerequisites
- **.NET SDK 10** (`dotnet --version`)
- **Node.js 20.9+** and **npm**
- **Docker** (for PostgreSQL) or a local **PostgreSQL 15/16** instance

### 1. Start the Database (PostgreSQL)

Run PostgreSQL 16 in Docker (replace `<YOUR_POSTGRES_PASSWORD>` with a local password):

```powershell
docker run --name timetable-postgres -e POSTGRES_DB=timetable -e POSTGRES_USER=postgres -e POSTGRES_PASSWORD=<YOUR_POSTGRES_PASSWORD> -p 5432:5432 -v timetable-postgres-data:/var/lib/postgresql/data -d postgres:16
```

*(If you already have PostgreSQL installed locally instead of Docker, create a database named `timetable`.)*

`Timetable.Api` creates the `timetable_runs` table automatically on startup via `EnsureCreatedAsync()`.

To clean/reset saved timetable runs in PostgreSQL:

```powershell
docker exec -it timetable-postgres psql -U postgres -d timetable -c "TRUNCATE TABLE timetable_runs;"
```

### 2. Start the Backend API (`.NET 10`)

From the repository root:

```powershell
dotnet restore .\TimetableSolver.slnx
$env:ConnectionStrings__PostgreSql = "Host=localhost;Port=5432;Database=timetable;Username=postgres;Password=<YOUR_POSTGRES_PASSWORD>"
dotnet run --project .\Timetable.Api\Timetable.Api.csproj
```

- Listens on **`http://localhost:5242`** (`GET /api/health` checks API + PostgreSQL).
- OpenAPI spec in Development: `http://localhost:5242/openapi/v1.json`.
- Optional overrides:
  - `$env:Data__DocsPath = "C:\path\to\dataset"` (defaults to `..\.docs`).
  - `$env:Frontend__Origin = "http://localhost:3000"` (CORS allowed origin).

### 3. Start the Frontend (`Next.js`)

In a second terminal:

```powershell
Set-Location .\web
Copy-Item .env.local.example .env.local
npm ci
npm run dev
```

Open **`http://localhost:3000`** in your browser.

For a local production build instead of `npm run dev`:

```powershell
Set-Location .\web
npm run build
npm start
```

---

## Testing & Sample Excel Upload

### Run Automated Tests

```powershell
dotnet test .\TimetableSolver.slnx
```

Frontend lint and typecheck:

```powershell
Set-Location .\web
npm run lint
npx tsc --noEmit
```

### Fresh Upload, Fresh Timetable & Run History via the UI

1. Leave `.docs/` untouched (assessment rules forbid modifying or inventing data inside `.docs/`).
2. Open `http://localhost:3000` and click **Fresh upload (`.xlsx`)**.
3. Select either your real `TEACHER_CLASS_ALLOCATION.xlsx` or the included test workbook [`TEACHER_CLASS_ALLOCATION.sample.xlsx`](./TEACHER_CLASS_ALLOCATION.sample.xlsx) (`358` rows; solves `24/41` feasible sections = `1,248` slots while demonstrating `MISSING_CURRICULUM`, `CURRICULUM_RULE_CONFLICT`, `UNASSIGNED_TEACHER`, and `ZERO_WORKLOAD`). Uploading clears the active schedule preview so you start fresh.
4. Click **Generate fresh timetable** to run CP-SAT and save a new run in PostgreSQL, then inspect **Sections**, **Teachers**, and **Data quality**.
5. Use the **Resolver run history** panel to load, inspect, or delete any older generated run stored in PostgreSQL (or click **Clear history** to wipe saved runs).
6. Click **Reset to `.docs`** in the Data quality header to remove the uploaded workbook and revert to baseline `.docs`.

---

## REST API Endpoints

| Method | Path | Purpose |
|---|---|---|
| `GET` | `/api/health` | API and PostgreSQL readiness |
| `GET` | `/api/timetable/data` | Dataset summary, bell schedule metadata, and `dataConflicts` |
| `POST` | `/api/timetable/load-data` | Load/validate dataset and return conflicts |
| `POST` | `/api/timetable/upload-allocations` | Upload `TEACHER_CLASS_ALLOCATION.xlsx` via UI/API without altering `.docs` |
| `DELETE` | `/api/timetable/allocations` | Clear uploaded workbook and revert to `.docs` baseline |
| `POST` | `/api/timetable/generate` | Run CP-SAT solver and persist run in PostgreSQL |
| `GET` | `/api/timetable/current` | Retrieve most recent solver run |
| `GET` | `/api/timetable/runs` | List persisted solver run summaries (newest first) |
| `GET` | `/api/timetable/runs/{id}` | Retrieve a specific historical solver run by ID |
| `DELETE` | `/api/timetable/runs/{id}` | Delete a single persisted solver run |
| `DELETE` | `/api/timetable/runs` | Clear all persisted solver runs from PostgreSQL |
| `GET` | `/api/timetable/sections` | All scheduled section timetables from latest run |
| `GET` | `/api/timetable/sections/{id}` | Single section timetable by ID or display name |
| `GET` | `/api/timetable/teachers` | All teacher timetables from latest run |
| `GET` | `/api/timetable/conflicts` | Combined `dataConflicts` and `schedulingConflicts` |

---

## Rule Mapping (`Timetable-Engine-Rules.md` → CP-SAT)

| Rule ID | Tier | Implementation in `TimetableSolver` |
|---|---|---|
| `H1` | Mandatory Hard | `AddAtMostOne` per `(teacher, day, period)` across regular non-activity assignments |
| `H2` | Mandatory Hard | Fixes variables to `0` on `Teacher.OffDays` (all teachers treated available when availability is empty) |
| `H3` | Mandatory Hard | `AddExactlyOne` across all active curriculum items per `(section, day, period)` |
| `H4` | Mandatory Hard | Variables created only for `BellSchedule.TeachingPeriods` (break slots excluded) |
| `H5`, `B1` | Block & Layout | Block subjects (`PeriodsPerDay >= 2`) paired via `DaySchedule.SlotPairs` with `sum(singletons) == PeriodsPerWeek % 2` |
| `H6` | Mandatory Hard | Fixes variables to `0` outside `CurriculumItem.DayRestrictions` |
| `H7`, `B3b` | Mandatory Hard | `sum(dayVars) <= item.PeriodsPerDay` strictly enforced |
| `H8` | Mandatory Hard | `sum(weekVars) == item.PeriodsPerWeek` (`52` per section) |
| `H9` | Mandatory Hard | Fixes variables to `0` outside `CurriculumItem.FixedSlots` |
| `H10` | Mandatory Hard | Excludes `PeriodsPerWeek <= 0` rows and emits `ZERO_WORKLOAD` in `dataConflicts` |
| `G1` | Mandatory Hard | Blocks `Games`, `Library`, and `Games / Library` from periods `1` and `2` |
| `G2` | Mandatory Hard | For Class 11 & 12, `gamesPresence + libraryPresence <= 1` per day |
| `L1`, `B4` | Mandatory Hard | Same-first-word subject groups limited to `<= 1` active variant per section per day |
| `L2` | Mandatory Hard | `vars[before] + vars[after] <= 1` across every `DaySchedule.BreakCrossingPairs` |
| `L3` | Mandatory Hard | Sliding 4-slot window `<= 3` across every `DaySchedule.ContiguousRuns` |
| `T2`, `DATA-1` | Mandatory Hard | Teacher fixed per assignment; `UNASSIGNED-TT` excluded and reported in `dataConflicts` |
| `T6`, `AC8` | Production Note | `Activity Group` instructors excluded from `H1` collision checks (simultaneous whole-school activities) |
| `PR-MATH` | Soft Objective | Penalty weight `10` per Mathematics slot outside Mon–Thu `MorningPeriods` (`1–4`) |
| `DB-RULE` | Soft / Hard | Max 1 `Games`/`Library` per day when `PeriodsPerDay == 1`; max 2 consecutive `Games` periods |
| `R1–R2`, `M1–M6`, `P4` | Optional / Assumed | Rooms inactive (no lab rooms in dataset); merged sections not configured; Pre-Primary/KG without curriculum reported as `MISSING_CURRICULUM` |

---

## Dataset Coverage, Assumptions & Limitations

- **Missing primary Excel file:** `TEACHER_CLASS_ALLOCATION.xlsx` was not present in the provided `.docs/` package. `DataLoader.cs` reads it automatically via `ClosedXML` if uploaded through the UI (**Upload `.xlsx`**), placed in `.docs/` or `.docs/datasets/`, or configured via `Data__DocsPath`.
- **Baseline `.docs` coverage:** When `TEACHER_CLASS_ALLOCATION.xlsx` is absent, `DataLoader.cs` falls back to `TEACHER_CLASS_ASSIGNMENTS.md` and `datasets/school-sample.json`, solving the **4 feasible complete sections** (`Grade 1 - Lily`, `Grade 5 - Lily`, `Grade 8 - Lily`, `Grade 10 - Lily` — `208` slots) while flagging all missing/unassigned/zero-workload gaps honestly.
- **Inherent curriculum-vs-rule conflicts detected in `.docs`:**
  - **Grades 11 & 12 (`L1`):** `English Language` (`5` ppw, max `2`/day → `3` days) + `English Literature` (`7` ppw, max `2`/day → `4` days) require `7` exclusive days in a `6`-day week under `L1`.
  - **Grade 6 (`H5`/`B1` + `H7`):** `G.K./Moral` (`2` ppw, max `1`/day) has `0` singleton partners from other subjects to pair with under strict block pairing.
- **Assumptions:**
  - `teacher_availability` is empty in the dataset, so all teachers are treated as available across Monday–Saturday unless `OffDays` are populated.
  - Specialist lab rooms are not present (`9` generic rooms for `41` sections), so room-type allocation rules (`R1`–`R2`) are inactive per `R5`.
  - Pre-Primary/KG sections (`11` sections) have no curriculum in `CLASS_WISE_SUBJECTS.md` and are excluded per `P4`.

---

## Continuous Integration (GitHub Actions)

[`.github/workflows/ci.yml`](./.github/workflows/ci.yml) runs automatically on every `push` and `pull_request` to `main`:

1. **`backend`:** Installs .NET `8.0` and `10.0`, restores `TimetableSolver.slnx`, builds in `Release`, and runs all xUnit tests in `TimetableSolver.Tests`.
2. **`frontend`:** Installs Node `20` dependencies in `web/`, runs `npm run lint`, `npx tsc --noEmit`, and `npm run build`.
3. **`docker`:** Runs `docker compose config -q` and builds the `api` and `web` Docker images.
