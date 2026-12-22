"""Flipkart PDP scraper.

Flipkart's product page is a heavy client-rendered React app whose price/rating/seller
blocks arrive via secondary XHRs after the initial HTML, so this spider needs full
Playwright browser automation (JS execution + settle waits) rather than a plain HTTP GET.
"""

import scrapy

from mop_scraper.items import ScrapedItem
from mop_scraper.utils import (
    base_result,
    close_failed_page,
    close_page,
    on_page_loop,
    parse_price,
    price_status,
)
from mop_scraper.job_store import job_store

_EVAL_JS = r"""
() => {
    const cleanSeller = (raw) => {
        if (!raw) return null;
        let s = String(raw).trim();
        s = s.replace(/^(Fulfilled|Sold)\s*by\s*:?\s*/i, "");
        const m = s.match(/\d\.\d/);
        if (m) s = s.slice(0, m.index).trim();
        s = s.replace(/\s*\|?\s*(See other sellers|Show all sellers).*$/i, "");
        s = s.trim();
        // Never accept site navigation/footer text as a seller name.
        if (!s || /become a seller|^sellers?$|show all sellers|see other sellers/i.test(s)) return null;
        return s;
    };

    const textOf = (el) => (el && el.textContent ? el.textContent.trim() : "");

    const firstNonEmpty = (selectors) => {
        for (const sel of selectors) {
            const el = document.querySelector(sel);
            const t = textOf(el);
            if (t) return t;
        }
        return null;
    };

    const result = {
        title: null,
        price: null,
        mrp: null,
        rating: null,
        reviews: null,
        seller: null,
        inventory_status: null,
        image_url: null,
    };

    // ---- title ----
    result.title = firstNonEmpty(["span.VU-ZEz", "span.B_NuCI", "h1"]);

    // ---- price ----
    let priceEl = null;
    for (const sel of ["div.v1zwn21l.v1zwn20", "div.Nx9bqj", "div._30jeq3"]) {
        const el = document.querySelector(sel);
        if (el && textOf(el)) {
            priceEl = el;
            result.price = textOf(el);
            break;
        }
    }

    // ---- JSON-LD ----
    let ldProduct = null;
    try {
        const scripts = Array.from(document.querySelectorAll('script[type="application/ld+json"]'));
        for (const script of scripts) {
            let parsed;
            try {
                parsed = JSON.parse(script.textContent);
            } catch (e) {
                continue;
            }
            const candidates = Array.isArray(parsed) ? parsed : [parsed];
            for (const c of candidates) {
                if (c && (c["@type"] === "Product" || c["@type"] === "product")) {
                    ldProduct = c;
                    break;
                }
            }
            if (ldProduct) break;
        }
    } catch (e) {
        // ignore
    }

    if (ldProduct) {
        const offers = ldProduct.offers || {};
        if (!result.price && offers.price) result.price = String(offers.price);
        if (offers.highPrice) result.mrp = String(offers.highPrice);
        if (offers.seller && offers.seller.name) result.seller = cleanSeller(offers.seller.name);
        if (offers.availability) {
            result.inventory_status = /instock/i.test(offers.availability) ? "In Stock" : "Out of Stock";
        }
        const agg = ldProduct.aggregateRating;
        if (agg) {
            if (agg.ratingValue) result.rating = String(agg.ratingValue);
            if (agg.reviewCount || agg.ratingCount) {
                result.reviews = String(agg.reviewCount || agg.ratingCount);
            }
        }
        if (ldProduct.image) {
            result.image_url = Array.isArray(ldProduct.image) ? ldProduct.image[0] : ldProduct.image;
        }
    }

    // ---- price element fallback ----
    // Flipkart's hashed class names change often; when the price selectors miss
    // (price then comes from JSON-LD), find the "₹<price>" element itself so the
    // MRP fallbacks below can search around it.
    if (!priceEl && result.price) {
        const want = parseFloat(String(result.price).replace(/[^\d.]/g, ""));
        if (want) {
            priceEl = Array.from(document.querySelectorAll("div, span")).find((el) => {
                if (el.children.length) return false;
                const t = textOf(el);
                return /^₹\s?[\d,]+(\.\d+)?$/.test(t) && parseFloat(t.replace(/[^\d.]/g, "")) === want;
            }) || null;
        }
    }

    // ---- mrp helpers ----
    const priceNum = result.price ? parseFloat(String(result.price).replace(/[^\d.]/g, "")) : null;
    const validateMrp = (mrpVal) => {
        const n = parseFloat(String(mrpVal).replace(/[^\d.]/g, ""));
        if (!priceNum || !n || n <= priceNum) return null;
        return String(mrpVal);
    };
    if (result.mrp) {
        const v = validateMrp(result.mrp);
        result.mrp = v;
    }

    // ---- mrp direct selector ----
    if (!result.mrp) {
        const el = document.querySelector("div.v1zwn21m, div.v1zwn21o.v1zwn21");
        const t = textOf(el).replace(/[₹,\s]/g, "");
        if (t && /^\d{2,}$/.test(t)) {
            const v = validateMrp(t);
            if (v) result.mrp = v;
        }
    }

    // ---- mrp scoped ancestor fallback ----
    if (!result.mrp && priceEl) {
        let scope = priceEl;
        let candidates = [];
        let pctMatch = null;
        for (let level = 0; level < 4 && scope; level++) {
            scope = scope.parentElement;
            if (!scope) break;
            const leaves = Array.from(scope.querySelectorAll("div, span")).filter((el) => el.children.length === 0);
            for (const el of leaves) {
                const style = window.getComputedStyle(el);
                const t = textOf(el);
                if (style.textDecorationLine && style.textDecorationLine.includes("line-through") && /^₹?[\d,]+$/.test(t)) {
                    candidates.push(t);
                }
            }
            if (!pctMatch) {
                const scopeText = scope.textContent || "";
                const m = scopeText.match(/(\d{1,3})\s*%/);
                if (m) {
                    const pct = parseInt(m[1], 10);
                    if (pct > 0 && pct < 95) pctMatch = pct;
                }
            }
            if (candidates.length) break;
        }
        if (candidates.length) {
            if (pctMatch && priceNum) {
                const expectedMrp = priceNum / (1 - pctMatch / 100);
                let best = null;
                let bestDiff = Infinity;
                for (const c of candidates) {
                    const n = parseFloat(c.replace(/[^\d.]/g, ""));
                    if (!n) continue;
                    const diff = Math.abs(n - expectedMrp) / expectedMrp;
                    if (diff <= 0.15 && diff < bestDiff) {
                        best = c;
                        bestDiff = diff;
                    }
                }
                result.mrp = best ? validateMrp(best) : validateMrp(candidates[0]);
            } else {
                result.mrp = validateMrp(candidates[0]);
            }
        }
    }

    // ---- mrp legacy <s> fallback ----
    if (!result.mrp && priceEl) {
        const container = priceEl.closest("div");
        const scope = container ? container.parentElement : document.body;
        if (scope) {
            const sTags = Array.from(scope.querySelectorAll("s"));
            for (const s of sTags) {
                const t = textOf(s).replace(/[₹,\s]/g, "");
                if (/^\d{2,}$/.test(t)) {
                    const v = validateMrp(t);
                    if (v) {
                        result.mrp = v;
                        break;
                    }
                }
            }
        }
    }

    // ---- rating fallback ----
    if (!result.rating) {
        const leaves = Array.from(document.querySelectorAll("div, span")).filter((el) => el.children.length === 0);
        let found = null;
        for (const el of leaves) {
            const t = textOf(el);
            if (/^\d(\.\d)?$/.test(t)) {
                const n = parseFloat(t);
                if (n >= 1 && n <= 5) {
                    const parentHtml = el.parentElement ? el.parentElement.innerHTML : "";
                    if (parentHtml.includes("★") || /rating/i.test(parentHtml) || /star/i.test(parentHtml)) {
                        found = t;
                        break;
                    }
                }
            }
        }
        if (!found) {
            for (const el of leaves) {
                const t = textOf(el);
                if (/^\d\.\d$/.test(t)) {
                    found = t;
                    break;
                }
            }
        }
        result.rating = found;
    }

    // ---- reviews fallback ----
    if (!result.reviews) {
        const elements = Array.from(document.querySelectorAll("span, div"));
        for (const el of elements) {
            const t = textOf(el);
            if (!t || t.length > 120) continue;
            let m = t.match(/^([\d,]+)\s+Reviews?$/i);
            if (m) {
                result.reviews = m[1];
                break;
            }
            m = t.match(/Ratings?\s*(?:&|and)\s*([\d,]+)\s+Reviews?/i);
            if (m) {
                result.reviews = m[1];
                break;
            }
            m = t.match(/([\d,]+)\s+ratings?\s*[,•]\s*([\d,]+)\s+reviews?/i);
            if (m) {
                result.reviews = m[2];
                break;
            }
        }
    }

    // ---- seller ----
    if (!result.seller) {
        let sellerText = null;
        // 1. Current layout (Dec 2026): "Sold By <name>" next to "4.8 • N years with
        //    Flipkart | Show all sellers". Take the smallest element starting with
        //    "Sold By"/"Fulfilled by" so we get the name, not the whole card.
        const byLabel = Array.from(document.querySelectorAll("body *"))
            .map((el) => textOf(el))
            .filter((t) => /^(Sold|Fulfilled)\s*by\b/i.test(t) && t.length < 200 && cleanSeller(t))
            .sort((a, b) => a.length - b.length);
        if (byLabel.length) sellerText = byLabel[0];
        // 2. Older layout: seller name + rating above a "See other sellers" link.
        if (!sellerText) {
            const seeOther = Array.from(document.querySelectorAll("*")).find(
                (el) => /^(see other sellers|show all sellers)$/i.test(textOf(el))
            );
            let p = seeOther;
            for (let i = 0; i < 3 && p; i++) {
                p = p.parentElement;
                const t = textOf(p);
                if (p && t.length < 200 && /\d\.\d/.test(t) && cleanSeller(t)) {
                    sellerText = t;
                    break;
                }
            }
        }
        if (!sellerText) {
            const t = firstNonEmpty(["#sellerName span", "div._1RLviY", "span._1RLviY"]);
            if (cleanSeller(t)) sellerText = t;
        }
        if (!sellerText) {
            const el = Array.from(document.querySelectorAll("*")).find((el) => textOf(el) === "Seller");
            if (el && el.nextElementSibling && cleanSeller(textOf(el.nextElementSibling))) {
                sellerText = textOf(el.nextElementSibling);
            }
        }
        // No generic a[href*="seller"] fallback: it matched the footer's
        // "Become a Seller" link on every product.
        result.seller = cleanSeller(sellerText);
    }

    // ---- inventory status ----
    if (!result.inventory_status) {
        const bodyText = document.body.innerText || "";
        if (/sold\s*out/i.test(bodyText) || /out of stock/i.test(bodyText)) {
            result.inventory_status = "Out of Stock";
        } else if (/add to cart|buy now/i.test(bodyText)) {
            result.inventory_status = "In Stock";
        } else if (/notify me/i.test(bodyText)) {
            result.inventory_status = "Out of Stock";
        }
    }

    // ---- image ----
    if (!result.image_url) {
        const og = document.querySelector('meta[property="og:image"]');
        if (og && og.content) {
            result.image_url = og.content;
        } else {
            const imgs = Array.from(document.querySelectorAll("img")).filter((img) => img.src && img.src.includes("rukminim"));
            let best = null;
            for (const img of imgs) {
                const m = img.src.match(/\/image\/(\d+)\/(\d+)\//);
                if (m && parseInt(m[1], 10) >= 400 && parseInt(m[2], 10) >= 400) {
                    best = img.src;
                    break;
                }
            }
            result.image_url = best || (imgs.length ? imgs[0].src : null);
        }
    }

    return result;
}
"""


# Let non-2xx responses reach parse() (Scrapy's HttpErrorMiddleware drops them otherwise), so a
# delisted product or a block is recorded as an ERROR row instead of vanishing from the batch.
HANDLED_STATUSES = [403, 404, 429, 500, 502, 503]


class FlipkartSpider(scrapy.Spider):
    name = "flipkart"
    handle_httpstatus_list = HANDLED_STATUSES

    custom_settings = {"DOWNLOAD_DELAY": 1.5, "RANDOMIZE_DOWNLOAD_DELAY": True}

    def __init__(self, records=None, batch_id=None, *args, **kwargs):
        super().__init__(*args, **kwargs)
        self.records = records or []
        self.batch_id = batch_id

    async def start(self):
        for record in self.records:
            code = record.get("code")
            url = f"https://www.flipkart.com/product/p/itm?pid={code}"
            yield scrapy.Request(
                url,
                callback=self.parse,
                errback=self.errback,
                meta={
                    "record": record,
                    "playwright": True,
                    "playwright_include_page": True,
                    "playwright_context": "default",
                    # Don't wait for the full `load` event (trackers/ads keep it pending for
                    # seconds, and it was the cause of Page.goto timeouts) — _extract() already
                    # waits for the price to render before reading anything.
                    "playwright_page_goto_kwargs": {"wait_until": "domcontentloaded"},
                },
                dont_filter=True,
            )

    async def parse(self, response):
        record = response.meta["record"]
        page = response.meta["playwright_page"]
        try:
            if response.status == 404:
                scraped = base_result(title="ERROR", scrap_status="NOT FOUND")
            elif response.status != 200:
                scraped = base_result(scrap_status=f"ERROR: HTTP {response.status}")
            else:
                scraped = await on_page_loop(self._extract(page))
        except Exception as exc:  # noqa: BLE001 — never let extraction errors escape to errback
            self.logger.warning("%s %s: extraction failed (%s)", self.name, record.get("code"), exc)
            scraped = base_result(scrap_status=f"ERROR: {type(exc).__name__}")
        finally:
            await close_page(page)

        price = parse_price(scraped.get("price"))
        item = ScrapedItem(
            batch_id=self.batch_id,
            portal=self.name,
            code_type=record.get("code_type"),
            code=record.get("code"),
            sku=record.get("sku_code"),
            mop=record.get("mop"),
            title=scraped.get("title"),
            price_scraped=price,
            mrp=parse_price(scraped.get("mrp")),
            rating=scraped.get("rating"),
            reviews=scraped.get("reviews"),
            seller=scraped.get("seller"),
            product_url=scraped.get("product_url") or response.url,
            image_url=scraped.get("image_url"),
            inventory_status=scraped.get("inventory_status"),
            scrap_status=scraped["scrap_status"],
            price_status=price_status(price, parse_price(record.get("mop"))),
            available_sizes=scraped.get("available_sizes"),
        )
        yield item

    async def _extract(self, page):
        # Only click the login popup's close button if it's actually there — click(timeout=...)
        # on a missing element blocked for the full timeout on every product.
        try:
            close_btn = page.locator("button._2KpZ6l._2doB4z").first
            if await close_btn.count():
                await close_btn.click(timeout=2000)
        except Exception:  # noqa: BLE001 — best-effort popup dismissal
            pass

        try:
            await page.wait_for_function("document.body.innerText.includes('₹')", timeout=6000)
        except Exception:  # noqa: BLE001 — best-effort wait, extraction proceeds regardless
            pass

        await page.wait_for_timeout(1200)

        body_text = await page.inner_text("body")
        lowered = body_text.lower()
        if "page not found" in lowered or ("sorry" in lowered and "₹" not in body_text):
            return base_result(title="ERROR", scrap_status="NOT FOUND")

        scraped = await page.evaluate(_EVAL_JS)
        scraped["product_url"] = page.url
        scraped["scrap_status"] = "SUCCESS" if (scraped.get("price") or scraped.get("title")) else "EMPTY"
        return scraped

    async def errback(self, failure):
        await close_failed_page(failure)
        record = failure.request.meta["record"]
        message = f"{self.name} {record.get('code')}: {failure.value}"
        self.logger.error(message)
        job_store.record_error(self.batch_id, message)
