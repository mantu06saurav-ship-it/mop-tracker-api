# MOP Tracker

This repository contains three separate projects that share one SQL Server database:

- [`backend/`](backend/): FastAPI API and its Python dependencies. See [backend setup](backend/README.md).
- [`scraper/`](scraper/): Scrapy + Playwright price scraper, run on a Windows PC by Task Scheduler. See [scraper setup](scraper/README.md).
- [`frontend/`](frontend/): Next.js user interface. See [frontend setup](frontend/README.md).
- [`render.yaml`](render.yaml): Render configuration for deploying the API and frontend as separate services (the scraper is not deployed to Render).

The frontend calls the backend over HTTP. Configure the backend's `CORS_ORIGINS` with the deployed frontend URL after both services are live.
