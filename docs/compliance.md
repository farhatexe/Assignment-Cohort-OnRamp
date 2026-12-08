# Compliance

## How the crawler behaves on every site

| Rule | How it is enforced |
|---|---|
| **robots.txt** (RFC 9309) | Checked before every page fetch. The file is cached in Redis for 24 h and shared by all workers. Rules for our product token (`CohortScraper`) win over `*`, and the longest matching rule wins (`Allow` wins a tie). A 4xx robots.txt means no restrictions. A 5xx or unreachable robots.txt means **crawl nothing** on that origin until it can be read. |
| **Crawl-delay** | Lowers the site's rate (for example `Crawl-delay: 2` → at most 0.5 req/s). It can never raise it. |
| **Rate limit** | One token bucket per host in Redis, shared by **all** workers. Adding workers does not add load on the site. Browser pages count every request they send (page, scripts, XHR). |
| **Identification** | Every request, from the HTTP client and from the browser, sends `CRAWLER_USER_AGENT`: `CohortScraper/1.0 (+https://github.com/farhatexe/Assignment-Cohort-OnRamp)`, the crawler name and where to reach its owner. |
| **Backing off** | 429 and 503 are retried only after `Retry-After`, or after exponential backoff. At most 4 attempts per URL, then it stops. |
| **Minimal load** | Incremental crawls send `If-None-Match` / `If-Modified-Since`, so unchanged pages cost a 304 with no body. The browser blocks images, fonts, media, stylesheets and the site's `blockedHosts` (analytics), and each worker downloads a site's script files once. Pages over 5 MB are refused. |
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

Theme: **university course catalogs**. All three were reviewed on 2026-12-07/08, before the first
request of the crawler, and tried with a small crawl (20 to 30 URLs) before the full run.

| Check | Site A (static) | Site B (JavaScript) | Site C (pagination, 500+ pages) |
|---|---|---|---|
| Site | Colorado State University catalog, courses A-Z: `catalog.colostate.edu/general-catalog/courses-az/` | MIT OpenCourseWare: `ocw.mit.edu`, topic searches (`/search/?t=…`) and course pages | University of Toronto, Arts & Science calendar: `artsci.calendar.utoronto.ca/search-courses` and `/course/…` |
| robots.txt | `User-agent: *` disallows admin paths, `/search/`, `/pdf/`, `/js/`, `/css/` and previous catalogs. Courses A-Z is allowed. | `User-agent: * Allow: /`. The search API host `open.mit.edu`: `Disallow:` (nothing). | Disallows `/search/` and `/search?` (the site search) and admin paths. `/search-courses` and `/course/` are allowed. |
| Terms of use | The CSU disclaimer (colostate.edu/disclaimer) has no rule about automated access. | The OCW privacy and terms page has no rule about automated access. Content is licensed CC BY-NC-SA. | The calendar has no terms page; no University of Toronto rule against automated access was found. |
| Crawl-delay or published limit | None | None | None |
| Our rate | 1 request/s | 1 request/s per host (`ocw.mit.edu`, `open.mit.edu`) | 1 request/s |
| Scope | The index and the 143 subject pages (`includePatterns`), `maxDepth` 1 | Topic searches and course landing pages; course sub-pages, other searches and other hosts are out of scope. Analytics hosts are blocked (`blockedHosts`). | The numbered search pages and course pages; capped at 1,200 URLs per crawl |
| Login, paywall, personal data | None. Public pages. | None. Instructor lists are removed before storing; names written into a course description stay, as part of that text. | None. Contact addresses on the pages are course and office mailboxes. |
| Sandbox site? | No | No | No |
| Result | 144 pages, no errors | 200 pages, no errors | 1,200 URLs: 475 documents, the rest redirects and retired courses (404); no errors |

### Sites tried and dropped

Two other catalogs were reviewed and tried first. Both pushed back, and the crawler stopped:

| Site | What happened | Decision |
|---|---|---|
| Stanford ExploreCourses (`explorecourses.stanford.edu`) | No robots.txt, no rule in the terms. After the home page, the department pages started redirecting our requests to a **login page**. | Dropped. We do not log in or work around a login. The crawler never followed the redirect (the login page is out of scope). |
| BYU catalog (`catalog.byu.edu`, Coursedog) | robots.txt allows everything. While several pages were loading at once, the site answered many of them with **HTTP 405**, though our page requests stayed at 1 per second. Loaded one at a time, the same pages returned 200. | Dropped. We could not tell from outside whether this was pushback, and treated it as such. |

Their data was deleted from our database. The browser improvements made for BYU stay
(blocked analytics hosts, script cache, per-host rates): they make every JavaScript site cheaper
for the site.

## Before adding a site

1. Read its robots.txt and terms of use. If the terms forbid automated access, do not add it.
2. Choose `requestsPerSecond` at or below 1 for a real site, unless it publishes a higher limit.
3. Set `includePatterns` and `maxPages` tightly: crawl only what the project needs.
4. If you run your own copy, set `CRAWLER_USER_AGENT` in `.env` to your own contact (by default
   it points to this repository).
5. Fill in the table above and `complianceNotes` in `sites.json`.
6. Run a small crawl first (`maxPages: 20`) and check the crawl page for errors before a full run.
7. During the crawl, watch for pushback: redirects to a login page, 403/405/429 answers, or
   CAPTCHA pages. If they appear, stop the crawl and drop or slow down the site.
