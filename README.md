# RDPL Timetable Studio

A full-stack constraint-based school timetable solver built with:

- **.NET 10 / ASP.NET Core Minimal API** (`Timetable.Api`)
- **Google OR-Tools CP-SAT** (`TimetableSolver`)
- **Next.js 15 / React 19 / TypeScript** (`web`)
- **PostgreSQL 16** (EF Core `jsonb` persistence for solver runs)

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

### Upload an Allocation Workbook via the UI

1. Leave `.docs/` untouched (assessment rules forbid modifying or inventing data inside `.docs/`).
2. Open `http://localhost:3000` and click **Upload `.xlsx`**.
3. Select either your real `TEACHER_CLASS_ALLOCATION.xlsx` or the included test workbook [`TEACHER_CLASS_ALLOCATION.sample.xlsx`](./TEACHER_CLASS_ALLOCATION.sample.xlsx) (`358` rows; solves `24/41` feasible sections = `1,248` slots while demonstrating `MISSING_CURRICULUM`, `CURRICULUM_RULE_CONFLICT`, `UNASSIGNED_TEACHER`, and `ZERO_WORKLOAD`).
4. Click **Generate timetable** to solve and inspect **Sections**, **Teachers**, and **Data quality**.
5. Click **Reset to `.docs`** in the Data quality header to remove the uploaded workbook and revert to baseline `.docs`.

---

## Architecture & Project Structure

```text
.github/workflows/ci.yml            GitHub Actions CI (backend tests, frontend checks, Docker build)
TimetableSolver/                    DataLoader (Excel/JSON/Markdown), CP-SAT model, diagnostics
TimetableSolver.Tests/              xUnit verification suite for DataLoader and CP-SAT rules
Timetable.Api/                      ASP.NET Core Minimal API, EF Core PostgreSQL persistence, Dockerfile
web/                                Next.js dashboard, Dockerfile, .env.local.example
.docs/                              Assessment rules, curriculum, teacher roster, and JSON datasets
docker-compose.yml                  Multi-container setup (PostgreSQL + API + Web)
.env.example                        Template for local Docker/DB environment variables (never commit .env)
TEACHER_CLASS_ALLOCATION.sample.xlsx  Sample Excel input for testing UI upload
```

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
| `GET` | `/api/timetable/sections` | All scheduled section timetables from latest run |
| `GET` | `/api/timetable/sections/{id}` | Single section timetable by ID or display name |
| `GET` | `/api/timetable/teachers` | All teacher timetables from latest run |
| `GET` | `/api/timetable/conflicts` | Combined `dataConflicts` and `schedulingConflicts` |

---

## Rule Mapping (`Timetable-Engine-Rules.md` → CP-SAT Model)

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

## Dataset Coverage & Known Gaps

- `DataLoader.cs` reads `TEACHER_CLASS_ALLOCATION.xlsx` automatically via `ClosedXML` if uploaded via the dashboard (`Upload .xlsx`), placed in `.docs/` or `.docs/datasets/`, or pointed to via `Data__DocsPath`.
- When `TEACHER_CLASS_ALLOCATION.xlsx` is absent, `DataLoader.cs` combines `TEACHER_CLASS_ASSIGNMENTS.md` and `datasets/school-sample.json`, yielding complete formal assignments for **4 feasible sections** (`Grade 1 - Lily`, `Grade 5 - Lily`, `Grade 8 - Lily`, `Grade 10 - Lily` — `208` slots) while explicitly flagging `Grade 12 - Lily` (`L1` same-first-word rule requires 7 exclusive days for `English Language` + `English Literature` in a 6-day week) and reporting all missing/unassigned/zero-workload conflicts.

---

## Continuous Integration (GitHub Actions)

[`.github/workflows/ci.yml`](./.github/workflows/ci.yml) runs automatically on every `push` and `pull_request` to `main`:

1. **`backend`:** Installs .NET `8.0` and `10.0`, restores `TimetableSolver.slnx`, builds in `Release`, and runs all xUnit tests in `TimetableSolver.Tests`.
2. **`frontend`:** Installs Node `20` dependencies in `web/`, runs `npm run lint`, `npx tsc --noEmit`, and `npm run build`.
3. **`docker`:** Runs `docker compose config -q` and builds the `api` and `web` Docker images.

---

## Publishing to GitHub

`.gitignore` excludes `bin/`, `obj/`, `node_modules/`, `.next/`, `.env`, `.env.local`, and `Timetable.Api/App_Data/`. No passwords or secret files are committed—copy `.env.example` to `.env` locally only.

```powershell
git init
git add .
git status   # verify no local secrets, bin/, obj/, node_modules/, or App_Data/ are staged
git commit -m "Build RDPL Timetable Studio"
git branch -M main
git remote add origin https://github.com/Harshvardhan779/TimetableResolver.git
git push -u origin main
```
