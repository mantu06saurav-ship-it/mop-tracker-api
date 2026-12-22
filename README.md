# MOP Tracker

Three separate projects that share one SQL Server database:

- [`backend/`](backend/): ASP.NET Core (.NET 10) API. In production it also serves the frontend, so the
  whole website is one Plesk (Windows/IIS) site. See [backend setup and Plesk deployment](backend/README.md).
- [`frontend/`](frontend/): Next.js user interface, built as static files. See [frontend setup](frontend/README.md).
- [`scraper/`](scraper/): Scrapy + Playwright price scraper, run on a Windows PC by Task Scheduler.
  See [scraper setup](scraper/README.md).

## Build the website for Plesk

```powershell
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
```

This builds the frontend, publishes the backend (self-contained, `win-x64`) with the frontend in
its `wwwroot`, and writes everything to `publish\`. Upload the contents of `publish\` to the site's
`httpdocs` folder. Details: [backend/README.md](backend/README.md#deploy-on-plesk-windows-hosting).

The site's real settings (database, JWT secret, SMTP) live in `backend\appsettings.Production.json`,
which is never committed; start from `backend\appsettings.Production.example.json`.
