# MOP Tracker API (ASP.NET Core, .NET 10)

The MOP Tracker web API. In production this one app serves the whole website:

| Path | What |
|---|---|
| `/backend/...` | The JSON API (and uploaded avatars at `/backend/uploads/avatars/...`) |
| everything else | The Next.js frontend, exported as static files into `wwwroot/` |

It uses the same SQL Server database (`dbo.mop_data`, `dbo.mop_tracker`, `dbo.Users`, …) as the
scraper in [`../scraper/`](../scraper/README.md), which runs separately on a Windows PC via Task
Scheduler. This API never scrapes. It also sends the daily snapshot email at the time set in the web app.

Stack: ASP.NET Core minimal APIs · Dapper + Microsoft.Data.SqlClient · BCrypt.Net (existing
password hashes keep working) · JWT (HS256) · ClosedXML (Excel) · MailKit (SMTP).

## Layout

| Path | What it is |
|---|---|
| `Program.cs` | Startup: settings, services, static files, routes |
| `Endpoints/` | The API routes (auth, users/seller mapping/scrape schedule, uploads, reports/email) |
| `Services/` | Dashboard queries, audit, penalty report, Excel, email, daily-email scheduler |
| `Data/Schema.cs` | Creates/upgrades every table on startup (no separate migration step) |
| `Infrastructure/` | Settings, database helper, JWT/bcrypt, error responses, JSON format |
| `web.config` | IIS / Plesk hosting settings |

## Settings

`appsettings.json` (committed) holds defaults only. The real values go in
**`appsettings.Production.json`**, which is never committed:

```powershell
copy appsettings.Production.example.json appsettings.Production.json
# then fill in Jwt:Secret (32+ random characters), Database:*, Smtp:*
```

Any setting can also be given as an environment variable, e.g. `Database__Password`.

| Setting | Meaning |
|---|---|
| `Jwt:Secret` | Signs login tokens. At least 32 characters. Changing it logs everyone out. |
| `Jwt:ExpiresMinutes` | Login session length (default 480 = 8 h) |
| `Database:Server`, `Port`, `Name`, `User`, `Password` | SQL Server connection |
| `Smtp:Host`, `Port`, `User`, `Password`, `FromName` | Outgoing email (port 465 = SSL, otherwise STARTTLS) |
| `CorsOrigins` | Comma-separated origins allowed from another site. Only needed for local development. |
| `UploadsPath` | Avatar folder, relative to the app folder (default `uploads`) |

## Run locally

Needs the .NET 10 SDK.

```powershell
cd backend
dotnet run            # http://localhost:8000/backend/health
```

Local runs (Development) read `appsettings.Production.json` too, and allow the frontend dev
server (`http://localhost:3000`, see `../frontend/README.md`) via `appsettings.Development.json`.

## Endpoints

Same paths and JSON as before, under `/backend`:

| Area | Endpoints |
|---|---|
| Auth | `POST /api/auth/register`, `POST /api/auth/login`, `GET /api/auth/me`, `PUT /api/auth/password`, `POST /api/auth/avatar` |
| Users | `GET /api/users`, `PUT /api/users/{id}` (Super Admin) |
| MOP data | `GET /mop-data-status`, `POST /upload-mop-data` |
| Dashboard / reports | `GET /dashboard`, `GET /batches`, `GET /api/trends`, `GET /api/portal-breakdown`, `GET /api/compliance-daily`, `GET /report/download` |
| Seller mapping | `GET/POST /api/seller-mapping`, `PUT/DELETE /api/seller-mapping/{id}`, `PUT /api/seller-mapping/{id}/email-toggle` |
| Email | `GET/PUT /api/email-settings`, `POST /api/email-settings/send-now`, `POST /send-below-mop-report` |
| Auto-scrape schedule | `GET/PUT /api/scrape-schedule` (read by the scraper PC) |
| Inventory | `GET /inventory-data-status`, `POST /upload-inventory-data`, `GET /inventory-data` |
| SAP ZFG master data | `GET /latest-zfg-status`, `POST /upload-latest-zfg`, `GET /latest-zfg-data` |
| Audit report | `GET /api/audit-report`, `GET /api/audit-report/download` |
| Public catalog | `GET /api/products/public` |
| Health | `GET /health` |

Errors come back as `{"detail": "..."}` (validation errors: `{"detail": [{"msg": "..."}]}`).

As in the original app, the upload, report and dashboard endpoints do not require a login. Add
`await auth.RequireUserAsync(ctx)` / `RequireAdminAsync(ctx)` to them in `Endpoints/` if the site
should not allow that.

## Deploy on Plesk (Windows hosting)

### 1. Build the folder to upload

On a PC with the .NET 10 SDK and Node.js, from the repository root:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
```

This builds the frontend, publishes this API **self-contained** for `win-x64` (the server does not
need .NET 10 installed), and puts both in `publish\`. `backend\appsettings.Production.json` must
exist first; it is copied into the folder.

### 2. Plesk settings (once)

1. **Websites & Domains** → your domain → **Hosting Settings**: make sure the site runs on IIS
   (Windows hosting). The server needs the *ASP.NET Core Module* (part of the ASP.NET Core
   Hosting Bundle). Most Plesk Windows servers have it; if the site later shows
   "HTTP Error 500.19" or "500.0 ANCM", ask the host to install the .NET Hosting Bundle.
2. **Dedicated IIS Application Pool** (if offered): turn it on, and set **.NET CLR version** to
   *No Managed Code*.
3. **Application pool → Idle timeout**: set to 0 (or as high as allowed), and enable
   "Always running" if offered. Otherwise IIS stops the app when nobody uses the site, and the
   **daily snapshot email is not sent** until someone opens the site again.
4. **File Manager → httpdocs → uploads** (after the first upload): give the application pool
   user *Modify* permission (Plesk: **Change Permissions**, or *Hosting Settings → Additional
   write/modify permissions*), so profile pictures can be saved.

### 3. Upload

Upload the **contents** of `publish\` into the site's `httpdocs` folder (Plesk File Manager
upload a zip and extract it, or FTP). On later deployments, overwrite the files but **keep the
server's `uploads\` folder** (users' profile pictures) and its `appsettings.Production.json` if
you changed it on the server.

Plesk can lock `MopTracker.Api.exe` while the site runs. If files cannot be overwritten, upload an
empty file named `app_offline.htm` to `httpdocs` first, upload the new files, then delete
`app_offline.htm`.

### 4. Check

- `https://your-domain/backend/health` → `{"status":"ok"}`
- `https://your-domain/` → the login page

If the site shows an error page, set `stdoutLogEnabled="true"` in `httpdocs\web.config`, reload
the site, and read `httpdocs\logs\stdout_*.log` (set it back to `false` afterwards).
