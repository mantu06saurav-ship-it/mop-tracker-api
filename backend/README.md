# MOP Tracker API (Python / FastAPI)

A from-scratch Python port of the Node.js `MOP_TRACKER` app, paired with the **Next.js** frontend
in `../frontend/`. The FastAPI service is API-only; the frontend is deployed as a separate
web service from this same repository. The API reads/writes the **same MSSQL database**
(`dbo.mop_data`, `dbo.mop_tracker`, `dbo.Users`, etc.) as the Node app, so both can point at the
same server during a transition.

**Scraping does not run in the API.** The API (on Render) only serves data, uploads and the
daily email. The marketplace scrapers are a separate app in [`../scraper/`](../scraper/README.md),
run on a Windows PC by Task Scheduler; it shares only the database with this API.

Stack: **FastAPI** + **SQLAlchemy/pyodbc** (MSSQL) + **APScheduler** (daily email) +
**openpyxl/pandas** (Excel) + **PyJWT/bcrypt** (auth).

## Setup

Run the following commands from this `backend/` directory.

```bash
# 1. Create a virtualenv and install dependencies
python -m venv .venv
.venv\Scripts\activate          # Windows
pip install -r requirements.txt

# 2. Install the MSSQL ODBC driver (not a pip package — a system driver)
#    Download "ODBC Driver 17 (or 18) for SQL Server" from Microsoft and install it,
#    or set DB_ODBC_DRIVER in .env to whatever driver name `odbcinst -q -d` shows on your machine.

# 3. Configure environment
copy .env.example .env
#    Fill in JWT_SECRET (long random string — no default is used, unlike the Node app which
#    fell back to "dev-secret-change-me"), DB_*, SMTP_*, CORS_ORIGINS (your Next.js origin).

# 4. Run
uvicorn app.main:app --reload --port 8000
```

On startup the app creates/upgrades every table it needs (mirrors the Node app's
`OBJECT_ID`/`ALTER TABLE` checks) — no separate migration step required, safe to point at a
brand-new database.

## Endpoints

Same paths as the Node app (so an existing Next.js integration or Postman collection ports over
unchanged), grouped here by area:

| Area | Endpoints |
|---|---|
| Auth | `POST /api/auth/register`, `POST /api/auth/login`, `GET /api/auth/me`, `PUT /api/auth/password`, `POST /api/auth/avatar` |
| Users | `GET /api/users`, `PUT /api/users/{id}` (Super Admin only) |
| MOP data | `GET /mop-data-status`, `POST /upload-mop-data` |
| Dashboard/reports | `GET /dashboard`, `GET /batches`, `GET /api/trends`, `GET /api/portal-breakdown`, `GET /api/compliance-daily`, `GET /report/download` |
| Seller mapping | `GET/POST /api/seller-mapping`, `PUT/DELETE /api/seller-mapping/{id}`, `PUT /api/seller-mapping/{id}/email-toggle` |
| Email | `GET/PUT /api/email-settings`, `POST /api/email-settings/send-now`, `POST /send-below-mop-report` |
| Auto-scrape schedule | `GET/PUT /api/scrape-schedule` (Super Admin updates; authenticated users can view; includes the scraper PC's last run status) |
| Inventory | `GET /inventory-data-status`, `POST /upload-inventory-data`, `GET /inventory-data` |
| SAP ZFG master data | `GET /latest-zfg-status`, `POST /upload-latest-zfg`, `GET /latest-zfg-data` |
| Audit report | `GET /api/audit-report`, `GET /api/audit-report/download` |
| Public catalog | `GET /api/products/public` |

Interactive docs at `/docs` once running.

## Scraping

Scraping lives in [`../scraper/`](../scraper/README.md). This API only stores the Auto-Scrape
schedule (`/api/scrape-schedule`) and returns the scraper's last run status from
`dbo.scrape_schedule_settings`. Its APScheduler (`app/services/scheduler.py`) only runs the
per-minute daily-email check.

## Deploy on Render

The repository-root `../render.yaml` defines both services. The API builds from this directory
with Docker to install Microsoft's SQL Server ODBC driver (no Chromium — scraping is the separate
`../scraper/` app); the Next.js service uses `../frontend/`
as its root directory. The
Blueprint wires `NEXT_PUBLIC_API_URL` to the API's public URL .
After the frontend service gets its public URL, add it to the API service's `CORS_ORIGINS` environment variable and redeploy the API. Sync the Blueprint after pushing changes to create or update both services.

## Deliberate differences from the Node app

- **The API does not serve pages.** The Next.js interface lives in `../frontend/` and runs as a
  separate web service from this repository.
- **No hardcoded credential fallbacks.** The Node app's `DB_CONFIG`/`SMTP_CONFIG` defaulted to
  real production values baked into `server.js` if env vars were unset. This app requires every
  secret (`JWT_SECRET`, `DB_*`, `SMTP_*`) to be set via `.env` — it will fail to start otherwise.
  **Rotate those credentials** if they're still live; they were exposed in the Node source.
- **Auth is applied uniformly** to every data-mutating admin route (seller mapping, email
  settings, user management). The Node app left `/upload-mop-data`, `/upload-inventory-data`,
  `/upload-latest-zfg`, and `/send-below-mop-report` completely unauthenticated;
  this port keeps that as-is too **for exact behavioural parity** — tighten this (add
  `Depends(get_current_user)`/`Depends(require_admin)` in those route files) before exposing the
  API beyond a trusted internal network.
- **Email settings request body uses JSON arrays** (`toEmails: string[]`) instead of the Node
  app's comma-joined string column value — more natural for a Next.js client; still stored the
  same way in `dbo.email_settings` (comma-joined) for compatibility with existing data.
- **Scraping moved off the web host.** The Node app (and this API at first) scraped inside the
  web process, with a browser-recycle-every-40-records workaround for Render's memory limit; the
  scrapers are now the separate `../scraper/` app on a Windows PC, and the "Run scraping" controls
  were removed from the frontend.
- **Inventory/ZFG upload column aliases** (`app/core/constants.py` →
  `INVENTORY_FIELD_DEFS`/`LATEST_ZFG_FIELD_DEFS`) are reasonable defaults inferred from the DB
  schema, not the Node app's literal alias lists (those weren't fully recoverable from source).
  Adjust them to match your actual Excel export headers if uploads report false "missing
  column" errors.
- **`/debug/scrape-one`** (a manual single-FSN Flipkart debug helper in the Node app) was not
  ported — it was a developer convenience, not something a production Next.js frontend calls.

## Known environment note

This was developed/tested against **Python 3.14**. `requirements.txt` uses lower-bound (`>=`)
version pins rather than exact pins on purpose — pandas/pyodbc/etc. need a recent enough release
to ship a prebuilt wheel for very new Python versions; exact old pins can force a from-source
build that fails without Visual Studio build tools installed.
