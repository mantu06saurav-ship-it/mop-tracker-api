# MOP Tracker Scraper (Scrapy + Playwright, Windows Task Scheduler)

A standalone command-line app that scrapes marketplace prices for MOP Tracker. It runs on a
Windows PC, started by **Windows Task Scheduler**, and is separate from the other two projects:

- [`../backend/`](../backend/): the ASP.NET Core (.NET 10) API, hosted on Plesk. It never scrapes.
- [`../frontend/`](../frontend/): the Next.js web app.

The scraper shares **no code** with the backend: only the SQL Server database. It reads products
from `dbo.mop_data`, writes results to `dbo.mop_tracker`, and reads and updates the Auto-Scrape
schedule and last-run status in `dbo.scrape_schedule_settings`. It has its own `.env`
(`DB_*` settings only), virtualenv, `requirements.txt` and `logs/` folder.

## Layout

| Path | What it is |
|---|---|
| `mop_scraper/runner.py` | Entry point: `python -m mop_scraper.runner` |
| `mop_scraper/spiders/` | One Scrapy spider per portal |
| `mop_scraper/pipelines.py` | Inserts each result into `dbo.mop_tracker` |
| `mop_scraper/settings.py` | Scrapy / Playwright settings |
| `mop_scraper/config.py`, `mop_scraper/db.py` | `.env` settings and database connection |
| `scripts/install-scraper-task.ps1` | Registers the Task Scheduler task (Option B below) |
| `scripts/scrape-now.cmd` | Scrape immediately in a console window |

## How scraping works

Each of the 5 marketplaces (Flipkart, Amazon, Myntra, Ajio, Snapdeal) is a **Scrapy spider**
under `mop_scraper/spiders/`. Flipkart/Myntra/Ajio need a real browser (via
`scrapy-playwright`) because their prices render client-side; Amazon/Snapdeal are scraped with
plain HTTP since their product pages are server-rendered.

The runner reads products from `dbo.mop_data`, crawls the portals one after another under a
single `batch_id`, and the pipeline inserts each result into `dbo.mop_tracker`, so the dashboard
and History pages show them. Every run writes `last_run_status` / `last_run_summary` to
`dbo.scrape_schedule_settings`, shown on the Upload Products page and the Manage Users →
Auto-Scrape card.

There are two ways to decide **when** scraping runs:

- **Option A — days and times set in Windows Task Scheduler** (step-by-step guide below). The
  task runs `mop_scraper.runner`, which scrapes immediately. The Auto-Scrape times in the web app
  are **not** used in this mode.
- **Option B — times set in the web app** (Manage Users → Auto-Scrape). A task created by
  `scripts\install-scraper-task.ps1` starts the runner with `--scheduled` every 15 minutes; it
  scrapes only when one of the web app's times has passed and hasn't run yet.

Use one option, not both.

## Setup

On the Windows PC that will do the scraping (it must be switched on, with internet, at the
scheduled times). The paths below assume the repository is at `E:\AI_Project\MOP_TRACKER_API` —
change them if yours is elsewhere.

### 1. One-time install

1. Install Python and Microsoft's **ODBC Driver 18 for SQL Server**, and get this repository.
2. In PowerShell, inside the `scraper` folder:
   ```powershell
   python -m venv .venv
   .venv\Scripts\pip install -r requirements.txt
   .venv\Scripts\playwright install chromium
   copy .env.example .env   # fill in the same database values as the website's appsettings
   ```
3. Check it works without saving anything:
   ```powershell
   .venv\Scripts\python -m mop_scraper.runner --portal myntra --limit 3 --dry-run
   ```
   You should see three `[dry-run] myntra ...: SUCCESS` lines and `Scrape run DONE`.

### 2. Option A: create the task in Task Scheduler yourself

1. Press **Win**, type **Task Scheduler**, and open it.
2. In the right-hand **Actions** panel, click **Create Task…** (not "Create Basic Task" — it hides
   settings needed below).
3. **General** tab
   - **Name:** `MOP Tracker Scraper`
   - Select **Run whether user is logged on or not**, and tick **Do not store password**. The task
     then runs in the background even after you sign out or lock the PC.
     (If saving fails with a logon or "batch job" error, choose **Run only when user is logged
     on** instead. It still runs without opening a window.)
   - Leave **Run with highest privileges** unticked.
4. **Triggers** tab: one trigger per daily run time. Click **New…**:
   - **Begin the task:** On a schedule
   - **Every day:** choose **Daily**, Recur every **1** days.
     **Only some days:** choose **Weekly**, Recur every **1** weeks, and tick the days
     (e.g. Monday–Saturday).
   - **Start:** today's date and the run time, e.g. `06:00:00`. (The PC's clock should be on
     India Standard Time.)
   - Make sure **Enabled** is ticked at the bottom, then **OK**.
   - Repeat **New…** for every other time, e.g. 00:00, 12:00 and 18:00 for four runs a day.
5. **Actions** tab → **New…**:
   - **Action:** Start a program
   - **Program/script:** `E:\AI_Project\MOP_TRACKER_API\scraper\.venv\Scripts\pythonw.exe`
   - **Add arguments:** `-m mop_scraper.runner`
   - **Start in:** `E:\AI_Project\MOP_TRACKER_API\scraper` (no quotes, no trailing `\`). Required:
     without it Python can't find the `mop_scraper` package.
   - **OK**. (`pythonw.exe`, not `python.exe`, so no console window appears.)
6. **Conditions** tab
   - Untick **Start the task only if the computer is on AC power** (matters on laptops).
   - Optional: tick **Wake the computer to run this task** if the PC sleeps.
7. **Settings** tab
   - Tick **Allow task to be run on demand**.
   - Tick **Run task as soon as possible after a scheduled start is missed** (catches up if the
     PC was off at the scheduled time).
   - Tick **Stop the task if it runs longer than** and pick **12 hours**.
   - **If the task is already running, then the following rule applies:** **Do not start a new
     instance**.
8. Click **OK**. If Windows asks for your password, enter your Windows login password.
9. Test it: right-click **MOP Tracker Scraper** → **Run**. Within a minute,
   `scraper\logs\scraper-<today's date>.log` should show `myntra: scraping ...`-style lines, and the
   Upload Products page shows "A price check is running…". A full sweep of every product takes
   a few hours; the log ends with `Scrape run DONE: flipkart …/…; amazon …/…; …`.

To **change** the days or times later: open Task Scheduler → **Task Scheduler Library** → double-click
**MOP Tracker Scraper** → **Triggers** tab → **Edit…** / **New…** / **Delete**. To stop scraping,
right-click the task → **Disable**.

### Option B: follow the web app's Auto-Scrape times

From an **elevated** PowerShell ("Run as administrator") in the `scraper` folder:
```powershell
powershell -ExecutionPolicy Bypass -File scripts\install-scraper-task.ps1
```
This registers the same "MOP Tracker Scraper" task, starting `pythonw -m mop_scraper.runner
--scheduled` (hidden) every 15 minutes. Turn **Enable automatic scraping** on under Manage Users →
Auto-Scrape. Remove the task with `... install-scraper-task.ps1 -Uninstall`; add `-WakeToRun` to
wake the PC from sleep.

### Logs and manual runs

- Logs: `scraper\logs\scraper-YYYY-MM-DD.log` (kept 14 days).
- To scrape right away: double-click `scraper\scripts\scrape-now.cmd`, or run
  `.venv\Scripts\python -m mop_scraper.runner` (add `--portal amazon` to scrape one portal).
- Only one run at a time: a run started while another is still going logs "Another scrape run
  is still in progress" and exits.

## Moving an existing scraper PC to this folder

The scraper used to live in `backend/` (`python -m app.scraping.runner`). On a PC set up that way:

1. Do the one-time install above in the `scraper` folder (new `.venv`, `.env` with the `DB_*` values).
2. **Option A task:** edit the task's action: Program/script
   `...\scraper\.venv\Scripts\pythonw.exe`, arguments `-m mop_scraper.runner`, Start in
   `...\scraper`. **Option B task:** re-run `scripts\install-scraper-task.ps1` from the `scraper` folder.
3. `backend\.venv` on that PC is no longer needed for scraping.

## Requirements

Python 3.14 was used for development; `requirements.txt` uses lower-bound (`>=`) pins so recent
Python versions get prebuilt wheels.
