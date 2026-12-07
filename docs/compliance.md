# Compliance

## How the crawler behaves on every site

| Rule | How it is enforced |
|---|---|
| **robots.txt** (RFC 9309) | Checked before every page fetch. The file is cached in Redis for 24 h and shared by all workers. Rules for our product token (`CohortScraper`) win over `*`, and the longest matching rule wins (`Allow` wins a tie). A 4xx robots.txt means no restrictions. A 5xx or unreachable robots.txt means **crawl nothing** on that origin until it can be read. |
| **Crawl-delay** | Lowers the site's rate (for example `Crawl-delay: 2` → at most 0.5 req/s). It can never raise it. |
| **Rate limit** | One token bucket per host in Redis, shared by **all** workers. Adding workers does not add load on the site. Browser pages count every request they send (page, scripts, XHR). |
| **Identification** | Every request, from the HTTP client and from the browser, sends `CRAWLER_USER_AGENT`, which includes a contact address. |
| **Backing off** | 429 and 503 are retried only after `Retry-After`, or after exponential backoff. At most 4 attempts per URL, then it stops. |
| **Minimal load** | Incremental crawls send `If-None-Match` / `If-Modified-Since`, so unchanged pages cost a 304 with no body. The browser blocks images, fonts, media and stylesheets. Pages over 5 MB are refused. |
| **Scope** | Only URLs matching the site's `includePatterns` are followed, up to `maxDepth` hops and `maxPages` URLs per crawl. |
| **No access control bypass** | No logins, no paywalls, no CAPTCHA solving, no proxy rotation, no user-agent spoofing. |
| **Data** | We keep the public page content, its raw HTML, and response headers. No accounts or personal data are collected on purpose. |

Known limits:

- The robots.txt request itself is not checked against robots.txt, as RFC 9309 intends.
- Scripts and XHR requests that a **browser** page loads by itself are rate-limited, but not
  checked against robots.txt. Only the page URL is.

## Per-site notes

The decision for each site is also stored in `config/sites.json` (`complianceNotes`), next to its settings.

### Local test site (`testsite-*`)

| | |
|---|---|
| Owner | Us: `src/Scraper.TestSite`, running in Docker |
| robots.txt | `Disallow: /private/` and `Disallow: /_control/`. Both are honoured, and tests check it. |
| Rate | Catalog 20 req/s (benchmark); JS, pages and faults 2 req/s |
| Terms | None. No third party is contacted. |

### Real sites A, B, C

> **Not chosen yet.** Each real site is added only after the checklist below is complete, and the
> results are written here.

| Check | Site A (static) | Site B (JavaScript) | Site C (500+ pages) |
|---|---|---|---|
| URL and theme | | | |
| robots.txt reviewed (date, relevant rules) | | | |
| Terms of use allow automated access? (quote the clause) | | | |
| Crawl-delay or published rate limit | | | |
| Our rate (`requestsPerSecond`) | | | |
| Paths excluded (`excludePatterns`) | | | |
| Login, paywall or personal data on the pages? (must be no) | | | |
| Sandbox site built for scraping practice? (at most one of the three) | | | |
| Decision and reviewer | | | |

## Before adding a site

1. Read its robots.txt and terms of use. If the terms forbid automated access, do not add it.
2. Choose `requestsPerSecond` at or below 1 for a real site, unless it publishes a higher limit.
3. Set `includePatterns` and `maxPages` tightly: crawl only what the project needs.
4. Set `CRAWLER_USER_AGENT` in `.env` to a real contact address.
5. Fill in the table above and `complianceNotes` in `sites.json`.
6. Run a small crawl first (`maxPages: 20`) and check the crawl page for errors before a full run.
