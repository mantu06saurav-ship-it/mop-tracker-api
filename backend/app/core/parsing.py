"""Value parsing shared by the Excel import routes.

parse_price matches the scraper's mop_scraper.utils.parse_price (and the Node app's parsePrice()),
so MOP values imported here and prices scraped there are read the same way.
"""

import re

_PRICE_CLEAN_RE = re.compile(r"[^\d.]")


def parse_price(value) -> float | None:
    """Strips ₹ / commas / whitespace and parses a float, or None if not parseable."""
    if value is None:
        return None
    if isinstance(value, (int, float)):
        return float(value)
    s = str(value).strip()
    if not s:
        return None
    s = s.replace("₹", "").replace(",", "").strip()
    s = _PRICE_CLEAN_RE.sub("", s)
    if not s or s == ".":
        return None
    try:
        return float(s)
    except ValueError:
        return None
