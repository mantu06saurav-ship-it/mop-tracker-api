"""Scraper settings: only the database connection, read from scraper/.env (or the environment).

The scraper shares nothing with the FastAPI backend but the SQL Server database, so it needs no
JWT/SMTP settings and does not import any backend code.
"""

from functools import lru_cache
from pathlib import Path

from pydantic_settings import BaseSettings, SettingsConfigDict
from sqlalchemy.engine import URL

SCRAPER_DIR = Path(__file__).resolve().parents[1]

# Portals the runner scrapes by default, in this order.
AUTO_SCRAPE_PORTALS = ["flipkart", "amazon", "myntra", "snapdeal", "ajio"]


class Settings(BaseSettings):
    # Absolute path, so it works whatever the working directory Task Scheduler starts us in.
    model_config = SettingsConfigDict(env_file=SCRAPER_DIR / ".env", extra="ignore")

    db_server: str
    db_port: int = 1433
    db_name: str
    db_user: str
    db_password: str
    db_odbc_driver: str = "ODBC Driver 18 for SQL Server"

    @property
    def sqlalchemy_url(self) -> URL:
        # URL.create percent-encodes special characters (e.g. "@") in the username/password.
        return URL.create(
            "mssql+pyodbc",
            username=self.db_user,
            password=self.db_password,
            host=self.db_server,
            port=self.db_port,
            database=self.db_name,
            query={
                "driver": self.db_odbc_driver,
                "TrustServerCertificate": "yes",
                "Encrypt": "no",
            },
        )


@lru_cache
def get_settings() -> Settings:
    return Settings()
