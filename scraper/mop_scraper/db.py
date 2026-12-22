"""Database access for the scraper: a connection helper and the one bit of schema it owns.

The FastAPI backend creates every table on startup (backend/app/db/schema.py). The scraper only
makes sure dbo.scrape_schedule_settings has the last_run_* columns it writes, so it still works
if it is set up before the API has started against a fresh database. Keep the DDL below in step
with ensure_scrape_schedule_settings in backend/app/db/schema.py.
"""

import logging
from contextlib import contextmanager
from functools import lru_cache

from sqlalchemy import Engine, create_engine, text

from mop_scraper.config import get_settings

logger = logging.getLogger("mop_tracker.db")


@lru_cache
def get_engine() -> Engine:
    # Small pool: one runner process, with a few overlapping page loads inserting rows.
    return create_engine(
        get_settings().sqlalchemy_url,
        pool_size=5,
        max_overflow=0,
        pool_timeout=30,
        pool_recycle=1800,
        fast_executemany=True,
    )


@contextmanager
def get_conn():
    """One connection per call-site, committed when the block exits."""
    with get_engine().connect() as conn:
        yield conn
        conn.commit()


def _table_exists(conn, name: str) -> bool:
    row = conn.execute(text("SELECT OBJECT_ID(:name) AS id"), {"name": f"dbo.{name}"}).fetchone()
    return row is not None and row.id is not None


def _add_column_if_missing(conn, table: str, column: str, ddl_type: str) -> None:
    row = conn.execute(
        text("SELECT COL_LENGTH(:table, :column) AS len"),
        {"table": f"dbo.{table}", "column": column},
    ).fetchone()
    if row is None or row.len is None:
        conn.execute(text(f"ALTER TABLE dbo.{table} ADD {column} {ddl_type}"))
        logger.info("Added missing column %s.%s", table, column)


def ensure_scrape_schedule_settings(conn) -> None:
    if not _table_exists(conn, "scrape_schedule_settings"):
        conn.execute(
            text(
                """
                CREATE TABLE dbo.scrape_schedule_settings (
                    id INT PRIMARY KEY,
                    enabled BIT NOT NULL DEFAULT 1,
                    times NVARCHAR(500) NOT NULL,
                    updated_by NVARCHAR(150),
                    updated_at DATETIME
                )
                """
            )
        )
    _add_column_if_missing(conn, "scrape_schedule_settings", "last_run_slot", "VARCHAR(20)")
    _add_column_if_missing(conn, "scrape_schedule_settings", "last_run_status", "VARCHAR(20)")
    _add_column_if_missing(conn, "scrape_schedule_settings", "last_run_started_at", "DATETIME")
    _add_column_if_missing(conn, "scrape_schedule_settings", "last_run_finished_at", "DATETIME")
    _add_column_if_missing(conn, "scrape_schedule_settings", "last_run_summary", "NVARCHAR(500)")
    conn.execute(
        text(
            """
            IF NOT EXISTS (SELECT 1 FROM dbo.scrape_schedule_settings WHERE id = 1)
                INSERT INTO dbo.scrape_schedule_settings (id, enabled, times)
                VALUES (1, 1, N'00:00,06:00,12:00,18:00')
            """
        )
    )
